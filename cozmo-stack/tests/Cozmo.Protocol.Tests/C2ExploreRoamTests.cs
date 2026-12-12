using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

// C2:explore-roam: Vector's BehaviorExploring sampling (behaviorExploring.cpp, robotPointSamplerHelper.cpp,
// exploring.json); like Vector, no straight-line check to the goal. Expected values are Vector's constants, not read from the code.
[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ExploreRoamTests
{
    private static CozmoBridge.RoamWorld OpenWorld(Vec2 robot, CozmoBridge.Pose2? charger=null, CozmoBridge.RoamCliff[]? cliffs=null,
        Func<Vec2[],Func<MemoryMapContentType,bool>,bool>? touches=null) =>
        new(robot, charger, cliffs ?? [], touches ?? ((_, _) => false));

    [Fact]
    public void CliffRuleRejectsALineCrossingNearTheCliffAndAcceptsOneThatMissesIt()
    {
        // A cliff 200 mm ahead on +x, its edge running along y (normal along +x).
        var cliff = new CozmoBridge.RoamCliff(new(200, 0), new(1, 0));
        var rng = new Random(1);
        Assert.False(CozmoBridge.RoamCliffAccepts(new(0, 0), new(400, 0), [cliff], rng));   // crosses 0 mm from it: < 100 mm
        Assert.False(CozmoBridge.RoamCliffAccepts(new(0, 50), new(400, 50), [cliff], rng)); // crosses 50 mm from it
        Assert.True(CozmoBridge.RoamCliffAccepts(new(0, 0), new(150, 0), [cliff], rng));    // stops short: no crossing
        Assert.True(CozmoBridge.RoamCliffAccepts(new(0, 700), new(400, 700), [cliff], rng)); // crosses 700 mm away: beyond 600 mm, p = 0
    }

    [Fact]
    public void GoalsStayWithinHalfAMetreAndComeInSixHeadingsPerPosition()
    {
        var goals = CozmoBridge.SampleRoamGoals(OpenWorld(new(100, 100)), new Random(7), out _);
        Assert.Equal(2 * 6, goals.Count);
        Assert.All(goals, g => Assert.InRange(Math.Sqrt(Math.Pow(g.X - 100, 2) + Math.Pow(g.Y - 100, 2)), 0, 500.01));
        Assert.Equal(2, goals.Select(g => (g.X, g.Y)).Distinct().Count());
    }

    [Fact]
    public void AKnownChargerKeepsGoalsInFrontOfItsLip()
    {
        // Charger at the origin facing +x into its marker: "in view" means x < 0 in its frame.
        var goals = CozmoBridge.SampleRoamGoals(OpenWorld(new(-200, 0), new CozmoBridge.Pose2(0, 0, 0)), new Random(3), out _);
        Assert.NotEmpty(goals);
        Assert.All(goals, g => Assert.True(g.X < 0, $"goal at x={g.X} is behind the charger"));
    }

    [Fact]
    public void FarFromTheChargerGoalsAreDrawnBackWithinTwoMetres()
    {
        var goals = CozmoBridge.SampleRoamGoals(OpenWorld(new(-1900, 0), new CozmoBridge.Pose2(0, 0, 0)), new Random(5), out _);
        Assert.NotEmpty(goals);
        Assert.All(goals, g => Assert.InRange(Math.Sqrt(g.X * g.X + g.Y * g.Y), 68.88, 2000.01));
    }

    [Fact]
    public void AFootprintOnASeenEdgeRejectsEveryGoal()
    {
        var rejected = new Dictionary<string, int>();
        Assert.Empty(CozmoBridge.SampleRoamGoals(OpenWorld(new(0, 0),
            touches: (_, types) => types(MemoryMapContentType.InterestingEdge)), new Random(2), out int tried, rejected));
        Assert.Equal(50, tried);
        Assert.Equal(50, rejected["footprintBlocked"]);
    }

    [Fact]
    public void ASeenEdgeRingKeepsGoalsInside()
    {
        // A square of seen-edge cells 300 mm out on every side: nothing beyond it is reachable.
        var ring = new List<Vec2[]>();
        for (int k = -300; k < 300; k += 20)
        {
            ring.Add(Rect(k, 300)); ring.Add(Rect(k, -300)); ring.Add(Rect(300, k)); ring.Add(Rect(-300, k));
        }
        var reach = CozmoBridge.RoamReachable(new(0, 0), ring);
        Assert.True(reach(new(150, 100)));
        Assert.False(reach(new(450, 0)));
        Assert.True(CozmoBridge.RoamReachable(new(0, 0), [])(new(450, 0)));
        var rejected = new Dictionary<string, int>();
        var goals = CozmoBridge.SampleRoamGoals(new(new(0, 0), null, [], (_, _) => false, reach), new Random(4), out _, rejected);
        Assert.NotEmpty(goals);
        Assert.All(goals, g => Assert.True(Math.Abs(g.X) < 300 && Math.Abs(g.Y) < 300, $"goal ({g.X},{g.Y}) is past the edge"));
        Assert.True(rejected.GetValueOrDefault("beyondSeenEdge") > 0);
        static Vec2[] Rect(double x, double y) => [new(x, y), new(x + 20, y), new(x + 20, y + 20), new(x, y + 20)];
    }

    [Fact]
    public void NoGoalLiesStraightThroughABumpBox()
    {
        // a bump box 100 mm ahead (+x) at 0 heading, sampled into cells as the map guard reads it
        var bumps = CozmoBridge.CollisionObstacleCells(100, 0, 0).ToList();
        bool BumpInTheWay(Vec2 p) => CozmoBridge.MapGuardFirstHit(bumps, 0, 0, Math.Atan2(p.Y, p.X), (float)p.Length) is not null;
        Assert.True(BumpInTheWay(new(300, 0)));
        Assert.False(BumpInTheWay(new(-300, 0)));
        Assert.False(BumpInTheWay(new(60, 0))); // short of it
        var rejected = new Dictionary<string, int>();
        var goals = CozmoBridge.SampleRoamGoals(new(new(0, 0), null, [], (_, _) => false, null, BumpInTheWay), new Random(4), out _, rejected);
        Assert.NotEmpty(goals);
        Assert.All(goals, g => Assert.False(BumpInTheWay(new(g.X, g.Y)), $"goal ({g.X},{g.Y}) is behind the bump"));
    }

    [Fact]
    public async Task ExploreDrivesOneMultiGoalPoseAction()
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
                C2=CozmoC2Settings.Baseline with {ExploreRoam=true}});
        f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var pending=BridgeCommandTests.Invoke(bridge,"explore",JsonSerializer.Serialize(new{maxSeconds=2}));
        DriveToPoseAction? drive=null;int goalCount=0;
        for(int i=0;i<400&&!pending.IsCompleted;i++)
        {
            f.Motors();
            if(drive is null&&f.Robot.ActionList.GetCurrentAction() is DriveToPoseAction current){drive=current;goalCount=current.Goals?.Count??0;}
            await Task.Delay(5);
        }
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("confirmed",result.GetProperty("status").GetString());
        Assert.Equal(CozmoC2Settings.ExploreRoamName,result.GetProperty("report").GetProperty("mode").GetString());
        Assert.NotNull(drive);
        Assert.Equal(0,goalCount%6);
        Assert.InRange(goalCount,6,12);
    }
}
