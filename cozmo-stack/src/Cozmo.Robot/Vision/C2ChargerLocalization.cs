using Cozmo.Protocol;

namespace Cozmo.Robot.Vision;

// Host C2 policy inspired by Vector (authority 6); no Vector code copied.
// The native Cozmo Charger::CanBeUsedForLocalization 0x004EA66E remains false.
// Only this same-origin endpoint may opt into Robot::LocalizeToObject 0x005154B0.
public sealed record ChargerLocalizationReport(uint ObjectId, uint OriginId, uint TimestampMs,
    double CorrectionMm, double CorrectionDegrees);

public sealed partial class BlockWorld
{
    // Vector's half extents, using Cozmo's shipped dimensions at
    // 0x004E9B9A / 0x004E9BAC / 0x004E9BB0: 48 x 40 x 15.5 mm.
    internal static Vec3 C2ChargerMatchTolerance => ChargerGeometry.Size * .5;

    private bool C2CanLocalizeChargerPair(ObservableObject? observed, ObservableObject existing)
    {
        var owner=NativeSnapshotOwner?.Invoke();
        if(owner is null || owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner) ||
            !owner.Engine.Options.C2.ChargerLocalize || !OnTreadsNow() ||
            observed is not {Type:ObjectType.Charger_Basic} ||
            existing.Type!=ObjectType.Charger_Basic || existing.PoseState!=PoseState.Known ||
            existing.OriginId!=owner.CurrentOriginId || observed.OriginId!=owner.CurrentOriginId)
            return false;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        // Both roots checked independently; never enter native cross-origin 0x00515854.
        if(!PoseTreeNode.HasSameRoot(existing.NativePose.Node,origin.Node) ||
            !PoseTreeNode.HasSameRoot(observed.NativePose.Node,origin.Node))return false;
        // Same-pose test in the current origin; native Cozmo object confirmation angle
        // (0x005063B8, 45 degrees) remains the angular bound for this C2 policy.
        using var a=new Pose3d();using var b=new Pose3d();
        return Pose3d.GetWithRespectTo(existing.NativePose,origin,a) &&
            Pose3d.GetWithRespectTo(observed.NativePose,origin,b) &&
            a.IsSameAs(b,C2ChargerMatchTolerance,ObjectMatchAngleRad,out _);
    }

    private bool C2ChargerFrameStable(EngineRobot owner,uint stamp,bool cameraMovingAtFrame,Func<uint,bool>? nativeCameraMovingAt)
    {
        if(!owner.Engine.Options.C2.ChargerLocalize || owner.C2HeadingCalibrating || owner.C2HeadingTurnActive || !OnTreadsNow() ||
            owner.Lifetime.Destroying || !ReferenceEquals(NativeSnapshotOwner?.Invoke(),owner) ||
            !ReferenceEquals(owner.Engine.Robot,owner) ||
            (LocalizedToObjectId is not null && !RobotMovedSinceLocalized) || cameraMovingAtFrame)return false;
        // Native MovementComponent fields +0xA/+0xC at 0x0050CE92..0x0050CEB0.
        // Fail closed without a current movement producer or timestamped camera history.
        if(MovementBytes?.Invoke() is not { } motion || motion.HeadNotInPosition || motion.WheelsMoving ||
            nativeCameraMovingAt is null)return false;
        return !nativeCameraMovingAt(stamp);
    }

    // A first known current-origin sighting establishes an anchor, but sends
    // no correction. The next movement permits the next matching observation
    // to invoke native LocalizeToObject. SetLocalizedTo 0x0051238C.
    private void C2EstablishChargerAnchor(EngineRobot owner,ObservableObject located,
        bool cameraMovingAtFrame,Func<uint,bool>? nativeCameraMovingAt)
    {
        if(located.Type!=ObjectType.Charger_Basic || located.PoseState!=PoseState.Known ||
            located.OriginId!=owner.CurrentOriginId ||
            !C2ChargerFrameStable(owner,located.LastObservedTimestamp,cameraMovingAtFrame,nativeCameraMovingAt) ||
            !NativeSetLocalizedToRouteUsable(located))return;
        SetLocalizedToCore(located,true);
    }

    internal bool C2LocalizeChargerFrame(EngineRobot owner,IReadOnlyList<ObservableObject> instances,
        bool cameraMovingAtFrame,Func<uint,bool>? nativeCameraMovingAt,CameraModel? camera=null)
    {
        using var mutation=EnterPoseMutation();
        var observed=instances.FirstOrDefault(o=>o.Type==ObjectType.Charger_Basic);
        if(observed is null || !C2ChargerFrameStable(owner,observed.LastObservedTimestamp,cameraMovingAtFrame,nativeCameraMovingAt))return false;
        var existing=FindLocatedMatchingObjects(new BlockWorldFilter{AllowedTypes={ObjectType.Charger_Basic}})
            .FirstOrDefault(o=>o.OriginId==owner.CurrentOriginId && o.PoseState==PoseState.Known);
        if(existing is null || !C2CanLocalizeChargerPair(observed,existing) || !NativeSetLocalizedToRouteUsable(existing))
            return false;
        if(owner.Engine.Options.C2.ChargerFlat)
        {
            // A contact-derived/non-marker anchor may still be tilted or on
            // a different plane. Let the normal confirmer store the new flat
            // observation first; never overwrite it with that old anchor.
            using var anchorRoot=existing.NativePose.GetWithRespectToRoot();
            using var observedRoot=observed.NativePose.GetWithRespectToRoot();
            var up=anchorRoot.Quaternion.Rotate(new Vec3(0,0,1));
            if(Math.Abs(up.X)>1e-6 || Math.Abs(up.Y)>1e-6 || up.Z<=0 ||
                Math.Abs(anchorRoot.Translation.Z-observedRoot.Translation.Z)>1e-4)return false;
        }
        HistRobotState? hist=null;uint key=0;
        uint stamp=observed.LastObservedTimestamp;
        using var poseGate=LogCallbackDeferral.EnterGated(owner.PoseTreeGate);
        if(!owner.C2CanWritePose(stamp) || owner.PoseHistory.GetComputedNative(stamp,ref hist,true,ref key)!=0 || hist is null)return false;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        if(!PoseTreeNode.HasSameRoot(hist.Pose.Node,origin.Node))return false;
        using var old=new Pose3d(hist.Pose);
        old.SetParent(origin); // native S4 0x005156C2
        var before=owner.GetCheckedMainPose().Transform;
        if(LocalizeToObject(observed,existing,c2Charger:true)!=0)return false;
        if(owner.Lifetime.Destroying || !ReferenceEquals(NativeSnapshotOwner?.Invoke(),owner) ||
            owner.CurrentOriginId!=existing.OriginId)return false;
        // Native S12 0x005159B6 overwrote the historical pose. Reposition every
        // observation from that frame relative to the corrected historical robot,
        // before confirmation, reports, memory, or map mutation consume its pose.
        var corrected=hist.Pose.Transform;
        // The outer marker camera's actual historical parent is a copy of
        // the keyed result. Keep it coherent with the corrected frame for the
        // remaining occlusion/visibility processing, not the live MAIN node.
        if(camera?.Pose.HasParent==true)
        {
            Pose3d parent=null!;
            if(camera.Pose.TryGetParent(ref parent))
            {
                using(parent)
                    if(!ReferenceEquals(parent.Node,owner.MainPose.Node) &&
                        PoseTreeNode.HasSameRoot(parent.Node,origin.Node) &&
                        parent.Transform.Equals(old.Transform))
                        parent.Assign(hist.Pose);
            }
        }
        foreach(var instance in instances)
        {
            if(instance.LastObservedTimestamp!=stamp || instance.OriginId!=owner.CurrentOriginId)continue;
            using var flat=new Pose3d();
            if(!Pose3d.GetWithRespectTo(instance.NativePose,origin,flat))continue;
            var transformed=corrected.Compose(old.Transform.Inverse().Compose(flat.Transform));
            using var result=new Pose3d(transformed, "C2ChargerLocalizedObservation",origin);
            instance.Pose=result;
        }
        // The matched charger is a fixed anchor, not a fresh estimate to
        // overwrite it. Keep the exact known pose even if the native height
        // blend at 0x0051570A leaves a small z residual in the observation.
        observed.Pose=existing.NativePose;
        var after=owner.GetCheckedMainPose().Transform;
        var delta=after.Translation-before.Translation;
        double distance=Math.Sqrt(delta.X*delta.X+delta.Y*delta.Y+delta.Z*delta.Z);
        double degrees=Math.IEEERemainder(after.Rotation.AngleAroundZ-before.Rotation.AngleAroundZ,Math.Tau)*180/Math.PI;
        owner.RecordC2ChargerLocalization(new(existing.ObjectId,owner.CurrentOriginId,stamp,distance,degrees));
        owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-localize: id={existing.ObjectId} origin={owner.CurrentOriginId} t={stamp} correctionMm={distance:F2} correctionDeg={degrees:F2} sightingDistanceMm={observed.FromDistance:F2} headDeg={hist.State.HeadAngle*180/Math.PI:F2}"));
        // Same native AddVisionOnlyStateToHistory / MarkVisionPoseUpdated tail
        // (0x00515774, 0x00515A88), next Robot::Update 0x00513CC6 sends
        // AbsoluteLocalizationUpdate 0x45 via 0x00514710 -> 0x00512734.
        return true;
    }
}
