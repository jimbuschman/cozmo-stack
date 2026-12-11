using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

// mark-obstacle (C2:map-guard): the engine maps unmarked things only when he bumps them, so a box he can plainly see
// in his pictures stays off his map until he hits it (mind simulator 2026-12-11: most of his remaining bumps were boxes
// the mind had described as "filling my view"). He points at where the thing meets the floor in a returned picture;
// the floor point comes from the same projection as ground-distance, and the obstacle goes in through the engine's own
// bump path, BlockWorld::AddCollisionObstacle 0x00624A16 (a CollisionObstacle, 20 x 54.2 mm, GetSizeByType
// 0x005026EC), standing just beyond that point and facing him. From then on the map guard, the turn check and the
// path planner treat it like a bump. Our own design: the engine has no counterpart for marking what the camera saw.
public sealed partial class CozmoBridge
{
    /// <summary>How far past the floor point the obstacle's centre goes: half its 20 mm depth.</summary>
    internal const float MarkObstacleDepthMm = 10f;

    /// <summary>The CollisionObstacle pose for a floor point seen from (robotX, robotY): centred half its depth past
    /// the point, its depth along his line of sight.</summary>
    internal static (double X, double Y, double Heading) MarkedObstaclePose(double robotX, double robotY, double pointX, double pointY)
    {
        double heading = Math.Atan2(pointY - robotY, pointX - robotX);
        return (pointX + MarkObstacleDepthMm * Math.Cos(heading), pointY + MarkObstacleDepthMm * Math.Sin(heading), heading);
    }

    private Task<CommandResult> MarkObstacle(uint id, int x, int y, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Robot.Engine.Options.C2.MapGuard) return Task.FromResult(Refused($"{CozmoC2Settings.MapGuardName} disabled"));
        using var ownerGate = Robot.Engine.EnterSynchronousOwner();
        if (Robot.Engine.Robot is not { Lifetime.Destroying: false } owner || Robot.Engine.ConnectionState != 2)
            return Task.FromResult(CommandResult.NotReady());
        var (estimate, failure) = ResolveGroundPixel(owner, id, x, y);
        if (estimate is null) return Task.FromResult(Refused(failure ?? "floor projection failed"));
        using var poses = Robot.LocalizationWorld.EnterPoseMutation();
        if (ReadWorldPose() is not { } here) return Task.FromResult(CommandResult.NotReady());
        var (cx, cy, heading) = MarkedObstaclePose(here.XMm, here.YMm, estimate.Projection.Point.X, estimate.Projection.Point.Y);
        using var pose = new Pose3d(Mat3.AboutZ((float)heading), new Vec3((float)cx, (float)cy, 0));
        var added = Robot.LocalizationWorld.AddCollisionObstacle(pose);
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: marked an obstacle I can see at ({cx:F0}, {cy:F0}), " +
                                  $"{estimate.DistanceMm:F0} mm away (image {id} pixel {x},{y})");
        return Task.FromResult(CommandResult.Confirmed(new
        {
            objectId = added.ObjectId, xMm = cx, yMm = cy, estimate.DistanceMm, estimate.BearingRad,
            onePixelUncertaintyMm = estimate.Projection.OnePixelUncertaintyMm,
            note = "on my map now like a bump: forward drives, turns and paths keep clear of it",
        }));
    }
}
