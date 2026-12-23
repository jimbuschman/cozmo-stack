using Cozmo.Room;
using Cozmo.Room.Map;
using Xunit;

namespace Cozmo.Protocol.Tests;

public class RoomGridTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Free floor x 0..2000, y -500..500; a wall at x=1000 with a 200 mm gap at y 200..400.</summary>
    private static OccupancyGrid Room()
    {
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++) g.ObserveCells(OccupancyGrid.CellsInBox(0, -500, 2000, 500), Evidence.SeenFree, T0);
        for (int k = 0; k < 4; k++)
        {
            g.ObserveCells(OccupancyGrid.CellsInBox(990, -500, 1010, 180), Evidence.SeenObstacle, T0);
            g.ObserveCells(OccupancyGrid.CellsInBox(990, 420, 1010, 500), Evidence.SeenObstacle, T0);
        }
        return g;
    }

    [Fact]
    public void Evidence_sets_cell_states()
    {
        var g = new OccupancyGrid();
        Assert.Equal(CellState.Unknown, g.State(0, 0, T0));
        g.Observe(10, 10, Evidence.Contact, T0);
        Assert.Equal(CellState.Occupied, g.State(0, 0, T0));
        g.Observe(50, 10, Evidence.Cliff, T0);
        Assert.Equal(CellState.Drop, g.State(2, 0, T0));
        for (int k = 0; k < 3; k++) g.Observe(90, 10, Evidence.SeenFree, T0);
        Assert.Equal(CellState.Free, g.State(4, 0, T0));
        g.Observe(90, 10, Evidence.DroveOver, T0);
        Assert.Equal(CellState.Free, g.State(4, 0, T0));
    }

    [Fact]
    public void Repeated_engine_map_reads_converge_instead_of_piling_up()
    {
        var g = new OccupancyGrid();
        for (int k = 0; k < 200; k++) g.Observe(10, 10, Evidence.SeenObstacle, T0);
        Assert.InRange(g.Value(0, 0, T0), 1.9f, 2.01f);
        // so a few clear views can still change it
        for (int k = 0; k < 10; k++) g.Observe(10, 10, Evidence.SeenFree, T0);
        Assert.NotEqual(CellState.Occupied, g.State(0, 0, T0));
    }

    [Fact]
    public void Movable_things_fade_fast_static_things_slowly()
    {
        var g = new OccupancyGrid();
        // A shoe: occupied, then free, then occupied again (it moved).
        for (int k = 0; k < 6; k++) g.Observe(10, 10, Evidence.SeenObstacle, T0);
        for (int k = 0; k < 10; k++) g.Observe(10, 10, Evidence.SeenFree, T0);
        for (int k = 0; k < 10; k++) g.Observe(10, 10, Evidence.SeenObstacle, T0);
        // A wall: seen many times, never flips.
        for (int k = 0; k < 30; k++) g.Observe(500, 10, Evidence.SeenObstacle, T0);
        var later = T0.AddHours(1);
        Assert.Equal(CellState.Unknown, g.State(0, 0, later));
        Assert.Equal(CellState.Occupied, g.State(25, 0, later));
        Assert.True(g.IsStatic(25, 0));
        Assert.Equal(CellState.Occupied, g.State(25, 0, T0.AddDays(2)));
    }

    [Fact]
    public void Plans_through_the_gap_in_short_legs()
    {
        var g = Room().Snapshot(T0);
        var path = RoomPlanner.Plan(g, new Pose2(200, 0, 0), (1800, 0), 0, UnknownPolicy.Avoid);
        Assert.NotNull(path);
        Assert.All(path!.Legs, l => Assert.True(l.X >= 0 && l.X <= 2000));
        var prev = new Pose2(200, 0, 0);
        foreach (var l in path.Legs)
        {
            Assert.True(prev.DistanceTo(l) <= RoomPlanner.MaxLegMm + 1);
            // crossing x=1000 only through the gap
            if ((prev.X - 1000) * (l.X - 1000) < 0)
            {
                double y = prev.Y + (l.Y - prev.Y) * (1000 - prev.X) / (l.X - prev.X);
                Assert.InRange(y, 200, 420);
            }
            prev = l;
        }
        Assert.Equal(1800, path.Legs[^1].X, 1);
        Assert.Equal(0, path.Legs[^1].Theta, 3);
        Assert.Equal(0, path.UnknownCells);
    }

    [Fact]
    public void After_a_bump_marks_an_obstacle_at_his_nose_he_can_still_back_away_from_it()
    {
        // Robot trials 2026-12-17: a bump under furniture put an obstacle just in front of him; inflation then blocked
        // every cell around his own and go-home failed "no way there on his map" after 0 mm.
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++) g.ObserveCells(OccupancyGrid.CellsInBox(-1200, -400, 200, 400), Evidence.SeenFree, T0);
        for (int k = 0; k < 30; k++) g.ObserveCells(OccupancyGrid.CellsInBox(30, -60, 50, 60), Evidence.SeenObstacle, T0);
        var snap = g.Snapshot(T0);
        var path = RoomPlanner.Plan(snap, new Pose2(0, 0, 0), (-800, 0), policy: UnknownPolicy.Avoid);
        Assert.NotNull(path);
        Assert.True(path!.Legs[^1].X < -790);
        // It still never drives into the obstacle itself.
        Assert.Null(RoomPlanner.Plan(snap, new Pose2(0, 0, 0), (40, 0), policy: UnknownPolicy.Avoid));
    }

    [Fact]
    public void No_path_when_walled_in_and_unknown_is_avoided()
    {
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++) g.ObserveCells(OccupancyGrid.CellsInBox(0, -300, 800, 300), Evidence.SeenFree, T0);
        Assert.Null(RoomPlanner.Plan(g.Snapshot(T0), new Pose2(100, 0, 0), (1500, 0), policy: UnknownPolicy.Avoid));
        var costly = RoomPlanner.Plan(g.Snapshot(T0), new Pose2(100, 0, 0), (1500, 0), policy: UnknownPolicy.AllowCostly);
        Assert.NotNull(costly);
        Assert.True(costly!.UnknownCells > 0);
    }

    [Fact]
    public void Goal_inside_an_obstacle_is_refused()
    {
        Assert.Null(RoomPlanner.Plan(Room().Snapshot(T0), new Pose2(200, 0, 0), (1000, 0)));
    }

    [Fact]
    public void Frontier_view_pose_is_reachable_and_faces_the_unknown()
    {
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++) g.ObserveCells(OccupancyGrid.CellsInBox(0, -400, 1000, 400), Evidence.SeenFree, T0);
        // walls on three sides; +X side open to unknown
        for (int k = 0; k < 4; k++)
        {
            g.ObserveCells(OccupancyGrid.CellsInBox(-40, -420, 0, 420), Evidence.SeenObstacle, T0);
            g.ObserveCells(OccupancyGrid.CellsInBox(0, -440, 1000, -400), Evidence.SeenObstacle, T0);
            g.ObserveCells(OccupancyGrid.CellsInBox(0, 400, 1000, 440), Evidence.SeenObstacle, T0);
        }
        var f = RoomPlanner.Frontiers(g.Snapshot(T0), new Pose2(200, 0, 0), new Pose2(0, 0, 0));
        Assert.NotEmpty(f);
        var best = f[0];
        Assert.False(best.Stale);
        Assert.InRange(best.Centroid.X, 950, 1010);
        Assert.True(best.ViewPose.X < 1000 && best.ViewPose.X > 700);
        Assert.InRange(best.ViewPose.Theta, -0.5, 0.5); // facing +X, into the unknown
    }

    [Fact]
    public void Open_floor_farther_off_comes_before_a_near_gap_between_boxes()
    {
        // Robot runs 2026-12-23: he explored the gaps round his dock while the open room lay in front of him.
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++)
        {
            g.ObserveCells(OccupancyGrid.CellsInBox(-1000, -400, 0, 400), Evidence.SeenFree, T0);   // the room
            g.ObserveCells(OccupancyGrid.CellsInBox(0, -80, 200, 80), Evidence.SeenFree, T0);       // the gap
            g.ObserveCells(OccupancyGrid.CellsInBox(0, 80, 200, 120), Evidence.SeenObstacle, T0);
            g.ObserveCells(OccupancyGrid.CellsInBox(0, -120, 200, -80), Evidence.SeenObstacle, T0);
        }
        var f = RoomPlanner.Frontiers(g.Snapshot(T0), new Pose2(-60, 0, 0), new Pose2(0, 0, 0));
        Assert.True(f[0].Centroid.X < -100, $"{f[0]}");
    }

    [Fact]
    public void Spots_he_could_not_reach_are_remembered_for_two_days()
    {
        string dir = Path.Combine(Path.GetTempPath(), "spots-" + Guid.NewGuid().ToString("N"));
        try
        {
            string p = UnreachableSpots.PathFor(OccupancyGrid.PathFor(dir, 1));
            Assert.NotEqual(OccupancyGrid.PathFor(dir, 1), p);
            var a = new UnreachableSpots(); a.Add(-70, 250, T0); a.Add(-72, 251, T0); a.Save(p);
            var b = new UnreachableSpots(); b.Load(p);
            Assert.Single(b.At(T0.AddHours(20)));
            Assert.Empty(b.At(T0.AddDays(3)));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_bump_stays_in_his_way_even_when_the_room_map_moves_under_him()
    {
        // Robot run 2026-12-23: he met the cat bed, unsure of his place, and planned straight back into it.
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++) g.ObserveCells(OccupancyGrid.CellsInBox(-1000, -600, 1000, 600), Evidence.SeenFree, T0);
        var map = g.Snapshot(T0);
        var bumps = new RecentBumps();
        bumps.Add(1, new Pose2(100, 0, 0), new[] { (55.0, -27.5), (55.0, 0.0), (55.0, 27.5) }, T0);
        // By his wheels he has backed off 100 mm; the map has since put him 200 mm to the left and turned him a quarter turn.
        var seen = bumps.Over(map, new Pose2(0, 200, Math.PI / 2), new Pose2(0, 0, 0), 1, T0.AddMinutes(1));
        var (i, j) = OccupancyGrid.Index(0, 355);
        Assert.Equal(CellState.Occupied, seen[i, j]);
        Assert.Equal(CellState.Free, map[i, j]);
        var plan = RoomPlanner.Plan(seen, new Pose2(0, 200, Math.PI / 2), (0, 520));
        Assert.NotNull(plan);
        Assert.Same(map, bumps.Over(map, new Pose2(0, 0, 0), new Pose2(0, 0, 0), 2, T0));                 // picked up since
        Assert.Same(map, bumps.Over(map, new Pose2(0, 0, 0), new Pose2(0, 0, 0), 1, T0.AddMinutes(11)));  // long ago
    }

    [Fact]
    public void Grid_round_trips_to_disk()
    {
        var g = Room();
        string dir = Path.Combine(Path.GetTempPath(), "grid-" + Guid.NewGuid().ToString("N"));
        try
        {
            var p = OccupancyGrid.PathFor(dir, 1); g.Save(p);
            var h = new OccupancyGrid(); h.Load(p);
            Assert.Equal(g.Count, h.Count);
            Assert.Equal(g.Value(50, 5, T0), h.Value(50, 5, T0));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_blob_of_known_floor_gives_a_frontier_on_each_side_not_one_in_the_middle()
    {
        // Robot session 2026-12-15: the whole outline joined into one cluster centred where he stood.
        var g = new OccupancyGrid();
        for (int k = 0; k < 4; k++) g.ObserveCells(OccupancyGrid.CellsInBox(-400, -400, 400, 400), Evidence.SeenFree, T0);
        var f = RoomPlanner.Frontiers(g.Snapshot(T0), new Pose2(0, 0, 0), new Pose2(0, 0, 0));
        Assert.True(f.Count >= 4, $"{f.Count} frontiers");
        Assert.All(f, x => Assert.True(Math.Max(Math.Abs(x.Centroid.X), Math.Abs(x.Centroid.Y)) > 300, $"{x.Centroid}"));
    }
}
