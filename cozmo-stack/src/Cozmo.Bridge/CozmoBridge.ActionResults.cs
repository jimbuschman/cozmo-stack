using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Behavior;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Host-only nonblocking admission. The native TrackFace action remains owned by the
    // ActionList (0x0052ACC0..0x0052ACE6, 0x00527A74..0x00527A8C) until its real terminal event.
    private async Task<CommandResult> TrackFace(int faceId, bool headOnly, CancellationToken token)
    {
        uint? admittedTag = null;
        var intent = activeIntent.Value;
        var completion = Robot.Motion.QueueAiTrackFaceAsync(faceId, headOnly, token, tag =>
        {
            admittedTag = tag;
            lock (eventGate)
                if (intent is not null && intent.Session == outcomeSession) trackingIntents[tag] = intent;
        });
        if (admittedTag is not { } tag) return await FromAction(completion).ConfigureAwait(false);
        _ = ObserveTrackFaceCompletion(completion);
        return new CommandResult("submitted", true, null, null, "Native face tracking admitted; completion will be reported in events",
            Report: new { actionTag = tag, requestedFaceId = faceId });
    }

    private async Task ObserveTrackFaceCompletion(Task<AiTrackFaceActionResult> completion)
    {
        try { await completion.ConfigureAwait(false); }
        catch (Exception error) { Robot.Engine.EmitStackLog("Track-face completion observation failed: " + error.Message); }
    }

    private static bool IsRequestableBehavior(string id) => id is not
        ("FactoryTest" or "FactoryCentroidExtractor" or "LiftLoadTest" or "DockingTestSimple" or "DevTurnInPlaceTest");

    private Task<CommandResult> RequestBehavior(string id, AnimationTrigger? trigger, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (owner is null || !engine.IsReadyDelivered) return Task.FromResult(CommandResult.NotReady());
        return Task.FromResult(engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying ||
                owner.NativeBehaviorRuntime is not { IsRetired: false } runtime) return CommandResult.NotReady();
            if (!IsRequestableBehavior(id)) return new CommandResult("not-admitted", false, null, null, "Factory and dev behavior is excluded.");
            if (id == "PlayArbitraryAnim" && trigger is null)
                return new CommandResult("not-admitted", false, null, null, "Use play-arbitrary-anim to supply the required trigger.");
            return runtime.RequestHostBehavior(id, trigger, out int nativeRunCount)
                ? CommandResult.Posted() with { Report = new { behavior = id, numRuns = 1, nativeRunCount, trigger = trigger?.ToString() } }
                : new CommandResult("not-admitted", false, null, null, "The original configured behavior owner or input is unavailable.");
        }));
    }

    // Our switchable command releases only the charger reaction. Native drive-off checks
    // the platform flag at 0x005C0B10 and owns all movement from 0x005C0B18 onward.
    private Task<CommandResult> DriveOffCharger(CancellationToken token)
    {
        var engine = Robot.Engine;
        var owner = engine.Robot;
        return Task.FromResult(engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            CommandResult Refuse(string why) => new("not-admitted", false, null, null, why);
            if (!engine.Options.C2.ChargerDriveOff) return Refuse("C2 charger drive-off is disabled.");
            if (owner is null || !ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying ||
                !engine.IsReadyDelivered || owner.NativeBehaviorRuntime is not { IsRetired: false } runtime ||
                owner.BehaviorManagerOwner is not { } manager) return CommandResult.NotReady();
            if (!Robot.Sensors.OnChargerPlatform) return Refuse("Robot is off the charger platform.");
            if (manager.CurrentReactionTrigger is { } reaction && reaction != ReactionTrigger.PlacedOnCharger)
                return Refuse("Another reaction is active.");
            if (owner.ChargerSleepAppRecipient is { } facade)
            {
                owner.ChargerSleepAppRecipient = null;
                engine.EmitStackLog(CozmoC2Settings.ChargerDriveOffName + ": cancelling pending charger sleep");
                // The app's sleep-cancel resumes Freeplay by default (PauseManager.AllowFreeplayOnResume, true). A drive-off
                // the LLM asked for keeps the LLM's own Freeplay setting instead; with none set, Freeplay stays off, as the
                // MCP server starts (robot session 2026-12-09: Freeplay switched on here and moved him between docks).
                owner.AllowFreeplayOnWake = owner.HostFreeplaySetting ?? false;
                engine.EmitStackLog(CozmoC2Settings.ChargerDriveOffName + $": wake keeps host Freeplay setting {(owner.HostFreeplaySetting is {} f ? (f ? "on" : "off") : "unset (off)")}");
                engine.ApplyAppSleepCancel(owner, facade, null);
            }
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying) return CommandResult.NotReady();
            if (manager.Current is ReactToOnChargerBehavior)
            {
                engine.EmitStackLog(CozmoC2Settings.ChargerDriveOffName + ": releasing ReactToOnCharger for requested drive-off");
                manager.Stop(BehaviorStopReason.Interrupted, engine.Timer.SecondsF);
            }
            engine.EmitStackLog(CozmoC2Settings.ChargerDriveOffName + ": requesting one native DriveOffCharger run");
            return runtime.RequestHostBehavior("DriveOffCharger", null, out _)
                ? CommandResult.Posted() : Refuse("Native DriveOffCharger request unavailable.");
        }));
    }

    private Task<CommandResult> EmotionEvent(string name,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine=Robot.Engine;
        var owner=engine.Robot;
        return Task.FromResult(engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            CommandResult Refuse(string why)=>new("not-admitted",false,null,null,why);
            if(!engine.Options.C2.Temperament) return Refuse("C2 temperament/emotion-event is disabled");
            if(owner is null || !engine.IsReadyDelivered || !ReferenceEquals(engine.Robot,owner) ||
                owner.Lifetime.Destroying || !owner.HasExternalInterface || owner.MoodOwner is not { } mood)
                return CommandResult.NotReady();
            if(!MoodModel.ShippedEventNames.Contains(name,StringComparer.Ordinal) || !mood.HasNamedEvent(name))
                return Refuse($"Unknown or unavailable shipped emotion event '{name}'");
            // Actual external interface MoodMessage 0xC3, union arm 3:
            // 0x0067BCD2..0x0067BCEC obtains the name and clock, then calls TriggerEmotionEvent.
            var writer=new Cozmo.Protocol.CladWriter();writer.U8(3);writer.String8(name);
            engine.AnimationMessages.Deliver(0xC3,false,writer.ToArray());
            if(!ReferenceEquals(engine.Robot,owner) || owner.Lifetime.Destroying || !ReferenceEquals(owner.MoodOwner,mood))
                return CommandResult.NotReady();
            return CommandResult.Confirmed(new {name,mood=mood.Snapshot()});
        }));
    }

    private Task<CommandResult> RequestActivity(string name,double? duration,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine=Robot.Engine;
        var owner=engine.Robot;
        return Task.FromResult(engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            if(owner is null || !engine.IsReadyDelivered || !ReferenceEquals(engine.Robot,owner) ||
                owner.Lifetime.Destroying || owner.NativeBehaviorRuntime is not { IsRetired:false } runtime)
                return CommandResult.NotReady();
            return runtime.RequestHostActivity(name,duration,out var reason)
                ? CommandResult.Posted() with { Report=new { name,durationS=duration } }
                : new CommandResult("not-admitted",false,null,null,reason);
        }));
    }

    private Task<CommandResult> RequestSpark(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (owner is null || !engine.IsReadyDelivered) return Task.FromResult(CommandResult.NotReady());
        return Task.FromResult(engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying ||
                owner.NativeBehaviorRuntime is not { IsRetired: false } runtime) return CommandResult.NotReady();
            return runtime.RequestHostSpark(name)
                ? CommandResult.Posted() with { Report = new { spark = name } }
                : new CommandResult("not-admitted", false, null, null, "The named Spark activity is unavailable or a command is still active.");
        }));
    }
    private Task<CommandResult> CancelAction(uint tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (owner is null || !engine.IsReadyDelivered) return Task.FromResult(CommandResult.NotReady());
        var result = engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying) return CommandResult.NotReady();
            return owner.ActionList.CancelHostAction(tag, eventCaller)
                ? CommandResult.Posted() with { Report = new { actionTag = tag } }
                : new CommandResult("not-admitted", false, null, null, "No active action with this tag belongs to this caller.");
        });
        return Task.FromResult(result);
    }

    private async Task<CommandResult> PutDown(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (owner is null || engine.ConnectionState != 2 || !engine.IsReadyDelivered || engine.RobotValidated != true ||
            owner.Lifetime.Destroying || !owner.FirstFullStateHandled)
            return CommandResult.NotReady();

        // An explicit put-down request releases the unmarked-load declaration
        // even if the native engine has no marked object to place.
        if (owner.C2CarryGuardActive)
            engine.InvokeEngineRequest(() => owner.SetC2CarryGuard(Robot, false, null, "put-down requested"));

        if (owner.NativeBehaviorRuntime?.Manipulation is not { } manipulation)
            return CommandResult.Action(false, null, "MISSING: M15-022 original ground-placement owners unavailable", false);

        NativePlaceGroundRunner? runner = null;
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompletion(ActionCompletionReport report)
        {
            // The bridge's permanent subscriber has appended this report first.
            if (runner is { } action && report.Tag == action.Tag && report.ActionType == action.Type)
                delivered.TrySetResult();
        }
        void OnDisposed() => delivered.TrySetCanceled();
        lock (eventGate)
        {
            ThrowIfDisposed();
            engine.ActionCompleted += OnCompletion;
            Disposing += OnDisposed;
        }
        try
        {
            string detail = "Native placement action ended";
            try
            {
                await manipulation.PlaceObjectOnGroundAsync(owner, token,
                    (action, _) => { runner = action; action.HostCaller = eventCaller; action.HostReply = ActionRunner.ReplyContext.Value; }).ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("MISSING:", StringComparison.Ordinal))
            {
                detail = error.Message;
            }
            if (runner is null)
            {
                bool retired = owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot, owner);
                if (token.IsCancellationRequested) detail = "Request cancelled before admission";
                else if (retired) detail = "Robot owner retired before admission";
                return CommandResult.Action(false, null, detail, retired);
            }

            var ended = await runner.AiNativeEnded!.Task.ConfigureAwait(false);
            // Queue destruction completes AiNativeEnded before D6 broadcasts the
            // public root completion. Wait for that actual event, when D2 sends it.
            if (!ended.OwnerRetired && owner.HasExternalInterface && ended.Result != EngineActionResult.Interrupted)
                await delivered.Task.ConfigureAwait(false);
            return CommandResult.Action(true, ended.Result, runner.GetTrackLockDetail(ended.Result) ?? detail, ended.OwnerRetired) with
            {
                OwnedCompletionTag = runner.Tag,
            };
        }
        finally
        {
            engine.ActionCompleted -= OnCompletion;
            Disposing -= OnDisposed;
        }
    }

    private async Task<CommandResult> SayText(string text, string? trigger, int tracksToLock, CancellationToken token)
    {
        bool autoExpression = Robot.Engine.Options.C2.SpeechExpression && trigger is null && tracksToLock == 0;
        SpeechExpression.Decision? expression = null;
        if (autoExpression)
        {
            expression = SpeechExpression.Choose(true, text, null);
            trigger = expression.Trigger;
            // Robot session 2026-12-15: an "excited" line played anim_reacttocliff_wheely_03, a wheelie that drives him
            // ~15 cm backwards (no rear cliff sensor) and he went off the table. An expression the bridge picks for
            // speech plays with the wheels held; a caller who names a trigger chooses its own tracksToLock.
            if (trigger is not null) tracksToLock |= 4;
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.SpeechExpressionName}: {expression.Reason}, trigger={trigger ?? "none"}, similarity={expression.Similarity:F3}, margin={expression.Margin:F3}" +
                (trigger is not null ? ", wheels held" : ""));
        }
        AnimationTrigger selected = default;
        if (trigger is not null && (!Enum.TryParse(trigger, out selected) || selected.ToString() != trigger ||
            !Enum.IsDefined(selected) || selected is AnimationTrigger.ProceduralLive or AnimationTrigger.ReactToMotorCalibration))
            return CommandResult.Action(false, null, $"Unknown or unmapped shipped speech animation trigger '{trigger}'", false);
        if (trigger is null && tracksToLock != 0)
            return CommandResult.Action(false, null, "tracksToLock requires an animation trigger", false);
        // C2 host speech scope. ChargerEvent (0x00511AAE..0x00511AC4,
        // 0x00511BF4..0x00511C14) has no edge debounce. PlacedOnCharger
        // copies the event byte at 0x006144CE and consumes the latch after
        // its one-time 20s startup gate (0x00614474..0x006144B6). The
        // ordinary engine does not lock the body just for charger contact:
        // MovementComponent's charger lock at 0x00640200..0x00640290 is SDK-only.
        // Keep baseline unchanged. Use the same native track-mask mechanism
        // as ReactToPickup's body mask 4 (0x00607A1C) for on-charger canned speech.
        // Named manager lock/release 0x005A27F6/0x005A3A52; never stop an
        // already running reaction, and keep cliff/pickup/safety enabled.
        var engine = Robot.Engine;
        EngineRobot? owner = null;
        BehaviorManager? manager = null;
        string? speechLock = null;
        bool reactionDisabled = false;
        try
        {
            Task<AiSpeechActionResult> pending;
            using (engine.EnterSynchronousOwner())
            {
                owner=engine.Robot;
                manager=owner?.BehaviorManagerOwner;
                reactionDisabled=owner?.ActionList.ExternalActionsDisabled==true;
                if (engine.Options.C2.SpeechExpression && !reactionDisabled && owner is { Lifetime.Destroying:false } &&
                    manager is not null && !token.IsCancellationRequested)
                {
                    // Platform remains set across a short contact interruption;
                    // do not select a body gesture during that same physical state.
                    bool onCharger=Robot.Sensors.OnChargerContacts || Robot.Sensors.OnChargerPlatform;
                    if(onCharger && trigger is not null)tracksToLock |= 4;
                    speechLock = CozmoC2Settings.SpeechExpressionName + ":" + Guid.NewGuid().ToString("N");
                    var mask = new bool[BehaviorManager.TriggerCount];
                    mask[(int)ReactionTrigger.FacePositionUpdated] = true;
                    mask[(int)ReactionTrigger.PlacedOnCharger] = onCharger;
                    manager.DisableReactionsWithLock(speechLock, mask, stopCurrent:false);
                    engine.EmitStackLog($"{CozmoC2Settings.SpeechExpressionName}: FacePositionUpdated lock held during speech" +
                        (onCharger ? "; PlacedOnCharger lock held while on platform" +
                            (trigger is not null ? "; canned body track suppressed" : "") : ""));
                    if (owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot,owner))
                        return CommandResult.Action(false,null,"Robot owner retired during speech admission",true);
                }
                pending=trigger is null ? Robot.SayEnglishSentenceAsync(text, token) :
                    Robot.SayEnglishSentenceWithTriggerAsync(text, selected, tracksToLock, token, expression?.Trigger is not null);
            }
            var result=await pending.ConfigureAwait(false);
            string detail = result.Detail == "Speech action was not admitted"
                ? reactionDisabled ? "External actions are disabled by a reaction" : "Action admission failed"
                : result.Detail;
            return CommandResult.Action(result.Admitted, result.EngineResult, detail, result.OwnerRetired,
                expression is not null ? new { trigger, tracksToLock, speechExpression = expression } :
                trigger is null ? null : new { trigger, tracksToLock });
        }
        finally
        {
            if (speechLock is not null)
            {
                using (engine.EnterSynchronousOwner())
                    if (owner is { Lifetime.Destroying:false } && ReferenceEquals(engine.Robot,owner) &&
                        ReferenceEquals(owner.BehaviorManagerOwner,manager))
                        manager!.RemoveDisableReactionsLock(speechLock);
                engine.EmitStackLog($"{CozmoC2Settings.SpeechExpressionName}: speech scope ended; own reaction lock released or owner retired");
            }
        }
    }
}
