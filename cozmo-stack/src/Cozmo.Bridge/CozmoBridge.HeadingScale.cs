using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private async Task<HeadingMarkerSample?> WaitHeadingMarker(PersonSkillScope scope,MarkerType? expected,uint floor)
    {
        var owner=scope.Owner;var engine=owner.Engine;
        var vision=Robot.Vision;
        if(vision.Calibration is not {} calibration)return null;
        var completion=new TaskCompletionSource<HeadingMarkerSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Frame(VisionFrameResult frame)
        {
            if(owner.Lifetime.Destroying||!ReferenceEquals(engine.Robot,owner)||
                unchecked((int)(frame.Timestamp-floor))<=0||scope.Token.IsCancellationRequested)return;
            // Actual F4 carries image ID, not RobotState timestamp (Dec 4
            // capture 24067 vs 103755). The associated native history
            // supplies the world rotation gate 0x00621C9A..0x00621CAE.
            // Do not use the legacy frame facade's raw-ID mismatch here.
            bool rotating=vision.NativeWorldRotatingTooFast(owner,frame.Timestamp);
            if(C2HeadingCalibration.Measure(frame,calibration,expected,Robot.LocalizationWorld.MaxReprojectionRmsPx,rotating) is {} sample)
                completion.TrySetResult(sample);
        }
        vision.FrameProcessed+=Frame;
        try{return await completion.Task.WaitAsync(TimeSpan.FromSeconds(3),scope.Token).ConfigureAwait(false);}
        catch(TimeoutException){return null;}
        catch(OperationCanceledException){return null;}
        finally{vision.FrameProcessed-=Frame;}
    }

    private async Task<CommandResult> CalibrateHeading(CancellationToken token)
    {
        var engine=Robot.Engine;
        if(!engine.Options.C2.HeadingScale)return Refused("C2:heading-scale disabled");
        using var scope=BeginPersonSkill(token,out var failure);
        if(scope is null)return Refused(failure??"robot not ready");
        var owner=scope.Owner;uint floor;
        using(engine.EnterSynchronousOwner())
        {
            if(scope.Block() is {} blocked)return Refused(blocked);
            if(owner.ActionList.GetCurrentAction() is not null||Robot.Motion.BodyMoving)return Refused("robot must be still and action queue free");
            if(!owner.C2BeginHeadingCalibration())return Refused("heading calibration unavailable: busy, robot serial unknown, or pose frame not yet acknowledged");
            floor=owner.StoredState?.Timestamp??0;
        }
        try
        {
            var before=await WaitHeadingMarker(scope,null,floor).ConfigureAwait(false);
            if(before is null)return Refused(scope.Token.IsCancellationRequested?"calibration interrupted":"no fresh stationary charger/cube marker in view");
            double startX,startY;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} stop)return Refused(stop);
                if(Robot.Motion.BodyMoving)return Refused("robot moved before calibration");
                var pose=owner.GetCheckedMainPose();startX=pose.Translation.X;startY=pose.Translation.Y;
                owner.C2ResetHeadingCalibrationMeasurement();
            }
            for(int turn=0;turn<2;turn++)
            {
                Task<AiTurnActionResult> pending;
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} stop)return Refused(stop);
                    // Cozmo native turn factory 0x0052AE74..0x0052AEBA.
                    // Host-selected moderate speed as requested; no raw motor path.
                    pending=Robot.Motion.QueueAiTurnInPlaceAsync(MathF.Tau,.5f,TurnInPlaceAction.DefaultAccel,
                        absolute:false,cancellationToken:scope.Token);
                }
                var result=await pending.ConfigureAwait(false);
                if(!result.Admitted||result.OwnerRetired||result.EngineResult!=0)
                    return CommandResult.Action(result.Admitted,result.EngineResult,"heading calibration interrupted by native turn",result.OwnerRetired);
            }
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} stop)return Refused(stop);
                floor=owner.StoredState?.Timestamp??0;
            }
            var after=await WaitHeadingMarker(scope,before.Value.Marker,floor).ConfigureAwait(false);
            if(after is null)return Refused(scope.Token.IsCancellationRequested?"calibration interrupted":"same fixed marker not freshly visible after two turns");
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} stop)return Refused(stop);
                var pose=owner.GetCheckedMainPose();
                double dx=pose.Translation.X-startX,dy=pose.Translation.Y-startY;
                if(dx*dx+dy*dy>20*20)return Refused("robot translated more than 20 mm during in-place calibration");
                if(owner.C2HeadingCalibrationMeasurement() is not {} raw||
                    C2HeadingCalibration.Fit(before.Value,after.Value,raw) is not {} fit)
                    return Refused("invalid raw turn sequence, moved marker, or factor outside 0.9..1.1");
                if(!owner.C2SaveHeadingFactor(fit.Factor,out failure))return Refused(failure??"factor not saved");
                return CommandResult.Confirmed(new {success=true,factor=fit.Factor,residualDegrees=fit.ResidualDegrees,
                    rawYawDegrees=fit.RawYawDegrees,markerYawDegrees=fit.MarkerYawDegrees,
                    marker=before.Value.Marker.ToString(),before=before.Value,after=after.Value,
                    residualKind="physical minus raw before correction; repeat robot check to verify calibration"});
            }
        }
        finally {using(engine.EnterSynchronousOwner())owner.C2EndHeadingCalibration();}
    }
}
