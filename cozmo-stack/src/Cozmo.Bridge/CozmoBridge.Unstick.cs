using System.Text.Json;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // C2 host policy. Only a recent, session/origin-bound drive receipt can
    // admit autonomous recovery; a cliff or pickup is never a recoverable stall.
    private sealed record RecoveryCandidate(EngineRobot Owner,Guid Session,WorldPose Pose,
        DateTimeOffset Time,string Reason,float TravelSign);
    private RecoveryCandidate? recoveryCandidate;
    internal const int UnstickMaxAttempts=2;
    internal const float UnstickLowHeadRadians=-.25f;

    // Caller holds eventGate. Native pose source 0x005180E2..0x00518160;
    // native action results are from Unity ActionResult.cs.
    private void RecordRecoveryCandidate(Intent intent,CommandResult outcome,JsonElement reply,WorldPose? after)
    {
        if(intent.Session!=outcomeSession||!IsNarratedAction(intent.Command))return;
        recoveryCandidate=null;
        if(intent.Command is not ("drive-straight" or "cross-obstacle")||intent.Owner is not {} owner||
            outcome.Admitted!=true||outcome.OwnerRetired==true||intent.InitialPose is not {} before||
            after is null||before.OriginId!=after.OriginId||before.PoseFrameId!=after.PoseFrameId)return;
        if(events.TryPeek(out var oldest)&&oldest.Full.Cursor>intent.Cursor+1)return;
        var during=events.Where(e=>e.Full.Cursor>intent.Cursor).Select(e=>e.Full).ToArray();
        if(during.Any(e=>e.Type is "cliff-detected" or "off-treads-changed" or "robot-stopped"))return;
        string? reason=null;float travelSign=1;
        if(intent.Command=="cross-obstacle")
        {
            var report=Property(reply,"report");
            string? text=TextField(report,"reason");
            // A failed crossing may already have made an initial retreat.
            if(text?.StartsWith("crossing stalled",StringComparison.Ordinal)==true)reason="crossing stalled";
            else if(text?.StartsWith("crossing twisted",StringComparison.Ordinal)==true)reason="crossing twisted";
            if(text?.Contains("interrupted",StringComparison.Ordinal)==true)return;
        }
        else
        {
            double twist=Math.Abs(Math.IEEERemainder(after.HeadingRad-before.HeadingRad,Math.Tau));
            double distance=intent.Args.Number("distanceMm");
            if(distance==0)return;
            travelSign=Math.Sign(distance);
            double projection=((after.XMm-before.XMm)*Math.Cos(before.HeadingRad)+(after.YMm-before.YMm)*Math.Sin(before.HeadingRad))*Math.Sign(distance);
            if(twist>CrossingTwistRadians)reason="drive twisted";
            else if(outcome.EngineResult==(uint)NativeActionResultName.MOTOR_STOPPED_MAKING_PROGRESS||
                outcome.EngineResult==(uint)NativeActionResultName.FAILED_TRAVERSING_PATH||
                outcome.EngineResult==0&&Math.Abs(distance)>=10&&before.RobotTimestamp is uint a&&after.RobotTimestamp is uint b&&unchecked((int)(b-a))>0&&projection<Math.Abs(distance)/2)reason="drive stalled";
        }
        if(reason is null&&during.Any(e=>e.Type=="unexpected-movement"))reason="UnexpectedMovement during drive";
        if(reason is not null)recoveryCandidate=new(owner,intent.Session,after,timeProvider.GetUtcNow(),reason,travelSign);
    }

    internal async Task<PersonSkillReply> Unstick(float? heading,uint? image,int? x,float distance,bool detail,CancellationToken token)
    {
        var engine=Robot.Engine;var images=new List<BridgeCameraImage>();var attempts=new List<object>();
        long cursor=CurrentEventCursor();string? trigger=null;float travelSign=1;
        PersonSkillReply Finish(bool success,string reason)
        {
            engine.EmitStackLog($"{CozmoC2Settings.CrossObstacleName}: unstick {reason}");
            string summary=success?(heading.HasValue||image.HasValue?"Cozmo backed away, inspected, and crossed the obstruction.":"Cozmo backed away and captured a low-head view."):$"Cozmo stopped recovery: {reason}.";
            var meta=JsonSerializer.SerializeToNode(new {status=success?"completed":"interrupted",success,reason,summary,
                trigger,tryLimit=UnstickMaxAttempts,attempts, imageIds=images.Select(i=>i.Metadata.GetProperty("imageId").GetUInt32()).ToArray(),
                images=images.Select(i=>i.Metadata).ToArray()},Json)!.AsObject();
            if(detail&&!disposed)AttachDuring(meta,cursor,true,null);
            return new(JsonSerializer.SerializeToElement(meta,Json),images.ToArray(),!success);
        }
        // Backing out needs no setting and no matching drive failure (2026-12-23: nosed into a corner, he asked to back
        // out, was refused, and drove forward into it again). Only crossing afterwards does.
        bool crossing=heading.HasValue||image.HasValue;
        if(crossing&&!engine.Options.C2.CrossObstacle)
            return Finish(false,"C2:cross-obstacle disabled; unstick without headingRadians or imageId still backs away");
        if(heading.HasValue&&image.HasValue||image.HasValue!=x.HasValue||
            heading is float h&&!float.IsFinite(h)||!float.IsFinite(distance)||distance<=0)
            return Finish(false,"specify at most one heading or imageId and x; distance must be positive");
        using var scope=BeginPersonSkill(token,out var failure);
        if(scope is null)return Finish(false,failure??"robot unavailable");
        var owner=scope.Owner;var origin=owner.CurrentOriginId;
        using(engine.EnterSynchronousOwner())
        {
            if(scope.Block() is {} stop)return Finish(false,stop);
            if(owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true)
                return Finish(false,"pickup protection disabled");
            var pose=ReadWorldPose();
            lock(eventGate)
            {
                var candidate=recoveryCandidate;
                bool sameFrame=candidate is not null&&ReferenceEquals(candidate.Owner,owner)&&candidate.Session==outcomeSession&&
                    timeProvider.GetUtcNow()-candidate.Time<=TimeSpan.FromSeconds(60)&&
                    pose is not null&&pose.OriginId==candidate.Pose.OriginId&&pose.PoseFrameId==candidate.Pose.PoseFrameId;
                if(crossing&&(candidate is null||!ReferenceEquals(candidate.Owner,owner)||candidate.Session!=outcomeSession||
                    timeProvider.GetUtcNow()-candidate.Time>TimeSpan.FromSeconds(60)||
                    pose is null||pose.OriginId!=candidate.Pose.OriginId||pose.PoseFrameId!=candidate.Pose.PoseFrameId||
                    Math.Sqrt(Math.Pow(pose.XMm-candidate.Pose.XMm,2)+Math.Pow(pose.YMm-candidate.Pose.YMm,2))>20||
                    Math.Abs(Math.IEEERemainder(pose.HeadingRad-candidate.Pose.HeadingRad,Math.Tau))>CrossingTwistRadians))
                    return Finish(false,"no recent eligible drive failure at the current pose");
                // The startle after a bump can move him, so only the direction he was driving is taken from it.
                if(sameFrame){trigger=candidate!.Reason;travelSign=candidate.TravelSign;}
                recoveryCandidate=null;
            }
        }
        try
        {
            for(int i=1;i<=UnstickMaxAttempts;i++)
            {
                Task<CommandResult> pending;
                double retreatX,retreatY,retreatYaw; uint retreatFrame,retreatStamp;
                float retreatDistance=-CrossingBackoffMm*(i==1?travelSign:1);
                CommandResult? lift=null;
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} stopped)return Finish(false,stopped);
                    if(owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true)return Finish(false,"pickup protection disabled");
                    if(owner.ActionList.GetCurrentAction() is not null)return Finish(false,"main action queue busy");
                    // Host recovery starts by raising the lift using the native
                    // MoveLiftToHeightAction, 0x0054905E..0x00549140. Do not
                    // manipulate a real or declared load during recovery.
                    if(owner.C2CarryGuardActive||owner.CarryingOwner?.IsCarryingObject==true)
                        return Finish(false,"cannot raise a loaded lift for recovery");
                    pending=FromAction(Robot.Motion.QueueAiLiftHeightAsync(CozmoMotion.MaxLiftHeightMm,scope.Token));
                }
                lift=await pending.ConfigureAwait(false);
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} stopped)return Finish(false,stopped);
                    if(lift is not {Admitted:true,EngineResult:0,OwnerRetired:false})
                        return Finish(false,"lift raise failed");
                    if(owner.ActionList.GetCurrentAction() is not null)return Finish(false,"main action queue busy");
                    if(owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true)
                        return Finish(false,"pickup protection disabled");
                    var pose=owner.GetCheckedMainPose();
                    retreatX=pose.Translation.X;retreatY=pose.Translation.Y;retreatYaw=pose.AngleAroundZ;
                    retreatFrame=owner.C2TurnPoseFrameId;retreatStamp=owner.StoredState?.Timestamp??0;
                    // Native DriveStraight 0x005475D8, 0x005478C0; reverse 40 mm,
                    // speed 30 mm/s host policy. No reaction lock for retreat.
                    pending=FromAction(Robot.Motion.QueueAiDriveStraightAsync(retreatDistance,CrossingSpeedMmps,false,scope.Token));
                }
                var retreat=await pending.ConfigureAwait(false);
                CommandResult? lower=null,cross=null;uint? imageId=null; double? retreatProgress=null,retreatTwist=null;
                void Record(string reason)=>attempts.Add(new {attempt=i,reason,liftEngineResult=lift?.EngineResult,retreatEngineResult=retreat.EngineResult,retreatProgressMm=retreatProgress,retreatTwistRadians=retreatTwist,
                    headEngineResult=lower?.EngineResult,imageId,crossingEngineResult=cross?.EngineResult,
                    crossing=cross?.Report});
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} stopped){Record(stopped);return Finish(false,stopped);}
                    if(retreat is not {Admitted:true,EngineResult:0,OwnerRetired:false}){Record("reverse failed");return Finish(false,"reverse failed");}
                    // Native result remains authoritative for failures, and a
                    // fresh F0 pose can show a stalled/twisted nominal success.
                    var pose=owner.GetCheckedMainPose();
                    if(owner.C2TurnPoseFrameId!=retreatFrame||owner.StoredState is not {} state||unchecked((int)(state.Timestamp-retreatStamp))<=0)
                    {Record("reverse pose unavailable");return Finish(false,"reverse pose unavailable");}
                    retreatProgress=((pose.Translation.X-retreatX)*Math.Cos(retreatYaw)+(pose.Translation.Y-retreatY)*Math.Sin(retreatYaw))*Math.Sign(retreatDistance);
                    retreatTwist=Math.Abs(Math.IEEERemainder(pose.AngleAroundZ-retreatYaw,Math.Tau));
                    if(retreatTwist>CrossingTwistRadians){Record("reverse twisted");return Finish(false,"reverse twisted");}
                    if(retreatProgress<Math.Abs(retreatDistance)/2){Record("reverse stalled");return Finish(false,"reverse stalled");}
                    if(owner.ActionList.GetCurrentAction() is not null){Record("main action queue busy");return Finish(false,"main action queue busy");}
                    // Native head action CheckIfDone 0x005485D8..0x005488B6; the
                    // low angle is a host choice within ctor's -25-degree limit.
                    pending=FromAction(Robot.Motion.QueueAiHeadAngleAsync(UnstickLowHeadRadians,scope.Token));
                }
                lower=await pending.ConfigureAwait(false);
                uint? stamp;CameraFrame? previous;
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} stopped){Record(stopped);return Finish(false,stopped);}
                    if(lower is not {Admitted:true,EngineResult:0,OwnerRetired:false}){Record("head move failed");return Finish(false,"head move failed");}
                    stamp=owner.StoredState?.Timestamp;lock(cameraGate)previous=receivedCamera?.Frame;
                }
                try
                {
                    // M11-004 native WasCameraMoving at 0x00642802; use the
                    // same delivered-still-image path with post-motion timestamp.
                    var frame=await WaitSettledCamera(owner,origin,stamp,previous,scope.Token).ConfigureAwait(false);
                    using(engine.EnterSynchronousOwner())
                    {
                        if(scope.Block() is {} stopped){Record(stopped);return Finish(false,stopped);}
                        var captured=GetCameraImageCore(false,true,out _,frame);
                        images.Add(captured);imageId=captured.Metadata.GetProperty("imageId").GetUInt32();
                    }
                }
                catch(InvalidOperationException e){Record(e.Message);return Finish(false,e.Message);}
                if(!heading.HasValue&&!image.HasValue){Record("retreated and inspected");return Finish(true,"retreated and inspected; no retry direction supplied");}
                // Nested crossing owns its precise lock and all reaction guards;
                // outer scope observes cliff and off-treads during the entire skill.
                using(engine.EnterSynchronousOwner())scope.Crossing=true;
                try{cross=await CrossObstacle(heading,image,x,distance,scope.Token).ConfigureAwait(false);}
                finally{using(engine.EnterSynchronousOwner())scope.Crossing=false;}
                var result=JsonSerializer.SerializeToElement(cross.Report,Json);
                string reason=TextField(result,"reason")??cross.Detail??"crossing failed";
                Record(reason);
                using(engine.EnterSynchronousOwner())
                    if(scope.Block() is {} interrupted)return Finish(false,interrupted);
                if(BoolField(result,"success")==true)return Finish(true,"crossing completed");
                if(!(reason.StartsWith("crossing stalled",StringComparison.Ordinal)||reason.StartsWith("crossing twisted",StringComparison.Ordinal))||
                    reason.Contains("interrupted",StringComparison.Ordinal)||BoolField(result,"backedOff")!=true||i==UnstickMaxAttempts)
                    return Finish(false,i==UnstickMaxAttempts?"two-attempt limit reached: "+reason:reason);
            }
            return Finish(false,"two-attempt limit reached");
        }
        catch(OperationCanceledException) when(scope.Token.IsCancellationRequested)
        {using(engine.EnterSynchronousOwner())return Finish(false,scope.Block()??"cancelled");}
    }
}
