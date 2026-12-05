using System;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using NOPlannerLink.Core;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>
    /// NOPlannerLink: streams live unit positions from Nuclear Option to the NO Mission Planner
    /// (https://nuclear-planner.vercel.app) over a WebSocket on 127.0.0.1. It only reads the game, except what the
    /// player asks for from the planner: selecting targets for their own aircraft (Detected mode), drawing their
    /// plan on their own in-game map, and (1.5) showing their co-pilot's tasks on screen, answered with two keys.
    /// Protocol: docs/live-protocol.md in the planner repository.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "NOPlannerLink";
        public const string Name = "NO Planner Link";
        public const string Version = "1.8.0";
        /// <summary>For classes without their own logger.</summary>
        internal static BepInEx.Logging.ManualLogSource? Log;

        private ConfigEntry<bool> enabledCfg = null!;
        private ConfigEntry<int> port = null!;
        private ConfigEntry<float> rateHz = null!;
        private ConfigEntry<string> allowedOrigins = null!;
        private ConfigEntry<bool> showDrawings = null!;
        private ConfigEntry<bool> tasksEnabled = null!;
        private ConfigEntry<KeyboardShortcut> acceptKey = null!;
        private ConfigEntry<KeyboardShortcut> declineKey = null!;
        private ConfigEntry<float> promptSeconds = null!;
        private ConfigEntry<float> promptVolume = null!;
        private readonly TaskOverlay taskOverlay = new TaskOverlay();
        private ConfigEntry<bool> logisticsEnabled = null!;
        private ConfigEntry<float> logisticsMinutes = null!;
        private ConfigEntry<int> logisticsMaxQueued = null!;
        private Logistics? logistics;
        // mod 1.7: drawings / nav / sharing
        private readonly DrawLink draw = new DrawLink();
        private readonly MapOverlay drawOverlay = new MapOverlay("NOPlannerDrawings");
        private MapTools? tools;
        private HudLabels? hud;
        private DrawShare? share;
        private ConfigEntry<bool> showOnMinimap = null!;
        private ConfigEntry<bool> showTeam = null!;
        private string drawKey = "";
        private float nextDrawCheck, nextNav, saveAt = -1;
        private object? drawMission;
        private string? drawFile;

        private WsServer? server;
        private LinkService? link;
        private HostGate? gate;
        private GameWorld? world;
        private float nextErrorLog;

        private void Awake()
        {
            Log = Logger;
            enabledCfg = Config.Bind("General", "Enabled", true, "Run the planner link server.");
            port = Config.Bind("General", "Port", 8787, "Local WebSocket port the planner connects to (ws://localhost:PORT). Restart the game after changing.");
            rateHz = Config.Bind("General", "UpdateRateHz", 4f, new ConfigDescription("Position updates per second.", new AcceptableValueRange<float>(0.5f, 20f)));
            // mod 1.8: the "Intel" settings (Default, AllowEverything) are gone — the planner only ever gets what your side knows.
            showDrawings = Config.Bind("Map", "ShowPlannerDrawings", true,
                "Show the routes, notes and shapes you send from the planner (Live tab → Show on in-game map) on your in-game map. Only you see them.");
            tasksEnabled = Config.Bind("Co-pilot", "ShowTasksInGame", true,
                "Show targets, routes and calls from your co-pilot (sent through your planner) on screen, to accept or decline with the keys below. " +
                "In multiplayer, targets you pick in the planner also need this: they only lock when you accept them here.");
            acceptKey = Config.Bind("Co-pilot", "AcceptKey", new KeyboardShortcut(KeyCode.Y, KeyCode.RightControl),
                "Accept / wilco the co-pilot's task on screen. Accepting a target locks it as your target. Joystick buttons work too, e.g. JoystickButton5.");
            declineKey = Config.Bind("Co-pilot", "DeclineKey", new KeyboardShortcut(KeyCode.N, KeyCode.RightControl),
                "Decline / unable the co-pilot's task on screen.");
            promptSeconds = Config.Bind("Co-pilot", "PromptSeconds", 60f, new ConfigDescription(
                "How long a task waits on screen for an answer (0 = until answered). Unanswered tasks go back to the planner tab.", new AcceptableValueRange<float>(0f, 600f)));
            promptVolume = Config.Bind("Co-pilot", "PromptVolume", 0.6f, new ConfigDescription("Volume of the new-task tone (0 = silent).", new AcceptableValueRange<float>(0f, 1f)));
            logisticsEnabled = Config.Bind("Logistics", "Enabled", false,
                "HOST setting: let players who run the planner buy AI logistics flights (cargo helicopters) with faction funds. " +
                "Only the host's setting counts; single-player always allows it.");
            logisticsMinutes = Config.Bind("Logistics", "CooldownMinutesPerDrop", 6f, new ConfigDescription(
                "Cooldown per drop point before the same player may request again (6 = one point 6 min, two points 12 min).", new AcceptableValueRange<float>(0f, 60f)));
            logisticsMaxQueued = Config.Bind("Logistics", "MaxQueuedPerPlayer", 2, new ConfigDescription(
                "How many requests a player may have waiting for a free AI slot.", new AcceptableValueRange<int>(1, 10)));
            showOnMinimap = Config.Bind("Map", "ShowOnMinimap", true, "Show your drawings and route on the cockpit minimap too, not only on the full map.");
            showTeam = Config.Bind("Sharing", "ShowTeam", true, "Show the drawings teammates on your side share (they need NOPlannerLink 1.7, and so does the host).");
            allowedOrigins = Config.Bind("Security", "AllowedOrigins", OriginPolicy.Default,
                "Web pages allowed to connect (comma separated, ':*' = any port, '*' = any page).");

            if (!enabledCfg.Value)
            {
                Logger.LogInfo("NOPlannerLink disabled in config");
                return;
            }
            var policy = new OriginPolicy(allowedOrigins.Value);
            try
            {
                server = new WsServer(port.Value, policy.Allowed, msg => Logger.LogInfo(msg));
                server.Start();
                Logger.LogInfo($"NOPlannerLink listening on ws://localhost:{port.Value}");
            }
            catch (Exception e)
            {
                Logger.LogError($"NOPlannerLink could not listen on port {port.Value}: {e.Message}");
                server = null;
                return;
            }
            gate = new HostGate(Logger);
            world = new GameWorld(gate, Logger);
            world.Overlay.Visible = showDrawings.Value;
            try
            {
                logistics = new Logistics(logisticsEnabled, logisticsMinutes, logisticsMaxQueued, gate, Logger);
                world.Logistics = logistics;
            }
            catch (Exception e)
            {
                Logger.LogError("NOPlannerLink logistics unavailable (game changed?): " + e.Message);
            }
            showDrawings.SettingChanged += (_, __) => world.Overlay.Visible = showDrawings.Value;
            link = new LinkService(server, rateHz.Value, Version) { Draw = draw };
            try
            {
                tools = new MapTools(draw, world, Config);
                hud = new HudLabels(draw, world, tools, Config, showTeam);
                share = new DrawShare(draw, gate, Logger);
                new HarmonyLib.Harmony("NOPlannerLink.MapTools").PatchAll(typeof(MapToolPatches));
                draw.Mine.Changed += () => { if (saveAt < 0) saveAt = Time.unscaledTime + 2; };
            }
            catch (Exception e)
            {
                Logger.LogError("NOPlannerLink drawing tools unavailable (game changed?): " + e);
                tools = null;
                hud = null;
                share = null;
            }
            rateHz.SettingChanged += (_, __) => link.IntervalS = 1.0 / rateHz.Value;
            taskOverlay.Init(gameObject, promptVolume.Value);
            promptVolume.SettingChanged += (_, __) => taskOverlay.SetVolume(promptVolume.Value);
            link.Tasks.TimeoutS = promptSeconds.Value;
            promptSeconds.SettingChanged += (_, __) => link.Tasks.TimeoutS = promptSeconds.Value;
            link.TaskArrived += _ => taskOverlay.Chime();
            link.PairArrived += p => { taskOverlay.Chime(); Logger.LogInfo("Planner asking to connect (" + (p.Origin ?? "no origin") + "): allow it in game"); };
            void ApplyKeys() => link.SetTaskKeys(tasksEnabled.Value ? KeyText(acceptKey.Value) : null, tasksEnabled.Value ? KeyText(declineKey.Value) : null);
            ApplyKeys();
            tasksEnabled.SettingChanged += (_, __) => ApplyKeys();
            acceptKey.SettingChanged += (_, __) => ApplyKeys();
            declineKey.SettingChanged += (_, __) => ApplyKeys();
        }

        /// <summary>"RightControl + Y" → "RCtrl+Y" (shown in game and in the pilot's planner).</summary>
        private static string KeyText(KeyboardShortcut k)
        {
            string Name(KeyCode c) => c switch
            {
                KeyCode.RightControl => "RCtrl", KeyCode.LeftControl => "LCtrl", KeyCode.RightShift => "RShift", KeyCode.LeftShift => "LShift",
                KeyCode.RightAlt => "RAlt", KeyCode.LeftAlt => "LAlt", _ => c.ToString(),
            };
            var parts = new System.Collections.Generic.List<string>();
            foreach (var m in k.Modifiers) parts.Add(Name(m));
            parts.Add(Name(k.MainKey));
            return string.Join("+", parts);
        }

        private void OnGUI()
        {
            if (link == null) return;
            try
            {
                tools?.OnGUI();
                hud?.OnGUI();
                if (link.Pairing != null) taskOverlay.DrawPairing(link.Pairing, Time.unscaledTimeAsDouble, KeyText(acceptKey.Value), KeyText(declineKey.Value));
                else if (tasksEnabled.Value) taskOverlay.Draw(link.Tasks, Time.unscaledTimeAsDouble, KeyText(acceptKey.Value), KeyText(declineKey.Value));
            }
            catch (Exception) { /* never break the game's GUI */ }
        }

        /// <summary>mod 1.7: drawings on the map, navigation, 3D labels, sharing, and keeping my drawings per mission.</summary>
        private void DrawTick()
        {
            if (world == null || tools == null) return;
            var now = Time.unscaledTime;
            // A new mission: forget the old drawings, bring back what was saved for this one.
            var mission = GameManager.gameState.IsSingleOrMultiplayer() ? MissionManager.CurrentMission : null;
            if (!ReferenceEquals(mission, drawMission))
            {
                SaveDrawings();
                drawMission = mission;
                draw.Reset();
                drawFile = mission != null ? DrawingsFile(mission!.Name) : null;
                if (drawFile != null && System.IO.File.Exists(drawFile))
                {
                    try { draw.LoadJson(System.IO.File.ReadAllText(drawFile)); }
                    catch (Exception e) { Logger.LogWarning("Couldn't read saved drawings: " + e.Message); }
                }
                saveAt = -1;
            }
            if (mission == null) return;
            share?.Tick();
            tools.Tick();
            Aircraft? me = null;
            var flying = GameManager.GetLocalAircraft(out me) && me != null && !me.disabled;
            if (flying && now >= nextNav)
            {
                nextNav = now + 0.25f;
                var p = me!.GlobalPosition();
                var airborne = me!.radarAlt > 5f && me.speed > 25f;
                draw.Nav.Update(p.x, p.z, me.transform.eulerAngles.y, airborne, id => { var a = world.Anchor(id); return a.Gone || a.Lost ? ((double, double)?)null : (a.X, a.Z); });
            }
            if (now >= nextDrawCheck)
            {
                nextDrawCheck = now + 0.2f;
                var list = DrawRender.ResolveAll(draw, world.Anchor, mine: draw.ShowMine, team: showTeam.Value);
                (double, double)? pos = null;
                (double, double, double)? pos3 = null;
                if (flying) { var p = me!.GlobalPosition(); pos = (p.x, p.z); pos3 = (p.x, p.z, p.y); }
                var key = DrawRender.Key(list, draw.Nav, pos, tools.Metric) + (draw.ShowMine ? "" : "h");
                if (key != drawKey)
                {
                    drawKey = key;
                    drawOverlay.Set(DrawRender.Build(list, draw.Nav, pos3, tools.Metric, world.Anchor));
                }
            }
            drawOverlay.Visible = DynamicMap.mapMaximized || showOnMinimap.Value;
            drawOverlay.Tick();
            hud?.Tick();
            if (saveAt > 0 && now >= saveAt) SaveDrawings();
        }

        private static string DrawingsFile(string? missionName)
        {
            var safe = string.Concat((missionName ?? "mission").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_'));
            return System.IO.Path.Combine(Paths.ConfigPath, "NOPlannerLink", "drawings", safe + ".json");
        }

        private void SaveDrawings()
        {
            saveAt = -1;
            if (drawFile == null) return;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(drawFile)!);
                System.IO.File.WriteAllText(drawFile, draw.SaveJson());
            }
            catch (Exception e) { Logger.LogWarning("Couldn't save drawings: " + e.Message); }
        }

        private void Update()
        {
            if (link == null || gate == null || world == null) return;
            // Never let a game-API change break the game: log (rate-limited) and carry on.
            try
            {
                gate.Tick();
                logistics?.Tick();
                link.Tick(Time.unscaledTimeAsDouble, world);
                if (link.Pairing != null)
                {
                    // mod 1.8: allowing a planner works even with co-pilot tasks off (nothing is sent until allowed).
                    if (acceptKey.Value.IsDown()) link.AnswerPairing(true, Time.unscaledTimeAsDouble);
                    else if (declineKey.Value.IsDown()) link.AnswerPairing(false, Time.unscaledTimeAsDouble);
                }
                else if (tasksEnabled.Value && link.Tasks.Current != null)
                {
                    if (acceptKey.Value.IsDown()) link.AnswerTask(true, Time.unscaledTimeAsDouble, world);
                    else if (declineKey.Value.IsDown()) link.AnswerTask(false, Time.unscaledTimeAsDouble, world);
                }
                world.Overlay.Tick();
                DrawTick();
            }
            catch (Exception e)
            {
                if (Time.unscaledTime >= nextErrorLog)
                {
                    nextErrorLog = Time.unscaledTime + 10f;
                    Logger.LogError("NOPlannerLink update failed: " + e);
                }
            }
        }

        private void OnDestroy()
        {
            SaveDrawings();
            tools?.Dispose();
            hud?.Dispose();
            drawOverlay.Dispose();
            world?.Overlay.Dispose();
            server?.Dispose();
        }
        private void OnApplicationQuit() => server?.Dispose();
    }
}
