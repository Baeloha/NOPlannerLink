using System.Collections.Generic;

namespace NOPlannerLink.Core
{
    /// <summary>
    /// mod 1.10: one airbase as the local player's side sees it. Everyone sees who owns a base (the in-game map shows
    /// that too); only bases of my own faction carry their working state, so enemy hangar damage is never sent.
    /// </summary>
    public sealed class AirbaseState
    {
        /// <summary>SavedAirbase.UniqueName (the planner's mission unit id is "airbase:" + this).</summary>
        public string Id = "";
        public string? Name;
        /// <summary>Owner faction name; null = neutral / not captured.</summary>
        public string? Faction;
        public double X, Z;
        /// <summary>Owned by my faction: <see cref="Disabled"/> and <see cref="Aircraft"/> are filled in.</summary>
        public bool Mine;
        /// <summary>Base switched off (mission setting or trigger).</summary>
        public bool Disabled;
        /// <summary>Aircraft (unit json keys) that a working hangar here can still spawn; empty = none.</summary>
        public readonly List<string> Aircraft = new List<string>();
    }

    /// <summary>Encodes the airbase list and tells when it changed.</summary>
    public sealed class AirbaseFeed
    {
        private string last = "";

        /// <summary>
        /// {"type":"airbases","list":[{id,name,faction,x,z,status?:{disabled,aircraft:[…]}}]}.
        /// Returns null when nothing changed since the last call (unless <paramref name="force"/>).
        /// </summary>
        public string? Message(List<AirbaseState> list, bool force)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "airbases").Key("list").BeginArray();
            foreach (var a in list)
            {
                w.BeginObject().Prop("id", a.Id);
                if (a.Name != null) w.Prop("name", a.Name);
                w.Prop("faction", a.Faction).Prop("x", System.Math.Round(a.X)).Prop("z", System.Math.Round(a.Z));
                if (a.Mine)
                {
                    w.Key("status").BeginObject().Prop("disabled", a.Disabled).Key("aircraft").BeginArray();
                    var keys = new List<string>(a.Aircraft);
                    keys.Sort(System.StringComparer.Ordinal);
                    foreach (var k in keys) w.Value(k);
                    w.EndArray().EndObject();
                }
                w.EndObject();
            }
            var json = w.EndArray().EndObject().ToString();
            if (!force && json == last) return null;
            last = json;
            return json;
        }
    }
}
