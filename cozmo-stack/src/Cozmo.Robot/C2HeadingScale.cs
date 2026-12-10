using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

public sealed record HeadingScaleSnapshot(uint? Serial,double Factor,bool Calibrating,uint Corrections,double LastCorrectionDegrees);

// Host C2 policy. The native UFRS 0x00512C5A loads RobotState+0x18
// unchanged into Radians, constructs the pose 0x00512C9C and adds it to
// history. DetectGyroDrift/Bias 0x0052C568/0x0052C804 report only;
// no gyro-scale setter exists in the shipped E2R union. Do not mutate F0.
public sealed partial class EngineRobot
{
    private sealed record StoredHeadingScale(int Version,uint Serial,double Factor);
    private readonly record struct HeadingSample(uint Origin,uint Frame,uint Stamp,double Yaw,bool Moving);
    private uint? _headingSerial;
    private double _headingFactor=1, _headingPending, _headingLastCorrection;
    private HeadingSample? _headingSample;
    private uint _headingOrigin,_headingTrackedFrame,_headingFrameWrites,_headingCorrections;
    private uint? _headingPriorWireFrame;
    private double _headingWireShift;
    private bool _headingCalibrating,_headingCalibrationInvalid;
    private double _headingCalibrationYaw;
    private int _headingTurnHolds,_headingTurnAwaitStill;
    internal const double HeadingScaleMin=.9,HeadingScaleMax=1.1;
    private const double HeadingScaleBatchRad=Math.PI/180; // host policy: one degree while turning, remainder when stopped
    private const uint HeadingScaleMaxGapMs=250; // host policy: refuse ambiguous unwraps or lost telemetry
    internal uint C2TurnPoseFrameId=>unchecked(PoseFrameId-_headingFrameWrites);
    internal bool C2HeadingTurnActive=>System.Threading.Volatile.Read(ref _headingTurnHolds)>0;
    internal bool C2HeadingCalibrating=>System.Threading.Volatile.Read(ref _headingCalibrating);
    // C2 host design, not a firmware rebase claim. SetBodyAngle (0x00640898,
    // 0x006408F4) uses a wrapped absolute endpoint plus half-turn count; the
    // firmware's response to mid-turn 0x45 is not available in the engine.
    // Hold C2 pose writes for the action's lifetime; scale its requested raw
    // angular distance once using the measured physical/raw ratio instead.
    internal bool C2TryBeginScaledTurn(out double factor)
    {
        factor=1;
        if(!Engine.Options.C2.HeadingScale)return true;
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        EnsureHeadingSerial();
        if(!HeadingOwnerCurrent()||_headingCalibrating||_headingFactor==1)return true;
        if(StoredState is not {} state||!C2CanWritePose(state.Timestamp))return false;
        factor=_headingFactor;
        System.Threading.Interlocked.Increment(ref _headingTurnHolds);
        System.Threading.Volatile.Write(ref _headingTurnAwaitStill,1);
        return true;
    }
    private (uint Serial,double Factor)? _dockTurnFactor;
    /// <summary>C2:dock-turn-scale: the saved heading-scale factor for this robot, read without enabling C2:heading-scale's
    /// pose corrections. 1 when none is saved or the file is unusable.</summary>
    internal double C2DockTurnFactor()
    {
        if(Engine.AcquiredSerialNumber is not uint serial||serial==0)return 1;
        if(_dockTurnFactor is {} cached&&cached.Serial==serial)return cached.Factor;
        double factor=1;
        try
        {
            var path=HeadingPath(serial);
            if(File.Exists(path))
            {
                var record=JsonSerializer.Deserialize<StoredHeadingScale>(File.ReadAllText(path));
                if(record is {Version:1}&&record.Serial==serial&&C2ValidHeadingFactor(record.Factor))factor=record.Factor;
                else Engine.EmitStackLog($"{CozmoC2Settings.DockTurnScaleName}: invalid heading-scale file for {serial:X8}; using factor 1");
            }
        }
        catch(Exception e) when(HeadingStorageFailure(e)){Engine.EmitStackLog($"{CozmoC2Settings.DockTurnScaleName}: could not load {serial:X8}, using factor 1: {e.Message}");}
        _dockTurnFactor=(serial,factor);
        return factor;
    }
    /// <summary>The gyro target that makes a physical turn from <paramref name="current"/> to <paramref name="target"/> when
    /// the robot turns <paramref name="factor"/> times what its gyro reports.</summary>
    internal static float C2ScaledDockTurn(float current,float target,double factor)
        =>Radians.Rescale((float)(current+Radians.Rescale(target-current)/factor));
    internal void C2EndScaledTurn()=>System.Threading.Interlocked.Decrement(ref _headingTurnHolds);
    private string HeadingPath(uint serial)=>Path.Combine(Engine.Options.FilesPath,"heading-scale",$"{serial:X8}.json");
    private bool HeadingOwnerCurrent()=>!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this);
    internal static bool C2ValidHeadingFactor(double factor)=>double.IsFinite(factor)&&factor>=HeadingScaleMin&&factor<=HeadingScaleMax;
    private static bool HeadingStorageFailure(Exception e)=>e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
    private void HeadingLog(string msg)=>Engine.EmitStackLog($"{CozmoC2Settings.HeadingScaleName}: {msg}");
    private void ResetHeadingTracking()
    {_headingSample=null;_headingPending=0;_headingPriorWireFrame=null;_headingOrigin=CurrentOriginId;_headingTrackedFrame=PoseFrameId;}

    private void EnsureHeadingSerial()
    {
        if(!Engine.Options.C2.HeadingScale||!HeadingOwnerCurrent()||Engine.AcquiredSerialNumber is not uint serial||serial==0||_headingSerial==serial)return;
        _headingSerial=serial;_headingFactor=1;ResetHeadingTracking();
        try
        {
            var path=HeadingPath(serial);
            if(File.Exists(path))
            {
                var record=JsonSerializer.Deserialize<StoredHeadingScale>(File.ReadAllText(path));
                if(record is not {Version:1} || record.Serial!=serial || !C2ValidHeadingFactor(record.Factor))
                    throw new InvalidDataException("invalid heading-scale version, serial or factor");
                _headingFactor=record.Factor;
            }
            HeadingLog(FormattableString.Invariant($"robot {serial:X8}, factor={_headingFactor:F6}"));
        }
        catch(Exception e) when(HeadingStorageFailure(e)){HeadingLog($"could not load {serial:X8}, using factor 1: {e.Message}");}
    }

    internal HeadingScaleSnapshot C2HeadingScaleSnapshot()
    {
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        EnsureHeadingSerial();
        return new(_headingSerial,_headingFactor,_headingCalibrating,_headingCorrections,_headingLastCorrection);
    }

    internal bool C2SaveHeadingFactor(double factor,out string? failure)
    {
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        EnsureHeadingSerial();
        if(!Engine.Options.C2.HeadingScale||!HeadingOwnerCurrent()||_headingSerial is not uint serial||Engine.AcquiredSerialNumber!=serial)
        {failure="robot serial/owner unavailable";return false;}
        if(!C2ValidHeadingFactor(factor)){failure="factor outside 0.9..1.1";return false;}
        string path=HeadingPath(serial),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {JsonSerializer.Serialize(stream,new StoredHeadingScale(1,serial,factor));stream.Flush(flushToDisk:true);}
            File.Move(temp,path,overwrite:true);
            _headingFactor=factor;ResetHeadingTracking();
            HeadingLog(FormattableString.Invariant($"saved robot {serial:X8}, factor={factor:F6}"));
            failure=null;return true;
        }
        catch(Exception e) when(HeadingStorageFailure(e)){failure="could not save calibration: "+e.Message;HeadingLog(failure);return false;}
        finally
        {
            try{if(File.Exists(temp))File.Delete(temp);}
            catch(Exception e) when(HeadingStorageFailure(e)){HeadingLog("temporary-file cleanup failed: "+e.Message);}
        }
    }

    // Called only after the native history/pose admission and cliff frame
    // accounting in UFRS (0x00512BEE..0x00512EAE). The raw packet remains
    // unchanged. A correction is applied on Robot::Update before 0x00513CC6.
    internal void C2ObserveHeadingState(RobotState state,bool safe)
    {
        if(!Engine.Options.C2.HeadingScale)return;
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        EnsureHeadingSerial();
        if(!HeadingOwnerCurrent()||_headingSerial is null||(! _headingCalibrating && _headingFactor==1))return;
        bool moving=state.Has(RobotStatusFlag.AreWheelsMoving);
        if(!safe||state.PoseOriginId!=CurrentOriginId||!float.IsFinite(state.Pose.Angle))
        {
            if(_headingCalibrating)_headingCalibrationInvalid=true;
            ResetHeadingTracking();return;
        }
        // Native landmark localization/delocalization takes precedence. Our
        // own updates advance _headingTrackedFrame explicitly, so their
        // delayed firmware acknowledgements do not lose accumulated same-frame deltas.
        if(_headingOrigin!=CurrentOriginId||_headingTrackedFrame!=PoseFrameId)
        {
            if(_headingCalibrating && _headingSample is {Moving:true})_headingCalibrationInvalid=true;
            ResetHeadingTracking();
        }
        var next=new HeadingSample(state.PoseOriginId,state.PoseFrameId,state.Timestamp,state.Pose.Angle,moving);
        if(next.Frame!=PoseFrameId&&next.Frame!=_headingPriorWireFrame)return;
        if(_headingSample is { } last)
        {
            int dt=unchecked((int)(next.Stamp-last.Stamp));
            if(dt<=0)return;
            // A firmware frame ack includes our yaw shift. Remove only
            // that shift; the remaining delta across the ack is motion.
            bool ownAck=_headingPriorWireFrame==last.Frame && next.Frame==PoseFrameId && next.Frame!=last.Frame;
            if(last.Origin==next.Origin&&(last.Frame==next.Frame||ownAck)&&dt<=HeadingScaleMaxGapMs)
            {
                if(last.Moving||next.Moving)
                {
                    double delta=Math.IEEERemainder(next.Yaw-last.Yaw-(ownAck?_headingWireShift:0),Math.Tau);
                    if(_headingCalibrating)_headingCalibrationYaw+=delta;
                    else _headingPending+=(_headingFactor-1)*delta;
                }
            }
            else if(_headingCalibrating&&(last.Moving||next.Moving))_headingCalibrationInvalid=true;
        }
        if(next.Frame==PoseFrameId)_headingPriorWireFrame=null;
        _headingSample=next;
    }

    // C2 odometry corrections reuse SetPose / native vision-only history
    // 0x005126EC / 0x0051513C, with history-first C2 frame/flag admission. Robot::Update 0x00513CC6 -> 0x00514710 -> 0x00512734 sends 0x45.
    // Delay while a native landmark update or our previous wire frame awaits
    // acknowledgement; preserve accrued deltas within the old firmware frame.
    internal void C2ApplyHeadingScale()
    {
        using var mutation=Engine.DelocalizationWorld?.EnterPoseMutation();
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        EnsureHeadingSerial();
        if(!HeadingOwnerCurrent()||_headingCalibrating||C2HeadingTurnActive||_headingFactor==1||_headingSerial is null)return;
        if(_headingOrigin!=CurrentOriginId||_headingTrackedFrame!=PoseFrameId)
        {ResetHeadingTracking();return;}
        if(StoredState is not { } state||!C2CanWritePose(state.Timestamp)||
            _headingSample is not { } sample||sample.Stamp!=state.Timestamp||sample.Frame!=state.PoseFrameId||
            sample.Origin!=CurrentOriginId)return;
        // A cancelled action can dispose before the replacement F0 stop.
        if(System.Threading.Volatile.Read(ref _headingTurnAwaitStill)!=0)
        {
            if(sample.Moving)return;
            System.Threading.Volatile.Write(ref _headingTurnAwaitStill,0);
        }
        if(Math.Abs(_headingPending)<1e-5||(sample.Moving&&Math.Abs(_headingPending)<HeadingScaleBatchRad))return;
        double correction=_headingPending;_headingPending=0;
        var main=GetCheckedMainPose();
        using var corrected=new Pose3d(Rotation3d.FromAngleAxis((float)Math.IEEERemainder(main.AngleAroundZ+correction,Math.Tau),new Vec3(0,0,1)),
            main.Translation,parent:GetNativeOrigin(CurrentOriginId));
        uint prior=PoseFrameId;
        double wireShift=Math.IEEERemainder(corrected.AngleAroundZ-state.Pose.Angle,Math.Tau);
        uint result=C2AddVisionOnlyState(state.Timestamp,corrected,Engine.PublicationHeadAngle?.Invoke()??state.HeadAngle,state.LiftAngle);
        if(result==0)SetPose(corrected);
        _headingFrameWrites+=unchecked(PoseFrameId-prior);_headingTrackedFrame=PoseFrameId;
        if(result!=0){HeadingLog($"native vision-history add failed {result:X8}; correction not claimed");ResetHeadingTracking();return;}
        _headingPriorWireFrame=prior;_headingWireShift=wireShift;
        _headingCorrections++;_headingLastCorrection=correction*180/Math.PI;
        HeadingLog(FormattableString.Invariant($"factor={_headingFactor:F6} correctionDeg={_headingLastCorrection:F3} frame={PoseFrameId} t={state.Timestamp}"));
    }

    internal bool C2BeginHeadingCalibration()
    {
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);EnsureHeadingSerial();
        // The calibration starts on an acknowledged raw frame, not while
        // the previous localization update is still outstanding.
        if(!Engine.Options.C2.HeadingScale||!HeadingOwnerCurrent()||_headingSerial is null||_headingCalibrating||C2HeadingTurnActive||
            VisionPoseUpdated!=0||StoredState is not {} state||state.PoseFrameId!=PoseFrameId||state.PoseOriginId!=CurrentOriginId)return false;
        _headingCalibrating=true;C2ResetHeadingCalibrationMeasurement();return true;
    }
    internal void C2ResetHeadingCalibrationMeasurement()
    {
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        _headingCalibrationYaw=0;_headingCalibrationInvalid=false;ResetHeadingTracking();
        if(StoredState is { } state && state.PoseOriginId==CurrentOriginId)
            _headingSample=new(state.PoseOriginId,state.PoseFrameId,state.Timestamp,state.Pose.Angle,state.Has(RobotStatusFlag.AreWheelsMoving));
    }
    internal double? C2HeadingCalibrationMeasurement()
    {
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        return _headingCalibrating&&!_headingCalibrationInvalid?_headingCalibrationYaw:null;
    }
    internal void C2EndHeadingCalibration()
    {
        using var gate=LogCallbackDeferral.EnterGated(PoseTreeGate);
        _headingCalibrating=false;_headingCalibrationInvalid=false;ResetHeadingTracking();
    }
}
