using Cozmo.Room;
using Cozmo.Room.Graph;
using Xunit;

namespace Cozmo.Protocol.Tests;

public class PoseGraphTests
{
    private const double Deg = Math.PI / 180;

    // A square drive of 4 x 1 m legs with 90 degree left turns, starting at the anchor; odometry over-reads each turn by 3 deg.
    private static (PoseGraph G, Pose2[] Truth) Square(double turnErrDeg = 3)
    {
        var g = new PoseGraph();
        var truth = new Pose2[5];
        var est = Pose2.Identity; var real = Pose2.Identity;
        truth[0] = real;
        var stepTrue = new Pose2(1000, 0, 90 * Deg);
        var stepOdo = new Pose2(1000, 0, (90 + turnErrDeg) * Deg);
        int prev = PoseGraph.Anchor;
        for (int i = 1; i <= 4; i++)
        {
            real = real.Compose(stepTrue); est = est.Compose(stepOdo);
            truth[i] = real;
            g.AddNode(i, est);
            g.AddEdge(new GraphEdge(prev, i, stepOdo, 20, 2 * Deg, "odometry"));
            prev = i;
        }
        return (g, truth);
    }

    [Fact]
    public void Odometry_alone_drifts_and_a_loop_closure_pulls_the_whole_path_back()
    {
        var (g, truth) = Square();
        double before = g[4].DistanceTo(truth[4]);
        Assert.True(before > 100, $"drift {before:F0} mm");
        // He recognises the start: node 4 seen from the anchor is exactly where he began.
        g.AddEdge(new GraphEdge(PoseGraph.Anchor, 4, Pose2.Identity, 10, 1 * Deg, "match"));
        g.Optimize();
        Assert.True(g[4].DistanceTo(truth[4]) < 20, $"end {g[4].DistanceTo(truth[4]):F0} mm");
        // The middle of the path is corrected too, not only the end.
        Assert.True(g[2].DistanceTo(truth[2]) < before / 2, $"middle {g[2].DistanceTo(truth[2]):F0} mm vs drift {before:F0}");
        Assert.Equal(Pose2.Identity, g[PoseGraph.Anchor]);
    }

    [Fact]
    public void A_wrong_match_is_outvoted_by_the_rest_of_the_map()
    {
        var (g, truth) = Square(turnErrDeg: 0);
        g.AddEdge(new GraphEdge(PoseGraph.Anchor, 4, Pose2.Identity, 10, 1 * Deg, "match"));
        g.AddEdge(new GraphEdge(PoseGraph.Anchor, 2, Pose2.Identity, 10, 1 * Deg, "match")); // node 2 is really 1.4 m away
        g.AddEdge(new GraphEdge(1, 3, truth[1].Inverse().Compose(truth[3]), 10, 1 * Deg, "match"));
        var dropped = g.OptimizeRejecting();
        var only = Assert.Single(dropped);
        Assert.Equal(2, only.To);
        Assert.True(g[2].DistanceTo(truth[2]) < 30, $"node 2 off by {g[2].DistanceTo(truth[2]):F0} mm");
    }

    [Fact]
    public void A_floating_segment_keeps_its_shape_and_joins_the_room_when_he_recognises_a_place()
    {
        var g = new PoseGraph();
        g.AddNode(1, new Pose2(500, 0, 0));
        g.AddEdge(new GraphEdge(PoseGraph.Anchor, 1, new Pose2(500, 0, 0), 15, 2 * Deg, "charger"));
        // Picked up and put down somewhere: a new segment, in a guessed frame far from the truth.
        g.AddNode(10, new Pose2(0, 0, 0));
        g.AddNode(11, new Pose2(300, 0, 0));
        g.AddEdge(new GraphEdge(10, 11, new Pose2(300, 0, 0), 10, 1 * Deg, "odometry"));
        Assert.False(g.Anchored(11));
        g.Optimize();
        Assert.Equal(300, g[10].DistanceTo(g[11]), 1);
        // Node 11 matches node 1's view: he is 200 mm ahead of it, turned around.
        g.AddEdge(new GraphEdge(1, 11, new Pose2(200, 0, Math.PI), 15, 2 * Deg, "match"));
        Assert.True(g.Anchored(10));
        g.Optimize();
        Assert.True(g[11].DistanceTo(new Pose2(700, 0, 0)) < 5, $"{g[11]}");
        Assert.True(g[10].DistanceTo(new Pose2(1000, 0, 0)) < 5, $"{g[10]}");
    }

    [Fact]
    public void Uncertainty_grows_along_a_chain_and_shrinks_at_a_closure()
    {
        var (g, _) = Square(turnErrDeg: 0);
        var u = g.Uncertainty();
        Assert.True(u[1].SigmaPosMm < u[2].SigmaPosMm && u[2].SigmaPosMm < u[4].SigmaPosMm);
        Assert.True(u[4].SigmaYawRad > u[1].SigmaYawRad);
        g.AddEdge(new GraphEdge(PoseGraph.Anchor, 4, Pose2.Identity, 10, 1 * Deg, "match"));
        u = g.Uncertainty();
        Assert.True(u[4].SigmaPosMm <= 10.01, $"{u[4].SigmaPosMm}");
        Assert.True(u[3].SigmaPosMm < u[2].SigmaPosMm + 50);
    }

    [Fact]
    public void Floating_nodes_have_no_room_uncertainty()
    {
        var g = new PoseGraph();
        g.AddNode(5, new Pose2(1, 2, 0));
        g.AddNode(6, new Pose2(2, 2, 0));
        g.AddEdge(new GraphEdge(5, 6, new Pose2(1, 0, 0), 5, Deg, "odometry"));
        Assert.False(g.Uncertainty().ContainsKey(5));
    }

    [Fact]
    public void Three_hundred_views_optimize_quickly()
    {
        var g = new PoseGraph();
        var rng = new Random(7);
        var est = Pose2.Identity; int prev = PoseGraph.Anchor;
        for (int i = 1; i <= 300; i++)
        {
            var step = new Pose2(150, 0, (i % 10 == 0 ? 60 : 3) * Deg);
            var noisy = new Pose2(step.X + rng.NextDouble() * 6 - 3, rng.NextDouble() * 4 - 2, step.Theta + (rng.NextDouble() - 0.5) * Deg);
            est = est.Compose(noisy);
            g.AddNode(i, est);
            g.AddEdge(new GraphEdge(prev, i, noisy, 5, 0.5 * Deg, "odometry"));
            if (i % 25 == 0) g.AddEdge(new GraphEdge(Math.Max(1, i - 100), i, g.Relative(Math.Max(1, i - 100), i), 15, 2 * Deg, "match"));
            prev = i;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        g.Optimize();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Matching_the_same_view_again_from_the_same_spot_replaces_the_edge()
    {
        var g = new PoseGraph();
        g.AddNode(1, new Pose2(100, 0, 0)); g.AddNode(2, new Pose2(200, 0, 0));
        for (int i = 0; i < 50; i++) g.AddOrReplaceEdge(new GraphEdge(1, 2, new Pose2(100 + i * 0.1, 0, 0), 10, Deg, "match"));
        g.AddOrReplaceEdge(new GraphEdge(1, 2, new Pose2(100, 0, 0), 10, Deg, "heading"));
        Assert.Equal(2, g.Edges.Count);
        Assert.Equal(104.9, g.Edges[0].Z.X, 6);
    }
}
