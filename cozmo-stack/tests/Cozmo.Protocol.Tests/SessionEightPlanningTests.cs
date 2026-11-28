using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class SessionEightPlanningTests
{
    [Fact]
    public void DockAreaExemptionLeavesCliffsAndExteriorVisualEdgesHard()
    {
        using var fixture = new Fixture();
        var world = fixture.M.World;
        var obb = Path.GetFullPath(Path.Combine(PickupPyramidNativeExecutionTests.Resources(), "..", ".."));
        var environment = new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        Vec2[] polygon = [new(-20, -20), new(20, -20), new(20, 20), new(-20, 20)];
        bool Blocked(MemoryMapContentType type, Vec2? dock)
        {
            var hazard = new MappedHazard(default, type, null, polygon, polygon, 0);
            world.Maps.Current!.ReadC2Hazards = () =>
                C2RoomMap.KeepDockAreaHazard(type, polygon, dock) ? [hazard] : [];
            Assert.True(environment.ImportBlockWorldObstaclesWithCarrying(world,
                () => LatticeCarryingState.FromRaw(null), false));
            return environment.IsInCollision(0, 0, 0);
        }

        Assert.True(Blocked(MemoryMapContentType.InterestingEdge, null));
        Assert.False(Blocked(MemoryMapContentType.InterestingEdge, new Vec2(0, 0)));
        Assert.True(Blocked(MemoryMapContentType.Cliff, new Vec2(0, 0)));
        Assert.True(Blocked(MemoryMapContentType.InterestingEdge, new Vec2(240, 0)));
    }
}
