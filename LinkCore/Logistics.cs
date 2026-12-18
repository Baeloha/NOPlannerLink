using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NOPlannerLink.Core
{
    /// <summary>
    /// mod 1.6: logistics requests (docs/live-protocol.md, "Logistics"). A player buys an AI cargo-helicopter flight with
    /// faction funds; it waits for a free AI slot, flies to the drop points and returns. This file is the host-side book
    /// keeping (queue, cooldowns, prices, refunds, state messages) with no Unity types, so it can be unit-tested;
    /// the plugin (NOPlannerLink/Logistics.cs) spawns and steers the aircraft, the harness fakes it.
    /// </summary>
    public static class LogiState
    {
        /// <summary>A run that ended (landed, shot down, crashed, timed out) is Done — it counts as an attempt; Reason says how it went.</summary>
        public const string Queued = "queued", Flying = "flying", Returning = "returning", Done = "done", Refunded = "refunded";
        public static bool Active(string s) => s == Queued || s == Flying || s == Returning;

        /// <summary>How a run ended when the helicopter was lost (still an attempt, State = Done): shot down or crashed / crew ejected.</summary>
        public const string KIA = "kia", Ejected = "ejected";
    }

    /// <summary>
    /// What the planner asks for: {type:"logistics", op:"request", id, aircraft, mounts:[mount keys], points:[{x,z}], takeoff?, land?}.
    /// mounts = one whole-cargo-bay load, or the front and/or rear bay loads; one drop point per cargo item.
    /// </summary>
    public sealed class LogiSpec
    {
        public string Id = "";
        public string Aircraft = "";
        public readonly List<string> Mounts = new List<string>();
        public string Mount => string.Join("+", Mounts);
        public readonly List<(double x, double z)> Points = new List<(double, double)>();
        public string? Takeoff, Land;

        public const int MaxPoints = 8;

        public static LogiSpec? Parse(string json)
        {
            if (!(MiniJson.Parse(json) is Dictionary<string, object?> d)) return null;
            string? S(string k) => d.TryGetValue(k, out var v) && v is string s && s.Length <= 128 ? s : null;
            var spec = new LogiSpec { Id = S("id") ?? "", Aircraft = S("aircraft") ?? "", Takeoff = S("takeoff"), Land = S("land") };
            if (d.TryGetValue("mounts", out var mo) && mo is List<object?> ms)
                foreach (var m in ms)
                    if (m is string k && k.Length <= 128 && spec.Mounts.Count < 3) spec.Mounts.Add(k);
            if (d.TryGetValue("points", out var po) && po is List<object?> pts)
                foreach (var p in pts)
                    if (p is Dictionary<string, object?> pd && pd.TryGetValue("x", out var x) && x is double xd && pd.TryGetValue("z", out var z) && z is double zd
                        && !double.IsNaN(xd) && !double.IsNaN(zd) && spec.Points.Count < MaxPoints)
                        spec.Points.Add((xd, zd));
            return spec.Id.Length > 0 && spec.Aircraft.Length > 0 && spec.Mounts.Count > 0 ? spec : null;
        }
    }

    public sealed class LogiRequest
    {
        public string Id = "";
        /// <summary>Requesting player (host-side key) and display name.</summary>
        public string Player = "", PlayerName = "";
        public string Faction = "";
        public string Aircraft = "", CargoName = "";
        /// <summary>Mount keys per cargo bay (whole bay, or front / rear).</summary>
        public List<string> Mounts = new List<string>();
        public string Mount => string.Join("+", Mounts);
        public int Items;
        public List<(double x, double z)> Points = new List<(double, double)>();
        public bool[] Delivered = Array.Empty<bool>();
        /// <summary>Where each point's cargo was actually unloaded (the helicopter's position), when known.</summary>
        public (double x, double z)?[] DeliveredAt = Array.Empty<(double, double)?>();
        public string? Takeoff, Land;
        public double Price;
        public string State = LogiState.Queued;
        public string? Reason;
        /// <summary>Protocol id of the spawned aircraft (live entity id) once flying.</summary>
        public string? UnitId;
        public double Created;
        public long Seq;
        /// <summary>The remaining points were given up (cargo bay empty, timeout).</summary>
        public bool Abandoned;
        /// <summary>Lost runs: <see cref="LogiState.KIA"/> or <see cref="LogiState.Ejected"/> (null = landed / timed out).</summary>
        public string? Outcome;
        /// <summary>Spawn or last delivery (host clock), for timeouts.</summary>
        public double LastProgress;

        /// <summary>Index of the next point to deliver; -1 when all are delivered or the rest were given up.</summary>
        public int NextPoint => Abandoned ? -1 : Array.IndexOf(Delivered, false);
        public int DeliveredCount => Delivered.Count(d => d);
    }

    /// <summary>Game side of the economy (host plugin or harness).</summary>
    public interface ILogiEconomy
    {
        /// <summary>
        /// Price and capacity of an aircraft + its cargo bay loads; null when allowed, else why not. <paramref name="items"/> =
        /// drop points the load can serve: one per loaded bay (the game unloads a bay at one landing).
        /// </summary>
        string? Quote(string aircraft, IReadOnlyList<string> mounts, out double price, out int items, out string cargoName);
        double Funds(string faction);
        /// <summary>Take money from the faction; false if it can't pay.</summary>
        bool Charge(string faction, double amount);
        void Refund(string faction, double amount);
    }

    public sealed class LogisticsBook
    {
        public double CooldownPerDropS = 360;
        public int MaxQueuedPerPlayer = 2;
        private readonly List<LogiRequest> requests = new List<LogiRequest>();
        private readonly Dictionary<string, double> cooldownUntil = new Dictionary<string, double>();
        private long seq;
        /// <summary>Bumped on every change (state messages are resent when it moves).</summary>
        public int Version { get; private set; }

        public IReadOnlyList<LogiRequest> Requests => requests;

        public double CooldownLeft(string player, double now) => cooldownUntil.TryGetValue(player, out var t) ? Math.Max(0, t - now) : 0;

        /// <summary>Accept (and charge) a request; returns the accepted request, or null with <paramref name="refused"/>.</summary>
        public LogiRequest? Submit(string player, string playerName, string faction, LogiSpec spec, double now, ILogiEconomy eco, out string? refused)
        {
            refused = Check(player, faction, spec, now, eco, out var price, out var items, out var cargo);
            if (refused != null) return null;
            if (!eco.Charge(faction, price))
            {
                refused = $"not enough faction funds ({Money(eco.Funds(faction))} of {Money(price)})";
                return null;
            }
            var r = new LogiRequest
            {
                Id = spec.Id, Player = player, PlayerName = playerName, Faction = faction, Aircraft = spec.Aircraft, Mounts = spec.Mounts.ToList(),
                CargoName = cargo, Items = items, Points = spec.Points.ToList(), Delivered = new bool[spec.Points.Count], DeliveredAt = new (double, double)?[spec.Points.Count],
                Takeoff = spec.Takeoff, Land = spec.Land, Price = price, Created = now, Seq = ++seq,
            };
            requests.Add(r);
            cooldownUntil[player] = now + CooldownPerDropS * spec.Points.Count;
            Version++;
            return r;
        }

        private string? Check(string player, string faction, LogiSpec spec, double now, ILogiEconomy eco, out double price, out int items, out string cargo)
        {
            price = 0;
            items = 0;
            cargo = "";
            if (requests.Any(x => x.Id == spec.Id)) return "duplicate request";
            if (string.IsNullOrEmpty(faction)) return "you have no faction yet";
            if (spec.Points.Count == 0) return "pick at least one drop point";
            var left = CooldownLeft(player, now);
            if (left > 0) return $"cooldown: next request in {Clock(left)}";
            if (requests.Count(x => x.Player == player && x.State == LogiState.Queued) >= MaxQueuedPerPlayer)
                return $"you already have {MaxQueuedPerPlayer} requests waiting";
            var q = eco.Quote(spec.Aircraft, spec.Mounts, out price, out items, out cargo);
            if (q != null) return q;
            if (spec.Points.Count > items) return $"this load can be dropped at {items} point{(items == 1 ? "" : "s")} only (one per loaded cargo bay)";
            return null;
        }

        /// <summary>Cancel a queued request of this player (full refund).</summary>
        public string? Cancel(string player, string id, ILogiEconomy eco)
        {
            var r = requests.FirstOrDefault(x => x.Id == id && x.Player == player);
            if (r == null) return "no such request";
            if (r.State != LogiState.Queued) return "it is already flying";
            Refund(r, "cancelled", eco);
            return null;
        }

        public void Refund(LogiRequest r, string reason, ILogiEconomy eco)
        {
            if (r.State != LogiState.Queued) return;
            eco.Refund(r.Faction, r.Price);
            r.State = LogiState.Refunded;
            r.Reason = reason;
            Version++;
        }

        /// <summary>Mission end / host leaving: every queued request is refunded.</summary>
        public void RefundAllQueued(string reason, ILogiEconomy eco)
        {
            foreach (var r in requests.ToArray()) if (r.State == LogiState.Queued) Refund(r, reason, eco);
        }

        /// <summary>Forget everything (new mission). Cooldowns reset too.</summary>
        public void Clear()
        {
            requests.Clear();
            cooldownUntil.Clear();
            Version++;
        }

        /// <summary>The oldest queued request of a faction (logistics go before normal AI spawns).</summary>
        public LogiRequest? NextQueued(string faction) => requests.Where(x => x.Faction == faction && x.State == LogiState.Queued).OrderBy(x => x.Seq).FirstOrDefault();

        public int QueuePos(LogiRequest r) =>
            r.State != LogiState.Queued ? 0 : 1 + requests.Count(x => x.Faction == r.Faction && x.State == LogiState.Queued && x.Seq < r.Seq);

        public LogiRequest? ById(string id) => requests.FirstOrDefault(x => x.Id == id);

        // ---- the flight (host). Definition of done: a run ends when the helicopter touched down at an airfield after
        // its drops, or was shot down / crashed / its crew ejected, or gave up (timeout). Every ended run is "done"
        // (the attempt was made); Reason says how it went, and the points show what was delivered.

        /// <summary>No progress toward the next drop point for this long → the remaining points are given up.</summary>
        public double StuckTimeoutS = 600;
        /// <summary>After the last drop, no touchdown at an airfield for this long → the run ends anyway.</summary>
        public double ReturnTimeoutS = 600;

        public void Spawned(LogiRequest r, string unitId, double now)
        {
            r.State = LogiState.Flying;
            r.UnitId = unitId;
            r.LastProgress = now;
            Version++;
        }

        /// <summary>The aircraft's protocol id once the game assigned it (tagging can happen before it registers).</summary>
        public void SetUnit(LogiRequest r, string unitId)
        {
            if (r.UnitId == unitId) return;
            r.UnitId = unitId;
            Version++;
        }

        public void DeliveredPoint(LogiRequest r, int index, double now, (double x, double z)? at = null)
        {
            if (index < 0 || index >= r.Delivered.Length || r.Delivered[index] || r.Abandoned) return;
            r.Delivered[index] = true;
            if (index < r.DeliveredAt.Length) r.DeliveredAt[index] = at;
            r.LastProgress = now;
            if (r.NextPoint < 0) r.State = LogiState.Returning;
            Version++;
        }

        /// <summary>The remaining points can't be delivered (cargo bay empty, timeout): the helicopter flies home.</summary>
        public void Abandon(LogiRequest r, string reason, double now)
        {
            if (r.State != LogiState.Flying) return;
            r.Abandoned = true;
            r.State = LogiState.Returning;
            r.Reason = reason;
            r.LastProgress = now;
            Version++;
        }

        /// <summary>
        /// The run is over: landed at an airfield, lost, or timed out. Always "done" (an attempt was made); the reason tells
        /// how, and <paramref name="outcome"/> marks a lost helicopter (KIA / Ejected).
        /// </summary>
        public void Ended(LogiRequest r, string? reason = null, string? outcome = null)
        {
            if (!LogiState.Active(r.State) || r.State == LogiState.Queued) return;
            r.State = LogiState.Done;
            r.Outcome = outcome;
            if (reason != null) r.Reason = r.Reason == null ? reason : $"{r.Reason}; {reason}";
            Version++;
        }

        /// <summary>Host tick: flights stuck on a point, or never landing after the last drop.</summary>
        public void CheckTimeouts(double now, Action<LogiRequest>? onEnded = null)
        {
            foreach (var r in requests)
            {
                if (r.State == LogiState.Flying && now - r.LastProgress > StuckTimeoutS)
                    Abandon(r, $"no progress for {StuckTimeoutS / 60:0} min", now);
                else if (r.State == LogiState.Returning && now - r.LastProgress > ReturnTimeoutS)
                {
                    Ended(r, "didn't land in time");
                    onEnded?.Invoke(r);
                }
            }
        }

        /// <summary>
        /// State message for one player: their requests (any state, newest 10) and the faction's other active flights
        /// (for the map). cooldownLeft is in seconds (the planner counts down itself).
        /// </summary>
        public string StateJson(string player, string faction, double funds, double now, bool enabled, string? reason)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "logistics").Prop("enabled", enabled);
            if (reason != null) w.Prop("reason", reason);
            w.Prop("funds", Math.Round(funds, 2)).Prop("cooldownLeft", Math.Round(CooldownLeft(player, now))).Prop("cooldownPerDrop", CooldownPerDropS)
                .Prop("maxQueued", MaxQueuedPerPlayer).Key("requests").BeginArray();
            var mine = requests.Where(x => x.Player == player).OrderByDescending(x => x.Seq).Take(10);
            var others = requests.Where(x => x.Player != player && x.Faction == faction && LogiState.Active(x.State) && x.State != LogiState.Queued);
            foreach (var r in mine.Concat(others)) Write(w, r, r.Player == player);
            w.EndArray().EndObject();
            return w.ToString();
        }

        private void Write(JsonWriter w, LogiRequest r, bool mine)
        {
            w.BeginObject().Prop("id", r.Id).Prop("mine", mine).Prop("player", r.PlayerName).Prop("aircraft", r.Aircraft).Prop("mount", r.Mount)
                .Prop("cargo", r.CargoName).Prop("price", Math.Round(r.Price, 3)).Prop("state", r.State);
            var pos = QueuePos(r);
            if (pos > 0) w.Prop("queuePos", pos);
            if (r.UnitId != null) w.Prop("unitId", r.UnitId);
            if (r.Reason != null) w.Prop("reason", r.Reason);
            if (r.Outcome != null) w.Prop("outcome", r.Outcome);
            if (r.Takeoff != null) w.Prop("takeoff", r.Takeoff);
            if (r.Land != null) w.Prop("land", r.Land);
            w.Key("points").BeginArray();
            for (var i = 0; i < r.Points.Count; i++)
            {
                w.BeginObject().Prop("x", Math.Round(r.Points[i].x, 1)).Prop("z", Math.Round(r.Points[i].z, 1)).Prop("done", r.Delivered[i]);
                var at = i < r.DeliveredAt.Length ? r.DeliveredAt[i] : null;
                if (at.HasValue)
                    w.Prop("off", Math.Round(Math.Sqrt((at.Value.x - r.Points[i].x) * (at.Value.x - r.Points[i].x) + (at.Value.z - r.Points[i].z) * (at.Value.z - r.Points[i].z))));
                w.EndObject();
            }
            w.EndArray().EndObject();
        }

        public static string Clock(double s) => $"{(int)(s / 60)}:{((int)s % 60).ToString("00", CultureInfo.InvariantCulture)}";
        public static string Money(double m) => "$" + m.ToString("0.##", CultureInfo.InvariantCulture) + "M";

        /// <summary>Answer to a planner request / cancel: {type:"logisticsReply", id, ok, reason?}.</summary>
        public static string Reply(string id, bool ok, string? reason)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "logisticsReply").Prop("id", id).Prop("ok", ok);
            if (reason != null) w.Prop("reason", reason);
            w.EndObject();
            return w.ToString();
        }
    }

    /// <summary>
    /// The planner side of logistics inside LinkService: planner commands in, state messages out. The plugin
    /// implements it for host / single-player (a LogisticsBook here) and for clients (forwarded to the host).
    /// </summary>
    public interface ILogisticsLink
    {
        /// <summary>A planner command: {type:"logistics", op:"request"|"cancel", …}. Returns the reply message (null = it comes later via Poll).</summary>
        string? FromPlanner(string json, double now);
        /// <summary>Messages to send to the planner now: state (changed, or every few seconds) and late replies.</summary>
        void Poll(double now, List<string> into);
        /// <summary>For hello: available, and why not.</summary>
        bool Enabled(out string? reason);
    }
}

namespace NOPlannerLink.Core
{
    /// <summary>Who is asking (host-side identity of a player).</summary>
    public struct LogiPlayer
    {
        public string Key, Name, Faction;
        public LogiPlayer(string key, string name, string faction) { Key = key; Name = name; Faction = faction; }
    }

    /// <summary>
    /// Logistics where this game decides (single-player, the host, the harness): the book lives here.
    /// <see cref="Me"/> is the local player; remote players (host only) go through <see cref="Submit"/> / <see cref="Cancel"/>.
    /// </summary>
    /// <summary>Logistics that isn't available here: every request is refused with <see cref="Reason"/> (hello says why).</summary>
    public sealed class UnavailableLogistics : ILogisticsLink
    {
        public const string Game035 = "Logistics isn't available on game 0.35 yet: the game's new cargo system needs this feature rebuilt.";
        public readonly string Reason;
        public UnavailableLogistics(string reason) { Reason = reason; }
        public string? FromPlanner(string json, double now) => LogisticsBook.Reply(JsonFields.GetString(json, "id") ?? "", false, Reason);
        public void Poll(double now, List<string> into) { }
        public bool Enabled(out string? reason) { reason = Reason; return false; }
    }

    public sealed class LocalLogistics : ILogisticsLink
    {
        public readonly LogisticsBook Book = new LogisticsBook();
        private readonly ILogiEconomy eco;
        private readonly Func<LogiPlayer?> me;
        private readonly Func<(bool on, string? why)> enabled;
        private int sentVersion = -1;
        private double sentAt = -1e9;

        public LocalLogistics(ILogiEconomy eco, Func<LogiPlayer?> me, Func<(bool on, string? why)> enabled)
        {
            this.eco = eco;
            this.me = me;
            this.enabled = enabled;
        }

        public ILogiEconomy Economy => eco;

        public bool Enabled(out string? reason)
        {
            var (on, why) = enabled();
            reason = why;
            return on;
        }

        public string? FromPlanner(string json, double now)
        {
            var id = JsonFields.GetString(json, "id") ?? "";
            var p = me();
            if (p == null) return LogisticsBook.Reply(id, false, "not in a mission");
            return JsonFields.GetString(json, "op") == "cancel" ? Cancel(p.Value, id) : Submit(p.Value, json, now);
        }

        /// <summary>A request from any player (the local one, or a client via the host's network message).</summary>
        public string Submit(LogiPlayer p, string json, double now)
        {
            var id = JsonFields.GetString(json, "id") ?? "";
            if (!Enabled(out var why)) return LogisticsBook.Reply(id, false, why ?? "logistics is off");
            LogiSpec? spec;
            try { spec = LogiSpec.Parse(json); } catch (FormatException) { spec = null; }
            if (spec == null) return LogisticsBook.Reply(id, false, "bad request");
            var r = Book.Submit(p.Key, p.Name, p.Faction, spec, now, eco, out var refused);
            return LogisticsBook.Reply(id, r != null, refused);
        }

        public string Cancel(LogiPlayer p, string id)
        {
            var err = Book.Cancel(p.Key, id, eco);
            return LogisticsBook.Reply(id, err == null, err);
        }

        /// <summary>State for one player (used for remote clients by the host).</summary>
        public string StateFor(LogiPlayer p, double now)
        {
            var on = Enabled(out var why);
            return Book.StateJson(p.Key, p.Faction, eco.Funds(p.Faction), now, on, why);
        }

        public void Poll(double now, List<string> into)
        {
            var p = me();
            if (p == null) return;
            if (Book.Version == sentVersion && now - sentAt < 5) return;
            sentVersion = Book.Version;
            sentAt = now;
            into.Add(StateFor(p.Value, now));
        }
    }
}
