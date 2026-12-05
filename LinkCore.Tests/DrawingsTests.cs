using System.Text.Json;
using NOPlannerLink.Core;
using Xunit;

public class DrawingBookTests
{
    private static Drawing Note(string id, string text = "SAM", double x = 100, double z = 200) =>
        new Drawing { Id = id, Kind = "note", Pts = new[] { x, z }, Text = text };

    private static Drawing Parse(string json) => Drawing.Parse(MiniJson.Parse(json));

    [Fact]
    public void RoundTripsThroughJson()
    {
        var d = new Drawing { Id = "a", Kind = "bra", Pts = new[] { 1.0, 2, 3, 4 }, Anchors = new string?[] { "me", "u7" }, Text = "x", Color = "#ff0000", Arrow = true, Priv = true, AuthorId = "p", AuthorName = "Viper", Rev = 3 };
        var w = new JsonWriter();
        d.Write(w);
        var back = Parse(w.ToString());
        Assert.True(back.SameContent(d));
        Assert.Equal(3, back.Rev);
        Assert.Equal("u7", back.AnchorAt(1));
        Assert.Equal("Viper", back.AuthorName);
        using var doc = JsonDocument.Parse(w.ToString());
        Assert.Equal("bra", doc.RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public void RejectsBadItems()
    {
        Assert.Throws<FormatException>(() => Parse("{\"id\":\"a\",\"kind\":\"bomb\",\"pts\":[1,2]}"));
        Assert.Throws<FormatException>(() => Parse("{\"id\":\"a\",\"kind\":\"note\",\"pts\":[]}"));
        Assert.Throws<FormatException>(() => Parse("{\"id\":\"a\",\"kind\":\"note\",\"pts\":[1e9,2]}"));
        var long_ = Parse("{\"id\":\"a\",\"kind\":\"note\",\"pts\":[1,2],\"text\":\"" + new string('x', 200) + "\"}");
        Assert.Equal(DrawingBook.MaxText, long_.Text.Length);
    }

    [Fact]
    public void LocalEditsBumpRevAndQueueForPlanner()
    {
        var b = new DrawingBook();
        Assert.Null(b.Put(Note("a")));
        Assert.Equal(1, b.Get("a")!.Rev);
        var edit = b.Get("a")!.Clone();
        edit.Text = "SA-6";
        b.Put(edit);
        Assert.Equal(2, b.Get("a")!.Rev);
        var out_ = b.TakeOutbound();
        Assert.Single(out_);
        Assert.Equal("game", out_[0].Origin);
        Assert.Empty(b.TakeOutbound());
    }

    [Fact]
    public void PlannerItemsMergeByRevWithoutEcho()
    {
        var b = new DrawingBook();
        b.Put(Note("a")); // rev 1
        b.TakeOutbound();
        var older = Note("a", "old"); older.Rev = 1; older.Origin = "planner";
        Assert.False(b.Apply(older)); // equal rev: the game's edit wins the tie
        var newer = Note("a", "new"); newer.Rev = 2; newer.Origin = "planner";
        Assert.True(b.Apply(newer));
        Assert.Equal("new", b.Get("a")!.Text);
        Assert.Empty(b.TakeOutbound()); // not echoed
        var stale = Note("a", "stale"); stale.Rev = 1;
        Assert.False(b.Apply(stale));
    }

    [Fact]
    public void TombstonesStopLateCopies()
    {
        var b = new DrawingBook();
        var del = new Drawing { Id = "a", Deleted = true, Rev = 4, Origin = "planner" };
        b.Apply(del);
        var late = Note("a"); late.Rev = 3; late.Origin = "planner";
        Assert.False(b.Apply(late));
        Assert.Null(b.Get("a"));
    }

    [Fact]
    public void UndoRedoAndClear()
    {
        var b = new DrawingBook();
        b.Put(Note("a"));
        b.Put(Note("b"));
        b.Clear();
        Assert.Equal(0, b.LiveCount);
        Assert.True(b.Undo()); // clear is one step
        Assert.Equal(2, b.LiveCount);
        Assert.True(b.Undo()); // removes b
        Assert.Null(b.Get("b"));
        Assert.True(b.Redo());
        Assert.NotNull(b.Get("b"));
        Assert.True(b.Get("b")!.Rev > 1); // undo / redo are new revisions the planner will take
    }

    [Fact]
    public void LimitsDrawingsAndPenPoints()
    {
        var b = new DrawingBook();
        for (var i = 0; i < DrawingBook.MaxDrawings; i++) Assert.Null(b.Put(Note("n" + i)));
        Assert.NotNull(b.Put(Note("one-more")));
        var b2 = new DrawingBook();
        var pen = new Drawing { Id = "p", Kind = "pen", Pts = new double[(DrawingBook.MaxPenPoints + 1) * 2] };
        Assert.NotNull(b2.Put(pen));
    }

    [Fact]
    public void TeamSnapshotDropsPrivateAndCaps()
    {
        var b = new DrawingBook();
        b.Put(Note("a"));
        var p = Note("b"); p.Priv = true;
        b.Put(p);
        var link = new DrawLink();
        link.Mine.Put(Note("a"));
        link.Mine.Put(p.Clone());
        var team = TeamParser.Parse(link.SharedSnapshot());
        Assert.Single(team);
        Assert.Equal("a", team[0].Id);
    }
}

public class ShareSnapshotTests
{
    [Fact]
    public void CapsSizeAndThinsPen()
    {
        var l = new DrawLink();
        l.Mine.Put(new Drawing { Id = "pen", Kind = "pen", Pts = Enumerable.Range(0, 1000).SelectMany(i => new[] { i * 10.0, i * 5.0 }).ToArray() });
        for (var i = 0; i < 60; i++) l.Mine.Put(new Drawing { Id = "n" + i, Kind = "note", Pts = new[] { 1.0 * i, 2 }, Text = "NOTE " + i });
        var json = l.SharedSnapshot(4000, out var left);
        Assert.True(json.Length <= 4000);
        Assert.True(left > 0);
        var items = TeamParser.Parse(json);
        Assert.Equal("pen", items[0].Id);
        Assert.True(items[0].PointCount <= 101);
    }
}

public class NavTests
{
    private static NavRoute Route() => new NavRoute
    {
        FlightId = "f1",
        Wps = { new NavWp { Id = "1", X = 0, Z = 10000, Label = "1" }, new NavWp { Id = "2", X = 0, Z = 30000, Label = "2" } },
    };

    [Fact]
    public void ReachesWithinRange()
    {
        var n = new NavState();
        n.Set(Route());
        Assert.False(n.Update(0, 0, 0, true));
        Assert.True(n.Update(0, 8000, 0, true)); // 2 km from WP1
        Assert.Equal(1, n.Next);
    }

    [Fact]
    public void PassedBehindCountsOnlyAfterBeingAhead()
    {
        var n = new NavState();
        n.Set(Route());
        Assert.False(n.Update(3000, 0, 0, true)); // WP1 ahead (north), 10.4 km
        Assert.True(n.Update(3000, 13000, 0, true)); // flew past it 4.2 km abeam, now behind
        n.Restart();
        Assert.False(n.Update(0, 20000, 0, true)); // WP1 behind right after restart: waits
        Assert.Equal(0, n.Next);
        Assert.False(n.Update(0, 20000, 180, true)); // turned toward it: armed
        Assert.True(n.Update(0, 11000, 180, true)); // within 2.5 km
    }

    [Fact]
    public void TaxiingDoesNotCount()
    {
        var n = new NavState();
        n.Set(Route());
        Assert.False(n.Update(0, 10000, 0, airborne: false));
        Assert.Equal(0, n.Next);
    }

    [Fact]
    public void SkipAndDone()
    {
        var n = new NavState();
        n.Set(Route());
        n.Skip();
        n.Skip();
        Assert.True(n.Done);
        using var doc = JsonDocument.Parse(n.Message());
        Assert.Equal("done", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public void Labels()
    {
        Assert.Equal("WP2 4.2nm 045°", NavState.WpLabel("2", 4.2 * 1852, 45, metric: false));
        Assert.Equal("189° 2.4nm 1.5k ft", NavState.BraLabel(189, 2.4 * 1852, 1.5 * 304.8 * 1000 / 1000, metric: false));
        Assert.Equal("045° 22km 5500 m", NavState.BraLabel(45, 22000, 5480, metric: true));
        Assert.Equal("18k ft", NavState.Alt(18000 / 3.28084, false));
    }
}

public class DrawLinkTests
{
    [Fact]
    public void FullThenPatchesThenNav()
    {
        var l = new DrawLink();
        l.Mine.Put(new Drawing { Id = "a", Kind = "note", Pts = new[] { 1.0, 2 }, Text = "x" });
        var out_ = new List<string>();
        l.Poll(out_, full: true);
        Assert.Contains(out_, m => m.Contains("\"type\":\"drawings\""));
        out_.Clear();
        l.Mine.Put(new Drawing { Id = "b", Kind = "note", Pts = new[] { 1.0, 2 }, Text = "y" });
        l.Poll(out_, full: false);
        Assert.Single(out_);
        Assert.Contains("\"drawingsPatch\"", out_[0]);

        out_.Clear();
        l.FromPlanner("{\"type\":\"nav\",\"op\":\"set\",\"flight\":{\"id\":\"f\",\"name\":\"Viper\",\"color\":\"#ff0000\",\"wps\":[{\"id\":\"w1\",\"x\":0,\"z\":100,\"label\":\"S\"}]}}");
        Assert.Equal("f", l.Nav.Route!.FlightId);
        l.Poll(out_, full: false);
        Assert.Contains(out_, m => m.Contains("\"type\":\"nav\"") && m.Contains("\"active\""));
    }

    [Fact]
    public void PlannerPatchIsAppliedNotEchoed()
    {
        var l = new DrawLink();
        var out_ = new List<string>();
        l.Poll(out_, full: true);
        out_.Clear();
        l.FromPlanner("{\"type\":\"drawingsPatch\",\"upsert\":[{\"id\":\"p1\",\"rev\":1,\"kind\":\"circle\",\"pts\":[0,0],\"rx\":5000,\"rz\":5000,\"text\":\"\",\"color\":\"#ffffff\",\"origin\":\"planner\"}]}");
        Assert.NotNull(l.Mine.Get("p1"));
        l.Poll(out_, full: false);
        Assert.DoesNotContain(out_, m => m.Contains("drawingsPatch"));
    }

    [Fact]
    public void TeamChangesAreAnnounced()
    {
        var l = new DrawLink();
        var out_ = new List<string>();
        l.Poll(out_, full: true);
        out_.Clear();
        l.SetTeam("s1", "Goose", new List<Drawing> { new Drawing { Id = "t", Kind = "note", Pts = new[] { 1.0, 1 }, Text = "CAP" } }, 0);
        l.Poll(out_, full: false);
        Assert.Contains(out_, m => m.Contains("teamDrawings") && m.Contains("Goose"));
        l.ExpireTeam(100, 15);
        Assert.Empty(l.Team);
    }

    [Fact]
    public void PersistsAcrossRestart()
    {
        var l = new DrawLink();
        l.Mine.Put(new Drawing { Id = "a", Kind = "line", Pts = new[] { 1.0, 2, 3, 4 }, Text = "" });
        var saved = l.SaveJson();
        var l2 = new DrawLink();
        l2.LoadJson(saved);
        Assert.NotNull(l2.Mine.Get("a"));
        Assert.True(l2.Mine.HasOutbound); // goes to the planner on connect
    }
}
