using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NOPlannerLink.Core
{
    /// <summary>Where an anchored point's unit is, as my side knows it.</summary>
    public struct AnchorPos
    {
        /// <summary>Destroyed (or gone from the game): the drawing goes.</summary>
        public bool Gone;
        /// <summary>My side lost track of it: the point stays where it was last known, marked "lost".</summary>
        public bool Lost;
        public double X, Z;
        public double? Alt;

        public static AnchorPos At(double x, double z, double? alt = null) => new AnchorPos { X = x, Z = z, Alt = alt };
        public static readonly AnchorPos LostPos = new AnchorPos { Lost = true };
        public static readonly AnchorPos GonePos = new AnchorPos { Gone = true };
    }

    /// <summary>One drawing with its anchored points resolved (for the map and the 3D view).</summary>
    public sealed class ResolvedDrawing
    {
        public Drawing D = null!;
        public double[] Pts = new double[0];
        public double?[] Alts = new double?[0];
        public bool Lost;
        /// <summary>Teammate's name, or null for mine.</summary>
        public string? Author;
    }

    /// <summary>
    /// Turns my drawings, my teammates' and my nav route into what the in-game map draws (an <see cref="OverlaySet"/>),
    /// with anchored points resolved through the game. Pure (tested); the plugin rebuilds the map overlay only when
    /// <see cref="Key"/> changes.
    /// </summary>
    public static class DrawRender
    {
        public const int CircleSegments = 48, MaxPenPointsDrawn = 200;

        /// <summary>Resolve anchors; drawings on destroyed units are dropped. Lost points keep their last position.</summary>
        public static ResolvedDrawing? Resolve(Drawing d, Func<string, AnchorPos> anchor, string? author = null)
        {
            var r = new ResolvedDrawing { D = d, Pts = (double[])d.Pts.Clone(), Alts = new double?[d.PointCount], Author = author };
            if (d.Anchors == null) return r;
            for (var i = 0; i < d.PointCount; i++)
            {
                var id = d.AnchorAt(i);
                if (id == null) continue;
                var a = anchor(id);
                if (a.Gone) return null;
                if (a.Lost) { r.Lost = true; continue; }
                r.Pts[2 * i] = a.X;
                r.Pts[2 * i + 1] = a.Z;
                r.Alts[i] = a.Alt;
            }
            return r;
        }

        public static List<ResolvedDrawing> ResolveAll(DrawLink link, Func<string, AnchorPos> anchor, bool mine, bool team)
        {
            var list = new List<ResolvedDrawing>();
            if (mine)
                foreach (var d in link.Mine.Live)
                {
                    var r = Resolve(d, anchor);
                    if (r != null) list.Add(r);
                }
            if (team)
                foreach (var a in link.Team)
                    foreach (var d in a.Items)
                    {
                        var r = Resolve(d, anchor, a.Name);
                        if (r != null) list.Add(r);
                    }
            return list;
        }

        /// <summary>
        /// Change key: content revisions + resolved positions (rounded to 25 m) + nav progress + my position
        /// (200 m, for the line to the next waypoint and BRAs from me).
        /// </summary>
        public static string Key(List<ResolvedDrawing> list, NavState nav, (double x, double z)? me, bool metric)
        {
            var sb = new StringBuilder(256);
            sb.Append(metric ? 'm' : 'i');
            foreach (var r in list)
            {
                sb.Append(r.D.Id).Append(':').Append(r.D.Rev).Append(r.Lost ? 'L' : '-').Append(r.Author != null ? 't' : 'm');
                if (r.D.Anchors != null)
                    for (var i = 0; i < r.Pts.Length; i++) sb.Append(',').Append(Math.Round(r.Pts[i] / 25).ToString(CultureInfo.InvariantCulture));
                for (var i = 0; i < r.Alts.Length; i++) if (r.Alts[i].HasValue) sb.Append('a').Append(Math.Round(r.Alts[i]!.Value / 30).ToString(CultureInfo.InvariantCulture));
                sb.Append(';');
            }
            sb.Append("nav").Append(nav.Version).Append('/').Append(nav.Route?.Wps.Count ?? -1);
            if (me.HasValue) sb.Append("@").Append(Math.Round(me.Value.x / 200).ToString(CultureInfo.InvariantCulture)).Append(',').Append(Math.Round(me.Value.z / 200).ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static OverlaySet Build(List<ResolvedDrawing> list, NavState nav, (double x, double z, double alt)? me, bool metric, Func<string, AnchorPos>? anchor = null)
        {
            var set = new OverlaySet();
            foreach (var r in list) Add(set, r, metric);
            AddNav(set, nav, me, metric, anchor);
            return set;
        }

        private static void Add(OverlaySet set, ResolvedDrawing r, bool metric)
        {
            var d = r.D;
            OverlayParser.ParseColor(d.Color, out var cr, out var cg, out var cb);
            float a = r.Author != null ? 0.55f : 1f;
            var lost = r.Lost ? " lost" : "";
            var by = r.Author != null ? " · " + r.Author : "";
            OverlayLine Line(double[] pts, bool closed = false, bool arrow = false, float width = 2) =>
                new OverlayLine { Pts = pts.Select(v => (float)v).ToArray(), R = cr, G = cg, B = cb, A = a, Closed = closed, Arrow = arrow, Width = width, Dash = r.Author != null ? 400 : 0 };
            OverlayLabel Label(string text, double x, double z, float size = 12, float dy = 0) =>
                new OverlayLabel { Text = text, X = (float)x, Z = (float)z, R = cr, G = cg, B = cb, A = a, Size = size, DyPx = dy };

            switch (d.Kind)
            {
                case "note":
                    set.Labels.Add(Label(d.Text + lost + by, r.Pts[0], r.Pts[1], 12, r.D.AnchorAt(0) != null ? 14 : 0));
                    break;
                case "circle":
                case "oval":
                {
                    var rx = d.Rx ?? 1000;
                    var rz = d.Rz ?? rx;
                    set.Lines.Add(Line(Ellipse(r.Pts[0], r.Pts[1], rx, d.Kind == "oval" ? rz : rx, d.Kind == "oval" ? d.Rot ?? 0 : 0), closed: true));
                    var name = d.Text.Length > 0 ? d.Text : d.Kind == "circle" ? NavState.Dist(rx, metric) : "";
                    if (name.Length > 0 || lost.Length > 0) set.Labels.Add(Label(name + lost + by, r.Pts[0], r.Pts[1], 11));
                    break;
                }
                case "bra":
                {
                    if (r.Pts.Length < 4) break;
                    set.Lines.Add(Line(r.Pts, arrow: true));
                    double x0 = r.Pts[0], z0 = r.Pts[1], x1 = r.Pts[2], z1 = r.Pts[3];
                    var toAlt = d.AnchorAt(1) != null ? r.Alts[1] : null;
                    var fromAlt = d.AnchorAt(0) != null ? r.Alts[0] : null;
                    set.Labels.Add(Label(BraText(x0, z0, fromAlt, x1, z1, toAlt, metric) + lost + by, x1, z1, 11, 14));
                    break;
                }
                case "pen":
                    set.Lines.Add(Line(Simplify(r.Pts, MaxPenPointsDrawn), width: 2));
                    break;
                default: // line / arrow
                    set.Lines.Add(Line(r.Pts, arrow: d.Arrow));
                    if (d.Text.Length > 0) set.Labels.Add(Label(d.Text + by, r.Pts[0], r.Pts[1], 11));
                    break;
            }
        }

        /// <summary>BRA text; the range is through the air when both heights are known (like a BRA call).</summary>
        public static string BraText(double x0, double z0, double? alt0, double x1, double z1, double? alt1, bool metric)
        {
            var dy = alt0.HasValue && alt1.HasValue ? alt1.Value - alt0.Value : 0;
            var range = Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0) + dy * dy);
            return NavState.BraLabel(NavState.Bearing(x0, z0, x1, z1), range, alt1, metric);
        }

        private static void AddNav(OverlaySet set, NavState nav, (double x, double z, double alt)? me, bool metric, Func<string, AnchorPos>? anchor)
        {
            var r = nav.Route;
            if (r == null || r.Wps.Count == 0) return;
            OverlayParser.ParseColor(r.Color, out var cr, out var cg, out var cb);
            var pts = new List<float>();
            var labels = new List<string>();
            for (var i = 0; i < r.Wps.Count; i++)
            {
                var (x, z) = nav.Pos(i, anchor == null ? null : id =>
                {
                    var a = anchor(id);
                    return a.Gone || a.Lost ? ((double, double)?)null : (a.X, a.Z);
                });
                pts.Add((float)x);
                pts.Add((float)z);
                labels.Add(r.Wps[i].Label + (i == nav.Next ? " ◄" : ""));
            }
            // Flown part fainter, the rest solid.
            set.Lines.Add(new OverlayLine { Pts = pts.ToArray(), R = cr, G = cg, B = cb, A = 0.9f, Width = 3, Dots = true, PointLabels = labels.ToArray() });
            if (me.HasValue && !nav.Done)
            {
                var (nx, nz) = (pts[2 * nav.Next], pts[2 * nav.Next + 1]);
                set.Lines.Add(new OverlayLine { Pts = new[] { (float)me.Value.x, (float)me.Value.z, nx, nz }, R = 0.22f, G = 0.9f, B = 1f, A = 0.9f, Width = 2, Dash = 500 });
            }
        }

        public static double[] Ellipse(double cx, double cz, double rx, double rz, double rotDeg, int n = CircleSegments)
        {
            var rot = rotDeg * Math.PI / 180;
            double cos = Math.Cos(rot), sin = Math.Sin(rot);
            var o = new double[n * 2];
            for (var i = 0; i < n; i++)
            {
                var a = i * 2 * Math.PI / n;
                double ex = rx * Math.Cos(a), ez = rz * Math.Sin(a);
                o[2 * i] = cx + ex * cos + ez * sin;
                o[2 * i + 1] = cz - ex * sin + ez * cos;
            }
            return o;
        }

        /// <summary>Keep at most <paramref name="max"/> points (every k-th, always the last), so long pen lines stay cheap to draw.</summary>
        public static double[] Simplify(double[] pts, int max)
        {
            var n = pts.Length / 2;
            if (n <= max) return pts;
            var step = (int)Math.Ceiling(n / (double)max);
            var o = new List<double>();
            for (var i = 0; i < n; i += step) { o.Add(pts[2 * i]); o.Add(pts[2 * i + 1]); }
            if ((n - 1) % step != 0) { o.Add(pts[2 * n - 2]); o.Add(pts[2 * n - 1]); }
            return o.ToArray();
        }
    }
}
