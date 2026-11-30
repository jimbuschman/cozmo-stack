using Cozmo.Robot.Animation;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot.Behavior;

/// <summary>
/// <c>BehaviorReactToCliff</c> (constructor 0x00604CD0 .. StopInternal 0x006053FC), the class the shipped map runs for
/// <c>ReactionTrigger.CliffDetected</c>. The state machine, from the gap pass (R-BEH2 M7 gap1, section 5.1) and the pre-extraction
/// check, in the engine's order:
/// <list type="bullet">
/// <item>fields: +0x11C u32 state, +0x120 u8 react-now, +0x121 u8 copy of the detected byte, +0x122 u16 saved cliff-detect threshold,
/// +0x124 u8 quit flag, +0x125 u8 finish flag; <c>IBehavior+0xD9</c> is the config key <c>alwaysStreamline</c> (0x005BC200..0x005BC21E; absent from
/// <c>reactToCliff.json</c>, so false) and <c>IBehavior+0xD8</c> the hard-spark flag <c>Init</c> computes (0x005BCCAA..0x005BCCC2);</item>
/// <item><c>InitInternal</c> 0x00604D50: the mood event <c>"CliffReact"</c>, the lock table 0x00C73746, then a switch on +0x11C: 0 saves the threshold, builds
/// a <c>WaitForLambdaAction</c> (timeout FLT_MAX) and starts it with <c>TransitionToPlayingStopReaction</c> or, when
/// <c>[[[robot+0x264]+0x30]+0x14] &lt; 2</c>, <c>TransitionToPlayingCliffReaction</c>; 1 sets +0x120 and calls <c>TransitionToPlayingCliffReaction</c>;
/// any other value is the error <c>"BehaviorReactToCliff.Init.InvalidState"</c> and returns 1;</item>
/// <item><c>TransitionToPlayingStopReaction</c> 0x00604F64, <c>TransitionToPlayingCliffReaction</c> 0x006050F0, <c>TransitionToBackingUp</c> 0x00605318,
/// <c>SendFinishedReactToCliffMessage</c> 0x006052BC, <c>UpdateInternal</c> 0x00605408, <c>StopInternal</c> 0x006053FC,
/// <c>HandleWhileRunning</c> 0x00605580, <c>HandleWhileNotRunning</c> 0x0060541C.</item>
/// </list>
/// The configured native instance reads the live severe-need owner, queues real native actions and broadcasts
/// RobotCliffEventFinished. The public unbound constructor retains the optional test/host drive seam.
/// </summary>
// fidelity: M7-019, M7-021
public sealed partial class ReactToCliffBehavior : SteppedBehavior
{
    private long _generation;
    private bool _c2RetreatStarted;
    protected override IDisposable? EnterHostExecutionOwner(BehaviorContext? context) => context?.Robot.Engine.EnterSynchronousOwner();
    protected override void HostRunStarting() => Interlocked.Increment(ref _generation);
    protected override long CaptureHostExecutionVersion() => Interlocked.Read(ref _generation);
    protected override bool HostExecutionVersionCurrent(long version) => Interlocked.Read(ref _generation) == version && (_physical?.Current??true);
    protected override bool HostStopContinuationCurrent(long version) => Interlocked.Read(ref _generation) == unchecked(version + 1);
    /// <summary>The cliff animation's timeout, 60.0f (<c>movt r0,#0x4270</c> 0x00604FD4; 0x42700000).</summary>
    public static readonly float AnimationTimeout = BitConverter.Int32BitsToSingle(0x42700000);
    /// <summary>The stop reaction's wait-for-lambda timeout, 0.55f (<c>movw r3,#0xcccd</c> 0x00605026, <c>movt r3,#0x3f0c</c> 0x0060502C: 0x3F0CCCCD).</summary>
    public static readonly float StopWaitTimeout = BitConverter.Int32BitsToSingle(0x3F0CCCCD);
    /// <summary>The back-up distance, -60.0f (<c>movt r2,#0xc270</c> 0x00605340: 0xC2700000).</summary>
    public static readonly float BackUpDistanceMm = BitConverter.Int32BitsToSingle(unchecked((int)0xC2700000));
    /// <summary>The back-up speed, 100.0f (<c>movt r3,#0x42c8</c> 0x00605346: 0x42C80000).</summary>
    public static readonly float BackUpSpeedMmps = BitConverter.Int32BitsToSingle(0x42C80000);
    /// <summary>The wait-for-lambda timeout of Init's state 0, FLT_MAX (<c>movt r3,#0x7f7f</c> 0x00604E08: 0x7F7FFFFF).</summary>
    public static readonly float InitWaitTimeout = BitConverter.Int32BitsToSingle(0x7F7FFFFF);
    /// <summary>The emotion event Init triggers (literal at 0x00604D5C).</summary>
    public const string EmotionEventName = "CliffReact";
    /// <summary><c>BehaviorObjective</c> 0x1C, ReactedToCliff (<c>b.w</c> to <c>BehaviorObjectiveAchieved</c>, r1 = 0x1C, 0x006053A0).</summary>
    public const int ObjectiveReactedToCliff = 0x1C;
    /// <summary>The tags the constructor subscribes (table 0x00C73740, u16): CliffEvent 0x22, RobotStopped 0x34, ChargerEvent 0x39.</summary>
    public static readonly int[] SubscribedTags = { 0x22, 0x34, 0x39 };

    private volatile uint _state;            // +0x11C
    private volatile byte _reactNow;         // +0x120
    private volatile byte _cliffDetected;    // +0x121
    private ushort _savedThreshold;          // +0x122
    private volatile byte _quit;             // +0x124
    private volatile byte _finish;           // +0x125
    private CozmoRobot? _robot;
    private CancellationTokenSource? _driveCancel;
    private long _c2CliffEpisode;
    internal void AdoptC2CliffEpisode(long episode) => _c2CliffEpisode = episode;

    public ReactToCliffBehavior(CozmoRobot? robot = null, string id = "ReactToCliff") : base(id, "ReactToCliff")
    {
        if (robot is not null) Attach(robot);
    }

    /// <summary>IBehavior +0xD9, the config key <c>alwaysStreamline</c> (0x005BC200..0x005BC21E): false when the key is absent, as it is in the shipped config.</summary>
    public bool AlwaysStreamline { get; init; }

    /// <summary>+0x11C: the state HandleWhileNotRunning leaves for Init (0 or 1).</summary>
    public uint State => _state;
    /// <summary>+0x120.</summary>
    public bool ReactNow => _reactNow != 0;
    /// <summary>+0x121.</summary>
    public byte CliffDetectedCopy => _cliffDetected;
    /// <summary>+0x122: the cliff-detect threshold Init saved.</summary>
    public ushort SavedThreshold => _savedThreshold;
    /// <summary>+0x124.</summary>
    public bool QuitDueToSuspiciousCliff => _quit != 0;
    /// <summary>+0x125.</summary>
    public bool FinishRequested => _finish != 0;

    /// <summary>
    /// <c>DriveStraightAction(robot, distance, speed, shouldPlayAnimation = true)</c> (M13, <c>TransitionToBackingUp</c> 0x0060534E): runs the drive and returns when
    /// it ends, whatever its result (the completion callback runs for any result). This legacy seam is only for unbound
    /// instances; the configured native instance constructs the real DriveStraightAction with shouldPlayAnimation=true.
    /// </summary>
    public Func<float, float, CancellationToken, Task>? DriveStraight { get; set; }

    /// <summary>The empty host report queued at Broadcast 0x006052DA (Size 0x00711F76).</summary>
    public event Action? RobotCliffEventFinished;
    internal event Action? RobotCliffEventFinishedInternal;

    /// <summary>Subscribes the constructor's tags: CliffEvent (0x22) and RobotStopped (0x34). ChargerEvent (0x39) has no broadcaster in this stack.</summary>
    public void Attach(CozmoRobot robot)
    {
        _robot = robot;
        Action<CliffReport> cliff=r=>{if(_physical?.CanRun??true)HandleCliffEvent((byte)r.Sensors);};
        Action stopped=()=>{if(_physical?.CanRun??true)HandleRobotStopped();};
        Action<bool> charger=value=>{if(_physical?.CanRun??true)HandleChargerEvent(value);};
        robot.Sensors.CliffDetectedInternal+=cliff;robot.Sensors.RobotStoppedInternal+=stopped;robot.Sensors.ChargerEventInternal+=charger;
        _detachPhysicalSignals+=()=>{robot.Sensors.CliffDetectedInternal-=cliff;robot.Sensors.RobotStoppedInternal-=stopped;robot.Sensors.ChargerEventInternal-=charger;};
    }

    // BehaviorReactToCliff vptr+0x20 (0x0102BC10) resolves to the base false body 0x005BF04C.
    protected override bool RunnableGate20(BehaviorContext context) => false;
    // 0x0102BC14/18 -> 0x0059EC12 (false), 0x00605676 (true).
    protected override bool RunnableGate24(BehaviorContext context) => false;
    protected override bool RunnableGate28(BehaviorContext context) => true;

    /// <summary><c>IsRunnableInternal</c> 0x00604D4C: <c>movs r0,#1</c>.</summary>
    protected override bool IsRunnableInternal(BehaviorContext context) => true;

    /// <summary>
    /// UpdateInternal polls +0x125 with no action in flight (the base returns Complete only with no action; a class with a pending drive stays alive).
    /// </summary>
    protected override bool KeepsRunningWithoutAction => HasCurrentAction;

    private void EngineLog(string line) => (_robot ?? Context?.Robot)?.Engine.Log(line);

    // ------------------------------------------------------------------ events

    /// <summary>
    /// A CliffEvent (tag 0x22) with the byte at <c>CliffEvent+4</c>. Not running: <c>HandleWhileNotRunning</c> 0x0060541C (detected 0 or +0x124 set: nothing;
    /// otherwise the warning <c>"BehaviorReactToCliff.CliffWithoutStop"</c>, +0x120 = 1, +0x121 = detected, +0x11C = 1). Running: <c>HandleWhileRunning</c>
    /// 0x00605580 (detected non-zero and +0x120 clear: the debug line <c>"BehaviorReactToCliff.GotCliff"</c> and +0x121 = detected, +0x120 = 1).
    /// </summary>
    public void HandleCliffEvent(byte detected)
    {
        if (!EngineRunning)
        {
            if (detected == 0 || _quit != 0) return;
            string warn = "warning: BehaviorReactToCliff.CliffWithoutStop: Got a cliff event but stop isn't running, skipping straight to cliff react (bad latency?)";
            Log(warn);
            (_robot ?? Context?.Robot)?.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "BehaviorReactToCliff.CliffWithoutStop", "Got a cliff event but stop isn't running, skipping straight to cliff react (bad latency?)");
            _reactNow = 1;
            _cliffDetected = detected;
            _state = 1;
            return;
        }
        if (detected != 0 && _reactNow == 0)
        {
            string dbg = "debug: BehaviorReactToCliff.GotCliff: Got cliff event while running";
            Log(dbg);
            (_robot ?? Context?.Robot)?.Engine.EmitSourceLog(EngineLogLevel.Debug, null, "BehaviorReactToCliff.GotCliff", "Got cliff event while running");
            _cliffDetected = detected;
            _reactNow = 1;
        }
    }

    /// <summary>RobotStopped (tag 0x34), not running: +0x11C = 0 and +0x124 = 0 (0x0060541C dispatch). While running the tag is ignored (0x00605580).</summary>
    public void HandleRobotStopped()
    {
        if (EngineRunning) return;
        _state = 0;
        _quit = 0;
    }

    /// <summary>ChargerEvent (tag 0x39): while running, a non-zero <c>onCharger</c> sets +0x125 (0x006055EA..0x006055F0). Not running: nothing.</summary>
    public void HandleChargerEvent(bool onCharger)
    {
        if (!EngineRunning) return;
        if (onCharger) _finish = 1;
    }

    // ------------------------------------------------------------------ InitInternal

    /// <summary>
    /// <c>[[[robot+0x264]+0x30]+0x14]</c> (0x00605176, 0x00604DDE): the SevereNeedsComponent's single current severe <c>NeedId</c> (Repair 0, Energy 1, Play 2,
    /// Count 3 = none). Reads the shared mutable owner; a null from the optional override represents3.
    /// </summary>
    private int SevereNeedValue()
    {
        var seam = Context.AiExpressedNeedValue;
        var value=seam is {} read?read():(Context.Needs??Context.Robot.Engine.Needs).SevereNeeds.SelectedNeed;
        return value is {} need?(int)need:3;
    }

    protected override void OnStart()
    {
        long version=CaptureHostExecutionVersion();
        _c2CliffEpisode = _physical?.Robot.C2CliffReactionStarted() ?? 0;
        _c2RetreatStarted = false;
        // 0x00604D6A..0x00604D84: MoodManager::TriggerEmotionEvent(robot+0x440, "CliffReact", MoodManager::GetCurrentTimeInSeconds())
        Context.Mood?.Trigger(EmotionEventName, Clock() / 1000.0);
        if(!HostExecutionVersionCurrent(version))return;
        // 0x00604DA0: IBehavior::SmartDisableReactionsWithLock(own name, table 0x00C73746)
        Scope.SmartDisableReactionsWithLock(Id, ReactionLockTables.ReactToCliff);
        if(!HostExecutionVersionCurrent(version))return;
        InitSwitch();
    }

    /// <summary>The switch on +0x11C of <c>InitInternal</c> (0x00604DAE..0x00604E82).</summary>
    private void InitSwitch()
    {
        switch (_state)
        {
            case 0:
            {
                _savedThreshold = Context.Robot.Sensors.CliffDetectThreshold;                  // this+0x122 = [[robot+0x288]+0xC]
                long version=CaptureHostExecutionVersion();int sev = SevereNeedValue();
                if(!HostExecutionVersionCurrent(version))break;
                if(_physical is not null){NativeCliffWait(sev);break;}
                // StartActing<ReactToCliff>(WaitForLambdaAction($_0, FLT_MAX), sev >= 2 ? StopReaction : CliffReaction)  (0x00604DEC, 0x00604E10, 0x00604E82)
                WaitUntil(InitWaitLambda, InitWaitTimeout,
                          _ => { if (sev >= 2) TransitionToPlayingStopReaction(); else TransitionToPlayingCliffReaction(); },
                          "the robot to stop moving (BehaviorReactToCliff lambda $_0)");
                break;
            }
            case 1:
                _reactNow = 1;                                                                  // 0x00604DAE..0x00604DBC
                TransitionToPlayingCliffReaction();
                break;
            default:
            {
                string err = "error: BehaviorReactToCliff.Init.InvalidState: Init called with invalid state";
                Log(err);
                (_robot ?? Context?.Robot)?.Engine.EmitSourceLog(EngineLogLevel.Error, null, "BehaviorReactToCliff.Init.InvalidState", "Init called with invalid state");
                InitFailed = true;                                                              // returns 1
                break;
            }
        }
    }

    /// <summary>
    /// Lambda <c>$_0</c> (invoke 0x006056B8): false while <c>[[robot+0x254]+0xC]</c> is non-zero (the movement component's byte MC+0xC, which M4 names
    /// "body moving"); else true when the saved threshold still equals <c>[[robot+0x288]+0xC]</c>; else the Info event
    /// <c>"BehaviorReactToCliff.QuittingDueToSuspiciousCliff"</c> (channel Behaviors, empty format), +0x124 = 1 and true.
    /// </summary>
    private bool InitWaitLambda()
    {
        long version=CaptureHostExecutionVersion();
        var robot = Context.Robot;
        if (robot.Motion.BodyMoving) return false;                                              // 0x006056C0
        if (_savedThreshold == robot.Sensors.CliffDetectThreshold) return true;                 // 0x006056CE..0x006056D4
        string info = "info: [Behaviors] BehaviorReactToCliff.QuittingDueToSuspiciousCliff";
        Log(info);
        (_robot ?? Context?.Robot)?.Engine.EmitSourceLog(EngineLogLevel.Info, "Behaviors", "BehaviorReactToCliff.QuittingDueToSuspiciousCliff", "");
        if(!HostExecutionVersionCurrent(version))return true;
        _quit = 1;                                                                              // 0x00605718
        return true;
    }

    // ------------------------------------------------------------------ the transitions

    /// <summary>
    /// <c>TransitionToPlayingStopReaction</c> 0x00604F64: the state-name helper with <c>"PlayingStopReaction"</c> (0x00604F90); +0x124 set: only
    /// <c>SendFinishedReactToCliffMessage</c> (0x00604FA2); else a <c>CompoundActionParallel</c> of
    /// <c>TriggerLiftSafeAnimationAction(robot, 0x19E ReactToCliffDetectorStop, 1, true, 0, 60.0f, false)</c> (<c>AddAction(.., false, false)</c>) and
    /// <c>WaitForLambdaAction(robot, $_1 = +0x120, 0.55f)</c> (<c>AddAction(.., true, false)</c>), started with <c>TransitionToPlayingCliffReaction</c>.
    /// </summary>
    private void TransitionToPlayingStopReaction()
    {
        long version=CaptureHostExecutionVersion();
        SetStateName("PlayingStopReaction");
        if(!HostExecutionVersionCurrent(version))return;
        if (_quit != 0)
        {
            SendFinishedReactToCliffMessage();
            return;
        }
        if(_physical is not null){NativeCliffStopAnimation();return;}
        var compound = StartParallel(2, TransitionToPlayingCliffReaction);
        if (compound is null) return;
        RunTriggerAction(0, AnimationTrigger.ReactToCliffDetectorStop, o => compound.ChildDone(o), AnimationTrack.None, AnimationTimeout, numLoops: 1, liftSafe: true);
        WaitUntilInParallel(compound, () => _reactNow != 0, StopWaitTimeout, ignoreFailure: true);   // lambda $_1 (0x0060586A..0x00605870)
    }

    /// <summary>
    /// <c>TransitionToPlayingCliffReaction</c> 0x006050F0: the helper with <c>"PlayingCliffReaction"</c> (0x00605110); <c>+0xD9</c> (alwaysStreamline) or
    /// <c>+0xD8</c> (hard spark) non-zero: <c>TransitionToBackingUp</c> at once (0x00605132); else the DAS event <c>robot.cliff_detected</c> and a
    /// <c>TriggerLiftSafeAnimationAction(robot, trigger, 1, true, 0, 60.0f, false)</c>, <c>trigger</c> = 0x13D when the severe-need value is 0, 0x131 when 1, else
    /// 0x19D (0x0060518E, 0x0060519A, 0x006051A2), completed by <c>TransitionToBackingUp</c>.
    /// </summary>
    private void TransitionToPlayingCliffReaction()
    {
        long version=CaptureHostExecutionVersion();
        SetStateName("PlayingCliffReaction");
        if(!HostExecutionVersionCurrent(version))return;
        if (AlwaysStreamline || SparkDisabled)
        {
            TransitionToBackingUp();
            return;
        }
        Log("DAS robot.cliff_detected");
        if(!HostExecutionVersionCurrent(version))return;
        Context.Robot.Engine.EmitSourceLog(EngineLogLevel.Event,null,"robot.cliff_detected",""); //60513A..60514A
        if(!HostExecutionVersionCurrent(version))return;
        int sev = SevereNeedValue();
        if(!HostExecutionVersionCurrent(version))return;
        var trigger = sev == 0 ? AnimationTrigger.NeedsSevereLowRepairCliffReact
                    : sev == 1 ? AnimationTrigger.NeedsSevereLowEnergyCliffReact
                    : AnimationTrigger.ReactToCliff;
        if(_physical is not null){NativeCliffReactionAnimation(trigger);return;}
        int handle = StartActing();
        if (handle == 0) return;
        RunTriggerAction(handle, trigger, _ => TransitionToBackingUp(), AnimationTrack.None, AnimationTimeout, numLoops: 1, liftSafe: true);
    }

    /// <summary>
    /// <c>TransitionToBackingUp</c> 0x00605318: when <c>[[robot+0x288]+5]</c> is non-zero (the cliff-detected-by-event byte), a
    /// <c>DriveStraightAction(robot, -60.0f, 100.0f, true)</c> with <c>SendFinishedReactToCliffMessage</c> as its completion (lambda $_2); else
    /// <c>SendFinishedReactToCliffMessage</c> and then <c>BehaviorObjectiveAchieved(0x1C, true)</c> (0x006053A0). The objective is only on the no-back-up branch.
    /// </summary>
    private void TransitionToBackingUp()
    {
        _c2RetreatStarted = true;
        if (_physical is { } native && native.Robot.Engine.Options.C2.CliffHoldStill)
        {
            long version = CaptureHostExecutionVersion();
            native.Robot.C2CliffReactionDecision(native.M.Robot, _c2CliffEpisode, "native retreat decision");
            if (!HostExecutionVersionCurrent(version) || !native.CanRun || !EngineRunning) return;
        }
        if (Context.Robot.Sensors.CliffDetectedByEvent)                                          // 0x0060532E ldrb r0,[r0,#5]
        {
            if(_physical is not null){NativeCliffBackUp();return;}
            // Unbound instances only: the factory's configured instance always has _physical and takes
            // NativeCliffBackUp above (CliffSparkBehaviorGapsTests.ProductionCliffAndPickupReactionsAreNativeBound).
            if (DriveStraight is not { } drive)
            {
                ReportMissing("ReactToCliff::TransitionToBackingUp DriveStraightAction(robot, -60.0f, 100.0f, true) (0x0060534E): M13's DriveStraightAction is not attached (DriveStraight seam); the drive and the RobotCliffEventFinished that follows it are not sent");
                Log("MISSING: DriveStraightAction is not attached; no back-up drive");
                return;
            }
            int handle = StartActing();
            if (handle == 0) return;
            int epoch = CallbackEpoch;
            var cts = _driveCancel = new CancellationTokenSource();
            Log($"start DriveStraightAction({BackUpDistanceMm:F1} mm, {BackUpSpeedMmps:F1} mm/s)");
            ObserveAsyncWork(RunAsyncAction(() => drive(BackUpDistanceMm, BackUpSpeedMmps, cts.Token)).ContinueWith(t =>
            {
                Post(() =>
                {
                    ActingEnded(handle);
                    if (ReferenceEquals(_driveCancel, cts)) _driveCancel = null;
                    if (CallbackMayRun(epoch)) SendFinishedReactToCliffMessage();               // lambda $_2 (0x006058DA)
                });
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
            return;
        }
        long runEpoch = CaptureHostExecutionVersion();
        SendFinishedReactToCliffMessage();
        if (!EngineRunning || !HostExecutionVersionCurrent(runEpoch)) return;
        Log($"BehaviorObjectiveAchieved(0x{ObjectiveReactedToCliff:X}, true)");
        if (!EngineRunning || !HostExecutionVersionCurrent(runEpoch)) return;
        Context.Robot.Engine.ReportBehaviorObjective(ObjectiveReactedToCliff, "ReactedToCliff", Id);
    }

    /// <summary>SendFinishedReactToCliffMessage 0x006052BC: queue the empty host report before the local seam.</summary>
    private void SendFinishedReactToCliffMessage()
    {
        long version=CaptureHostExecutionVersion();
        Log("broadcast RobotCliffEventFinished");
        if(!HostExecutionVersionCurrent(version))return;
        var engine=(_robot??Context?.Robot)?.Engine;
        if(engine is not null)engine.ReportCliffEventFinished(RobotCliffEventFinished);
        else ReportMissing("M7-019 RobotCliffEventFinished 0x006052DA: no attached engine host FIFO");
        RobotCliffEventFinishedInternal?.Invoke();
    }

    /// <summary><c>UpdateInternal</c> 0x00605408: +0x125 set: cleared and the behaviour ends (returns 2); else the base <c>IBehavior::UpdateInternal</c> (tail call 0x00605418).</summary>
    protected override void OnUpdate()
    {
        // C2:cliff-tipover (session 9 K1). The engine waits for the reaction
        // animation (0x00605170..0x006051BC) before its -60 mm retreat
        // (0x00605318..0x0060536C). Advance that same decision once the stop
        // is confirmed, both front sensors alone see a cliff, and the body
        // is stationary and still supported. Never override actual pickup/falling.
        if (_finish == 0 && !_c2RetreatStarted && _quit == 0 && _physical is { } tip &&
            tip.Robot.Engine.Options.C2.CliffTipover && tip.Robot.C2CliffHoldActive &&
            tip.M.Robot.Sensors.CliffDetectedByEvent &&
            tip.Robot.C2FrontStopConfirmed(_c2CliffEpisode) &&
            // Only advance an already admitted stop/reaction animation. The
            // 0x006056B8..0x00605718 suspicious-cliff wait must finish first.
            OwnedRunner is (CompoundActionParallel or TriggerLiftSafeAnimationAction) &&
            tip.M.Robot.Sensors.OffTreadsState == OffTreadsState.OnTreads &&
            !tip.M.Robot.Sensors.PickedUp && !tip.M.Robot.Sensors.Falling && !tip.M.Robot.Motion.BodyMoving)
        {
            long version = CaptureHostExecutionVersion();
            _c2RetreatStarted = true;
            StopActing(); // 0x005BD34C: cancel the current reaction action without its callback.
            if (!HostExecutionVersionCurrent(version) || !EngineRunning || !tip.CanRun) return;
            tip.Robot.Engine.EmitStackLog($"{CozmoC2Settings.CliffTipoverName}: advancing native front-cliff retreat before reaction animation");
            if (!HostExecutionVersionCurrent(version) || !EngineRunning || !tip.CanRun) return;
            TransitionToBackingUp();
            return;
        }
        if (_finish == 0) return;
        _finish = 0;
        Finish();
    }

    /// <summary><c>StopInternal</c> 0x006053FC: +0x11C = 0 and the halfword at +0x120 = 0 (+0x120 and +0x121). +0x122, +0x124 and +0x125 are left.</summary>
    protected override void OnStop(BehaviorStopReason reason)
    {
        Interlocked.Increment(ref _generation);
        var drive = _driveCancel; _driveCancel = null;
        _state = 0;
        _reactNow = 0;
        _cliffDetected = 0;
        if (_physical is { } native)
            native.Robot.C2CliffReactionDecision(native.M.Robot, _c2CliffEpisode, "native cliff reaction stopped");
        drive?.Cancel();
    }
}

/// <summary>
/// <c>BehaviorReactToPickup</c> (constructor 0x00607724, <c>InitInternal</c> 0x0060775E, <c>UpdateInternal</c> 0x00607BA8..0x00607CC5,
/// <c>StartAnim</c> 0x00607820..0x00607B98), the class the shipped map runs for <c>ReactionTrigger.RobotPickedUp</c>. <c>IsRunnableInternal</c>
/// 0x0060774C is <c>movs r0,#1</c> and <c>StopInternal</c> 0x00607D9C is a bare <c>bx lr</c>.
/// <list type="bullet">
/// <item><b>Fields:</b> +0x11C is a single-precision retry deadline (0.0f from the constructor), +0x120 a double retry scale (1.0 from the constructor
/// and <c>InitInternal</c>; <c>InitInternal</c> does not reset +0x11C).</item>
/// <item><b>InitInternal:</b> reset +0x120, a <c>WaitAction(0.5f)</c> started with <c>StartActing(action, StartAnim)</c> (0x00607764..0x00607780); returns 0.</item>
/// <item><b>UpdateInternal</b>, in order: +0x84 (an action in flight) returns 1; <c>robot+0x355 != 1</c> (<c>InAir</c>) returns 2; <c>robot+0x338</c> non-zero logs
/// <c>"BehaviorReactToPickup.OnCharger"</c> and returns 2; then <c>now &gt; +0x11C</c> (strict, float) or return 1; then cliff sensor 0
/// (<c>GetCliffDataRaw(0)</c>, <c>CliffSensorComponent+0xE</c>): <c>raw &gt;&gt; 4 &lt;= 0x18</c> calls <c>StartAnim</c>, otherwise the DAS event
/// <c>BehaviorReactToPickup.CalibratingHead</c> (format <c>"%d"</c>, the raw value) and a <c>CalibrateMotorAction(robot, true, false)</c> with an empty
/// callback; returns 1 either way.</item>
/// <item><b>StartAnim</b> (see <see cref="StartAnim"/>).</item>
/// </list>
/// </summary>
// fidelity: M7-015, M7-019, M7-021
public sealed class ReactToPickupBehavior : SteppedBehavior
{
    /// <summary>The initial wait, 0.5f (<c>mov.w r2,#0x3f000000</c> 0x0060776C).</summary>
    public static readonly float InitialWaitSec = BitConverter.Int32BitsToSingle(0x3F000000);
    /// <summary>The retry-scale growth, the promoted float 0.33f: the double 0.33000001311302185 (literal at 0x00607B98, bits 0x3FD51EB860000000).</summary>
    public static readonly double RetryScaleStep = BitConverter.Int64BitsToDouble(0x3FD51EB860000000);
    /// <summary>The retry interval's lower and upper multipliers, the doubles 3.0 (0x4008000000000000) and 6.0 (0x4018000000000000).</summary>
    public static readonly double RetryLowerFactor = BitConverter.Int64BitsToDouble(0x4008000000000000);
    public static readonly double RetryUpperFactor = BitConverter.Int64BitsToDouble(0x4018000000000000);
    /// <summary>The trigger time-out every StartAnim action passes: 60.0f (<c>movt r0,#0x4270</c> 0x00607A40).</summary>
    public static readonly float AnimationTimeout = BitConverter.Int32BitsToSingle(0x42700000);
    /// <summary>The cliff raw limit: <c>(raw &gt;&gt; 4) &lt;= 0x18</c> (0x00607C4A).</summary>
    public const int CliffRawLimit = 0x18;
    /// <summary>The recent-face window, 500 ms (<c>subs.w r2,r0,#0x1f4</c> 0x0060786E).</summary>
    public const uint RecentFaceWindowMs = 500;

    private float _deadline;                       // +0x11C
    private double _scale = 1.0;                   // +0x120
    private readonly VisionSystem? _vision;
    private EngineRandom? _rng;
    private ManipulationSystem? _nativeManipulation;
    private EngineRobot? _nativeOwner;
    private BehaviorManager? _nativeManager;
    private long _nativeGeneration;
    private bool _nativeRetired;
    internal bool NativeBound => _nativeManipulation is not null;

    internal void MarkNative(CozmoRobot robot,EngineRobot owner,BehaviorManager manager)
    {if(_nativeOwner is null){_nativeOwner=owner;_nativeManager=manager;BindActionCompletionOwner(robot,owner);}}

    internal void BindNative(ManipulationSystem manipulation,EngineRobot owner,BehaviorManager manager)
    {
        if(_nativeOwner is not null && !ReferenceEquals(_nativeOwner,owner))return;
        MarkNative(manipulation.Robot,owner,manager);
        if(ReferenceEquals(_nativeManager,manager))_nativeManipulation=manipulation;
    }
    internal void RetireNativeBinding()
    {
        _nativeRetired=true;
        Interlocked.Increment(ref _nativeGeneration);
        RetireActionCompletionOwner();
    }
    protected override IDisposable? EnterHostExecutionOwner(BehaviorContext? context)=>_nativeOwner?.Engine.EnterSynchronousOwner();
    protected override void HostRunStarting(){if(_nativeOwner is not null)Interlocked.Increment(ref _nativeGeneration);}
    protected override long CaptureHostExecutionVersion()=>Interlocked.Read(ref _nativeGeneration);
    protected override bool HostExecutionVersionCurrent(long version)=>_nativeOwner is null ||
        !_nativeRetired && Interlocked.Read(ref _nativeGeneration)==version && !_nativeOwner.Lifetime.Destroying && ReferenceEquals(_nativeOwner.Engine.Robot,_nativeOwner) &&
        ReferenceEquals(_nativeOwner.BehaviorManagerOwner,_nativeManager) &&
        (_nativeManipulation is null || _nativeOwner.NativeBehaviorRuntime is {IsRetired:false} runtime && ReferenceEquals(runtime.Manipulation,_nativeManipulation));
    protected override bool HostStopContinuationCurrent(long version)=>_nativeOwner is null || Interlocked.Read(ref _nativeGeneration)==unchecked(version+1);
    protected override bool HostResumeContinuationCurrent(long version)=>_nativeOwner is null || Interlocked.Read(ref _nativeGeneration)==version || Interlocked.Read(ref _nativeGeneration)==unchecked(version+1);
    protected override void OnStop(BehaviorStopReason reason){if(_nativeOwner is not null)Interlocked.Increment(ref _nativeGeneration);}

    /// <param name="vision">The face and pet worlds <c>StartAnim</c> asks (<c>robot+0x38</c>, <c>robot+0x3C</c>, <c>GetLastImageTimeStamp</c>); null: no vision system, which is reported.</param>
    public ReactToPickupBehavior(VisionSystem? vision = null, string id = "ReactToPickup", EngineRandom? rng = null) : base(id, "ReactToPickup")
    {
        _vision = vision;
        _rng = rng;
    }

    internal ReactToPickupBehavior(ManipulationSystem manipulation, EngineRobot owner, string id)
        : this(manipulation.Vision, id)
    {
        // 0x00607726 calls the Robot/config IBehavior constructor before
        // installing the Pickup vtable and its zero deadline and 1.0 scale.
        BindNative(manipulation, owner, owner.BehaviorManagerOwner!);
    }

    /// <summary>+0x11C.</summary>
    public float RetryDeadline => _deadline;
    /// <summary>+0x120.</summary>
    public double RetryScale => _scale;

    /// <summary>
    /// <c>CarryingComponent::SetCarriedObjectAsUnattached(true)</c> (0x00607844), called by <c>StartAnim</c> first when <c>[[robot+0x284]+8] != -1</c>. M12's;
    /// Standalone behavior input. Configured reactions call the original Carrying owner directly.
    /// </summary>
    public Action? SetCarriedObjectAsUnattached { get; set; }

    /// <summary>
    /// <c>[[[robot+0x264]+0x18]+0x74]</c> (0x0060793C..0x00607942), the AIWhiteboard byte that selects <c>HiccupRobotPickedUp</c> (0xE6) over <c>ReactToPickup</c>
    /// (0x1A9) in the fallback. Configured reactions read their original whiteboard's HiccupsActive.
    /// </summary>
    public Func<bool>? WhiteboardHiccupByte { get; set; }

    // BehaviorReactToPickup vptr+0x20 (0x0102C270) resolves to 0x00607DAC, which returns true.
    protected override bool RunnableGate20(BehaviorContext context) => true;

    // Pickup vptr+0x24 at0x0102C274 ->0x0059EC12:false (on-charger platform);
    // vptr+0x28 at0x0102C278 ->0x00607DB0:true (carrying).
    protected override bool RunnableGate24(BehaviorContext context) => false;
    protected override bool RunnableGate28(BehaviorContext context) => true;

    protected override bool IsRunnableInternal(BehaviorContext context) => true;               // 0x0060774C

    /// <summary>UpdateInternal polls with no action in flight (gate 1 returns 1 only while +0x84 is set), so the behaviour outlives its actions.</summary>
    protected override bool KeepsRunningWithoutAction => true;

    private EngineRandom Rng => _rng ??= new EngineRandom(Context.Random);

    private float NowSeconds => _nativeOwner?.Engine.Timer.SecondsF ?? (float)(NowMs / 1000.0);

    /// <summary><c>InitInternal</c> 0x0060775E: +0x120 = 1.0, then <c>WaitAction(0.5f)</c> with <c>StartAnim</c> as its completion.</summary>
    protected override void OnStart()
    {
        _scale = 1.0;
        if(_nativeOwner is not null && _nativeManipulation is null)
        {InitFailed=true;ReportMissing("M7-019 ReactToPickup original manipulation owner unavailable");return;}
        if(_nativeOwner is {HasExternalInterface:false})
        {InitFailed=true;ReportMissing("M8-015 ReactToPickup original action-completion interface unavailable");return;}
        if(_nativeOwner is { } owner && _nativeManipulation is { } m)
        {
            long generation=CaptureHostExecutionVersion();
            bool Current()=>HostExecutionVersionCurrent(generation);
            var wait=new NativeTimedWaitRunner(m,InitialWaitSec){ScopedOwner=owner,ScopedParentCurrent=Current};
            StartActing(wait,_=>{if(Current())StartNativeAnim(generation);},Current);
            return;
        }
        Wait(InitialWaitSec, StartAnim);
    }

    /// <summary><c>UpdateInternal</c>: the three gates and the retry (see the class summary).</summary>
    protected override void OnUpdate()
    {
        long generation=CaptureHostExecutionVersion();
        bool Current()=>HostExecutionVersionCurrent(generation);
        if (HasCurrentAction) return;                                                           // 0x00607BBA: return 1
        var sensors = Context.Robot.Sensors;
        if (sensors.OffTreadsState != OffTreadsState.InAir) { Finish(); return; }               // 0x00607BC4: robot+0x355 != 1 returns 2
        if (sensors.OnChargerContacts)                                                          // 0x00607BCC: robot+0x338
        {
            string line = "info: BehaviorReactToPickup.OnCharger: Stopping behavior because we are on the charger";
            Log(line);
            if(!Current())return;
            Context.Robot.Engine.EmitSourceLog(EngineLogLevel.Info, null, "BehaviorReactToPickup.OnCharger", "Stopping behavior because we are on the charger");
            if(Current())Finish();
            return;
        }
        float now = NowSeconds;                                                                 // BaseStationTimer::GetCurrentTimeInSeconds
        if (!(now > _deadline)) return;                                                         // 0x00607C38 ble: now <= deadline and NaN return 1
        ushort raw = sensors.CliffDataRawStored[0];                                             // GetCliffDataRaw(0) = [component+0xE]
        if ((raw >> 4) <= CliffRawLimit)                                                        // 0x00607C4A cmp r0,#0x18; bhi
        {
            if(_nativeOwner is null)StartAnim();else StartNativeAnim(generation);
            return;
        }
        string das = $"info: DAS BehaviorReactToPickup.CalibratingHead: {raw}";
        Log(das);
        if(!Current())return;
        // 0x00607C58..0x00607C64: sEvent(key, empty fields, "%d", raw).
        Context.Robot.Engine.EmitSourceLog(EngineLogLevel.Event, null, "BehaviorReactToPickup.CalibratingHead",
            raw.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if(!Current())return;
        if (_nativeOwner is { } owner && _nativeManipulation is { } manipulation)
        {
            // 0x00607C92..0x00607CA8: CalibrateMotorAction(robot, true, false),
            // then StartActing with an empty completion callback. Reuse the real
            // head-start latch, calibrated flag, timeout and result/report path.
            StartActing(new NativeHeadCalibrationRunner(manipulation, owner) { ScopedParentCurrent = Current }, null, Current);
            return;
        }
        CalibrateHead(() => { }); // Standalone calibration seam, same event and callback shape.
    }

    private void StartNativeAnim(long generation)
    {
        var owner=_nativeOwner!;
        var m=_nativeManipulation!;
        bool Current()=>HostExecutionVersionCurrent(generation);
        if(!Current())return;
        if(owner.CarryingOwner is not {} carrying)
        {ReportMissing("M12-006 ReactToPickup original carrying owner unavailable");return;}
        if((carrying.CarriedObjectId??uint.MaxValue)!=uint.MaxValue)
        {
            m.Docking.ReleaseCarriedObject(owner,true,Current);
            if(!Current())return;
        }
        if(_nativeManager is not {} manager)
        {ReportMissing("M7-019 ReactToPickup original spark manager unavailable");return;}
        bool hard=manager.ActiveSparkId!=0x55 && manager.ActiveSparkSoft==0;
        IReadOnlyList<int> faces;
        string? name=null;
        try
        {
            using(m.World.EnterPoseMutation())
            {
                uint stamp=m.Robot.CameraSettings.LastProcessedImageTimestamp;
                uint since=stamp>RecentFaceWindowMs?stamp-RecentFaceWindowMs:0;
                faces=m.Vision.Faces.GetNativeFaceIds(owner,since);
                if(!hard && faces.Count!=0)
                    foreach(int id in faces)
                        if(m.Vision.Faces.GetNativeFace(owner,id) is {HasName:true} face){name=face.Name;break;}
            }
        }
        catch(InvalidOperationException error)
        {ReportMissing("M14-009 ReactToPickup face query unavailable: "+error.Message);return;}
        if(!Current())return;
        ActionRunner? action=null;
        try
        {
            if(!hard && faces.Count!=0 && !string.IsNullOrEmpty(name))
            {
                string? resources=owner.Engine.Options.ResourcesPath;
                if(resources is null)throw new NativeActionUnavailable("M14-006 pickup speech resources unavailable");
                var metadata=SpeechMetadata.Load(resources);
                if(!metadata.TrySelect("Name_Normal",name,owner.Engine.ContextRandom,out var selection))
                    throw new NativeActionUnavailable("M14-006 pickup Name_Normal intent unavailable");
                if(!Current())return;
                var speech=new SayTextAction(m.Robot,owner,name,selection.Style,selection.Duration,selection.Pitch);
                action=speech;
                if(!Current())return;
                speech.SetCannedTrigger(AnimationTrigger.AcknowledgeFaceNamed,4);
            }
            else
            {
                AnimationTrigger trigger;
                int tracks;
                if(!hard && faces.Count!=0){trigger=AnimationTrigger.AcknowledgeFaceUnnamed;tracks=4;}
                else if(!hard && m.Vision.Pets.Pets.OrderBy(p=>p.Id).FirstOrDefault() is {} pet)
                {trigger=pet.Type==PetType.Cat?AnimationTrigger.PetDetectionShort_Cat:AnimationTrigger.PetDetectionShort_Dog;tracks=4;}
                else {trigger=m.Whiteboard.HiccupsActive?AnimationTrigger.HiccupRobotPickedUp:AnimationTrigger.ReactToPickup;tracks=0;}
                if(!Current())return;
                var animation=new TriggerAnimationAction(m.Robot,new(trigger,1,true,tracks,AnimationTimeout,false));
                action=animation;
                if(!Current())return;
                animation.UseOrdinaryAuthoredAudio(owner);
            }
            if(!Current())return;
            StartActing(action,null,Current);
            action=null; // StartActing owns accepted and rejected runners.
        }
        catch(Exception error) when(error is NativeActionUnavailable or IOException or UnauthorizedAccessException or FormatException or InvalidOperationException or System.Text.Json.JsonException)
        {if(Current())ReportMissing("M14-006 ReactToPickup authored action unavailable: "+error.Message);}
        finally {if(action is not null && action.CanRetireNeverAdmittedTree())action.RetireNeverAdmittedTree();}
        if(!Current())return;
        double scale=_scale;
        double draw=owner.Engine.ContextRandom.RandDblInRange(RetryLowerFactor*scale,RetryUpperFactor*scale);
        if(!Current())return;
        _deadline=owner.Engine.Timer.SecondsF+(float)draw;
        _scale=scale+RetryScaleStep;
    }

    /// <summary>
    /// <c>StartAnim</c> 0x00607820..0x00607B98, in the engine's order: (1) a carried object is dropped
    /// (<c>SetCarriedObjectAsUnattached(true)</c>); (2) <c>hard</c> = an active hard spark (<c>[robot+0x44]+0x58 != 0x55 &amp;&amp; byte +0x5C == 0</c>, the value
    /// <see cref="SteppedBehavior.SparkGate"/> carries); (3) the faces seen in the last 500 ms of images; (4) when not hard and a face was seen: a named face is
    /// <c>SayTextAction(name, Name_Normal)</c> with <c>AcknowledgeFaceNamed</c>, else <c>TriggerAnimationAction(AcknowledgeFaceUnnamed, tracksToLock 4)</c>;
    /// (5) else, when not hard and a pet is known: the lowest-key pet's <c>PetDetectionShort_Cat</c> (type 1) or <c>_Dog</c>; (6) else the fallback
    /// <c>HiccupRobotPickedUp</c> or <c>ReactToPickup</c>; (7) the retry deadline and scale.
    /// </summary>
    private void StartAnim()
    {
        var motion = Context.Robot.Motion;
        // (1) 0x00607838..0x00607844
        if (motion.IsCarryingObject?.Invoke() == true)
        {
            if (SetCarriedObjectAsUnattached is { } drop) drop();
            else ReportMissing("ReactToPickup::StartAnim CarryingComponent::SetCarriedObjectAsUnattached(true) (0x00607844): M12's component is not attached to this behaviour (SetCarriedObjectAsUnattached seam); the carried object is not dropped");
        }

        // (2) 0x00607848..0x00607862
        bool hard;
        if (SparkGate is { } spark) hard = spark();
        else
        {
            ReportMissing("ReactToPickup::StartAnim the active-spark test ([robot+0x44]+0x58 != 0x55 && byte +0x5C == 0, 0x00607852..0x00607862): no spark layer (M15) supplies it; taken as no hard spark");
            hard = false;
        }

        // (3) 0x0060786A..0x00607880
        IReadOnlyList<int> faces = Array.Empty<int>();
        if (_vision is { } vision)
        {
            uint t = vision.LastRawFrameTimestamp ?? 0;                                         // Robot::GetLastImageTimeStamp
            uint since = t > RecentFaceWindowMs ? t - RecentFaceWindowMs : 0;                   // unsigned: subs r2,r0,#0x1f4; movls r2,#0
            faces = vision.Faces.GetFaceIDsObservedSince(since, false).OrderBy(i => i).ToList();   // a set<int>: ascending
        }
        else ReportMissing("ReactToPickup::StartAnim the face world and pet world (robot+0x38, robot+0x3C; M14) are not attached; taken as empty");

        if (!hard && faces.Count > 0)
        {
            // (4) 0x0060789C..0x00607A66
            string? name = null;
            foreach (int id in faces)
                if (_vision!.Faces.GetFace(id) is { HasName: true } face) { name = face.Name; break; }
            if (!string.IsNullOrEmpty(name))
            {
                // SayTextAction(robot, name, SayTextIntent 3 Name_Normal) + SetAnimationTrigger(AcknowledgeFaceNamed, tracksToLock 4), StartActing, empty callback.
                // Standalone instances only: the configured instance runs StartNativeAnim, which builds the native SayTextAction.
                ReportMissing("ReactToPickup::StartAnim SayTextAction(name, Name_Normal) with SetAnimationTrigger(AcknowledgeFaceNamed, 4) (0x00607A00..0x00607A2C): standalone behavior has no original Robot speech owner");
                Log($"MISSING: SayTextAction(\"{name}\", Name_Normal) requires the original Robot speech owner");
            }
            else PlayTrigger(AnimationTrigger.AcknowledgeFaceUnnamed, () => { }, AnimationTrack.Body, AnimationTimeout);
        }
        else
        {
            PetEntry? pet = null;
            if (!hard && _vision is { } v) pet = v.Pets.Pets.OrderBy(p => p.Id).FirstOrDefault();   // the lowest key of the std::map<int, TrackedPet>
            if (pet is not null)
            {
                // (5) 0x00607988..0x006079C8
                var trigger = pet.Type == PetType.Cat ? AnimationTrigger.PetDetectionShort_Cat : AnimationTrigger.PetDetectionShort_Dog;
                PlayTrigger(trigger, () => { }, AnimationTrack.Body, AnimationTimeout);
            }
            else
            {
                // (6) 0x0060793C..0x0060797E
                bool hiccup;
                if (WhiteboardHiccupByte is { } flag) hiccup = flag();
                else
                {
                    ReportMissing("ReactToPickup::StartAnim HiccupsActive (0x00607942) is unavailable on the standalone behavior; defaulting to ReactToPickup (0x1A9)");
                    hiccup = false;
                }
                PlayTrigger(hiccup ? AnimationTrigger.HiccupRobotPickedUp : AnimationTrigger.ReactToPickup, () => { }, AnimationTrack.None, AnimationTimeout);
            }
        }

        // (7) 0x00607A8C..0x00607AE0
        double x = _scale;                                                                      // vldr d8,[r8,#0x120]
        double r = Rng.RandDblInRange(RetryLowerFactor * x, RetryUpperFactor * x);              // GetRNG()->RandDblInRange(3.0*x, 6.0*x)
        _deadline = NowSeconds + (float)r;                                                      // vcvt.f32.f64; vadd.f32 (0x00607ACE..0x00607ADC)
        _scale = x + RetryScaleStep;                                                            // vadd.f64 (0x00607AD4); vstr d2,[r8,#0x120]
    }
}
