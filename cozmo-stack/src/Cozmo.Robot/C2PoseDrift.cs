using Cozmo.Protocol;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

internal sealed record DriftObservation(double EstimateMm,double WheelMismatchMm,int UnexpectedMovements,
    string Since,uint OriginId,RoomPose? SessionStart,uint? SessionStartOrigin,RoomPose[] Trail,double TravelMm,double TurnRadians,double FastTurnRadians,double RampMm,double ReactionMm);

// C2 host-only uncertainty estimate, not a native localization measurement.
// Use accepted F0 wheel/gyro data (the native detector reads these at
// 0x0063E428..0x0063E49C, wheelbase 46 mm at 0x0063E7D0).
internal sealed class C2PoseDrift
{
    private readonly List<RoomPose> _trail=new();
    private uint? _stamp;
    private readonly Queue<(uint Origin,uint Stamp,double Estimate)> _estimates=new();
    private uint _origin;
    // Host-only variance budget: independent motion increments in mm².
    // 5mm per 100mm travel, 4mm per radian, 2mm extra per fast radian
    // (wheel differential >2rad/s), 1mm²/mm on ramp or cliff retreat,
    // 5mm one-shot uncertainty for an unexpected movement event.
    // This is not a calibrated covariance or an engine error measurement.
    internal const double TravelVariancePerMm=.25,TurnVariancePerRad=16,
        FastVariancePerRad=4,RampVariancePerMm=1,ReactionVariancePerMm=1,
        UnexpectedVariance=25;
    private double _travel,_turn,_fastTurn,_ramp,_reaction;
    private RoomPose? _lastMotionPose;
    private uint? _frame;
    private bool _previousRamp,_previousReaction;
    private double _wheelMismatch;
    private int _unexpected;
    private string _since="session-start";
    private RoomPose? _start;
    private uint? _startOrigin;
    internal (uint Origin,RoomPose Pose)? Start=>_start is { } p&&_startOrigin is uint o?(o,p):null;
    internal void Observe(uint origin,RoomPose pose,RobotState state,bool wheelEligible=true,bool ramp=false,bool reaction=false,uint? logicalFrame=null)
    {
        if(_start is null){_start=pose;_startOrigin=origin;}
        if(_origin!=origin){_trail.Clear();_stamp=null;_lastMotionPose=null;_origin=origin;}
        if(_stamp is uint last && _frame==(logicalFrame??state.PoseFrameId) && unchecked((int)(state.Timestamp-last)) is >0 and <=250)
        {
            double dt=unchecked(state.Timestamp-last)/1000d;
            double l=state.LwheelSpeedMmps,r=state.RwheelSpeedMmps,g=state.Gyro.Z;
            // F0 pose accepted by UpdateFromRobotState/UpdateCurrPoseFromHistory
            // (0x00512C5A..0x00512C9C, 0x00512D74). Do not bridge pose frames,
            // stationary quantization, or gaps in accepted states.
            double wheelSum=Math.Abs(l)+Math.Abs(r);
            if(_lastMotionPose is { } prior && double.IsFinite(wheelSum) && wheelSum>=5 &&
                !state.Has(RobotStatusFlag.IsPickedUp) && !state.Has(RobotStatusFlag.IsFalling))
            {
                double distance=Math.Sqrt(Math.Pow(pose.XMm-prior.XMm,2)+Math.Pow(pose.YMm-prior.YMm,2));
                double angle=Math.Abs(Math.IEEERemainder(pose.HeadingRad-prior.HeadingRad,Math.Tau));
                if(double.IsFinite(distance)&&double.IsFinite(angle))
                {
                    _travel+=distance;_turn+=angle;
                    if(Math.Abs(r-l)/UnexpectedMovementDetector.WheelDistanceMm>2)_fastTurn+=angle;
                    if(ramp||_previousRamp)_ramp+=distance;
                    if(reaction||_previousReaction)_reaction+=distance;
                }
            }
            // Retain original translation-weighted mismatch as a diagnostic;
            // do not double-count it as a deterministic position error.
            // Native 0x0063E428..49C supplies wheel/gyro inputs, 0x0063E540..86
            // uses half the differential yaw magnitude in its low-gyro branch,
            // and 0x0063E4F0..518 accepts a matching gyro direction when turning.
            // Host policy: weight residual by the translational fraction, apply
            // the native 0.2 rad/s deadband and cap by possible centre travel.
            double total=Math.Abs(l)+Math.Abs(r),centre=Math.Abs(l+r)/2;
            if(wheelEligible && double.IsFinite(total)&&double.IsFinite(g)&&total>=UnexpectedMovementDetector.MinWheelSpeedSumMmps && centre>0)
            {
                double yaw=(r-l)/UnexpectedMovementDetector.WheelDistanceMm;
                double residual=Math.Abs(g)<UnexpectedMovementDetector.GyroTurnThresholdRadps
                    ? Math.Abs(.5*Math.Abs(yaw)-Math.Abs(g))
                    : Math.Sign(yaw)==Math.Sign(g)?0:Math.Abs(yaw-g);
                double excess=Math.Max(0,residual-UnexpectedMovementDetector.RotationMismatchToleranceRadps);
                double weighted=excess*UnexpectedMovementDetector.WheelDistanceMm/2*(2*centre/total);
                _wheelMismatch+=Math.Min(centre,weighted)*dt;
            }
        }
        _stamp=state.Timestamp;_frame=logicalFrame??state.PoseFrameId;_lastMotionPose=pose;_previousRamp=ramp;_previousReaction=reaction;RecordEstimate(origin,state.Timestamp);
        if(_trail.Count==0||Math.Sqrt(Math.Pow(pose.XMm-_trail[^1].XMm,2)+Math.Pow(pose.YMm-_trail[^1].YMm,2))>=10)
        {if(_trail.Count==256)_trail.RemoveAt(0);_trail.Add(pose);}
        else _trail[^1]=pose;
    }
    internal double EstimateMm=>Estimate;
    private double Estimate=>Math.Sqrt(_travel*TravelVariancePerMm+_turn*TurnVariancePerRad+_fastTurn*FastVariancePerRad+_ramp*RampVariancePerMm+_reaction*ReactionVariancePerMm+_unexpected*UnexpectedVariance);
    private void RecordEstimate(uint origin,uint stamp)
    {
        if(_estimates.Count==512)_estimates.Dequeue();
        _estimates.Enqueue((origin,stamp,Estimate));
    }
    internal double? EstimateAt(uint origin,uint stamp)
    {
        // Capture alongside the accepted exposure pose, not at label time.
        foreach(var sample in _estimates.Reverse())
            if(sample.Origin==origin&&unchecked((int)(stamp-sample.Stamp)) is >=0 and <=250)return sample.Estimate;
        return null;
    }
    internal void Unexpected()=>_unexpected++;
    internal void Reset(uint origin,RoomPose pose,string reason,bool correctTrail=false,RoomPose? correction=null,uint? timestamp=null)
    {
        if(correctTrail&&correction is { } transform&&_origin==origin)
        {for(int i=0;i<_trail.Count;i++)_trail[i]=transform.Apply(_trail[i]);}
        else _trail.Clear();
        _origin=origin;if(_trail.Count==256)_trail.RemoveAt(0);_trail.Add(pose);_stamp=null;_frame=null;_lastMotionPose=null;_previousRamp=_previousReaction=false;_wheelMismatch=0;_unexpected=0;_travel=_turn=_fastTurn=_ramp=_reaction=0;_since=reason;
        if(timestamp is uint stamp)RecordEstimate(origin,stamp);
    }
    internal DriftObservation Snapshot()=>new(Estimate,_wheelMismatch,_unexpected,_since,_origin,_start,_startOrigin,_trail.ToArray(),_travel,_turn,_fastTurn,_ramp,_reaction);
}

public sealed partial class EngineRobot
{
    internal C2PoseDrift C2Drift {get;}=new();
    internal uint? C2HintTimestamp {get;private set;}
    private RoomPose C2MainRoomPose()
    {
        using var pose=GetCheckedMainPose().GetWithRespectToRoot();
        return new(pose.Translation.X,pose.Translation.Y,pose.AngleAroundZ);
    }
    internal void C2ObserveDrift(RobotState state,bool wheelEligible,bool ramp,bool reaction)
    {
        if(Engine.Options.C2.MapReanchor&&!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this))
            // The approved C2 heading-scale writes native pose frames without
            // landmark relocalization; use the same logical frame as body turns.
            C2Drift.Observe(CurrentOriginId,C2MainRoomPose(),state,wheelEligible,ramp,reaction,C2TurnPoseFrameId);
    }
    internal void C2UnexpectedDrift()
    {
        if(Engine.Options.C2.MapReanchor&&!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this))C2Drift.Unexpected();
    }
    internal void C2ResetDriftFromLandmark()
    {
        if(Engine.Options.C2.MapReanchor&&!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this))
            C2Drift.Reset(CurrentOriginId,C2MainRoomPose(),"landmark",timestamp:StoredState?.Timestamp);
    }
    internal void C2ResetDriftFromHintJoin()
    {
        C2Drift.Reset(CurrentOriginId,C2MainRoomPose(),"operator/LLM landmark hint",timestamp:StoredState?.Timestamp);
    }
    // Host hint admission is at a stationary, accepted current state. Reuse the
    // same history record/frame and pending AbsoluteLocalizationUpdate used by
    // 0x0051513C..0x0051518A and 0x00513CBE..0x00513CCC. Unlike native vision's
    // error path, a rejected host hint must not write the pose/frame first.
    internal bool C2ApplyPoseHint(RoomPose target,out RoomPose shift)
    {
        shift=default;
        using var world=Engine.DelocalizationWorld?.EnterPoseMutation();
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        if(!Engine.Options.C2.MapReanchor||Lifetime.Destroying||!ReferenceEquals(Engine.Robot,this)||
            StoredState is not { } state||state.Timestamp!=PoseHistory.NewestTimeStamp||state.PoseFrameId!=PoseFrameId||
            !TryGetNativeOriginOwner(CurrentOriginId,out var root)||root is null||!root.IsRoot||
            !double.IsFinite(target.XMm)||!double.IsFinite(target.YMm)||!double.IsFinite(target.HeadingRad))return false;
        var before=C2MainRoomPose();
        using var next=new Pose3d(Rotation3d.FromAngleAxis((float)target.HeadingRad,new(0,0,1)),
            new Vec3(target.XMm,target.YMm,GetCheckedMainPose().Translation.Z),parent:root);
        uint nextFrame=unchecked(PoseFrameId+1);
        if(PoseHistory.AddVisionOnlyState(state.Timestamp,next,nextFrame,state.HeadAngle,state.LiftAngle)!=0)return false;
        PoseFrameId=nextFrame;SetPose(next);MarkVisionPoseUpdated();C2HintTimestamp=state.Timestamp;
        shift=target.Apply(before.Inverse());
        C2Drift.Reset(CurrentOriginId,target,"operator/LLM hint",true,shift,state.Timestamp);
        Engine.RoomMap.MarkHazardsBeforeHint(this);
        return true;
    }
}
