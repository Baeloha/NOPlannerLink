using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Mirage;
using Mirage.Serialization;
using NOPlannerLink.Core;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>Client → host: a planner logistics command (JSON); host → client: logistics state / reply (JSON).</summary>
    public struct NoplLogi { public string Json; }

    /// <summary>
    /// mod 1.6 logistics in the real game. The HOST (or single-player) keeps the book (LinkCore LogisticsBook), charges
    /// faction funds, and makes the game fly it:
    ///  - FactionHQ.DeployAIAircraft (every 5 s, server): when an AI slot is free and a request of that faction waits, spawn
    ///    its helicopter instead (Airbase.TrySpawnAircraft with a cargo loadout; the airframe is added to supply first —
    ///    it was paid for) and skip the normal AI spawn this tick. The new aircraft is tagged in RegisterFactionUnit.
    ///  - AIHeloTransportState.SearchForLandingSpot (re-run every 3 s): for a tagged aircraft, aim at the next undelivered
    ///    drop point (land there, 100 m radius).
    ///  - AIHeloTransportState.DeployCargo: the current point is delivered; after the last, the game's own logic flies home
    ///    (the nearest base, or the requested one via PilotBaseState.FindNearestAirbase).
    ///  - Definition of done (LogisticsBook): the run ends — always as "done", with a reason — when the helicopter touches
    ///    down at an airfield after its drops (AIHeloLandingState.touchedDown), is shot down / crashes (KIA) / its crew ejects (Ejected) — still an attempt,
    ///    leaves the faction, or times out (10 min without progress to the next point → the rest is given up; 10 min
    ///    after the last drop without landing). A cargo bay that is empty while points are left gives the rest up too.
    ///    Then the helicopter is released: a normal AI again.
    /// Clients forward planner commands to the host over a Mirage message and get their state back the same way.
    /// Config Logistics.Enabled (host) gates it, like AllowEverything.
    /// </summary>
    internal sealed class Logistics : ILogisticsLink, ILogiEconomy
    {
        internal static Logistics? Instance;
        private readonly ConfigEntry<bool> enabled;
        private readonly HostGate gate;
        private readonly ManualLogSource log;
        public readonly LocalLogistics Local;

        private object? serverRegisteredOn, clientRegisteredOn;
        private readonly Dictionary<INetworkPlayer, (int version, float at)> sentTo = new Dictionary<INetworkPlayer, (int, float)>();
        private readonly List<string> fromHost = new List<string>();
        private bool hostAnswered;
        private object? missionRef;

        /// <summary>Spawned but not yet registered: request id per HQ + definition (matched in RegisterFactionUnit).</summary>
        /// <summary>
        /// Logistics spawns in progress: noted BEFORE Airbase.TrySpawnAircraft, because the hangar may spawn and register the
        /// aircraft inside that call (no door wait), and it replaces the loadout with a random AI one
        /// (Hangar.SpawnAircraft → WeaponManager.SelectAIAircraftWeapons) — patched to return the cargo loadout instead.
        /// </summary>
        private readonly List<(FactionHQ hq, AircraftDefinition def, LogiRequest req, float at, Loadout loadout)> pendingSpawns = new List<(FactionHQ, AircraftDefinition, LogiRequest, float, Loadout)>();
        private static readonly FieldInfo? FWmAircraft = AccessTools.Field(typeof(WeaponManager), "aircraft");
        private readonly Dictionary<LogiRequest, Loadout> loadouts = new Dictionary<LogiRequest, Loadout>();
        /// <summary>The bay being unloaded right now (the game unloads a bay as a timed salvo), and since when.</summary>
        private readonly Dictionary<Aircraft, (WeaponStation station, float since)> unloading = new Dictionary<Aircraft, (WeaponStation, float)>();
        private readonly Dictionary<Aircraft, Airbase> homeBases = new Dictionary<Aircraft, Airbase>();
        private static readonly FieldInfo? FPilot = AccessTools.Field(typeof(PilotBaseState), "pilot");
        /// <summary>Tagged aircraft → request; the point the AI is flying to now.</summary>
        private readonly Dictionary<Aircraft, LogiRequest> tagged = new Dictionary<Aircraft, LogiRequest>();
        private readonly Dictionary<Aircraft, double> spawnedAt = new Dictionary<Aircraft, double>();
        private static readonly FieldInfo? FEjected = AccessTools.Field(typeof(Aircraft), "ejected");
        private static readonly FieldInfo? FTouchedDown = AccessTools.Field(typeof(AIHeloLandingState), "touchedDown");

        /// <summary>The run is over for this helicopter: from now on it is a normal AI.</summary>
        private void Release(Aircraft ac)
        {
            tagged.Remove(ac);
            spawnedAt.Remove(ac);
            unloading.Remove(ac);
            homeBases.Remove(ac);
            foreach (var k in spots.Keys.Where(k => !tagged.ContainsValue(k.req)).ToArray()) spots.Remove(k);
        }

        /// <summary>A lost helicopter: crew ejected → Ejected, otherwise (shot down, crashed, gone) → KIA.</summary>
        private static string LostOutcome(Aircraft? ac) => ac != null && FEjected?.GetValue(ac) is bool e && e ? LogiState.Ejected : LogiState.KIA;

        /// <summary>Cargo items still aboard (all cargo stations).</summary>
        private static int CargoLeft(Aircraft ac)
        {
            var n = 0;
            foreach (var st in ac.weaponStations) if (st?.WeaponInfo != null && st.WeaponInfo.cargo) n += st.Ammo;
            return n;
        }

        private static readonly FieldInfo? FAirdrop = AccessTools.Field(typeof(AIHeloTransportState), "airdrop");
        private static readonly FieldInfo? FDest = AccessTools.Field(typeof(AIHeloTransportState), "transportDestination");
        private static readonly FieldInfo? FApproach = AccessTools.Field(typeof(AIHeloTransportState), "approachDirection");
        private static readonly FieldInfo? FMode = AccessTools.Field(typeof(AIHeloTransportState), "transportMode");
        private static readonly FieldInfo? FDeployed = AccessTools.Field(typeof(AIHeloTransportState), "deployedCargo");
        private static readonly FieldInfo? FStateAircraft = AccessTools.Field(typeof(PilotBaseState), "aircraft");
        private static readonly FieldInfo? FNearestAirbase = AccessTools.Field(typeof(PilotBaseState), "nearestAirbase");
        private static readonly FieldInfo? FActiveAI = AccessTools.Field(typeof(FactionHQ), "activeAIAircraft");

        static Logistics()
        {
            Writer<NoplLogi>.Write = (w, m) => w.WriteString(m.Json);
            Reader<NoplLogi>.Read = r => new NoplLogi { Json = r.ReadString() };
            MessagePacker.RegisterMessage<NoplLogi>();
        }

        public Logistics(ConfigEntry<bool> enabled, ConfigEntry<float> minutesPerDrop, ConfigEntry<int> maxQueued, HostGate gate, ManualLogSource log)
        {
            this.enabled = enabled;
            this.gate = gate;
            this.log = log;
            Local = new LocalLogistics(this, LocalPlayer, () => (IsAuthority && Allowed, IsAuthority && !Allowed ? "the host hasn't enabled logistics (NOPlannerLink config Logistics.Enabled)" : null));
            Local.Book.CooldownPerDropS = minutesPerDrop.Value * 60;
            Local.Book.MaxQueuedPerPlayer = maxQueued.Value;
            minutesPerDrop.SettingChanged += (_, __) => Local.Book.CooldownPerDropS = minutesPerDrop.Value * 60;
            maxQueued.SettingChanged += (_, __) => Local.Book.MaxQueuedPerPlayer = maxQueued.Value;
            Instance = this;
            new Harmony("NOPlannerLink.Logistics").PatchAll(typeof(Patches));
        }

        /// <summary>This game decides (single-player or the host).</summary>
        private bool IsAuthority => GameManager.gameState == GameState.SinglePlayer || gate.IsHost;
        /// <summary>Single-player always; a hosted game when the host's config allows it.</summary>
        private bool Allowed => GameManager.gameState == GameState.SinglePlayer || enabled.Value;

        private static double Now => Time.unscaledTimeAsDouble;

        private static LogiPlayer? Identity(Player? p)
        {
            if (p == null) return null;
            var hq = p.HQ;
            return new LogiPlayer("p" + p.PlayerIndex, p.GetDisplayName(PlayerNameContext.Other), hq != null && hq.faction != null ? hq.faction.factionName : "");
        }

        private LogiPlayer? LocalPlayer() => GameManager.GetLocalPlayer<Player>(out var me) ? Identity(me) : null;

        // ---------- ILogisticsLink (the local planner) ----------

        public bool Enabled(out string? reason)
        {
            if (!GameManager.gameState.IsSingleOrMultiplayer()) { reason = "not in a mission"; return false; }
            if (IsAuthority) return Local.Enabled(out reason);
            if (!hostAnswered) { reason = "the host needs NOPlannerLink 1.6 with logistics enabled"; return false; }
            reason = null;
            return true; // the host's state messages carry the real answer
        }

        public string? FromPlanner(string json, double now)
        {
            if (IsAuthority) return Local.FromPlanner(json, now);
            var client = NetworkManagerNuclearOption.IsLoaded ? NetworkManagerNuclearOption.i.Client : null;
            if (client == null || !client.IsConnected || !hostAnswered)
                return LogisticsBook.Reply(JsonFields.GetString(json, "id") ?? "", false, "the host needs NOPlannerLink 1.6 with logistics enabled");
            client.Send(new NoplLogi { Json = json });
            return null; // the host answers with a NoplLogi reply
        }

        public void Poll(double now, List<string> into)
        {
            if (IsAuthority) Local.Poll(now, into);
            else
            {
                into.AddRange(fromHost);
                fromHost.Clear();
            }
        }

        // ---------- ILogiEconomy (host) ----------

        public string? Quote(string aircraft, IReadOnlyList<string> mounts, out double price, out int items, out string cargoName)
        {
            price = 0;
            items = 0;
            cargoName = "";
            if (aircraft != "UtilityHelo1" && aircraft != "QuadVTOL1") return "only the UH-90 Ibis and VL-49 Tarantula can fly logistics";
            if (!(Encyclopedia.Lookup.TryGetValue(aircraft, out var u) && u is AircraftDefinition def)) return "unknown aircraft";
            var sets = def.unitPrefab != null ? def.unitPrefab.GetComponentInChildren<WeaponManager>(true)?.hardpointSets : null;
            if (sets == null) return "aircraft has no cargo bay";
            var names = new List<string>();
            price = def.value;
            var usedSets = new HashSet<int>();
            foreach (var key in mounts)
            {
                if (!Encyclopedia.WeaponLookup.TryGetValue(key, out var mount) || mount.info == null || !mount.info.cargo) return $"'{key}' isn't cargo";
                var idx = CargoSetFor(sets, key, usedSets);
                if (idx < 0) return $"{mount.mountName} doesn't fit this helicopter's cargo bay";
                usedSets.Add(idx);
                items += 1; // one drop point per loaded bay
                price += mount.info.costPerRound * Math.Max(1, mount.ammo);
                names.Add(mount.mountName);
            }
            cargoName = string.Join(" + ", names);
            return null;
        }

        /// <summary>The cargo-bay hardpoint set that offers this mount and isn't used yet (whole bay, front, rear).</summary>
        private static int CargoSetFor(HardpointSet[] sets, string mountKey, HashSet<int> used)
        {
            for (var i = 0; i < sets.Length; i++)
            {
                var s = sets[i];
                if (used.Contains(i) || s?.name == null || s.name.IndexOf("cargo", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (s.weaponOptions.Any(w => w != null && w.jsonKey == mountKey)) return i;
            }
            return -1;
        }

        public double Funds(string faction) => FactionRegistry.HqFromName(faction) is FactionHQ hq ? hq.factionFunds : 0;

        public bool Charge(string faction, double amount)
        {
            var hq = FactionRegistry.HqFromName(faction);
            if (hq == null || hq.factionFunds < amount) return false;
            hq.AddFunds(-(float)amount);
            return true;
        }

        public void Refund(string faction, double amount) => FactionRegistry.HqFromName(faction)?.AddFunds((float)amount);

        // ---------- per frame ----------

        public void Tick()
        {
            // a new mission (or the menu): forget everything; the old factions' money is gone with it
            var mission = MissionManager.CurrentMission;
            if (!ReferenceEquals(mission, missionRef))
            {
                missionRef = mission;
                Local.Book.Clear();
                tagged.Clear();
                spawnedAt.Clear();
                pendingSpawns.Clear();
                spots.Clear();
            }
            if (!NetworkManagerNuclearOption.IsLoaded) return;
            var nm = NetworkManagerNuclearOption.i;
            if (nm.Server != null && nm.Server.Active)
            {
                if (!ReferenceEquals(serverRegisteredOn, nm.Server.MessageHandler))
                {
                    nm.Server.MessageHandler.RegisterHandler<NoplLogi>(OnClientCommand, false);
                    serverRegisteredOn = nm.Server.MessageHandler;
                    sentTo.Clear();
                }
                SendStatesToClients();
            }
            else if (nm.Client != null && nm.Client.IsConnected)
            {
                if (!ReferenceEquals(clientRegisteredOn, nm.Client.MessageHandler))
                {
                    nm.Client.MessageHandler.RegisterHandler<NoplLogi>(OnHostMessage, false);
                    clientRegisteredOn = nm.Client.MessageHandler;
                    hostAnswered = false;
                }
            }
            // forget spawns that never showed up
            pendingSpawns.RemoveAll(p => Time.unscaledTime - p.at > 90);
            // tagged helicopters: lost, cargo bay empty with points left, timeouts (see LogisticsBook: definition of done)
            var now = Now;
            foreach (var kv in tagged.ToArray())
            {
                var ac = kv.Key;
                var req = kv.Value;
                if (ac == null || ac.disabled)
                {
                    Local.Book.Ended(req, null, LostOutcome(ac));
                    Release(ac!);
                    continue;
                }
                if (req.State == LogiState.Flying && req.NextPoint >= 0 && spawnedAt.TryGetValue(ac, out var t0) && now - t0 > 30 && CargoLeft(ac) == 0)
                {
                    Local.Book.Abandon(req, "cargo bay empty", now);
                    log.LogInfo($"Logistics {req.Id}: cargo bay empty, {req.Points.Count - req.DeliveredCount} point(s) not delivered");
                }
                // the way home: fly it in the transport behaviour (normal cruise, aimed at the home airfield by
                // SteerTransport); the game's landing behaviour (slow, 45 m) only for the last 700 m
                if (req.State == LogiState.Returning && !Unloading(ac) && ac.pilots != null && ac.pilots.Length > 0 && ac.pilots[0] is Pilot pilot)
                {
                    var home = HomeBase(ac, req);
                    if (home != null)
                    {
                        var hp = Global(home.center.position);
                        var ap = ac.GlobalPosition();
                        var far = (hp.x - ap.x) * (hp.x - ap.x) + (hp.z - ap.z) * (hp.z - ap.z) > 700f * 700f;
                        if (far && !(pilot.currentState is AIHeloTransportState) && !(pilot.currentState is AIHeloTakeoffState) && pilot.AIHeloTransportState != null)
                            pilot.SwitchState(pilot.AIHeloTransportState);
                        else if (!far && !(pilot.currentState is AIHeloLandingState) && pilot.AIHeloLandingState != null)
                            pilot.SwitchState(pilot.AIHeloLandingState);
                    }
                }
            }
            Local.Book.CheckTimeouts(now, r =>
            {
                foreach (var kv in tagged.Where(x => x.Value == r).ToArray()) Release(kv.Key);
            });
        }

        /// <summary>Host: a modded client's planner sent a command (the client said hello to HostGate).</summary>
        private void OnClientCommand(INetworkPlayer np, NoplLogi msg)
        {
            var p = Identity(PlayerOf(np));
            if (p == null) return;
            var id = JsonFields.GetString(msg.Json, "id") ?? "";
            var reply = JsonFields.GetString(msg.Json, "op") == "cancel" ? Local.Cancel(p.Value, id) : Local.Submit(p.Value, msg.Json, Now);
            np.Send(new NoplLogi { Json = reply });
            sentTo.Remove(np); // send fresh state now
        }

        private static Player? PlayerOf(INetworkPlayer np) => np.Identity != null ? np.Identity.GetComponent<Player>() : null;

        private void SendStatesToClients()
        {
            var server = NetworkManagerNuclearOption.i.Server;
            foreach (var np in gate.ModdedClients)
            {
                if (!server.AllPlayers.Contains(np)) continue;
                var known = sentTo.TryGetValue(np, out var s);
                if (known && s.version == Local.Book.Version && Time.unscaledTime - s.at < 5) continue;
                var p = Identity(PlayerOf(np));
                if (p == null) continue;
                np.Send(new NoplLogi { Json = Local.StateFor(p.Value, Now) });
                sentTo[np] = (Local.Book.Version, Time.unscaledTime);
            }
        }

        /// <summary>Client: the host's state or reply for my planner.</summary>
        private void OnHostMessage(INetworkPlayer _, NoplLogi msg)
        {
            hostAnswered = true;
            if (fromHost.Count < 50) fromHost.Add(msg.Json);
        }

        // ---------- the game side (host) ----------

        /// <summary>DeployAIAircraft prefix: true = a logistics flight took this tick's AI slot.</summary>
        internal bool TrySpawnLogistics(FactionHQ hq)
        {
            if (!Allowed || hq?.faction == null) return false;
            var req = Local.Book.NextQueued(hq.faction.factionName);
            if (req == null || pendingSpawns.Any(p => p.req == req)) return false;
            if (!(FActiveAI?.GetValue(hq) is List<Aircraft> active) || active.Count >= AILimit(hq)) return false;
            if (!(Encyclopedia.Lookup.TryGetValue(req.Aircraft, out var u) && u is AircraftDefinition def)) return false;
            var loadout = CargoLoadout(def, req.Mounts);
            if (loadout == null) return false;
            var from = req.Points.Count > 0 ? new Vector3((float)req.Points[0].x, 0, (float)req.Points[0].z) : Vector3.zero;
            // requested takeoff base first, then the nearest that can spawn this helicopter
            var bases = hq.GetAirbases().Where(a => a != null && !a.disabled && a.CanSpawnAircraft(def)).ToList();
            var chosen = req.Takeoff != null ? bases.FirstOrDefault(a => AirbaseId(a) == req.Takeoff) : null;
            foreach (var ab in (chosen != null ? new[] { chosen } : Array.Empty<Airbase>()).Concat(bases.OrderBy(a => (Global(a.center.position) - from).sqrMagnitude)))
            {
                hq.AddSupplyUnit(def, 1); // the airframe was paid for with the request
                var entry = (hq, def, req, Time.unscaledTime, loadout);
                loadouts[req] = loadout;
                pendingSpawns.Add(entry); // before the call: the spawn may happen inside it
                var livery = new LiveryKey(0);
                var res = ab.TrySpawnAircraft(null!, def, livery, loadout, def.aircraftParameters.DefaultFuelLevel);
                if (res.Allowed)
                {
                    log.LogInfo($"Logistics {req.Id}: {def.unitName} spawning at {AirbaseId(ab)} for {req.PlayerName}{(res.DelayedSpawn ? " (after the hangar doors open)" : "")}");
                    return true;
                }
                pendingSpawns.Remove(entry);
                hq.AddSupplyUnit(def, -1);
            }
            return false;
        }

        private static string AirbaseId(Airbase a) => a.SavedAirbase?.UniqueName ?? a.NetworknetworkUniqueName ?? a.name;

        private static Vector3 Global(Vector3 local) => local.ToGlobalPosition().AsVector3();

        /// <summary>Same AI limit as FactionHQ.DeployAIAircraft.</summary>
        private static int AILimit(FactionHQ hq)
        {
            var friendly = hq.GetPlayers(false).Count;
            var enemy = 0;
            foreach (var other in FactionRegistry.GetAllHQs()) if (other != null && other != hq) enemy += other.GetPlayers(false).Count;
            return (int)(hq.AIAircraftLimit + enemy * hq.addAIPerEnemyPlayer - friendly * hq.reduceAIPerFriendlyPlayer);
        }

        /// <summary>An empty loadout with the requested mounts in the cargo-bay hardpoint sets.</summary>
        private static Loadout? CargoLoadout(AircraftDefinition def, List<string> mounts)
        {
            var sets = def.unitPrefab != null ? def.unitPrefab.GetComponentInChildren<WeaponManager>(true)?.hardpointSets : null;
            if (sets == null) return null;
            var loadout = new Loadout { weapons = new List<WeaponMount>(new WeaponMount[sets.Length]) };
            var used = new HashSet<int>();
            foreach (var key in mounts)
            {
                var idx = CargoSetFor(sets, key, used);
                if (idx < 0 || !Encyclopedia.WeaponLookup.TryGetValue(key, out var m)) return null;
                used.Add(idx);
                loadout.weapons[idx] = m;
            }
            return loadout;
        }

        /// <summary>RegisterFactionUnit postfix: tag the logistics helicopter we just spawned.</summary>
        internal void OnUnitRegistered(FactionHQ hq, Unit unit)
        {
            if (!(unit is Aircraft ac) || ac.Player != null) return;
            if (tagged.TryGetValue(ac, out var known))
            {
                Local.Book.SetUnit(known, GameWorld.IdOf(ac)); // its network id is known now
                return;
            }
            // fallback (normally tagged earlier, when its loadout was chosen)
            var i = pendingSpawns.FindIndex(p => p.hq == hq && p.def == ac.definition);
            if (i < 0) return;
            var req = pendingSpawns[i].req;
            pendingSpawns.RemoveAt(i);
            Tag(ac, req, "registered");
        }

        private void Tag(Aircraft ac, LogiRequest req, string how)
        {
            if (tagged.ContainsKey(ac)) return;
            tagged[ac] = req;
            spawnedAt[ac] = Now;
            Local.Book.Spawned(req, GameWorld.IdOf(ac), Now);
            log.LogInfo($"Logistics {req.Id}: {ac.definition?.unitName} tagged ({how}), {req.Points.Count} drop point(s), cargo {req.Mount}");
        }

        /// <summary>
        /// WeaponManager.SelectAIAircraftWeapons postfix: the hangar is choosing the new AI aircraft's loadout. For our
        /// logistics spawn, use the cargo loadout that was paid for (not a random AI one) and tag the aircraft now.
        /// </summary>
        internal void OnSelectAIWeapons(WeaponManager wm, ref Loadout result)
        {
            if (!(FWmAircraft?.GetValue(wm) is Aircraft ac) || ac.definition == null) return;
            // already tagged (it registered first, inside the spawn call): still give it the paid cargo, not a random loadout
            if (tagged.TryGetValue(ac, out var known) && loadouts.TryGetValue(known, out var paid))
            {
                result = paid;
                log.LogInfo($"Logistics {known.Id}: cargo loadout set");
                return;
            }
            if (pendingSpawns.Count == 0) return;
            var hq = ac.NetworkHQ;
            var i = pendingSpawns.FindIndex(p => p.def == ac.definition && (hq == null || p.hq == hq));
            if (i < 0) return;
            var entry = pendingSpawns[i];
            pendingSpawns.RemoveAt(i);
            result = entry.loadout;
            Tag(ac, entry.req, "cargo loadout set");
        }

        /// <summary>RemoveFactionUnit postfix: the logistics aircraft left (landed and despawned, or lost).</summary>
        internal void OnUnitRemoved(Unit unit)
        {
            if (!(unit is Aircraft ac) || !tagged.TryGetValue(ac, out var req)) return;
            Release(ac);
            if (ac.disabled) Local.Book.Ended(req, null, LostOutcome(ac));
            else Local.Book.Ended(req, req.NextPoint >= 0 ? "left before every point was delivered" : null);
        }

        /// <summary>Where a tagged helicopter delivers drop point i: a level, clear landing spot, or an airdrop.</summary>
        private struct Spot
        {
            public GlobalPosition Point;
            public bool Airdrop;
            public float Slope, Step, Dist;
        }
        private readonly Dictionary<(LogiRequest req, int i), Spot> spots = new Dictionary<(LogiRequest, int), Spot>();

        /// <summary>How far from the drop point a landing spot may be.</summary>
        internal const float SpotSearchRadius = 260f;
        /// <summary>Airdrops fly over at this height above the ground (the game's own airdrop height: the cargo's parachute opens).</summary>
        internal const float AirdropHeight = 200f;

        /// <summary>Ground under (x, z) (global): height, slope in degrees; false = no ground (off the map) or water.</summary>
        private static bool Ground(double x, double z, out float h, out float slope)
        {
            h = 0;
            slope = 90;
            var top = new GlobalPosition((float)x, 6000f, (float)z).ToLocalPosition();
            var bottom = new GlobalPosition((float)x, -1000f, (float)z).ToLocalPosition();
            if (!Physics.Linecast(top, bottom, out var hit, PhysicsLayers.StaticsMask)) return false;
            if (hit.point.y <= Datum.LocalSeaY + 0.5f) return false;
            h = hit.point.ToGlobalPosition().y;
            slope = Vector3.Angle(hit.normal, Vector3.up);
            return true;
        }

        /// <summary>
        /// The game's own landing search (TransportDestination.UpdateTouchdownPoint) accepts slopes up to 20° and only
        /// looks at single points, and when it finds nothing it keeps an OLD touchdown point (the previous drop, or a
        /// spot at sea level) — the helicopter then hovers down toward that height, i.e. into the mountain. So the mod
        /// picks the spot itself, once per drop point: rings around the point (every 20 m out to 260 m), a spot counts only
        /// if the ground under the whole helicopter (centre + 8 points at its radius) is level (≤ 10° and ≤ 8° of step
        /// across it), nothing stands in the rotor disc (sphere cast), it isn't water, and the game's drop-zone book says
        /// it's clear. Best = flattest, then nearest. No such spot → airdrop: fly over at 200 m and drop by parachute.
        /// </summary>
        private Spot FindSpot(Aircraft ac, (double x, double z) p)
        {
            var r = Mathf.Clamp(ac.maxRadius, 8f, 20f);
            var maxStep = r * Mathf.Tan(8f * Mathf.Deg2Rad);
            Spot? best = null;
            var bestScore = float.MaxValue;
            var hq = ac.NetworkHQ;
            for (var ring = 0f; ring <= SpotSearchRadius; ring += 20f)
            {
                var n = ring == 0 ? 1 : Math.Max(8, (int)(2 * Math.PI * ring / 25f));
                for (var k = 0; k < n; k++)
                {
                    var a = (k + (ring / 20f) * 0.5f) / n * 2 * Math.PI;
                    var x = p.x + Math.Sin(a) * ring;
                    var z = p.z + Math.Cos(a) * ring;
                    if (!Ground(x, z, out var h, out var slope) || slope > 10f) continue;
                    var step = 0f;
                    var ok = true;
                    for (var j = 0; j < 8 && ok; j++)
                    {
                        var b = j / 8.0 * 2 * Math.PI;
                        if (!Ground(x + Math.Sin(b) * r, z + Math.Cos(b) * r, out var hj, out var sj) || sj > 25f) ok = false;
                        else step = Math.Max(step, Math.Abs(hj - h));
                    }
                    if (!ok || step > maxStep) continue;
                    // something in the rotor disc (building, rock, wreck): the sphere stops well above the ground
                    var from = new GlobalPosition((float)x, h + 80f, (float)z).ToLocalPosition();
                    if (Physics.SphereCast(from, r, Vector3.down, out var hit, 80f, PhysicsLayers.StaticsMask) && hit.distance < 80f - r - step - 2.5f) continue;
                    var gp = new GlobalPosition((float)x, h, (float)z);
                    if (hq != null && !hq.IsDropZoneClear(gp)) continue;
                    var score = slope / 10f + step / maxStep + ring / SpotSearchRadius;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = new Spot { Point = gp, Slope = slope, Step = step, Dist = ring };
                    }
                }
                // a very good spot close in: stop looking
                if (best is Spot b0 && b0.Slope < 4f && b0.Step < maxStep * 0.4f) break;
            }
            if (best is Spot found) return found;
            Ground(p.x, p.z, out var gh, out var gs);
            return new Spot { Point = new GlobalPosition((float)p.x, gh, (float)p.z), Airdrop = true, Slope = gs };
        }

        private Spot SpotFor(Aircraft ac, LogiRequest req, int i)
        {
            if (spots.TryGetValue((req, i), out var known)) return known;
            var spot = FindSpot(ac, req.Points[i]);
            spots[(req, i)] = spot;
            log.LogInfo(spot.Airdrop
                ? $"Logistics {req.Id}: drop {i + 1}: no level spot within {SpotSearchRadius:0} m (slope {spot.Slope:0}° at the point) — airdrop from {AirdropHeight:0} m"
                : $"Logistics {req.Id}: drop {i + 1}: landing {spot.Dist:0} m from the point (slope {spot.Slope:0.0}°, step {spot.Step:0.0} m, ground {spot.Point.y:0} m)");
            return spot;
        }

        private static readonly Type? TDest = FDest?.FieldType;
        private static readonly FieldInfo? FDValid = TDest != null ? AccessTools.Field(TDest, "validMission") : null;
        private static readonly FieldInfo? FDLZ = TDest != null ? AccessTools.Field(TDest, "LZ") : null;
        private static readonly FieldInfo? FDTouch = TDest != null ? AccessTools.Field(TDest, "touchdownPoint") : null;
        private static readonly FieldInfo? FDSlope = TDest != null ? AccessTools.Field(TDest, "slope") : null;

        /// <summary>Aim the transport behaviour straight at a point (no game search, no stand-off from enemies).</summary>
        private static void SetDestination(AIHeloTransportState state, GlobalPosition point, bool airdrop)
        {
            if (FDest == null) return;
            var dest = FDest.GetValue(state); // a private nested struct: work on the boxed copy, then store it back
            FDValid?.SetValue(dest, true);
            FDLZ?.SetValue(dest, point);
            FDTouch?.SetValue(dest, point);
            FDSlope?.SetValue(dest, 0f); // "satisfied": the game never moves it
            FDest.SetValue(state, dest);
            FAirdrop?.SetValue(state, airdrop);
            FMode?.SetValue(state, Enum.ToObject(FMode.FieldType, 0)); // CombatVehicle: land at the point (or airdrop) and unload
        }

        /// <summary>
        /// SearchForLandingSpot postfix (the game's search is skipped for tagged helicopters): fly to the next undelivered
        /// drop point's spot — land there, or airdrop over it — and after the last one, home.
        /// </summary>
        internal void SteerTransport(AIHeloTransportState state)
        {
            if (!(FStateAircraft?.GetValue(state) is Aircraft ac) || !tagged.TryGetValue(ac, out var req)) return;
            var next = req.NextPoint;
            if (next >= 0)
            {
                var spot = SpotFor(ac, req, next);
                SetDestination(state, spot.Point, spot.Airdrop);
                state.stateDisplayName = $"Logistics drop {next + 1}/{req.Points.Count} ({(spot.Airdrop ? "airdrop" : "landing")}, {req.PlayerName})";
            }
            else
            {
                // returning: cruise to the home airfield (the landing behaviour takes over near it)
                var home = HomeBase(ac, req);
                if (home == null) return;
                SetDestination(state, home.center.position.ToGlobalPosition(), false);
                state.stateDisplayName = $"Logistics: returning to {AirbaseId(home)}";
            }
        }

        /// <summary>
        /// FixedUpdateState postfix, landing approach only: the game hovers toward the spot at its height + 20 m while it
        /// closes in; coming up from a valley or across a ridge that can drag the helicopter through the slope. Below the
        /// spot's height, or with under 10 m of ground clearance more than 40 m out: climb in place first.
        /// </summary>
        internal void GuardApproach(AIHeloTransportState state)
        {
            if (!(FStateAircraft?.GetValue(state) is Aircraft ac) || !tagged.TryGetValue(ac, out var req)) return;
            var next = req.NextPoint;
            if (next < 0 || !spots.TryGetValue((req, next), out var spot) || spot.Airdrop || ac.autopilot == null) return;
            var pos = ac.GlobalPosition();
            var dx = spot.Point.x - pos.x;
            var dz = spot.Point.z - pos.z;
            var horiz = Mathf.Sqrt(dx * dx + dz * dz);
            if (horiz < 40f || horiz > 400f || ac.radarAlt < 2f) return;
            if (pos.y > spot.Point.y + 10f && ac.radarAlt > 10f) return;
            var groundHere = pos.y - ac.radarAlt;
            ac.autopilot.Hover(new GlobalPosition(pos.x, Math.Max(groundHere, spot.Point.y), pos.z), 35f, new Vector3(dx, 0, dz));
        }

        /// <summary>How far from the drop point the helicopter may be when it unloads (horizontal).</summary>
        internal const float DeployRadius = 400f;

        /// <summary>
        /// DeployCargo prefix, for a tagged helicopter (returns false = the game's own unload is skipped):
        ///  - unload ONLY at the current drop point (within 400 m; an airdrop releases a little early, as the game does) —
        ///    never on the way, never where the game picked, never after the run is done or given up;
        ///  - one bay at a time: the game would point at its last cargo bay and fire it, and that fire is a timed salvo, so
        ///    the bay isn't empty when the call returns. We fire the bay for this point the way the game does
        ///    (pilot.Fire), wait for it, and at the LAST point fire every bay still loaded, one after the other (one drop
        ///    point with front + rear loaded = both dropped there). The point counts as delivered when its last bay fires.
        /// </summary>
        internal bool DeployForPoint(AIHeloTransportState state)
        {
            if (!(FStateAircraft?.GetValue(state) is Aircraft ac) || !tagged.TryGetValue(ac, out var req)) return true;
            var next = req.NextPoint;
            if (next < 0) return false; // done or given up: the cargo stays aboard
            var pos = ac.GlobalPosition();
            var p = req.Points[next];
            var dx = pos.x - p.x;
            var dz = pos.z - p.z;
            var airdrop = spots.TryGetValue((req, next), out var spot) && spot.Airdrop;
            var radius = airdrop ? Math.Max(DeployRadius, ac.speed * 4.5f) : DeployRadius;
            if (dx * dx + dz * dz > radius * radius)
            {
                if (Time.unscaledTime - lastRefusedLog > 5)
                {
                    lastRefusedLog = Time.unscaledTime;
                    log.LogInfo($"Logistics {req.Id}: held the cargo, {Math.Sqrt(dx * dx + dz * dz):0} m from drop {next + 1}");
                }
                return false;
            }
            if (Unloading(ac)) return false; // still unloading a bay
            var stations = StationsFor(ac, req, next);
            var pilot = FPilot?.GetValue(state) as Pilot;
            if (stations.Count == 0 || pilot == null || ac.weaponManager == null) return false; // nothing aboard: Tick gives the rest up
            var station = stations[0];
            ac.weaponManager.currentWeaponStation = station;
            pilot.Fire();
            if (pilot.flightInfo != null)
            {
                pilot.flightInfo.LastCargoDelivery = Time.timeSinceLevelLoad;
                pilot.flightInfo.EnemyContact = true;
            }
            unloading[ac] = (station, Time.unscaledTime);
            var lastBay = stations.Count == 1;
            if (lastBay)
            {
                FDeployed?.SetValue(state, true);
                Local.Book.DeliveredPoint(req, next, Now, (pos.x, pos.z));
            }
            log.LogInfo($"Logistics {req.Id}: drop {next + 1}/{req.Points.Count} {(airdrop ? "airdropping" : "unloading")} {station.WeaponInfo?.weaponName} {Math.Sqrt(dx * dx + dz * dz):0} m from the point{(lastBay ? "" : $", {stations.Count - 1} more bay(s) here")}");
            return false;
        }
        private float lastRefusedLog;

        /// <summary>
        /// The cargo bays to unload at drop point i: the bay holding the i-th requested load (the planner and the in-game
        /// map label point i with that load), else the i-th loaded bay; at the LAST point every bay still loaded.
        /// </summary>
        private static List<WeaponStation> StationsFor(Aircraft ac, LogiRequest req, int index)
        {
            var loaded = ac.weaponStations.Where(st => st?.WeaponInfo != null && st.WeaponInfo.cargo && st.Ammo > 0).ToList();
            if (loaded.Count == 0 || index >= req.Points.Count - 1) return loaded;
            if (req.Mounts.Count > 0 && Encyclopedia.WeaponLookup.TryGetValue(req.Mounts[Math.Min(index, req.Mounts.Count - 1)], out var mount) && mount.info != null)
            {
                var match = loaded.FirstOrDefault(st => st.WeaponInfo == mount.info);
                if (match != null) return new List<WeaponStation> { match };
            }
            return new List<WeaponStation> { loaded[Math.Min(index, loaded.Count - 1)] };
        }

        /// <summary>Still unloading a bay (salvo running or items left), for at most 60 s.</summary>
        private bool Unloading(Aircraft ac)
        {
            if (!unloading.TryGetValue(ac, out var u)) return false;
            var busy = u.station != null && (u.station.SalvoInProgress || u.station.Ammo > 0) && Time.unscaledTime - u.since < 60;
            if (!busy) unloading.Remove(ac);
            return busy;
        }

        /// <summary>Pilot.SwitchState prefix: don't take off while a bay is still unloading (cargo would fall and break); no combat detour.</summary>
        internal bool AllowSwitch(Pilot pilot, PilotBaseState next)
        {
            if (tagged.Count == 0 || pilot?.aircraft == null || !tagged.ContainsKey(pilot.aircraft)) return true;
            // after an airdrop the game switches to combat: stay on the logistics run instead
            if (ReferenceEquals(next, pilot.AIHeloCombatState)) return false;
            if (!ReferenceEquals(next, pilot.AIHeloTakeoffState)) return true;
            return !Unloading(pilot.aircraft);
        }

        /// <summary>Where a returning helicopter lands: the requested airfield, else the nearest friendly one.</summary>
        private Airbase? HomeBase(Aircraft ac, LogiRequest req)
        {
            if (homeBases.TryGetValue(ac, out var known) && known != null && !known.disabled) return known;
            var hq = ac.NetworkHQ;
            if (hq == null) return null;
            var bases = hq.GetAirbases().Where(a => a != null && !a.disabled && a.center != null).ToList();
            var pos = ac.GlobalPosition();
            var home = (req.Land != null ? bases.FirstOrDefault(a => AirbaseId(a) == req.Land) : null)
                ?? bases.OrderBy(a => { var c = Global(a.center.position); return (c.x - pos.x) * (c.x - pos.x) + (c.z - pos.z) * (c.z - pos.z); }).FirstOrDefault();
            if (home != null) homeBases[ac] = home;
            return home;
        }

        /// <summary>FindNearestAirbase prefix: a tagged helicopter returning after its drops lands at the requested base.</summary>
        internal bool ChooseHomeBase(PilotBaseState state)
        {
            if (!(FStateAircraft?.GetValue(state) is Aircraft ac) || !tagged.TryGetValue(ac, out var req) || req.NextPoint >= 0) return true;
            var ab = HomeBase(ac, req);
            if (ab == null) return true;
            FNearestAirbase?.SetValue(state, ab);
            return false;
        }

        /// <summary>AIHeloLandingState postfix: touchdown at an airfield after the drops ends the run (it's a normal AI again).</summary>
        internal void OnLandingTick(AIHeloLandingState state)
        {
            if (tagged.Count == 0 || !(FStateAircraft?.GetValue(state) is Aircraft ac) || !tagged.TryGetValue(ac, out var req)) return;
            if (req.State != LogiState.Returning || !(FTouchedDown?.GetValue(state) is bool down) || !down) return;
            Release(ac);
            Local.Book.Ended(req);
            log.LogInfo($"Logistics {req.Id}: landed, done ({req.DeliveredCount}/{req.Points.Count} delivered)");
        }

        internal bool IsTagged(AIHeloTransportState state) => tagged.Count > 0 && FStateAircraft?.GetValue(state) is Aircraft ac && tagged.ContainsKey(ac);

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPostfix, HarmonyPatch(typeof(AIHeloTransportState), nameof(AIHeloTransportState.FixedUpdateState))]
            private static void TransportTick(AIHeloTransportState __instance)
            {
                try { Instance?.GuardApproach(__instance); } catch (Exception) { /* never break the AI */ }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(AIHeloLandingState), nameof(AIHeloLandingState.FixedUpdateState))]
            private static void LandingTick(AIHeloLandingState __instance)
            {
                try { Instance?.OnLandingTick(__instance); } catch (Exception) { /* never break the AI */ }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(FactionHQ), "DeployAIAircraft")]
            private static bool DeployAIAircraft(FactionHQ __instance)
            {
                try { return Instance == null || !Instance.TrySpawnLogistics(__instance); }
                catch (Exception e) { Instance?.log.LogError("Logistics spawn failed: " + e); return true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.SelectAIAircraftWeapons))]
            private static void SelectAIAircraftWeapons(WeaponManager __instance, ref Loadout __result)
            {
                try { Instance?.OnSelectAIWeapons(__instance, ref __result); } catch (Exception e) { Instance?.log.LogError("Logistics loadout failed: " + e); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.RegisterFactionUnit))]
            private static void RegisterFactionUnit(FactionHQ __instance, Unit unit)
            {
                try { Instance?.OnUnitRegistered(__instance, unit); } catch (Exception e) { Instance?.log.LogError("Logistics tag failed: " + e); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.RemoveFactionUnit))]
            private static void RemoveFactionUnit(Unit unit)
            {
                try { Instance?.OnUnitRemoved(unit); } catch (Exception e) { Instance?.log.LogError("Logistics untag failed: " + e); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(AIHeloTransportState), "SearchForLandingSpot")]
            private static void SearchForLandingSpot(AIHeloTransportState __instance)
            {
                try { Instance?.SteerTransport(__instance); } catch (Exception e) { Instance?.log.LogError("Logistics steer failed: " + e); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(AIHeloTransportState), "DeployCargo")]
            private static bool DeployCargo(AIHeloTransportState __instance)
            {
                try { return Instance == null || Instance.DeployForPoint(__instance); }
                catch (Exception e) { Instance?.log.LogError("Logistics deploy failed: " + e); return false; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(AIHeloTransportState), "SearchForLandingSpot")]
            private static bool SearchForLandingSpotBefore(AIHeloTransportState __instance)
            {
                // tagged: skip the game's search (it picks its own LZ with a stand-off from enemies, keeps stale points
                // and commits within 3 km); the postfix aims it at the drop point's spot or home every tick
                try { return Instance == null || !Instance.IsTagged(__instance); } catch (Exception) { return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(Pilot), nameof(Pilot.SwitchState))]
            private static bool SwitchState(Pilot __instance, PilotBaseState state)
            {
                try { return Instance == null || Instance.AllowSwitch(__instance, state); } catch (Exception) { return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PilotBaseState), "FindNearestAirbase")]
            private static bool FindNearestAirbase(PilotBaseState __instance)
            {
                try { return Instance == null || Instance.ChooseHomeBase(__instance); } catch (Exception) { return true; }
            }
        }
    }
}
