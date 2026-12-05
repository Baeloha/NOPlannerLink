using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using NOPlannerLink.Core;
using NuclearOption.Networking;
using Rewired;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;

namespace NOPlannerLink
{
    /// <summary>
    /// mod 1.7: drawing tools on the full in-game map. A rail of tools beside the map (key H; 1–8 pick a tool, Z / Y
    /// undo / redo), drawn with IMGUI. Drawings go into <see cref="DrawLink.Mine"/> (the planner gets them; shared with
    /// my side unless private). While a tool is active the map's own click-select is held back, and the map doesn't pan
    /// while a pen line or circle is dragged.
    /// </summary>
    internal sealed class MapTools
    {
        public enum Tool { None, Bra, Circle, Text, Pen, Waypoint, Eraser, Recolour, Line }
        private static readonly string[] ToolNames = { "", "Bearing / range", "Circle", "Text", "Pen", "Waypoint", "Eraser", "Recolour", "Line / arrow" };
        private static readonly string[] ToolShort = { "", "BRA", "◯", "T", "✎", "WP", "⌫", "🎨", "╱" };
        private static readonly string[] Swatches = { "#33ff33", "#ffd23f", "#ff5a4f", "#39e6ff", "#ffffff", "#c77dff" };

        /// <summary>Read by the Harmony patches: hold back the map's own select / icon clicks.</summary>
        public static bool Capturing;

        private readonly DrawLink link;
        private readonly GameWorld world;
        private readonly ConfigEntry<KeyboardShortcut> railKey, undoKey, redoKey;
        private readonly ConfigEntry<bool> numberKeys;
        private readonly ConfigEntry<string> customColors;
        private readonly ConfigEntry<string> distanceUnits;
        private readonly MapOverlay draftOverlay = new MapOverlay("NOPlannerDraft");

        public bool RailOpen;
        public Tool Current = Tool.Bra;
        private string color = Swatches[0];
        /// <summary>New drawings are shared with my side (ticked) or private.</summary>
        public bool SharedNew = true;
        private readonly MapToolsUi ui;
        private float presetRadiusUnits; // 0 = drag / two clicks; else 5 / 10 / 20 in my distance unit
        private string? message;
        private float messageUntil;

        // drafts
        private Vector2? pressScreen;
        private (double x, double z, string? anchor)? first; // BRA start / circle centre
        private readonly List<double> stroke = new List<double>(); // pen / line points
        private (double x, double z)? cursorWorld;
        private float lastOneKey = -10;

        // note entry
        private (double x, double z, string? anchor)? noteAt;
        private string noteText = "";
        private bool focusNote;
        private readonly List<ControllerMap> disabledMaps = new List<ControllerMap>();

        // colour picker
        private bool pickerOpen;
        private float hue = 0.33f, sat = 0.8f, val = 1f;

        private Rect railRect, stripRect, pickerRect;
        private Rect mapRect; // screen, IMGUI coordinates (y down)

        public MapTools(DrawLink link, GameWorld world, ConfigFile cfg)
        {
            this.link = link;
            this.world = world;
            ui = new MapToolsUi(this);
            railKey = cfg.Bind("Tools", "RailKey", new KeyboardShortcut(KeyCode.H), "Open / close the drawing tools beside the full map.");
            undoKey = cfg.Bind("Tools", "UndoKey", new KeyboardShortcut(KeyCode.Z), "Undo (full map open).");
            redoKey = cfg.Bind("Tools", "RedoKey", new KeyboardShortcut(KeyCode.Y), "Redo (full map open).");
            numberKeys = cfg.Bind("Tools", "NumberKeys", true, "Keys 1–8 pick a tool while the full map is open (1 twice = measure from my aircraft).");
            customColors = cfg.Bind("Tools", "CustomColors", "", "Your own drawing colours (#rrggbb, comma separated, up to 6).");
            distanceUnits = cfg.Bind("Map", "DistanceUnits", "Game", new ConfigDescription("Distances on drawings: Game (the game's unit setting), Nautical or Metric.",
                new AcceptableValueList<string>("Game", "Nautical", "Metric")));
        }

        public bool Metric => distanceUnits.Value == "Metric" || (distanceUnits.Value == "Game" && PlayerSettings.unitSystem == PlayerSettings.UnitSystem.Metric);

        private static DynamicMap? Map => SceneSingleton<DynamicMap>.i;
        private static bool MapOpen => Map != null && DynamicMap.mapMaximized && Map.mapImage != null;

        // ---- coordinates ----------------------------------------------------------------------------

        /// <summary>World (x, z) → screen pixels (y up), full map only (it doesn't rotate).</summary>
        private static Vector2 ToScreen(DynamicMap map, double x, double z)
        {
            var k = 900f * map.mapImage.transform.lossyScale.x / map.mapDimension;
            var o = map.mapImage.transform.position;
            return new Vector2(o.x + (float)x * k, o.y + (float)z * k);
        }

        private static (double x, double z) ToWorld(DynamicMap map, Vector2 screen)
        {
            var o = map.mapImage.transform.position;
            var k = map.mapDimension / (900f * map.mapImage.transform.lossyScale.x);
            return ((screen.x - o.x) * k, (screen.y - o.y) * k);
        }

        private static float PxPerMetre(DynamicMap map) => 900f * map.mapImage.transform.lossyScale.x / map.mapDimension;

        /// <summary>Nearest unit icon on my map within 14 px (only units my side shows), else the spot.</summary>
        private (double x, double z, string? anchor) Snap(DynamicMap map, Vector2 screen)
        {
            UnitMapIcon? best = null;
            var bestD = 14f * 14f;
            foreach (var icon in map.mapIcons)
            {
                if (!(icon is UnitMapIcon ui) || ui == null || !ui.gameObject.activeInHierarchy || ui.unit == null || ui.unit.disabled) continue;
                var d = ((Vector2)ui.transform.position - screen).sqrMagnitude;
                if (d < bestD) { bestD = d; best = ui; }
            }
            if (best != null)
            {
                var id = GameWorld.IdOf(best.unit);
                var a = world.Anchor(id);
                if (!a.Gone && !a.Lost) return (a.X, a.Z, id);
                var p = best.unit.GlobalPosition();
                return (p.x, p.z, id);
            }
            var w = ToWorld(map, screen);
            return (w.x, w.z, null);
        }

        // ---- per frame -----------------------------------------------------------------------------

        /// <summary>Game thread, every frame (before the map's own Update when possible).</summary>
        public void Tick()
        {
            var map = Map;
            if (!MapOpen || map == null)
            {
                if (noteAt.HasValue) CancelNote();
                ClearDraft();
                Capturing = false;
                ReleaseMouse();
                RailOpen = false; // the rail closes with the map; H or Tools opens it again
                if (map != null && ui.Ready) ui.Update(map);
                draftOverlay.Tick();
                return;
            }
            var corners = new Vector3[4];
            map.mapBackground.rectTransform.GetWorldCorners(corners);
            mapRect = Rect.MinMaxRect(corners[0].x, Screen.height - corners[2].y, corners[2].x, Screen.height - corners[0].y);

            if (!Typing() && !noteAt.HasValue) Keys(map);

            // Game-styled buttons (copies of the map's own option buttons); plain IMGUI if they can't be found.
            var styled = false;
            try { styled = ui.Ensure(map); if (styled) ui.Update(map); }
            catch (Exception e) { Plugin.Log?.LogWarning("Drawing tools UI: " + e.Message); ui.Destroy(); }

            var mouse = (Vector2)Input.mousePosition;
            var gui = new Vector2(mouse.x, Screen.height - mouse.y);
            var overUi = styled ? ui.Over(mouse) : RailOpen && (railRect.Contains(gui) || stripRect.Contains(gui) || (pickerOpen && pickerRect.Contains(gui)));
            var inMap = mapRect.Contains(gui) && !overUi;
            Capturing = RailOpen && (overUi || (inMap && Current != Tool.None)) || noteAt.HasValue;
            cursorWorld = inMap ? ToWorld(map, mouse) : ((double, double)?)null;

            if (RailOpen && Current != Tool.None && inMap && !noteAt.HasValue) Mouse(map, mouse);
            else if (Input.GetMouseButtonUp(0)) ReleaseMouse();

            UpdateDraftOverlay(map);
            draftOverlay.Tick();
        }

        private static bool Typing()
        {
            var sel = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            if (sel == null) return false;
            var f = sel.GetComponent<TMP_InputField>();
            return f != null && f.isFocused;
        }

        private void Keys(DynamicMap map)
        {
            if (railKey.Value.IsDown()) { RailOpen = !RailOpen; if (!RailOpen) ClearDraft(); }
            if (undoKey.Value.IsDown()) { if (!link.Mine.Undo()) Say("Nothing to undo"); }
            if (redoKey.Value.IsDown()) { if (!link.Mine.Redo()) Say("Nothing to redo"); }
            if (Input.GetKeyDown(KeyCode.Escape)) ClearDraft();
            if (!numberKeys.Value || Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) || Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) return;
            for (var i = 1; i <= 8; i++)
            {
                if (!Input.GetKeyDown(KeyCode.Alpha0 + i)) continue;
                var t = (Tool)i;
                if (t == Tool.Bra && Current == Tool.Bra && Time.unscaledTime - lastOneKey < 0.35f) MeasureFromMe();
                if (t == Tool.Bra) lastOneKey = Time.unscaledTime;
                Pick(t);
            }
        }

        // ---- used by the game-styled UI (MapToolsUi) ----
        public static string ToolLabel(int i) => ToolNames[i].ToUpperInvariant();
        public string Colour => color;
        public void ToggleRail() { RailOpen = !RailOpen; if (!RailOpen) ClearDraft(); }
        public void PickFromUi(int i) => Pick(Current == (Tool)i ? Tool.None : (Tool)i);
        public void Undo() { if (!link.Mine.Undo()) Say("Nothing to undo"); }
        public void Redo() { if (!link.Mine.Redo()) Say("Nothing to redo"); }
        public void ClearMine() => link.Mine.Clear();
        public void SetShared(bool v) => SharedNew = v;
        public void SetColour(string hex) => color = hex;
        public IEnumerable<string> AllColours() => Swatches.Concat(MyColors());
        public void RemoveColour(string hex) { if (MyColors().Contains(hex)) RemoveColor(hex); }

        public void AddColour(string hex)
        {
            var mine = MyColors().Where(x => x != hex).ToList();
            mine.Add(hex);
            customColors.Value = string.Join(",", mine.Skip(Math.Max(0, mine.Count - 6)));
            color = hex;
        }

        /// <summary>Strip text: the tool and what the next click does; warn = a refusal / limit message.</summary>
        public (string text, bool warn) StripText()
        {
            var warn = message != null && Time.unscaledTime < messageUntil;
            var name = Current == Tool.None ? "TOOLS" : ToolNames[(int)Current].ToUpperInvariant();
            return ($"{name}: {(warn ? message : Hint())}", warn);
        }

        public string StripButtonsKey() => Current == Tool.Circle ? "circle" + (Metric ? "m" : "i") : Current == Tool.Waypoint && link.Nav.Route != null ? "wp" : "";

        public List<(string label, Action action)> StripButtons()
        {
            var l = new List<(string, Action)>();
            if (Current == Tool.Circle)
            {
                l.Add(("DRAG", () => presetRadiusUnits = 0));
                foreach (var n in new[] { 5f, 10f, 20f }) { var v = n; l.Add((v + (Metric ? " KM" : " NM"), () => presetRadiusUnits = v)); }
            }
            else if (Current == Tool.Waypoint && link.Nav.Route != null)
            {
                l.Add(("SKIP", () => link.Nav.Skip()));
                l.Add(("RESTART", () => link.Nav.Restart()));
            }
            return l;
        }

        public bool StripButtonOn(string label)
        {
            if (Current != Tool.Circle) return false;
            if (label == "DRAG") return presetRadiusUnits <= 0;
            return label.StartsWith(presetRadiusUnits.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ");
        }

        private void Pick(Tool t)
        {
            if (Current != t) ClearDraft();
            Current = t;
            RailOpen = true;
        }

        /// <summary>"1" twice: the BRA starts on my aircraft.</summary>
        private void MeasureFromMe()
        {
            if (!GameManager.GetLocalAircraft(out var me) || me == null || me.disabled) { Say("No aircraft to measure from"); return; }
            var p = me.GlobalPosition();
            first = (p.x, p.z, GameWorld.IdOf(me));
            Say("Measuring from your aircraft: click the other end");
        }

        private void Mouse(DynamicMap map, Vector2 mouse)
        {
            if (Input.GetMouseButtonDown(1)) { if (Current == Tool.Line && stroke.Count >= 4) FinishLine(); else ClearDraft(); return; }
            if (Input.GetMouseButtonDown(0))
            {
                pressScreen = mouse;
                HoldMouse(); // no pan / select while drawing
                if (Current == Tool.Pen) { stroke.Clear(); var w = ToWorld(map, mouse); stroke.Add(Math.Round(w.x)); stroke.Add(Math.Round(w.z)); }
                if (Current == Tool.Circle && !first.HasValue && presetRadiusUnits <= 0) first = Snap(map, mouse);
            }
            if (Input.GetMouseButton(0) && pressScreen.HasValue && Current == Tool.Pen)
            {
                var last = ToScreen(map, stroke[stroke.Count - 2], stroke[stroke.Count - 1]);
                if ((mouse - last).magnitude >= 6)
                {
                    if (link.Mine.PenPoints + stroke.Count / 2 >= DrawingBook.MaxPenPoints) Say("Pen limit reached: erase or undo a line to draw more");
                    else { var w = ToWorld(map, mouse); stroke.Add(Math.Round(w.x)); stroke.Add(Math.Round(w.z)); }
                }
            }
            if (!Input.GetMouseButtonUp(0)) return;
            var press = pressScreen;
            pressScreen = null;
            ReleaseMouse();
            if (!press.HasValue) return;
            var dragged = (mouse - press.Value).magnitude > 8;
            switch (Current)
            {
                case Tool.Pen:
                    if (stroke.Count >= 4) Add(new Drawing { Kind = "pen", Pts = stroke.ToArray() });
                    stroke.Clear();
                    break;
                case Tool.Circle:
                    if (presetRadiusUnits > 0)
                    {
                        var c = Snap(map, mouse);
                        var r = presetRadiusUnits * (Metric ? 1000 : 1852);
                        Add(new Drawing { Kind = "circle", Pts = new[] { c.x, c.z }, Anchors = c.anchor != null ? new[] { c.anchor } : null, Rx = r, Rz = r });
                    }
                    else if (first.HasValue && (dragged || !first.Value.Equals(Snap(map, press.Value))))
                    {
                        var w = ToWorld(map, mouse);
                        var r = Math.Sqrt(Sq(w.x - first.Value.x) + Sq(w.z - first.Value.z));
                        if (r > 50) Add(new Drawing { Kind = "circle", Pts = new[] { first.Value.x, first.Value.z }, Anchors = first.Value.anchor != null ? new[] { first.Value.anchor } : null, Rx = Math.Round(r), Rz = Math.Round(r) });
                        first = null;
                    }
                    break;
                case Tool.Bra:
                {
                    var s = Snap(map, mouse);
                    if (!first.HasValue) { first = s; break; }
                    var a = first.Value;
                    first = null;
                    if (Sq(s.x - a.x) + Sq(s.z - a.z) < 50 * 50) break;
                    Add(new Drawing { Kind = "bra", Pts = new[] { a.x, a.z, s.x, s.z }, Arrow = true, Anchors = a.anchor != null || s.anchor != null ? new[] { a.anchor, s.anchor } : null });
                    break;
                }
                case Tool.Text:
                    noteAt = Snap(map, mouse);
                    noteText = "";
                    focusNote = true;
                    BlockKeyboard(true);
                    break;
                case Tool.Line:
                {
                    var w = ToWorld(map, mouse);
                    stroke.Add(Math.Round(w.x));
                    stroke.Add(Math.Round(w.z));
                    break;
                }
                case Tool.Waypoint:
                    AddWaypoint(Snap(map, mouse));
                    break;
                case Tool.Eraser:
                {
                    var hit = HitTest(map, mouse);
                    if (hit == null) Say("Click one of your drawings to delete it");
                    else link.Mine.Delete(hit.Id);
                    break;
                }
                case Tool.Recolour:
                {
                    var hit = HitTest(map, mouse);
                    if (hit == null) { Say("Click one of your drawings to give it this colour"); break; }
                    var d = hit.Clone();
                    d.Color = color;
                    link.Mine.Put(d);
                    break;
                }
            }
        }

        private void FinishLine()
        {
            if (stroke.Count >= 4) Add(new Drawing { Kind = "line", Pts = stroke.ToArray(), Arrow = true });
            stroke.Clear();
        }

        private void Add(Drawing d)
        {
            d.Id = link.Mine.NewId();
            d.Color = color;
            d.Priv = !SharedNew;
            d.AuthorId = "game";
            d.AuthorName = LocalName();
            var why = link.Mine.Put(d);
            if (why != null) Say(why);
        }

        internal static string LocalName()
        {
            try { return GameManager.GetLocalPlayer<NuclearOption.Networking.Player>(out var me) && me != null ? me.GetDisplayName(PlayerNameContext.Other) : "Me"; }
            catch (Exception) { return "Me"; }
        }

        private void AddWaypoint((double x, double z, string? anchor) p)
        {
            var r = link.Nav.Route;
            if (r == null)
            {
                r = new NavRoute { FlightId = link.Mine.NewId(), Name = "My route", Color = "#39e6ff" };
                link.Nav.Set(r);
            }
            if (r.Wps.Count >= 50) { Say("A route holds up to 50 waypoints"); return; }
            r.Wps.Add(new NavWp { Id = link.Mine.NewId(), X = Math.Round(p.x), Z = Math.Round(p.z), Label = r.Wps.Count == 0 ? "S" : r.Wps.Count.ToString(), Anchor = p.anchor });
            link.Nav.Set(r); // same flight: keeps the next waypoint, bumps the version
            link.RouteDirty = true;
        }

        /// <summary>My drawing under the cursor (8 px from a line, 14 px from a note, 8 px from a circle's edge).</summary>
        private Drawing? HitTest(DynamicMap map, Vector2 mouse)
        {
            var list = DrawRender.ResolveAll(link, world.Anchor, mine: true, team: false);
            Drawing? best = null;
            var bestD = float.MaxValue;
            foreach (var r in list)
            {
                float d;
                var n = r.Pts.Length / 2;
                if (r.D.Kind == "note") d = (ToScreen(map, r.Pts[0], r.Pts[1]) - mouse).magnitude - 6;
                else if (r.D.Kind == "circle" || r.D.Kind == "oval")
                {
                    var c = ToScreen(map, r.Pts[0], r.Pts[1]);
                    d = Mathf.Abs((c - mouse).magnitude - (float)(r.D.Rx ?? 1000) * PxPerMetre(map));
                }
                else
                {
                    d = float.MaxValue;
                    for (var i = 0; i + 1 < n; i++)
                        d = Mathf.Min(d, SegDist(mouse, ToScreen(map, r.Pts[2 * i], r.Pts[2 * i + 1]), ToScreen(map, r.Pts[2 * i + 2], r.Pts[2 * i + 3])));
                }
                if (d < 8 && d < bestD) { bestD = d; best = r.D; }
            }
            return best;
        }

        private static float SegDist(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            var t = ab.sqrMagnitude < 1e-6f ? 0 : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return (p - (a + ab * t)).magnitude;
        }

        private static double Sq(double v) => v * v;

        private void ClearDraft()
        {
            first = null;
            stroke.Clear();
            pressScreen = null;
            ReleaseMouse();
        }

        private void Say(string text)
        {
            message = text;
            messageUntil = Time.unscaledTime + 4;
        }

        // ---- input blocking (as the game's chat box does) -------------------------------------------------

        private readonly List<ControllerMap> mouseMaps = new List<ControllerMap>();

        private void HoldMouse()
        {
            if (mouseMaps.Count > 0) return;
            var p = ReInput.isReady ? ReInput.players.GetPlayer(0) : null;
            if (p == null) return;
            foreach (var m in p.controllers.maps.GetAllMaps(ControllerType.Mouse)) if (m.enabled) { m.enabled = false; mouseMaps.Add(m); }
        }

        private void ReleaseMouse()
        {
            foreach (var m in mouseMaps) if (m != null) m.enabled = true;
            mouseMaps.Clear();
        }

        private void BlockKeyboard(bool block)
        {
            var p = ReInput.isReady ? ReInput.players.GetPlayer(0) : null;
            if (block)
            {
                if (p == null || disabledMaps.Count > 0) return;
                foreach (var m in p.controllers.maps.GetAllMaps(ControllerType.Keyboard)) if (m.enabled) { m.enabled = false; disabledMaps.Add(m); }
            }
            else
            {
                foreach (var m in disabledMaps) if (m != null) m.enabled = true;
                disabledMaps.Clear();
            }
        }

        private void CancelNote()
        {
            noteAt = null;
            noteText = "";
            BlockKeyboard(false);
        }

        private void CommitNote()
        {
            var at = noteAt;
            var text = noteText.Trim();
            CancelNote();
            if (at == null || text.Length == 0) return;
            Add(new Drawing { Kind = "note", Pts = new[] { at.Value.x, at.Value.z }, Anchors = at.Value.anchor != null ? new[] { at.Value.anchor } : null, Text = text });
        }

        // ---- drafts on the map --------------------------------------------------------------------------

        private string draftKey = "";

        private void UpdateDraftOverlay(DynamicMap map)
        {
            var set = new OverlaySet();
            OverlayParser.ParseColor(color, out var r, out var g, out var b);
            var cur = cursorWorld;
            if (first.HasValue && cur.HasValue && RailOpen)
            {
                var a = first.Value;
                if (Current == Tool.Bra)
                {
                    set.Lines.Add(new OverlayLine { Pts = new[] { (float)a.x, (float)a.z, (float)cur.Value.x, (float)cur.Value.z }, R = r, G = g, B = b, A = 0.8f, Arrow = true, Dash = 300 });
                    set.Labels.Add(new OverlayLabel { Text = DrawRender.BraText(a.x, a.z, null, cur.Value.x, cur.Value.z, null, Metric), X = (float)cur.Value.x, Z = (float)cur.Value.z, R = r, G = g, B = b, Size = 11, DyPx = 14 });
                }
                else if (Current == Tool.Circle)
                {
                    var rad = Math.Sqrt(Sq(cur.Value.x - a.x) + Sq(cur.Value.z - a.z));
                    if (rad > 10)
                    {
                        set.Lines.Add(new OverlayLine { Pts = DrawRender.Ellipse(a.x, a.z, rad, rad, 0).Select(v => (float)v).ToArray(), Closed = true, R = r, G = g, B = b, A = 0.8f, Dash = 300 });
                        set.Labels.Add(new OverlayLabel { Text = NavState.Dist(rad, Metric), X = (float)a.x, Z = (float)a.z, R = r, G = g, B = b, Size = 11 });
                    }
                }
            }
            if (stroke.Count >= 2)
            {
                var pts = stroke.Select(v => (float)v).ToList();
                if (Current == Tool.Line && cur.HasValue) { pts.Add((float)cur.Value.x); pts.Add((float)cur.Value.z); }
                if (pts.Count >= 4) set.Lines.Add(new OverlayLine { Pts = pts.ToArray(), R = r, G = g, B = b, A = 0.85f, Dash = Current == Tool.Line ? 300 : 0 });
            }
            if (noteAt.HasValue) set.Labels.Add(new OverlayLabel { Text = noteText.Length > 0 ? noteText + "▏" : "▏", X = (float)noteAt.Value.x, Z = (float)noteAt.Value.z, R = r, G = g, B = b });
            var key = set.Count == 0 ? "" : string.Join("|", set.Lines.Select(l => string.Join(",", l.Pts.Select(v => Mathf.Round(v / 20))))) + set.Labels.Select(l => l.Text).Aggregate("", (x, y) => x + y);
            if (key == draftKey) return;
            draftKey = key;
            draftOverlay.Set(set);
        }

        // ---- IMGUI ----------------------------------------------------------------------------------------

        private GUIStyle? cell, strip, small;

        public void OnGUI()
        {
            if (!MapOpen) return;
            cell ??= new GUIStyle(GUI.skin.button) { fontSize = 15, fontStyle = FontStyle.Bold };
            strip ??= new GUIStyle(GUI.skin.box) { alignment = TextAnchor.MiddleLeft, fontSize = 13, wordWrap = false, normal = { textColor = Color.white } };
            small ??= new GUIStyle(GUI.skin.button) { fontSize = 12 };

            if (ui.Ready) { DrawNoteField(); return; } // the game-styled UI is showing
            // "Tools" button just outside the map's top-left corner.
            var btn = new Rect(mapRect.x, Mathf.Max(0, mapRect.y - 26), 64, 24);
            if (GUI.Button(btn, RailOpen ? "Tools ▾" : "Tools ▸", small)) { RailOpen = !RailOpen; if (!RailOpen) ClearDraft(); }
            if (!RailOpen) { railRect = stripRect = Rect.zero; DrawNoteField(); return; }

            // Rail: left of the map, inside it when there's no room.
            const float w = 92, cw = 44;
            var x = mapRect.x - w - 6 >= 0 ? mapRect.x - w - 6 : mapRect.x + 4;
            railRect = new Rect(x, mapRect.y, w, 4 * (cw + 4) + 30 + 2 * 26 + 80);
            GUI.Box(railRect, GUIContent.none);
            for (var i = 1; i <= 8; i++)
            {
                var r = new Rect(x + 2 + ((i - 1) % 2) * (cw + 2), mapRect.y + 2 + ((i - 1) / 2) * (cw + 4), cw, cw);
                var on = Current == (Tool)i;
                var old = GUI.backgroundColor;
                if (on) GUI.backgroundColor = new Color(0.2f, 1f, 0.3f);
                if (GUI.Button(r, new GUIContent(ToolShort[i], $"{i}: {ToolNames[i]}"), cell)) Pick(on ? Tool.None : (Tool)i);
                GUI.backgroundColor = old;
            }
            var y = mapRect.y + 4 * (cw + 4) + 4;
            // swatches + my colours
            var all = Swatches.Concat(MyColors()).ToList();
            for (var i = 0; i < all.Count; i++)
            {
                var r = new Rect(x + 2 + (i % 4) * 22, y + (i / 4) * 22, 20, 20);
                OverlayParser.ParseColor(all[i], out var cr, out var cg, out var cb);
                var old = GUI.backgroundColor;
                GUI.backgroundColor = new Color(cr, cg, cb);
                if (GUI.Button(r, all[i] == color ? "●" : "", small))
                {
                    if (Event.current.button == 1 && i >= Swatches.Length) RemoveColor(all[i]);
                    else color = all[i];
                }
                GUI.backgroundColor = old;
            }
            y += ((all.Count + 3) / 4) * 22 + 2;
            if (GUI.Button(new Rect(x + 2, y, 42, 22), "+", small)) pickerOpen = !pickerOpen;
            if (GUI.Button(new Rect(x + 46, y, 42, 22), "Clear", small)) link.Mine.Clear();
            y += 24;
            if (GUI.Button(new Rect(x + 2, y, 42, 22), "↶", small)) link.Mine.Undo();
            if (GUI.Button(new Rect(x + 46, y, 42, 22), "↷", small)) link.Mine.Redo();
            y += 24;
            SharedNew = GUI.Toggle(new Rect(x + 2, y, w - 4, 20), SharedNew, " Shared");
            railRect.height = y + 24 - railRect.y;

            if (pickerOpen) DrawPicker(new Vector2(mapRect.x + 4, mapRect.y + 4));
            else pickerRect = Rect.zero;

            // Strip above the map: tool name, what the next click does, its buttons.
            var sy = mapRect.y - 26 >= 0 ? mapRect.y - 26 : mapRect.y + 2;
            stripRect = new Rect(btn.xMax + 6, sy, Mathf.Min(620, mapRect.width - 80), 24);
            GUILayout.BeginArea(stripRect);
            GUILayout.BeginHorizontal();
            var msg = message != null && Time.unscaledTime < messageUntil ? message : Hint();
            var oldC = GUI.contentColor;
            if (message != null && Time.unscaledTime < messageUntil) GUI.contentColor = new Color(1f, 0.75f, 0.2f);
            GUILayout.Label($"{ToolNames[(int)Current]}: {msg}", strip, GUILayout.ExpandWidth(true), GUILayout.Height(22));
            GUI.contentColor = oldC;
            if (Current == Tool.Circle)
                foreach (var n in new[] { 0f, 5f, 10f, 20f })
                    if (GUILayout.Toggle(Math.Abs(presetRadiusUnits - n) < 0.01f, n == 0 ? "drag" : n + (Metric ? "km" : "nm"), small, GUILayout.Width(48))) presetRadiusUnits = n;
            if (Current == Tool.Waypoint && link.Nav.Route != null)
            {
                if (GUILayout.Button("Skip", small, GUILayout.Width(50))) link.Nav.Skip();
                if (GUILayout.Button("Restart", small, GUILayout.Width(64))) link.Nav.Restart();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            if (!string.IsNullOrEmpty(GUI.tooltip)) GUI.Label(new Rect(railRect.xMax + 4, railRect.y, 160, 22), GUI.tooltip, strip);
            DrawNoteField();
        }

        private string Hint()
        {
            switch (Current)
            {
                case Tool.Bra: return first.HasValue ? "click the other end (on a unit: follows it)" : "click where to measure from (1 twice = from your aircraft)";
                case Tool.Circle: return presetRadiusUnits > 0 ? "click the centre" : first.HasValue ? "click the edge" : "press on the centre and drag out, or click centre then edge";
                case Tool.Text: return "click where the note goes (on a unit: it tags it)";
                case Tool.Pen: return "press and drag to draw";
                case Tool.Waypoint: return link.Nav.Route == null ? "click to start a route" : $"click to add waypoint {link.Nav.Route.Wps.Count} · next: {Math.Min(link.Nav.Next, link.Nav.Route.Wps.Count - 1)}";
                case Tool.Eraser: return "click one of your drawings to delete it";
                case Tool.Recolour: return "click one of your drawings to give it the picked colour";
                case Tool.Line: return stroke.Count == 0 ? "click points; right click to finish (arrow)" : "click the next point; right click to finish";
                default: return "pick a tool (1–8)";
            }
        }

        private void DrawNoteField()
        {
            if (!noteAt.HasValue || Map == null) return;
            var s = ToScreen(Map, noteAt.Value.x, noteAt.Value.z);
            var r = new Rect(s.x + 10, Screen.height - s.y - 14, 240, 28);
            var e = Event.current;
            if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)) { CommitNote(); e.Use(); return; }
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { CancelNote(); e.Use(); return; }
            noteStyle ??= NoteStyle();
            GUI.SetNextControlName("nopl-note");
            noteText = GUI.TextField(r, noteText, DrawingBook.MaxText, noteStyle);
            if (focusNote) { GUI.FocusControl("nopl-note"); focusNote = false; }
        }

        private GUIStyle? noteStyle;

        /// <summary>Dark box with the theme's green text, like the game's chat field.</summary>
        private static GUIStyle NoteStyle()
        {
            var bg = new Texture2D(1, 1);
            bg.SetPixel(0, 0, new Color(0.02f, 0.04f, 0.05f, 0.92f));
            bg.Apply();
            var green = NuclearOption.UIStyleSystem.ThemeManager.Active != null ? NuclearOption.UIStyleSystem.ThemeManager.Active.ColorTheme.AllClear : Color.green;
            var s = new GUIStyle(GUI.skin.textField) { fontSize = 15, padding = new RectOffset(6, 6, 3, 3) };
            s.normal.background = s.focused.background = s.hover.background = s.active.background = bg;
            s.normal.textColor = s.focused.textColor = s.hover.textColor = s.active.textColor = green;
            return s;
        }

        private void DrawPicker(Vector2 at)
        {
            pickerRect = new Rect(at.x, at.y, 200, 120);
            GUI.Box(pickerRect, "Colour");
            hue = GUI.HorizontalSlider(new Rect(at.x + 8, at.y + 26, 184, 16), hue, 0, 1);
            sat = GUI.HorizontalSlider(new Rect(at.x + 8, at.y + 48, 184, 16), sat, 0, 1);
            val = GUI.HorizontalSlider(new Rect(at.x + 8, at.y + 70, 184, 16), val, 0.2f, 1);
            var c = Color.HSVToRGB(hue, sat, val);
            var old = GUI.backgroundColor;
            GUI.backgroundColor = c;
            GUI.Box(new Rect(at.x + 8, at.y + 92, 60, 22), "");
            GUI.backgroundColor = old;
            if (GUI.Button(new Rect(at.x + 76, at.y + 92, 56, 22), "Add"))
            {
                var hex = "#" + ColorUtility.ToHtmlStringRGB(c).ToLowerInvariant();
                var mine = MyColors().Where(x => x != hex).ToList();
                mine.Add(hex);
                customColors.Value = string.Join(",", mine.Skip(Math.Max(0, mine.Count - 6)));
                color = hex;
                pickerOpen = false;
            }
            if (GUI.Button(new Rect(at.x + 136, at.y + 92, 56, 22), "Close")) pickerOpen = false;
        }

        private IEnumerable<string> MyColors() =>
            customColors.Value.Split(',').Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length == 7 && s[0] == '#').Take(6);

        private void RemoveColor(string hex) => customColors.Value = string.Join(",", MyColors().Where(x => x != hex));

        public void Dispose()
        {
            ui.Destroy();
            BlockKeyboard(false);
            ReleaseMouse();
            draftOverlay.Dispose();
        }
    }

    /// <summary>While a drawing tool is active, the map's own click-select and unit-icon clicks wait.</summary>
    [HarmonyPatch]
    internal static class MapToolPatches
    {
        [HarmonyPrefix, HarmonyPatch(typeof(DynamicMap), "SelectFromMap")]
        private static bool NoSelect() => !MapTools.Capturing;

        [HarmonyPrefix, HarmonyPatch(typeof(UnitMapIcon), nameof(UnitMapIcon.ClickIcon))]
        private static bool NoUnitClick() => !MapTools.Capturing;

        [HarmonyPrefix, HarmonyPatch(typeof(AirbaseMapIcon), nameof(AirbaseMapIcon.ClickIcon))]
        private static bool NoAirbaseClick() => !MapTools.Capturing;
    }
}
