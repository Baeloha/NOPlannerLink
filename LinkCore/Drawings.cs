using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NOPlannerLink.Core
{
    /// <summary>
    /// One map drawing, the same item the planner's Draw tab holds (protocol: drawings / drawingsPatch, mod ≥ 1.7).
    /// Points are world metres x0,z0,x1,z1,…; each point may sit on a unit (anchor = protocol unit id).
    /// </summary>
    public sealed class Drawing
    {
        public static readonly string[] Kinds = { "note", "line", "pen", "circle", "oval", "bra" };

        public string Id = "";
        public string Kind = "note";
        public double[] Pts = new double[0];
        /// <summary>Unit id per point (null = fixed spot); null array = no anchors.</summary>
        public string?[]? Anchors;
        public string Text = "";
        public string Color = "#ffd23f";
        public bool Arrow;
        public double? Rx, Rz, Rot;
        /// <summary>Private: never shared with my side.</summary>
        public bool Priv;
        public string AuthorId = "", AuthorName = "";
        /// <summary>planner | game: where the last edit was made (ties on rev go to "game").</summary>
        public string Origin = "game";
        public int Rev;
        public bool Deleted;

        public int PointCount => Pts.Length / 2;

        public string? AnchorAt(int i) => Anchors != null && i >= 0 && i < Anchors.Length ? Anchors[i] : null;

        public Drawing Clone()
        {
            var d = (Drawing)MemberwiseClone();
            d.Pts = (double[])Pts.Clone();
            d.Anchors = Anchors == null ? null : (string?[])Anchors.Clone();
            return d;
        }

        /// <summary>Same content (ignores rev / origin).</summary>
        public bool SameContent(Drawing o) =>
            Kind == o.Kind && Text == o.Text && Color == o.Color && Arrow == o.Arrow && Priv == o.Priv && Deleted == o.Deleted
            && Rx == o.Rx && Rz == o.Rz && Rot == o.Rot && Pts.SequenceEqual(o.Pts)
            && (Anchors ?? new string?[0]).SequenceEqual(o.Anchors ?? new string?[0]);

        public void Write(JsonWriter w)
        {
            w.BeginObject().Prop("id", Id).Prop("rev", Rev);
            if (Deleted) { w.Prop("deleted", true).EndObject(); return; }
            w.Prop("kind", Kind).Key("pts").BeginArray();
            foreach (var p in Pts) w.Value(Math.Round(p, 1));
            w.EndArray();
            if (Anchors != null && Anchors.Any(a => a != null))
            {
                w.Key("anchors").BeginArray();
                foreach (var a in Anchors) w.Value(a);
                w.EndArray();
            }
            w.Prop("text", Text).Prop("color", Color);
            if (Arrow) w.Prop("arrow", true);
            if (Rx.HasValue) w.Prop("rx", Rx.Value);
            if (Rz.HasValue) w.Prop("rz", Rz.Value);
            if (Rot.HasValue) w.Prop("rot", Rot.Value);
            if (Priv) w.Prop("priv", true);
            w.Key("author").BeginObject().Prop("id", AuthorId).Prop("name", AuthorName).EndObject();
            w.Prop("origin", Origin);
            w.EndObject();
        }

        /// <summary>Parses one item; throws FormatException when it is malformed. Limits are applied here.</summary>
        public static Drawing Parse(object? o)
        {
            if (!(o is Dictionary<string, object?> d)) throw new FormatException("drawing: not an object");
            var x = new Drawing
            {
                Id = Str(d, "id") ?? throw new FormatException("drawing: no id"),
                Rev = (int)Num(d, "rev", 0),
                Deleted = d.TryGetValue("deleted", out var del) && del is bool b && b,
            };
            if (x.Id.Length == 0 || x.Id.Length > 64) throw new FormatException("drawing: bad id");
            if (x.Deleted) return x;
            x.Kind = Str(d, "kind") ?? "note";
            if (Array.IndexOf(Kinds, x.Kind) < 0) throw new FormatException("drawing: unknown kind " + x.Kind);
            if (!(d.TryGetValue("pts", out var po) && po is List<object?> pts) || pts.Count < 2) throw new FormatException("drawing: no points");
            var n = Math.Min(pts.Count / 2, DrawingBook.MaxPointsPerDrawing) * 2;
            x.Pts = new double[n];
            for (var i = 0; i < n; i++)
            {
                var v = pts[i] is double dv ? dv : throw new FormatException("drawing: bad point");
                if (double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > 1e6) throw new FormatException("drawing: point out of range");
                x.Pts[i] = v;
            }
            if (d.TryGetValue("anchors", out var ao) && ao is List<object?> anchors)
            {
                x.Anchors = new string?[n / 2];
                for (var i = 0; i < x.Anchors.Length && i < anchors.Count; i++)
                    x.Anchors[i] = anchors[i] is string s && s.Length > 0 && s.Length <= 64 ? s : null;
            }
            x.Text = Clip(Str(d, "text") ?? "", DrawingBook.MaxText);
            var c = Str(d, "color");
            x.Color = c != null && c.Length == 7 && c[0] == '#' ? c : "#ffd23f";
            x.Arrow = d.TryGetValue("arrow", out var ar) && ar is bool ab && ab;
            x.Rx = d.TryGetValue("rx", out var rx) && rx is double rxd ? Math.Min(Math.Abs(rxd), 500000) : (double?)null;
            x.Rz = d.TryGetValue("rz", out var rz) && rz is double rzd ? Math.Min(Math.Abs(rzd), 500000) : (double?)null;
            x.Rot = d.TryGetValue("rot", out var rt) && rt is double rtd ? rtd : (double?)null;
            x.Priv = d.TryGetValue("priv", out var pv) && pv is bool pb && pb;
            if (d.TryGetValue("author", out var au) && au is Dictionary<string, object?> ad)
            {
                x.AuthorId = Clip(Str(ad, "id") ?? "", 64);
                x.AuthorName = Clip(Str(ad, "name") ?? "", 40);
            }
            x.Origin = Str(d, "origin") == "planner" ? "planner" : "game";
            return x;
        }

        internal static string Clip(string s, int max)
        {
            s = s.Replace('\n', ' ').Replace('\r', ' ');
            return s.Length > max ? s.Substring(0, max) : s;
        }

        internal static string? Str(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v as string : null;
        internal static double Num(Dictionary<string, object?> d, string k, double def) => d.TryGetValue(k, out var v) && v is double x ? x : def;
    }

    /// <summary>
    /// My drawings (live items + tombstones), shared by the in-game tools and the planner.
    /// Merge rule: the higher rev wins; on equal rev, an edit made in game wins (both sides use the same rule).
    /// Local (in-game) edits are recorded for undo / redo and queued for the planner; items applied from the
    /// planner are not echoed back.
    /// </summary>
    public sealed class DrawingBook
    {
        public const int MaxDrawings = 100, MaxPenPoints = 2500, MaxText = 64, MaxPointsPerDrawing = 2500;

        private readonly Dictionary<string, Drawing> items = new Dictionary<string, Drawing>();
        private readonly List<string> order = new List<string>();
        private readonly HashSet<string> outbound = new HashSet<string>();
        private readonly List<Drawing[]> undo = new List<Drawing[]>(), redo = new List<Drawing[]>();
        private int seq;

        /// <summary>Raised after any change (local or applied).</summary>
        public event Action? Changed;

        public IEnumerable<Drawing> Live => order.Select(id => items[id]).Where(d => !d.Deleted);
        public IEnumerable<Drawing> All => order.Select(id => items[id]);
        public int LiveCount => items.Values.Count(d => !d.Deleted);
        public int PenPoints => items.Values.Where(d => !d.Deleted && d.Kind == "pen").Sum(d => d.PointCount);
        public bool CanUndo => undo.Count > 0;
        public bool CanRedo => redo.Count > 0;

        public Drawing? Get(string id) => items.TryGetValue(id, out var d) && !d.Deleted ? d : null;

        public string NewId() => "g" + DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture).Substring(6) + (++seq).ToString(CultureInfo.InvariantCulture);

        /// <summary>Why a new drawing can't be added (limits), or null.</summary>
        public string? CanAdd(Drawing d)
        {
            if (Get(d.Id) == null && LiveCount >= MaxDrawings) return $"limit reached: {MaxDrawings} drawings";
            if (d.Kind == "pen" && PenPoints + d.PointCount > MaxPenPoints) return "limit reached: pen points";
            return null;
        }

        // ---- local edits (in game) ------------------------------------------------------------------

        /// <summary>Add or replace one of my drawings (in-game edit). Returns null, or why it was refused.</summary>
        public string? Put(Drawing d) => Edit(new[] { d });

        public string? Delete(string id)
        {
            var cur = Get(id);
            if (cur == null) return "no such drawing";
            var t = cur.Clone();
            t.Deleted = true;
            return Edit(new[] { t });
        }

        /// <summary>Delete all my drawings as one undo step.</summary>
        public void Clear()
        {
            var all = Live.Select(d => { var t = d.Clone(); t.Deleted = true; return t; }).ToArray();
            if (all.Length > 0) Edit(all);
        }

        /// <summary>Apply a group of in-game edits as one undo step.</summary>
        public string? Edit(Drawing[] group)
        {
            foreach (var d in group)
            {
                if (d.Deleted) continue;
                var why = CanAdd(d);
                if (why != null) return why;
                d.Text = Drawing.Clip(d.Text, MaxText);
            }
            var before = group.Select(d => items.TryGetValue(d.Id, out var c) ? c.Clone() : new Drawing { Id = d.Id, Deleted = true, Rev = 0 }).ToArray();
            foreach (var d in group) Store(d, local: true);
            undo.Add(before);
            if (undo.Count > 100) undo.RemoveAt(0);
            redo.Clear();
            Changed?.Invoke();
            return null;
        }

        public bool Undo() => Step(undo, redo);
        public bool Redo() => Step(redo, undo);

        private bool Step(List<Drawing[]> from, List<Drawing[]> to)
        {
            if (from.Count == 0) return false;
            var g = from[from.Count - 1];
            from.RemoveAt(from.Count - 1);
            var back = g.Select(d => items.TryGetValue(d.Id, out var c) ? c.Clone() : new Drawing { Id = d.Id, Deleted = true }).ToArray();
            foreach (var d in g) Store(d.Clone(), local: true);
            to.Add(back);
            Changed?.Invoke();
            return true;
        }

        private void Store(Drawing d, bool local)
        {
            var had = items.TryGetValue(d.Id, out var cur);
            if (local)
            {
                d.Rev = (had ? cur!.Rev : 0) + 1;
                d.Origin = "game";
                outbound.Add(d.Id);
            }
            items[d.Id] = d;
            if (!had) order.Add(d.Id);
        }

        // ---- remote (planner) ---------------------------------------------------------------------------

        /// <summary>Apply an item from the planner. Returns true if it changed anything. Not echoed back.</summary>
        public bool Apply(Drawing d)
        {
            if (items.TryGetValue(d.Id, out var cur))
            {
                if (d.Rev < cur.Rev) return false;
                if (d.Rev == cur.Rev && (cur.SameContent(d) || (cur.Origin == "game" && d.Origin != "game"))) return false;
                if (cur.SameContent(d))
                {
                    // Newer rev, same content: just catch up (nothing to redraw, nothing to send).
                    cur.Rev = d.Rev;
                    cur.Origin = d.Origin;
                    outbound.Remove(d.Id);
                    return false;
                }
            }
            else if (!d.Deleted && CanAdd(d) != null) return false;
            // A tombstone for an unknown id is stored too, so a late copy can't bring the drawing back.
            outbound.Remove(d.Id);
            Store(d, local: false);
            Changed?.Invoke();
            return true;
        }

        /// <summary>In-game changes the planner hasn't seen yet (cleared by this call).</summary>
        public List<Drawing> TakeOutbound()
        {
            var l = outbound.Where(items.ContainsKey).Select(id => items[id]).ToList();
            outbound.Clear();
            return l;
        }

        public bool HasOutbound => outbound.Count > 0;

        /// <summary>Forget everything (new mission).</summary>
        public void Reset()
        {
            items.Clear();
            order.Clear();
            outbound.Clear();
            undo.Clear();
            redo.Clear();
            Changed?.Invoke();
        }

        /// <summary>{"items":[…]} — for persistence and the full message.</summary>
        public void WriteItems(JsonWriter w, bool includeDeleted, bool sharedOnly = false)
        {
            w.BeginArray();
            foreach (var d in All)
            {
                if (d.Deleted && !includeDeleted) continue;
                if (sharedOnly && (d.Priv || d.Deleted)) continue;
                d.Write(w);
            }
            w.EndArray();
        }

        /// <summary>Load items saved by <see cref="WriteItems"/> (all queued for the planner).</summary>
        public void Load(List<object?> list)
        {
            foreach (var o in list)
            {
                Drawing d;
                try { d = Drawing.Parse(o); } catch (FormatException) { continue; }
                if (items.ContainsKey(d.Id)) continue;
                items[d.Id] = d;
                order.Add(d.Id);
                outbound.Add(d.Id);
            }
            Changed?.Invoke();
        }
    }

    /// <summary>A teammate's shared drawings (read-only), as last received.</summary>
    public sealed class TeamAuthor
    {
        public string Id = "", Name = "";
        public List<Drawing> Items = new List<Drawing>();
        public double LastSeen;
    }

    /// <summary>
    /// Parses and limits a teammate's snapshot (the JSON array produced by <see cref="DrawingBook.WriteItems"/>
    /// with sharedOnly). Bad items are skipped; totals are capped so one player can't flood the map.
    /// </summary>
    public static class TeamParser
    {
        public const int MaxItemsPerAuthor = 100, MaxPointsPerAuthor = 3000;

        public static List<Drawing> Parse(string json)
        {
            var res = new List<Drawing>();
            if (!(MiniJson.Parse(json) is List<object?> l)) throw new FormatException("team: not an array");
            var pts = 0;
            foreach (var o in l)
            {
                if (res.Count >= MaxItemsPerAuthor) break;
                Drawing d;
                try { d = Drawing.Parse(o); } catch (FormatException) { continue; }
                if (d.Deleted || d.Priv) continue;
                if (pts + d.PointCount > MaxPointsPerAuthor) break;
                pts += d.PointCount;
                res.Add(d);
            }
            return res;
        }
    }
}
