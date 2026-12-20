using Cozmo.Room;
using Cozmo.Room.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// The pose-graph map (robot sessions 2026-12-15): views keep being saved as he drives away from the charger, and
/// what he maps while lost joins the room when he recognises a place.
/// </summary>
public class RoomGraphPipelineTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private double _t;
    private DateTimeOffset Now => T0.AddSeconds(_t);

    private (RoomLocalizer L, KeyframeStore S, RoomVision V) Seated()
    {
        var l = new RoomLocalizer(); var s = new KeyframeStore(); var v = new RoomVision(l, s);
        l.Tick(new(Now, 1, RoomLocalizer.Docked, true, true, false)); _t += 1.5;
        l.Tick(new(Now, 1, RoomLocalizer.Docked, true, true, false)); _t += 0.5;
        Assert.Equal(RoomLocalization.Localized, l.Snapshot().State);
        return (l, s, v);
    }

    private void Tick(RoomLocalizer l, uint origin, Pose2 engine, bool onTreads = true) { _t += 0.1; l.Tick(new(Now, origin, engine, onTreads, false, false)); }

    private Pose2 Drive(RoomLocalizer l, uint origin, Pose2 from, double mm, double stepMm = 10)
    {
        var p = from;
        for (double d = 0; d < mm; d += stepMm) { p = p.Compose(new Pose2(stepMm, 0, 0)); Tick(l, origin, p); }
        return p;
    }

    [Fact]
    public void The_map_keeps_growing_as_he_drives_away_from_the_charger()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked;
        // 1.2 m out across the room, looking every 15 cm; then turn round and look back.
        for (int i = 0; i < 8; i++)
        {
            p = Drive(l, 1, p, 150);
            var step = v.Process(Now, 1, p, 0, room.See(p, 0));
            output.WriteLine($"{i}: {step.Outcome}; {l.Snapshot().SigmaPosMm:F0} mm / {l.Snapshot().SigmaYawDeg:F1} deg");
        }
        int ahead = s.Count;
        Assert.True(ahead >= 5, $"{ahead} views on the way out"); // views are kept 15 cm apart
        Assert.True(l.Snapshot().SigmaPosMm < 100, "a pose fix at each stop keeps him placed");
        Assert.True(s.All().Max(k => k.RoomPose.DistanceTo(RoomLocalizer.Docked)) > 1000, "views reach past a metre");
        Assert.NotEqual(RoomLocalization.Lost, l.Snapshot().State);
        Assert.True(l.GraphNodes >= ahead && l.GraphEdges >= ahead);
    }

    [Fact]
    public void Views_he_saves_while_lost_join_the_room_when_he_recognises_a_place()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0));
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        v.Process(Now, 1, p, 0, room.See(p, 0));
        for (int i = 0; i < 12; i++)
        {
            for (int j = 0; j < 6; j++) { p = p.Compose(new Pose2(0, 0, Math.PI / 36)); Tick(l, 1, p); }
            v.Process(Now, 1, p, 0, room.See(p, 0));
        }
        int known = s.Count;

        // Picked up and set down 30 cm away, turned; the engine starts origin 2 at identity.
        Tick(l, 1, p, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        var truth = p.Compose(new Pose2(300, 0, 0.6));
        Tick(l, 2, Pose2.Identity);
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);

        // He drives on, still lost, saving views of new ground (floating).
        var e = Pose2.Identity;
        int floatingSeen = 0;
        for (int i = 0; i < 3; i++)
        {
            e = Drive(l, 2, e, 160);
            var st = v.Process(Now, 2, e, 0, room.See(truth.Compose(e), 0));
            output.WriteLine($"lost {i}: {st.Outcome}; state {l.Snapshot().State}");
            if (st.KeyframeAdded is { } id && l.IsFloating(id)) floatingSeen++;
            if (l.Snapshot().State != RoomLocalization.Lost) break;
        }
        // Then turns and looks until he recognises the room.
        for (int i = 0; i < 12 && l.Snapshot().State == RoomLocalization.Lost; i++)
        {
            for (int j = 0; j < 6; j++) { e = e.Compose(new Pose2(0, 0, Math.PI / 36)); Tick(l, 2, e); }
            var st = v.Process(Now, 2, e, 0, room.See(truth.Compose(e), 0));
            output.WriteLine($"look {i}: {st.Outcome}; state {l.Snapshot().State}");
            if (st.KeyframeAdded is { } id && l.IsFloating(id)) floatingSeen++;
        }
        foreach (var ev in l.Snapshot().RecentEvidence) output.WriteLine($"  {ev.Kind} {ev.Accepted}: {ev.Detail}");
        Assert.NotEqual(RoomLocalization.Lost, l.Snapshot().State);
        Assert.True(floatingSeen >= 1, "he saved views while lost");
        Assert.Empty(l.FloatingIds());
        // Every view saved after the pickup now sits where it really was taken.
        var later = s.All().Where(k => k.Id > known).ToList();
        Assert.NotEmpty(later);
        foreach (var k in later) output.WriteLine($"  view {k.Id} at {k.RoomPose}, {k.SigmaPosMm:F0} mm");
        var now = l.Snapshot().RoomPose!.Value;
        Assert.True(now.DistanceTo(truth.Compose(e)) < 40, $"he is {now.DistanceTo(truth.Compose(e)):F0} mm off");
    }

    [Fact]
    public void Views_saved_while_lost_are_dropped_when_he_is_carried_to_the_charger_without_recognising_anything()
    {
        // Robot session 2026-12-17: lost under furniture across the room, he saved 12 views; carried to the charger,
        // they were declared "joined the room" with no chain to it, and stayed in his map beside the charger, unplaced.
        var room = new SyntheticRoom();
        var elsewhere = new SyntheticRoom(seed: 99); // a part of the room he has never mapped
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0));
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        v.Process(Now, 1, p, 0, room.See(p, 0));
        int known = s.Count;
        Tick(l, 1, p, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        Tick(l, 2, Pose2.Identity);
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);
        var e = Pose2.Identity; int floating = 0;
        for (int i = 0; i < 4; i++)
        {
            e = Drive(l, 2, e, 160);
            if (v.Process(Now, 2, e, 0, elsewhere.See(e, 0)).KeyframeAdded is { } id && l.IsFloating(id)) floating++;
        }
        Assert.True(floating >= 1, "he saved views while lost");
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);
        // Carried to the charger and set on it.
        Tick(l, 2, e, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        _t += 1; l.Tick(new(Now, 3, Pose2.Identity, true, true, false));
        _t += 1.5; l.Tick(new(Now, 3, Pose2.Identity, true, true, false));
        _t += 0.5; l.Tick(new(Now, 3, Pose2.Identity, true, true, false));
        foreach (var ev in l.Snapshot().RecentEvidence) output.WriteLine($"  {ev.Kind} {ev.Accepted}: {ev.Detail}");
        Assert.Equal(RoomLocalization.Localized, l.Snapshot().State);
        Assert.Empty(l.FloatingIds());
        Assert.All(s.All(), k => Assert.True(double.IsFinite(k.SigmaPosMm), $"view {k.Id} is in his map but not tied to the room"));
        Assert.Equal(known, s.Count);
    }

    [Fact]
    public void Views_saved_lost_from_a_bridge_start_are_dropped_when_he_is_carried_to_the_charger()
    {
        // Robot session 2026-12-17, as it happened: the bridge started with him off the charger (room restored, no pose),
        // he explored lost and saved views, was picked up, set down in a new engine origin and then on the charger.
        var room = new SyntheticRoom();
        var elsewhere = new SyntheticRoom(seed: 99);
        var (l0, s0, v0) = Seated();
        var p0 = Drive(l0, 1, RoomLocalizer.Docked, 200);
        v0.Process(Now, 1, p0, 0, room.See(p0, 0));
        var file = l0.Room!;
        int known = s0.Count;

        string dir = Path.Combine(Path.GetTempPath(), "graph-" + Guid.NewGuid().ToString("N"));
        var gp = RoomLocalizer.GraphPathFor(dir, 0x42); var kp = KeyframeStore.PathFor(dir, 0x42);
        l0.SaveGraph(gp); s0.Save(kp);
        var l = new RoomLocalizer(); var s = new KeyframeStore(); var v = new RoomVision(l, s);
        s.Load(kp); l.LoadGraph(gp);
        Directory.Delete(dir, true);
        l.Restore(file);
        var e = new Pose2(500, 300, 1.0);
        l.Tick(new(Now, 1, e, true, false, false));
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);
        int floating = 0;
        for (int i = 0; i < 4; i++)
        {
            e = Drive(l, 1, e, 160);
            if (v.Process(Now, 1, e, 0, elsewhere.See(e, 0)).KeyframeAdded is { } id && l.IsFloating(id)) floating++;
        }
        Assert.True(floating >= 1, "he saved views while lost");
        Tick(l, 1, e, onTreads: false);
        Tick(l, 2, Pose2.Identity, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        Tick(l, 2, Pose2.Identity);
        _t += 1; l.Tick(new(Now, 2, Pose2.Identity, true, true, false));
        _t += 1.5; l.Tick(new(Now, 2, Pose2.Identity, true, true, false));
        _t += 0.5; l.Tick(new(Now, 2, Pose2.Identity, true, true, false));
        foreach (var ev in l.Snapshot().RecentEvidence) output.WriteLine($"  {ev.Kind} {ev.Accepted}: {ev.Detail}");
        foreach (var k in s.All()) output.WriteLine($"  view {k.Id} at {k.RoomPose}, {k.SigmaPosMm:F0} mm");
        Assert.Equal(RoomLocalization.Localized, l.Snapshot().State);
        Assert.All(s.All(), k => Assert.True(double.IsFinite(k.SigmaPosMm), $"view {k.Id} is in his map but not tied to the room"));
        Assert.Equal(known, s.Count);
    }

    [Fact]
    public void The_graph_round_trips_and_an_old_map_loads_with_its_views_tied_to_the_room()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked;
        for (int i = 0; i < 4; i++) { p = Drive(l, 1, p, 150); v.Process(Now, 1, p, 0, room.See(p, 0)); }
        string dir = Path.Combine(Path.GetTempPath(), "graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            var gp = RoomLocalizer.GraphPathFor(dir, 0x42); var kp = KeyframeStore.PathFor(dir, 0x42);
            l.SaveGraph(gp); s.Save(kp);
            var l2 = new RoomLocalizer(); var s2 = new KeyframeStore(); _ = new RoomVision(l2, s2);
            s2.Load(kp); l2.LoadGraph(gp);
            Assert.Equal(l.GraphNodes, l2.GraphNodes); Assert.Equal(l.GraphEdges, l2.GraphEdges);
            // A map saved before the graph existed: each view gets a prior edge to the room.
            var l3 = new RoomLocalizer(); var s3 = new KeyframeStore(); _ = new RoomVision(l3, s3);
            s3.Load(kp); l3.LoadGraph(null);
            Assert.Equal(s3.Count, l3.GraphNodes); Assert.Equal(s3.Count, l3.GraphEdges);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
