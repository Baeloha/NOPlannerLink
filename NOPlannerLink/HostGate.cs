using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Mirage;
using Mirage.Serialization;
using NuclearOption.Networking;

namespace NOPlannerLink
{
    /// <summary>Client → host: "I run NOPlannerLink" (sent once per connection).</summary>
    public struct NoplHello { public byte Version; }

    /// <summary>
    /// Host → modded client: answer to <see cref="NoplHello"/>. Until mod 1.7 it said whether "Everything" intel was
    /// allowed; mod 1.8 removed that mode, so a 1.8 host always sends false (older clients then keep Everything off).
    /// The message stays for wire compatibility; a 1.8 client ignores its value.
    /// </summary>
    public struct NoplPermission { public bool AllowAll; }

    /// <summary>
    /// Host side of the mod: knows whether this game is the host, and which clients run NOPlannerLink (they said
    /// hello) so host features (logistics, shared drawings) only send mod messages to them. Unmodded players are
    /// never sent anything (Mirage logs unknown messages and charges a small error cost).
    /// </summary>
    internal sealed class HostGate
    {
        private readonly ManualLogSource log;
        private object? serverRegisteredOn, clientRegisteredOn;
        private INetworkPlayer? helloSentFor;
        private readonly HashSet<INetworkPlayer> moddedClients = new HashSet<INetworkPlayer>();

        public bool IsHost { get; private set; }
        /// <summary>Host: clients that run NOPlannerLink (said hello); only they get mod messages.</summary>
        public IReadOnlyCollection<INetworkPlayer> ModdedClients => moddedClients;

        static HostGate()
        {
            // The game's Mirage weaver doesn't process this DLL, so register serializers by hand.
            Writer<NoplHello>.Write = (w, m) => w.WriteByte(m.Version);
            Reader<NoplHello>.Read = r => new NoplHello { Version = r.ReadByte() };
            Writer<NoplPermission>.Write = (w, m) => w.WriteByte(m.AllowAll ? (byte)1 : (byte)0);
            Reader<NoplPermission>.Read = r => new NoplPermission { AllowAll = r.ReadByte() != 0 };
            MessagePacker.RegisterMessage<NoplHello>();
            MessagePacker.RegisterMessage<NoplPermission>();
        }

        public HostGate(ManualLogSource log)
        {
            this.log = log;
        }

        public void Tick()
        {
            if (!NetworkManagerNuclearOption.IsLoaded)
            {
                IsHost = false;
                return;
            }
            var nm = NetworkManagerNuclearOption.i;
            var server = nm.Server;
            var client = nm.Client;

            if (server != null && server.Active)
            {
                IsHost = true;
                if (!ReferenceEquals(serverRegisteredOn, server.MessageHandler))
                {
                    server.MessageHandler.RegisterHandler<NoplHello>(OnHello, false);
                    serverRegisteredOn = server.MessageHandler;
                    moddedClients.Clear();
                }
                moddedClients.RemoveWhere(p => !server.AllPlayers.Contains(p));
                return;
            }

            IsHost = false;
            if (client != null && client.IsConnected && client.Player != null && client.Player.IsAuthenticated)
            {
                if (!ReferenceEquals(clientRegisteredOn, client.MessageHandler))
                {
                    // Older hosts still answer hello with a permission; 1.8 ignores it (no Everything mode).
                    client.MessageHandler.RegisterHandler<NoplPermission>((_, __) => { }, false);
                    clientRegisteredOn = client.MessageHandler;
                }
                if (!ReferenceEquals(helloSentFor, client.Player))
                {
                    helloSentFor = client.Player;
                    client.Send(new NoplHello { Version = 1 });
                    log.LogInfo("Told the host this client runs NOPlannerLink");
                }
            }
            else helloSentFor = null;
        }

        private void OnHello(INetworkPlayer player, NoplHello msg)
        {
            moddedClients.Add(player);
            // Older (≤ 1.7) clients wait for this answer; never allow their Everything mode.
            player.Send(new NoplPermission { AllowAll = false });
        }
    }
}
