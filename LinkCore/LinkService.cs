using System;
using System.Collections.Generic;

namespace NOPlannerLink.Core
{
    /// <summary>Where frames come from: the real game (plugin) or a fake world (harness/tests).</summary>
    public interface IWorldSource
    {
        /// <summary>Session info (mission, side, single / host / client).</summary>
        SessionInfo Session();

        /// <summary>
        /// Fill <paramref name="into"/> with what the local side knows (own and neutral units, the faction's tracking
        /// database as the in-game map shows it, radars painting me and missiles coming at me as the map flags them)
        /// and append new events. Returns mission time (s).
        /// </summary>
        double Capture(List<EntityState> into, List<GameEvent> events);

        /// <summary>Ids destroyed so far this mission (sent in every snapshot so a late planner still hides them).</summary>
        IReadOnlyCollection<string> Destroyed { get; }

        /// <summary>
        /// Planner target command: op = add | remove | clear, on the unit with this protocol id.
        /// Only for enemies the local side tracks — the same targets you could pick on the in-game map.
        /// Returns null when done, else the reason it was refused.
        /// </summary>
        string? SelectTarget(string op, string? id);

        /// <summary>
        /// The running mission in the game's own mission-file JSON (what the planner loads from a .json),
        /// or null when not in a mission. <paramref name="name"/> = mission name. Unfiltered: LinkService takes
        /// enemies out in multiplayer (<see cref="MissionFilter"/>).
        /// </summary>
        string? MissionJson(out string? name);

        /// <summary>
        /// Show the planner's routes / notes / shapes on the local in-game map (replaces what was sent before;
        /// an empty set clears it). Only this player's own map; nothing is sent to other players.
        /// Returns null when shown, else the reason it couldn't be.
        /// </summary>
        string? SetOverlay(OverlaySet overlay);

        /// <summary>mod 1.5: my aircraft's state for the co-pilot (null when not flying).</summary>
        OwnshipState? Ownship();

        /// <summary>mod 1.6: logistics requests (null = not supported by this world).</summary>
        ILogisticsLink? Logistics { get; }

        /// <summary>
        /// mod 1.10: every airbase with its owner; my own faction's bases also with their working state (disabled,
        /// aircraft a working hangar can still spawn). Never the state of other factions' bases.
        /// </summary>
        void Airbases(List<AirbaseState> into);
    }

    /// <summary>
    /// Main-thread driver: reads planner commands, captures a frame at the configured rate and
    /// broadcasts hello / snapshot / delta / event messages. No Unity types, so it is testable.
    /// </summary>
    public sealed class LinkService
    {
        private readonly WsServer server;
        private readonly FrameEncoder encoder = new FrameEncoder();
        private readonly List<EntityState> frame = new List<EntityState>(512);
        private readonly List<GameEvent> events = new List<GameEvent>();
        private double nextAt;
        private bool forceSnapshot = true;
        private string lastOwnship = "";
        private readonly List<string> logiOut = new List<string>();
        private double ownshipAt = -1e9;
        private readonly AirbaseFeed airbaseFeed = new AirbaseFeed();
        private readonly List<AirbaseState> airbases = new List<AirbaseState>();
        private double airbasesAt = -1e9;

        /// <summary>mod 1.7: drawings / nav link (null = not supported by this world).</summary>
        public DrawLink? Draw { get; set; }
        private readonly List<string> drawOut = new List<string>();

        /// <summary>mod 1.5: co-pilot tasks waiting for the pilot's answer in game.</summary>
        public readonly TaskQueue Tasks = new TaskQueue();
        /// <summary>Raised when a task arrives (the plugin plays a sound).</summary>
        public event Action<TaskPrompt>? TaskArrived;

        /// <summary>
        /// mod 1.8: a planner (or any local program) asking to connect. Shown in game until the player answers with
        /// the accept / decline keys (<see cref="AnswerPairing"/>); no answer within <see cref="PairTimeoutS"/> = declined.
        /// </summary>
        public PairPrompt? Pairing { get; private set; }
        /// <summary>Raised when a connection request is shown (the plugin plays a sound).</summary>
        public event Action<PairPrompt>? PairArrived;
        public const double PairTimeoutS = 60;
        /// <summary>After a decline, further requests are declined for this long (a program can't spam prompts).</summary>
        public const double PairCooldownS = 5;
        private double pairCooldownUntil = -1e9;

        public double IntervalS { get; set; }
        private int plannerTargetSeq;
        /// <summary>Id prefix of in-game prompts made from planner target commands (multiplayer).</summary>
        public const string PlannerTargetPrefix = "planner-target-";

        public LinkService(WsServer server, double rateHz, string modVersion)
        {
            this.server = server;
            IntervalS = 1.0 / (rateHz <= 0 ? 4 : rateHz);
            encoder.ModVersion = modVersion;
        }

        /// <summary>Keys shown to the planner for answering tasks in game (null turns in-game tasks off).</summary>
        public void SetTaskKeys(string? accept, string? decline)
        {
            encoder.TaskKeys = accept != null && decline != null ? (accept, decline) : ((string, string)?)null;
            forceSnapshot = true; // resend hello
        }

        /// <summary>
        /// The pilot pressed accept / decline in game. Accepting a target locks it in the aircraft (Detected mode,
        /// same rules as the planner's target command); routes are drawn by the planner's map overlay.
        /// </summary>
        public void AnswerTask(bool accept, double now, IWorldSource world)
        {
            var t = Tasks.Take(now);
            if (t == null) return;
            string? result = null;
            if (accept)
            {
                if (t.Kind == "drop" && t.Targets.Count > 0)
                {
                    var removed = 0;
                    string? lastRefusal = null;
                    foreach (var id in t.Targets)
                    {
                        string? refused;
                        try { refused = world.SelectTarget("remove", id); }
                        catch (Exception ex) { refused = "error: " + ex.Message; }
                        if (refused == null) removed++; else lastRefusal = refused;
                    }
                    result = removed == t.Targets.Count ? "removed in game" : $"{removed} of {t.Targets.Count} removed ({lastRefusal})";
                    nextAt = 0;
                }
                else if (t.Kind == "target" && t.Targets.Count > 0)
                {
                    var locked = 0;
                    string? lastRefusal = null;
                    foreach (var id in t.Targets)
                    {
                        string? refused;
                        try { refused = world.SelectTarget("add", id); }
                        catch (Exception ex) { refused = "error: " + ex.Message; }
                        if (refused == null) locked++; else lastRefusal = refused;
                        // A planner target confirmed in game (multiplayer): answer like a direct target command.
                        if (t.Id.StartsWith(PlannerTargetPrefix, StringComparison.Ordinal))
                            server.Broadcast(FrameEncoder.Event(new GameEvent { Kind = refused == null ? "targetSet" : "targetRefused", Target = id, Text = refused ?? "add" }));
                    }
                    var n = t.Targets.Count;
                    result = locked == n ? (n == 1 ? "locked in game" : $"{n} locked in game")
                        : locked == 0 ? "not locked: " + lastRefusal
                        : $"{locked} of {n} locked ({lastRefusal})";
                    forceSnapshot = false;
                    nextAt = 0; // show the new target list right away
                }
                else if (t.Kind == "route") result = "accepted in game";
                else result = "seen in game";
                Tasks.SetFlash(t.Kind == "call" ? $"{t.From}: {t.Text}" : $"ACCEPTED · {t.Text}" + (result.StartsWith("not locked") ? $" ({result})" : ""), now, t.Kind == "call" ? 10 : 3, t.Kind == "call");
            }
            else
            {
                Tasks.SetFlash($"DECLINED · {t.Text}", now, 2.5);
                if (t.Id.StartsWith(PlannerTargetPrefix, StringComparison.Ordinal))
                    foreach (var id in t.Targets) server.Broadcast(FrameEncoder.Event(new GameEvent { Kind = "targetRefused", Target = id, Text = "declined in game" }));
            }
            server.Broadcast(TaskQueue.Reply(t.Id, accept ? "accepted" : "declined", result));
        }


        /// <summary>The player's answer to <see cref="Pairing"/> (accept / decline key).</summary>
        public void AnswerPairing(bool allow, double now)
        {
            var p = Pairing;
            if (p == null) return;
            Pairing = null;
            if (allow && server.Approve(p.ClientId)) Tasks.SetFlash("PLANNER CONNECTED", now, 2.5);
            else
            {
                server.Deny(p.ClientId);
                pairCooldownUntil = now + PairCooldownS;
                if (!allow) Tasks.SetFlash("PLANNER DECLINED", now, 2.5);
            }
        }

        private void TickPairing(double now)
        {
            var p = Pairing;
            if (p != null)
            {
                if (!server.IsWaiting(p.ClientId)) Pairing = null; // it went away
                else if (now - p.ShownAt > PairTimeoutS) { Pairing = null; server.Deny(p.ClientId); pairCooldownUntil = now + PairCooldownS; }
            }
            while (Pairing == null && server.PairRequests.TryDequeue(out var r))
            {
                if (!server.IsWaiting(r.id)) continue;
                if (now < pairCooldownUntil) { server.Deny(r.id); continue; }
                Pairing = new PairPrompt { ClientId = r.id, Origin = r.origin, ShownAt = now };
                PairArrived?.Invoke(Pairing);
            }
        }

        /// <summary>Call every game frame with a monotonic clock (seconds).</summary>
        public void Tick(double now, IWorldSource world)
        {
            TickPairing(now);
            List<string>? targetCmds = null;
            while (server.Incoming.TryDequeue(out var cmd))
            {
                var type = JsonFields.GetString(cmd, "type");
                if (type == "target") (targetCmds ??= new List<string>()).Add(cmd);
                else if (type == "getMission")
                {
                    // On the game thread: the mission object may only be read here.
                    string? name = null, json = null, error = null;
                    try
                    {
                        json = world.MissionJson(out name);
                        if (json == null) error = "not in a mission";
                        // Multiplayer: only what my side would know (no enemy units, no other sides' objectives).
                        else if (world.Session() is var s && s.Multiplayer) json = MissionFilter.WithoutEnemies(json, s.LocalFaction);
                    }
                    catch (System.Exception ex) { json = null; error = ex.Message; }
                    server.Broadcast(FrameEncoder.Mission(name, json, error));
                }
                else if (type == "overlay")
                {
                    string? refused;
                    var count = 0;
                    try
                    {
                        var set = OverlayParser.Parse(cmd);
                        count = set.Count;
                        refused = world.SetOverlay(set);
                    }
                    catch (System.Exception ex) { refused = "error: " + ex.Message; }
                    server.Broadcast(FrameEncoder.Event(new GameEvent { Kind = refused == null ? "overlaySet" : "overlayRefused", Text = refused ?? count.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
                }
                else if (type == "task")
                {
                    TaskPrompt? tp = null;
                    try { tp = TaskPrompt.Parse(cmd); } catch (FormatException) { }
                    if (tp != null && Tasks.Add(tp, now)) TaskArrived?.Invoke(tp);
                }
                else if (type == "logistics")
                {
                    string? reply;
                    try { reply = world.Logistics != null ? world.Logistics.FromPlanner(cmd, now) : LogisticsBook.Reply(JsonFields.GetString(cmd, "id") ?? "", false, "logistics isn't supported here"); }
                    catch (Exception ex) { reply = LogisticsBook.Reply(JsonFields.GetString(cmd, "id") ?? "", false, "error: " + ex.Message); }
                    if (reply != null) server.Broadcast(reply);
                }
                else if (type == "drawingsPatch" || type == "nav" || type == "getDrawings" || type == "drawingsShow")
                {
                    try { Draw?.FromPlanner(cmd); } catch (Exception) { /* malformed command: ignore */ }
                }
                else if (type == "taskCancel")
                {
                    var id = JsonFields.GetString(cmd, "id");
                    if (id != null) Tasks.Cancel(id, now);
                }
                else HandleCommand(cmd);
            }
            var expired = Tasks.Expired(now);
            if (expired != null) server.Broadcast(TaskQueue.Reply(expired.Id, "timeout", null));
            if (targetCmds != null)
            {
                // Applied right away (on the game thread) so the next frame already shows the new target list.
                // Multiplayer: adding a target only asks — the pilot locks it with the in-game accept key, so no
                // program can lock targets on its own. Removing / clearing (giving up locks) applies directly.
                var multiplayer = world.Session().Multiplayer;
                foreach (var c in targetCmds)
                {
                    var op = JsonFields.GetString(c, "op") ?? "add";
                    var id = JsonFields.GetString(c, "id");
                    if (multiplayer && op == "add")
                    {
                        server.Broadcast(FrameEncoder.Event(AskToLock(id, JsonFields.GetString(c, "name"), now)));
                        continue;
                    }
                    string? refused;
                    try { refused = world.SelectTarget(op, id); }
                    catch (System.Exception ex) { refused = "error: " + ex.Message; }
                    server.Broadcast(FrameEncoder.Event(new GameEvent { Kind = refused == null ? "targetSet" : "targetRefused", Target = id, Text = refused ?? op }));
                }
                forceSnapshot = false;
                nextAt = 0;
            }
            if (now < nextAt && !server.ClientJoined && !forceSnapshot) return;
            nextAt = now + IntervalS;

            var session = world.Session();
            var logi = world.Logistics;
            if (logi != null)
            {
                session.Logistics = logi.Enabled(out var why);
                session.LogisticsReason = why;
            }
            if (Draw != null) session.DrawSharing = Draw.Sharing;
            frame.Clear();
            events.Clear();
            // Capture even with no planner connected: destroyed units are detected by diffing frames.
            var t = world.Capture(frame, events);
            logiOut.Clear();
            try { logi?.Poll(now, logiOut); } catch (Exception) { /* never break the frame loop */ }
            if (server.ClientCount == 0) { forceSnapshot = true; lastOwnship = ""; return; }
            foreach (var m in logiOut) server.Broadcast(m);

            var joined = server.ClientJoined;
            if (server.ClientJoined || forceSnapshot || encoder.SessionChanged(session))
            {
                server.ClientJoined = false;
                forceSnapshot = false;
                server.Broadcast(encoder.Hello(session));
                server.Broadcast(encoder.Snapshot(t, frame, world.Destroyed));
            }
            else
            {
                var delta = encoder.Delta(t, frame);
                if (delta != null) server.Broadcast(delta);
            }
            foreach (var e in events) server.Broadcast(FrameEncoder.Event(e));

            // mod 1.7: drawings, teammates' drawings and nav.
            if (Draw != null)
            {
                drawOut.Clear();
                try { Draw.Poll(drawOut, joined); } catch (Exception) { /* never break the frame loop */ }
                foreach (var m in drawOut) server.Broadcast(m);
            }

            // mod 1.10: airbases (owner; my side's working state) — checked every 2 s, sent when changed or on join.
            if (joined || now - airbasesAt >= 2)
            {
                airbasesAt = now;
                airbases.Clear();
                string? abMsg = null;
                try
                {
                    if (session.InMission) world.Airbases(airbases);
                    abMsg = airbaseFeed.Message(airbases, joined);
                }
                catch (Exception) { /* never break the frame loop */ }
                if (abMsg != null) server.Broadcast(abMsg);
            }

            // mod 1.5: my aircraft for the co-pilot — sent when it changes, and every 2 s anyway.
            OwnshipState? own = null;
            try { own = session.InMission ? world.Ownship() : null; }
            catch (Exception) { own = null; }
            var ownJson = OwnshipState.Message(0, own);
            if (ownJson != lastOwnship || now - ownshipAt > 2)
            {
                lastOwnship = ownJson;
                ownshipAt = now;
                server.Broadcast(OwnshipState.Message(t, own));
            }
        }

        /// <summary>
        /// Multiplayer planner target: queue an in-game TARGET prompt instead of locking. Answer: targetPending
        /// (shown in game), or targetRefused when in-game prompts are off.
        /// </summary>
        private GameEvent AskToLock(string? id, string? name, double now)
        {
            if (string.IsNullOrEmpty(id)) return new GameEvent { Kind = "targetRefused", Target = id, Text = "unit not found" };
            if (encoder.TaskKeys == null)
                return new GameEvent { Kind = "targetRefused", Target = id, Text = "in multiplayer a target from the planner must be accepted in game: turn on Co-pilot → ShowTasksInGame in the mod config" };
            var label = string.IsNullOrWhiteSpace(name) ? "target" : name!.Trim();
            if (label.Length > 80) label = label.Substring(0, 80) + "…";
            var tp = new TaskPrompt { Id = PlannerTargetPrefix + (++plannerTargetSeq), Kind = "target", Text = label, From = "Planner", UnitId = id };
            if (Tasks.Add(tp, now)) TaskArrived?.Invoke(tp);
            return new GameEvent { Kind = "targetPending", Target = id, Text = "accept it in game to lock" };
        }

        private void HandleCommand(string json)
        {
            switch (JsonFields.GetString(json, "type"))
            {
                // "setIntel" (Everything mode) was removed in mod 1.8: the link only ever shows what my side knows.
                case "resync":
                    forceSnapshot = true;
                    break;
            }
        }
    }

    /// <summary>mod 1.8: a connection waiting for the player to allow it in game.</summary>
    public sealed class PairPrompt
    {
        public int ClientId;
        /// <summary>The web page that opened it (e.g. https://nuclear-planner.vercel.app); null for non-browser programs.</summary>
        public string? Origin;
        public double ShownAt;
    }
}
