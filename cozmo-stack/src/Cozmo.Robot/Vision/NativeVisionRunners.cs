using Cozmo.Protocol;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;

namespace Cozmo.Robot.Vision;

// fidelity: M13-020
// Owned engine-ticked recipients. Public async/spec adapters remain separate.
internal abstract class NativeVisionRunner : ActionRunner
{
    protected readonly ManipulationSystem M;
    internal EngineRobot? ScopedOwner { get; set; }
    internal Func<bool>? ScopedParentCurrent { get; set; }
    private readonly object _scopeCleanupGate = new();
    protected bool ScopedOwnerCurrent => ScopedOwner is null || !ScopedOwner.Lifetime.Destroying && ReferenceEquals(M.Robot.Engine.Robot, ScopedOwner);
    protected bool ScopedCurrent => ScopedOwnerCurrent && (ScopedParentCurrent?.Invoke()??true);
    protected NativeVisionRunner(ManipulationSystem m,int type,uint tracks):base(type,tracks)
    {M=m;SourceLog=(level,channel,key,text)=>m.Robot.Engine.EmitSourceLog(level,channel,key,text);}
    protected override float EngineClockSeconds=>M.Robot.Engine.Timer.SecondsF;
    protected bool HasSelectedDockProfile => ScopedCurrent && M.Robot.Motion.Path.Field48;

    // IActionRunner samples the shared selection at 0x005403B8..0x005403D4.
    // IDockAction::SetMotionProfile 0x0055043E..0x0055045C copies only the three dock words for the nonmanual profiles.
    protected bool ApplySelectedDockProfile(DockActionBase action)
    {
        if (!HasSelectedDockProfile) return false;
        var selected = M.Robot.Motion.Path.NativeMotionProfile;
        action.Profile = action.Profile with
        {
            DockSpeedMmps = selected.DockSpeedMmps,
            DockAccelMmps2 = selected.DockAccelMmps2,
            DockDecelMmps2 = selected.DockDecelMmps2
        };
        return true;
    }
    protected override bool AreAnyTracksLocked(uint mask)=>ScopedCurrent && M.Robot.Motion.AreAnyTracksLocked((byte)mask);
    protected override string? WhoIsLocking(uint mask)=>ScopedCurrent ? M.Robot.Motion.WhoIsLocking((byte)mask) : null;
    protected override void LockTracks(uint mask,string owner){if(ScopedOwner is null)M.Robot.Motion.LockTracks((byte)mask,owner,ActionName);else if(ScopedCurrent)M.Robot.Motion.LockTracksOwned((byte)mask,owner,ActionName,ScopedOwner);}
    protected override void UnlockTracksInternal(uint mask,string owner){if(ScopedOwner is null)M.Robot.Motion.UnlockTracks((byte)mask,owner);else LogCallbackDeferral.RunGated(_scopeCleanupGate,()=>{if(ScopedOwnerCurrent)M.Robot.Motion.UnlockTracksOwned((byte)mask,owner,ScopedOwner);});}
    protected override bool AreAllTracksLockedBy(uint mask,string owner)=>ScopedOwnerCurrent && M.Robot.Motion.AreAllTracksLockedBy((byte)mask,owner);
    protected override void StopHeadTrack(){if(ScopedOwner is null)M.Robot.Motion.StopHead();else LogCallbackDeferral.RunGated(_scopeCleanupGate,()=>{if(ScopedOwnerCurrent)M.Robot.Motion.StopHeadOwned(ScopedOwner);});}
    protected override void StopLiftTrack(){if(ScopedOwner is null)M.Robot.Motion.StopLift();else LogCallbackDeferral.RunGated(_scopeCleanupGate,()=>{if(ScopedOwnerCurrent)M.Robot.Motion.StopLiftOwned(ScopedOwner);});}
    protected override void StopBodyTrack(){if(ScopedOwner is null)M.Robot.Motion.StopBody();else LogCallbackDeferral.RunGated(_scopeCleanupGate,()=>{if(ScopedOwnerCurrent)M.Robot.Motion.StopBodyOwned(ScopedOwner);});}
    protected override bool HeadTrackMoving=>M.Robot.Motion.HeadMoving;
    protected override bool LiftTrackMoving=>M.Robot.Motion.LiftMoving;
    protected override bool BodyTrackMoving=>M.Robot.Motion.BodyMoving;
    public override bool CanInterrupt()=>false; // five actual +14 slots ->0052B0B2 MOV0/BXLR.
}

internal sealed class NativeTurnInPlaceRunner : NativeVisionRunner
{
    private readonly TurnInPlaceAction _turn;
    private bool _aiTurn;
    internal TaskCompletionSource<(uint Result, bool OwnerRetired)>? AiNativeEnded;
    protected override string ActionName=>"TurnInPlace";
    internal NativeTurnInPlaceRunner(ManipulationSystem m,TurnInPlaceSpec spec,EngineRobot? owner=null):base(m,0x28,4)
    {
        ScopedOwner=owner;
        _turn=new TurnInPlaceAction(new MountChargerAction.LivePanTiltRobot(m,owner,()=>ScopedCurrent && !DestructionObserved),(float)spec.AngleRad,spec.IsAbsolute,Tag);
        _turn.SetTolerance((float)spec.ToleranceRad);_turn.Byte0xD8=spec.Byte0xD8;
        if(spec.MaxSpeedSet){_turn.SetMaxSpeed((float)spec.MaxSpeedRadPerSec);_turn.SetAccel((float)spec.AccelRadPerSec2);}
    }
    // DevTurn GenerateTestAction 0x005CAA2A..7A: setters are unconditional and ordered.
    internal NativeTurnInPlaceRunner(ManipulationSystem m,float angle,float accel,float speed,float tolerance):base(m,0x28,4)
    {
        _turn=new TurnInPlaceAction(new MountChargerAction.LivePanTiltRobot(m),angle,false,Tag);
        _turn.SetAccel(accel); _turn.SetMaxSpeed(speed); _turn.SetTolerance(tolerance); _turn.Variability0xB8=0;
    }
    internal NativeTurnInPlaceRunner(ManipulationSystem m, EngineRobot owner, float angle, float speed, float accel, float tolerance, bool absolute):base(m,0x28,4)
    {
        ScopedOwner=owner;
        _aiTurn=true;
        _turn=new TurnInPlaceAction(new MountChargerAction.LivePanTiltRobot(m,owner,()=>ScopedCurrent && !DestructionObserved),angle,absolute,Tag);
        _turn.NormalizePositionTolerance=true;
        _turn.SetMaxSpeed(speed);
        _turn.SetAccel(accel);
        _turn.SetTolerance(Radians.Rescale(tolerance));
    }
    internal TurnInPlaceAction Parameters => _turn;
    protected override bool HasCustomMotionProfile => _aiTurn && ScopedCurrent && M.Robot.Motion.Path.Field48;
    public override bool SetMotionProfile()=>_aiTurn && ScopedCurrent && _turn.ApplyPointTurnProfile(M.Robot.Motion.Path.NativeMotionProfile);
    public override byte? GetCompletionVariant()=>_aiTurn ? (byte)5 : base.GetCompletionVariant();
    public override uint GetCompletionUnion()=>_aiTurn ? _turn.OriginChanges0xD4 : base.GetCompletionUnion();
    public override int Init()
    {
        if (ScopedOwner is not null && (!ScopedCurrent || DestructionObserved)) return unchecked((int)EngineActionResult.Cancelled);
        _turn.BindOwnedRunnerTag(Tag);
        try { return unchecked((int)_turn.Init()); }
        catch (NativeActionUnavailable) when (ScopedOwner is not null && !ScopedCurrent) { return unchecked((int)EngineActionResult.Cancelled); }
    }
    public override uint CheckIfDone()
    {
        if (ScopedOwner is not null && (!ScopedCurrent || DestructionObserved)) return EngineActionResult.Cancelled;
        try { return _turn.CheckIfDone(); }
        catch (NativeActionUnavailable) when (ScopedOwner is not null && !ScopedCurrent) { return EngineActionResult.Cancelled; }
    }
    internal override bool RetireNeverAdmittedTree()
    {
        if (!base.RetireNeverAdmittedTree()) return false;
        if (_aiTurn) _turn.Dispose();
        return true;
    }
    public override void WatcherEnding()
    {
        _turn.Dispose();
        base.WatcherEnding();
        if (AiNativeEnded is { } ended && ScopedOwner is { } owner)
            ended.TrySetResult((State,owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner)));
    }
}

internal class NativePanTiltRunner : NativeVisionRunner
{
    protected readonly CompoundActionParallel Compound;
    internal PanAndTiltAction Parameters {get;}
    protected override string ActionName=>"PanAndTilt";
    internal NativePanTiltRunner(ManipulationSystem m,PanAndTiltAction parameters,int type=0x14):base(m,type,5)
    {
        Parameters=parameters;
        Compound=new CompoundActionParallel(()=>m.Robot.Engine.Timer.SecondsF){SourceLog=SourceLog};
    }
    internal override ActionWatcher? Watcher
    {get=>base.Watcher;set{base.Watcher=value;Compound.Watcher=value;}}
    public override int Init()
    {
        if(!ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        Compound.ClearActions();
        Compound.TimeoutWarningEnabled=TimeoutWarningEnabled; //549C58..5C outer57 -> embeddedCF.
        var p=Parameters;
        var turn=new NativeTurnInPlaceRunner(M,new TurnInPlaceSpec(p.PanAngleRad,p.PanIsAbsolute,p.PanToleranceRad,p.Byte0x126,
            p.HasMaxSpeed,p.MaxSpeedRadPerSec,p.MaxAccelRadPerSec2,p.HasMaxSpeed&&p.MaxAccelRadPerSec2!=0),ScopedOwner){ScopedParentCurrent=()=>ScopedCurrent && !DestructionObserved};
        if(DestructionObserved || !ScopedCurrent){turn.RetireNeverAdmittedTree();return unchecked((int)EngineActionResult.Cancelled);}
        Compound.AddAction(turn,false,false);
        if(DestructionObserved || !ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        float head=p.HeadIsAbsolute?new Radians((float)p.HeadAngleRad).Value:new Radians(M.Robot.Motion.HeadAngleRad+(float)p.HeadAngleRad).Value;
        float speed=p.HasHeadSpeedAccel?BitConverter.UInt32BitsToSingle(p.HeadSpeedAccelWord0):15f;
        float accel=p.HasHeadSpeedAccel?BitConverter.UInt32BitsToSingle(p.HeadSpeedAccelWord1):20f;
        Compound.AddAction(M.Robot.Motion.CreateNativeHeadChild(head,(float)p.HeadToleranceRad,speed,accel,ScopedOwner,()=>ScopedCurrent && !DestructionObserved),false,false);
        if(DestructionObserved || !ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        Compound.SuppressTrackLocking=true;
        uint result=Compound.Update();
        if(DestructionObserved || !ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        return (result|EngineActionResult.Running)==EngineActionResult.Running?0:unchecked((int)result);
    }
    public override uint CheckIfDone()=>ScopedCurrent?Compound.Update():EngineActionResult.Cancelled;
    public override void Prep(){Compound.Prep();base.Prep();}
    public override void WatcherEnding(){Compound.WatcherEnding();base.WatcherEnding();}
}

internal class NativeTurnTowardsPoseRunner : NativePanTiltRunner
{
    private readonly TurnTowardsPoseCompound _pose;
    protected override string ActionName=>"TurnTowardsPose";
    internal NativeTurnTowardsPoseRunner(ManipulationSystem m,Pose3d pose,float maximumTurn,int type=0x2D,uint tracks=5,bool copiedRadians=false)
        :base(m,new TurnTowardsPoseCompound(pose,maximumTurn,copiedRadians),type){_pose=(TurnTowardsPoseCompound)Parameters;RequiredTrackMask=tracks;}
    protected void AssignGoal(Pose3d pose)=>_pose.Pose!.Assign(pose);
    internal bool TurnSkipped=>_pose.Byte0x179;
    internal Pose3d GoalPose=>_pose.Pose!;
    public override int Init()
    {
        using var mutation=M.World.EnterPoseMutation();
        if(!ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        var robot=ScopedOwner??M.Robot.Engine.Robot??throw new InvalidOperationException("MISSING: native TurnPose Robot owner unavailable");
        var main=robot.GetCheckedMainPose(); // borrowed live MAIN; stored relative pose retains this exact parent.
        var calibration=M.Vision.Calibration; // actual Camera retained calibration (API/NV install both write this owner).
        using var relative=new Pose3d("");
        var env=new TurnTowardsPoseEnv(main,M.Robot.Motion.HeadAngleRad,
            pose=>TurnTowardsPose.ComputeHeadAngleToSeePose(calibration,pose,TurnTowardsPoseCompound.SeePoseToleranceRad,out var angle,M.Vision.LogLine,main)==0?angle:null,
            null,pose=>pose.TryWithRespectTo(main,relative)?relative:null,
            M.Vision.LogLine,SourceLog,robot.GetNativeOrigin(robot.CurrentOriginId),M.Robot.Engine.Das.ForceFlushNow);
        uint result=_pose.InitPose(env,out bool build);
        return !ScopedCurrent ? unchecked((int)EngineActionResult.Cancelled) : build?base.Init():unchecked((int)result);
    }
    public override uint CheckIfDone()=>_pose.Byte0x179?EngineActionResult.Success:base.CheckIfDone();
    public override void WatcherEnding(){_pose.Pose?.Dispose();base.WatcherEnding();}
}

internal sealed class NativeWaitForImagesRunner : NativeVisionRunner
{
    private readonly WaitForImagesAction _wait;
    private RetainedSubscription? _subscription;
    protected override string ActionName=>"WaitForImages";
    internal NativeWaitForImagesRunner(ManipulationSystem m,int count,VisionMode mode,uint after):base(m,0x32,0)
    {_wait=new(count,mode,after); TimeoutSeconds=float.MaxValue;} // WaitForImages vtable 0x01021B94 -> 0x0054D0DA returns 0x7F7FFFFF; parent VerifyObject retains its own 30 s timeout.
    internal int Count=>_wait.Count;
    internal int RequiredFrames=>_wait.NumFrames;
    internal VisionMode Mode=>_wait.VisionMode;
    internal bool Subscribed=>_subscription is not null;
    public override int Init()
    {
        if(!ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        _wait.Init();
        var replacement=M.Robot.Engine.AnimationMessages.SubscribeMessage(0x43,true,payload=>
        {if(ScopedCurrent && payload is ProcessedImageReport report)_wait.HandleRobotProcessedImage(report.Timestamp,report.Modes.Select(mode=>(VisionMode)mode).ToArray());});
        var previous=_subscription;_subscription=replacement;previous?.Dispose();
        return 0;
    }
    public override uint CheckIfDone()
    {if(!ScopedCurrent)return EngineActionResult.Cancelled;uint result=_wait.CheckIfDone();if(result==0){_subscription?.Dispose();_subscription=null;}return result;}
    public override void WatcherEnding(){_subscription?.Dispose();_subscription=null;base.WatcherEnding();}
}

internal sealed class NativeVisuallyVerifyNoObjectRunner : NativeVisionRunner
{
    private readonly Pose3d _pose;
    private readonly Vec3 _halfSize;
    private readonly BlockWorldFilter _filter=new();
    private CompoundActionParallel? _position;
    private NativeWaitForImagesRunner? _wait;
    protected override string ActionName=>"VisuallyVerifyNoObjectAtPose";
    internal NativeVisuallyVerifyNoObjectRunner(ManipulationSystem m,Pose3d pose,Vec3 halfSize):base(m,0x30,5)
    {
        _pose=new Pose3d(pose);_halfSize=halfSize;
        _filter.IgnoreFamilies.Add((ObjectFamily)6);
        _filter.Predicates.Add(obj=>obj.LastObservedTimestamp>=M.Robot.CameraSettings.LastProcessedImageTimestamp);
    }
    internal void AddIgnoreId(uint id){if(State!=EngineActionResult.NotStarted)throw new InvalidOperationException("Ignore ID requires NOT_STARTED");_filter.IgnoreIds.Add(id);}
    internal bool Positioning=>_position is not null;
    internal NativeWaitForImagesRunner? Wait=>_wait;
    internal override ActionWatcher? Watcher
    {get=>base.Watcher;set{base.Watcher=value;if(_position is not null)_position.Watcher=value;if(_wait is not null)_wait.Watcher=value;}}
    private void RetireChildren()
    {
        _position?.Prep();_wait?.Prep();
        _wait?.WatcherEnding();_wait=null;
        _position?.WatcherEnding();_position=null;
    }
    public override int Init()
    {
        if(!ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        RetireChildren();
        _position=new CompoundActionParallel(()=>M.Robot.Engine.Timer.SecondsF){SourceLog=SourceLog,SuppressTrackLocking=true};
        _position.AddAction(new NativeTurnTowardsPoseRunner(M,_pose,Radians.Pi){ScopedOwner=ScopedOwner,ScopedParentCurrent=()=>ScopedCurrent && !DestructionObserved},false,false);
        if(DestructionObserved||!ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        _position.AddAction(M.Robot.Motion.CreateNativeLiftChild(CozmoMotion.OutOfFovHeightMm,5f,ScopedOwner,()=>ScopedCurrent && !DestructionObserved),false,false);
        if(DestructionObserved||!ScopedCurrent)return unchecked((int)EngineActionResult.Cancelled);
        _position.Watcher=Watcher;
        _wait=new NativeWaitForImagesRunner(M,10,(VisionMode)1,0){Watcher=Watcher,ScopedOwner=ScopedOwner,ScopedParentCurrent=()=>ScopedCurrent && !DestructionObserved};
        return 0;
    }
    public override uint CheckIfDone()
    {
        if(!ScopedCurrent)return EngineActionResult.Cancelled;
        if(_position is not null)
        {
            uint result=_position.Update();
            if(DestructionObserved||!ScopedCurrent)return EngineActionResult.Cancelled;
            if(result!=0)return result;
            _position.Prep();_position.WatcherEnding();_position=null;
            return EngineActionResult.Running; // distinct positioning-success transition tick.
        }
        if(_wait is null)return 0x03000012;
        uint waited=_wait.Update();
        if(DestructionObserved||!ScopedCurrent)return EngineActionResult.Cancelled;
        using var mutation=M.World.EnterPoseMutation();
        var match=NativeClosestSpatialQuery.Find(M.World,_pose,_halfSize,_filter);
        return match is null?waited:0x0300001D;
    }
    public override void Prep(){_position?.Prep();_wait?.Prep();base.Prep();}
    public override void WatcherEnding(){RetireChildren();_pose.Dispose();base.WatcherEnding();}
}
