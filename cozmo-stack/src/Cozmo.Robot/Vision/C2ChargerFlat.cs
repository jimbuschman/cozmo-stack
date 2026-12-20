namespace Cozmo.Robot.Vision;

// Operator C2 policy 2026-12-08: charger is on the ground plane. Native
// ClampPoseToFlat (0x00877330..0x008774EC) modifies only rotation; this
// extension additionally constrains z from the image-time robot pose.
public sealed partial class BlockWorld
{
    // Multi-view branch consensus for the charger (one charger per world; reset per origin).
    private readonly C2ChargerBranchConsensus _c2ChargerConsensus=new();
    /// <summary>C2:charger-flat: start a fresh branch consensus for a new charger approach.</summary>
    internal void C2ResetChargerConsensus(){lock(_gate)_c2ChargerConsensus.Reset();}
    private (uint Stamp,C2ChargerGroundFit.Result Fit)? _c2LastChargerFit;
    /// <summary>C2:charger-flat: the latest charger fit (both branches) and its image timestamp.</summary>
    internal (uint Stamp,C2ChargerGroundFit.Result Fit)? C2LastChargerFit{get{lock(_gate)return _c2LastChargerFit;}}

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
        VisionPoseData pd,Func<uint,Pose3d?>? nativeComputedPose,CameraModel camera,KnownMarker marker,ObservedMarker observation)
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
        // C2 selects the branch nearer the multi-view consensus yaw (C2ChargerBranchConsensus),
        // falling back to the lower raw planar reprojection RMS on an exact tie.
        // The raw fit is still used for native marker association, not for stored pose.
        var fit=C2ChargerGroundFit.Solve(camera,rootPose,ground.Translation.Z,marker.CornersOnObject(),observation.Corners,
            owner.Engine.Options.C2.ChargerConsensus?_c2ChargerConsensus:null,CurrentOriginId);
        if(fit is null)
        {
            owner.Engine.EmitStackLog($"C2:charger-flat: skipped marker t={stamp}: no finite planar fit");
            return null;
        }
        lock(_gate)_c2LastChargerFit=(stamp,fit);
        owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-flat: t={stamp} nativeZ={rootPose.Translation.Z:F2} rawA=({fit.RawA.X:F2},{fit.RawA.Y:F2},{fit.RawA.Z:F2}) yawA={fit.YawA:F4} rmsA={fit.RmsA:F3} rawB=({fit.RawB.X:F2},{fit.RawB.Y:F2},{fit.RawB.Z:F2}) yawB={fit.YawB:F4} rmsB={fit.RmsB:F3} ground=({fit.Pose.Translation.X:F2},{fit.Pose.Translation.Y:F2},{fit.Pose.Translation.Z:F2}) yaw={fit.Pose.AngleAroundZ:F4} rawMarkerZ={fit.MarkerCentreZ:F3} rms={fit.Rms:F3} choice={fit.Choice} consensusYaw={(fit.ConsensusYaw is {} c?c.ToString("F4",System.Globalization.CultureInfo.InvariantCulture):"none")} n={_c2ChargerConsensus.Count}"));
        return fit.Pose;
    }
}
