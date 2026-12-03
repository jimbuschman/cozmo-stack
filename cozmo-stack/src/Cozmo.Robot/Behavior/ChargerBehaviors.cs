using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot.Behavior;

/// <summary>
/// <c>BehaviorDriveOffCharger</c> (ctor 0x005C0980, <c>IsRunnableInternal</c> 0x005C0B10, <c>InitInternal</c> 0x005C0B18, <c>TransitionToDrivingForward</c> 0x005C0BB8,
/// <c>UpdateInternal</c> 0x005C0DA8; config <c>extraDistanceToDrive_mm</c> 60 freeplay / 45 hiking).
///
/// <b>The gate is robot+0x34A</b>, <c>OnChargerPlatform</c> (<c>SetOnChargerPlatform</c> 0x00511D4C..0x00511D6A: <c>(arg != 0) || robot+0x338</c>), which
/// <c>Sensors.OnChargerPlatform</c> carries; it is not the +0x338 contact flag (<c>Sensors.OnCharger</c>). <c>IsRunnableInternal</c> returns it (0x005C0B10);
/// <c>TransitionToDrivingForward</c> drives only while it is set (0x005C0BF4); <c>UpdateInternal</c> ends the behaviour when it clears.
///
/// <c>InitInternal</c>: the reaction lock, +0x120 = 0, the driving animations when the animation state is 3 (not built), then the state name
/// "WaitForOnTreads" when robot+0x355 is set (the off-treads state) else <c>TransitionToDrivingForward</c> ("DrivingForward"). That transition starts a
/// <c>DriveStraightAction(robot, +0x11C)</c> with <c>StartActing</c> (0x005C0C08..0x005C0C26), +0x11C = <b>96.0f + extraDistanceToDrive_mm</b> in binary32
/// (<c>vadd.f32</c> at 0x005C09E2), and its completion callback (0x005C0E9C) does, only on result 0: <c>BehaviorObjectiveAchieved(4, true)</c> and
/// <c>MoodManager::TriggerEmotionEvent("DriveOffCharger", now)</c>, so the mood event is part of the drive's completion, not something that waits for the robot to be on its treads.
///
/// <c>UpdateInternal</c>: while on the platform, robot+0x355 set means <c>StopActing(false, false)</c> and the state name "WaitForOnTreads"; clear means
/// <c>TransitionToDrivingForward</c> when no action is current (+0x84 == 0); either way it returns 1 (running). Off the platform it returns 1 while an action is
/// current, otherwise it stores the current time at <c>[[robot+0x264]+0x18]+0x44</c> and returns 2 (complete). There is no timeout of the behaviour's own.
/// </summary>
// fidelity: M13-017
public sealed class DriveOffChargerBehavior : ManipulationBehavior
{
    public enum Phase { Idle, Driving, WaitForOnTreads }

    /// <summary>96.0f: the charger's length, 0x42C00000 (0x005C09D4), the constant the drive distance starts from.</summary>
    public static readonly float ChargerLengthMm = BitConverter.Int32BitsToSingle(0x42C00000);
    /// <summary>The <c>BehaviorObjective</c> the completion callback reports: 4 (<c>movs r1,#4</c> at 0x005C0EA8).</summary>
    public const int ObjectiveDriveOffCharger = 4;
    /// <summary>The emotion event the completion callback triggers (the 15-byte literal copied at 0x005C0EBC..0x005C0ED0).</summary>
    public const string EmotionEventName = "DriveOffCharger";

    public DriveOffChargerBehavior(ManipulationSystem m, string id = "DriveOffCharger", double extraDistanceToDriveMm = 60)
        :this(m,id,extraDistanceToDriveMm,m.Robot.Engine.Robot) { }
    internal DriveOffChargerBehavior(ManipulationSystem m,string id,double extraDistanceToDriveMm,EngineRobot? nativeOwner)
        : base(id, "DriveOffCharger", m)
    {
        _nativeOwner=nativeOwner;
        ExtraDistanceMm = extraDistanceToDriveMm;
        SevereNeedsState=()=>m.Robot.Engine.Needs.SevereNeeds.Selected;
        DriveDistanceMm = ChargerLengthMm + (float)extraDistanceToDriveMm;       // Json::Value::asFloat, then vadd.f32 (0x005C09C0..0x005C09E6)
        BindActionCompletionOwner(m.Robot,nativeOwner);
        PushDrivingAnimations=(name,start,loop,end)=>m.Robot.Animations.DrivingAnimations.Push(
            new Animation.DrivingAnimations((AnimationTrigger)start,(AnimationTrigger)loop,(AnimationTrigger)end),name);
        RemoveDrivingAnimations=name=>m.Robot.Engine.InvokeEngineRequest(()=>{m.Robot.Animations.DrivingAnimations.Remove(name);return 0;});
    }

    private readonly EngineRobot? _nativeOwner;
    public double ExtraDistanceMm { get; }
    /// <summary>+0x11C: 96.0f + the config's extra distance, binary32.</summary>
    public float DriveDistanceMm { get; }
    public double DistanceMm => DriveDistanceMm;
    /// <summary>IBehavior +0x120: set after PushDrivingAnimations (0x005C0B50); tested by StopInternal (0x005C0D90..0x005C0DA4).</summary>
    public int DrivingAnimationsFlag { get; private set; }
    /// <summary>Bound to the shared SevereNeeds selected scalar (robot+0x264->AI+0x30->component+0x14).</summary>
    public Func<int>? SevereNeedsState { get; set; }
    /// <summary>Seam for the robot's AI process input at robot+0x24C PushDrivingAnimations(name, triplet).</summary>
    public Action<string, byte, byte, byte>? PushDrivingAnimations { get; set; }
    /// <summary>Seam for RemoveDrivingAnimations (0x008CABCC) invoked from StopInternal when +0x120 is nonzero.</summary>
    public Action<string>? RemoveDrivingAnimations { get; set; }
    public Phase CurrentPhase { get; private set; }
    /// <summary>Terminal action result retained for conformance and callers that need more than phase entry.</summary>
    public ActionResult? DriveResult { get; private set; }
    /// <summary>Whether the behaviour ended on its own (<c>UpdateInternal</c> returned 2) with the robot back on its treads.</summary>
    public bool LeftChargerOnTreads { get; private set; }
    /// <summary>The time <c>UpdateInternal</c> stored at the whiteboard's +0x44 when the robot was off the platform, or null.</summary>
    public double? DroveOffAtSec { get; private set; }

    // the behaviour is alive until UpdateInternal returns 2, whether or not an action is running (it returns 1 while waiting for the treads)
    protected override bool KeepsRunningWithoutAction => true;

    // fidelity: M13-017
    public override bool IsRunnable(BehaviorContext context)=>IsRunnableBase(context)&&IsRunnableInternal(context);
    protected override bool IsRunnableInternal(BehaviorContext context)
    {
        // 0x005C0B10 returns platform byte. C2 only: let a genuine charger
        // restore battery-backed Energy through the warning bracket before
        // spontaneous Freeplay drive-off. Explicit Selection drive-off stays native.
        if(context.Robot.Engine.Robot is { C2BatteryChargeHold:true } owner &&
            owner.NativeBehaviorRuntime?.SelectedActivityId=="Freeplay")return false;
        return context.Robot.Sensors.OnChargerPlatform;
    }
    protected override bool RunnableGate20(BehaviorContext context)=>true; // 0x005C0E4A
    protected override bool RunnableGate24(BehaviorContext context)=>true; // 0x005C0E4E
    protected override bool RunnableGate28(BehaviorContext context)=>false; // 0x005C0E52

    protected override void OnStart()
    {
        // fidelity: M7-014
        // BehaviorDriveOffCharger::InitInternal 0x005C0B1C..0x005C0B2A: SmartDisableReactionsWithLock(own name, table 0x00C672F0).
        Scope.SmartDisableReactionsWithLock(Id, ReactionLockTables.DriveOffCharger);
        DriveResult = null;
        LeftChargerOnTreads = false;
        DroveOffAtSec = null;
        DrivingAnimationsFlag = 0;                                                  // Init clears behavior+0x120 at 0x005C0B30
        // fidelity: M13-017
        // Init 0x005C0B34..0x005C0B50: robot+0x264 -> AI+0x30 -> component+0x14 compared to 3 (SevereNeeds state, not handler animation state). When equal to 3, call the driving handler at robot+0x24C with the behavior name and the ROM triplet (0x97,0x93,0x8F), then set +0x120. Otherwise skip.
        Context.Robot.Engine.InvokeEngineRequest(()=>
        {
            if ((SevereNeedsState?.Invoke()??M.Robot.Engine.Needs.SevereNeeds.Selected) == 3)
            {
                if (PushDrivingAnimations is null)
                    SteppedBehavior.ReportMissing("M13-017 BehaviorDriveOffCharger::InitInternal PushDrivingAnimations join (robot+0x24C, 0x005C0B40..0x005C0B4A): no live AI process input owner is bound; triplet (0x97,0x93,0x8F) is not pushed");
                else
                    PushDrivingAnimations(Id, 0x97, 0x93, 0x8F);
                DrivingAnimationsFlag = 1;                                          // +0x120 set only after Push at 0x005C0B50
            }
            return 0;
        });
        // fidelity: M7-021, M13-017
        // InitInternal 0x005C0B54..0x005C0B8C: robot+0x355 set takes the "WaitForOnTreads" state name (0x005C0B74), else TransitionToDrivingForward.
        if (Context.Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) { SetStateName("WaitForOnTreads"); CurrentPhase = Phase.WaitForOnTreads; }
        else TransitionToDrivingForward();
    }

    /// <summary><c>TransitionToDrivingForward</c> 0x005C0BB8.</summary>
    // fidelity: M13-017
    private void TransitionToDrivingForward()
    {
        SetStateName("DrivingForward");                                              // 0x005C0BE2
        if (!Context.Robot.Sensors.OnChargerPlatform) return;                        // 0x005C0BF4: robot+0x34A
        CurrentPhase = Phase.Driving;
        StartActing(new DriveStraightAction(M,DriveDistanceMm), completed =>
        {
            var r=(ActionResult)completed.Result;
            DriveResult = r;
            OnDriveComplete(r);
        });
    }

    /// <summary>The completion callback 0x005C0E9C: on result 0 only, <c>BehaviorObjectiveAchieved(4, true)</c> then <c>TriggerEmotionEvent("DriveOffCharger", now)</c>.</summary>
    // fidelity: M13-017
    private void OnDriveComplete(ActionResult result)
    {
        if (result != ActionResult.Success) return;                                  // cbnz r0 at 0x005C0EA4
        // EnumToString objective4: 0x0076954C, table0x01033150 -> 0x00C19BAC (CM13-02 adopted row).
        Context.Robot.Engine.ReportBehaviorObjective(ObjectiveDriveOffCharger,"DroveAsIntended",Id);
        Log($"BehaviorObjectiveAchieved({ObjectiveDriveOffCharger}, true)");
        if(_nativeOwner is {} owner && ReferenceEquals(Context.Robot.Engine.Robot,owner) && owner.MoodOwner is {} mood)
        {
            mood.Trigger(EmotionEventName,Context.Robot.Engine.Timer.SecondsF);
            Log("emotion event DriveOffCharger");
        }
        else EmotionEvent(EmotionEventName); // standalone host context only; native ctor always has its owner.
    }

    /// <summary><c>UpdateInternal</c> 0x005C0DA8.</summary>
    // fidelity: M13-017
    protected override void OnUpdate()
    {
        var sensors = Context.Robot.Sensors;
        if (sensors.OnChargerPlatform)                                               // ldrb robot+0x34A (0x005C0DB0)
        {
            if (sensors.OffTreadsState != OffTreadsState.OnTreads)                   // robot+0x355 (0x005C0DB6)
            {
                StopActing();                                                        // IBehavior::StopActing(false, false) 0x005C0DC4, before CancelAction
                CancelAction();                                                      // the host task behind the action
                SetStateName("WaitForOnTreads");                                     // 0x005C0DE0
                CurrentPhase = Phase.WaitForOnTreads;
                return;
            }
            if (!HasCurrentAction) TransitionToDrivingForward();                     // [this+0x84] == 0 (0x005C0E0E..0x005C0E18)
            return;
        }
        if (HasCurrentAction) return;                                                // 0x005C0DF4: still acting, return 1
        // BaseStationTimer::GetCurrentTimeInSeconds -> [[robot+0x264]+0x18]+0x44 (0x005C0DFA..0x005C0E08), then return 2
        double now = _nativeOwner is not null?Context.Robot.Engine.Timer.SecondsF:Context.ClockSec?.Invoke() ?? Clock() / 1000.0;
        DroveOffAtSec = now;
        Context.LastDriveOffChargerSec = (float)now;                                 // [[robot+0x264]+0x18]+0x44: a float (GetCurrentTimeInSeconds), read by IsRunnableBase 0x005BD93C
        LeftChargerOnTreads = sensors.OffTreadsState == OffTreadsState.OnTreads;
        CurrentPhase = Phase.Idle;
        Finish();
    }

    // fidelity: M13-017
    protected override void OnStop(BehaviorStopReason reason)
    {
        // StopInternal 0x005C0D90..0x005C0DA4: when +0x120 is nonzero, forward name + handler through 0x008CABCC (RemoveDrivingAnimations); zero returns. It does not clear the flag.
        if (DrivingAnimationsFlag != 0)
        {
            if (RemoveDrivingAnimations is null)
                SteppedBehavior.ReportMissing("M13-017 BehaviorDriveOffCharger::StopInternal RemoveDrivingAnimations (0x005C0D90..0x005C0DA4, 0x008CABCC/0x004A5818): no live owner bound");
            else
                RemoveDrivingAnimations(Id);
        }
    }
}

/// <summary>
/// <c>BehaviorReactToOnCharger</c> (0x00606C94..; config <c>timeTilSleepAnimation_s</c> 300,
/// <c>timeTilDisconnection_s</c> 330, <c>triggeredFromVoiceCommand</c> for <c>VC_GoToSleep</c>): runnable when the
/// placement strategy activates it, or a caller selects the voice-command variant. The behavior itself
/// returns true from IsRunnableInternal (0x00606C90). <c>InitInternal</c> pushes the idle animation 0x23F (none) and plays 0x189
/// <see cref="AnimationTrigger.PlacedOnCharger"/> with <c>TriggerLiftSafeAnimationAction</c>; then it stays until
/// receipt of CancelIdleTimeout. Init broadcasts GoingToSleep and arms the Robot idle deadlines.
/// The host replacement for PauseManager sends cancel when a qualifying reaction takes over.
/// </summary>
public sealed class ReactToOnChargerBehavior : SteppedBehavior
{
    private Action? _completionLease;
    private Action? _cancelHandler;
    private long _generation;
    protected override IDisposable? EnterHostExecutionOwner(BehaviorContext? context) => context?.Robot.Engine.EnterSynchronousOwner();
    protected override void HostRunStarting() => Interlocked.Increment(ref _generation);
    protected override long CaptureHostExecutionVersion() => Interlocked.Read(ref _generation);
    protected override bool HostExecutionVersionCurrent(long version) => Interlocked.Read(ref _generation) == version;
    protected override bool HostStopContinuationCurrent(long version) => Interlocked.Read(ref _generation) == unchecked(version + 1);
    public enum Phase { Idle, PlayingReaction, WaitingOnCharger, SleepAnnounced, DisconnectAnnounced }

    public ReactToOnChargerBehavior(string id = "ReactToOnCharger", double timeTilSleepAnimationSec = 300, double timeTilDisconnectionSec = 330, bool triggeredFromVoiceCommand = false)
        : base(id, "ReactToOnCharger")
    {
        TimeTilSleepSec = timeTilSleepAnimationSec; TimeTilDisconnectionSec = timeTilDisconnectionSec; TriggeredFromVoiceCommand = triggeredFromVoiceCommand;
    }

    internal static ReactToOnChargerBehavior FromConfig(System.Text.Json.JsonElement json)
    {
        // 0x00606A2A..0x00606A44 defaults, then the three optional reads at
        // 0x00606A80, 0x00606AFE, and 0x00606B7E.
        return new(BehaviorConfigLoader.ExtractIdFromConfig(json).ToString(),
            json.TryGetProperty("timeTilSleepAnimation_s", out var sleep) ? sleep.GetSingle() : -1f,
            json.TryGetProperty("timeTilDisconnection_s", out var disconnect) ? disconnect.GetSingle() : 0f,
            json.TryGetProperty("triggeredFromVoiceCommand", out var voice) && voice.GetBoolean());
    }

    public double TimeTilSleepSec { get; }
    public double TimeTilDisconnectionSec { get; }
    public bool TriggeredFromVoiceCommand { get; }
    /// <summary>For the voice-command variant: set when the command arrives (this stack has no voice pipeline; tests and tools set it).</summary>
    public bool Requested { get; set; }
    public Phase CurrentPhase { get; private set; }
    public IReadOnlyList<string> Broadcasts => _broadcasts;
    private readonly List<string> _broadcasts = new();
    private bool _cancelled;
    private EngineRobot? _messageOwner;

    protected override bool KeepsRunningWithoutAction => true;

    // Native vtable address point 0x0102C0B0: +0x20/+0x24/+0x28 point
    // to 0x00606E8C/0x00606E90/0x00606E94. Each returns true.
    protected override bool RunnableGate20(BehaviorContext context) => true;
    protected override bool RunnableGate24(BehaviorContext context) => true;
    protected override bool RunnableGate28(BehaviorContext context) => true;

    // BehaviorReactToOnCharger::IsRunnableInternal (0x00606C90) returns true.
    protected override bool IsRunnableInternal(BehaviorContext context) => true;

    protected override void OnStart()
    {
        // fidelity: M7-014
        // BehaviorReactToOnCharger::InitInternal 0x00606C9C..0x00606CB0: SmartDisableReactionsWithLock(own name, table 0x00C74182), first.
        long epoch = CaptureHostExecutionVersion();
        bool Current() => EngineRunning && HostExecutionVersionCurrent(epoch);
        if (!Scope.SmartDisableReactionsWithLockGuarded(Id, ReactionLockTables.ReactToOnCharger, Current)) return;
        Requested = false;
        _broadcasts.Clear();
        _cancelled = false;
        _messageOwner = Context.Robot.Engine.Robot;
        _cancelHandler = () =>
        {
            using var owner = Context.Robot.Engine.EnterSynchronousOwner();
            if (Current()) _cancelled = true;
        };
        if (_messageOwner is { } owner) owner.CancelIdleTimeoutDelivered += _cancelHandler;
        CurrentPhase = Phase.PlayingReaction;
        // 0x00606CB4..0x00606CBE broadcasts the configured bool before the idle push,
        // animation admission, disconnect reason and StartIdleTimeout.
        if (_messageOwner is { HasExternalInterface: true } sleepOwner)
            sleepOwner.Engine.BroadcastGoingToSleep(sleepOwner, Context.Robot, TriggeredFromVoiceCommand);
        if (!Current()) return;
        var scheduler = Context.Robot.Animations.Scheduler;
        // 0x004D75D4..0x004D7606 initializes "Behavior_". 0x005BE44C..0x005BE464
        // prepends it to the behavior name, and 0x005BE478 records idle ownership.
        string idleOwner = "Behavior_" + Id;
        if (!Scope.SmartPushIdleAnimationGuarded(() => scheduler.PushIdleAnimation((AnimationTrigger)0x23F, idleOwner),
            () => scheduler.RemoveIdleAnimation(idleOwner, Context.Robot.Engine.Timer.TimeStampMs), Current)) return;
        _completionLease = AcquireActionCompletionOwner(Context.Robot);
        StartActing(new Animation.TriggerLiftSafeAnimationAction(Context.Robot, new(AnimationTrigger.PlacedOnCharger, 1, true, 0, 60f, false)), _ => { }, Current);
        if (!Current()) return;
        Context.Robot.Engine.Rcm.Reason = RobotDisconnectReason.SleepPlacedOnCharger;
        if (_messageOwner is { } robot) robot.Idle.Start((float)TimeTilSleepSec, (float)TimeTilDisconnectionSec,chargerAutomatic:!TriggeredFromVoiceCommand);
        else ReportMissing("M7-019 StartIdleTimeout 0x53 has no engine robot recipient");
    }

    // 0x00606E70..0x00606E7C latches only game tag 0x54.
    // 0x00606E5C..0x00606E6E consumes that latch. ChargerEvent(false) leaves it alone.
    protected override void OnUpdate()
    {
        if (_cancelled) { _cancelled = false; Finish(); }
    }

    protected override void OnStop(BehaviorStopReason reason)
    {
        Interlocked.Increment(ref _generation);
        if (_messageOwner is { } owner && _cancelHandler is { } handler) owner.CancelIdleTimeoutDelivered -= handler;
        _cancelHandler = null;
        _messageOwner = null;
        _completionLease?.Invoke(); _completionLease = null;
        _cancelled = false;
        CurrentPhase = Phase.Idle;
    }
}

/// <summary>
/// Historical/custom adapter wrapping <see cref="MountChargerAction"/> for manual callers and tools.
/// Its retained default ID and class label are <c>DockingTestSimple</c>; this is not the recovered native
/// developer-test state machine (M7-022). Runnable with a located charger while the robot is not on it.
/// </summary>
public sealed class MountChargerBehavior : ManipulationBehavior
{
    public MountChargerBehavior(ManipulationSystem m, string id = "DockingTestSimple") : base(id, "DockingTestSimple", m) { }
    public ActionResult? Result { get; private set; }

    protected override bool IsRunnableInternal(BehaviorContext context) =>
        !context.Robot.Sensors.OnCharger && M.World.GetLocatedObjectById(ChargerGeometry.ObjectId) is not null;

    protected override void OnStart()
    {
        ReportMissing("M7-022 native DockingTestSimple developer-test body remains excluded/unrecovered; this selected behavior is the historical/custom MountCharger adapter");
        Scope.DisableReactions();
        var act = new MountChargerAction(M, ChargerGeometry.ObjectId);
        RunAction("MountChargerAction", act.RunAsync, r => { foreach (var l in act.Trace) Log("  " + l); Result = r; Finish(); });
    }
}
