using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using NOPlannerLink.Core;
using Xunit;

public class JsonTests
{
    [Fact]
    public void EscapesAndFormatsInvariantly()
    {
        var w = new JsonWriter();
        w.BeginObject().Prop("s", "a\"b\\c\n").Prop("n", 1.5).Prop("b", true).Key("arr").BeginArray().Value("x").Value(2).EndArray().EndObject();
        using var doc = JsonDocument.Parse(w.ToString());
        Assert.Equal("a\"b\\c\n", doc.RootElement.GetProperty("s").GetString());
        Assert.Equal(1.5, doc.RootElement.GetProperty("n").GetDouble());
        Assert.Equal(2, doc.RootElement.GetProperty("arr").GetArrayLength());
    }

    [Fact]
    public void ReadsCommandFields()
    {
        Assert.Equal("setIntel", JsonFields.GetString("{\"type\": \"setIntel\",\"mode\":\"all\"}", "type"));
        Assert.Equal("all", JsonFields.GetString("{\"type\": \"setIntel\",\"mode\":\"all\"}", "mode"));
        Assert.Null(JsonFields.GetString("{\"type\":1}", "type"));
    }
}

public class EncoderTests
{
    private static EntityState E(string id, double x) => new() { Id = id, Type = "T", Kind = "ground", Faction = "A", X = x };

    [Fact]
    public void DeltaSendsOnlyChangesAndRemovals()
    {
        var enc = new FrameEncoder();
        var snap = JsonDocument.Parse(enc.Snapshot(0, new[] { E("a", 0), E("b", 0) }, new[] { "dead" })).RootElement;
        Assert.Equal(2, snap.GetProperty("entities").GetArrayLength());
        Assert.Equal("dead", snap.GetProperty("destroyed")[0].GetString());

        Assert.Null(enc.Delta(1, new[] { E("a", 1), E("b", 0) })); // 1 m move is below threshold

        var d = JsonDocument.Parse(enc.Delta(2, new[] { E("a", 50) })!).RootElement;
        Assert.Equal("delta", d.GetProperty("type").GetString());
        Assert.Equal("a", d.GetProperty("entities")[0].GetProperty("id").GetString());
        Assert.Equal("b", d.GetProperty("removed")[0].GetString());
    }

    [Fact]
    public void TargetSelectionIsSentAsAChange()
    {
        var enc = new FrameEncoder();
        enc.Snapshot(0, new[] { E("a", 0) });
        var t = E("a", 0); t.TargetRank = 1;
        var d = JsonDocument.Parse(enc.Delta(1, new[] { t })!).RootElement;
        Assert.Equal(1, d.GetProperty("entities")[0].GetProperty("target").GetInt32());
        var none = JsonDocument.Parse(enc.Delta(2, new[] { E("a", 0) })!).RootElement;
        Assert.False(none.GetProperty("entities")[0].TryGetProperty("target", out _));
    }

    [Fact]
    public void RadarOnMeIsSentAsAChange()
    {
        var enc = new FrameEncoder();
        enc.Snapshot(0, new[] { E("sam", 0) });
        var r = E("sam", 0); r.RadarOnMe = 3;
        var d = JsonDocument.Parse(enc.Delta(1, new[] { r })!).RootElement;
        Assert.Equal(3, d.GetProperty("entities")[0].GetProperty("radarOnMe").GetInt32());
    }

    [Fact]
    public void IncomingMissileIsFlagged()
    {
        var enc = new FrameEncoder();
        var m = E("msl", 0); m.Kind = "missile"; m.IncomingOnMe = true;
        var s = JsonDocument.Parse(enc.Snapshot(0, new[] { m })).RootElement;
        Assert.True(s.GetProperty("entities")[0].GetProperty("incoming").GetBoolean());
    }

    [Fact]
    public void MissionMessageCarriesTheFileAsAString()
    {
        var json = "{\"Name\":\"A \\\"quoted\\\" mission\",\"vehicles\":[]}";
        var m = JsonDocument.Parse(FrameEncoder.Mission("A", json, null)).RootElement;
        Assert.Equal("mission", m.GetProperty("type").GetString());
        Assert.Equal(json, m.GetProperty("json").GetString());
        var err = JsonDocument.Parse(FrameEncoder.Mission(null, null, "not in a mission")).RootElement;
        Assert.Equal("not in a mission", err.GetProperty("error").GetString());
    }

    [Fact]
    public void SlowDriftEventuallyCrossesThreshold()
    {
        var enc = new FrameEncoder();
        enc.Snapshot(0, new[] { E("a", 0) });
        Assert.Null(enc.Delta(1, new[] { E("a", 1.5) }));
        Assert.NotNull(enc.Delta(2, new[] { E("a", 3) })); // compared to the last *sent* state
    }

    [Fact]
    public void HelloCarriesSession()
    {
        var enc = new FrameEncoder();
        var s = new SessionInfo { InMission = true, Role = "client", LocalFaction = "Boscali" };
        var h = JsonDocument.Parse(enc.Hello(s)).RootElement;
        Assert.Equal(2, h.GetProperty("protocol").GetInt32());
        // mod 1.8: no Everything mode; older planners still read these and keep their Everything button off.
        Assert.Equal("side", h.GetProperty("intel").GetString());
        Assert.False(h.GetProperty("allowAll").GetBoolean());
        Assert.True(s.Multiplayer);
        Assert.False(new SessionInfo { Role = "single" }.Multiplayer);
        Assert.False(enc.SessionChanged(s));
        Assert.True(enc.SessionChanged(new SessionInfo { InMission = true, Role = "client", LocalFaction = "Primeva" }));
    }
}

public class OriginTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("https://nuclear-planner.vercel.app", true)]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://127.0.0.1:4173", true)]
    [InlineData("https://evil.example", false)]
    [InlineData("http://localhost.evil.example", false)]
    public void DefaultPolicy(string? origin, bool ok) => Assert.Equal(ok, new OriginPolicy(OriginPolicy.Default).Allowed(origin));
}

public class ServerTests
{
    private sealed class World : IWorldSource
    {
        public string Role = "single";
        public readonly List<string> Selected = new();
        public string? MissionJson(out string? name)
        {
            name = "Test";
            return "{\"JsonVersion\":6,\"vehicles\":[{\"type\":\"SAM\",\"faction\":\"B\",\"UniqueName\":\"sam1\"},{\"type\":\"Truck\",\"faction\":\"A\",\"UniqueName\":\"truck1\"}]}";
        }
        public string? SelectTarget(string op, string? id) { Selected.Add(op + ":" + id); return null; }
        public string? SetOverlay(OverlaySet overlay) => null;
        public OwnshipState? Ownship() => null;
        public ILogisticsLink? Logistics => null;
        public double X;
        public SessionInfo Session() => new() { InMission = true, Role = Role, LocalFaction = "A" };
        public double Capture(List<EntityState> into, List<GameEvent> events)
        {
            into.Add(new EntityState { Id = "me", Type = "Fighter1", Kind = "aircraft", Faction = "A", X = X, IsLocal = true });
            return 1;
        }
        public IReadOnlyCollection<string> Destroyed => Array.Empty<string>();
        public bool HangarHit;
        public void Airbases(List<AirbaseState> into)
        {
            var mine = new AirbaseState { Id = "Maris Airport", Name = "Maris Airport", Faction = "A", X = 1, Z = 2, Mine = true };
            mine.Aircraft.Add("UtilityHelo1");
            if (!HangarHit) mine.Aircraft.Add("Multirole1");
            into.Add(mine);
            into.Add(new AirbaseState { Id = "Enemy Field", Faction = "B", X = 5, Z = 5 });
        }
    }

    private static Task Send(ClientWebSocket ws, string json) => ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> NextOf(ClientWebSocket ws, string type, string? eventKind = null)
    {
        while (true)
        {
            var m = await Next(ws);
            if (m.GetProperty("type").GetString() != type) continue;
            if (eventKind == null || m.GetProperty("event").GetProperty("kind").GetString() == eventKind) return m;
        }
    }

    /// <summary>mod 1.8: ask to connect (the pump allows it like the player pressing the accept key); returns the pass.</summary>
    private static async Task<string> Pair(ClientWebSocket ws)
    {
        var m = await Next(ws);
        Assert.Equal("auth", m.GetProperty("type").GetString());
        Assert.Equal("required", m.GetProperty("state").GetString());
        await Send(ws, "{\"type\":\"pair\"}");
        Assert.Equal("waiting", (await Next(ws)).GetProperty("state").GetString());
        m = await Next(ws);
        Assert.Equal("ok", m.GetProperty("state").GetString());
        return m.GetProperty("token").GetString()!;
    }

    /// <summary>Next message, skipping the separate ownship stream (mod 1.5).</summary>
    /// <summary>Most tests skip the airbases feed (mod 1.10) like ownship; the airbase test reads it.</summary>
    private static bool KeepAirbases;

    private static async Task<JsonElement> Next(ClientWebSocket ws)
    {
        var buf = new byte[1 << 16];
        using var cts = new CancellationTokenSource(5000);
        while (true)
        {
            var sb = new StringBuilder();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, cts.Token);
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
            } while (!r.EndOfMessage);
            var el = JsonDocument.Parse(sb.ToString()).RootElement.Clone();
            var ty = el.GetProperty("type").GetString();
            if (ty != "ownship" && (ty != "airbases" || KeepAirbases)) return el;
        }
    }

    [Fact]
    public async Task AirbasesSendMySideStateOnlyAndUpdateOnChange()
    {
        var port = 18787 + Random.Shared.Next(1000);
        using var server = new WsServer(port, new OriginPolicy(OriginPolicy.Default).Allowed, _ => { });
        server.Start();
        var link = new LinkService(server, 20, "test");
        var world = new World();
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
        var t = 0.0;
        var pump = Task.Run(async () =>
        {
            for (int i = 0; i < 600 && ws.State == WebSocketState.Open; i++)
            {
                t = i * 0.06;
                if (i == 100) world.HangarHit = true;
                link.Tick(t, world);
                if (link.Pairing != null) link.AnswerPairing(true, t);
                await Task.Delay(10);
            }
        });
        KeepAirbases = true;
        try
        {
            await Pair(ws);
            var m = await NextOf(ws, "airbases");
            var list = m.GetProperty("list");
            Assert.Equal(2, list.GetArrayLength());
            var mine = list[0].GetProperty("status");
            Assert.False(mine.GetProperty("disabled").GetBoolean());
            Assert.Equal(new[] { "Multirole1", "UtilityHelo1" }, mine.GetProperty("aircraft").EnumerateArray().Select(x => x.GetString()).ToArray());
            // other factions' bases: owner only, never their state
            Assert.Equal("B", list[1].GetProperty("faction").GetString());
            Assert.False(list[1].TryGetProperty("status", out _));
            // a destroyed hangar is sent once it changes
            m = await NextOf(ws, "airbases");
            Assert.Single(m.GetProperty("list")[0].GetProperty("status").GetProperty("aircraft").EnumerateArray());
        }
        finally { KeepAirbases = false; }
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", default);
        await pump;
    }

    [Fact]
    public async Task EndToEndOverRealWebSocket()
    {
        var port = 18787 + Random.Shared.Next(1000);
        using var server = new WsServer(port, new OriginPolicy(OriginPolicy.Default).Allowed, _ => { });
        server.Start();
        var link = new LinkService(server, 20, "test");
        var world = new World();
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
        var pump = Task.Run(async () =>
        {
            for (int i = 0; i < 400 && ws.State == WebSocketState.Open; i++)
            {
                world.X += 10;
                link.Tick(i * 0.06, world);
                if (link.Pairing != null) link.AnswerPairing(true, i * 0.06);
                await Task.Delay(10);
            }
        });
        await Pair(ws);

        var hello = await Next(ws);
        Assert.Equal("hello", hello.GetProperty("type").GetString());
        var snap = await Next(ws);
        Assert.Equal("snapshot", snap.GetProperty("type").GetString());
        Assert.Equal(1, snap.GetProperty("entities").GetArrayLength());
        var delta = await Next(ws);
        Assert.Equal("delta", delta.GetProperty("type").GetString());

        // An old planner asking for "Everything" (removed in mod 1.8) changes nothing.
        await Send(ws, "{\"type\":\"setIntel\",\"mode\":\"all\"}");
        await Send(ws, "{\"type\":\"resync\"}");
        var m = await NextOf(ws, "hello");
        Assert.Equal("side", m.GetProperty("intel").GetString());
        Assert.False(m.GetProperty("allowAll").GetBoolean());
        m = await Next(ws);
        Assert.Equal(1, m.GetProperty("entities").GetArrayLength());

        // Single-player: the full mission, and planner targets lock directly.
        await Send(ws, "{\"type\":\"getMission\"}");
        m = await NextOf(ws, "mission");
        Assert.Contains("sam1", m.GetProperty("json").GetString());
        await Send(ws, "{\"type\":\"target\",\"op\":\"add\",\"id\":\"sam1\"}");
        await NextOf(ws, "event", "targetSet");
        Assert.Contains("add:sam1", world.Selected);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", default);
        await pump;
    }

    [Fact]
    public async Task MultiplayerSendsOnlyWhatMySideKnowsAndAsksBeforeLocking()
    {
        var port = 20787 + Random.Shared.Next(1000);
        using var server = new WsServer(port, new OriginPolicy(OriginPolicy.Default).Allowed, _ => { });
        server.Start();
        var link = new LinkService(server, 20, "test");
        link.SetTaskKeys("RCtrl+Y", "RCtrl+N");
        var world = new World { Role = "client" };
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
        double clock = 0;
        var answer = 0; // 1 = press accept once the prompt is up
        var pump = Task.Run(async () =>
        {
            for (int i = 0; i < 400 && ws.State == WebSocketState.Open; i++)
            {
                clock = i * 0.06;
                link.Tick(clock, world);
                if (link.Pairing != null) link.AnswerPairing(true, clock);
                if (answer == 1 && link.Tasks.Current != null) { answer = 2; link.AnswerTask(true, clock, world); }
                await Task.Delay(10);
            }
        });
        await Pair(ws);
        await NextOf(ws, "hello");

        // The mission comes without enemy units.
        await Send(ws, "{\"type\":\"getMission\"}");
        var m = await NextOf(ws, "mission");
        var json = m.GetProperty("json").GetString()!;
        Assert.DoesNotContain("sam1", json);
        Assert.Contains("truck1", json);

        // A planner target isn't locked: it becomes an in-game prompt, and locks only when the pilot accepts.
        await Send(ws, "{\"type\":\"target\",\"op\":\"add\",\"id\":\"sam1\",\"name\":\"SA-L 1\"}");
        var pending = await NextOf(ws, "event", "targetPending");
        Assert.Equal("sam1", pending.GetProperty("event").GetProperty("target").GetString());
        Assert.Empty(world.Selected);
        answer = 1;
        var set = await NextOf(ws, "event", "targetSet");
        Assert.Equal("sam1", set.GetProperty("event").GetProperty("target").GetString());
        Assert.Equal(new[] { "add:sam1" }, world.Selected);

        // Giving up locks needs no prompt.
        await Send(ws, "{\"type\":\"target\",\"op\":\"clear\"}");
        await NextOf(ws, "event", "targetSet");
        Assert.Contains("clear:", world.Selected);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", default);
        await pump;
    }

    [Fact]
    public async Task MultiplayerTargetsAreRefusedWhenInGamePromptsAreOff()
    {
        var port = 21787 + Random.Shared.Next(1000);
        using var server = new WsServer(port, new OriginPolicy(OriginPolicy.Default).Allowed, _ => { });
        server.Start();
        var link = new LinkService(server, 20, "test"); // no task keys = in-game prompts off
        var world = new World { Role = "host" };
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
        var pump = Task.Run(async () =>
        {
            for (int i = 0; i < 200 && ws.State == WebSocketState.Open; i++) { link.Tick(i * 0.06, world); if (link.Pairing != null) link.AnswerPairing(true, i * 0.06); await Task.Delay(10); }
        });
        await Pair(ws);
        await NextOf(ws, "hello");
        await Send(ws, "{\"type\":\"target\",\"op\":\"add\",\"id\":\"sam1\"}");
        var r = await NextOf(ws, "event", "targetRefused");
        Assert.Contains("accepted in game", r.GetProperty("event").GetProperty("text").GetString());
        Assert.Empty(world.Selected);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", default);
        await pump;
    }

    [Fact]
    public async Task NothingIsSentOrAcceptedUntilAllowedInGame()
    {
        var port = 22787 + Random.Shared.Next(1000);
        using var server = new WsServer(port, new OriginPolicy(OriginPolicy.Default).Allowed, _ => { });
        server.Start();
        var link = new LinkService(server, 20, "test");
        var world = new World();
        var allow = 0; // 0 = leave the prompt up, 1 = allow, -1 = deny
        var stop = false;
        var pump = Task.Run(async () =>
        {
            for (int i = 0; i < 600 && !stop; i++)
            {
                link.Tick(i * 0.06, world);
                if (link.Pairing != null && allow != 0) link.AnswerPairing(allow > 0, i * 0.06);
                await Task.Delay(10);
            }
        });

        // A program that never asks, or asks and isn't allowed yet: no game data, and its commands are dropped.
        using var a = new ClientWebSocket();
        await a.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
        Assert.Equal("required", (await Next(a)).GetProperty("state").GetString());
        await Send(a, "{\"type\":\"target\",\"op\":\"clear\"}");
        await Send(a, "{\"type\":\"auth\",\"token\":\"0123456789abcdef0123456789abcdef\"}"); // wrong pass
        Assert.Equal("required", (await Next(a)).GetProperty("state").GetString());
        await Send(a, "{\"type\":\"pair\"}");
        Assert.Equal("waiting", (await Next(a)).GetProperty("state").GetString());
        await Task.Delay(400);
        Assert.NotNull(link.Pairing);
        Assert.Equal(0, server.ClientCount);
        Assert.Empty(world.Selected);

        // Declined in game: told so, and closed.
        allow = -1;
        Assert.Equal("denied", (await Next(a)).GetProperty("state").GetString());

        // Allowed in game: it gets this game run's pass, then data.
        allow = 1;
        using var b = new ClientWebSocket();
        await b.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
        string pass;
        // Right after a decline, new requests are declined for a few seconds (no prompt spam); retry like a person would.
        while (true)
        {
            using var probe = new ClientWebSocket();
            await probe.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default);
            await Next(probe);
            await Send(probe, "{\"type\":\"pair\"}");
            await Next(probe); // waiting
            var r = await Next(probe);
            if (r.GetProperty("state").GetString() == "ok") { pass = r.GetProperty("token").GetString()!; break; }
            await Task.Delay(500);
        }
        Assert.Equal(32, pass.Length);
        Assert.Equal(server.Pass, pass);

        // With the pass, a reconnect is allowed without asking again.
        allow = 0;
        Assert.Equal("required", (await Next(b)).GetProperty("state").GetString());
        await Send(b, "{\"type\":\"auth\",\"token\":\"" + pass + "\"}");
        Assert.Equal("ok", (await Next(b)).GetProperty("state").GetString());
        await NextOf(b, "hello");
        Assert.Null(link.Pairing);
        stop = true;
        await pump;
    }

    [Fact]
    public async Task RefusesForeignOrigin()
    {
        var port = 19787 + Random.Shared.Next(1000);
        using var server = new WsServer(port, new OriginPolicy(OriginPolicy.Default).Allowed, _ => { });
        server.Start();
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "https://evil.example");
        await Assert.ThrowsAnyAsync<WebSocketException>(() => ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), default));
    }
}

public class OverlayTests
{
    [Fact]
    public void ParsesLinesAndLabels()
    {
        var set = OverlayParser.Parse("{\"type\":\"overlay\",\"lines\":[{\"pts\":[0,0,1000.5,-200,3e3,4],\"color\":\"#ff0000\",\"dots\":true,\"width\":9,\"labels\":[\"S\",\"1\",\"2\"]}],"
            + "\"labels\":[{\"text\":\"Strike \\\"A\\\" \\u00e9\",\"x\":5,\"z\":-6,\"color\":\"#0f0\"},{\"text\":\"\"}]}");
        var l = Assert.Single(set.Lines);
        Assert.Equal(new float[] { 0, 0, 1000.5f, -200, 3000, 4 }, l.Pts);
        Assert.True(l.Dots);
        Assert.False(l.Closed);
        Assert.Equal(6, l.Width); // clamped
        Assert.Equal(1f, l.R);
        Assert.Equal(0f, l.G);
        Assert.Equal(new[] { "S", "1", "2" }, l.PointLabels);
        var t = Assert.Single(set.Labels); // the empty one is dropped
        Assert.Equal("Strike \"A\" é", t.Text);
        Assert.Equal(-6, t.Z);
        Assert.Equal(1f, t.G);
    }

    [Fact]
    public void EmptyOverlayClears() => Assert.Equal(0, OverlayParser.Parse("{\"type\":\"overlay\",\"lines\":[],\"labels\":[]}").Count);

    [Fact]
    public void RejectsBrokenJson() => Assert.ThrowsAny<FormatException>(() => OverlayParser.Parse("{\"lines\":[{\"pts\":[1,2"));

    [Fact]
    public void LongTextIsCut() => Assert.Equal(OverlayParser.MaxText + 1, OverlayParser.Parse("{\"labels\":[{\"text\":\"" + new string('x', 500) + "\"}]}").Labels[0].Text.Length);
}

public class CopilotTests
{
    [Fact]
    public void TaskPromptParsesAndClips()
    {
        var t = TaskPrompt.Parse("{\"type\":\"task\",\"id\":\"a1\",\"kind\":\"target\",\"text\":\"Target: SA-6 \\\"radar\\\"\",\"from\":\"Hawk\",\"unitId\":\"SAM_1\"}");
        Assert.NotNull(t);
        Assert.Equal("target", t!.Kind);
        Assert.Equal("Target: SA-6 \"radar\"", t.Text);
        Assert.Equal("SAM_1", t.UnitId);
        Assert.Null(TaskPrompt.Parse("{\"type\":\"task\",\"id\":\"x\"}"));
        Assert.Equal("call", TaskPrompt.Parse("{\"id\":\"b\",\"kind\":\"weird\",\"text\":\"Hold\"}")!.Kind);
        var g = TaskPrompt.Parse("{\"id\":\"g\",\"kind\":\"target\",\"text\":\"Targets x3: SEAD\",\"unitIds\":[\"A\",\"B\",\"A\",\"C\"]}")!;
        Assert.Equal(new[] { "A", "B", "C" }, g.Targets);
        Assert.Equal("3 TARGETS", g.Title);
        Assert.Equal("DROP TARGET", TaskPrompt.Parse("{\"id\":\"d\",\"kind\":\"drop\",\"text\":\"Drop target: SA-6\",\"unitIds\":[\"A\"]}")!.Title);
    }

    [Fact]
    public void QueueShowsOneAtATimeAndTimesOut()
    {
        var q = new TaskQueue { TimeoutS = 10 };
        Assert.True(q.Add(new TaskPrompt { Id = "a", Text = "A" }, 0));
        Assert.False(q.Add(new TaskPrompt { Id = "a", Text = "A again" }, 1));
        q.Add(new TaskPrompt { Id = "b", Text = "B" }, 5);
        Assert.Equal("a", q.Current!.Id);
        Assert.Null(q.Expired(9));
        Assert.Equal("a", q.Expired(11)!.Id);
        Assert.Equal("b", q.Current!.Id); // its timeout starts when it is shown
        Assert.Null(q.Expired(20));
        Assert.True(q.Cancel("b", 21));
        Assert.Null(q.Current);
    }

    [Fact]
    public void OwnshipMessageIsValidJson()
    {
        var o = new OwnshipState { Type = "Multirole1", Tas = 150, Alt = 2000, FuelKg = 1000, FuelFrac = 0.25, Ias = 140 };
        o.Weapons.Add(("AAM-36", 3, 4, true, false));
        o.Cms.Add(("Flares", 40, 60, true));
        o.Parts.Add(("0", "Wing_L", 0.4, false));
        using var doc = JsonDocument.Parse(OwnshipState.Message(12, o));
        var d = doc.RootElement.GetProperty("data");
        Assert.Equal("ownship", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(3, d.GetProperty("weapons")[0].GetProperty("ammo").GetInt32());
        Assert.True(d.GetProperty("weapons")[0].GetProperty("selected").GetBoolean());
        Assert.Equal(0.4, d.GetProperty("parts")[0].GetProperty("hp").GetDouble());
        using var none = JsonDocument.Parse(OwnshipState.Message(1, null));
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("data").ValueKind);
    }

    [Fact]
    public void HelloAnnouncesTaskKeys()
    {
        var enc = new FrameEncoder { TaskKeys = ("RCtrl+Y", "RCtrl+N") };
        using var doc = JsonDocument.Parse(enc.Hello(new SessionInfo { InMission = true }));
        Assert.Equal("RCtrl+Y", doc.RootElement.GetProperty("tasks").GetProperty("accept").GetString());
    }
}

public class LogisticsTests
{
    private sealed class Eco : ILogiEconomy
    {
        public double Money = 100;
        public string? Quote(string aircraft, IReadOnlyList<string> mounts, out double price, out int items, out string cargoName)
        {
            var mount = mounts[0];
            price = 30 + (mount == "Pallets" ? 2 : 1);
            items = mount == "Pallets" ? 4 : 1;
            cargoName = mount;
            return aircraft == "UtilityHelo1" ? null : "not a cargo helicopter";
        }
        public double Funds(string f) => Money;
        public bool Charge(string f, double a) { if (Money < a) return false; Money -= a; return true; }
        public void Refund(string f, double a) => Money += a;
    }

    private static LogiSpec Spec(string id, int points, string mount = "Pallets", string aircraft = "UtilityHelo1")
    {
        var s = new LogiSpec { Id = id, Aircraft = aircraft };
        s.Mounts.Add(mount);
        for (var i = 0; i < points; i++) s.Points.Add((i * 1000, 0));
        return s;
    }

    [Fact]
    public void ChargesValidatesAndStartsCooldownPerDrop()
    {
        var b = new LogisticsBook();
        var eco = new Eco();
        var r = b.Submit("p1", "Viper", "Boscali", Spec("a", 2), 0, eco, out var why);
        Assert.NotNull(r);
        Assert.Null(why);
        Assert.Equal(68, eco.Money); // 30 + 2 = 32
        Assert.Equal(720, b.CooldownLeft("p1", 0)); // 2 points × 6 min
        Assert.Null(b.Submit("p1", "Viper", "Boscali", Spec("b", 1), 100, eco, out why));
        Assert.StartsWith("cooldown", why);
        Assert.NotNull(b.Submit("p2", "Hawk", "Boscali", Spec("c", 1), 100, eco, out _)); // other players have their own timer
        Assert.Null(b.Submit("p3", "X", "Boscali", Spec("d", 2, "Crate"), 0, eco, out why)); // 1 item → 1 point
        Assert.Contains("1 point only", why);
        Assert.Null(b.Submit("p3", "X", "Boscali", Spec("e", 1, "Crate", "Fighter1"), 0, eco, out why));
        Assert.Equal("not a cargo helicopter", why);
        eco.Money = 5;
        Assert.Null(b.Submit("p4", "Y", "Boscali", Spec("f", 1), 0, eco, out why));
        Assert.StartsWith("not enough faction funds", why);
    }

    [Fact]
    public void QueueIsFifoPerFactionAndLimitedPerPlayer()
    {
        var b = new LogisticsBook { CooldownPerDropS = 0, MaxQueuedPerPlayer = 2 };
        var eco = new Eco { Money = 1000 };
        b.Submit("p1", "Viper", "Boscali", Spec("a", 1), 0, eco, out _);
        b.Submit("p2", "Hawk", "Boscali", Spec("b", 1), 1, eco, out _);
        b.Submit("p1", "Viper", "Boscali", Spec("c", 1), 2, eco, out _);
        Assert.Null(b.Submit("p1", "Viper", "Boscali", Spec("d", 1), 3, eco, out var why));
        Assert.Contains("2 requests waiting", why);
        Assert.Equal("a", b.NextQueued("Boscali")!.Id);
        Assert.Null(b.NextQueued("Primeva"));
        Assert.Equal(3, b.QueuePos(b.ById("c")!));
        b.Spawned(b.ById("a")!, "p:1", 5);
        Assert.Equal("b", b.NextQueued("Boscali")!.Id);
        Assert.Equal(2, b.QueuePos(b.ById("c")!));
    }

    [Fact]
    public void RefundsOnlyWhileQueuedAndTracksDeliveries()
    {
        var b = new LogisticsBook { CooldownPerDropS = 0 };
        var eco = new Eco();
        b.Submit("p1", "Viper", "Boscali", Spec("a", 2), 0, eco, out _);
        b.Submit("p1", "Viper", "Boscali", Spec("b", 1), 0, eco, out _);
        Assert.Null(b.Cancel("p1", "b", eco));
        Assert.Equal(LogiState.Refunded, b.ById("b")!.State);
        var a = b.ById("a")!;
        b.Spawned(a, "p:7", 0);
        Assert.Equal("it is already flying", b.Cancel("p1", "a", eco));
        b.DeliveredPoint(a, 0, 10);
        Assert.Equal(LogiState.Flying, a.State);
        b.DeliveredPoint(a, 1, 20);
        Assert.Equal(LogiState.Returning, a.State);
        b.Ended(a);
        Assert.Equal(LogiState.Done, a.State);
        Assert.Null(a.Reason);
        Assert.Equal(68, eco.Money); // a paid, b refunded
    }

    [Fact]
    public void StateMessageShowsMineAndTeamFlights()
    {
        var b = new LogisticsBook();
        var eco = new Eco { Money = 1000 };
        b.Submit("p1", "Viper", "Boscali", Spec("a", 1), 0, eco, out _);
        b.Submit("p2", "Hawk", "Boscali", Spec("b", 1), 0, eco, out _);
        b.Spawned(b.ById("b")!, "p:9", 0);
        using var doc = JsonDocument.Parse(b.StateJson("p1", "Boscali", 900, 60, true, null));
        var reqs = doc.RootElement.GetProperty("requests");
        Assert.Equal(2, reqs.GetArrayLength());
        Assert.True(reqs[0].GetProperty("mine").GetBoolean());
        Assert.Equal(1, reqs[0].GetProperty("queuePos").GetInt32());
        Assert.False(reqs[1].GetProperty("mine").GetBoolean());
        Assert.Equal(300, doc.RootElement.GetProperty("cooldownLeft").GetDouble());
        var spec = LogiSpec.Parse("{\"type\":\"logistics\",\"op\":\"request\",\"id\":\"q\",\"aircraft\":\"UtilityHelo1\",\"mounts\":[\"F\",\"R\"],\"points\":[{\"x\":1,\"z\":2},{\"x\":3}]}")!;
        Assert.Single(spec.Points);
        Assert.Equal("F+R", spec.Mount);
    }

    [Fact]
    public void EveryEndedRunIsDoneWithAReason()
    {
        var b = new LogisticsBook { CooldownPerDropS = 0, StuckTimeoutS = 600, ReturnTimeoutS = 600 };
        var eco = new Eco { Money = 1000 };
        // shot down after one of two drops: done, 1/2 delivered, with the reason
        var a = b.Submit("p1", "V", "B", Spec("a", 2), 0, eco, out _)!;
        b.Spawned(a, "p:1", 0);
        b.DeliveredPoint(a, 0, 100);
        b.Ended(a, null, LogiState.KIA);
        Assert.Equal(LogiState.Done, a.State); // an attempt, shown as KIA
        Assert.Equal(1, a.DeliveredCount);
        Assert.Equal(LogiState.KIA, a.Outcome);
        using (var doc = JsonDocument.Parse(b.StateJson("p1", "B", 0, 0, true, null)))
            Assert.Equal("kia", doc.RootElement.GetProperty("requests")[0].GetProperty("outcome").GetString());
        // cargo bay empty with a point left: the rest is given up, it flies home, then lands = done
        var c = b.Submit("p2", "H", "B", Spec("c", 2), 0, eco, out _)!;
        b.Spawned(c, "p:2", 0);
        b.DeliveredPoint(c, 0, 50);
        b.Abandon(c, "cargo bay empty", 60);
        Assert.Equal(LogiState.Returning, c.State);
        Assert.Equal(-1, c.NextPoint);
        b.DeliveredPoint(c, 1, 70); // ignored once given up
        Assert.Equal(1, c.DeliveredCount);
        b.Ended(c);
        Assert.Equal(LogiState.Done, c.State);
        Assert.Equal("cargo bay empty", c.Reason);
        // stuck: 10 min without progress gives the points up; 10 min more without landing ends it
        var d = b.Submit("p3", "X", "B", Spec("d", 1), 0, eco, out _)!;
        b.Spawned(d, "p:3", 0);
        b.CheckTimeouts(599);
        Assert.Equal(LogiState.Flying, d.State);
        b.CheckTimeouts(601);
        Assert.Equal(LogiState.Returning, d.State);
        LogiRequest? ended = null;
        b.CheckTimeouts(1202, r => ended = r);
        Assert.Equal(LogiState.Done, d.State);
        Assert.Same(d, ended);
        Assert.Equal("no progress for 10 min; didn't land in time", d.Reason);
    }
}

public class MissionFilterTests
{
    private const string Mission = "{\"JsonVersion\":6,\"MapKey\":{\"Path\":\"Heartland\"},\n" +
        "\"vehicles\":[{\"type\":\"SAM\",\"faction\":\"Primeva\",\"UniqueName\":\"sam1\",\"waypoints\":[{\"x\":1.25}]}," +
        "{\"type\":\"Truck\",\"faction\":\"Boscali\",\"UniqueName\":\"truck1\",\"globalPosition\":{\"x\":12.3456789,\"y\":0,\"z\":-4e3}}]," +
        "\"buildings\":[{\"type\":\"Radar\",\"faction\":\"Primeva\",\"UniqueName\":\"radar1\"},{\"type\":\"Rock\",\"faction\":\"\",\"UniqueName\":\"rock1\"}," +
        "{\"type\":\"Hut\",\"faction\":\"None\",\"UniqueName\":\"hut1\"}]," +
        "\"airbases\":[{\"faction\":\"Primeva\",\"UniqueName\":\"base1\",\"DisplayName\":\"Red \\\"Base\\\"\"}]," +
        "\"factions\":[{\"factionName\":\"Boscali\",\"startingBalance\":100},{\"factionName\":\"Primeva\",\"startingBalance\":900,\"supplies\":[1,2]}]," +
        "\"objectives\":[{\"Type\":\"Destroy\",\"Faction\":\"Boscali\",\"UniqueName\":\"o1\",\"Hidden\":false}," +
        "{\"Type\":\"Destroy\",\"Faction\":\"Boscali\",\"UniqueName\":\"o2\",\"Hidden\":true}," +
        "{\"Type\":\"Defend\",\"Faction\":\"Primeva\",\"UniqueName\":\"o3\",\"Hidden\":false}]," +
        "\"outcomes\":[{\"Type\":\"Win\"}]}";

    [Fact]
    public void TakesOutEnemiesAndKeepsTheRestExactly()
    {
        var outJson = MissionFilter.WithoutEnemies(Mission, "Boscali");
        using var doc = JsonDocument.Parse(outJson);
        var r = doc.RootElement;
        string[] Names(string list, string key = "UniqueName") => r.GetProperty(list).EnumerateArray().Select(e => e.GetProperty(key).GetString()!).ToArray();
        Assert.Equal(new[] { "truck1" }, Names("vehicles"));
        Assert.Equal(new[] { "rock1", "hut1" }, Names("buildings"));
        Assert.Equal(new[] { "o1" }, Names("objectives"));
        Assert.Equal(new[] { "base1" }, Names("airbases")); // airbases show on the in-game map for every side
        var factions = r.GetProperty("factions").EnumerateArray().ToArray();
        Assert.Equal(100, factions[0].GetProperty("startingBalance").GetInt32());
        Assert.Equal("Primeva", factions[1].GetProperty("factionName").GetString());
        Assert.False(factions[1].TryGetProperty("startingBalance", out _));
        // Kept parts are copied byte for byte (numbers, escapes, nesting).
        Assert.Contains("\"globalPosition\":{\"x\":12.3456789,\"y\":0,\"z\":-4e3}", outJson);
        Assert.Contains("\"DisplayName\":\"Red \\\"Base\\\"\"", outJson);
        Assert.Contains("\"MapKey\":{\"Path\":\"Heartland\"}", outJson);
        Assert.DoesNotContain("sam1", outJson);
        Assert.DoesNotContain("radar1", outJson);
    }

    [Fact]
    public void WithNoSideEveryFactionIsEnemy()
    {
        using var doc = JsonDocument.Parse(MissionFilter.WithoutEnemies(Mission, null));
        Assert.Empty(doc.RootElement.GetProperty("vehicles").EnumerateArray());
        Assert.Empty(doc.RootElement.GetProperty("objectives").EnumerateArray());
        Assert.Equal(2, doc.RootElement.GetProperty("buildings").GetArrayLength());
    }

    [Fact]
    public void RealMissionStaysValidAndLosesOnlyEnemies()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../raw/missions/Baeloha's Mental Escalation - PALA - Restricted/Baeloha's Mental Escalation - PALA - Restricted.json");
        if (!File.Exists(path)) return; // game files aren't in every checkout
        var src = File.ReadAllText(path);
        using var before = JsonDocument.Parse(src);
        using var after = JsonDocument.Parse(MissionFilter.WithoutEnemies(src, "Primeva"));
        foreach (var list in new[] { "aircraft", "vehicles", "ships", "buildings", "scenery", "containers" })
        {
            if (!before.RootElement.TryGetProperty(list, out var b)) continue;
            var keep = b.EnumerateArray().Count(e => { var f = e.GetProperty("faction").GetString(); return string.IsNullOrEmpty(f) || f == "None" || f == "Primeva"; });
            Assert.Equal(keep, after.RootElement.GetProperty(list).GetArrayLength());
            Assert.All(after.RootElement.GetProperty(list).EnumerateArray(), e => Assert.NotEqual("Boscali", e.GetProperty("faction").GetString()));
        }
        Assert.Equal(before.RootElement.GetProperty("airbases").GetArrayLength(), after.RootElement.GetProperty("airbases").GetArrayLength());
    }
}

public class UnavailableLogisticsTests
{
    [Fact]
    public void RefusesWithTheReason()
    {
        var l = new UnavailableLogistics(UnavailableLogistics.Game035);
        Assert.False(l.Enabled(out var why));
        Assert.Contains("0.35", why);
        var reply = System.Text.Json.JsonDocument.Parse(l.FromPlanner("{\"type\":\"logistics\",\"op\":\"request\",\"id\":\"r1\"}", 0)!).RootElement;
        Assert.Equal("r1", reply.GetProperty("id").GetString());
        Assert.False(reply.GetProperty("ok").GetBoolean());
    }
}
