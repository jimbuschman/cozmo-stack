using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Host C2 policy, not engine constants. No named crossing action in the native symbol table.
    internal const float CrossingCapMm=80, CrossingSpeedMmps=30, CrossingBackoffMm=40;
    internal const double CrossingTwistRadians=Math.PI/12;

    private async Task<CommandResult> CrossObstacle(float? heading,uint? image,int? x,float requested,CancellationToken token)
    {
        var engine=Robot.Engine;
        float distance=Math.Min(requested,CrossingCapMm);
        double? change=null,progressMm=null;
        CommandResult? turn=null,drive=null,backoff=null;
        CommandResult Finish(CommandResult basis,bool success,string reason)
        {
            engine.EmitStackLog($"{CozmoC2Settings.CrossObstacleName}: {reason}");
            return basis with { Status=success?"completed":basis.Admitted==false?"not-admitted":"interrupted",
                Detail=success?"Cozmo completed the short crossing.":$"Cozmo stopped crossing: {reason}.",
                Report=new {success,reason,headingChangeRadians=change,progressMm,requestedDistanceMm=requested,
                    commandedDistanceMm=distance,speedMmps=CrossingSpeedMmps,twistLimitRadians=CrossingTwistRadians,
                    reverseDistanceMm=backoff is null?(float?)null:CrossingBackoffMm,
                    turnEngineResult=turn?.EngineResult,driveEngineResult=drive?.EngineResult,
                    backoffEngineResult=backoff?.EngineResult,backedOff=backoff is {EngineResult:0,Admitted:true,OwnerRetired:false}}};
        }
        if(!engine.Options.C2.CrossObstacle)return Finish(Refused("C2:cross-obstacle disabled"),false,"C2:cross-obstacle disabled");
        if(!float.IsFinite(requested)||requested<=0||heading is float h&&!float.IsFinite(h)||heading.HasValue==image.HasValue||image.HasValue!=x.HasValue)
            return Finish(Refused("Specify heading or imageId and x"),false,"specify heading or imageId and x, and positive distance");
        using var scope=BeginPersonSkill(token,out var failure);
        if(scope is null)return Finish(Refused(failure??"robot not ready"),false,failure??"robot not ready");
        var owner=scope.Owner;
        Task<CommandResult> turning;
        double startYaw;
        double startX,startY;
        // Engine G2E TurnInPlace 0x0052AE74..0x0052AEBA; pixel aim 0x0051879C.
        using(engine.EnterSynchronousOwner())
        {
            if(scope.Block() is {} stop)return Finish(Refused(stop),false,stop);
            turning=image is uint id?TurnToPixel(id,x!.Value,null,scope.Token):
                FromAction(Robot.Motion.QueueAiTurnInPlaceAsync(heading!.Value,TurnInPlaceAction.DefaultMaxSpeed,
                    TurnInPlaceAction.DefaultAccel,absolute:true,cancellationToken:scope.Token));
        }
        turn=await turning.ConfigureAwait(false);
        string lockId=CozmoC2Settings.CrossObstacleName+":"+Guid.NewGuid().ToString("N");
        BehaviorManager? manager=null;
        bool locked=false;
        void ReleaseLock()
        {
            using(engine.EnterSynchronousOwner())
            {
                scope.Crossing=false;
                if(!locked)return;
                locked=false;
                if(!owner.Lifetime.Destroying&&ReferenceEquals(owner,engine.Robot))manager!.RemoveDisableReactionsLock(lockId);
                engine.EmitStackLog($"{CozmoC2Settings.CrossObstacleName}: crossing drive ended; local lock released");
            }
        }
        try
        {
            Task<CommandResult> pending;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} stop)return Finish(turn,false,stop);
                if(turn.EngineResult!=0||turn.Admitted!=true||turn.OwnerRetired==true)return Finish(turn,false,"native turn failed");
                if(owner.ActionList.GetCurrentAction() is not null)return Finish(Refused("main action queue busy"),false,"main action queue busy");
                manager=owner.BehaviorManagerOwner;
                if(manager is null||!manager.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp))
                    return Finish(Refused("pickup protection disabled"),false,"pickup protection disabled");
                var pose=owner.GetCheckedMainPose();startYaw=pose.AngleAroundZ;startX=pose.Translation.X;startY=pose.Translation.Y;
                // Native manager 0x005A27E8; scope lock covers only UnexpectedMovement.
                var flags=new bool[BehaviorManager.TriggerCount];flags[(int)ReactionTrigger.UnexpectedMovement]=true;
                scope.Crossing=true;locked=true;manager.DisableReactionsWithLock(lockId,flags);
                engine.EmitStackLog($"{CozmoC2Settings.CrossObstacleName}: crossing drive started; only UnexpectedMovement locked");
                // 0x00529EF6..0x00529F1A, 0x005475D8 Init/0x005478C0 CheckIfDone.
                pending=FromAction(Robot.Motion.QueueAiDriveStraightAsync(distance,CrossingSpeedMmps,false,scope.Token,ReleaseLock));
            }
            drive=await pending.ConfigureAwait(false);
        }
        finally { ReleaseLock(); }
        Task<CommandResult>? reverse=null;
        string reason;
        using(engine.EnterSynchronousOwner())
        {
            if(scope.Block() is {} stop)return Finish(drive!,false,stop);
            if(drive!.Admitted!=true||drive.OwnerRetired==true)return Finish(drive,false,"crossing not admitted");
            var pose=owner.GetCheckedMainPose();
            change=Math.IEEERemainder(pose.AngleAroundZ-startYaw,Math.Tau);
            double progress=(pose.Translation.X-startX)*Math.Cos(startYaw)+(pose.Translation.Y-startY)*Math.Sin(startYaw);
            progressMm=progress;
            // Native failed traversal (Unity ActionResult.cs) or measured shortfall;
            // shortfall threshold is host policy, not native failure classification.
            bool twisted=Math.Abs(change.Value)>CrossingTwistRadians;
            bool stalled=drive.EngineResult==(uint)NativeActionResultName.FAILED_TRAVERSING_PATH||
                drive.EngineResult==(uint)NativeActionResultName.MOTOR_STOPPED_MAKING_PROGRESS||
                drive.EngineResult==0&&progress<distance/2;
            if(!twisted&&!stalled)return Finish(drive,drive.EngineResult==0,drive.EngineResult==0?"native crossing completed":"native crossing failed");
            reason=twisted?"crossing twisted":"crossing stalled";
            if(manager?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true)return Finish(drive,false,reason+"; pickup protection disabled");
            if(owner.ActionList.GetCurrentAction() is not null)return Finish(drive,false,reason+"; main action queue busy");
            // Reverse current tread direction rather than pivot on the obstruction; not an exact geometric retrace.
            reverse=FromAction(Robot.Motion.QueueAiDriveStraightAsync(-CrossingBackoffMm,CrossingSpeedMmps,false,scope.Token));
        }
        backoff=await reverse.ConfigureAwait(false);
        using(engine.EnterSynchronousOwner())
        {
            if(scope.Block() is {} stop)return Finish(drive!,false,reason+"; back-off interrupted: "+stop);
            return Finish(drive!,false,reason+(backoff.EngineResult==0?"; backed off":"; back-off failed"));
        }
    }
}
