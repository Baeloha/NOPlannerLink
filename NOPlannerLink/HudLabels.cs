using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using NOPlannerLink.Core;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>
    /// mod 1.7: drawings in the 3D view. The next two waypoints of my route ("WP2 4.2nm 045°"), BRA labels at their
    /// arrowheads, notes on their unit (at its altitude) or on the ground, and range circles as thin rings level
    /// with their centre (16 newest). Labels are IMGUI text placed with the main camera; rings are world-space
    /// LineRenderers. Hidden while the full map is open or when not flying.
    /// </summary>
    internal sealed class HudLabels
    {
        private const int MaxRings = 16, RingPoints = 64;
        private readonly DrawLink link;
        private readonly GameWorld world;
        private readonly MapTools tools;
        private readonly ConfigEntry<bool> showLabels, showRings, showTeam;
        private readonly List<LineRenderer> rings = new List<LineRenderer>();
        private readonly Dictionary<long, float> groundCache = new Dictionary<long, float>();
        private GameObject? ringRoot;
        private Material? ringMat;
        private GUIStyle? style;

        private struct Item { public string Text; public double X, Z; public float Y; public Color C; }
        private readonly List<Item> items = new List<Item>();
        private readonly List<(double x, double z, float y, float r, Color c)> ringList = new List<(double, double, float, float, Color)>();
        private float nextRebuild;

        public HudLabels(DrawLink link, GameWorld world, MapTools tools, ConfigFile cfg, ConfigEntry<bool> showTeam)
        {
            this.link = link;
            this.world = world;
            this.tools = tools;
            this.showTeam = showTeam;
            showLabels = cfg.Bind("HUD", "ShowLabels", true, "Show the next two waypoints, BRA labels and notes in the 3D view.");
            showRings = cfg.Bind("HUD", "ShowRings", true, "Show range circles as rings in the 3D view.");
        }

        private static bool Flying(out Aircraft? me) => GameManager.GetLocalAircraft(out me) && me != null && !me.disabled;

        private float Ground(double x, double z)
        {
            var key = ((long)Math.Round(x / 100) << 32) ^ (long)Math.Round(z / 100);
            if (groundCache.TryGetValue(key, out var h)) return h;
            var local = new GlobalPosition((float)x, 10000f, (float)z).ToLocalPosition();
            h = Physics.Raycast(local, Vector3.down, out var hit, 12000f, -1) ? hit.point.GlobalY() : 0f;
            if (groundCache.Count > 4000) groundCache.Clear();
            groundCache[key] = h;
            return h;
        }

        /// <summary>Every frame: rebuild the label list 5×/s, keep rings on the floating origin.</summary>
        public void Tick()
        {
            var visible = Flying(out var me) && !DynamicMap.mapMaximized;
            if (!visible || me == null)
            {
                if (ringRoot != null) ringRoot.SetActive(false);
                items.Clear();
                return;
            }
            if (Time.unscaledTime >= nextRebuild)
            {
                nextRebuild = Time.unscaledTime + 0.2f;
                Rebuild(me);
            }
            UpdateRings();
        }

        private void Rebuild(Aircraft me)
        {
            items.Clear();
            ringList.Clear();
            var metric = tools.Metric;
            var mp = me.GlobalPosition();
            var list = DrawRender.ResolveAll(link, world.Anchor, mine: link.ShowMine, team: showTeam.Value);
            foreach (var r in list)
            {
                OverlayParser.ParseColor(r.D.Color, out var cr, out var cg, out var cb);
                var c = new Color(cr, cg, cb, r.Author != null ? 0.7f : 1f);
                var lost = r.Lost ? " lost" : "";
                switch (r.D.Kind)
                {
                    case "note":
                    {
                        var y = r.D.AnchorAt(0) != null && r.Alts[0].HasValue ? (float)r.Alts[0]!.Value + 30 : Ground(r.Pts[0], r.Pts[1]) + 20;
                        items.Add(new Item { Text = r.D.Text + lost, X = r.Pts[0], Z = r.Pts[1], Y = y, C = c });
                        break;
                    }
                    case "bra" when r.Pts.Length >= 4:
                    {
                        var to = r.D.AnchorAt(1) != null ? r.Alts[1] : null;
                        var from = r.D.AnchorAt(0) != null ? r.Alts[0] : null;
                        var y = to.HasValue ? (float)to.Value + 30 : Ground(r.Pts[2], r.Pts[3]) + 20;
                        items.Add(new Item { Text = DrawRender.BraText(r.Pts[0], r.Pts[1], from, r.Pts[2], r.Pts[3], to, metric) + lost, X = r.Pts[2], Z = r.Pts[3], Y = y + 25, C = c });
                        break;
                    }
                    case "circle":
                        if (ringList.Count < MaxRings * 4)
                        {
                            var y = r.D.AnchorAt(0) != null && r.Alts[0].HasValue ? (float)r.Alts[0]!.Value : Ground(r.Pts[0], r.Pts[1]) + 15;
                            ringList.Add((r.Pts[0], r.Pts[1], y, (float)(r.D.Rx ?? 1000), c));
                        }
                        break;
                }
            }
            // Next two waypoints of the route I fly.
            var route = link.Nav.Route;
            if (route != null)
                for (var i = link.Nav.Next; i < route.Wps.Count && i < link.Nav.Next + 2; i++)
                {
                    var (x, z) = link.Nav.Pos(i, id => { var a = world.Anchor(id); return a.Gone || a.Lost ? ((double, double)?)null : (a.X, a.Z); });
                    var w = route.Wps[i];
                    var y = w.AltRef == "AGL" ? Ground(x, z) + (float)w.Alt : (float)Math.Max(w.Alt, Ground(x, z) + 30);
                    var dist = Math.Sqrt((x - mp.x) * (x - mp.x) + (z - mp.z) * (z - mp.z));
                    OverlayParser.ParseColor(route.Color, out var cr, out var cg, out var cb);
                    items.Add(new Item { Text = NavState.WpLabel(w.Label, dist, NavState.Bearing(mp.x, mp.z, x, z), metric), X = x, Z = z, Y = y, C = new Color(cr, cg, cb, i == link.Nav.Next ? 1f : 0.6f) });
                }
            // Rings: the newest ones.
            if (ringList.Count > MaxRings) ringList.RemoveRange(0, ringList.Count - MaxRings);
            if (!showLabels.Value) items.Clear();
            if (!showRings.Value) ringList.Clear();
        }

        private void UpdateRings()
        {
            if (ringList.Count == 0) { if (ringRoot != null) ringRoot.SetActive(false); return; }
            if (ringRoot == null)
            {
                ringRoot = new GameObject("NOPlannerRings");
                UnityEngine.Object.DontDestroyOnLoad(ringRoot);
                ringMat = new Material(Shader.Find("Sprites/Default"));
            }
            ringRoot.SetActive(true);
            while (rings.Count < ringList.Count)
            {
                var go = new GameObject("ring");
                go.transform.SetParent(ringRoot.transform, false);
                var lr = go.AddComponent<LineRenderer>();
                lr.useWorldSpace = true;
                lr.loop = true;
                lr.positionCount = RingPoints;
                lr.material = ringMat;
                lr.widthMultiplier = 6f;
                lr.numCapVertices = 0;
                rings.Add(lr);
            }
            var pts = new Vector3[RingPoints];
            for (var i = 0; i < rings.Count; i++)
            {
                var lr = rings[i];
                if (i >= ringList.Count) { lr.enabled = false; continue; }
                var (x, z, y, r, c) = ringList[i];
                for (var k = 0; k < RingPoints; k++)
                {
                    var a = k * 2 * Mathf.PI / RingPoints;
                    pts[k] = new GlobalPosition((float)x + r * Mathf.Cos(a), y, (float)z + r * Mathf.Sin(a)).ToLocalPosition();
                }
                lr.SetPositions(pts);
                // Wider far away so a ring stays visible from the cockpit.
                var cam = Camera.main;
                lr.widthMultiplier = cam != null ? Mathf.Clamp(Vector3.Distance(cam.transform.position, pts[0]) * 0.002f, 2f, 60f) : 6f;
                lr.startColor = lr.endColor = new Color(c.r, c.g, c.b, 0.8f * c.a);
                lr.enabled = true;
            }
        }

        public void OnGUI()
        {
            if (items.Count == 0) return;
            var cam = Camera.main;
            if (cam == null) return;
            style ??= new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.LowerCenter };
            var stack = new Dictionary<long, int>();
            foreach (var it in items)
            {
                var sp = cam.WorldToScreenPoint(new GlobalPosition((float)it.X, it.Y, (float)it.Z).ToLocalPosition());
                if (sp.z <= 0) continue;
                // Labels on one point stack downward.
                var key = ((long)Math.Round(it.X / 50) << 32) ^ (long)Math.Round(it.Z / 50);
                stack.TryGetValue(key, out var n);
                stack[key] = n + 1;
                var r = new Rect(sp.x - 110, Screen.height - sp.y - 22 + n * 16, 220, 20);
                var old = GUI.color;
                GUI.color = new Color(0, 0, 0, 0.8f * it.C.a);
                GUI.Label(new Rect(r.x + 1, r.y + 1, r.width, r.height), it.Text, style);
                GUI.color = it.C;
                GUI.Label(r, it.Text, style);
                GUI.color = old;
            }
        }

        public void Dispose()
        {
            if (ringRoot != null) UnityEngine.Object.Destroy(ringRoot);
            ringRoot = null;
            rings.Clear();
        }
    }
}
