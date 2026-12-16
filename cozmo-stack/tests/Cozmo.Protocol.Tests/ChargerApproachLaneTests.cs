using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

// Robot session 2026-12-14: a bump obstacle in front of the charger blocked every DOCKING pre-action pose.
public class ChargerApproachLaneTests
{
    static Pose3d At(Pose3d? parent, double x, double y, double yawRad = 0) =>
        new(new Rotation3d(Math.Cos(yawRad / 2), 0, 0, Math.Sin(yawRad / 2)), new Vec3(x, y, 0), parent: parent);

    [Fact]
    public void ABumpInFrontOfTheRampIsInTheLane()
    {
        var root = new Pose3d();
        var charger = At(root, 100, 50, Math.PI / 2); // facing +y in the world
        Assert.True(CozmoMotion.InApproachLane(charger, At(root, 100 - 20, 50 - 150))); // 15 cm in front, 2 cm off the line
        Assert.True(CozmoMotion.InApproachLane(charger, At(root, 100, 50)));             // on the charger
    }

    [Fact]
    public void BumpsBesideBehindOrFarOutStay()
    {
        var root = new Pose3d();
        var charger = At(root, 0, 0);
        Assert.False(CozmoMotion.InApproachLane(charger, At(root, -150, 150)));  // beside the lane
        Assert.False(CozmoMotion.InApproachLane(charger, At(root, -450, 0)));    // far out on the axis
        Assert.False(CozmoMotion.InApproachLane(charger, At(root, 120, 0)));     // behind the charger
    }
}
