using System;
using System.Collections.Generic;

namespace NOPlannerLink.Core
{
    /// <summary>
    /// mod 1.5: the local aircraft's own state for the co-pilot's aircraft panel (docs/live-protocol.md, "ownship").
    /// Speeds m/s, altitudes m, fuel kg. Parts: hp = hitPoints / 100 (0..1, the game's StatusDisplay scale), Off = shot away.
    /// </summary>
    public sealed class OwnshipState
    {
        public string Type = "";
        public string? Name;
        public double Tas, Alt, Heading;
        public double? Ias, Agl, Vs, G, Throttle;
        public double FuelKg, FuelFrac;
        public double? FuelBurn;
        public string? Gear;
        public bool? Radar;
        public readonly List<(string? name, bool ok, double? thrust)> Engines = new List<(string?, bool, double?)>();
        public readonly List<(string name, int ammo, int full, bool selected, bool reloading)> Weapons = new List<(string, int, int, bool, bool)>();
        public readonly List<(string name, int ammo, int max, bool active)> Cms = new List<(string, int, int, bool)>();
        public readonly List<(string id, string name, double hp, bool off)> Parts = new List<(string, string, double, bool)>();

        public void Write(JsonWriter w)
        {
            w.BeginObject().Prop("type", Type);
            if (Name != null) w.Prop("name", Name);
            w.Prop("tas", Math.Round(Tas, 1)).Prop("alt", Math.Round(Alt)).Prop("heading", Math.Round(Heading));
            if (Ias.HasValue) w.Prop("ias", Math.Round(Ias.Value, 1));
            if (Agl.HasValue) w.Prop("agl", Math.Round(Agl.Value));
            if (Vs.HasValue) w.Prop("vs", Math.Round(Vs.Value, 1));
            if (G.HasValue) w.Prop("g", Math.Round(G.Value, 1));
            if (Throttle.HasValue) w.Prop("throttle", Math.Round(Throttle.Value, 2));
            w.Key("fuel").BeginObject().Prop("kg", Math.Round(FuelKg)).Prop("frac", Math.Round(FuelFrac, 3));
            if (FuelBurn.HasValue) w.Prop("burn", Math.Round(FuelBurn.Value, 3));
            w.EndObject();
            if (Gear != null) w.Prop("gear", Gear);
            if (Radar.HasValue) w.Prop("radar", Radar.Value);
            w.Key("engines").BeginArray();
            foreach (var e in Engines)
            {
                w.BeginObject();
                if (e.name != null) w.Prop("name", e.name);
                w.Prop("ok", e.ok);
                if (e.thrust.HasValue) w.Prop("thrust", Math.Round(e.thrust.Value, 2));
                w.EndObject();
            }
            w.EndArray().Key("weapons").BeginArray();
            foreach (var x in Weapons)
            {
                w.BeginObject().Prop("name", x.name).Prop("ammo", x.ammo).Prop("full", x.full);
                if (x.selected) w.Prop("selected", true);
                if (x.reloading) w.Prop("reloading", true);
                w.EndObject();
            }
            w.EndArray().Key("cms").BeginArray();
            foreach (var c in Cms)
            {
                w.BeginObject().Prop("name", c.name).Prop("ammo", c.ammo).Prop("max", c.max);
                if (c.active) w.Prop("active", true);
                w.EndObject();
            }
            w.EndArray().Key("parts").BeginArray();
            foreach (var p in Parts)
            {
                w.BeginObject().Prop("id", p.id).Prop("name", p.name).Prop("hp", Math.Round(p.hp, 2));
                if (p.off) w.Prop("off", true);
                w.EndObject();
            }
            w.EndArray().EndObject();
        }

        /// <summary>{"type":"ownship","t":…,"data":{…}|null}</summary>
        public static string Message(double t, OwnshipState? s)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "ownship").Prop("t", Math.Round(t, 1)).Key("data");
            if (s == null) w.Value((string?)null); else s.Write(w);
            w.EndObject();
            return w.ToString();
        }
    }

    /// <summary>A co-pilot task shown in game (sent by the pilot's planner: {"type":"task",…}).</summary>
    public sealed class TaskPrompt
    {
        public string Id = "";
        /// <summary>target | route | call | drop (remove targets from my aircraft)</summary>
        public string Kind = "call";
        public string Text = "";
        public string From = "Co-pilot";
        public string? UnitId;
        /// <summary>A target group (several units at once); locked in this order on accept.</summary>
        public readonly List<string> UnitIds = new List<string>();
        public string? Note;
        /// <summary>When it reached the head of the queue (the timeout runs from then).</summary>
        public double ShownAt;

        public string Title => Kind == "target" ? (UnitIds.Count > 1 ? $"{UnitIds.Count} TARGETS" : "TARGET")
            : Kind == "drop" ? (UnitIds.Count > 1 ? $"DROP {UnitIds.Count} TARGETS" : "DROP TARGET")
            : Kind == "route" ? "ROUTE" : "CALL";

        /// <summary>Units to lock on accept: the group, else the single unit.</summary>
        public IReadOnlyList<string> Targets => UnitIds.Count > 0 ? (IReadOnlyList<string>)UnitIds : UnitId != null ? new[] { UnitId } : Array.Empty<string>();

        public static TaskPrompt? Parse(string json)
        {
            if (!(MiniJson.Parse(json) is Dictionary<string, object?> d)) return null;
            string? S(string k, int max) => d.TryGetValue(k, out var v) && v is string s ? Clip(s, max) : null;
            var id = S("id", 64);
            var text = S("text", 160);
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(text)) return null;
            var kind = S("kind", 16);
            var t = new TaskPrompt
            {
                Id = id!,
                Kind = kind == "target" || kind == "route" || kind == "drop" ? kind : "call",
                Text = text!,
                From = S("from", 32) ?? "Co-pilot",
                UnitId = S("unitId", 128),
                Note = S("note", 160),
            };
            if (d.TryGetValue("unitIds", out var ids) && ids is List<object?> list)
                foreach (var o in list)
                    if (o is string u && u.Length <= 128 && t.UnitIds.Count < 30 && !t.UnitIds.Contains(u)) t.UnitIds.Add(u);
            return t;
        }

        private static string Clip(string s, int max)
        {
            s = s.Replace('\n', ' ').Replace('\r', ' ').Trim();
            return s.Length > max ? s.Substring(0, max) + "…" : s;
        }
    }

    /// <summary>
    /// The in-game task queue: one prompt at a time, oldest first; unanswered prompts time out.
    /// Pure logic (no Unity) so it can be unit-tested; the plugin draws <see cref="Current"/> and reads the keys.
    /// </summary>
    public sealed class TaskQueue
    {
        public const int MaxQueued = 10;
        private readonly List<TaskPrompt> items = new List<TaskPrompt>();
        public double TimeoutS = 60;

        public TaskPrompt? Current => items.Count > 0 ? items[0] : null;
        public int Count => items.Count;
        /// <summary>Last answer, shown briefly in game (e.g. "ACCEPTED: locked SA-6"), until <see cref="FlashUntil"/>.</summary>
        public string? Flash;
        public double FlashUntil;
        /// <summary>An accepted call stays on screen a little longer as a message.</summary>
        public bool FlashIsCall;

        public bool Add(TaskPrompt t, double now)
        {
            if (items.Exists(x => x.Id == t.Id)) return false;
            if (items.Count >= MaxQueued) items.RemoveAt(items.Count - 1);
            if (items.Count == 0) t.ShownAt = now;
            items.Add(t);
            return true;
        }

        public bool Cancel(string id, double now)
        {
            var i = items.FindIndex(x => x.Id == id);
            if (i < 0) return false;
            items.RemoveAt(i);
            if (i == 0 && items.Count > 0) items[0].ShownAt = now;
            return true;
        }

        /// <summary>Removes and returns the head of the queue (answered).</summary>
        public TaskPrompt? Take(double now)
        {
            if (items.Count == 0) return null;
            var t = items[0];
            items.RemoveAt(0);
            if (items.Count > 0) items[0].ShownAt = now;
            return t;
        }

        /// <summary>The head prompt if it has waited longer than the timeout (it is removed).</summary>
        public TaskPrompt? Expired(double now) => items.Count > 0 && TimeoutS > 0 && now - items[0].ShownAt > TimeoutS ? Take(now) : null;

        public void SetFlash(string text, double now, double seconds, bool isCall = false)
        {
            Flash = text;
            FlashUntil = now + seconds;
            FlashIsCall = isCall;
        }

        public static string Reply(string id, string answer, string? result)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "taskReply").Prop("id", id).Prop("answer", answer);
            if (result != null) w.Prop("result", result);
            w.EndObject();
            return w.ToString();
        }
    }
}
