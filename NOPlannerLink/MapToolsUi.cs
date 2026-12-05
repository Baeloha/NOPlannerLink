using System;
using System.Collections.Generic;
using System.Linq;
using NuclearOption.UIStyleSystem;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace NOPlannerLink
{
    /// <summary>Click handler for the UI we build out of the game's own buttons.</summary>
    internal sealed class UiClick : MonoBehaviour, IPointerClickHandler
    {
        public Action<PointerEventData.InputButton>? OnClick;
        public void OnPointerClick(PointerEventData e) => OnClick?.Invoke(e.button);
    }

    /// <summary>
    /// The drawing tools' look on the full map, built from the game's own map option buttons
    /// (<see cref="MapOptions_ToggleButton"/>: image + TextMeshPro label, theme green when on, grey when off):
    /// a TOOLS button next to the game's map buttons, and a rail of the same buttons beside the map with the tools,
    /// colours, undo / redo / clear and a SHARED tickbox. If the game's buttons can't be found it reports false and
    /// <see cref="MapTools"/> keeps its plain fallback.
    /// </summary>
    internal sealed class MapToolsUi
    {
        private readonly MapTools tools;
        private GameObject? template;
        private GameObject? toolsButton, rail, strip, palette;
        private readonly List<(GameObject go, int tool)> toolButtons = new List<(GameObject, int)>();
        private readonly List<(GameObject go, string hex)> swatches = new List<(GameObject, string)>();
        private GameObject? sharedBox, sharedTick, sharedButton;
        private TextMeshProUGUI? stripText;
        private readonly List<GameObject> stripButtons = new List<GameObject>();
        private string stripFor = "";
        private DynamicMap? builtFor;
        private bool failedLogged;
        private float nextTry;
        /// <summary>Path (inside the button) of the image the game's toggle colours; null = the button's own Image.</summary>
        private string? togglePath;
        private readonly Dictionary<GameObject, Image?> toggleImage = new Dictionary<GameObject, Image?>();
        private static readonly System.Reflection.FieldInfo? FImage = HarmonyLib.AccessTools.Field(typeof(MapOptions_ToggleButton), "image");

        public MapToolsUi(MapTools tools) { this.tools = tools; }

        public bool Ready => toolsButton != null && rail != null;

        private static Color On => ThemeManager.Active != null && ThemeManager.Active.ColorTheme != null ? ThemeManager.Active.ColorTheme.AllClear : Color.green;
        private static readonly Color Off = Color.grey;

        /// <summary>Build (once per map) from the game's buttons. Returns false when there's nothing to copy.</summary>
        public bool Ensure(DynamicMap map)
        {
            if (Ready && ReferenceEquals(builtFor, map) && toolsButton != null) return true;
            if (Time.unscaledTime < nextTry) return false;
            nextTry = Time.unscaledTime + 2;
            Destroy();
            var buttons = UnityEngine.Object.FindObjectsOfType<MapOptions_ToggleButton>(true);
            var t = buttons.FirstOrDefault(b => b != null && b.GetComponentInChildren<TextMeshProUGUI>(true) != null && b.transform.parent != null);
            if (t == null)
            {
                if (!failedLogged) { failedLogged = true; Plugin.Log?.LogWarning("Drawing tools: the game's map buttons weren't found; using the plain tool rail."); }
                return false;
            }
            template = t.gameObject;
            builtFor = map;
            togglePath = FImage?.GetValue(t) is Image ti && ti != null ? PathIn(template.transform, ti.transform) : null;
            Plugin.Log?.LogInfo($"Drawing tools: styled like '{template.name}' under '{template.transform.parent.name}' ({buttons.Length} map buttons)");

            // TOOLS: next to the game's own map buttons (same parent, so its layout places it).
            toolsButton = Clone(template.transform.parent, "TOOLS", b => tools.ToggleRail());
            toolsButton.name = "NOPlannerToolsButton";
            toolsButton.transform.SetAsLastSibling();
            PlaceBeside(toolsButton, buttons.Where(b => b != null && b.transform.parent == template.transform.parent).Select(b => (RectTransform)b.transform).ToList());

            // Rail beside the map.
            var canvas = map.maximizedMapCanvas != null ? map.maximizedMapCanvas.transform : template.transform.root;
            rail = Panel(canvas, "NOPlannerToolRail", vertical: true);
            for (var i = 1; i <= 8; i++)
            {
                var tool = i;
                var go = Clone(rail.transform, $"{i}  {MapTools.ToolLabel(tool)}", b => tools.PickFromUi(tool));
                toolButtons.Add((go, tool));
            }
            // colours
            var colours = Panel(rail.transform, "colours", vertical: false, grid: true);
            colours.name = "NOPlannerColours";
            RebuildSwatches(colours.transform);
            // undo / redo / clear
            var row = Panel(rail.transform, "edit", vertical: false);
            Clone(row.transform, "UNDO", b => tools.Undo(), small: true);
            Clone(row.transform, "REDO", b => tools.Redo(), small: true);
            Clone(rail.transform, "CLEAR MINE", b => tools.ClearMine());
            // SHARED tickbox: ticked = shared with my side, unticked = private.
            sharedButton = Clone(rail.transform, "     SHARED", b => tools.SetShared(!tools.SharedNew));
            sharedBox = Box(sharedButton.transform, 14, Color.white, 6);
            sharedTick = Box(sharedBox.transform, 8, On, 0);
            ((RectTransform)sharedTick.transform).anchoredPosition = Vector2.zero;

            // Strip above the map: what the tool does + its buttons.
            strip = Panel(canvas, "NOPlannerToolStrip", vertical: false);
            var label = template.GetComponentInChildren<TextMeshProUGUI>(true);
            var tgo = new GameObject("hint", typeof(RectTransform));
            tgo.transform.SetParent(strip.transform, false);
            stripText = tgo.AddComponent<TextMeshProUGUI>();
            stripText.font = label.font;
            stripText.fontSize = label.fontSize;
            stripText.color = On;
            stripText.enableWordWrapping = false;
            stripText.raycastTarget = false;
            tgo.AddComponent<LayoutElement>().minWidth = 360;
            Update(map);
            return true;
        }

        private static string? PathIn(Transform root, Transform t)
        {
            if (t == root) return "";
            var parts = new List<string>();
            for (var x = t; x != null && x != root; x = x.parent) parts.Insert(0, x.name);
            return string.Join("/", parts);
        }

        /// <summary>Without a layout group, put TOOLS after the last of the game's buttons (along their row or column).</summary>
        private static void PlaceBeside(GameObject go, List<RectTransform> siblings)
        {
            var parent = go.transform.parent;
            if (parent.GetComponent<LayoutGroup>() != null || siblings.Count == 0) return;
            var rt = (RectTransform)go.transform;
            var xs = siblings.Select(s => s.anchoredPosition.x).ToList();
            var ys = siblings.Select(s => s.anchoredPosition.y).ToList();
            if (xs.Max() - xs.Min() >= ys.Max() - ys.Min())
            {
                var last = siblings.OrderBy(s => s.anchoredPosition.x).Last();
                rt.anchoredPosition = last.anchoredPosition + new Vector2(last.rect.width + 6, 0);
            }
            else
            {
                var last = siblings.OrderBy(s => s.anchoredPosition.y).First();
                rt.anchoredPosition = last.anchoredPosition - new Vector2(0, last.rect.height + 6);
            }
        }

        private GameObject Panel(Transform parent, string name, bool vertical, bool grid = false)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var bg = go.GetComponent<Image>();
            bg.color = parent == rail?.transform ? new Color(0, 0, 0, 0) : new Color(0.02f, 0.04f, 0.05f, 0.85f);
            if (grid)
            {
                var g = go.AddComponent<GridLayoutGroup>();
                g.cellSize = new Vector2(22, 22);
                g.spacing = new Vector2(4, 4);
                g.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
                g.constraintCount = 6;
            }
            else if (vertical)
            {
                var v = go.AddComponent<VerticalLayoutGroup>();
                v.spacing = 4;
                v.padding = new RectOffset(6, 6, 6, 6);
                v.childControlWidth = v.childForceExpandWidth = true;
                v.childControlHeight = false;
            }
            else
            {
                var h = go.AddComponent<HorizontalLayoutGroup>();
                h.spacing = 4;
                h.padding = new RectOffset(4, 4, 2, 2);
                h.childControlWidth = h.childControlHeight = false;
                h.childAlignment = TextAnchor.MiddleLeft;
            }
            var fit = go.AddComponent<ContentSizeFitter>();
            fit.horizontalFit = fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var rt = (RectTransform)go.transform;
            rt.pivot = new Vector2(0, 1);
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            return go;
        }

        /// <summary>A copy of the game's map button with our text and click (its own toggle script removed).</summary>
        private GameObject Clone(Transform parent, string text, Action<PointerEventData.InputButton> onClick, bool small = false)
        {
            var go = UnityEngine.Object.Instantiate(template!, parent, false);
            go.SetActive(true);
            var own = go.GetComponent<MapOptions_ToggleButton>();
            if (own != null) UnityEngine.Object.DestroyImmediate(own);
            go.name = "NOPlanner " + text.Trim();
            var label = go.GetComponentInChildren<TextMeshProUGUI>(true);
            if (label != null)
            {
                label.text = text;
                label.enableWordWrapping = false;
            }
            var rt = (RectTransform)go.transform;
            if (parent != template!.transform.parent)
            {
                var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
                le.preferredWidth = small ? 72 : 150;
                le.preferredHeight = Mathf.Max(24, rt.rect.height);
                rt.sizeDelta = new Vector2(small ? 72 : 150, Mathf.Max(24, rt.rect.height));
            }
            foreach (var img in go.GetComponentsInChildren<Image>(true)) img.raycastTarget = true;
            toggleImage[go] = togglePath == null ? null : togglePath.Length == 0 ? go.GetComponent<Image>() : go.transform.Find(togglePath)?.GetComponent<Image>();
            go.AddComponent<UiClick>().OnClick = onClick;
            SetOn(go, false);
            return go;
        }

        private static GameObject Box(Transform parent, float size, Color c, float left)
        {
            var go = new GameObject("box", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.sizeDelta = new Vector2(size, size);
            if (left > 0)
            {
                rt.anchorMin = rt.anchorMax = new Vector2(0, 0.5f);
                rt.pivot = new Vector2(0, 0.5f);
                rt.anchoredPosition = new Vector2(left, 0);
                // an outline box: a dark inner square leaves a thin border
                var inner = new GameObject("inner", typeof(RectTransform), typeof(Image));
                inner.transform.SetParent(go.transform, false);
                ((RectTransform)inner.transform).sizeDelta = new Vector2(size - 3, size - 3);
                var ii = inner.GetComponent<Image>();
                ii.color = new Color(0.02f, 0.04f, 0.05f, 1);
                ii.raycastTarget = false;
            }
            var img = go.GetComponent<Image>();
            img.color = c;
            img.raycastTarget = false;
            return go;
        }

        /// <summary>Like the game's toggle: its indicator image and label turn theme green (on) or grey (off).</summary>
        private void SetOn(GameObject go, bool on)
        {
            var c = on ? On : Off;
            if (toggleImage.TryGetValue(go, out var img) && img != null) img.color = c;
            var label = go.GetComponentInChildren<TextMeshProUGUI>(true);
            if (label != null) label.color = c;
        }

        private void RebuildSwatches(Transform grid)
        {
            foreach (var s in swatches) UnityEngine.Object.Destroy(s.go);
            swatches.Clear();
            foreach (var hex in tools.AllColours())
            {
                var h = hex;
                var go = new GameObject("swatch", typeof(RectTransform), typeof(Image));
                go.transform.SetParent(grid, false);
                Core.OverlayParser.ParseColor(h, out var r, out var g, out var b);
                go.GetComponent<Image>().color = new Color(r, g, b);
                go.AddComponent<Outline>().effectDistance = new Vector2(2, -2);
                go.AddComponent<UiClick>().OnClick = btn => { if (btn == PointerEventData.InputButton.Right) tools.RemoveColour(h); else tools.SetColour(h); };
                swatches.Add((go, h));
            }
            // "+": a palette of more colours to add as my own
            var plus = new GameObject("add", typeof(RectTransform), typeof(Image));
            plus.transform.SetParent(grid, false);
            plus.GetComponent<Image>().color = new Color(0.02f, 0.04f, 0.05f, 1);
            plus.AddComponent<Outline>().effectColor = Off;
            var pl = new GameObject("t", typeof(RectTransform));
            pl.transform.SetParent(plus.transform, false);
            var pt = pl.AddComponent<TextMeshProUGUI>();
            var font = template!.GetComponentInChildren<TextMeshProUGUI>(true);
            if (font != null) pt.font = font.font;
            pt.text = "+";
            pt.fontSize = 18;
            pt.alignment = TextAlignmentOptions.Center;
            pt.color = On;
            pt.raycastTarget = false;
            ((RectTransform)pl.transform).sizeDelta = new Vector2(22, 22);
            plus.AddComponent<UiClick>().OnClick = _ => TogglePalette();
            swatches.Add((plus, ""));
        }

        private static readonly string[] PaletteColours =
        {
            "#ff0000", "#ff7f00", "#ffbf00", "#bfff00", "#00ff7f", "#00ffbf", "#00bfff", "#007fff",
            "#4040ff", "#7f00ff", "#bf00ff", "#ff00bf", "#ff7f9f", "#a0522d", "#808080", "#000000",
        };

        private void TogglePalette()
        {
            if (palette != null) { UnityEngine.Object.Destroy(palette); palette = null; return; }
            palette = Panel(rail!.transform.parent, "NOPlannerPalette", vertical: false, grid: true);
            palette.GetComponent<GridLayoutGroup>().constraintCount = 8;
            palette.GetComponent<Image>().color = new Color(0.02f, 0.04f, 0.05f, 0.95f);
            palette.GetComponent<GridLayoutGroup>().padding = new RectOffset(6, 6, 6, 6);
            foreach (var hex in PaletteColours)
            {
                var h = hex;
                var go = new GameObject("c", typeof(RectTransform), typeof(Image));
                go.transform.SetParent(palette.transform, false);
                Core.OverlayParser.ParseColor(h, out var r, out var g, out var b);
                go.GetComponent<Image>().color = new Color(r, g, b);
                go.AddComponent<UiClick>().OnClick = _ =>
                {
                    tools.AddColour(h);
                    TogglePalette();
                };
            }
            var prt = (RectTransform)palette.transform;
            var rrt = (RectTransform)rail.transform;
            prt.position = rrt.position + new Vector3(rrt.rect.width + 8, 0, 0);
        }

        /// <summary>Every frame while the full map is open: placement, which tool is lit, the hint.</summary>
        public void Update(DynamicMap map)
        {
            if (!Ready) return;
            SetOn(toolsButton!, tools.RailOpen);
            rail!.SetActive(tools.RailOpen);
            strip!.SetActive(tools.RailOpen);
            if (!tools.RailOpen)
            {
                if (palette != null) { UnityEngine.Object.Destroy(palette); palette = null; }
                return;
            }
            // Place the rail left of the map (inside it when there's no room) and the strip above it.
            var corners = new Vector3[4];
            map.mapBackground.rectTransform.GetWorldCorners(corners); // 0 bottom-left, 1 top-left, 2 top-right
            var rrt = (RectTransform)rail.transform;
            var w = rrt.rect.width * rrt.lossyScale.x;
            var left = corners[1].x - w - 8 >= 0 ? corners[1].x - w - 8 : corners[1].x + 6;
            rrt.position = new Vector3(left, corners[1].y, corners[1].z);
            var srt = (RectTransform)strip.transform;
            var h = srt.rect.height * srt.lossyScale.y;
            srt.position = new Vector3(corners[1].x + 4, corners[1].y + h + 4 <= Screen.height ? corners[1].y + h + 4 : corners[1].y - 4, corners[1].z);

            foreach (var (go, tool) in toolButtons) SetOn(go, (int)tools.Current == tool);
            foreach (var (go, hex) in swatches)
            {
                var o = go.GetComponent<Outline>();
                if (o != null && hex.Length > 0) o.effectColor = hex == tools.Colour ? Color.white : new Color(0, 0, 0, 0.6f);
            }
            if (swatches.Count - 1 != tools.AllColours().Count()) RebuildSwatches(swatches[0].go.transform.parent);
            SetOn(sharedButton!, tools.SharedNew);
            sharedTick!.SetActive(tools.SharedNew);
            sharedBox!.GetComponent<Image>().color = tools.SharedNew ? On : Off;

            if (stripText != null)
            {
                var (text, warn) = tools.StripText();
                stripText.text = text;
                stripText.color = warn ? new Color(1f, 0.75f, 0.2f) : On;
            }
            // Tool-specific buttons in the strip (circle sizes, route Skip / Restart).
            var want = tools.StripButtonsKey();
            if (want != stripFor)
            {
                stripFor = want;
                foreach (var b in stripButtons) UnityEngine.Object.Destroy(b);
                stripButtons.Clear();
                foreach (var (label, action) in tools.StripButtons())
                {
                    var a = action;
                    stripButtons.Add(Clone(strip.transform, label, _ => a(), small: true));
                }
            }
            foreach (var b in stripButtons)
            {
                var l = b.GetComponentInChildren<TextMeshProUGUI>(true);
                SetOn(b, l != null && tools.StripButtonOn(l.text));
            }
        }

        /// <summary>Is the mouse over the rail, the strip or the palette (so clicks there don't reach the map)?</summary>
        public bool Over(Vector2 mouse)
        {
            if (!Ready || !tools.RailOpen) return false;
            bool In(GameObject? g) => g != null && g.activeInHierarchy && RectTransformUtility.RectangleContainsScreenPoint((RectTransform)g.transform, mouse, null);
            return In(rail) || In(strip) || In(palette);
        }

        public void Destroy()
        {
            foreach (var g in new[] { toolsButton, rail, strip, palette }) if (g != null) UnityEngine.Object.Destroy(g);
            toolsButton = rail = strip = palette = null;
            toolButtons.Clear();
            toggleImage.Clear();
            swatches.Clear();
            stripButtons.Clear();
            stripFor = "";
            builtFor = null;
        }
    }
}
