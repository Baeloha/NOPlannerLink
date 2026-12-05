using System;
using System.Collections.Generic;
using System.Linq;

namespace NOPlannerLink.Core
{
    /// <summary>
    /// mod 1.7: my drawings, my teammates' shared drawings and my navigation route, kept in step with the planner.
    /// The in-game tools edit <see cref="Mine"/> / <see cref="Nav"/> directly; this class turns that into planner
    /// messages and applies the planner's commands. Pure logic (no Unity), driven by <see cref="LinkService"/>.
    ///
    /// Planner → mod: {"type":"drawingsPatch","upsert":[item…]} (deletions are items with "deleted":true),
    ///                {"type":"nav","op":"set","flight":{…}} | {"type":"nav","op":"skip|restart|clear"},
    ///                {"type":"getDrawings"}.
    /// Mod → planner: {"type":"drawings","mine":[…],"team":[{id,name,items}],"sharing":"…"} (full),
    ///                {"type":"drawingsPatch","upsert":[…]}, {"type":"teamDrawings","team":[…]},
    ///                {"type":"nav",…}, {"type":"routeEdit",…}.
    /// </summary>
    public sealed class DrawLink
    {
        public readonly DrawingBook Mine = new DrawingBook();
        public readonly NavState Nav = new NavState();
        private readonly Dictionary<string, TeamAuthor> team = new Dictionary<string, TeamAuthor>();
        private int teamVersion, sentTeam = -1, sentNav = -1;
        private bool needFull = true;

        /// <summary>single | ok | noHostMod | client-waiting: whether my shared drawings reach my side.</summary>
        public string Sharing = "single";
        /// <summary>Planner "Show my drawings on my in-game map" (the data stays in sync either way).</summary>
        public bool ShowMine = true;
        /// <summary>Set by the in-game waypoint tool: send the route back to the planner.</summary>
        public bool RouteDirty;
        /// <summary>Raised when teammates' drawings change (the map redraws).</summary>
        public event Action? TeamChanged;
        /// <summary>Raised when the planner changed the nav route.</summary>
        public event Action? NavChanged;

        public IEnumerable<TeamAuthor> Team => team.Values;
        public int TeamVersion => teamVersion;

        public void FromPlanner(string json)
        {
            if (!(MiniJson.Parse(json) is Dictionary<string, object?> d)) return;
            switch (Drawing.Str(d, "type"))
            {
                case "drawingsPatch":
                    if (d.TryGetValue("upsert", out var uo) && uo is List<object?> ups)
                        foreach (var o in ups)
                        {
                            Drawing it;
                            try { it = Drawing.Parse(o); } catch (FormatException) { continue; }
                            Mine.Apply(it);
                        }
                    break;
                case "nav":
                    switch (Drawing.Str(d, "op"))
                    {
                        case "set":
                            if (d.TryGetValue("flight", out var fo) && fo is Dictionary<string, object?> f) Nav.Set(NavState.ParseRoute(f));
                            break;
                        case "skip": Nav.Skip(); break;
                        case "restart": Nav.Restart(); break;
                        case "clear": Nav.Set(null); break;
                    }
                    NavChanged?.Invoke();
                    break;
                case "getDrawings":
                    needFull = true;
                    break;
                case "drawingsShow":
                    ShowMine = !(d.TryGetValue("mine", out var sm) && sm is bool b && !b);
                    NavChanged?.Invoke();
                    break;
            }
        }

        // ---- teammates -------------------------------------------------------------------------------

        public void SetTeam(string authorId, string name, List<Drawing> items, double now)
        {
            if (!team.TryGetValue(authorId, out var a)) team[authorId] = a = new TeamAuthor { Id = authorId };
            a.Name = name;
            a.LastSeen = now;
            foreach (var i in items) { i.AuthorId = authorId; i.AuthorName = name; }
            if (a.Items.Count == items.Count && a.Items.Zip(items, (x, y) => x.Id == y.Id && x.Rev == y.Rev).All(b => b)) return;
            a.Items = items;
            teamVersion++;
            TeamChanged?.Invoke();
        }

        public void RemoveTeam(string authorId)
        {
            if (!team.Remove(authorId)) return;
            teamVersion++;
            TeamChanged?.Invoke();
        }

        /// <summary>Drop authors not heard from for <paramref name="timeoutS"/> seconds.</summary>
        public void ExpireTeam(double now, double timeoutS)
        {
            foreach (var id in team.Values.Where(a => now - a.LastSeen > timeoutS).Select(a => a.Id).ToList()) RemoveTeam(id);
        }

        public void ClearTeam()
        {
            if (team.Count == 0) return;
            team.Clear();
            teamVersion++;
            TeamChanged?.Invoke();
        }

        /// <summary>New mission: forget my drawings, the route and the team.</summary>
        public void Reset()
        {
            Mine.Reset();
            Nav.Set(null);
            ClearTeam();
            needFull = true;
        }

        // ---- to the planner ------------------------------------------------------------------------

        /// <summary>Messages for the planner now. <paramref name="full"/> = a planner just connected.</summary>
        public void Poll(List<string> into, bool full)
        {
            if (full || needFull)
            {
                needFull = false;
                Mine.TakeOutbound();
                into.Add(FullMessage());
                sentTeam = teamVersion;
                sentNav = -1;
            }
            else
            {
                var o = Mine.TakeOutbound();
                if (o.Count > 0) into.Add(PatchMessage(o));
                if (teamVersion != sentTeam)
                {
                    sentTeam = teamVersion;
                    into.Add(TeamMessage());
                }
            }
            if (RouteDirty && Nav.Route != null)
            {
                RouteDirty = false;
                into.Add(NavState.RouteEdit(Nav.Route));
            }
            if (Nav.Version != sentNav)
            {
                sentNav = Nav.Version;
                into.Add(Nav.Message());
            }
        }

        public string FullMessage()
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "drawings").Prop("sharing", Sharing).Key("mine");
            Mine.WriteItems(w, includeDeleted: true);
            w.Key("team");
            WriteTeam(w);
            return w.EndObject().ToString();
        }

        public static string PatchMessage(IEnumerable<Drawing> items)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "drawingsPatch").Key("upsert").BeginArray();
            foreach (var d in items) d.Write(w);
            return w.EndArray().EndObject().ToString();
        }

        public string TeamMessage()
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "teamDrawings").Prop("sharing", Sharing).Key("team");
            WriteTeam(w);
            return w.EndObject().ToString();
        }

        private void WriteTeam(JsonWriter w)
        {
            w.BeginArray();
            foreach (var a in team.Values)
            {
                w.BeginObject().Prop("id", a.Id).Prop("name", a.Name).Key("items").BeginArray();
                foreach (var d in a.Items) d.Write(w);
                w.EndArray().EndObject();
            }
            w.EndArray();
        }

        /// <summary>
        /// My shared drawings for my teammates (no private ones, no tombstones), as a JSON array of at most
        /// <paramref name="maxChars"/> characters: pen lines are thinned to 100 points and the oldest drawings that
        /// fit are sent (the game's network messages are small). <paramref name="left"/> = drawings that didn't fit.
        /// </summary>
        public string SharedSnapshot(int maxChars, out int left)
        {
            var parts = new List<string>();
            var total = 2;
            left = 0;
            foreach (var d in Mine.Live)
            {
                if (d.Priv) continue;
                var s = d;
                if (d.Kind == "pen" && d.PointCount > 100) { s = d.Clone(); s.Pts = DrawRender.Simplify(d.Pts, 100); }
                var w = new JsonWriter();
                s.Write(w);
                var json = w.ToString();
                if (total + json.Length + 1 > maxChars) { left++; continue; }
                parts.Add(json);
                total += json.Length + 1;
            }
            return "[" + string.Join(",", parts) + "]";
        }

        public string SharedSnapshot() => SharedSnapshot(int.MaxValue, out _);

        /// <summary>Persisted per mission so drawings survive a restart before the planner picks them up.</summary>
        public string SaveJson()
        {
            var w = new JsonWriter();
            w.BeginObject().Key("items");
            Mine.WriteItems(w, includeDeleted: false);
            return w.EndObject().ToString();
        }

        public void LoadJson(string json)
        {
            if (MiniJson.Parse(json) is Dictionary<string, object?> d && d.TryGetValue("items", out var io) && io is List<object?> l) Mine.Load(l);
        }

        /// <summary>Forces a full message on the next poll and announces a sharing change.</summary>
        public void SetSharing(string s)
        {
            if (Sharing == s) return;
            Sharing = s;
            needFull = true;
        }
    }
}
