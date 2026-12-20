using System.Text.Json;
using NOPlannerLink.Core;

// Fake Nuclear Option session for testing the planner without the game.
//   dotnet run -- [mission.json] [--faction Boscali] [--single] [--port 8787] [--answer accept|decline|none] [--logistics]
// Default role is "host" (multiplayer: the mission is sent without enemies and planner targets go through the
// in-game prompt); --single plays single-player (full mission, targets lock directly).
// Co-pilot tasks (mod 1.5) are answered automatically 3 s after they appear (default: accept), as if the
// pilot pressed the in-game keys; type y / n + Enter in the console to answer the current one yourself.
// mod 1.8: a new planner connection must be allowed in game first; the same answer rule applies to that prompt.
// With a mission file, enemy units use the mission's real UniqueNames, so the planner can
// match them; one enemy is destroyed 20 s after the first planner connects.
var argv = args.ToList();
string? Opt(string name) { var i = argv.IndexOf(name); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : null; }
var port = int.Parse(Opt("--port") ?? "8787");
var faction = Opt("--faction") ?? "Boscali";
var single = argv.Contains("--single");
var missionPath = argv.FirstOrDefault(a => a.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

var world = new FakeWorld(faction, single, missionPath);
using var server = new WsServer(port, new OriginPolicy("*").Allowed, Console.WriteLine);
server.Start();
var answer = Opt("--answer") ?? "accept";
var link = new LinkService(server, 4, "1.10.1-harness") { Draw = world.Draw };
world.Draw.Mine.Changed += () => Console.WriteLine($"[harness] my drawings: {string.Join(", ", world.Draw.Mine.Live.Select(d => $"{d.Kind}:{d.Id}({d.Origin} r{d.Rev}{(d.Text != "" ? " " + d.Text : "")})"))}");
world.Draw.NavChanged += () => Console.WriteLine($"[harness] nav route: {world.Draw.Nav.Route?.Name ?? "none"} ({world.Draw.Nav.Route?.Wps.Count ?? 0} wps)");
link.SetTaskKeys("RCtrl+Y", "RCtrl+N");
link.PairArrived += p => Console.WriteLine($"[harness] in-game: a planner wants to connect ({p.Origin ?? "no origin"})");
link.TaskArrived += t => Console.WriteLine($"[harness] in-game task from {t.From}: {t.Title} {t.Text} (unit {t.UnitId ?? "-"})");
Console.WriteLine($"Fake game on ws://localhost:{port} · faction {faction} · {(single ? "single-player" : "multiplayer host")} · {world.Describe()} · tasks: {answer}");
var clock = System.Diagnostics.Stopwatch.StartNew();
var keys = new System.Collections.Concurrent.ConcurrentQueue<bool>();
new Thread(() => { string? l; while ((l = Console.ReadLine()) != null) { if (l.Trim() == "y") keys.Enqueue(true); else if (l.Trim() == "n") keys.Enqueue(false); } }) { IsBackground = true }.Start();
string? lastFlash = null;
while (true)
{
    var now = clock.Elapsed.TotalSeconds;
    link.Tick(now, world);
    var cur = link.Tasks.Current;
    var pair = link.Pairing;
    if (pair != null)
    {
        // mod 1.8: "a planner wants to connect" — answered like a task (y / n, or automatically after 3 s).
        if (keys.TryDequeue(out var pk)) link.AnswerPairing(pk, now);
        else if (answer != "none" && now - pair.ShownAt > 3) link.AnswerPairing(answer == "accept", now);
    }
    else if (keys.TryDequeue(out var k)) link.AnswerTask(k, now, world);
    else if (cur != null && answer != "none" && now - cur.ShownAt > 3) link.AnswerTask(answer == "accept", now, world);
    if (link.Tasks.Flash != lastFlash) { lastFlash = link.Tasks.Flash; if (lastFlash != null) Console.WriteLine($"[harness] in-game: {lastFlash}"); }
    Thread.Sleep(20);
}

sealed class FakeWorld : IWorldSource
{
    private readonly string faction;
    private readonly bool single;
    private readonly List<(string id, string type, string faction, double x, double y, double z, string kind)> statics = new();
    private readonly HashSet<string> destroyed = new();
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly double cx, cz;
    private string? victim, second;
    private bool loaded;
    private List<string>? targets; // my aircraft's target list (first = primary); the planner can change it
    private readonly HashSet<string> visible = new();
    public IReadOnlyCollection<string> Destroyed => destroyed;

    private readonly string? missionText;
    private readonly string? missionName;
    private readonly string mapKey = "(None,)";
    public string? MissionJson(out string? name) { name = missionName; return missionText; }

    public string? SetOverlay(OverlaySet overlay)
    {
        if (!loaded) return "not in a mission";
        Console.WriteLine($"[harness] in-game map overlay: {overlay.Lines.Count} lines, {overlay.Labels.Count} labels" +
            (overlay.Labels.Count > 0 ? " (" + string.Join(", ", overlay.Labels.Take(6).Select(l => l.Text)) + ")" : ""));
        return null;
    }

    public string? SelectTarget(string op, string? id)
    {
        targets ??= new List<string>();
        if (op == "clear") { targets.Clear(); return null; }
        if (id == null) return "unit not found";
        var s = statics.FirstOrDefault(x => x.id == id);
        var f = s.id != null ? s.faction : id == "p:201" ? "enemy" : null;
        if (f == null || destroyed.Contains(id)) return "unit not found";
        if (f == faction || f == "Neutral") return "only enemy units can be targeted";
        if (!visible.Contains(id)) return "your side hasn't detected it";
        if (op == "remove") { targets.Remove(id); return null; }
        if (!targets.Contains(id)) targets.Insert(0, id);
        Console.WriteLine($"[harness] target list: {string.Join(", ", targets)}");
        return null;
    }

    public FakeWorld(string faction, bool single, string? missionPath)
    {
        this.faction = faction;
        this.single = single;
        if (missionPath != null)
        {
            missionText = File.ReadAllText(missionPath);
            missionName = Path.GetFileNameWithoutExtension(missionPath);
            using var doc = JsonDocument.Parse(missionText);
            // Report the map like the game does (MapKey.ToString()).
            if (doc.RootElement.TryGetProperty("MapKey", out var mk) && mk.TryGetProperty("Path", out var mp) && !string.IsNullOrEmpty(mp.GetString()))
                mapKey = $"(None,{mp.GetString()})"; // 0.35 style: the type is unused
            foreach (var (list, kind) in new[] { ("vehicles", "ground"), ("buildings", "building"), ("ships", "ship") })
            {
                if (!doc.RootElement.TryGetProperty(list, out var arr)) continue;
                foreach (var u in arr.EnumerateArray())
                {
                    var p = u.GetProperty("globalPosition");
                    var f = u.TryGetProperty("faction", out var fv) ? fv.GetString() ?? "Neutral" : "Neutral";
                    statics.Add((u.GetProperty("UniqueName").GetString()!, u.GetProperty("type").GetString()!, f == "" || f == "None" ? "Neutral" : f,
                        p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble(), p.GetProperty("z").GetDouble(), kind));
                }
            }
        }
        if (statics.Count == 0)
        {
            statics.Add(("SAM_1", "SAMTrailer1", "Primeva", 6000, 100, 4000, "ground"));
            statics.Add(("IFV_1", "AFV8_IFV", "Primeva", 5000, 100, 2000, "ground"));
            statics.Add(("IFV_2", "AFV8_IFV", faction, -3000, 100, -2000, "ground"));
        }
        // Fly around the first enemy ground unit so it gets "detected" and destroyed.
        var target = statics.FirstOrDefault(s => s.faction != faction && s.faction != "Neutral" && s.kind == "ground");
        if (target.id == null) target = statics[0];
        victim = target.id;
        var t0 = target;
        second = statics.Where(s => s.faction == t0.faction && s.kind == "ground" && s.id != t0.id)
            .OrderBy(s => (s.x - t0.x) * (s.x - t0.x) + (s.z - t0.z) * (s.z - t0.z)).Select(s => s.id).FirstOrDefault();
        cx = target.x; cz = target.z;
    }

    /// <summary>My aircraft: fuel burns down, a flare every 10 s, a missile at 25 s, damage to the left wing after 30 s.</summary>
    public OwnshipState? Ownship()
    {
        var t = clock.Elapsed.TotalSeconds;
        var o = new OwnshipState
        {
            Type = "Multirole1", Name = "KR-67 Ifrit", Tas = 150, Ias = 150 * Math.Sqrt(1.006 / 1.225), Alt = 2000, Agl = 1850, Heading = ((t * 150 / 12000 * 180 / Math.PI) + 90) % 360,
            Vs = 0, G = 1.4, Throttle = 0.72, FuelKg = Math.Max(0, 3200 - t * 1.1), Gear = "up", Radar = true,
        };
        o.FuelFrac = o.FuelKg / 4000;
        o.FuelBurn = 1.1;
        var dmg = t > 30 ? Math.Min(0.7, (t - 30) / 60) : 0;
        o.Engines.Add(("Engine", true, 0.72));
        o.Weapons.Add(("30mm cannon", 240, 240, false, false));
        o.Weapons.Add(("AAM-36 Scythe", t > 25 ? 3 : 4, 4, true, false));
        o.Weapons.Add(("AGM-48 Talon", 2, 2, false, false));
        o.Cms.Add(("Flares", Math.Max(0, 60 - (int)(t / 10) * 4), 60, true));
        o.Cms.Add(("Jammer", 100, 100, false));
        // KR-67 (Multirole1) part names as in the game; the left wing and engine take damage over time
        var names = new[] { "nose", "cockpit", "fuselage_F", "fuselage_R", "tail", "nozzle_R", "nozzle_L", "engine_R", "engine_L", "wing1_R", "wing1_L",
            "wingtip_R", "wingtip_L", "flap_R", "flap_L", "elevator_R", "elevator_L", "aileron_R", "aileron_L", "wingRoot_R", "wingRoot_L", "tail_R", "tail_L", "Multirole1" };
        for (var i = 0; i < names.Length; i++)
        {
            var n = names[i];
            var hp = n == "wing1_L" || n == "aileron_L" ? 1 - dmg * 1.3 : n == "engine_L" || n == "nozzle_L" ? 1 - dmg * 0.8 : n == "flap_L" ? 1 - dmg / 2 : 1.0;
            o.Parts.Add((i.ToString(), n, Math.Max(0, hp), n == "wingtip_L" && t > 90));
        }
        return o;
    }

    // ---- logistics (mod 1.6): fake faction funds, a free AI slot 10 s after each request, a helicopter that flies
    // from 15 km south-west of the first point through the points (delivering within 150 m) and away again.
    private double funds = 1000;
    private LocalLogistics? logistics;
    /// <summary>Game 0.35 (mod 1.9): logistics is off, like the real mod. <c>--logistics</c> keeps the 0.34 fake for planner work.</summary>
    public static bool FakeLogistics = Environment.GetCommandLineArgs().Contains("--logistics");
    private static readonly UnavailableLogistics unavailable = new UnavailableLogistics(UnavailableLogistics.Game035);
    // mod 1.10: airbases from the mission file. My bases: runway bases serve planes + helicopters, helipads
    // helicopters only. 20 s in, my first runway base loses its plane hangars (helicopters only); 40 s in, my second
    // base is disabled. Other factions' bases: owner only.
    private List<(string id, string name, string faction, double x, double z, bool helipad)>? airbaseList;
    public void Airbases(List<AirbaseState> into)
    {
        if (!loaded || missionText == null) return;
        if (airbaseList == null)
        {
            airbaseList = new();
            using var doc = JsonDocument.Parse(missionText);
            if (doc.RootElement.TryGetProperty("airbases", out var arr))
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("Disabled", out var d) && d.ValueKind == JsonValueKind.True) continue;
                    var id = a.GetProperty("UniqueName").GetString() ?? "";
                    if (id.StartsWith("<UNIT_AIRBASE>")) continue;
                    var name = a.TryGetProperty("DisplayName", out var dn) ? dn.GetString() ?? id : id;
                    var f = a.TryGetProperty("faction", out var fv) ? fv.GetString() ?? "" : "";
                    var c = a.GetProperty("Center");
                    var n = name.ToLowerInvariant();
                    airbaseList.Add((id, name, f, c.GetProperty("x").GetDouble(), c.GetProperty("z").GetDouble(), n.Contains("heli") || n.Contains("enrichment")));
                }
        }
        var t = clock.Elapsed.TotalSeconds;
        int myIndex = 0;
        foreach (var (id, name, f, x, z, helipad) in airbaseList)
        {
            var st = new AirbaseState { Id = id, Name = name, Faction = string.IsNullOrEmpty(f) || f == "None" ? null : f, X = x, Z = z, Mine = f == faction };
            if (st.Mine)
            {
                if (!helipad && !(myIndex == 0 && t > 20)) { st.Aircraft.Add("Multirole1"); st.Aircraft.Add("Fighter1"); }
                st.Aircraft.Add("UtilityHelo1");
                if (myIndex == 1 && t > 40) { st.Disabled = true; st.Aircraft.Clear(); }
                myIndex++;
            }
            into.Add(st);
        }
    }

    public ILogisticsLink? Logistics => !FakeLogistics ? unavailable : logistics ??= new LocalLogistics(new FakeEconomy(this), () => new LogiPlayer("you", "You", faction), () => (true, null));
    private readonly Dictionary<string, (double x, double z, double startT)> flights = new();

    private sealed class FakeEconomy : ILogiEconomy
    {
        private readonly FakeWorld w;
        public FakeEconomy(FakeWorld w) { this.w = w; }
        public string? Quote(string aircraft, IReadOnlyList<string> mounts, out double price, out int items, out string cargoName)
        {
            price = 0; items = 0; cargoName = string.Join(" + ", mounts);
            double frame = aircraft == "UtilityHelo1" ? 29.5 : aircraft == "QuadVTOL1" ? 118 : -1;
            if (frame < 0) return "only the UH-90 Ibis and VL-49 Tarantula can fly logistics";
            price = frame;
            foreach (var mount in mounts)
            {
                var m = System.Text.RegularExpressions.Regex.Match(mount, @"x(\d+)");
                var n = m.Success && !mount.StartsWith("Troops") ? int.Parse(m.Groups[1].Value) : 1;
                items += 1; // one drop point per loaded bay, like the game mod
                price += (mount.Contains("Container") ? 2.0 : mount.Contains("Pallet") ? 0.3 : 1.0) * n;
            }
            return null;
        }
        public double Funds(string faction) => w.funds;
        public bool Charge(string faction, double amount) { if (w.funds < amount) return false; w.funds -= amount; Console.WriteLine($"[harness] logistics charged ${amount}M, faction funds ${w.funds}M"); return true; }
        public void Refund(string faction, double amount) { w.funds += amount; Console.WriteLine($"[harness] logistics refunded ${amount}M"); }
    }

    private void SimLogistics(double t, List<EntityState> into)
    {
        if (!FakeLogistics) return;
        var book = (logistics ?? (LocalLogistics)Logistics!).Book;
        foreach (var r in book.Requests.ToArray())
        {
            if (r.State == LogiState.Queued && t - r.Created > 10)
            {
                var p0 = r.Points[0];
                flights[r.Id] = (p0.x - 10600, p0.z - 10600, t);
                book.Spawned(r, "p:9" + r.Seq, t);
                Console.WriteLine($"[harness] logistics {r.Id}: AI slot free, {r.Aircraft} spawned");
            }
            if (!flights.TryGetValue(r.Id, out var f) || !LogiState.Active(r.State)) continue;
            var next = r.NextPoint;
            (double x, double z) target = next >= 0 ? r.Points[next] : (r.Points[^1].x + 12000, r.Points[^1].z);
            var dx = target.x - f.x; var dz = target.z - f.z; var d = Math.Sqrt(dx * dx + dz * dz);
            var step = Math.Min(d, 300 * 0.25); // 300 m/s (sped up) at the 4 Hz capture rate
            f = (f.x + dx / Math.Max(d, 1) * step, f.z + dz / Math.Max(d, 1) * step, f.startT);
            flights[r.Id] = f;
            if (next >= 0 && d < 150) { book.DeliveredPoint(r, next, t, (f.x, f.z)); Console.WriteLine($"[harness] logistics {r.Id}: point {next + 1} delivered"); }
            else if (next < 0 && d < 150) { book.Ended(r); Console.WriteLine($"[harness] logistics {r.Id}: landed, done"); }
            into.Add(new EntityState { Id = r.UnitId!, Type = r.Aircraft, Kind = "aircraft", Faction = faction, X = f.x, Y = 300, Z = f.z, Heading = Math.Atan2(dx, dz) * 180 / Math.PI, Speed = 60 });
        }
    }

    public string Describe() => $"{statics.Count} units, will destroy '{victim}'";

    public SessionInfo Session() => new()
    {
        InMission = true,
        Role = single ? "single" : "host",
        Mission = "Harness mission",
        Map = mapKey,
        LocalFaction = faction,
        LocalPlayer = "You",
    };

    public double Capture(List<EntityState> into, List<GameEvent> events)
    {
        var t = clock.Elapsed.TotalSeconds;
        if (!loaded) { loaded = true; events.Add(new GameEvent { Kind = "missionLoaded", Text = "Harness mission" }); }
        if (t > 20 && victim != null && destroyed.Add(victim))
            events.Add(new GameEvent { Kind = "destroyed", T = t, Target = victim, Source = "You" });

        // My plane: 12 km circle around the target, 150 m/s at 2000 m.
        double a = t * 150 / 12000;
        var me = Plane("me", "Multirole1", faction, cx + 12000 * Math.Sin(a), 2000, cz + 12000 * Math.Cos(a), a, 150, "You", true);
        into.Add(me);
        // Teammate (human, same faction) trailing 3 km; friendly AI wider; enemy AI fighter opposite side.
        double b = a - 0.25;
        into.Add(Plane("p:101", "Fighter1", faction, cx + 12000 * Math.Sin(b), 2500, cz + 12000 * Math.Cos(b), b, 150, "Wingman", false));
        double c = -t * 200 / 20000;
        into.Add(Plane("p:102", "Multirole1", faction, cx + 20000 * Math.Sin(c), 4000, cz + 20000 * Math.Cos(c), c + Math.PI, 200, null, false));
        var enemyFaction = statics.FirstOrDefault(s => s.faction != faction && s.faction != "Neutral").faction ?? "Primeva";
        double d = a + Math.PI;
        var bandit = Plane("p:201", "Fighter1", enemyFaction, cx + 25000 * Math.Sin(d), 5000, cz + 25000 * Math.Cos(d), d, 220, null, false);
        // The bandit's radar sweeps me now and then, and every 20 s locks on for 6 s (red line in the planner).
        bandit.RadarOnMe = (int)t % 20 >= 12 && (int)t % 20 < 18 ? 3 : (int)t % 10 < 5 ? 1 : 0;
        if (bandit.RadarOnMe == 0) bandit.JammingMe = true; // ...and jams me the rest of the time
        if (targets != null && targets.Contains(bandit.Id)) bandit.TargetRank = targets.IndexOf(bandit.Id) + 1;
        if (Visible(bandit, me) || bandit.RadarOnMe > 0) { into.Add(bandit); visible.Add(bandit.Id); }
        else visible.Remove(bandit.Id);

        // An incoming missile from the locked SAM site between 8 s and 18 s.
        var src = statics.FirstOrDefault(s => s.id == victim);
        if (src.id != null && t > 8 && t < 18)
        {
            var f = (t - 8) / 10;
            var msl = new EntityState
            {
                Id = "p:301", Type = "AAM2", Kind = "missile", Faction = src.faction,
                X = src.x + (me.X - src.x) * f, Y = 100 + (me.Y - 100) * f, Z = src.z + (me.Z - src.z) * f,
                Heading = Math.Atan2(me.X - src.x, me.Z - src.z) * 180 / Math.PI, Speed = 900, IncomingOnMe = true,
            };
            into.Add(msl);
        }

        SimLogistics(t, into);
        SimDrawings(t, me, bandit);
        foreach (var s in statics)
        {
            if (destroyed.Contains(s.id)) continue;
            var e = new EntityState { Id = s.id, Type = s.type, Kind = s.kind, Faction = s.faction, X = s.x, Y = s.y, Z = s.z };
            // Targets: start with the victim (primary) and its neighbour; the planner can change the list.
            if (targets == null) targets = new List<string> { victim!, second! }.Where(x => x != null).ToList();
            var rank = targets.Where(x => !destroyed.Contains(x)).ToList().IndexOf(s.id);
            if (rank >= 0) e.TargetRank = rank + 1;
            // Jamming: the 'second' radar is jammed by my friendly AI (p:102) in 10 s windows.
            if (s.id == second && (int)t % 20 >= 10) { e.Jammed = true; e.JammedBy = "p:102"; }
            // Enemy radars near me paint me: the victim locks me, other enemies within 20 km cycle painted → detected.
            if (s.faction != faction && s.faction != "Neutral")
            {
                var dist = Math.Sqrt((s.x - me.X) * (s.x - me.X) + (s.z - me.Z) * (s.z - me.Z));
                if (s.id == victim) e.RadarOnMe = 3;
                else if (dist < 20000 && s.kind == "ground" && (s.id.GetHashCode() & 7) == 0) e.RadarOnMe = ((int)t / 3 % 3 == 0) ? 0 : (int)t / 3 % 3;
            }
            if (Visible(e, me) || e.RadarOnMe > 0) { into.Add(e); visible.Add(e.Id); }
            else visible.Remove(e.Id);
        }
        return t;
    }

    /// <summary>mod 1.7: my drawings / teammates' drawings / nav, as the in-game tools would make them.</summary>
    public readonly DrawLink Draw = new DrawLink { Sharing = "ok" };
    private bool drewInGame;
    private double teamAt = -10, wpAddedAt = -1;

    private void SimDrawings(double t, EntityState me, EntityState bandit)
    {
        // 5 s in: "the pilot" draws on the in-game map: a note on the bandit, a BRA from me to it, a pen line, a ring.
        if (!drewInGame && t > 5)
        {
            drewInGame = true;
            Draw.Mine.Put(new Drawing { Id = "g-note", Kind = "note", Pts = new[] { bandit.X, bandit.Z }, Anchors = new string?[] { bandit.Id }, Text = "BANDIT", Color = "#ff5a4f", AuthorId = "you", AuthorName = "You" });
            Draw.Mine.Put(new Drawing { Id = "g-bra", Kind = "bra", Pts = new[] { me.X, me.Z, bandit.X, bandit.Z }, Anchors = new string?[] { me.Id, bandit.Id }, Color = "#33ff33", Arrow = true, AuthorId = "you", AuthorName = "You" });
            Draw.Mine.Put(new Drawing { Id = "g-pen", Kind = "pen", Pts = Enumerable.Range(0, 30).SelectMany(i => new[] { cx - 15000 + i * 600.0, cz + 8000 + 1500 * Math.Sin(i / 4.0) }).ToArray(), Color = "#ffd23f", AuthorId = "you", AuthorName = "You" });
            Draw.Mine.Put(new Drawing { Id = "g-ring", Kind = "circle", Pts = new[] { cx, cz }, Rx = 10 * 1852, Rz = 10 * 1852, Text = "10nm", Color = "#39e6ff", AuthorId = "you", AuthorName = "You" });
        }
        // The wingman shares a note and a CAP circle every 5 s (heartbeat).
        if (t - teamAt > 5)
        {
            teamAt = t;
            Draw.SetTeam("p:101", "Wingman", new List<Drawing>
            {
                new Drawing { Id = "w-note", Kind = "note", Pts = new[] { cx + 18000, cz - 6000 }, Text = "CAP 2", Color = "#3fe05a", Rev = 1 },
                new Drawing { Id = "w-ring", Kind = "circle", Pts = new[] { cx + 18000, cz - 6000 }, Rx = 8000, Rz = 8000, Color = "#3fe05a", Rev = 1 },
            }, t);
        }
        Draw.ExpireTeam(t, 15);
        // Navigation along the route the planner set; 40 s after it's set, "the pilot" adds a waypoint in game.
        var route = Draw.Nav.Route;
        if (route != null)
        {
            if (wpAddedAt < 0) wpAddedAt = t;
            if (t - wpAddedAt > 40 && route.Wps.All(w => w.Id != "g-wp"))
            {
                route.Wps.Add(new NavWp { Id = "g-wp", X = cx - 20000, Z = cz - 20000, Label = (route.Wps.Count + 1).ToString() });
                Draw.RouteDirty = true;
                Console.WriteLine("[harness] in-game waypoint added to " + route.Name);
            }
            if (Draw.Nav.Update(me.X, me.Z, me.Heading, true, id => id == bandit.Id ? (bandit.X, bandit.Z) : ((double, double)?)null))
                Console.WriteLine($"[harness] nav: next waypoint {Draw.Nav.Next + 1}/{route.Wps.Count}");
        }
        else wpAddedAt = -1;
    }

    /// <summary>Side intel: enemies count as "detected" within 30 km of my plane.</summary>
    private bool Visible(EntityState e, EntityState me)
    {
        if (e.Faction == faction || e.Faction == "Neutral") return true;
        var near = Math.Sqrt((e.X - me.X) * (e.X - me.X) + (e.Z - me.Z) * (e.Z - me.Z)) < 30000;
        e.Detected = near;
        return near;
    }

    private static EntityState Plane(string id, string type, string faction, double x, double y, double z, double angle, double speed, string? player, bool local) => new()
    {
        Id = id, Type = type, Kind = "aircraft", Faction = faction, X = x, Y = y, Z = z,
        Heading = ((angle * 180 / Math.PI) + 90) % 360, Speed = speed, Player = player, IsLocal = local,
    };
}
