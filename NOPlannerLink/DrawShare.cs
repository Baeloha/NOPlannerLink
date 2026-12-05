using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Mirage;
using Mirage.Serialization;
using NOPlannerLink.Core;
using NuclearOption.Networking;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>Client → host: my shared drawings (JSON array). Host → client: a teammate's (Author = "" is just "the host runs the mod").</summary>
    public struct NoplDraw { public string Author; public string Name; public string Json; }

    /// <summary>
    /// mod 1.7: my drawings shared with my side through the HOST (same pattern as HostGate / Logistics). Every modded
    /// player sends their non-private drawings to the host on change (≤ 2/s) and every 5 s; the host passes each
    /// player's set to the modded players of the same faction (and shows them itself). Unmodded players are never sent
    /// anything, and a host without the mod means no sharing (the planner says so). Same faction only.
    /// </summary>
    internal sealed class DrawShare
    {
        private const int MaxChars = 7000;
        private readonly DrawLink link;
        private readonly HostGate gate;
        private readonly ManualLogSource log;
        private object? serverRegisteredOn, clientRegisteredOn;
        private string lastSent = "";
        private float sentAt = -100, hostHeardAt = -100;
        private int lastLeft;

        /// <summary>Host: each author's latest set (key = player index, value = faction, name, json, time).</summary>
        private readonly Dictionary<string, (string faction, string name, string json, float at)> byAuthor = new Dictionary<string, (string, string, string, float)>();
        private readonly Dictionary<(INetworkPlayer, string), float> relayedAt = new Dictionary<(INetworkPlayer, string), float>();
        private readonly Dictionary<string, string> relayedJson = new Dictionary<string, string>();

        static DrawShare()
        {
            Writer<NoplDraw>.Write = (w, m) => { w.WriteString(m.Author); w.WriteString(m.Name); w.WriteString(m.Json); };
            Reader<NoplDraw>.Read = r => new NoplDraw { Author = r.ReadString(), Name = r.ReadString(), Json = r.ReadString() };
            MessagePacker.RegisterMessage<NoplDraw>();
        }

        public DrawShare(DrawLink link, HostGate gate, ManualLogSource log)
        {
            this.link = link;
            this.gate = gate;
            this.log = log;
        }

        private static string Key(Player? p) => p == null ? "" : "p" + p.PlayerIndex;
        private static string Faction(Player? p) => p != null && p.HQ != null && p.HQ.faction != null ? p.HQ.faction.factionName : "";
        private static Player? PlayerOf(INetworkPlayer np) => np.Identity != null ? np.Identity.GetComponent<Player>() : null;

        public void Tick()
        {
            var now = Time.unscaledTime;
            link.ExpireTeam(now, 15);
            if (GameManager.gameState == GameState.SinglePlayer || !NetworkManagerNuclearOption.IsLoaded)
            {
                link.SetSharing("single");
                link.ClearTeam();
                return;
            }
            var nm = NetworkManagerNuclearOption.i;
            var mine = link.SharedSnapshot(MaxChars, out var left);
            if (left != lastLeft) { lastLeft = left; if (left > 0) log.LogInfo($"Drawings: {left} of your newest drawings are too many to share (erase some)"); }
            var changed = mine != lastSent;

            if (nm.Server != null && nm.Server.Active)
            {
                link.SetSharing("ok");
                if (!ReferenceEquals(serverRegisteredOn, nm.Server.MessageHandler))
                {
                    nm.Server.MessageHandler.RegisterHandler<NoplDraw>(OnClientSet, false);
                    serverRegisteredOn = nm.Server.MessageHandler;
                    byAuthor.Clear();
                    relayedAt.Clear();
                }
                GameManager.GetLocalPlayer<Player>(out var me);
                if (changed || now - sentAt > 5)
                {
                    lastSent = mine;
                    sentAt = now;
                    byAuthor[Key(me)] = (Faction(me), me != null ? me.GetDisplayName(PlayerNameContext.Other) : "Host", mine, now);
                }
                Relay(nm, me, now);
                return;
            }

            if (nm.Client != null && nm.Client.IsConnected && nm.Client.Player != null && nm.Client.Player.IsAuthenticated)
            {
                if (!ReferenceEquals(clientRegisteredOn, nm.Client.MessageHandler))
                {
                    nm.Client.MessageHandler.RegisterHandler<NoplDraw>(OnHostSet, false);
                    clientRegisteredOn = nm.Client.MessageHandler;
                    hostHeardAt = -100;
                    lastSent = "";
                }
                link.SetSharing(now - hostHeardAt < 20 ? "ok" : "noHostMod");
                // A host without the mod never answers: after the first try, only send again every 30 s.
                var hostKnown = now - hostHeardAt < 20;
                if ((changed && (hostKnown || now - sentAt > 30)) || now - sentAt > (hostKnown ? 5 : 30))
                {
                    if (now - sentAt < 0.5f) return; // ≤ 2/s
                    lastSent = mine;
                    sentAt = now;
                    nm.Client.Send(new NoplDraw { Author = "", Name = "", Json = mine });
                }
            }
            else link.SetSharing("single");
        }

        /// <summary>Host: a modded client's set (only clients that said hello to HostGate).</summary>
        private void OnClientSet(INetworkPlayer np, NoplDraw msg)
        {
            var p = PlayerOf(np);
            if (p == null || msg.Json == null || msg.Json.Length > MaxChars + 100) return;
            byAuthor[Key(p)] = (Faction(p), p.GetDisplayName(PlayerNameContext.Other), msg.Json, Time.unscaledTime);
            np.Send(new NoplDraw { Author = "", Name = "", Json = "[]" }); // "the host runs the mod"
        }

        /// <summary>Client: a teammate's set from the host.</summary>
        private void OnHostSet(INetworkPlayer _, NoplDraw msg)
        {
            hostHeardAt = Time.unscaledTime;
            if (string.IsNullOrEmpty(msg.Author)) return;
            List<Drawing> items;
            try { items = TeamParser.Parse(msg.Json); } catch (System.FormatException) { return; }
            link.SetTeam(msg.Author, msg.Name, items, Time.unscaledTime);
        }

        /// <summary>Host: give every modded player (and myself) the sets of the other players on their side.</summary>
        private void Relay(NetworkManagerNuclearOption nm, Player? me, float now)
        {
            var server = nm.Server;
            var present = new HashSet<string>(server.AllPlayers.Select(np => Key(PlayerOf(np))));
            present.Add(Key(me));
            foreach (var k in byAuthor.Keys.Where(k => !present.Contains(k)).ToList()) { byAuthor.Remove(k); link.RemoveTeam(k); }

            // Myself (the host's own planner / map).
            var myFaction = Faction(me);
            foreach (var kv in byAuthor)
            {
                if (kv.Key == Key(me) || kv.Value.faction != myFaction || myFaction == "") continue;
                List<Drawing> items;
                try { items = TeamParser.Parse(kv.Value.json); } catch (System.FormatException) { continue; }
                link.SetTeam(kv.Key, kv.Value.name, items, now);
            }

            foreach (var np in gate.ModdedClients)
            {
                if (!server.AllPlayers.Contains(np)) continue;
                var p = PlayerOf(np);
                var f = Faction(p);
                if (p == null || f == "") continue;
                foreach (var kv in byAuthor)
                {
                    if (kv.Key == Key(p) || kv.Value.faction != f) continue;
                    var k = (np, kv.Key);
                    var fresh = !relayedAt.TryGetValue(k, out var at) || now - at > 5 || (relayedJson.TryGetValue(kv.Key, out var j) && j != kv.Value.json && now - at > 0.5f);
                    if (!fresh) continue;
                    relayedAt[k] = now;
                    np.Send(new NoplDraw { Author = kv.Key, Name = kv.Value.name, Json = kv.Value.json });
                }
            }
            foreach (var kv in byAuthor) relayedJson[kv.Key] = kv.Value.json;
            foreach (var k in relayedAt.Keys.Where(k => !server.AllPlayers.Contains(k.Item1)).ToList()) relayedAt.Remove(k);
        }
    }
}
