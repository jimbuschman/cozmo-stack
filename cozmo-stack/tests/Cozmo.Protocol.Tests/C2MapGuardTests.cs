using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

// C2:map-guard (operator 2026-12-10: "it keeps running into the same spot"): a straight drive toward an image point
// checks the corridor ahead on the memory map and stops short of obstacles and drops it already knows.
public sealed class C2MapGuardTests
{
    private static MemoryMapCell Cell(MemoryMapContentType t, float x, float y, float side = 20) => new(t, new SourceQuadBounds(x, y, side));

    [Fact]
    public void ABumpAheadIsFoundAtItsNearEdge()
    {
        var hit = CozmoBridge.MapGuardFirstHit([Cell(MemoryMapContentType.ObstacleObservable, 120, 0)], 0, 0, 0, 200);
        Assert.NotNull(hit);
        Assert.Equal(110, hit!.Value.AheadMm, 1);
        Assert.Equal(MemoryMapContentType.ObstacleObservable, hit.Value.Type);
    }

    [Fact]
    public void OffToTheSideBehindBeyondOrCameraEdgesDoNotBlock()
    {
        Assert.Null(CozmoBridge.MapGuardFirstHit([Cell(MemoryMapContentType.ObstacleObservable, 120, 80)], 0, 0, 0, 200));
        Assert.Null(CozmoBridge.MapGuardFirstHit([Cell(MemoryMapContentType.ObstacleObservable, -120, 0)], 0, 0, 0, 200));
        Assert.Null(CozmoBridge.MapGuardFirstHit([Cell(MemoryMapContentType.ObstacleObservable, 400, 0)], 0, 0, 0, 200));
        Assert.Null(CozmoBridge.MapGuardFirstHit([Cell(MemoryMapContentType.InterestingEdge, 120, 0)], 0, 0, 0, 200));
        Assert.Null(CozmoBridge.MapGuardFirstHit([Cell(MemoryMapContentType.ClearOfObstacle, 120, 0)], 0, 0, 0, 200));
    }

    [Fact]
    public void TheCorridorFollowsHisHeadingAndTheNearestHitWins()
    {
        // facing +y (90 deg): a cliff at (0,150) is ahead, an obstacle at (150,0) is to his right
        var cells = new[] { Cell(MemoryMapContentType.ObstacleObservable, 150, 0), Cell(MemoryMapContentType.Cliff, 0, 150),
            Cell(MemoryMapContentType.ObstacleProx, 0, 90) };
        var hit = CozmoBridge.MapGuardFirstHit(cells, 0, 0, Math.PI / 2, 200);
        Assert.Equal(MemoryMapContentType.ObstacleProx, hit!.Value.Type);
        Assert.Equal(80, hit.Value.AheadMm, 1);
    }

    [Fact]
    public void OnInMcpDefaultsOffInBaseline()
    {
        Assert.Contains(CozmoC2Settings.MapGuardName, CozmoC2Settings.McpStartup.ActiveExtensions);
        Assert.DoesNotContain(CozmoC2Settings.MapGuardName, CozmoC2Settings.Baseline.ActiveExtensions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DriveStraightIntoAKnownBumpIsRefusedWithTheReason(bool guarded)
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions
            { ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "", C2 = CozmoC2Settings.Baseline with { MapGuard = guarded } });
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        var map = f.M.World.Maps.Current!;
        map.InsertObject([new(35, -40), new(75, -40), new(75, 40), new(35, 40)],
            new SourceMapData(MemoryMapContentType.ObstacleObservable, 100, 100));
        var pending = BridgeCommandTests.Invoke(bridge, "drive-straight", """{"distanceMm":150,"speedMmps":50,"shouldPlayAnimation":false}""");
        if (guarded)
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("my map has an obstacle", result.GetRawText());
            Assert.Null(f.Robot.ActionList.GetCurrentAction());
        }
        else
        {
            f.Rig.Tick();
            Assert.NotNull(f.Robot.ActionList.GetCurrentAction()); // stock drives regardless
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoToPoseWontTurnTowardItsGoalIntoHisMap(bool guarded)
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions
            { ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "", C2 = CozmoC2Settings.Baseline with { MapGuard = guarded } });
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        // things just beside him on both sides: a quarter turn either way round swings his back into one
        var map = f.M.World.Maps.Current!;
        map.InsertObject([new(-5, 45), new(5, 45), new(5, 55), new(-5, 55)], new SourceMapData(MemoryMapContentType.ObstacleObservable, 100, 100));
        map.InsertObject([new(-5, -55), new(5, -55), new(5, -45), new(-5, -45)], new SourceMapData(MemoryMapContentType.ObstacleObservable, 100, 100));
        var pending = BridgeCommandTests.Invoke(bridge, "go-to-pose", """{"xMm":0,"yMm":300,"angleRadians":1.57}""");
        if (guarded)
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("I can't turn toward that spot", result.GetProperty("detail").GetString()!);
            Assert.Null(f.Robot.ActionList.GetCurrentAction());
        }
        else
        {
            f.Rig.Tick();
            Assert.NotNull(f.Robot.ActionList.GetCurrentAction()); // stock goes regardless
        }
    }

    [Fact]
    public async Task BackingIntoAKnownBumpBehindIsRefused()
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions
            { ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "", C2 = CozmoC2Settings.Baseline with { MapGuard = true } });
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        f.M.World.Maps.Current!.InsertObject([new(-110, -40), new(-70, -40), new(-70, 40), new(-110, 40)],
            new SourceMapData(MemoryMapContentType.ObstacleObservable, 100, 100));
        var result = await BridgeCommandTests.Invoke(bridge, "drive-straight", """{"distanceMm":-150,"speedMmps":50,"shouldPlayAnimation":false}""")
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("mm behind; not backing into it", result.GetRawText());
        Assert.Null(f.Robot.ActionList.GetCurrentAction());
    }

    [Fact]
    public void AnObstacleInHisTurningSweepIsSeenOnlyWhenClose()
    {
        Assert.True(CozmoBridge.SweepBlocked([Cell(MemoryMapContentType.ObstacleObservable, -70, 0)], 0, 0));
        Assert.False(CozmoBridge.SweepBlocked([Cell(MemoryMapContentType.ObstacleObservable, -100, 0)], 0, 0));
        Assert.False(CozmoBridge.SweepBlocked([Cell(MemoryMapContentType.ClearOfObstacle, -20, 0)], 0, 0));
    }

    [Fact]
    public void TheThingHeDrivesToIsNotInHisWay()
    {
        var cube = Cell(MemoryMapContentType.ObstacleObservable, 150, 0);
        Assert.NotNull(CozmoBridge.MapGuardFirstHit([cube], 0, 0, 0, 200));
        Assert.Null(CozmoBridge.MapGuardFirstHit([cube], 0, 0, 0, 200, target: (150, 0)));
        var other = Cell(MemoryMapContentType.ObstacleObservable, 60, 0);
        Assert.Equal(50, CozmoBridge.MapGuardFirstHit([cube, other], 0, 0, 0, 200, target: (150, 0))!.Value.AheadMm, 1);
    }

    [Fact]
    public void ABumpBehindHisRightCornerIsMissedByTurningTheLongWay()
    {
        // 64 mm out at -137 degrees: a quarter turn left swings his right back corner into it; the long way round doesn't
        double a = -137 * Math.PI / 180;
        var bump = Cell(MemoryMapContentType.ObstacleUnrecognized, (float)(64 * Math.Cos(a)), (float)(64 * Math.Sin(a)), 6);
        Assert.False(CozmoBridge.FootprintTouches(bump, 0, 0, 0, 0));
        Assert.True(CozmoBridge.TurnSweepHits([bump], 0, 0, 0, 1.5));
        Assert.False(CozmoBridge.TurnSweepHits([bump], 0, 0, 0, 1.5 - 2 * Math.PI));
    }

    [Fact]
    public void ACellHeIsAlreadyTouchingDoesNotStopATurnButOneNearbyDoes()
    {
        var under = Cell(MemoryMapContentType.ObstacleObservable, 20, 0, 10);
        Assert.True(CozmoBridge.FootprintTouches(under, 0, 0, 0, 0));
        Assert.False(CozmoBridge.TurnSweepHits([under], 0, 0, 0, Math.PI));
        var side = Cell(MemoryMapContentType.ObstacleUnrecognized, 0, 40, 6);
        Assert.True(CozmoBridge.TurnSweepHits([side], 0, 0, 0, Math.PI / 2) || CozmoBridge.TurnSweepHits([side], 0, 0, 0, -Math.PI / 2));
        var clear = Cell(MemoryMapContentType.ClearOfObstacle, 0, 40, 6);
        Assert.False(CozmoBridge.TurnSweepHits([clear], 0, 0, 0, Math.PI));
    }

    [Fact]
    public void ATurnThatBumpedHereIsNotMadeTheSameWayAgain()
    {
        var bumps = new[] { new CozmoBridge.TurnBump(3, 100, 100, 0.5, +1) };
        Assert.True(CozmoBridge.TurnBumpedHere(bumps, 3, 110, 95, 0.6, 0.8));
        Assert.False(CozmoBridge.TurnBumpedHere(bumps, 3, 110, 95, 0.6, -0.8));   // the other way round
        Assert.False(CozmoBridge.TurnBumpedHere(bumps, 3, 160, 100, 0.5, 0.8));   // he has moved 60 mm
        Assert.False(CozmoBridge.TurnBumpedHere(bumps, 3, 100, 100, 1.2, 0.8));   // facing elsewhere
        Assert.False(CozmoBridge.TurnBumpedHere(bumps, 4, 100, 100, 0.5, 0.8));   // another map
    }

    [Fact]
    public void AMarkedObstacleStandsJustBeyondTheFloorPointFacingHim()
    {
        var (x, y, heading) = CozmoBridge.MarkedObstaclePose(0, 0, 0, 300);
        Assert.Equal(0, x, 3);
        Assert.Equal(310, y, 3);
        Assert.Equal(Math.PI / 2, heading, 6);
    }

    [Fact]
    public void ABumpsCollisionBoxBlocksTheCorridorAtItsNearFace()
    {
        // a front bump's box (ObstacleInRobotFrame: 47.1 mm ahead, 20 deep, 54.2 wide) from a robot at the origin
        var cells=CozmoBridge.CollisionObstacleCells(47.1,0,0).ToList();
        var hit=CozmoBridge.MapGuardFirstHit(cells,0,0,0,200);
        Assert.NotNull(hit);
        Assert.Equal(37.1,hit!.Value.AheadMm,0);
        Assert.Null(CozmoBridge.MapGuardFirstHit(cells,0,0,Math.PI,200)); // behind him: not in a forward corridor
    }

    [Fact]
    public void SomethingJustInsideTheMarginDoesNotStopEveryTurn()
    {
        // a small cell 4 mm past his front face, on his centre line: a small turn doesn't swing his body into it,
        // a half turn swings his back across it
        var cells=new[]{new MemoryMapCell(MemoryMapContentType.ObstacleUnrecognized,new SourceQuadBounds(
            (float)(Cozmo.Robot.Manipulation.LatticeEnvironment.RobotFrontMm+5),0,2))};
        Assert.False(CozmoBridge.TurnSweepHits(cells,0,0,0,0.3));
        Assert.False(CozmoBridge.TurnSweepHits(cells,0,0,0,-0.3));
        Assert.True(CozmoBridge.TurnSweepHits(cells,0,0,0,Math.PI));
    }

    [Fact]
    public void HeEasesAsFarAsHisMapAllowsWhenSixtyMillimetresIsNotFree()
    {
        Assert.Equal(CozmoBridge.TurnClearMm,CozmoBridge.EaseNudge(80,0));
        Assert.Equal(-CozmoBridge.TurnClearMm,CozmoBridge.EaseNudge(5,70));
        Assert.Equal(26f,CozmoBridge.EaseNudge(26,3));
        Assert.Equal(-20f,CozmoBridge.EaseNudge(14,20));
        Assert.Equal(0f,CozmoBridge.EaseNudge(8,5));
    }

    [Fact]
    public void TheTurnLimitsSayHowFarEachWayIsClear()
    {
        // blocked from 40 degrees left onward; clear the whole half turn right
        Assert.Equal((35,180),CozmoBridge.TurnLimits(d=>d>=40*Math.PI/180-1e-9));
        Assert.Equal((0,0),CozmoBridge.TurnLimits(_=>true));
    }
}
