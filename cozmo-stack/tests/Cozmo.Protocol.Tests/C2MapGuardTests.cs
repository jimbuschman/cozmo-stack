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
}
