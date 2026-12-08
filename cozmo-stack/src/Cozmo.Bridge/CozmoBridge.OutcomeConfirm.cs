using System.Text.Json;
using System.Text.Json.Nodes;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Host evidence policy, not a new native action or a new pose estimate.
    internal const int OutcomeConfirmationWindowMs = 2000;
    private sealed record ConfirmationTarget(EngineRobot Owner, uint Origin, uint? ObjectId, uint Started);
    internal sealed record Confirmation(string How, uint? Timestamp, uint? Frame, int? LastSeenAgeMs, int WindowMs=OutcomeConfirmationWindowMs);

    internal static bool ConfirmationCommand(string command) => command is
        "pickup" or "put-down" or "stack" or "roll" or "flip" or "wheelie" or "go-to-object" or "turn-to-object" or "turn-to-cube" or "search-for-face";

    internal static Confirmation LiftConfirmation(bool carried, bool unique, uint now, uint completedAt, uint frame, uint timestamp,
        FaceRect? region, IReadOnlyList<ObservedMarker>? markers, IReadOnlyList<MarkerType> codes)
    {
        int age=unchecked((int)(now-timestamp));
        if(carried && unique && unchecked((int)(timestamp-completedAt))>0 && age is >=0 and <=OutcomeConfirmationWindowMs &&
            region is {} lift && markers?.Any(m=>m.Timestamp==timestamp&&codes.Contains(m.Code)&&MarkerInLift(m,lift))==true)
            return new("lift-camera marker seen while carried",timestamp,frame,age);
        return new("engine result only",null,null,null);
    }

    internal static bool PlacementMatches(Pose3d expected,Pose3d observed,Vec3 distance,double angle,uint completedAt,uint seen,uint now)
        => unchecked((int)(seen-completedAt))>0 && unchecked((int)(now-seen)) is >=0 and <=OutcomeConfirmationWindowMs &&
            observed.IsSameAs(expected,distance,angle,out _);

    private ConfirmationTarget? CaptureConfirmationTarget(string command, BridgeArguments args)
    {
        if (!Robot.Engine.Options.C2.OutcomeConfirm ||
            !ConfirmationCommand(command))
            return null;
        using var lease = Robot.Engine.EnterSynchronousOwner();
        if (Robot.Engine.Robot is not { StoredState: {} state } owner) return null;
        uint? id = command switch
        {
            "put-down" or "stack" => owner.CarryingOwner?.CarriedObjectId,
            "search-for-face" => null,
            _ => args.UInt("objectId")
        };
        return new(owner, owner.CurrentOriginId, id, state.Timestamp);
    }

    private Confirmation FaceConfirmation(EngineRobot owner,int faceId,uint started)
    {
        // Current-origin native FaceWorld query 0x004F59EE..0x004F5A6E.
        var face=Robot.Vision.Faces.GetNativeFace(owner,faceId);
        if (owner.StoredState is {} state && face is {HeadPose.Node:not null} &&
            unchecked((int)(face.LastObservedTimestamp-started))>=0 &&
            unchecked((int)(state.Timestamp-face.LastObservedTimestamp)) is >=0 and <=OutcomeConfirmationWindowMs)
            return new($"object seen within {OutcomeConfirmationWindowMs} ms at the reported pose",
                face.LastObservedTimestamp,null,unchecked((int)(state.Timestamp-face.LastObservedTimestamp)));
        return new("engine result only",null,null,null);
    }

    private async Task AttachConfirmation(string command, ConfirmationTarget target, CommandResult result, JsonObject response, CancellationToken token)
    {
        var evidence = new Confirmation("engine result only", null, null, null);
        var engine = Robot.Engine;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        bool pickup = command == "pickup";
        bool placement = command is "put-down" or "stack";
        Pose3d? placedPose = null;
        uint completedAt;
        using (engine.EnterSynchronousOwner())
        {
            completedAt=target.Owner.StoredState?.Timestamp??target.Started;
            using var mutation = Robot.LocalizationWorld.EnterPoseMutation();
            // The release writes a Dirty robot-relative target (0x00633458).
            // Snapshot the expected placement before waiting for a new observation.
            if (placement && result.EngineResult==0 && ReferenceEquals(engine.Robot,target.Owner) &&
                target.ObjectId is uint id && target.Owner.CarryingOwner?.IsCarryingObjectId(id)==false &&
                Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is {PoseState:PoseState.Dirty} placed &&
                placed.OriginId==target.Origin)
                placedPose=placed.NativePose.GetWithRespectToRoot();
        }
        using var placementSnapshot=placedPose;
        do
        {
            using (engine.EnterSynchronousOwner())
            {
                if (!ReferenceEquals(engine.Robot,target.Owner) || target.Owner.Lifetime.Destroying ||
                    target.Owner.CurrentOriginId != target.Origin || target.Owner.StoredState is not {} state) break;
                using var mutation = Robot.LocalizationWorld.EnterPoseMutation();
                if (command=="search-for-face" && response["report"] is JsonObject faceReport && faceReport["faceId"]?.GetValue<int>() is int faceId)
                    evidence=FaceConfirmation(target.Owner,faceId,target.Started);
                if (target.ObjectId is uint id && Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is {} obj &&
                    obj.OriginId == target.Origin)
                {
                    // Native located observation timestamp 0x00621146; confirmer getter 0x00507824.
                    uint? stamp = Robot.LocalizationWorld.EntryFor(id)?.LastVisuallyMatchedTime;
                    int? age = stamp is uint seen && seen != 0 ? unchecked((int)(state.Timestamp-seen)) : null;
                    evidence = evidence with {LastSeenAgeMs=age is >= 0 ? age : null};
                    if (pickup && result.EngineResult == 0 && target.Owner.CarryingOwner?.CarriedObjectId == id)
                    {
                        // Same-frame marker reports: native RobotProcessedImage 0x006549A2..0x00654A1C.
                        // The native carried-object filter 0x00620D20..0x00620DE6 means a located pose is not proof of hold.
                        // Custom inspection retains the exact marker frame or the fresh F0
                        // corroborating that pickup's native DA load result.
                        if(response["report"] is JsonObject pickupReport && pickupReport["inspection"] is JsonObject inspection &&
                            inspection["loadConfirmed"]?.GetValue<bool>()==true &&
                            inspection["confirmedTimestamp"]?.GetValue<uint>() is uint customStamp &&
                            inspection["confirmationHow"]?.GetValue<string>() is string customHow &&
                            (customHow=="lift-camera marker seen while carried" || customHow==FirmwareLiftConfirmation &&
                                customPickupLoad is {} cached && cached.Owner.TryGetTarget(out var cachedOwner) && ReferenceEquals(cachedOwner,target.Owner) &&
                                target.Owner.CarryingOwner?.CarryIdentity is {} identity && obj.CustomDefinition is {Unique:true} definition &&
                                CustomLoadConfirmed(cached.Evidence,id,target.Origin,identity,state,customStamp,definition.CarryLiftMm)) &&
                            unchecked((int)(customStamp-target.Started))>0 &&
                            unchecked((int)(state.Timestamp-customStamp)) is >=0 and <=OutcomeConfirmationWindowMs)
                        {
                            evidence=new(customHow,customStamp,inspection["confirmedFrame"]?.GetValue<uint>(),unchecked((int)(state.Timestamp-customStamp)));
                            break;
                        }
                        ProcessedCameraCapture[] commits;
                        lock (cameraGate) commits = cameraCommits.Values.ToArray();
                        foreach (var commit in commits.OrderByDescending(c=>c.Frame.Timestamp))
                        {
                            uint time=commit.Frame.Timestamp;
                            int frameAge=unchecked((int)(state.Timestamp-time));
                            if (!ReferenceEquals(commit.Owner,target.Owner) || unchecked((int)(time-completedAt))<=0 ||
                                frameAge<0 || frameAge>OutcomeConfirmationWindowMs || obj.CustomDefinition is {Unique:false}) continue;
                            var (visible,region)=Robot.Vision.GetLiftImageCoverage(target.Owner,time);
                            if (LiftConfirmation(true,obj.CustomDefinition?.Unique!=false,state.Timestamp,completedAt,commit.Frame.ImageId,time,
                                visible==true?region:null,commit.Markers,obj.Markers.Select(k=>k.Code).ToArray()) is {How:not "engine result only"} match)
                            {
                                evidence=match;
                                break;
                            }
                        }
                    }
                    else if (placement && placedPose!=null && stamp is uint placedSeen &&
                        unchecked((int)(placedSeen-completedAt))>0 && age is >=0 and <=OutcomeConfirmationWindowMs &&
                        obj.PoseState==PoseState.Known && stamp==obj.LastObservedTimestamp &&
                        target.Owner.CarryingOwner?.IsCarryingObjectId(id)==false)
                    {
                        using var observed=obj.NativePose.GetWithRespectToRoot();
                        // Native pose-match tolerances used by ObjectPoseConfirmer (0x005069FC).
                        if (PlacementMatches(placedPose,observed,obj.CustomDefinition?.MatchTolerance??BlockWorld.ObjectMatchToleranceMm(obj.Type),
                                obj.CustomDefinition is null?BlockWorld.ObjectMatchAngleRad:Math.PI,completedAt,placedSeen,state.Timestamp))
                            evidence=new("marker re-seen at the target after place",stamp,null,age);
                    }
                    else if (command is not ("put-down" or "stack" or "pickup") && obj.PoseState==PoseState.Known &&
                        age is >=0 and <=OutcomeConfirmationWindowMs && stamp==obj.LastObservedTimestamp)
                    {
                        evidence = new($"object seen within {OutcomeConfirmationWindowMs} ms at the reported pose",stamp,null,age);
                    }
                }
            }
            if ((!pickup && placedPose==null) || evidence.How!="engine result only" || result.EngineResult!=0 || deadline.ElapsedMilliseconds>=OutcomeConfirmationWindowMs) break;
            try { await Task.Delay(50,token).ConfigureAwait(false); } catch(OperationCanceledException) { break; }
        } while (!token.IsCancellationRequested);
        SetConfirmation(command,response,evidence);
    }

    private static void SetConfirmation(string command,JsonObject response,Confirmation evidence)
    {
        response["confirmed"]=JsonSerializer.SerializeToNode(evidence,Json);
        if (command=="pickup") response["held"]=evidence.How is "lift-camera marker seen while carried" or FirmwareLiftConfirmation?"confirmed":"unconfirmed";
    }
}
