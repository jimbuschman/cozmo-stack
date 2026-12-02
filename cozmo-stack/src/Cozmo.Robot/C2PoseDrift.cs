using Cozmo.Protocol;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

internal sealed record DriftObservation(double EstimateMm,double WheelMismatchMm,int UnexpectedMovements,
    string Since,uint OriginId,RoomPose? SessionStart,uint? SessionStartOrigin,RoomPose[] Trail);

// C2 host-only uncertainty estimate, not a native localization measurement.
// Use accepted F0 wheel/gyro data (the native detector reads these at
// 0x0063E428..0x0063E49C, wheelbase 46 mm at 0x0063E7D0).
internal sealed class C2PoseDrift
{
    private readonly List<RoomPose> _trail=new();
    private uint? _stamp;
    private uint _origin;
    private double _wheelMismatch;
    private int _unexpected;
    private string _since="session-start";
    private RoomPose? _start;
    private uint? _startOrigin;
    internal (uint Origin,RoomPose Pose)? Start=>_start is { } p&&_startOrigin is uint o?(o,p):null;
    internal void Observe(uint origin,RoomPose pose,RobotState state)
    {
        if(_start is null){_start=pose;_startOrigin=origin;}
        if(_origin!=origin){_trail.Clear();_stamp=null;_origin=origin;}
        if(_stamp is uint last && unchecked((int)(state.Timestamp-last)) is >0 and <=250)
        {
            double dt=unchecked(state.Timestamp-last)/1000d;
            double l=state.LwheelSpeedMmps,r=state.RwheelSpeedMmps,g=state.Gyro.Z;
            // Differential wheel yaw vs measured gyro, converted to tread-edge travel.
            // Zero when a normal turn's measured yaw matches its wheels. Host policy.
            if(double.IsFinite(l)&&double.IsFinite(r)&&double.IsFinite(g)&&Math.Abs(l)+Math.Abs(r)>=20)
                _wheelMismatch+=Math.Abs((r-l)/UnexpectedMovementDetector.WheelDistanceMm-g)*UnexpectedMovementDetector.WheelDistanceMm/2*dt;
        }
        _stamp=state.Timestamp;
        if(_trail.Count==0||Math.Sqrt(Math.Pow(pose.XMm-_trail[^1].XMm,2)+Math.Pow(pose.YMm-_trail[^1].YMm,2))>=10)
        {if(_trail.Count==256)_trail.RemoveAt(0);_trail.Add(pose);}
        else _trail[^1]=pose;
    }
    internal void Unexpected()=>_unexpected++;
    internal void Reset(uint origin,RoomPose pose,string reason,bool correctTrail=false,RoomPose? correction=null)
    {
        if(correctTrail&&correction is { } transform&&_origin==origin)
        {for(int i=0;i<_trail.Count;i++)_trail[i]=transform.Apply(_trail[i]);}
        else _trail.Clear();
        _origin=origin;if(_trail.Count==256)_trail.RemoveAt(0);_trail.Add(pose);_stamp=null;_wheelMismatch=0;_unexpected=0;_since=reason;
    }
    internal DriftObservation Snapshot()=>new(_wheelMismatch+25d*_unexpected,_wheelMismatch,_unexpected,_since,_origin,_start,_startOrigin,_trail.ToArray());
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
    internal void C2ObserveDrift(RobotState state)
    {
        if(Engine.Options.C2.MapReanchor&&!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this))
            C2Drift.Observe(CurrentOriginId,C2MainRoomPose(),state);
    }
    internal void C2UnexpectedDrift()
    {
        if(Engine.Options.C2.MapReanchor&&!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this))C2Drift.Unexpected();
    }
    internal void C2ResetDriftFromLandmark()
    {
        if(Engine.Options.C2.MapReanchor&&!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this))
            C2Drift.Reset(CurrentOriginId,C2MainRoomPose(),"landmark");
    }
    internal void C2ResetDriftFromHintJoin()
    {
        C2Drift.Reset(CurrentOriginId,C2MainRoomPose(),"operator/LLM landmark hint");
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
        C2Drift.Reset(CurrentOriginId,target,"operator/LLM hint",true,shift);
        Engine.RoomMap.MarkHazardsBeforeHint(this);
        return true;
    }
}
