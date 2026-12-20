using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

// C2 host policy; pitch is the native Radians value from accepted F0
// (Robot+0x304, 0x00512974..82). No synthetic D4/C0 or engine pitch change.
internal sealed class C2TiltTracker
{
    // Normal recorded commanded motion: largest nose-down drop .287344 rad;
    // fall .377228 at t1280415. Margin .062656 rad (see research note).
    internal const float ForwardDropRad = .35f;
    internal const float ReverseDropRad = 25*MathF.PI/180; // just past the dock's own ramp stop (-21 deg)
    private readonly object gate=new();
    private enum Motion { None,Path,Drive,Turn }
    private Motion mode;
    private ushort pathId;
    private byte? turnId;
    private float? lastPitch,baseline;
    private uint? origin;
    private bool movingSeen;
    internal void Sent(RobotMessage message)
    {
        lock(gate)
        {
            switch(message)
            {
                case ExecutePath path: Start(Motion.Path,true);pathId=path.EventId;break;
                case SetBodyAngle turn: Start(Motion.Turn,mode!=Motion.Turn);turnId=turn.ActionId;break;
                case TurnInPlaceAtSpeed {SpeedRadPerSec:0}: ResetMotion();break;
                case TurnInPlaceAtSpeed: Start(Motion.Turn,mode!=Motion.Turn);turnId=null;break;
                case DriveWheels drive when drive.LwheelSpeedMmps==0&&drive.RwheelSpeedMmps==0: ResetMotion();break;
                case DriveWheelsCurvature {WheelSpeedMmps:0}: ResetMotion();break;
                case DriveWheels or DriveWheelsCurvature: Start(Motion.Drive,mode!=Motion.Drive);break;
                case StopAllMotors or ClearPath or DockWithObject or AbortDocking: ResetMotion();break;
            }
        }
    }
    internal void Received(RobotMessage message)
    {
        lock(gate)
        {
            if(message is MotorActionAck ack && mode==Motion.Turn && turnId==ack.ActionId)ResetMotion();
            if(message is PathFollowingEvent path && mode==Motion.Path && path.EventId==pathId && path.EventType is 1 or 2)ResetMotion();
            if(message is RobotStopped)ResetMotion();
        }
    }
    private void Start(Motion next,bool fresh)
    {
        if(fresh){baseline=lastPitch;movingSeen=false;}
        mode=next;
    }
    internal static bool Reversing(float left,float right)=>left<0&&right<0;
    private void ResetMotion(){mode=Motion.None;baseline=null;turnId=null;movingSeen=false;}
    internal (float Baseline,float Pitch,string Motion)? State(RobotState s,float pitch,bool accepted,bool physicalEligible)
    {
        lock(gate)
        {
            if(origin is uint prior&&prior!=s.PoseOriginId){ResetMotion();lastPitch=null;}
            origin=s.PoseOriginId;
            if(!physicalEligible){baseline=null;lastPitch=null;if(mode!=Motion.Path)ResetMotion();return null;}
            if(!accepted||!float.IsFinite(pitch))return null;
            baseline??=pitch;lastPitch=pitch;
            bool moving=s.Has(RobotStatusFlag.AreWheelsMoving)&&(s.LwheelSpeedMmps!=0||s.RwheelSpeedMmps!=0);
            if(mode==Motion.None)return null;
            if(mode==Motion.Path&&!s.Has(RobotStatusFlag.IsPathing))return null;
            if(!moving)
            {
                if(mode!=Motion.Path&&movingSeen)ResetMotion();
                return null;
            }
            movingSeen=true;
            // Backing up the charger ramp, his rear rises and he pitches nose-down -13 to -19 deg on a good climb (robot trial
            // 2026-12-19: the forward-drive limit stopped one at -20.5 deg, 40 mm short). Further than that he is tipping
            // forward onto his face (-57 deg the same day), so while reversing the limit sits just past the dock's own stop.
            float drop=Reversing(s.LwheelSpeedMmps,s.RwheelSpeedMmps)?ReverseDropRad:ForwardDropRad;
            // Returning from a positive (nose-up) slope to level is not
            // forward nose-down tipping. Retain a negative resting offset,
            // but never count positive pitch as extra forward drop.
            if(MathF.Min(baseline.Value,0)-pitch<drop)return null;
            var report=(baseline.Value,pitch,mode.ToString().ToLowerInvariant());
            ResetMotion();return report;
        }
    }
}

internal sealed record C2TiltStopReport(uint Timestamp,float BaselinePitchRad,float PitchRad,string Motion,bool Learned);

public sealed partial class CozmoEngine
{
    internal event Action<C2TiltStopReport>? C2TiltStopped;
    internal void PublishTiltStop(C2TiltStopReport report)=>QueueAppEvent(C2TiltStopped,report);
}

public sealed partial class EngineRobot
{
    private readonly C2TiltTracker _c2Tilt=new();
    internal void C2ObserveTiltSend(RobotMessage message)
    {if(Engine.Options.C2.TiltStop)_c2Tilt.Sent(message);}
    internal void C2ObserveTiltInbound(RobotMessage message)
    {if(Engine.Options.C2.TiltStop)_c2Tilt.Received(message);}
    internal void C2ObserveTiltState(CozmoRobot host,RobotState state,float pitch,bool accepted,bool physicalEligible)
    {
        bool Current()=>!Lifetime.Destroying&&ReferenceEquals(Engine.Robot,this);
        if(!Engine.Options.C2.TiltStop||!Current())return;
        if(_c2Tilt.State(state,pitch,accepted,physicalEligible) is not {} stop)return;
        // Native MovementComponent::StopAllMotors 0x0063FBD8..0x0063FE10
        // sends tag 0x3B; reuse its direct-drive flag cleanup. End and cancel
        // in the native D4 order (0x00535454, 0x0053546E), not a fake D4 event.
        host.Motion.StopAllMotorsOwned(this,Current);
        if(!Current())return;
        bool learned=false;
        if(Engine.Options.C2.SurfaceBoundary)
        {
            using var history=new HistRobotState();uint time=0;
            if(PoseHistory.ComputeStateAt(state.Timestamp,ref time,history,true)==0)
            learned=Engine.SurfaceBoundary.ObserveCliff(this,host.LocalizationWorld,history.Pose,0,state.Timestamp,localOnly:true);
        }
        if(!Current())return;
        BehaviorManagerOwner?.RequestCurrentBehaviorEndImmediately("C2TiltStop");
        if(!Current())return;
        ActionList.Cancel(-1);
        if(!Current())return;
        if(host.Motion.Path.IsActive)host.Motion.Path.Abort(m=>SendCheckedOwned(m,Current),Current);
        if(!Current())return;
        Engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.TiltStopName}: stopped {stop.Motion}, pitch {stop.Pitch:F3} rad from {stop.Baseline:F3}, learned={learned}, t={state.Timestamp}"));
        Engine.PublishTiltStop(new(state.Timestamp,stop.Baseline,stop.Pitch,stop.Motion,learned));
    }
}
