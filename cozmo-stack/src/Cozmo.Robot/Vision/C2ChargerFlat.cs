namespace Cozmo.Robot.Vision;

// Operator C2 policy 2026-12-08: charger is on the ground plane. Native
// ClampPoseToFlat (0x00877330..0x008774EC) modifies only rotation; this
// extension additionally constrains z from the image-time robot pose.
public sealed partial class BlockWorld
{
    internal static Pose3d? C2FlatChargerPose(Pose3d pose,double groundZ)
    {
        // The charger's marker faces outward along object -X (0x004E9B6C..0x004E9C90).
        // Project that normal into the root XY plane, reversing it for object +X.
        // Even for large tilt this gives the horizontal approach axis, not Euler roll/pitch coupling.
        var normal=pose.Quaternion.Rotate(new Vec3(-1,0,0));
        double horizontal=normal.X*normal.X+normal.Y*normal.Y;
        if(!double.IsFinite(horizontal)||horizontal<=1e-12||!double.IsFinite(groundZ))return null;
        var yaw=Math.Atan2(-normal.Y,-normal.X);
        var t=pose.Translation;
        var flat=new Pose3d(Rotation3d.FromAngleAxis(new Radians((float)yaw).Value,new Vec3(0,0,1)),new Vec3(t.X,t.Y,groundZ),pose.Name){Id=pose.Id};
        flat.KeepInputFrameContextOf(pose);
        Pose3d parent=null!;
        if(pose.HasParent&&pose.TryGetParent(ref parent))using(parent)flat.SetParent(parent);
        return flat;
    }

    private Pose3d? C2FlattenObservedCharger(EngineRobot owner,Pose3d rootPose,uint stamp,
        VisionPoseData pd,Func<uint,Pose3d?>? nativeComputedPose)
    {
        var historic=nativeComputedPose is not null ? nativeComputedPose(stamp) : pd.Timestamp==stamp ? pd.RobotPose : null;
        // The actual native marker handler has already validated the current root
        // and inserted the keyed image-time history (0x00654D76..0x00654DF4).
        // Do not substitute the live robot or a mismatched historical origin.
        if(historic is null || historic.Node is null || owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner) ||
            (nativeComputedPose is not null && !PoseTreeNode.HasSameRoot(historic.Node,rootPose.Node)))
        {
            owner.Engine.EmitStackLog($"C2:charger-flat: skipped marker t={stamp}: historical ground pose unavailable");
            return null;
        }
        using var ground=historic.GetWithRespectToRoot();
        var flat=C2FlatChargerPose(rootPose,ground.Translation.Z);
        if(flat is null)owner.Engine.EmitStackLog($"C2:charger-flat: skipped marker t={stamp}: undefined planar marker normal/ground");
        else owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-flat: t={stamp} z={rootPose.Translation.Z:F2}->{flat.Translation.Z:F2} yaw={flat.AngleAroundZ:F4}"));
        return flat;
    }
}
