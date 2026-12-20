using System.Collections.Generic;
using System.Linq;
using NOPlannerLink.Core;
using NuclearOption.Networking;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>
    /// Reads the running game (main thread only) into protocol entities: only what the local side knows, the way
    /// the in-game map shows it (DynamicMap / UnitMapIcon) — own faction + neutral units, enemies in the faction's
    /// tracking database (position and heading as the map shows them, no speed), and untracked enemies only as the
    /// map flags them (radar painting me, missile coming at me: position only, anonymous id).
    /// mod 1.8 removed "Everything" intel (every unit in UnitRegistry).
    /// </summary>
    internal sealed class GameWorld : IWorldSource
    {
        private readonly HostGate gate;
        private Dictionary<string, Unit> prev = new Dictionary<string, Unit>();
        private readonly HashSet<string> destroyed = new HashSet<string>();
        private object? missionRef;
        // Radar warnings on my aircraft, like the in-game map's radar lines (DynamicMap.ShowRadarPing).
        private Aircraft? hooked;
        private readonly Dictionary<Unit, (int level, float until)> pings = new Dictionary<Unit, (int, float)>();
        // Jamming: who last jammed each radar unit (the in-game map's JAMMED marker + line), and who jams me.
        private readonly Dictionary<Unit, System.Action<Unit.JamEventArgs>> jamHooks = new Dictionary<Unit, System.Action<Unit.JamEventArgs>>();
        private readonly Dictionary<Unit, (Unit jammer, float t)> jammedBy = new Dictionary<Unit, (Unit, float)>();
        private readonly Dictionary<Unit, float> jammingMe = new Dictionary<Unit, float>();
        // Untracked enemies shown as radar / missile-warning contacts get an anonymous id (not their mission name).
        private readonly Dictionary<Unit, string> contactIds = new Dictionary<Unit, string>();
        private int contactSeq;
        // Tracked enemies not observed right now keep the heading they had when last observed (like the map icon).
        private readonly Dictionary<Unit, float> lastHeading = new Dictionary<Unit, float>();

        public IReadOnlyCollection<string> Destroyed => destroyed;

        public GameWorld(HostGate gate, BepInEx.Logging.ManualLogSource log) { this.gate = gate; ownship = new OwnshipReader(log); }

        private readonly OwnshipReader ownship;
        public OwnshipState? Ownship() => ownship.Read();

        /// <summary>mod 1.6 logistics (set by the plugin; null until then).</summary>
        public ILogisticsLink? Logistics { get; set; }

        /// <summary>
        /// mod 1.10: all airbases with their owner; my faction's bases also with their working state. A base serves an
        /// aircraft type while a hangar that isn't destroyed can spawn it (Airbase.CanSpawnAircraft); a disabled base
        /// serves nothing. Other factions' bases: owner and position only (as the in-game map shows them).
        /// </summary>
        public void Airbases(List<AirbaseState> into)
        {
            GameManager.GetLocalHQ(out var myHq);
            foreach (var kv in FactionRegistry.airbaseLookup)
            {
                var ab = kv.Value;
                if (ab == null) continue;
                var hq = ab.CurrentHQ;
                var p = (ab.center != null ? ab.center : ab.transform).GlobalPosition();
                var st = new AirbaseState
                {
                    Id = ab.SavedAirbase != null && !string.IsNullOrEmpty(ab.SavedAirbase.UniqueName) ? ab.SavedAirbase.UniqueName : kv.Key,
                    Name = ab.SavedAirbase != null && !string.IsNullOrEmpty(ab.SavedAirbase.DisplayName) ? ab.SavedAirbase.DisplayName : null,
                    Faction = hq != null && hq.faction != null ? hq.faction.factionName : null,
                    X = p.x,
                    Z = p.z,
                    Mine = myHq != null && hq == myHq,
                };
                if (st.Mine)
                {
                    st.Disabled = ab.disabled;
                    if (!ab.disabled)
                        foreach (var h in ab.hangars)
                        {
                            if (h == null || h.Disabled) continue;
                            foreach (var def in h.GetAvailableAircraft())
                                if (def != null && !string.IsNullOrEmpty(def.jsonKey) && !st.Aircraft.Contains(def.jsonKey)) st.Aircraft.Add(def.jsonKey);
                        }
                }
                into.Add(st);
            }
            into.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        }

        /// <summary>The planner's routes / notes / shapes drawn on the local in-game map.</summary>
        public readonly MapOverlay Overlay = new MapOverlay();

        public string? SetOverlay(OverlaySet overlay)
        {
            Overlay.Set(overlay);
            if (!Overlay.Visible) return "turned off in the mod config (Map → ShowPlannerDrawings)";
            return MapOverlay.MapAvailable || overlay.Count == 0 ? null : "saved; it appears when the in-game map is loaded";
        }

        public SessionInfo Session()
        {
            var state = GameManager.gameState;
            var s = new SessionInfo
            {
                InMission = state.IsSingleOrMultiplayer(),
                Role = state == GameState.SinglePlayer ? "single" : state == GameState.Multiplayer ? (gate.IsHost ? "host" : "client") : "menu",
            };
            if (!s.InMission) return s;
            s.Mission = MissionManager.CurrentMission?.Name;
            // The map that is actually loaded (game 0.35: MapLoader.CurrentDetails.JsonKey, e.g. "(None,Inland1)" for
            // Inverno); the network key is a fallback (it can be missing in single-player).
            try
            {
                var details = NuclearOption.SceneLoading.MapLoader.i?.CurrentDetails;
                if (details != null && !string.IsNullOrEmpty(details.JsonKey.Path)) s.Map = details.JsonKey.ToString();
            }
            catch (System.Exception) { /* fall back below */ }
            if (s.Map == null && NetworkManagerNuclearOption.IsLoaded) s.Map = NetworkManagerNuclearOption.i.MapKey?.ToString();
            if (GameManager.GetLocalHQ(out var hq) && hq != null) s.LocalFaction = hq.faction != null ? hq.faction.factionName : null;
            if (GameManager.GetLocalPlayer<Player>(out var me) && me != null) s.LocalPlayer = me.GetDisplayName(PlayerNameContext.Other);
            return s;
        }

        public double Capture(List<EntityState> into, List<GameEvent> events)
        {
            if (!GameManager.gameState.IsSingleOrMultiplayer())
            {
                prev.Clear();
                return 0;
            }
            var mission = MissionManager.CurrentMission;
            if (!ReferenceEquals(mission, missionRef))
            {
                missionRef = mission;
                destroyed.Clear();
                prev.Clear();
                contactIds.Clear();
                lastHeading.Clear();
                UnhookJamming();
                events.Add(new GameEvent { Kind = "missionLoaded", Text = mission?.Name });
            }

            double t = Time.timeSinceLevelLoad;
            var hasHq = GameManager.GetLocalHQ(out var hq) && hq != null;
            GameManager.GetLocalAircraft(out var myAircraft);
            var cur = new Dictionary<string, Unit>(prev.Count + 16);
            HookRadarWarnings(myAircraft);
            // Missiles my missile warning has picked up (same list that drives the in-game warning and map flash).
            HashSet<Unit>? incoming = null;
            var mw = myAircraft != null ? myAircraft.GetMissileWarningSystem() : null;
            if (mw != null && mw.knownMissiles.Count > 0)
            {
                incoming = new HashSet<Unit>();
                foreach (var m in mw.knownMissiles) if (m != null && !m.disabled) incoming.Add(m);
            }
            var now = Time.timeSinceLevelLoad;

            // Units selected as targets in my aircraft (first = primary).
            Dictionary<Unit, int>? targets = null;
            var wm = myAircraft != null ? myAircraft.weaponManager : null;
            if (wm != null)
            {
                var list = wm.GetTargetList();
                if (list != null && list.Count > 0)
                {
                    targets = new Dictionary<Unit, int>();
                    for (int i = 0; i < list.Count; i++)
                        if (list[i] != null && !targets.ContainsKey(list[i])) targets[list[i]] = i + 1;
                }
            }

            // Visible units by reference, to name a launcher / target only when my side can see it.
            var curIds = new Dictionary<Unit, string>(prev.Count + 16);
            var newMissiles = new List<(Missile m, EntityState e)>();
            foreach (var u in UnitRegistry.allUnits.ToArray())
            {
                if (u == null || u.disabled) continue;
                var unitHq = u.NetworkHQ;
                var own = hasHq && unitHq == hq;
                var neutral = unitHq == null;
                var pos = u.GlobalPosition();
                var heading = u.transform.eulerAngles.y;
                var speed = u.speed;
                var detected = false;
                // An enemy my side doesn't track, shown only as the in-game map shows it: the radar line to an
                // emitter painting me, or the missile-warning flag. Position only, under an anonymous id.
                var contact = false;
                var radarOnMe = pings.TryGetValue(u, out var ping) && ping.until > now ? ping.level : 0;
                var incomingOnMe = incoming != null && incoming.Contains(u);
                var hasRadar = u.radar is Radar;
                if ((hasRadar || ReferenceEquals(u, myAircraft)) && !jamHooks.ContainsKey(u)) HookJamming(u);
                if (!own && !neutral)
                {
                    speed = 0; // the in-game map never shows an enemy's speed
                    if (hasHq && hq!.trackingDatabase.TryGetValue(u.persistentID, out var info) && info != null)
                    {
                        // Same as UnitMapIcon: live position while observed (< 4 s), else the last known one;
                        // the icon only turns while observed and otherwise keeps its last heading.
                        pos = info.GetPosition();
                        detected = true;
                        if (info.Observed()) lastHeading[u] = heading;
                        else heading = lastHeading.TryGetValue(u, out var h) ? h : 0f;
                    }
                    else if (radarOnMe > 0 || incomingOnMe) contact = true;
                    else continue;
                }

                EntityState e;
                if (contact)
                {
                    if (!contactIds.TryGetValue(u, out var cid)) contactIds[u] = cid = "contact:" + (++contactSeq);
                    e = new EntityState
                    {
                        Id = cid,
                        Type = "",
                        Kind = incomingOnMe ? "missile" : "other",
                        Faction = unitHq != null && unitHq.faction != null ? unitHq.faction.factionName : "Neutral",
                        X = pos.x,
                        Y = 0, // the map is 2D: no altitude
                        Z = pos.z,
                        RadarOnMe = radarOnMe,
                        IncomingOnMe = incomingOnMe,
                    };
                    into.Add(e); // not in `cur`: never targetable, never reported destroyed, never named in events
                    continue;
                }

                var id = IdOf(u);
                if (cur.ContainsKey(id)) id += "#" + u.persistentID.Id;
                e = new EntityState
                {
                    Id = id,
                    Type = u.definition != null ? u.definition.jsonKey ?? "" : "",
                    Kind = KindOf(u),
                    Faction = unitHq != null && unitHq.faction != null ? unitHq.faction.factionName : "Neutral",
                    X = pos.x,
                    Y = pos.y,
                    Z = pos.z,
                    Heading = heading,
                    Speed = speed,
                    Detected = detected,
                    IsLocal = myAircraft != null && ReferenceEquals(u, myAircraft),
                };
                if (targets != null && targets.TryGetValue(u, out var rank)) e.TargetRank = rank;
                e.RadarOnMe = radarOnMe;
                e.IncomingOnMe = incomingOnMe;
                // The in-game map marks jammed radars on any icon it shows (UnitMapIcon.OnUnitJammed).
                if (hasRadar && ((Radar)u.radar).IsJammed())
                {
                    e.Jammed = true;
                    if (jammedBy.TryGetValue(u, out var jb) && jb.jammer != null && !jb.jammer.disabled && now - jb.t < 5f) e.JammedBy = IdOf(jb.jammer);
                }
                if (jammingMe.TryGetValue(u, out var jt) && now - jt < 2f) e.JammingMe = true;
                if (u is Aircraft ac && (own || neutral))
                {
                    var pl = ac.Player;
                    if (pl != null) e.Player = pl.GetDisplayName(PlayerNameContext.Other);
                }
                into.Add(e);
                cur[id] = u;
                curIds[u] = id;
                if (!prev.ContainsKey(id) && u is Missile m && prev.Count > 0) newMissiles.Add((m, e));
            }

            // Launch events: name the launcher and the target only if my side can see them.
            foreach (var (m, e) in newMissiles)
            {
                string? source = m.owner != null && curIds.TryGetValue(m.owner, out var sid) ? sid : null;
                string? target = UnitRegistry.TryGetUnit(m.targetID, out var tu) && tu != null && curIds.TryGetValue(tu, out var tid) ? tid : null;
                events.Add(new GameEvent { Kind = "launch", T = t, Source = source, Target = target, Text = e.Type });
            }

            // Units we were showing that left the registry because they were disabled = destroyed (the in-game map
            // removes their icon at that moment: UnitMapIcon.OnUnitDisabled). Untracked contacts are never in `prev`.
            foreach (var kv in prev)
            {
                if (cur.ContainsKey(kv.Key)) continue;
                var u = kv.Value;
                if (u == null || !u.disabled || u is Missile) continue;
                if (destroyed.Add(kv.Key)) events.Add(new GameEvent { Kind = "destroyed", T = t, Target = kv.Key, Text = u.definition != null ? u.definition.jsonKey : null });
            }
            prev = cur;
            if (contactIds.Count > 64) foreach (var dead in contactIds.Keys.Where(k => k == null || k.disabled).ToList()) contactIds.Remove(dead!);
            if (lastHeading.Count > 512) foreach (var dead in lastHeading.Keys.Where(k => k == null || k.disabled).ToList()) lastHeading.Remove(dead!);
            // Like the in-game map, only draw a jamming line from a jammer you can see.
            foreach (var e in into) if (e.JammedBy != null && !cur.ContainsKey(e.JammedBy)) e.JammedBy = null;
            if (pings.Count > 0)
            {
                List<Unit>? old = null;
                foreach (var kv in pings) if (kv.Key == null || kv.Value.until <= now) (old ??= new List<Unit>()).Add(kv.Key!);
                if (old != null) foreach (var u in old) pings.Remove(u);
            }
            return t;
        }

        private void HookJamming(Unit u)
        {
            System.Action<Unit.JamEventArgs> h = a =>
            {
                if (a.jammingUnit == null) return;
                jammedBy[u] = (a.jammingUnit, Time.timeSinceLevelLoad);
                if (ReferenceEquals(u, hooked)) jammingMe[a.jammingUnit] = Time.timeSinceLevelLoad;
            };
            u.onJam += h;
            jamHooks[u] = h;
        }

        private void UnhookJamming()
        {
            foreach (var kv in jamHooks) if (kv.Key != null) kv.Key.onJam -= kv.Value;
            jamHooks.Clear();
            jammedBy.Clear();
            jammingMe.Clear();
        }

        public string? MissionJson(out string? name)
        {
            name = null;
            if (!GameManager.gameState.IsSingleOrMultiplayer()) return null;
            var m = MissionManager.CurrentMission;
            if (m == null) return null;
            name = m.Name;
            // Same serializer the game uses to save mission files, so the planner parses it like an uploaded .json.
            return NuclearOption.SavedMission.NewtonsoftHelper.ToJson(m, prettyPrint: false);
        }

        public string? SelectTarget(string op, string? id)
        {
            if (!GameManager.gameState.IsSingleOrMultiplayer()) return "not in a mission";
            if (!GameManager.GetLocalAircraft(out var me) || me == null || me.disabled) return "you are not flying an aircraft";
            var hud = SceneSingleton<CombatHUD>.i;
            if (hud == null || !ReferenceEquals(hud.aircraft, me) || me.weaponManager == null) return "the cockpit HUD isn't ready";
            if (op == "clear")
            {
                hud.DeselectAll(true);
                return null;
            }
            if (id == null || !prev.TryGetValue(id, out var u) || u == null || u.disabled) return "unit not found";
            if (!GameManager.GetLocalHQ(out var hq) || hq == null) return "you have no side yet";
            if (u.NetworkHQ == null || u.NetworkHQ == hq) return "only enemy units can be targeted";
            if (!hq.trackingDatabase.ContainsKey(u.persistentID)) return "your side hasn't detected it";
            var wm = me.weaponManager;
            if (op == "remove")
            {
                if (!wm.CheckIsTarget(u)) return null;
                var map = SceneSingleton<DynamicMap>.i;
                if (map != null && DynamicMap.TryGetMapIcon(u, out _)) map.DeselectIcon(u);
                if (wm.CheckIsTarget(u)) hud.DeSelectUnit(u);
                return null;
            }
            if (wm.CheckIsTarget(u)) return null;
            var selector = SceneSingleton<TargetListSelector>.i;
            if (selector != null && selector.CheckExclusions(u)) return "the selected weapon can't target it";
            hud.SelectUnit(u);
            return wm.CheckIsTarget(u) ? null : "the game didn't accept it (no HUD marker for it yet)";
        }

        private void HookRadarWarnings(Aircraft? me)
        {
            if (ReferenceEquals(me, hooked)) return;
            if (hooked != null) hooked.onRadarWarning -= OnRadarWarning;
            pings.Clear();
            hooked = me;
            if (me != null) me.onRadarWarning += OnRadarWarning;
        }

        private void OnRadarWarning(Aircraft.OnRadarWarning w)
        {
            if (w.emitter == null) return;
            // Same lifetimes as the in-game map line (1 s painted, 2 s detected, 4 s locked) + 0.5 s so a 4 Hz sample sees it.
            int level = w.isTarget ? 3 : w.detected ? 2 : 1;
            float until = Time.timeSinceLevelLoad + (level == 3 ? 4f : level == 2 ? 2f : 1f) + 0.5f;
            if (pings.TryGetValue(w.emitter, out var p) && p.until > Time.timeSinceLevelLoad && p.level > level) level = p.level;
            pings[w.emitter] = (level, until);
        }

        /// <summary>
        /// mod 1.7: where unit <paramref name="id"/> is as my side knows it, for drawings tied to units: my side's and
        /// neutral units at their true position, enemies at the faction tracking database's last known position, else lost.
        /// </summary>
        public AnchorPos Anchor(string id)
        {
            if (destroyed.Contains(id)) return AnchorPos.GonePos;
            if (!prev.TryGetValue(id, out var u) || u == null) return AnchorPos.LostPos;
            if (u.disabled) return AnchorPos.GonePos;
            GameManager.GetLocalHQ(out var hq);
            var unitHq = u.NetworkHQ;
            if (hq == null || unitHq == null || unitHq == hq)
            {
                var p = u.GlobalPosition();
                return AnchorPos.At(p.x, p.z, p.y);
            }
            if (hq.trackingDatabase.TryGetValue(u.persistentID, out var info) && info != null)
            {
                var p = info.GetPosition(); // as the in-game map shows it
                return AnchorPos.At(p.x, p.z, p.y);
            }
            return AnchorPos.LostPos;
        }

        /// <summary>Mission units keep their editor UniqueName (matches the mission JSON); others use the network id.</summary>
        internal static string IdOf(Unit u)
        {
            var n = u.UniqueName;
            if (!string.IsNullOrEmpty(n))
            {
                if (n.StartsWith(Unit.BUILTIN_UNIT_PREFIX)) n = n.Substring(Unit.BUILTIN_UNIT_PREFIX.Length);
                return n;
            }
            return "p:" + u.persistentID.Id;
        }

        private static string KindOf(Unit u)
        {
            switch (u)
            {
                case Aircraft _: return "aircraft";
                case Missile _: return "missile";
                case Ship _: return "ship";
                case GroundVehicle _: return "ground";
                case Building _: return "building";
                case PilotDismounted _: return "pilot";
                default: return "other";
            }
        }
    }
}
