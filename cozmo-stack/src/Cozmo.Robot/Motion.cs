using System.Globalization;
using System.Text;
using Cozmo.Protocol;

namespace Cozmo.Robot;

// fidelity: M4-033
// T1/T2 (0x0050FE60..0x0050FE70, 0x0064E738..0x0064E744): owned by one Robot at +0x28C.
internal sealed class TouchSensorComponent
{
    internal uint Timestamp { get; private set; }
    // The native ctor leaves +8 untouched. null represents the unobserved pre-Update value; there is no consumer (T12).
    internal ushort? Raw { get; private set; }

    internal void Update(RobotState state)
    {
        // T4, 0x0064E75C..0x0064E766: the two stores, then Log via 0x008CCFCC -> 0x0064E76C.
        Timestamp = state.Timestamp;
        Raw = state.BackpackTouchSensorRaw;
        // T5/T11: Log returns because +0x10 is always clear. StartLogging 0x0064EA44 and StopLogging
        // 0x0064EC10 have no callers; the logging body 0x0064E77A..0x0064E982 is unreachable.
    }
}

public sealed partial class EngineRobot
{
    // fidelity: M4-033
    internal TouchSensorComponent? TouchSensor { get; set; } = new();
    internal int NativeTrackingFaceId { get; set; } // MovementComponent +0x24, independent of +0x20 object ID.
    internal long NativeTrackingFaceGeneration;
}

/// <summary>Why a motion call finished.</summary>
public enum MotionResult
{
    /// <summary>
    /// Done. For a head or lift move this is the engine's action success: the motor was already in position
    /// (nothing sent), or the robot acknowledged the action and then reported the motor in position and stopped
    /// (M4-016). For a wheel command and StopAll it is this stack's confirmation against the reported state.
    /// </summary>
    Acknowledged,
    /// <summary>Nothing came back in time. The command was sent; whether it took effect is unknown.</summary>
    TimedOut,
    /// <summary>Refused before anything was sent, because the robot was not in a state to accept it.</summary>
    Refused,
    /// <summary>The engine's action failure: see <see cref="MotionOutcome.EngineResult"/> (0x04000004, 0x03000016, 0x03000018).</summary>
    Failed,
}

/// <summary>Outcome of a motion call, with whatever the robot said about it.</summary>
public sealed record MotionOutcome(MotionResult Result, string Detail)
{
    public bool Ok => Result == MotionResult.Acknowledged;
    /// <summary>The engine's ActionResult code for a <see cref="MotionResult.Failed"/> move, else null.</summary>
    public uint? EngineResult { get; init; }
    public override string ToString() => $"{Result}: {Detail}";
}

/// <summary>Result of an outside-AI head request. EngineResult is present only for an admitted action;
/// OwnerRetired records whether its original robot was being destroyed or replaced before admission or at action destruction.</summary>
public sealed record AiHeadActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false)
{
    public C2CarryViewReport? CarryView { get; init; }
}

/// <summary>Result of an outside-AI lift request; OwnerRetired is captured when its original action ends.</summary>
public sealed record AiLiftActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false);

// Host-only evidence from the pickup action's existing DA subscription (0x0055173E..0x005517A2).
internal sealed record PickupLoadEvidence(uint ObjectId, uint Origin, ulong CarryGeneration, uint CompletionTimestamp, bool HasLoad);

/// <summary>The terminal scalar from an admitted native cube pickup.</summary>
public sealed record AiPickupActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false)
{
    internal PickupLoadEvidence? LoadEvidence { get; init; }
    internal uint? PublishedCompletionTag { get; init; }
    internal (uint Result, uint Origin, Vision.RoomPose Goal)? DockViewingFailure { get; init; }
    internal uint? ConfirmedDockContactTimestamp { get; init; }
    internal int DockSeatAttempts { get; init; }
    internal bool DockReverseRecoveryStarted {get;init;}
    internal bool DockTurnRefusedOffAxis {get;init;}
    internal bool DockReverseRecoveryCompleted {get;init;}
}

/// <summary>Result of an outside-AI straight-drive request; OwnerRetired is captured when its original action ends.</summary>
public sealed record AiDriveActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false);

/// <summary>The native turn result and its pose-frame change count.</summary>
public sealed record AiTurnActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false, uint? RelocalizationCount = null);

/// <summary>The terminal native result and selected authored animation name.</summary>
public sealed record AiAnimationActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false, string? AnimationName = null)
{
    /// <summary>Read-only host diagnostic; preserves the existing constructor/deconstruction.</summary>
    public byte? PlaybackTag { get; init; }
}

/// <summary>The native terminal result and signed face ID retained by the tracking action.</summary>
public sealed record AiTrackFaceActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false, int? FaceId = null)
{
    public int? RequestedFaceId { get; init; }
    public string? EndReason { get; init; }
    public bool CallerCancellationRequested { get; init; }
}

/// <summary>The terminal native result of a turn toward a face.</summary>
public sealed record AiTurnToFaceActionResult(bool Admitted, uint? EngineResult, string Detail, bool OwnerRetired = false)
{
    public bool? FacePoseAvailable { get; init; }
    /// <summary>Host observation of the native selected/verified ID; the native variant-6 completion has no ID.</summary>
    public int? FaceId { get; init; }
    public int? RequestedFaceId { get; init; }
    public string? EndReason { get; init; }
    public bool CallerCancellationRequested { get; init; }
}
/// <summary>The result of a queued turn toward an object.</summary>
public sealed record AiTurnToObjectActionResult(bool Admitted, uint? EngineResult, string Detail,
    bool OwnerRetired = false, ObjectInteractionCompletion? ObjectInteraction = null)
{
    internal uint? PublishedCompletionTag { get; init; }
}

/// <summary>An advisory view of one robot owner and its last published engine state.</summary>
public sealed record AiBodyObservation(Guid? OwnerToken, bool CanRequestHeadAction, EngineRobotState? LastState);

/// <summary>
/// Cozmo's motors: wheels, head and lift - the engine's MovementComponent and its head and lift actions (M4).
///
/// Head and lift moves follow the game-message path (M4-003, MD1): the caller's speed, acceleration and duration
/// go into the action, with the values the original app passes as the defaults (head 10/20, lift 10/20, duration
/// 0). Nothing is sent when the motor is already in position; otherwise the move completes when the robot has
/// acknowledged its action id and then reports the motor in position and stopped (M4-016).
///
/// Direct drive (DriveWheels, MoveHead, MoveLift) locks the matching animation track while its speed is non-zero,
/// which sends DisableAnimTracks, and unlocks it at zero, which sends EnableAnimTracks (M4-014).
///
/// There is no calibration gate on direct motion (M4-004): the engine has none. One policy of this stack sits on top:
/// a wheel command is confirmed against the reported wheel speeds (M4-006).
/// </summary>
public sealed partial class CozmoMotion
{
    private readonly CozmoRobot _robot;
    private readonly object _gate = new();
    private uint _nextAiTag;

    private static bool AiOwnerReady(CozmoEngine engine, EngineRobot owner) =>
        engine.IsReadyDelivered && engine.ConnectionState == 2 && engine.RobotValidated == true &&
        !owner.Lifetime.Destroying && owner.FirstFullStateHandled && ReferenceEquals(engine.Robot, owner);

    /// <summary>Returns an owner-coherent advisory snapshot. Admission remains authoritative.</summary>
    public AiBodyObservation GetAiBodyObservation()
    {
        var engine = _robot.Engine;
        using var lease = engine.EnterSynchronousOwner();
        var owner = engine.Robot;
        if (owner is null || owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot, owner))
            return new AiBodyObservation(null, false, null);
        return new AiBodyObservation(owner.ObservationToken,
            AiOwnerReady(engine, owner) && !owner.ActionList.ExternalActionsDisabled,
            owner.LastPublishedState);
    }

    /// <summary>
    /// Queues a head action after existing actions, leaving the behavior system in control of the queue.
    /// The result contains the native action result when the admitted runner is destroyed. Cancellation
    /// requests native cancellation of this specific runner; a pending runner can report NOT_STARTED.
    /// </summary>
    public Task<AiHeadActionResult> QueueAiHeadAngleAsync(float radians, CancellationToken cancellationToken = default) =>
        QueueAiMoveAsync(radians, true, cancellationToken);

    /// <summary>Queues face tracking after existing actions. The tracker follows fresh observations until the action ends; cancellation targets this runner.</summary>
    public Task<AiTrackFaceActionResult> QueueAiTrackFaceAsync(int faceId, bool headOnly, CancellationToken cancellationToken = default) =>
        QueueAiTrackFaceAsync(faceId, headOnly, cancellationToken, null);

    internal async Task<AiTrackFaceActionResult> QueueAiTrackFaceAsync(int faceId, bool headOnly, CancellationToken cancellationToken, Action<uint>? admitted)
    {
        AiTrackFaceActionResult Reject(string message) => new(false, null, message)
        {
            RequestedFaceId = faceId,
            EndReason = cancellationToken.IsCancellationRequested ? "cancelled-before-admission" : "not-admitted",
            CallerCancellationRequested = cancellationToken.IsCancellationRequested,
        };
        if(cancellationToken.IsCancellationRequested)return Reject("Request cancelled before admission");
        var engine=_robot.Engine;var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        Vision.NativeTrackFaceRunner action;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return Reject("Request cancelled before admission");
            if(owner is null || !AiOwnerReady(engine,owner))return Reject("Robot is not ready for face tracking");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not {} manipulation)
                return Reject("MISSING: original face-tracking owner unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return Reject("No external action tag is available");
            action=new Vision.NativeTrackFaceRunner(manipulation,owner,faceId,headOnly,
                BitConverter.UInt32BitsToSingle(0x3D0EFA35),false,-1,-1,0) { FollowPerson = engine.Options.C2.PersonFollow };
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native face tracking ended",true,
                ()=>AiOwnerReady(engine,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime), admitted: admitted);
        }
        var result=await task.ConfigureAwait(false);
        string reason = FaceActionEndReason(result, cancellationToken);
        string detail = result.Admitted && result.EngineResult != EngineActionResult.TracksLocked
            ? $"Native face tracking ended: {reason}" : result.Detail;
        if (cancellationToken.IsCancellationRequested) detail += "; caller cancellation was requested";
        return new(result.Admitted,result.EngineResult,detail,result.OwnerRetired,
            result.Admitted ? unchecked((int)action.PreparedCompletionUnion) : null)
        {
            RequestedFaceId = faceId, EndReason = reason,
            CallerCancellationRequested = cancellationToken.IsCancellationRequested,
        };
    }

    /// <summary>Queues a turn toward a face after existing actions; ID zero uses the native cached last-face pose.</summary>
    public async Task<AiTurnToFaceActionResult> QueueAiTurnToFaceAsync(int faceId, float maximumTurnRadians, CancellationToken cancellationToken = default)
    {
        AiTurnToFaceActionResult Reject(string message) => new(false, null, message)
        {
            RequestedFaceId = faceId,
            EndReason = cancellationToken.IsCancellationRequested ? "cancelled-before-admission" : "not-admitted",
            CallerCancellationRequested = cancellationToken.IsCancellationRequested,
        };
        if(!float.IsFinite(maximumTurnRadians))return Reject("Maximum turn angle must be finite");
        if(cancellationToken.IsCancellationRequested)return Reject("Request cancelled before admission");
        var engine=_robot.Engine;var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        Vision.NativeLastFaceRunner action;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return Reject("Request cancelled before admission");
            if(owner is null || !AiOwnerReady(engine,owner))return Reject("Robot is not ready to turn toward a face");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not {} manipulation)
                return Reject("MISSING: original face-turn owner unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return Reject("No external action tag is available");
            float maximum=MathF.Abs(new Radians(maximumTurnRadians).Value);
            action=new Vision.NativeLastFaceRunner(manipulation,owner,faceId,maximum);
            action.ConfigurePublicRequest();
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native face turn ended",true,
                ()=>AiOwnerReady(engine,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime));
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,
            action.FacePoseAvailable == false && result.EngineResult != EngineActionResult.TracksLocked
                ? "Native face turn ended without a face pose; no turn target was available" : result.Detail,
            result.OwnerRetired)
        {
            FacePoseAvailable = action.FacePoseAvailable,
            FaceId = result.Admitted ? action.CompletedFaceId : null,
            RequestedFaceId = faceId,
            EndReason = action.FacePoseAvailable == false && result.EngineResult == 0
                ? "face-pose-unavailable" : FaceActionEndReason(result, cancellationToken),
            CallerCancellationRequested = cancellationToken.IsCancellationRequested,
        };
    }

    // Host diagnostics, not a fabricated native completion variant. Result values are the shipped
    // Anki.Cozmo/ActionResult.cs (SUCCESS, CANCELLED_WHILE_RUNNING and NOT_STARTED).
    private static string FaceActionEndReason(AiHeadActionResult result, CancellationToken token) =>
        !result.Admitted ? (token.IsCancellationRequested ? "cancelled-before-admission" : "not-admitted")
        : result.OwnerRetired ? "owner-retired"
        : result.EngineResult switch
        {
            0 => "completed",
            0x02000000 => "cancelled-while-running",
            0x02000001 => "not-started",
            _ => "native-failure",
        };

    /// <summary>Queues a turn toward an observed object; cancellation targets this action.</summary>
    public Task<AiTurnToObjectActionResult> QueueAiTurnToObjectAsync(uint objectId, float maximumTurnRadians, CancellationToken cancellationToken = default)
        => QueueAiTurnToObjectAsync(objectId,maximumTurnRadians,false,cancellationToken);

    // Native DriveToObjectAction's arrival turn enables verification (0x00559392);
    // the public TurnTowardsObject request still uses verify=false.
    internal async Task<AiTurnToObjectActionResult> QueueAiTurnToObjectAsync(uint objectId, float maximumTurnRadians, bool verify, CancellationToken cancellationToken = default)
    {
        if (objectId > int.MaxValue) return new(false, null, "Object ID must be a nonnegative signed world ID");
        if (!float.IsFinite(maximumTurnRadians)) return new(false, null, "Maximum turn angle must be finite");
        if (cancellationToken.IsCancellationRequested) return new(false, null, "Request cancelled before admission");
        var engine = _robot.Engine;
        var owner = engine.Robot;
        Task<AiHeadActionResult> task;
        Vision.NativeTurnTowardsObjectRunner action;
        using (engine.EnterSynchronousOwner())
        {
            if (cancellationToken.IsCancellationRequested) return new(false, null, "Request cancelled before admission");
            if (owner is null || !AiOwnerReady(engine, owner)) return new(false, null, "Robot is not ready to turn toward an object");
            var runtime = owner.NativeBehaviorRuntime;
            if (runtime is null || runtime.IsRetired || runtime.Manipulation is not { } manipulation)
                return new(false, null, "MISSING: original object-turn owner unavailable");
            uint tag = AllocateAiTag();
            if (tag == 0) return new(false, null, "No external action tag is available");
            bool Current() => AiOwnerReady(engine, owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime, runtime);
            action = new Vision.NativeTurnTowardsObjectRunner(manipulation, objectId, Vision.NativeTurnTowardsObjectRunner.AnyCode, maximumTurnRadians, verify, false);
            action.ConfigurePublicRequest(owner, Current);
            task = AdmitAiAction(action, owner, tag, cancellationToken, "Native object turn ended", true, Current);
        }
        var result = await task.ConfigureAwait(false);
        return new(result.Admitted, result.EngineResult, result.Detail, result.OwnerRetired,
            result.Admitted ? action.PreparedObjectInteractionCompletion : null)
        {
            PublishedCompletionTag = PublishedInteractionTag(result, owner, action)
        };
    }

    /// <summary>Queues an authored trigger after existing actions; cancellation addresses only this runner.
    /// Clips requiring a speech provider and concurrent shared-audio handoff are reported as unavailable.</summary>
    public async Task<AiAnimationActionResult> QueueAiAnimationAsync(Behavior.AnimationTrigger trigger, uint loops = 1,
        bool useSafeLiftMotion = true, bool ignoreBodyTrack = false, bool ignoreHeadTrack = false,
        bool ignoreLiftTrack = false, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new(false,null,"Request cancelled before admission");
        var engine=_robot.Engine; var owner=engine.Robot;
        Animation.TriggerAnimationAction action;
        Task<AiHeadActionResult> task;
        using (engine.EnterSynchronousOwner())
        {
            if (cancellationToken.IsCancellationRequested) return new(false,null,"Request cancelled before admission");
            if (owner is null || !AiOwnerReady(engine,owner) || !owner.HasExternalInterface)
                return new(false,null,"Robot is not ready for an authored animation");
            uint tag=AllocateAiTag();
            if(tag==0)return new(false,null,"No external action tag is available");
            int mask=(ignoreHeadTrack?1:0)|(ignoreLiftTrack?2:0)|(ignoreBodyTrack?4:0);
            var request=new Animation.DrivingAnimationRequest(trigger,unchecked((int)loops),true,mask,60f,false);
            action=useSafeLiftMotion ? new Animation.TriggerLiftSafeAnimationAction(_robot,request) : new Animation.TriggerAnimationAction(_robot,request);
            action.UseBoundedOrdinaryAuthoredAudio(owner);
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native authored animation ended",true,()=>AiOwnerReady(engine,owner) && owner.HasExternalInterface);
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,action.HostUnavailable ?? result.Detail,result.OwnerRetired,
            result.Admitted ? action.GetAnimationCompletionName() : null)
            { PlaybackTag = result.Admitted ? action.HostAnimationTag : null };
    }

    /// <summary>Queues a lift request after existing actions. A 32 mm request while carrying places the object on the ground.</summary>
    public async Task<AiLiftActionResult> QueueAiLiftHeightAsync(float heightMm, CancellationToken cancellationToken = default)
    {
        var result = await QueueAiMoveAsync(heightMm, false, cancellationToken).ConfigureAwait(false);
        return new AiLiftActionResult(result.Admitted, result.EngineResult, result.Detail, result.OwnerRetired);
    }

    /// <summary>
    /// Queues the native pickup after existing actions, using its default docking profile. Cancellation
    /// addresses this runner; native pending and active destruction can abort shared docking and path state.
    /// </summary>
    public Task<AiPickupActionResult> QueueAiPickupCubeAsync(uint objectId, bool driveToObject, CancellationToken cancellationToken = default) =>
        QueueAiPickupCubeAsync(objectId, driveToObject, null, cancellationToken);

    public async Task<AiPickupActionResult> QueueAiPickupCubeAsync(uint objectId, bool driveToObject,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken)
    {
        if(objectId>int.MaxValue)return new(false,null,"Object ID must be a nonnegative signed world ID");
        if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
        var engine=_robot.Engine;
        var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        ActionRunner action;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
            if(owner is null || !AiOwnerReady(engine,owner))return new(false,null,"Robot is not ready for an action");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not {} manipulation ||
                owner.CarryingOwner is null || owner.DockingOwner is null || owner.BehaviorManagerOwner is null || !owner.HasExternalInterface)
                return new(false,null,"MISSING: original pickup, carrying, docking or vision owner unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return new(false,null,"No external action tag is available");
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(engine.Robot,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime);
            if(manipulation.World.GetLocatedObjectByIdHelper(objectId) is {CustomDefinition:not null} custom&&!custom.C2FreshGrip(owner))
                return new(false,null,"Custom object requires enabled pickable grip and fresh grip-marker observation");
            action=driveToObject
                ? new Manipulation.NativeDriveToPickupBeaconRunner(manipulation,objectId,Current,owner)
                : new Manipulation.NativePickupObjectRunner(manipulation,owner,objectId,false,true);
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native cube pickup ended",true,
                ()=>Current() && AiOwnerReady(engine,owner), motionProfile);
        }
        var result=await task.ConfigureAwait(false);
        string? missing=action switch
        {
            Manipulation.NativePickupObjectRunner pickup=>pickup.HostUnavailable,
            Manipulation.NativeDriveToPickupBeaconRunner compound=>compound.HostUnavailable,
            _=>null
        };
        return new(result.Admitted,result.EngineResult,missing is null?result.Detail:"MISSING: "+missing,result.OwnerRetired)
        {
            LoadEvidence=result.EngineResult==0 && !result.OwnerRetired ? action switch
            {
                Manipulation.NativePickupObjectRunner pickup=>pickup.LoadEvidence,
                Manipulation.NativeDriveToPickupBeaconRunner compound=>compound.Pickup?.LoadEvidence,
                _=>null
            } : null
        };
    }

    /// <summary>
    /// Queues a roll of a cube after existing actions, as the app's <c>RollObject</c> request does with its default fields
    /// (usePreDockPose true, useApproachAngle false, useManualSpeed false, doDeepRoll false, checkForObjectOnTop true,
    /// default motion profile). The engine's handler builds <c>DriveToRollObjectAction(robot, id, false, angle, false,
    /// Radians(0), true)</c> (0x0052AA14..0x0052AA52), then <c>EnableDeepRoll(false)</c> (0x0052AA5C) and
    /// <c>SetShouldCheckForObjectOnTopOf(true)</c> (0x0052AA78), the IDockAction default (M12-037).
    /// </summary>
    // fidelity: M15-077
    public Task<AiPickupActionResult> QueueAiRollCubeAsync(uint objectId, CancellationToken cancellationToken = default) =>
        QueueAiRollCubeAsync(objectId, null, cancellationToken);

    public async Task<AiPickupActionResult> QueueAiRollCubeAsync(uint objectId,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken)
    {
        if(objectId>int.MaxValue)return new(false,null,"Object ID must be a nonnegative signed world ID");
        if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
        var engine=_robot.Engine;
        var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        Manipulation.NativeDriveToRollRunner action;
        string? missing=null;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
            if(owner is null || !AiOwnerReady(engine,owner))return new(false,null,"Robot is not ready for an action");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not {} manipulation ||
                owner.CarryingOwner is null || owner.DockingOwner is null || !owner.HasExternalInterface)
                return new(false,null,"MISSING: original roll, carrying, docking or vision owner unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return new(false,null,"No external action tag is available");
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(engine.Robot,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime);
            action=new Manipulation.NativeDriveToRollRunner(manipulation,objectId);
            action.Unavailable=e=>missing??=e.Message;
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native cube roll ended",true,()=>Current() && AiOwnerReady(engine,owner), motionProfile);
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,missing is null?result.Detail:"MISSING: "+missing,result.OwnerRetired)
        {
            PublishedCompletionTag = PublishedInteractionTag(result, owner, action)
        };
    }

    // ActionWatcher D2 (0x0053FA4C) gates the root report on the external interface and INTERRUPTED.
    private static uint? PublishedInteractionTag(AiHeadActionResult result, EngineRobot? owner, ActionRunner runner) =>
        result.Admitted && !result.OwnerRetired && result.EngineResult != EngineActionResult.Interrupted &&
        owner?.HasExternalInterface == true && runner.PreparedObjectInteractionCompletion is { IsPayloadDefined: true }
            ? runner.Tag : null;

    /// <summary>
    /// Queues the pre-dock drive and mount for a located charger.
    /// 0x0052A292..0x0052A2AE selects the compound with usePreDockPose=true and passes
    /// the robot, requested ObjectID, useManualSpeed=false and a final literal false.
    /// The default profile leaves the custom-profile branch at 0x0052A2DA clear.
    /// </summary>
    // fidelity: M13-008
    public Task<AiPickupActionResult> QueueAiMountChargerAsync(uint chargerId, CancellationToken cancellationToken = default) =>
        QueueAiMountChargerAsync(chargerId, null, cancellationToken);

    public Task<AiPickupActionResult> QueueAiMountChargerAsync(uint chargerId,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken)
    {
        if(_robot.Engine.Options.C2.ChargerFlat)
        {
            _robot.LocalizationWorld.C2ResetChargerConsensus();
            _robot.Engine.EmitStackLog($"{CozmoC2Settings.ChargerFlatName}: branch consensus reset for mount of charger {chargerId}");
        }
        var trace=_robot.Engine.Options.C2.ChargerDock ? new DockTrace() : null;
        Task<AiPickupActionResult> Mount() => trace is not null
            ? QueueC2MountChargerAsync(chargerId,motionProfile,cancellationToken,trace)
            : QueueAiMountChargerNativeAsync(chargerId,motionProfile,cancellationToken);
        if(!_robot.Engine.Options.C2.MarkerGray && !_robot.Engine.Options.C2.ExposureMarkers && trace is null)return Mount();
        return WithMarkerGray();
        async Task<AiPickupActionResult> WithMarkerGray()
        {
            var engine=_robot.Engine;
            IDisposable? scope=null,exposure=null;
            bool? before=null,during=null;
            string Mode(bool? mode)=>mode is true?"color":mode is false?"gray":"unknown";
            try
            {
                Task<AiPickupActionResult> action;
                using(engine.EnterSynchronousOwner())
                {
                    before=engine.LastSentColorImages;
                    if(chargerId<=int.MaxValue && !cancellationToken.IsCancellationRequested &&
                        engine.Robot is { } owner && AiOwnerReady(engine,owner) && !owner.ActionList.ExternalActionsDisabled)
                    {
                        exposure=_robot.CameraSettings.BeginC2Exposure(owner,docking:true); scope=_robot.CameraSettings.BeginC2MarkerGray(owner);
                        if(!AiOwnerReady(engine,owner))return new(false,null,"Robot owner retired before mounting",true);
                    }
                    during=engine.LastSentColorImages;
                    action=Mount();
                }
                return await action.ConfigureAwait(false);
            }
            finally
            {
                using(engine.EnterSynchronousOwner())
                {
                    scope?.Dispose(); exposure?.Dispose();
                    if(trace is not null)
                        engine.EmitStackLog($"C2:charger-dock: dock summary id={chargerId} camera={Mode(before)}->{Mode(during)}->{Mode(engine.LastSentColorImages)} {trace.Describe()}");
                }
            }
        }
    }

    private async Task<AiPickupActionResult> QueueAiMountChargerNativeAsync(uint chargerId,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken,
        EngineRobot? expectedOwner = null, Vision.ObservableObject? c2Geometry = null, bool c2CloseIn = false,
        bool c2DriveOnly=false,bool c2AlignOnly=false,bool c2SkipAlign=false)
    {
        AiPickupActionResult Reject(string detail,bool retired=false)
        { c2Geometry?.DisposeC2ChargerGeometry(); return new(false,null,detail,retired); }
        if(chargerId>int.MaxValue)return Reject("Object ID must be a nonnegative signed world ID");
        if(cancellationToken.IsCancellationRequested)return Reject("Request cancelled before admission");
        var engine=_robot.Engine;
        var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        Manipulation.NativeDriveToMountChargerRunner action;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return Reject("Request cancelled before admission");
            if(expectedOwner is not null && !ReferenceEquals(expectedOwner,owner))return Reject("Robot owner retired before mount",true);
            if(owner is null || !AiOwnerReady(engine,owner))return Reject("Robot is not ready for an action");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not {} manipulation ||
                owner.CarryingOwner is null || owner.DockingOwner is null || owner.BehaviorManagerOwner is null || !owner.HasExternalInterface)
                return Reject("MISSING: original charger, carrying, docking or vision owner unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return Reject("No external action tag is available");
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(engine.Robot,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime);
            action=new Manipulation.NativeDriveToMountChargerRunner(manipulation,owner,chargerId,Current,c2Geometry,c2CloseIn,c2DriveOnly,c2AlignOnly,c2SkipAlign);
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native charger mount ended",true,()=>Current() && AiOwnerReady(engine,owner), motionProfile);
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,action.HostUnavailable is null ? result.Detail : "MISSING: " + action.HostUnavailable,result.OwnerRetired) { DockSeatAttempts=action.Mount.C2SeatAttempts,DockReverseRecoveryStarted=action.Mount.C2ReverseRecoveryStarted,DockReverseRecoveryCompleted=action.Mount.C2ReverseRecoveryCompleted,DockTurnRefusedOffAxis=action.Mount.C2TurnRefusedOffAxis };
    }

    /// <summary>Queues the app's drive-and-flip action for the given cube.</summary>
    // fidelity: M12-035, M13-028
    // 0x0052A038..0x0052A064: robot, ObjectID by value, false, 0.0f, false,
    // Radians(0), false, -1.0f. The last float is unread by 0x0055E208.
    // 0x0052A068..0x0052A078: default profile skips the custom-profile setter.
    public Task<AiPickupActionResult> QueueAiFlipCubeAsync(uint objectId, CancellationToken cancellationToken = default) =>
        QueueAiCubeTrickAsync(objectId, false, null, cancellationToken);

    public Task<AiPickupActionResult> QueueAiFlipCubeAsync(uint objectId,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken) =>
        QueueAiCubeTrickAsync(objectId, false, motionProfile, cancellationToken);

    /// <summary>Queues the app's pre-dock wheelie action for the given cube.</summary>
    // fidelity: M13-041
    // 0x0052A8B8..0x0052A8F8: pre-dock true selects the compound. Robot, ObjectID by reference,
    // useApproachAngle=false, approach angle 0.0f, useManualSpeed=false, Radians(0), literal true.
    // 0x0055D224 forwards the last true to the shared ctor but 0x0055B392 skips the face child.
    // 0x0052A8FC..0x0052A90E: default profile skips the custom-profile setter.
    public Task<AiPickupActionResult> QueueAiPopAWheelieAsync(uint objectId, CancellationToken cancellationToken = default) =>
        QueueAiCubeTrickAsync(objectId, true, null, cancellationToken);

    public Task<AiPickupActionResult> QueueAiPopAWheelieAsync(uint objectId,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken) =>
        QueueAiCubeTrickAsync(objectId, true, motionProfile, cancellationToken);

    private async Task<AiPickupActionResult> QueueAiCubeTrickAsync(uint objectId, bool wheelie,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken)
    {
        if (objectId > int.MaxValue) return new(false, null, "Object ID must be a nonnegative signed world ID");
        if (cancellationToken.IsCancellationRequested) return new(false, null, "Request cancelled before admission");
        var engine = _robot.Engine;
        var owner = engine.Robot;
        Manipulation.AiCubeTrickCompound action;
        Task<AiHeadActionResult> task;
        using (engine.EnterSynchronousOwner())
        {
            if (cancellationToken.IsCancellationRequested) return new(false, null, "Request cancelled before admission");
            if (owner is null || !AiOwnerReady(engine, owner)) return new(false, null, "Robot is not ready for an action");
            var runtime = owner.NativeBehaviorRuntime;
            if (runtime is null || runtime.IsRetired || runtime.Manipulation is not { } manipulation ||
                owner.CarryingOwner is null || owner.DockingOwner is null || owner.BehaviorManagerOwner is null || !owner.HasExternalInterface)
                return new(false, null, "MISSING: original cube trick, carrying, docking or vision owner unavailable");
            uint tag = AllocateAiTag();
            if (tag == 0) return new(false, null, "No external action tag is available");
            bool Current() => !owner.Lifetime.Destroying && ReferenceEquals(engine.Robot, owner) &&
                !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime, runtime);
            action = wheelie
                ? new Manipulation.NativeDriveToPopAWheelieRunner(manipulation, objectId, 0f, owner, Current)
                : new Manipulation.NativeDriveAndFlipRunner(manipulation, objectId, 0f, owner, Current);
            task = AdmitAiAction(action, owner, tag, cancellationToken,
                wheelie ? "Native wheelie ended" : "Native flip ended", true, () => Current() && AiOwnerReady(engine, owner), motionProfile);
        }
        var result = await task.ConfigureAwait(false);
        return new(result.Admitted, result.EngineResult,
            action.HostUnavailable is null ? result.Detail : "MISSING: " + action.HostUnavailable, result.OwnerRetired);
    }

    /// <summary>
    /// Queues placing the carried cube on top of another cube after existing actions, as the app's <c>PlaceOnObject</c>
    /// request does with its default fields (usePreDockPose true, useApproachAngle false, useManualSpeed false,
    /// checkForObjectOnTop true, default motion profile). The engine's handler builds <c>DriveToPlaceOnObjectAction(robot,
    /// id, false, angle, false, Radians(0), false)</c> (0x0052A5B2..0x0052A5F2), then <c>SetShouldCheckForObjectOnTopOf(true)</c>
    /// (0x0052A60E). Cozmo must already be carrying a cube.
    /// </summary>
    // fidelity: M15-008
    public Task<AiPickupActionResult> QueueAiStackOnCubeAsync(uint objectId, CancellationToken cancellationToken = default) =>
        QueueAiStackOnCubeAsync(objectId, null, cancellationToken);

    public async Task<AiPickupActionResult> QueueAiStackOnCubeAsync(uint objectId,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken)
    {
        if(objectId>int.MaxValue)return new(false,null,"Object ID must be a nonnegative signed world ID");
        if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
        var engine=_robot.Engine;
        var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        string? missing=null;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
            if(owner is null || !AiOwnerReady(engine,owner))return new(false,null,"Robot is not ready for an action");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not {} manipulation ||
                owner.CarryingOwner is null || owner.DockingOwner is null || !owner.HasExternalInterface)
                return new(false,null,"MISSING: original placement, carrying, docking or vision owner unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return new(false,null,"No external action tag is available");
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(engine.Robot,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime);
            var action=new Manipulation.NativeDriveToPlaceOnBeaconRunner(manipulation,objectId,Current);
            action.Unavailable=e=>missing??=e.Message;
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native place-on-cube ended",true,()=>Current() && AiOwnerReady(engine,owner), motionProfile);
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,missing is null?result.Detail:"MISSING: "+missing,result.OwnerRetired);
    }

    /// <summary>Queues a drive to an absolute pose in the robot's current world origin.</summary>
    // fidelity: M12-023, M12-024
    // GotoPose handler 0x0052A11C..0x0052A20C and single-goal ctor 0x0055A3D4:
    // DriveToPoseAction(robot, GotoPoseTarget, lowerHead:false, manual:false,
    //                   (10,10,10), Radians(0x3E32B8C2), 4.0f, 1.0f).
    // The level byte is unread. Message +0x34 is the profile's custom flag, tested at 0x0052A1F6.
    public Task<AiDriveActionResult> QueueAiGotoPoseAsync(float xMm, float yMm, float angleRad,
        CancellationToken cancellationToken = default) =>
        QueueAiGotoPoseAsync(xMm, yMm, angleRad, null, cancellationToken);

    public Task<AiDriveActionResult> QueueAiGotoPoseAsync(float xMm, float yMm, float angleRad,
        Manipulation.PathMotionProfile? motionProfile, CancellationToken cancellationToken) =>
        QueueAiPoseCoreAsync(xMm, yMm, angleRad, motionProfile, false, cancellationToken);

    internal Task<AiDriveActionResult> QueueAiStockRoamAsync(float xMm, float yMm, float angleRad,
        CancellationToken cancellationToken) => QueueAiPoseCoreAsync(xMm, yMm, angleRad, null, true, cancellationToken);

    private async Task<AiDriveActionResult> QueueAiPoseCoreAsync(float xMm, float yMm, float angleRad,
        Manipulation.PathMotionProfile? motionProfile, bool stockRoam, CancellationToken cancellationToken)
    {
        if (!float.IsFinite(xMm) || !float.IsFinite(yMm) || !float.IsFinite(angleRad))
            return new(false, null, "Pose coordinates and angle must be finite");
        if (cancellationToken.IsCancellationRequested) return new(false, null, "Request cancelled before admission");
        var engine = _robot.Engine;
        var owner = engine.Robot;
        Manipulation.DriveToPoseAction action;
        Manipulation.NativeStockRoamingRunner? roaming = null;
        Task<AiHeadActionResult> task;
        using (engine.EnterSynchronousOwner())
        {
            if (cancellationToken.IsCancellationRequested) return new(false, null, "Request cancelled before admission");
            if (owner is null || !AiOwnerReady(engine, owner)) return new(false, null, "Robot is not ready for an action");
            if (stockRoam && !owner.C2ExploreFloorConfirmed) return new(false, null, "Operator floor confirmation is absent or revoked");
            var runtime = owner.NativeBehaviorRuntime;
            if (runtime is null || runtime.IsRetired || runtime.Manipulation is not { } manipulation || !owner.HasExternalInterface)
                return new(false, null, "MISSING: original pose-drive owner unavailable");
            uint tag = AllocateAiTag();
            if (tag == 0) return new(false, null, "No external action tag is available");
            bool Current() => !owner.Lifetime.Destroying && ReferenceEquals(engine.Robot, owner) &&
                !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime, runtime) &&
                (!stockRoam || owner.C2ExploreFloorConfirmed);
            using (manipulation.World.EnterPoseMutation())
            {
                if (!owner.TryGetNativeOriginOwner(owner.CurrentOriginId, out var origin) || origin?.Node is null)
                {
                    engine.EmitStackLog("MISSING: M12-023 GotoPose handler world origin (0x0052A146) unavailable");
                    return new(false, null, "MISSING: original world origin unavailable");
                }
                if(engine.Options.C2.SurfaceBoundary && engine.SurfaceBoundary.Current(owner,manipulation.World) is {} surface &&
                    !surface.Allows(new(xMm,yMm)))
                    return new(false,null,"Goal outside the charger-anchored surface boundary or footprint clearance");
                // 0x0052A128..0x0052A196: Radians about Z, (x,y,0), GetWorldOrigin, then name.
                var rotation = Vision.Rotation3d.FromAngleAxis(new Radians(angleRad).Value, new Vision.Vec3(0, 0, 1));
                using var goal = new Vision.Pose3d(rotation, new Vision.Vec3(xMm, yMm, 0), "GotoPoseTarget", origin);
                action = new Manipulation.DriveToPoseAction(manipulation, false, false, owner, Current);
                action.SetNativeGoals(new[] { goal });
            }
            ActionRunner parent = action;
            if (stockRoam)
            {
                // BehaviorLookAround 0x005C4A5E..0x005C4AF2: parallel head/lift,
                // then the single-goal DriveToPose (0x005C4A4A). Head -5 degrees,
                // tolerance 0x3D0EFA35, variability zero; lift 32mm, 5mm, zero.
                var head = CreateNativeHeadChild(-5f * MathF.PI / 180, GameHeadToleranceRad,
                    ActionDefaultHeadSpeedRadPerSec, ActionDefaultHeadAccelRadPerSec2, owner, Current);
                var lift = CreateNativeLiftChild(32, 5, owner, Current);
                var pose = new CompoundActionParallel(() => engine.Timer.SecondsF, head, lift);
                parent = roaming = new Manipulation.NativeStockRoamingRunner(owner, Current, pose, action);
            }
            task = AdmitAiAction(parent, owner, tag, cancellationToken, "Native pose drive ended", true,
                () => Current() && AiOwnerReady(engine, owner), motionProfile);
        }
        var result = await task.ConfigureAwait(false);
        return new(result.Admitted, result.EngineResult,
            (roaming?.HostUnavailable ?? action.HostUnavailable) is { } gap ? "MISSING: " + gap : result.Detail, result.OwnerRetired);
    }

    /// <summary>
    /// Queues a straight drive after existing actions. Cancellation addresses this runner, but its native
    /// destructor aborts the robot's active shared path and driving animation, even if this drive was pending.
    /// </summary>
    public Task<AiDriveActionResult> QueueAiDriveStraightAsync(float distanceMm, float speedMmps,
        bool shouldPlayAnimation = true, CancellationToken cancellationToken = default) =>
        QueueAiDriveStraightAsync(distanceMm,speedMmps,shouldPlayAnimation,cancellationToken,null);

    // C2 host lifecycle hook; the baseline runner and wire path are unchanged.
    internal async Task<AiDriveActionResult> QueueAiDriveStraightAsync(float distanceMm,float speedMmps,
        bool shouldPlayAnimation,CancellationToken cancellationToken,Action? onEnded)
    {
        var engine=_robot.Engine;
        var owner=engine.Robot;
        if(!float.IsFinite(distanceMm)||!float.IsFinite(speedMmps))
            return new(false,null,"Drive distance and speed must be finite");
        if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
        Task<AiHeadActionResult> task;
        using(engine.EnterSynchronousOwner())
        {
            if(cancellationToken.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
            if(owner is null || !AiOwnerReady(engine,owner))return new(false,null,"Robot is not ready for an action");
            var runtime=owner.NativeBehaviorRuntime;
            if(runtime is null || runtime.IsRetired || runtime.Manipulation is not { } manipulation)
                return new(false,null,"MISSING: original robot drive and manipulation owners unavailable");
            uint tag=AllocateAiTag();
            if(tag==0)return new(false,null,"No external action tag is available");
            var action=new Manipulation.DriveStraightAction(manipulation,owner,distanceMm,speedMmps,shouldPlayAnimation){HostDriveEnded=onEnded};
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native straight-drive action ended",true,
                ()=>AiOwnerReady(engine,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime));
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,result.Detail,result.OwnerRetired);
    }

    /// <summary>Queues a native turn after existing actions. Cancellation addresses this exact action.</summary>
    public async Task<AiTurnActionResult> QueueAiTurnInPlaceAsync(float angleRad, float speedRadPerSec, float accelRadPerSec2,
        float toleranceRad = 0, bool absolute = false, CancellationToken cancellationToken = default)
    {
        if (!float.IsFinite(angleRad) || !float.IsFinite(speedRadPerSec) || !float.IsFinite(accelRadPerSec2) || !float.IsFinite(toleranceRad))
            return new(false,null,"Turn inputs must be finite");
        if (cancellationToken.IsCancellationRequested) return new(false,null,"Request cancelled before admission");
        var engine=_robot.Engine;
        var owner=engine.Robot;
        Task<AiHeadActionResult> task;
        Vision.NativeTurnInPlaceRunner action;
        using (engine.EnterSynchronousOwner())
        {
            if (cancellationToken.IsCancellationRequested) return new(false,null,"Request cancelled before admission");
            if (owner is null || !AiOwnerReady(engine,owner)) return new(false,null,"Robot is not ready for an action");
            var runtime=owner.NativeBehaviorRuntime;
            if (runtime is null || runtime.IsRetired || runtime.Manipulation is not { } manipulation)
                return new(false,null,"MISSING: original robot turn owner unavailable");
            uint tag=AllocateAiTag();
            if (tag==0) return new(false,null,"No external action tag is available");
            action=new Vision.NativeTurnInPlaceRunner(manipulation,owner,angleRad,speedRadPerSec,accelRadPerSec2,toleranceRad,absolute);
            task=AdmitAiAction(action,owner,tag,cancellationToken,"Native turn action ended",true,
                ()=>AiOwnerReady(engine,owner) && !runtime.IsRetired && ReferenceEquals(owner.NativeBehaviorRuntime,runtime));
        }
        var result=await task.ConfigureAwait(false);
        return new(result.Admitted,result.EngineResult,result.Detail,result.OwnerRetired,result.Admitted ? action.PreparedCompletionUnion : null);
    }

    private uint AllocateAiTag()
    {
        for(int i=0;i<1_000_000;i++)
        {
            _nextAiTag=_nextAiTag==1_000_000?1:_nextAiTag+1;
            if(!ActionRunnerTagCounter.Global.IsInUse(_nextAiTag))return _nextAiTag;
        }
        return 0;
    }

    internal Task<AiHeadActionResult> QueueAiInspectCustomLoadAsync(uint objectId,float radians,CancellationToken token)=>
        QueueAiMoveAsync(radians,true,token,objectId);
    private Task<AiHeadActionResult> QueueAiMoveAsync(float value, bool head, CancellationToken cancellationToken, uint? inspectCustomLoad=null)
    {
        var engine = _robot.Engine;
        var owner = engine.Robot;
        if (!float.IsFinite(value))
            return Task.FromResult(new AiHeadActionResult(false, null, head ? "Head angle must be finite" : "Lift height must be finite"));
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new AiHeadActionResult(false, null, "Request cancelled before admission"));
        using var lease = engine.EnterSynchronousOwner();
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new AiHeadActionResult(false, null, "Request cancelled before admission"));
        if (owner is null || !AiOwnerReady(engine, owner))
            return Task.FromResult(new AiHeadActionResult(false, null, "Robot is not ready for an action"));
        // C2 explicit inspection of a known custom grip load. Native
        // MoveHeadToAngle ctor bounds remain (0x00547F44..0x0054803A); only
        // the host clear-view policy is omitted for this one head action.
        if(inspectCustomLoad is uint loadId &&
            (!head||!engine.Options.C2.CustomPickup||owner.CarryingOwner?.CarriedObjectId!=loadId||
            _robot.LocalizationWorld.GetLocatedObjectByIdHelper(loadId)?.C2Pickable(owner)!=true||
            _robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||_robot.Sensors.CliffDetectedByEvent||
            _robot.Sensors.CliffDetectedNow||!_robot.Sensors.CliffSensorEnabled||
            owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(Behavior.ReactionTrigger.CliffDetected)!=true||
            owner.ActionList.ExternalActionsDisabled||_robot.Sensors.OnChargerContacts||_robot.Sensors.OnChargerPlatform))
            return Task.FromResult(new AiHeadActionResult(false,null,"Custom load inspection refused: load or safety state changed"));
        C2CarryViewReport? carryView=null;
        if(head && inspectCustomLoad is null && engine.Options.C2.CarryGuard &&
            (owner.C2CarryGuardActive || owner.CarryingOwner?.IsCarryingObject==true))
        {
            var state=owner.StoredState;
            if(state is not { } live)return Task.FromResult(new AiHeadActionResult(false,null,"Carry-view: no lift state"));
            var vision=_robot.VisionModeRecipient;
            float height=live.LiftHeightMm;
            float? limit=vision?.NativeOuterCalibrationFor(owner) is { } cal
                ? C2CarryView.HighestClearHead(cal,vision.World.LiftOccluderPoints,height):null;
            if(limit is null && value>live.HeadAngle)
                return Task.FromResult(new AiHeadActionResult(false,null,"Carry-view: no clear calibrated head angle; set the load down to look up")
                {CarryView=new(value,live.HeadAngle,height,null,true,"clearance unavailable")});
            float applied=limit is { } cap?Math.Min(value,cap):value;
            carryView=new(value,applied,height,limit,applied!=value,applied!=value?"lift view clearance":"requested angle retained");
            value=applied;
        }
        Manipulation.ManipulationSystem? placement = null;
        if (!head && value == LowDockHeightMm)
        {
            if (owner.CarryingOwner is not { } carrying)
                return Task.FromResult(new AiHeadActionResult(false, null, "MISSING: carrying state is unavailable for the 32 mm lift request"));
            if ((carrying.CarriedObjectId ?? uint.MaxValue) != uint.MaxValue)
            {
                placement = owner.NativeBehaviorRuntime?.Manipulation;
                if (placement is null || owner.DockingOwner is null || owner.BehaviorManagerOwner is null || !owner.HasExternalInterface)
                    return Task.FromResult(new AiHeadActionResult(false, null, "MISSING: original placement owners or vision interface unavailable"));
            }
        }

        uint tag = AllocateAiTag();
        if (tag == 0) return Task.FromResult(new AiHeadActionResult(false, null, "No external action tag is available"));
        ActionRunner action = placement is not null ? new Manipulation.NativePlaceGroundRunner(placement, owner) : head
            ? BuildHeadAction(value, DefaultHeadSpeedRadPerSec, DefaultHeadAccelRadPerSec2, 0, null)
            : BuildLiftAction(value, DefaultLiftSpeedRadPerSec, DefaultLiftAccelRadPerSec2, 0, null, false);
        var pending=AdmitAiAction(action,owner,tag,cancellationToken,placement is not null ? "Native placement action ended" : head ? "Native head action ended" : "Native lift action ended",false);
        return carryView is null?pending:WithCarryView(pending,carryView);
    }

    private static async Task<AiHeadActionResult> WithCarryView(Task<AiHeadActionResult> pending,C2CarryViewReport report)
    {
        var result=await pending.ConfigureAwait(false);
        return result with {CarryView=report,Detail=report.Clamped?result.Detail+"; C2:carry-guard head request clamped":result.Detail};
    }

    private Task<AiHeadActionResult> AdmitAiAction(ActionRunner action,EngineRobot owner,uint tag,CancellationToken cancellationToken,string detail,bool retireFailedTag,Func<bool>? admissionValid=null,Manipulation.PathMotionProfile? motionProfile=null,Action<uint>? admitted=null)
    {
        var engine=_robot.Engine;
        if (owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot, owner) || admissionValid is not null && !admissionValid())
        {
            action.RetireNeverAdmittedTree();
            return Task.FromResult(new AiHeadActionResult(false, null, "Robot or drive readiness changed before admission", owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot,owner)));
        }
        if (cancellationToken.IsCancellationRequested)
        {
            action.RetireNeverAdmittedTree();
            return Task.FromResult(new AiHeadActionResult(false, null, "Request cancelled before admission"));
        }
        var completion = new TaskCompletionSource<(uint Result, bool OwnerRetired)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (action is MoveAction move) { move.AiNativeEnded = completion; move.AiOwner = owner; }
        else if(action is Manipulation.NativePlaceGroundRunner ground)ground.AiNativeEnded=completion;
        else if(action is Vision.NativeTurnInPlaceRunner turn)turn.AiNativeEnded=completion;
        else if(action is Manipulation.NativePickupObjectRunner pickup)pickup.AiNativeEnded=completion;
        else if(action is Manipulation.NativeDriveToPickupBeaconRunner drivePickup)drivePickup.AiNativeEnded=completion;
        else if(action is Animation.TriggerAnimationAction animation)animation.AiNativeEnded=completion;
        else if(action is Vision.NativeTrackFaceRunner trackFace)trackFace.AiNativeEnded=completion;
        else if(action is Vision.NativeLastFaceRunner lastFace)lastFace.AiNativeEnded=completion;
        else if(action is Vision.NativeTurnTowardsObjectRunner turnObject)turnObject.AiNativeEnded=completion;
        else if(action is Manipulation.NativeDriveToRollRunner roll){roll.AiNativeEnded=completion;roll.AiOwner=owner;}
        else if(action is Manipulation.NativeDriveToMountChargerRunner mount){mount.AiNativeEnded=completion;mount.AiOwner=owner;}
        else if(action is Manipulation.AiCubeTrickCompound trick)trick.AiNativeEnded=completion;
        else if(action is Manipulation.NativeDriveToPlaceOnBeaconRunner placeOn){placeOn.AiNativeEnded=completion;placeOn.AiOwner=owner;}
        else if (action is Manipulation.NativeStockRoamingRunner stockRoam) stockRoam.AiNativeEnded = completion;
        else if (action is Manipulation.DriveToPoseAction pose) pose.AiNativeEnded = completion;
        else ((Manipulation.DriveStraightAction)action).AiNativeEnded=completion;
        bool tagSet = action.SetTag(tag);
        if (!tagSet)
        {
            if(retireFailedTag){action.Reset(false);action.RetireNeverAdmittedTree();}
            else {action.Prep();action.WatcherEnding();}
            return Task.FromResult(new AiHeadActionResult(false, null, "Action tag was unavailable"));
        }
        if(owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot,owner) || cancellationToken.IsCancellationRequested || admissionValid is not null && !admissionValid())
        {
            action.RetireNeverAdmittedTree();
            return Task.FromResult(new AiHeadActionResult(false,null,"Robot changed or request cancelled before admission",owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot,owner)));
        }
        bool disabled = owner.ActionList.ExternalActionsDisabled;
        IDisposable? freeplay = null;
        try { if (!disabled) freeplay = owner.NativeBehaviorRuntime?.BeginAiCommand(); }
        catch
        {
            action.RetireNeverAdmittedTree();
            throw;
        }
        try
        {
            bool Current() => !owner.Lifetime.Destroying && ReferenceEquals(engine.Robot, owner);
            if (!Current() || cancellationToken.IsCancellationRequested || admissionValid is not null && !admissionValid())
            {
                action.RetireNeverAdmittedTree();
                return Task.FromResult(new AiHeadActionResult(false, null, "Robot changed or request cancelled before admission", !Current()));
            }
            if (motionProfile is { IsCustom: true }) Path.SetNativeCustomMotionProfileForAction(owner, motionProfile, action);
            disabled = owner.ActionList.ExternalActionsDisabled;
            if (action is MoveAction registered) lock (_gate) _actions.Add(registered);
            int queued = owner.ActionList.QueueActionGuardedAtEnd(action, 0, Current);
            if (disabled || queued != 0)
            {
                if (action.CanDetachWatcherForRetirement())
                {
                    action.Watcher = null; action.RetireNeverAdmittedTree();
                    if (action is MoveAction detached) lock (_gate) _actions.Remove(detached);
                }
                return Task.FromResult(new AiHeadActionResult(false, null, disabled ? "External actions are disabled by a reaction" : "Action admission failed", !Current()));
            }
            action.HostCaller = ActionRunner.CallerContext.Value;
            action.HostReply = ActionRunner.ReplyContext.Value;
            admitted?.Invoke(action.Tag);
            var task = AwaitAiMove(action, completion, owner, cancellationToken, detail, freeplay);
            freeplay = null; // The terminal action owns the activity handoff from here.
            return task;
        }
        finally { freeplay?.Dispose(); }
    }

    private async Task<AiHeadActionResult> AwaitAiMove(ActionRunner action, TaskCompletionSource<(uint Result, bool OwnerRetired)> completion, EngineRobot owner, CancellationToken token, string detail, IDisposable? freeplay)
    {
        using var registration = token.Register(() => _robot.Engine.PostGameMessage(() =>
        {
            if (owner.Lifetime.Destroying || !ReferenceEquals(_robot.Engine.Robot, owner)) return;
            if (owner.ActionList.ContainsRunner(action)) owner.ActionList.Cancel(action.Tag);
        }));
        try
        {
            var ended = await completion.Task.ConfigureAwait(false);
            return new AiHeadActionResult(true, ended.Result, action.GetTrackLockDetail(ended.Result) ?? detail, ended.OwnerRetired);
        }
        finally
        {
            // WatcherEnding precedes queue unlink. Resume only after the action has left its queue.
            using var lease = _robot.Engine.EnterSynchronousOwner();
            freeplay?.Dispose();
        }
    }

    internal CozmoMotion(CozmoRobot robot)
    {
        _robot = robot;
        Path = new PathComponent(robot);
        robot.Engine.PathComponentConstructed=Path.Attach;
        robot.Engine.PathSegmentRoute=seg=>{if(robot.Engine.Robot is {} owner)owner.ActionList.WithGate(()=>Path.UpdateCurrentPathSegment(seg));else Path.UpdateCurrentPathSegment(seg);};
        robot.Engine.PathComponentTick=()=>{if(robot.Engine.Robot is {} owner)owner.ActionList.WithGate(Path.Update);else Path.Update();};
        // fidelity: M4-003, M4-016
        // Batch 2: the head/lift actions are IActionRunner subclasses queued on Robot::Update's ActionList
        // (0x005140BC), so the list tick drives their IAction::UpdateInternal timeout/CheckIfDone
        // (0x00540D1A..0x00540E80). The old per-tick ActionRunnerUpdate hook is gone.
    }

    // ------------------------------------------------------------ MovementComponent state

    // fidelity: M4-005
    /// <summary>MC+8: 0 at construction (0x0063DA7C).</summary>
    private byte _actionIdCounter;
    // fidelity: M13-021
    /// <summary>MovementComponent's ObjectID (+0x1C, value +0x20), initialized to -1 at 0x0063DA86.
    /// The tracking-action writers remain owned by M4/M13; with no tracking action this stays -1.</summary>
    internal int HeadTrackingObjectId { get; set; } = -1;

    /// <summary>Track bits (M4-014): HEAD 1, LIFT 2, BODY 4.</summary>
    public const byte HeadTrack = 1, LiftTrack = 2, BodyTrack = 4;

    // fidelity: M4-031, M4-014
    /// <summary>
    /// MovementComponent::LockInfo, the node value of one lock tree: the first string at node+0x10 is the key the tree is
    /// ordered and searched by, the second at node+0x1C is printed by PrintLockState (0x00640098 LockTracks takes both;
    /// 0x0063FE5C UnlockTracks builds its search entry from the key and an empty second string).
    /// </summary>
    private sealed record LockInfo(string Key, string Debug);

    /// <summary>
    /// The lock sets per track bit (MC+0x28 + 12*bit: a std::multiset&lt;LockInfo&gt;, begin/end/count). Kept in tree order:
    /// ordered by the key's bytes (memcmp over the shorter length, then the shorter first, as the inline compare in
    /// 0x00642522..0x00642572 does), an equal key inserted after the existing ones (__emplace_multi).
    /// </summary>
    private readonly List<LockInfo>[] _trackLocks = { new(), new(), new(), new(), new(), new(), new(), new() };

    private static int CompareKeys(string a, string b) =>
        Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b));

    /// <summary>__tree::find: the lowest entry whose key equals <paramref name="key"/>, or -1.</summary>
    private static int FindLock(List<LockInfo> tree, string key)
    {
        for (int i = 0; i < tree.Count; i++)
        {
            int c = CompareKeys(tree[i].Key, key);
            if (c < 0) continue;                       // lower_bound: first entry not less than the key
            return CompareKeys(key, tree[i].Key) < 0 ? -1 : i;
        }
        return -1;
    }

    /// <summary>__emplace_multi: insert after every entry whose key is not greater.</summary>
    private static void InsertLock(List<LockInfo> tree, LockInfo info)
    {
        int at = tree.Count;
        for (int i = 0; i < tree.Count; i++)
            if (CompareKeys(info.Key, tree[i].Key) < 0) { at = i; break; }
        tree.Insert(at, info);
    }
    /// <summary>The direct drive's lock holder, MC+0xC4.</summary>
    // fidelity: M4-026, M4-014
    /// <summary>
    /// The five constructor strings 0x0063DA5C..0x0063DB38 (20261010-m4-movement-leftover-rows.md row 1): +0xBC, +0xC0, +0xC4, +0xC8,
    /// +0xCC (and +0xD0 "OnChargerInSDK" below). They are lock keys and debug names of the direct-drive helper.
    /// </summary>
    private const string DirectDriveWheels = "DirectDriveWheels", DirectDriveHead = "DirectDriveHead", DirectDriveLift = "DirectDriveLift",
                         DirectDriveArc = "DirectDriveArc", DirectDriveTurnInPlace = "DirectDriveTurnInPlace";
    /// <summary>MC+0xB8 (body), +0xB9 (head), +0xBA (lift): this direct drive holds the track.</summary>
    private bool _ddBody, _ddHead, _ddLift;
    /// <summary>
    /// MC+0xD4, "direct drive is disabled": 0 from the constructor (0x0063DB0C). Nothing in this stack sets it (its
    /// writers are not in the M4 inventory), so it stays 0.
    /// </summary>
    private bool _directDriveDisabled;

    // fidelity: M4-001
    /// <summary>Robot+0x2FC: −0.436332 from the constructor (MA22, 0x0051007C..0x00510086); written by RS6.</summary>
    private float _headAngle = MinHeadAngleRad;
    /// <summary>MC+0xA, +0xB, +0xC: head, lift and body moving (M2 status bits: !HEAD_IN_POS, !LIFT_IN_POS, ARE_WHEELS_MOVING).</summary>
    private bool _headMoving, _liftMoving, _bodyMoving;
    /// <summary>Robot+0x300: the lift angle from the last handled state (RS7), radians; null before any.</summary>
    private float? _liftAngle;

    private readonly List<MoveAction> _actions = new();

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the state right after construction, for a removed robot (CB33, CC26, CC27): the action-id and lock-owner
    /// counters at 0, no track locks, direct drive holding nothing, the head at −25° and no motor moving. A move in
    /// flight ends as timed out without anything sent.
    /// </summary>
    internal void ResetToConstructed()
    {
        MoveAction[] ending;
        lock (_gate)
        {
            _actionIdCounter = 0;
            foreach (var s in _trackLocks) s.Clear();
            _ddBody = _ddHead = _ddLift = false;
            _directDriveDisabled = false;
            _headAngle = MinHeadAngleRad;
            HeadTrackingObjectId = -1;
            _headMoving = _liftMoving = _bodyMoving = false;
            _liftAngle = null;
            ending = _actions.ToArray();
            _actions.Clear();
            Path.ResetToConstructed();
        }
        // M1-025: a move in flight ends as timed out without anything sent. The queued runners are cancelled and
        // deleted (which runs their destructor tail); the Done tasks already cleared above complete here.
        _robot.Engine.Robot?.ActionList.Cancel(-1);
        foreach (var a in ending) a.Done.TrySetResult(new MotionOutcome(MotionResult.TimedOut, $"{a.What}: the robot was removed"));
    }

    // fidelity: M4-003
    /// <summary>
    /// A new IActionRunner tag (+0x60) from the one global counter every action draws from, as text: the lock
    /// owner key <c>to_string(+0x60)</c> (LockTracks 0x00540584..0x0054058a via 0x004f0f4c). C1/U5: the counter
    /// is <c>IActionRunner::sTagCounter</c>, global, not per robot. An action that is not a head or lift move (an
    /// animation action, M8-007) takes its owner key here so no two actions share one.
    /// </summary>
    internal string NextActionTag() => ActionRunnerTagCounter.Global.NextIdTag().ToString();

    // fidelity: M4-005
    /// <summary>
    /// MA8: the u8 counter at MC+8 is pre-incremented (MoveHeadToAngle 0x006407D8..0x006407E6, MoveLiftToHeight
    /// 0x0064070C..0x0064071A, GetNextMotorActionID 0x006406EC..0x006406F4), so ids run 1..255, 0, 1, ... and head,
    /// lift and body share it.
    /// </summary>
    internal byte NextActionId()
    {
        lock (_gate) return unchecked(++_actionIdCounter);
    }

    // fidelity: M13-021 - native component primitives, no action/track/connection gate.
    internal uint MoveHeadToAngle(float angle, float speed, float accel, float duration, out byte id, EngineRobot? scopedOwner = null, Func<bool>? current = null)
    {
        if(current is not null && !current()){id=0;return 1;}
        id = NextActionId();
        var message = new SetHeadAngle(angle, speed, accel, duration, id);
        return (scopedOwner is null ? _robot.SendMessage(message, reliable: true) : scopedOwner.SendCheckedOwned(message,current)) ? 0u : 1u;
    }
    // MovementComponent::EnableLiftPower 0x00640634/0x00640654; exact tag 0x50 payload [motor 2, bool].
    internal bool SetNativeLiftPower(EngineRobot owner,bool enable)
        =>SetNativeMotorPower(owner,MotorID.MOTOR_LIFT,enable);

    // MovementComponent lift/head power, 0x00640634 / 0x006406CC.
    internal bool SetNativeMotorPower(EngineRobot owner,MotorID motor,bool enable)
        =>ReferenceEquals(_robot.Engine.Robot,owner) && _robot.SendMessage(new EnableMotorPower
            {Field0=(byte)motor,Field1=enable?(byte)1:(byte)0},reliable:true,flush:false);
    internal uint TurnInPlace(float angle, float speed, float accel, float tolerance, ushort halfRevs, bool absolute, out byte id, EngineRobot? scopedOwner = null, Func<bool>? current = null)
    {
        if(current is not null && !current()){id=0;return 1;}
        id = NextActionId();
        var message = new SetBodyAngle { AngleRad=angle, MaxSpeedRadPerSec=speed, AccelRadPerSec2=accel,
            ToleranceRad=tolerance, NumHalfRevolutions=halfRevs, IsAbsolute=absolute, ActionId=id };
        return (scopedOwner is null ? _robot.SendMessage(message, reliable: true) : scopedOwner.SendCheckedOwned(message,current)) ? 0u : 1u;
    }

    // fidelity: M4-001
    /// <summary>
    /// The engine's head limits, written as the engine's float bits. MoveHeadToAngleAction clips a rescaled commanded
    /// angle against them with warnings (MA9, 0x00547F44 min / 0x00547FC2 max; the 2026-09-29 audit corrected the
    /// decimal-rounded 0xBEDF66E8/0x3F46D3FA to 0xBEDF66F3/0x3F46D3F2), and RS6 clamps a reported one (M2 App. B)
    /// against the OOB thresholds.
    /// </summary>
    public static readonly float MinHeadAngleRad = BitConverter.Int32BitsToSingle(unchecked((int)0xBEDF66F3));   // -25 degrees
    public static readonly float MaxHeadAngleRad = BitConverter.Int32BitsToSingle(unchecked((int)0x3F46D3F2));   // +44.5 degrees
    /// <summary>RS6: a reported head angle below this (−28°, 0xBEFA35DD) is stored as −25°.</summary>
    internal static readonly float ReportedHeadLowOob = BitConverter.Int32BitsToSingle(unchecked((int)0xBEFA35DD));
    /// <summary>RS6: a reported head angle above this (47.5°, 0x3F543B67) is stored as 44.5°.</summary>
    internal static readonly float ReportedHeadHighOob = BitConverter.Int32BitsToSingle(unchecked((int)0x3F543B67));

    // fidelity: M4-002
    /// <summary>
    /// The lift preset table at 0x00C54684 (MA14): key 0 LowDock 32, key 1 HighDock 76, key 2 HeightCarry 92, key 3
    /// OutOfFOV −1. MoveLiftToHeightAction::Init clamps a height in [0, ∞) outside [32, 92] with a warning, and sends
    /// a negative height to whichever of preset 0 and preset 2 is nearer the current height (MA13).
    /// </summary>
    public const float LowDockHeightMm = 32.0f, HighDockHeightMm = 76.0f, CarryHeightMm = 92.0f, OutOfFovHeightMm = -1.0f;
    public const float MinLiftHeightMm = LowDockHeightMm;
    public const float MaxLiftHeightMm = CarryHeightMm;
    /// <summary>
    /// Wheel speed the robot is documented to accept, from PyCozmo. Beyond this the robot clamps, it does
    /// not fault, so this is advisory. The engine's own ceiling was not located.
    /// </summary>
    public const float MaxWheelSpeedMmps = 200.0f;

    /// <summary>True while the robot says at least one wheel is turning.</summary>
    public bool WheelsMoving => _robot.State.Latest?.Has(RobotStatusFlag.AreWheelsMoving) ?? false;
    /// <summary>Left and right wheel speed in mm/s, as the robot reports them.</summary>
    public (float Left, float Right) WheelSpeeds =>
        _robot.State.Latest is { } s ? (s.LwheelSpeedMmps, s.RwheelSpeedMmps) : (0f, 0f);

    /// <summary>Robot+0x2FC as the engine keeps it: −25° until the head is calibrated, then the RS6-clamped report.</summary>
    public float HeadAngleRad { get { lock (_gate) return _headAngle; } }
    // Vision holds the pose tree while publishing; motion can log while holding _gate.
    // A single atomic snapshot avoids taking that lock in the reverse order.
    internal float ObservationHeadAngleRad => Volatile.Read(ref _headAngle);
    /// <summary>MC+0xA/+0xB/+0xC: whether the head, lift and body are moving, from the last handled state.</summary>
    public bool HeadMoving { get { lock (_gate) return _headMoving; } }
    public bool LiftMoving { get { lock (_gate) return _liftMoving; } }
    public bool BodyMoving { get { lock (_gate) return _bodyMoving; } }

    /// <summary>MC+0xB8 || +0xB9 || +0xBA: direct drive holds a track (M4 MA1; read by the M10 C7 unlock rule).</summary>
    internal bool DirectDriveHoldsAnyTrack { get { lock (_gate) return _ddBody || _ddHead || _ddLift; } }
    /// <summary>MC+0xD4, "direct drive is disabled" (M4 MA1; read by the M10 C7 unlock rule).</summary>
    internal bool DirectDriveDisabled { get { lock (_gate) return _directDriveDisabled; } set { lock (_gate) _directDriveDisabled = value; } }

    /// <summary>The tracks currently locked by anyone, as a mask (M4-014).</summary>
    public byte LockedTracks
    {
        get
        {
            lock (_gate)
            {
                byte m = 0;
                for (int b = 0; b < _trackLocks.Length; b++) if (_trackLocks[b].Count > 0) m |= (byte)(1 << b);
                return m;
            }
        }
    }

    // fidelity: M4-004
    /// <summary>
    /// The engine has no calibration gate on direct motion (MA21): the only readers of Robot+0x314/+0x315 are
    /// 0x00511E1C, 0x00512378, 0x0051335E and 0x005151A6, and none of them gates DriveWheels, MoveHead or MoveLift;
    /// the engine reacts to calibration instead (MA20). The stack's old readiness gate - a state must already exist and
    /// the head and lift must have finished calibrating - is removed. The <c>requireCalibration</c> parameter is kept
    /// only so existing callers compile; it has no effect.
    /// </summary>
    private void Log(string line) => _robot.Engine.Log(line);

    // ------------------------------------------------------------------- track locks

    // fidelity: M4-014
    /// <summary>
    /// MovementComponent::LockTracks (MA3, 0x006400D0..0x00640188): a lock entry per bit; the bits whose lock set
    /// reaches size 1 are collected, and a non-zero mask sends DisableAnimTracks 0x9D {mask}, reliable.
    /// </summary>
    private void LockTracksLocked(byte mask, string who, string debugName = "", EngineRobot? scopedOwner = null)
    {
        byte newly = 0;
        for (int b = 0; b < _trackLocks.Length; b++)
        {
            if ((mask & (1 << b)) == 0) continue;
            InsertLock(_trackLocks[b], new LockInfo(who, debugName));
            if (_trackLocks[b].Count == 1) newly |= (byte)(1 << b);
        }
        // C2 overlay already covers this bit; native action locks still retain their owners.
        if ((scopedOwner ?? _robot.Engine.Robot)?.C2CliffHoldActive == true) newly &= unchecked((byte)~BodyTrack);
        if ((scopedOwner ?? _robot.Engine.Robot)?.C2CarryGuardActive == true) newly &= unchecked((byte)~LiftTrack);
        if (newly != 0)
        {
            var message=new DisableAnimTracks { Field0 = newly };
            if(scopedOwner is null)_robot.SendMessage(message);
            else scopedOwner.SendCheckedOwned(message);
        }
    }

    // fidelity: M4-014, M4-026
    /// <summary>
    /// MovementComponent::UnlockTracks (MA3, A10, 0x0063FE5C..0x0063FFDC). For each selected bit the lowest entry with the key
    /// is erased (__tree::find then erase); a missing key logs INFO "Tracks 0x%x are not currently locked by %s" (the whole
    /// u8 mask) and calls PrintLockState (0x0063FF76). The tree's count is then read again (0x0063FF7A), so a track that is
    /// empty adds its bit to the EnableAnimTracks mask whether the key was found or not (0x0063FF7E..0x0063FF88). The return
    /// value is OR'd only when the key was found and erased and the track still has entries (0x0063FF1A..0x0063FF22). The
    /// message goes only when the u8 mask is not zero (0x0063FF96), reliable and not hot, its result ignored.
    /// </summary>
    private bool UnlockTracksLocked(byte mask, string who, EngineRobot? scopedOwner = null, Func<bool>? current = null)
    {
        byte enable = 0;
        bool stillLocked = false;
        for (int b = 0; b < _trackLocks.Length; b++)
        {
            if(current is not null && !current())return stillLocked;
            if ((mask & (1 << b)) == 0) continue;
            var tree = _trackLocks[b];
            int at = FindLock(tree, who);
            if (at >= 0)
            {
                tree.RemoveAt(at);
                if (tree.Count != 0) stillLocked = true;
            }
            else
            {
                // sChanneledInfoF channel Unnamed (0x00BE3FEC via the literal at 0x0063FF44), row 2.
                _robot.Engine.EmitSourceLog(EngineLogLevel.Info, "Unnamed", "MovementComponent.UnlockTracks", $"Tracks 0x{mask:x} are not currently locked by {who}");
                // fidelity: M4-047 — this job checks the call boundary, not the separately settled M4-031 body.
                PrintLockStateLocked();
            }
            if (tree.Count == 0) enable |= (byte)(1 << b);
        }
        // C2 overlay remains a firmware animation-only lock, even when a native action unlocks.
        if ((scopedOwner ?? _robot.Engine.Robot)?.C2CliffHoldActive == true) enable &= unchecked((byte)~BodyTrack);
        if ((scopedOwner ?? _robot.Engine.Robot)?.C2CarryGuardActive == true) enable &= unchecked((byte)~LiftTrack);
        if (enable != 0)
        {
            var message=new EnableAnimTracks { Field0 = enable };
            if(scopedOwner is null)SendOnAbortPath(message);
            else scopedOwner.SendCheckedOwned(message,current);
        }
        return stillLocked;
    }

    // C2:cliff-hold-still; coalesce the extra firmware mask with native M4-014
    // without inserting a lock into the native IActionRunner admission tree.
    internal bool SetC2CliffAnimationTrack(EngineRobot owner, bool hold)
    {
        lock (_gate)
        {
            if (owner.Lifetime.Destroying || !ReferenceEquals(_robot.Engine.Robot, owner)) return false;
            if (IsTrackLockedLocked(BodyTrack)) return true;
            RobotMessage message = hold ? new DisableAnimTracks { Field0 = BodyTrack } : new EnableAnimTracks { Field0 = BodyTrack };
            return owner.SendCheckedOwned(message, () => owner.C2CliffHoldActive == hold);
        }
    }

    // C2 carry guard coalesces with native lift-track ownership, but does
    // not reserve a movement action track (the firmware mask is animation-only).
    internal bool SetC2CarryAnimationTrack(EngineRobot owner, bool hold)
    {
        lock (_gate)
        {
            if (owner.Lifetime.Destroying || !ReferenceEquals(_robot.Engine.Robot, owner)) return false;
            if (IsTrackLockedLocked(LiftTrack)) return true;
            RobotMessage message = hold ? new DisableAnimTracks { Field0 = LiftTrack } : new EnableAnimTracks { Field0 = LiftTrack };
            return owner.SendCheckedOwned(message, () => owner.C2CarryGuardActive == hold);
        }
    }

    // fidelity: M4-031
    /// <summary>
    /// AnimTrackHelpers::AnimTrackFlagsToString 0x006305E8 (D2/D3): the names of the set bits, joined with '+', each from
    /// EnumToString(AnimTrackFlag) 0x007BC250. Bits 0..6 are HEAD_TRACK, LIFT_TRACK, BODY_TRACK, FACE_IMAGE_TRACK,
    /// EVENT_TRACK, BACKPACK_LIGHTS_TRACK and AUDIO_TRACK (strings 0x00C20053..0x00C200A7); 0 is NO_TRACKS and 0xFF ALL_TRACKS.
    /// </summary>
    internal static string AnimTrackFlagsToString(byte flags)
    {
        // row 7: 0xFF and 0 are looked up before the bit loop (0x006305F2..0x0063062C): ALL_TRACKS (0x00C200B3), NO_TRACKS (0x00C20049).
        if (flags == 0xFF) return "ALL_TRACKS";
        if (flags == 0) return "NO_TRACKS";
        var sb = new StringBuilder();
        for (int bit = 0; bit < 8; bit++)
        {
            if ((flags & (1 << bit)) == 0) continue;
            // EnumToString(0x80) is NULL (0x007BC2B0) and the next instruction is strlen(NULL) with no check (0x0063071C): the original
            // crashes. Kept as a visible throw, not a label.
            if (bit == 7)
                throw new NotSupportedException("AnimTrackFlagsToString with bit 0x80 set (mask != 0xFF): the original calls strlen(NULL) at 0x0063071C and crashes");
            if (sb.Length != 0) sb.Append('+');
            sb.Append(AnimTrackNames[bit]);
        }
        return sb.ToString();
    }

    private static readonly string[] AnimTrackNames =
    {
        "HEAD_TRACK", "LIFT_TRACK", "BODY_TRACK", "FACE_IMAGE_TRACK", "EVENT_TRACK", "BACKPACK_LIGHTS_TRACK", "AUDIO_TRACK",
    };

    // fidelity: M4-031
    /// <summary>
    /// MovementComponent::PrintLockState 0x006410D8..0x006413CA (D1): tracks 0..7 in ascending order; an empty tree is skipped;
    /// each other track appends its name, ':', the tree's count as an unsigned decimal and a space, then for each entry in tree
    /// order the entry's second string (node+0x1C), '[', its key (node+0x10) and "] ", then a newline. One DEBUG record follows
    /// even when the text is empty: channel Unnamed (0x00BE3FEC), event "MovementComponent.LockState" (0x006414C8), format
    /// "%s" (0x006414E4). It sends nothing and opens no file.
    /// </summary>
    private void PrintLockStateLocked()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < _trackLocks.Length; i++)
        {
            var tree = _trackLocks[i];
            if (tree.Count == 0) continue;
            sb.Append(AnimTrackFlagsToString((byte)(1 << i))).Append(':')
              .Append(((uint)tree.Count).ToString(CultureInfo.InvariantCulture)).Append(' ');
            foreach (var e in tree) sb.Append(e.Debug).Append('[').Append(e.Key).Append("] ");
            sb.Append('\n');
        }
        _robot.Engine.EmitSourceLog(EngineLogLevel.Debug, "Unnamed", "MovementComponent.LockState", "" + sb);
    }

    /// <summary>PrintLockState as a diagnostic call (0x0063FF76 is its only engine call site).</summary>
    internal void PrintLockState() { lock (_gate) PrintLockStateLocked(); }

    // fidelity: M1-025
    // E11–E14: the message fields do not gate this per-Robot subscriber.
    // fidelity: M4-029, M4-030 — SDK ResetRobot recipients (EnableLightStates, EnableLiftPower, StopRobotForSdk): SDK mode is not supported (app boundary).
    private readonly string _sdkChargerOwner = "OnChargerInSDK"; // ctor 0x0063DADC
    private readonly byte _sdkChargerMask = 0x07; // ctor 0x0063DB10
    internal void OnExitSdkMode()
    {
        if (!_robot.State.OnCharger) return;
        lock (_gate) UnlockTracksLocked(_sdkChargerMask, _sdkChargerOwner);
    }

    private bool AreAllTracksLockedLocked(byte mask)
    {
        for (int b = 0; b < _trackLocks.Length; b++)
            if ((mask & (1 << b)) != 0 && _trackLocks[b].Count == 0) return false;
        return true;
    }

    private bool IsTrackLockedLocked(byte mask)
    {
        for (int b = 0; b < _trackLocks.Length; b++)
            if ((mask & (1 << b)) != 0 && _trackLocks[b].Count > 0) return true;
        return false;
    }

    // fidelity: M8-007
    /// <summary>
    /// <c>MovementComponent::AreAnyTracksLocked(mask)</c> 0x00640098's reader at <c>0x00540440</c>: any bit
    /// of <paramref name="mask"/> whose lock set is non-empty. <c>IActionRunner::Update</c> 0x00540370
    /// fails an action whose required tracks are locked with 0x03000019 (0x00540572..0x0054057C); it does not
    /// retry (M8-007, M4-003).
    /// </summary>
    public bool AreAnyTracksLocked(byte mask) { lock (_gate) return IsTrackLockedLocked(mask); }

    // MovementComponent::WhoIsLocking 0x006415C4..0x0064169A:
    // only requested nonempty trees, in ascending track order, then debug[key] entries
    // in multiset order, followed by two more spaces for each track.
    internal string WhoIsLocking(byte mask)
    {
        lock (_gate)
        {
            var description = new StringBuilder();
            for (int bit = 0; bit < _trackLocks.Length; bit++)
            {
                var tree = _trackLocks[bit];
                if ((mask & (1 << bit)) == 0 || tree.Count == 0) continue;
                description.Append(AnimTrackFlagsToString((byte)(1 << bit))).Append(" locked by ");
                foreach (var entry in tree)
                    description.Append(entry.Debug).Append('[').Append(entry.Key).Append("] ");
                description.Append("  ");
            }
            return description.ToString();
        }
    }

    // fidelity: M4-003
    /// <summary>
    /// <c>MovementComponent::AreAllTracksLockedBy(mask, owner)</c> (0x0064030C): every bit of
    /// <paramref name="mask"/> has <paramref name="owner"/> in its lock set. The ~IActionRunner stop gate
    /// (0x00541138/0x0054115E) only stops a track this action holds.
    /// </summary>
    public bool AreAllTracksLockedBy(byte mask, string owner)
    {
        lock (_gate)
        {
            for (int b = 0; b < _trackLocks.Length; b++)
                if ((mask & (1 << b)) != 0 && FindLock(_trackLocks[b], owner) < 0) return false;
            return true;
        }
    }

    /// <summary>
    /// <c>MovementComponent::LockTracks</c> 0x00640098: one owner entry per bit in the multiset. The engine's second string
    /// (the entry's node+0x1C, which PrintLockState prints) is <paramref name="debugName"/>. It does not select the lock owner.
    /// </summary>
    public void LockTracks(byte mask, string who, string? debugName = null, [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
    {
        lock (_gate) LockTracksLocked(mask, who, debugName ?? string.Empty);
    }
    internal void LockTracksOwned(byte mask,string who,string debugName,EngineRobot owner)
    { lock (_gate) if (!owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot,owner)) LockTracksLocked(mask,who,debugName,owner); }
    internal void UnlockTracksOwned(byte mask,string who,EngineRobot owner)
    { lock (_gate) if (!owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot,owner)) UnlockTracksLocked(mask,who,owner); }

    /// <summary><c>MovementComponent::UnlockTracks</c> 0x0063fe5c: remove the owner's entry per bit; true when a found key left its track still locked (A10).</summary>
    public bool UnlockTracks(byte mask, string who) { lock (_gate) return UnlockTracksLocked(mask, who); }

    // fidelity: M10-004
    /// <summary>
    /// <c>MovementComponent::CompletelyUnlockAllTracks</c> (C1, 0x00640F84, export 0x640F85): walk the per-track lock
    /// sets in ascending index; a track whose set is empty is skipped entirely; every non-empty set is cleared,
    /// whoever holds it, with no filter by lock name and no test of the direct-drive flags. For each cleared track it
    /// logs "Unlocking track %s" with the mask <c>1&lt;&lt;k</c> and sends one <c>EnableAnimTracks</c> whose 1-byte
    /// payload is the track index <c>k</c>, not the mask, reliable and non-hot. This stack models only the three
    /// motion tracks (head, lift, body; M4-014), so indices 0..2 are the only non-empty ones here; the engine walks
    /// 0..7. What the firmware does with an index instead of a mask is HARDWARE_ONLY (M10-004 <c>unresolved</c>): the
    /// byte is kept exact. Unlike <see cref="UnlockTracks"/>, it neither erases one holder nor accumulates one mask.
    /// </summary>
    public void CompletelyUnlockAllTracks()
    {
        lock (_gate)
        {
            for (int k = 0; k < _trackLocks.Length; k++)
            {
                if (_trackLocks[k].Count == 0) continue;                    // empty set: no log, no clear, no message
                // sChanneledInfoF 0x00640FD8, before clear and EnableAnimTracks.
                // 0x007BC2B0 returns null for bit 0x80. Bionic formats a null %s as "(null)".
                string name = k < AnimTrackNames.Length ? AnimTrackNames[k] : "(null)";
                _robot.Engine.EmitSourceLog(EngineLogLevel.Info, "Unnamed", "MovementComponent.UnlockAllTracks", $"Unlocking track {name}");
                _trackLocks[k].Clear();
                // Native 0x00640F84 sends the index (M10-004). C2 retains
                // the animation-only lift bit even across the manager's complete unlock.
                // In baseline keep the exact index byte, including zero.
                byte firmwareEnable = (byte)k;
                if (_robot.Engine.Robot?.C2CarryGuardActive == true && (firmwareEnable & LiftTrack) != 0)
                {
                    firmwareEnable &= unchecked((byte)~LiftTrack);
                    if (firmwareEnable == 0) continue;
                }
                _robot.SendMessage(new EnableAnimTracks { Field0 = firmwareEnable });
            }
        }
    }


    /// <summary>
    /// The motion-track mask for an animation's tracks: the engine's <c>IActionRunner</c> +0x54 mask uses the
    /// same head/lift/body bits (M4-014 <see cref="HeadTrack"/>/<see cref="LiftTrack"/>/<see cref="BodyTrack"/>);
    /// face/audio/lights/events have no motion track.
    /// </summary>
    public static byte MaskFor(Animation.AnimationTrack tracks)
    {
        byte m = 0;
        if ((tracks & Animation.AnimationTrack.Head) != 0) m |= HeadTrack;
        if ((tracks & Animation.AnimationTrack.Lift) != 0) m |= LiftTrack;
        if ((tracks & Animation.AnimationTrack.Body) != 0) m |= BodyTrack;
        return m;
    }

    // fidelity: M4-014
    /// <summary>
    /// DirectDriveCheckSpeedAndLockTracks (MA2, 0x0063EFB0..0x0063F0B8): |speed| &lt; 1e-5 (0x0063F0F8) clears the flag
    /// and unlocks the mask if all its tracks are locked; otherwise it sets the flag and locks the mask unless all its
    /// tracks are already locked.
    /// </summary>
    private void DirectDriveCheckSpeedAndLockTracksLocked(float speed, ref bool flag, byte mask, string key, string debug, Func<bool>? current = null, EngineRobot? scopedOwner = null)
    {
        if(current is not null && !current())return;
        // fidelity: M4-026
        // A9 / row 1b (0x0063EFB0..0x0063F0BC). The helper takes two strings: the lock key (stack argument 0) and a debug name (argument 1).
        if (Math.Abs(speed) < 1e-5f)
        {
            flag = false;
            // AreAllTracksLocked, then UnlockTracks; only a result of exactly 1 (a found key that left its track locked) logs.
            bool stillLocked = AreAllTracksLockedLocked(mask) && UnlockTracksLocked(mask, key, scopedOwner,current);
            if (current is not null && !current()) return;
            if (stillLocked)
            {
                // sErrorF event "MovementComponent.DirectDriveCheckSpeedAndLockTracks" (0x0063F036), format 0x0063F134: %s is the
                // mask's AnimTrackFlagsToString, %x the mask, then the debug name and the key. _errG is set (0x0063F08C), then the
                // debug-break gate (0x0063F090).
                _robot.Engine.EmitSourceLog(EngineLogLevel.Error, null, "MovementComponent.DirectDriveCheckSpeedAndLockTracks", $"Locks left on tracks {AnimTrackFlagsToString(mask)} [0x{mask:x}] after {debug}[{key}] unlocked");
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            }
        }
        else
        {
            flag = true;
            if (!AreAllTracksLockedLocked(mask)) LockTracksLocked(mask, key, debug);
        }
    }

    // fidelity: M4-014
    /// <summary>
    /// The direct-drive gates of the game DriveWheels/MoveHead/MoveLift handlers (MA1, MA1-lift): ignored while direct
    /// drive is disabled (MC+0xD4); ignored when this direct drive does not hold the track and someone holds it.
    /// </summary>
    private MotionOutcome? DirectDriveRefused(bool holds, byte mask, string what, string lockedName)
    {
        if (_directDriveDisabled)
        {
            // DriveWheels 0x0063ED9A, MoveHead 0x0063F50E, MoveLift 0x0063F752.
            _robot.Engine.EmitSourceLog(EngineLogLevel.Info, "Unnamed", $"MovementComponent.EventHandler.{what}",
                $"Ignoring {what} message while direct drive is disabled");
            return new MotionOutcome(MotionResult.Refused, $"{what} ignored: direct drive is disabled");
        }
        if (!holds && IsTrackLockedLocked(mask))
        {
            _robot.Engine.EmitSourceLog(EngineLogLevel.Info, null, $"MovementComponent.{lockedName}", "");
            return new MotionOutcome(MotionResult.Refused, $"{what} ignored: {lockedName}");
        }
        return null;
    }

    // ------------------------------------------------------------------- wheels

    // fidelity: M4-014, M4-006
    /// <summary>
    /// The game DriveWheels (MA1, 0x0063ED82..0x0063EE9A): the direct-drive gates, the BODY track lock for |l|+|r|
    /// (0x0063EE32..0x0063EE56), then DriveWheels verbatim, reliable. Policy M4-006 then confirms it against the wheel
    /// speeds the robot reports (35 % / 5 mm/s); the engine has no counterpart.
    /// </summary>
    public async Task<MotionOutcome> DriveWheelsAsync(float leftMmps, float rightMmps,
                                                      float leftAccelMmps2 = 0f, float rightAccelMmps2 = 0f,
                                                      TimeSpan? confirmWithin = null,
bool requireCalibration = true)
    {
        lock (_gate)
        {
            if (DirectDriveRefused(_ddBody, BodyTrack, "DriveWheels", "WheelsLocked") is { } no) return no;
            DirectDriveCheckSpeedAndLockTracksLocked(Math.Abs(leftMmps) + Math.Abs(rightMmps), ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveWheels);   // HandleMessage<DriveWheels> 0x0063ED74: key +0xBC at 0x0063EDEC, name +0xBC at 0x0063EE14 (MoveHead +0xC0 at 0x0063F560/0x0063F584, MoveLift +0xC4 at 0x0063F7A4/0x0063F7C8)
            _robot.SendMessage(new DriveWheels(leftMmps, rightMmps, leftAccelMmps2, rightAccelMmps2));
        }

        var outcome = await AwaitState(
            s => WheelMatches(s.LwheelSpeedMmps, leftMmps) && WheelMatches(s.RwheelSpeedMmps, rightMmps),
            confirmWithin ?? TimeSpan.FromSeconds(2));

        var (l, r) = WheelSpeeds;
        return outcome
            ? new MotionOutcome(MotionResult.Acknowledged,
                $"robot reports wheels at {l:F0}/{r:F0} mm/s, asked for {leftMmps:F0}/{rightMmps:F0}")
            : new MotionOutcome(MotionResult.TimedOut,
                $"robot reports wheels at {l:F0}/{r:F0} mm/s, asked for {leftMmps:F0}/{rightMmps:F0}");
    }

    // fidelity: M4-006
    /// <summary>Policy M4-006: whether one wheel's reported speed matches what it was asked for.</summary>
    internal static bool WheelMatches(float reported, float requested)
    {
        const float stopped = 5f;
        if (Math.Abs(requested) <= 0.01f) return Math.Abs(reported) <= stopped;
        if (Math.Sign(reported) != Math.Sign(requested)) return false;
        float tolerance = Math.Max(stopped, Math.Abs(requested) * 0.35f);
        return Math.Abs(Math.Abs(reported) - Math.Abs(requested)) <= tolerance;
    }

    /// <summary>Stops the wheels with a game DriveWheels of zero (which unlocks the BODY track). Does not touch head or lift.</summary>
    public Task<MotionOutcome> StopWheelsAsync(TimeSpan? confirmWithin = null)
        => DriveWheelsAsync(0f, 0f, confirmWithin: confirmWithin, requireCalibration: false);

    // --------------------------------------------------------------- head and lift

    // fidelity: M4-003, M4-034
    /// <summary>MD1/MA11: the head speed the original app passes (Unity Robot.cs:1443-1450).</summary>
    public const float DefaultHeadSpeedRadPerSec = 10f;
    /// <summary>MD1/MA11: the head acceleration the original app passes.</summary>
    public const float DefaultHeadAccelRadPerSec2 = 20f;
    /// <summary>MD1/MA11: the lift speed the original app passes (Robot.cs:1638-1646).</summary>
    public const float DefaultLiftSpeedRadPerSec = 10f;
    /// <summary>MD1/MA11: the lift acceleration the original app passes.</summary>
    public const float DefaultLiftAccelRadPerSec2 = 20f;
    /// <summary>MA9: MoveHeadToAngleAction's constructor defaults, which only engine-internal callers get: 15 rad/s.</summary>
    public const float ActionDefaultHeadSpeedRadPerSec = 15f;
    /// <summary>MA9: 20 rad/s².</summary>
    public const float ActionDefaultHeadAccelRadPerSec2 = 20f;

    /// <summary>MA10: the game SetHeadAngle builds its action with tolerance 0.0349066 rad, whose engine float is
    /// 0x3D0EFA35 (M4-003 unresolved; the old decimal rounded to 0x3D0EFA39).</summary>
    internal static readonly float GameHeadToleranceRad = BitConverter.Int32BitsToSingle(unchecked((int)0x3D0EFA35));
    /// <summary>MA9: the head tolerance minimum, 2° (0x0054803E..0x005480AC), the same engine float 0x3D0EFA35.</summary>
    internal static readonly float MinHeadToleranceRad = BitConverter.Int32BitsToSingle(unchecked((int)0x3D0EFA35));
    /// <summary>MA12: the game SetLiftHeight builds its action with tolerance 5.0 mm.</summary>
    internal const float GameLiftToleranceMm = 5.0f;

    // fidelity: M4-003
    /// <summary>
    /// MA12: the M12 CarryingComponent interface. True while an object is on the lift
    /// (<c>CarryingComponent(+0x284)+8 != −1</c>; its owner is M12-008, the PlaceObjectOnGroundAction it leads to is M15-022 and M12-015).
    /// Set by the manipulation layer when it is built.
    /// </summary>
    internal Func<bool>? IsCarryingObject { get; set; }
    /// <summary>
    /// MA12: the M12 interface that runs <c>PlaceObjectOnGroundAction</c>. Set by the manipulation layer.
    /// </summary>
    internal Func<Task<MotionOutcome>>? PlaceObjectOnGroundAsync { get; set; }
    /// <summary>MA15: IsHeadInPosition adds 1e-5 to the tolerance.</summary>
    internal const float HeadInPositionSlack = 1e-5f;
    /// <summary>MA17: StoppedMakingProgress.</summary>
    public const uint ResultStoppedMakingProgress = 0x04000004;
    /// <summary>MA17: the send failed.</summary>
    public const uint ResultSendFailed = 0x03000016;
    /// <summary>M4-003: IActionRunner::Update's required-tracks-locked failure (0x00540572..0x0054057C).</summary>
    public const uint ResultTracksLocked = 0x03000019;
    /// <summary>M4-016: IAction::UpdateInternal's timeout failure (0x00540E80).</summary>
    public const uint ResultTimedOut = 0x03000018;
    /// <summary>M4-016: the IAction timeout slot's default, 30.0 s (0x0052B0C2), not 5 s.</summary>
    internal static readonly TimeSpan DefaultActionTimeout = TimeSpan.FromSeconds(30);

    // fidelity: M4-001
    /// <summary>
    /// <c>Radians::rescale</c> (0x0084C87C), reached from the Radians ctor 0x0084C832: bring an angle into (−π, π].
    /// The engine uses the <c>ceil(v/2π − 0.5)</c> shortcut at |v| ≥ 10 (0x0084C8AE..0x0084C8BA) and a 2π loop
    /// below it (0x0084C8C4..0x0084C900, 0x0084C88A..0x0084C8A8). The ctor rescales every Radians the engine
    /// builds, so MoveHeadToAngleAction clips the rescaled angle, not the raw command.
    ///
    /// The shortcut keeps the engine's <c>vcvt.s32.f32</c> / <c>vcvt.f32.s32</c> round trip at
    /// 0x0084C91E..0x0084C922: the ceil result is converted to s32 and back to f32 before the multiply. ARM's
    /// conversion saturates out-of-range operands to INT_MIN/INT_MAX and maps NaN to 0, so at ±inf the turn count
    /// is a finite float and the result stays ±inf — which the clip then catches — instead of becoming
    /// inf − inf = NaN; huge finite values keep their magnitude instead of being reduced by the (unrepresentable)
    /// turn count. For the small turn counts the game path uses the round trip changes nothing.
    /// </summary>
    internal static float RescaleRadians(float value)
    {
        if (value <= -MathF.PI || value > MathF.PI)
        {
            if (MathF.Abs(value) >= 10f)
            {
                float turns = MathF.Ceiling(value / (2f * MathF.PI) - 0.5f);
                turns = ArmFloatToIntToFloat(turns);
                value -= turns * (2f * MathF.PI);
            }
            else
            {
                while (value <= -MathF.PI) value += 2f * MathF.PI;
                while (value > MathF.PI) value -= 2f * MathF.PI;
            }
        }
        return value;
    }

    // fidelity: M4-001
    /// <summary>
    /// The engine's <c>vcvt.s32.f32</c> then <c>vcvt.f32.s32</c> (0x0084C91E..0x0084C922): round toward zero,
    /// saturating out of the s32 range to INT_MIN/INT_MAX; NaN becomes 0. Used by <see cref="RescaleRadians"/>.
    /// </summary>
    internal static float ArmFloatToIntToFloat(float x)
    {
        int i;
        if (float.IsNaN(x)) i = 0;
        else if (x >= 2147483648f) i = int.MaxValue;      // 2^31: vcvt saturates
        else if (x < -2147483648f) i = int.MinValue;
        else i = (int)x;                                  // vcvt rounds toward zero
        return i;
    }

    // fidelity: M4-001
    /// <summary>The 1e-5 near tolerance, the engine float 0x3727C5AC (0x0084CC64/0x0084CC68).</summary>
    internal static readonly float NearTolerance = BitConverter.Int32BitsToSingle(unchecked((int)0x3727C5AC));

    // fidelity: M4-001
    /// <summary>
    /// <c>Radians::IsNear</c> (0x0084CC0A): <c>|rescale(rescale(a) − b)| &lt; |tolerance|</c>, a strict &lt;
    /// (0x0084CC3C..0x0084CC58).
    /// </summary>
    internal static bool IsNear(float a, float b, float tolerance)
    {
        float d = RescaleRadians(RescaleRadians(a) - b);
        return MathF.Abs(d) < MathF.Abs(tolerance);
    }

    // fidelity: M4-001
    /// <summary>
    /// <c>Anki::operator&gt;</c> (0x0084CC90..0x0084CCD0): <c>a − b &gt; 0 &amp;&amp; !IsNear(a, b, 1e-5)</c>. The clip
    /// at 0x00547F44/0x00547FC2 calls <c>operator&lt;</c> for the min and <c>operator&gt;</c> for the max.
    /// </summary>
    internal static bool RadiansGreaterThan(float a, float b) => a - b > 0f && !IsNear(a, b, NearTolerance);

    // fidelity: M4-001
    /// <summary><c>Anki::operator&lt;</c> (0x0084CD12): <c>operator&gt;(b, a)</c>.</summary>
    internal static bool RadiansLessThan(float a, float b) => RadiansGreaterThan(b, a);

    // fidelity: M4-001, M4-003, M4-016, M4-034
    /// <summary>
    /// The game SetHeadAngle (MA10): MoveHeadToAngleAction(angle, tolerance 0.0349066, variability 0), whose speed,
    /// acceleration and duration are the caller's. The Radians ctor rescales the angle into (−π, π] first
    /// (0x0084C832 → 0x0084C87C); the ctor then clips the rescaled angle to the head limits with a warning (MA9);
    /// the tolerance is at least 2°; variability 0 leaves the angle as it is. Init sends nothing when the head is
    /// already within tolerance + 1e-5 of the target (MA15), otherwise MoveHeadToAngle with the next action id. The
    /// move completes on the matching ack followed by the head in position and stopped; it fails with 0x04000004 if
    /// the head stops out of position after having moved, and with 0x03000016 if the send fails (MA16, MA17). The
    /// IAction timeout defaults to the engine's 30.0 s slot (M4-016; 0x0052B0C2).
    /// </summary>
    public Task<MotionOutcome> SetHeadAngleAsync(float radians,
                                                 float maxSpeedRadPerSec = DefaultHeadSpeedRadPerSec,
                                                 float accelRadPerSec2 = DefaultHeadAccelRadPerSec2,
                                                 float durationSec = 0f,
                                                 TimeSpan? timeout = null, bool requireCalibration = true)
    {
        var a = BuildHeadAction(radians, maxSpeedRadPerSec, accelRadPerSec2, durationSec, timeout);
        Queue(a);
        return a.Done.Task;
    }

    /// <summary>
    /// Builds the MoveHeadToAngleAction runner without queueing it (M4-001/M4-003/M4-016). The game
    /// SetHeadAngle (MA10) uses this path; M10-008's compound reuses it as a child.
    /// </summary>
    private MoveAction BuildHeadAction(float radians, float maxSpeedRadPerSec, float accelRadPerSec2,
                                       float durationSec, TimeSpan? timeout, float? suppliedTolerance = null)
    {
        // fidelity: M4-001
        // Radians ctor 0x0084C832 rescales first (0x0084C87C); so 99 rad → 99 − 16·2π = −1.5310 and clips to the
        // min with AngleTooLow, and −99 rad → −99 + 16·2π = +1.5310 and clips to the max with AngleTooHigh.
        // The clip is Anki::operator< (0x0084CD12) for the min and operator> (0x0084CC90..0x0084CCD0) for the max:
        // a − b > 0 and !IsNear(a, b, 1e-5), so a target within 1e-5 past a limit is sent unclipped.
        float target = RescaleRadians(radians);
        if (RadiansLessThan(target, MinHeadAngleRad))
        {
            // getDegrees 0x0084CD40: one f32 multiply, then promoted for %.1f.
            float degrees = target * BitConverter.Int32BitsToSingle(unchecked((int)0x42652EE1));
            // fidelity: M4-032 (M4-001: the %.1f render is the phone printf boundary, .NET fixed-point, invariant culture)
            _robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "MoveHeadToAngleAction.Constructor.AngleTooLow", FormattableString.Invariant($"Requested head angle ({degrees:F1}deg) less than min head angle (-25.0deg). Clipping."));
            target = MinHeadAngleRad;
        }
        else if (RadiansGreaterThan(target, MaxHeadAngleRad))
        {
            float degrees = target * BitConverter.Int32BitsToSingle(unchecked((int)0x42652EE1));
            // fidelity: M4-032 (M4-001: the %.1f render is the phone printf boundary, .NET fixed-point, invariant culture)
            _robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "MoveHeadToAngleAction.Constructor.AngleTooHigh", FormattableString.Invariant($"Requested head angle ({degrees:F1}deg) more than max head angle (44.5deg). Clipping."));
            target = MaxHeadAngleRad;
        }
        float tolerance = Math.Max(suppliedTolerance ?? GameHeadToleranceRad, MinHeadToleranceRad);
        // fidelity: M4-003, M4-016
        // MA10: the game handler constructs the action and queues it at QueueActionPosition::NOW
        // (ActionList::QueueActionNow 0x0053DCA0). No synchronous Init/Update (Q4): the first ActionList tick
        // promotes it and IAction::UpdateInternal stamps the start, sends in Init and checks the engine clock.
        var a = new MoveAction(this, isHead: true, target, tolerance, $"head to {target:F3} rad",
                               id => new SetHeadAngle(target, maxSpeedRadPerSec, accelRadPerSec2, durationSec, id));
        a.SetName(MoveAction.HeadName(RescaleRadians(radians)));   // the ctor's name argument: the requested (rescaled, unclipped) angle
        a.TimeoutSeconds = (float)(timeout ?? DefaultActionTimeout).TotalSeconds;
        return a;
    }

    // fidelity: M4-002, M4-003, M4-016, M4-034
    /// <summary>
    /// The game SetLiftHeight (MA12): MoveLiftToHeightAction(h, tolerance 5.0 mm, variability 0) with the caller's
    /// speed, acceleration and duration. A height of exactly 32 mm while carrying runs PlaceObjectOnGroundAction
    /// instead (MA12, through the M12 <see cref="IsCarryingObject"/>/<see cref="PlaceObjectOnGroundAsync"/> seam).
    /// Init: a height in [0, ∞) outside [32, 92] is clamped with a warning; a
    /// negative height goes to the nearer of 32 and 92 to the current height (MA13). Nothing is sent when
    /// |target − height| &lt; tolerance and the lift is not moving (MA15). Completion as for the head, on the lift's
    /// in-position test and MC+0xB (MA17).
    /// The angular-tolerance clip (≥ 1.5° = 0.0261799, MA13 cites 0x005491D6..0x005492EE for the clip; the "TolTooSmall" warning 0x005492C8 lies inside that range; the f32 threshold 0x3CD67750 is read from 0x005493BC, outside MA13's range, and is carried here from the earlier comment, not row-cited) cannot bind at 5 mm: the lift's steepest point, 66 mm/rad at 45 mm,
    /// makes 1.5° at most 1.73 mm. Its formula is not in the inventory and is not needed for this API.
    /// <paramref name="suppressTrackLocking"/> is the action's byte +0x56 (M13-028: FlipBlockAction::CheckIfDone sets it to 1 on its queued carry lift, 0x0055F152..0x0055F154):
    /// IActionRunner::Update 0x00540370 branches over both the AreAnyTracksLocked test and LockTracks when it is non-zero (0x00540428..0x00540434 -> 0x00540592), and the action's
    /// end skips the inline lock release in ~IActionRunner (0x0054120C..0x0054122A; 0x005408EC is IActionRunner::UnlockTracks, called only from the IAction constructor and IAction::Reset), so the move runs while another action holds the lift track and sends no Disable/EnableAnimTracks of its own.
    /// </summary>
    public Task<MotionOutcome> SetLiftHeightAsync(float heightMm,
                                                  float maxSpeedRadPerSec = DefaultLiftSpeedRadPerSec,
                                                  float accelRadPerSec2 = DefaultLiftAccelRadPerSec2,
                                                  float durationSec = 0f,
                                                  TimeSpan? timeout = null, bool requireCalibration = true,
                                                  bool suppressTrackLocking = false,
                                                  QueueActionPosition position = QueueActionPosition.Now)
    {
        // fidelity: M4-003
        // MA12: if the height is exactly 32.0 and something is carried, run PlaceObjectOnGroundAction instead.
        var place = PlaceObjectOnGroundAsync;
        if (heightMm == LowDockHeightMm && IsCarryingObject?.Invoke() == true && place is not null)
            return place();
        if (heightMm == LowDockHeightMm && (IsCarryingObject is null || PlaceObjectOnGroundAsync is null))
            Behavior.SteppedBehavior.ReportMissing("M12-008 / M15-022 | the game SetLiftHeight switch at 32.0 mm while carrying (CarryingComponent(+0x284)+8, M12-008; PlaceObjectOnGroundAction, M15-022 / M12-015): the seam is not wired on this robot, so the plain lift action runs");
        var a = BuildLiftAction(heightMm, maxSpeedRadPerSec, accelRadPerSec2, durationSec, timeout, suppressTrackLocking);
        Queue(a, position);
        return a.Done.Task;
    }

    /// <summary>
    /// Builds the MoveLiftToHeightAction runner without queueing it (M4-002/M4-003/M4-016). M10-008's compound
    /// reuses this path as a child.
    /// </summary>
    private MoveAction BuildLiftAction(float heightMm, float maxSpeedRadPerSec, float accelRadPerSec2,
                                       float durationSec, TimeSpan? timeout, bool suppressTrackLocking)
    {
        // fidelity: M4-002, M4-003, M4-016
        // MA12: the game handler queues the action at NOW; the ActionList tick drives its timeout/Init/CheckIfDone. The clamp, the
        // InvalidHeight warning and the negative-height preset choice are MoveLiftToHeightAction::Init's (MoveAction.Init), not the builder's.
        MoveAction? a = null;
        a = new MoveAction(this, isHead: false, heightMm, GameLiftToleranceMm, $"lift to {heightMm:F1} mm",
                           id => new SetLiftHeight(a!.Target, maxSpeedRadPerSec, accelRadPerSec2, durationSec, id))
            { SuppressTrackLocking = suppressTrackLocking };
        a.SetName(MoveAction.LiftName(heightMm));                  // the ctor's name argument: the requested height
        a.TimeoutSeconds = (float)(timeout ?? DefaultActionTimeout).TotalSeconds;
        return a;
    }

    /// <summary>
    /// Queue a head/lift action on the engine's ActionList (M4-003). The list is the engine's robot+0x250
    /// (EngineRobot.ActionList); the tick at Robot::Update 0x005140BC runs it. The game handlers use NOW; M13-028's
    /// carry lift uses IN_PARALLEL (position 5, 0x0055F164).
    /// </summary>
    private void Queue(MoveAction a, QueueActionPosition position = QueueActionPosition.Now)
    {
        lock (_gate) _actions.Add(a);
        _robot.Engine.Robot!.ActionList.QueueAction(position, a, 0);
    }

    // fidelity: M10-008
    /// <summary>
    /// M10-008/C11 (0x5A2BB8..0x5A2C3A): the restore queues ONE <see cref="CompoundActionParallel"/> at position
    /// NOW whose child list is {MoveHeadToAngleAction, MoveLiftToHeightAction} in that order. The head is
    /// <c>Radians(head)</c> with the action's constructor defaults 15/20 (MA9); the lift is the height with the
    /// constructor constants 10/20. The children are queued only through the compound, so the ActionList ticks
    /// the pair in list order on the same tick.
    /// </summary>
    internal void QueueHeadAndLiftCompound(float headRad, float liftMm)
    {
        var head = BuildHeadAction(new Radians(headRad).Value, ActionDefaultHeadSpeedRadPerSec,
                                   ActionDefaultHeadAccelRadPerSec2, 0f, null);
        var lift = BuildLiftAction(liftMm, DefaultLiftSpeedRadPerSec, DefaultLiftAccelRadPerSec2, 0f, null,
                                   suppressTrackLocking: false);
        lock (_gate)
        {
            _actions.Add(head);
            _actions.Add(lift);
        }
        var compound = new CompoundActionParallel(() => _robot.Engine.Timer.SecondsF,
                                                  new ActionRunner?[] { head, lift });
        _robot.Engine.Robot!.ActionList.QueueAction(QueueActionPosition.Now, compound, 0);
    }

    /// <summary>L11: the lift action's destructor releases its ack subscription before the base tail.</summary>
    private void ReleaseAckSubscription(MoveAction a)
    {
        a.AckSubscription?.Dispose();
        lock (_gate) _actions.Remove(a);
    }

    /// <summary>The action's destructor tail completed: drop it from the ack dispatch list and map its stored
    /// engine result to the public <see cref="MotionOutcome"/>.</summary>
    private void ActionEnded(MoveAction a)
    {
        a.AckSubscription?.Dispose();
        lock (_gate) _actions.Remove(a);
        a.Done.TrySetResult(OutcomeFor(a));
    }

    /// <summary>Map the engine's stored +0x18 result to <see cref="MotionOutcome"/> (the public API is unchanged).</summary>
    private static MotionOutcome OutcomeFor(MoveAction a) => a.State switch
    {
        EngineActionResult.Success => new MotionOutcome(MotionResult.Acknowledged,
            $"{a.What}: robot acknowledged action {a.Id} and reports it in position"),
        EngineActionResult.Timeout => new MotionOutcome(MotionResult.Failed,
            a.Acked ? $"{a.What}: action {a.Id} acknowledged but not in position within {a.TimeoutSeconds:F1}s"
                    : $"{a.What}: no acknowledgement of action {a.Id} within {a.TimeoutSeconds:F1}s")
            { EngineResult = ResultTimedOut },
        ResultStoppedMakingProgress => new MotionOutcome(MotionResult.Failed,
            $"{a.What}: action {a.Id} stopped out of position (StoppedMakingProgress)") { EngineResult = ResultStoppedMakingProgress },
        _ => new MotionOutcome(MotionResult.Failed, $"{a.What}: engine result 0x{a.State:X8}") { EngineResult = a.State },
    };

    // fidelity: M4-002
    /// <summary>
    /// MA13 for a negative height: the nearer of preset 0 (32) and preset 2 (92) to the current height; C5
    /// (0x00549104..0x0054913C: vcmpe s0,s4; it mi; vmovmi): 32 only when strictly nearer, so a tie goes to 92.
    /// </summary>
    internal static float NegativeHeightTarget(float currentHeightMm) =>
        Math.Abs(currentHeightMm - LowDockHeightMm) < Math.Abs(currentHeightMm - CarryHeightMm) ? LowDockHeightMm : CarryHeightMm;

    /// <summary>GetLiftHeight: 66·sin(Robot+0x300) + 45 (RS7); 45 mm (angle 0) before any state.</summary>
    private float CurrentLiftHeightMm()
    {
        lock (_gate) return RobotState.LiftHeightMmFromAngle(_liftAngle ?? 0f);
    }

    // fidelity: M4-014
    /// <summary>
    /// The game MoveHead (MA1, 0x0063F4F6..0x0063F5D2): the direct-drive gates ("HeadLocked"), the HEAD track lock
    /// for the speed, then MoveHead verbatim, reliable. No acknowledgement is defined.
    /// </summary>
    public MotionOutcome MoveHead(float radPerSec, bool requireCalibration = true)
    {
        lock (_gate)
        {
            if (DirectDriveRefused(_ddHead, HeadTrack, "MoveHead", "HeadLocked") is { } no) return no;
            DirectDriveCheckSpeedAndLockTracksLocked(radPerSec, ref _ddHead, HeadTrack, DirectDriveHead, DirectDriveHead);
            _robot.SendMessage(new MoveHead { SpeedRadPerSec = radPerSec });
        }
        return new MotionOutcome(MotionResult.Acknowledged, $"head moving at {radPerSec:F2} rad/s (no ack is defined)");
    }

    // fidelity: M4-014
    /// <summary>
    /// The game MoveLift (MA1-lift, 0x0063F73A..0x0063F92A): the direct-drive gates ("LiftLocked"), the LIFT track
    /// lock (mask 2) for the speed, then MoveLift verbatim, reliable.
    /// </summary>
    public MotionOutcome MoveLift(float radPerSec, bool requireCalibration = true)
    {
        lock (_gate)
        {
            if (DirectDriveRefused(_ddLift, LiftTrack, "MoveLift", "LiftLocked") is { } no) return no;
            DirectDriveCheckSpeedAndLockTracksLocked(radPerSec, ref _ddLift, LiftTrack, DirectDriveLift, DirectDriveLift);
            _robot.SendMessage(new MoveLift { SpeedRadPerSec = radPerSec });
        }
        return new MotionOutcome(MotionResult.Acknowledged, $"lift moving at {radPerSec:F2} rad/s (no ack is defined)");
    }

    // -------------------------------------------------------------- calibration

    // fidelity: M4-012
    /// <summary>
    /// CalibrateMotorAction's CalibrateMotors (MA18): StartMotorCalibration 0x58 {byte0 head, byte1 lift} (MA19). The
    /// engine never sends it automatically; this stack sends it only when a caller asks.
    /// </summary>
    public void RequestMotorCalibration(bool head, bool lift) =>
        _robot.SendMessage(new StartMotorCalibration { Head = head, Lift = lift });

    // ------------------------------------------------------------------ stopping

    /// <summary>The outer gate of every Stop function (row 8, 0x00640A10..0x00640A26, 0x0063FBE2..0x0063FBFE): any of +0xB8/+0xB9/+0xBA set and +0xD4 zero.</summary>
    private bool StopGateLocked() => (_ddBody || _ddHead || _ddLift) && !_directDriveDisabled;

    // fidelity: M4-015
    /// <summary>
    /// MovementComponent::StopHead (MA4, row 8, 0x00640A08..0x00640AF6): behind the outer gate ONE helper call (flag +0xB9, mask 1, key and
    /// name +0xC0 DirectDriveHead, 0x00640A72), then always MoveHead{0}, reliable and not hot.
    /// </summary>
    public void StopHead()
    {
        lock (_gate)
        {
            if (StopGateLocked()) DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddHead, HeadTrack, DirectDriveHead, DirectDriveHead);
            _robot.SendMessage(new MoveHead { SpeedRadPerSec = 0f });
        }
    }
    internal void StopHeadOwned(EngineRobot owner, Func<bool>? current = null)
    {
        lock (_gate)
        {
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot,owner) && (current?.Invoke() ?? true);
            if(!Current())return;
            if(StopGateLocked()) DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddHead,HeadTrack,DirectDriveHead,DirectDriveHead,Current,owner);
            if(Current())owner.SendCheckedOwned(new MoveHead { SpeedRadPerSec=0f },Current);
        }
    }

    // fidelity: M4-015, M4-028
    /// <summary>
    /// MovementComponent::StopLift (MA4, L14, 0x00640B3C..0x00640C2A): when any of the direct-drive flags +0xB8/+0xB9/+0xBA is
    /// set and +0xD4 is zero, ONE zero-speed helper call for the lift (flag +0xBA, mask 2); then, always, MoveLift{0}, reliable
    /// and not hot (0x00640C00..0x00640C2A). It is not StopAllMotors.
    /// </summary>
    public void StopLift()
    {
        lock (_gate)
        {
            if (StopGateLocked()) DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddLift, LiftTrack, DirectDriveLift, DirectDriveLift);
            _robot.SendMessage(new MoveLift { SpeedRadPerSec = 0f });
        }
    }
    internal void StopLiftOwned(EngineRobot owner)
    {
        lock (_gate)
        {
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot,owner);
            if(!Current())return;
            if(StopGateLocked()) DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddLift,LiftTrack,DirectDriveLift,DirectDriveLift,Current,owner);
            if(Current())owner.SendCheckedOwned(new MoveLift { SpeedRadPerSec=0f },Current);
        }
    }

    // fidelity: M4-015
    /// <summary>
    /// MovementComponent::StopBody (MA4, row 8, 0x00640C70..0x00640E4E): behind the outer gate THREE helper calls (flag +0xB8, mask 4,
    /// key +0xBC, names +0xBC, +0xC8, +0xCC: 0x00640CE2, 0x00640D4A, 0x00640DB2), then always DriveWheels{0,0,0,0}, reliable and not hot.
    /// </summary>
    public void StopBody()
    {
        lock (_gate)
        {
            if (StopGateLocked())
            {
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveWheels);
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveArc);
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveTurnInPlace);
            }
            _robot.SendMessage(new DriveWheels(0f, 0f, 0f, 0f));
        }
    }
    internal void StopBodyOwned(EngineRobot owner, Func<bool>? current = null)
    {
        lock (_gate)
        {
            bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot,owner) && (current?.Invoke() ?? true);
            if(!Current())return;
            if(StopGateLocked())
            {
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddBody,BodyTrack,DirectDriveWheels,DirectDriveWheels,Current,owner);
                if(!Current())return;
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddBody,BodyTrack,DirectDriveWheels,DirectDriveArc,Current,owner);
                if(!Current())return;
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddBody,BodyTrack,DirectDriveWheels,DirectDriveTurnInPlace,Current,owner);
            }
            if(Current())owner.SendCheckedOwned(new DriveWheels(0f,0f,0f,0f),Current);
        }
    }

    // fidelity: M4-007, M4-026
    /// <summary>
    /// MovementComponent::StopAllMotors (MA5, A7, A8, 0x0063FBD8..0x0063FE10 → 0x0064099C..0x006409C2). When any of the
    /// direct-drive flags +0xB8/+0xB9/+0xBA is set and +0xD4 is zero it makes FIVE zero-speed helper calls, all of them once the
    /// outer gate has passed: HEAD (flag +0xB9, mask 1), LIFT (+0xBA, mask 2), then BODY (+0xB8, mask 4) three times
    /// (0x0063FC4C, 0x0063FCB6, 0x0063FD1E, 0x0063FD86, 0x0063FDEE). Then, always, the empty StopAllMotors 0x3B, reliable and
    /// not hot, its result ignored. The engine sends no DriveWheels here.
    /// </summary>
    public void StopAllMotors()
    {
        lock (_gate)
        {
            if (StopGateLocked())
            {
                // key / debug name per call (row 1): head Head/Head, lift Lift/Lift, body Wheels with Wheels, Arc, TurnInPlace
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddHead, HeadTrack, DirectDriveHead, DirectDriveHead);
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddLift, LiftTrack, DirectDriveLift, DirectDriveLift);
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveWheels);
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveArc);
                DirectDriveCheckSpeedAndLockTracksLocked(0f, ref _ddBody, BodyTrack, DirectDriveWheels, DirectDriveTurnInPlace);
            }
            SendOnAbortPath(new StopAllMotors());
        }
    }

    internal void StopAllMotorsOwned(EngineRobot owner,Func<bool> current)
    {
        bool Current()=>!owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot,owner) && current();
        lock(_gate)
        {
            if(!Current())return;
            if(StopGateLocked())
            {
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddHead,HeadTrack,DirectDriveHead,DirectDriveHead,Current,owner);
                if(!Current())return;
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddLift,LiftTrack,DirectDriveLift,DirectDriveLift,Current,owner);
                if(!Current())return;
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddBody,BodyTrack,DirectDriveWheels,DirectDriveWheels,Current,owner);
                if(!Current())return;
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddBody,BodyTrack,DirectDriveWheels,DirectDriveArc,Current,owner);
                if(!Current())return;
                DirectDriveCheckSpeedAndLockTracksLocked(0f,ref _ddBody,BodyTrack,DirectDriveWheels,DirectDriveTurnInPlace,Current,owner);
            }
            if(Current())owner.SendCheckedOwned(new StopAllMotors(),Current);
        }
    }

    // fidelity: M4-007
    /// <summary>
    /// <see cref="StopAllMotors"/>, then this stack's wait for the robot to report the wheels stopped. Never gated on
    /// calibration.
    /// </summary>
    public async Task<MotionOutcome> StopAllAsync(TimeSpan? confirmWithin = null)
    {
        StopAllMotors();

        bool stopped = await AwaitState(
            s => !s.Has(RobotStatusFlag.AreWheelsMoving) && Math.Abs(s.LwheelSpeedMmps) < 1f && Math.Abs(s.RwheelSpeedMmps) < 1f,
            confirmWithin ?? TimeSpan.FromSeconds(2));

        var (l, r) = WheelSpeeds;
        return stopped
            ? new MotionOutcome(MotionResult.Acknowledged, "robot reports all wheels stopped")
            : new MotionOutcome(MotionResult.TimedOut, $"robot still reports wheels at {l:F0}/{r:F0} mm/s");
    }

    // ---------------------------------------------------------------------- AbortAll, teardown, sleep

    /// <summary>The engine's PathComponent (Robot+0x5C), as far as Robot::AbortAll reaches it (A3, A4).</summary>
    internal PathComponent Path { get; }

    // fidelity: M4-026
    /// <summary>
    /// While AbortAll runs, the sends of its path (StopAllMotors, EnableAnimTracks) go through Robot::SendMessage's failure warning
    /// (0x00513558/0x0051356C). Every other send of this class goes through CozmoRobot.SendMessage and <c>CozmoEngine.SendMessage</c>, which route to the same warning (<c>EngineRobot.SendChecked</c>) whenever an EngineRobot exists.
    /// </summary>
    private Func<RobotMessage, bool>? _abortSend;
    private bool SendOnAbortPath(RobotMessage m) => _abortSend is { } s ? s(m) : _robot.SendMessage(m);

    // fidelity: M4-026
    /// <summary>
    /// Robot::AbortAll 0x0051194C..0x0051198E (A1). In this order and with no short circuit: ActionList::Cancel(-1) (result
    /// ignored, the queue's cancellation is M8's), PathComponent::Abort, DockingComponent::AbortDocking (A5),
    /// Robot::SendAbortAnimation (A6), MovementComponent::StopAllMotors (A7, A8; no result). The result is
    /// <c>(path | docking | animation) != 0</c> of the three send results, not "an action was cancelled".
    /// The live entry is the Robot's destructor, which calls it before anything else is torn down (0x00511120): the
    /// Lifetime slot -3 bound by <see cref="BindRobotLifetime"/>.
    /// </summary>
    internal int AbortAll(EngineRobot robot)
    {
        // The result is the engine's: Robot::SendMessage returns a Result, 0 success and 1 failure (not connected, 0x0051349C..0x005134BC),
        // and AbortAll returns 1 when ANY of the three failed (orr, orrs, movne r0,#1, 0x00511980..0x00511988). Every send of the path
        // goes through Robot::SendMessage's failure warning.
        _abortSend = robot.SendChecked;
        try
        {
            robot.ActionList.Cancel(-1);
            int path = Path.Abort(robot.SendChecked);
            int docking = robot.SendChecked(new AbortDocking()) ? 0 : 1;          // A5 0x0063BE10: empty AbortDocking, reliable, not hot
            int animation = robot.SendChecked(new AbortAnimation()) ? 0 : 1;      // A6 0x00517DE4: empty AbortAnimation, reliable, not hot
            StopAllMotors();
            return (path | docking | animation) != 0 ? 1 : 0;
        }
        finally { _abortSend = null; }
    }

    // fidelity: M4-027, M4-026
    /// <summary>
    /// The Lifetime slots (<see cref="RobotLifetime"/>) this stack's components are bound to, for one Robot. Called when the
    /// Robot is built. Slot -3 is AbortAll (0x00511120); 0x254 the MovementComponent, 0x278 CubeAccel, 0x274 the backpack
    /// lights, 0x270 the cube lights and 0x450 the tap filter are the deletions at 0x00511500, 0x00511428, 0x0051143E,
    /// 0x0051146A and 0x005111EA. Each owner pointer is cleared before its destructor runs (the Lifetime does that), except slot 0x450 (the tap filter), which is released with clearBefore:false and cleared afterwards (0x00511220),
    /// and none of the destructors sends a message: nothing is unlocked, stopped or switched off by them.
    /// Touch +0x28C is bound under M4-033. Cliff's logger is natively null: EnableRawDataLogging
    /// (0x00634848) has no caller, so LogRawData never creates +0x44 (~CliffSensorComponent 0x00633FF8).
    /// The head action's FaceLayerToRemove +0x88 is also dead: +0xA8 is never set (M4-016 C11.3).
    /// </summary>
    internal void BindRobotLifetime(EngineRobot robot)
    {
        var lifetime = robot.Lifetime;
        // fidelity: M4-033
        // T15: clear the owner before deletion; the logger is always null (T11). No flush, log or send.
        lifetime.Bind(0x28C, _ => robot.TouchSensor = null);
        // fidelity: M4-027 — 0x00633FF8..0x00634014: null logger delete, then deque storage.
        lifetime.Bind(0x288, _ => { }); // managed deque/no native logger owner.
        lifetime.Bind(-3, _ => AbortAll(robot));
        lifetime.Bind(0x5C, _ => Path.DestroyRawOwner(robot));
        lifetime.Bind(0x450, _ => _robot.Cubes.DestroyTapFilter());
        lifetime.Bind(0x278, _ => _robot.CubeAccel.ResetToConstructed());
        lifetime.Bind(0x274, _ => _robot.Lights.Body.ResetToConstructed());
        lifetime.Bind(0x270, _ => { robot.RetireCubeLightDelocalization(); _robot.Lights.Cubes.ResetToConstructed(); });
        lifetime.Bind(0x254, _ => DestroyMovementComponent());
    }

    // fidelity: M4-027
    /// <summary>
    /// MovementComponent::~MovementComponent 0x00641CFC..0x00641D38 (T4/T8/T18): the FaceLayerToRemove tree (+0x88, not modelled
    /// here), then the eight lock trees from +0x7C down to +0x28, then the subscription list (+0x10). It calls no
    /// StopAllMotors, UnlockTracks or EnableAnimTracks: it sends nothing and logs nothing. Those belong to the AbortAll before it.
    /// </summary>
    private void DestroyMovementComponent()
    {
        lock (_gate)
            for (int track = _trackLocks.Length - 1; track >= 0; track--) _trackLocks[track].Clear();
    }

    // Native PanTilt owns these children; only its compound ticks/queues them.
    // Normal head9C1/9D0 matches the existing ctor; C11.3 proves A8 remainszero, so its gated eye branch cannot run.
    internal ActionRunner CreateNativeHeadChild(float angle,float tolerance,float speed,float accel,EngineRobot? scopedOwner=null,Func<bool>? parentCurrent=null)
    {
        var child=BuildHeadAction(angle,speed,accel,0,null,tolerance);
        child.AiOwner=scopedOwner;
        child.AiParentCurrent=parentCurrent;
        lock(_gate)_actions.Add(child);
        return child;
    }
    internal ActionRunner CreateNativeLiftChild(float height,float tolerance,EngineRobot? scopedOwner=null,Func<bool>? parentCurrent=null)
    {
        MoveAction? child=null;
        child=new MoveAction(this,false,height,tolerance,"lift",id=>new SetLiftHeight(child!.Target,DefaultLiftSpeedRadPerSec,DefaultLiftAccelRadPerSec2,0,id));
        child.SetName(MoveAction.LiftName(height));
        child.AiOwner=scopedOwner;
        child.AiParentCurrent=parentCurrent;
        lock(_gate)_actions.Add(child);
        return child;
    }

    // fidelity: M4-028
    /// <summary>
    /// The go-to-sleep sequence's lift child (0x0052CF8A..0x0052CFC2, L1..L8): MoveLiftToHeightAction(preset 0, tolerance
    /// 5.0f = 0x40A00000, variability 0). Preset 0 is LowDock (the table at 0x00C54684: key 0 → 0x42000000, 32 mm), the action's
    /// name "MoveLiftToLowDock", track mask 2, speed 10, acceleration 20, duration 0 (L5). Its Init, CheckIfDone, counters and
    /// results are those of every MoveLiftToHeightAction (<see cref="MoveAction"/>). It is not queued here: its parent is the
    /// sequence's parallel compound, which belongs to M5/M8 (<see cref="CozmoEngine.CreateGoToSleepSequence"/> is that seam).
    /// </summary>
    internal ActionRunner CreateGoToSleepLiftChild(EngineRobot? owner = null)
    {
        float height = BitConverter.Int32BitsToSingle(0x42000000);
        float tolerance = BitConverter.Int32BitsToSingle(0x40A00000);
        var child = new MoveAction(this, isHead: false, height, tolerance, "lift to LowDock",
                                   id => new SetLiftHeight(height, DefaultLiftSpeedRadPerSec, DefaultLiftAccelRadPerSec2, 0f, id));
        child.SetName("MoveLiftToLowDock");
        child.AiOwner = owner;
        lock (_gate) _actions.Add(child);                     // the ack subscription (+0x9C/+0xA0), installed by the ctor
        return child;
    }

    // fidelity: M8-017
    /// <summary>
    /// L1: the child is added to the sleep sequence's parallel parent with both flags zero (AddAction 0x0052CFB0; the returned
    /// weak handle is released).
    /// </summary>
    internal void AddGoToSleepLiftChild(CompoundActionParallel parent, EngineRobot? owner = null)
        => parent.AddAction(CreateGoToSleepLiftChild(owner), false, false);

    // ------------------------------------------------------------------ the actions

    /// <summary>
    /// A MoveHeadToAngleAction or MoveLiftToHeightAction in flight, as the engine's IActionRunner subclass
    /// (L1..L18). The shared lifecycle is in <see cref="ActionRunner"/>; this class supplies the concrete
    /// Init/CheckIfDone and the MovementComponent track primitives.
    /// </summary>
    private sealed class MoveAction : ActionRunner
    {
        internal TaskCompletionSource<(uint Result, bool OwnerRetired)>? AiNativeEnded;
        internal EngineRobot? AiOwner;
        internal Func<bool>? AiParentCurrent;
        public override byte? GetCompletionVariant() => 6; // head 0x12 and lift 0x13: 0x0053FEEC..0x0053FF14
        internal override bool RetireNeverAdmittedTree()
        {
            if (!CanRetireNeverAdmittedTree()) return false;
            Owner.ReleaseAckSubscription(this);
            return base.RetireNeverAdmittedTree();
        }
        // fidelity: M4-016 — process-lifetime u16 debug counters, head 01051028/2A, lift 0105102C/2E.
        private static readonly object DebugCounterGate = new();
        private static ushort _headWaitingAck, _headNotInPosition, _liftWaitingAck, _liftNotInPosition;
        private static bool Eleventh(ref ushort counter)
        {
            counter = unchecked((ushort)(counter + 1));
            return counter >= 11;
        }
        public readonly CozmoMotion Owner;
        internal RetainedSubscription? AckSubscription;
        public readonly bool IsHead;
        /// <summary>The motor target. For a lift action it is +0x84, which Init derives from <see cref="RequestedHeight"/> (+0x78).</summary>
        public float Target;
        public readonly float Tolerance;
        /// <summary>Lift only, +0x78: the constructor's height argument; Init clamps it in place (0x00549058..0x005490F6).</summary>
        public float RequestedHeight;
        public readonly string What;
        /// <summary>The message builder that carries the action id (MA8): SetHeadAngle / SetLiftHeight.</summary>
        public readonly Func<byte, RobotMessage> Build;
        /// <summary>MA8: the motor action id on the wire (MC+8), taken in MoveHeadToAngle / MoveLiftToHeight.</summary>
        public byte Id;
        /// <summary>+0xAA / +0x95: the command was sent.</summary>
        public bool Sent;
        /// <summary>+0xAB / +0x96: the matching ack arrived.</summary>
        public bool Acked;
        /// <summary>+0xAD / +0x98: the motor was seen moving after the ack.</summary>
        public bool HasMoved;
        /// <summary>Head +0xAC / lift +0x97: in position, latched (C1, C6).</summary>
        public bool InPositionLatched;
        public readonly TaskCompletionSource<MotionOutcome> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MoveAction(CozmoMotion owner, bool isHead, float target, float tolerance, string what,
                          Func<byte, RobotMessage> build)
            : base(isHead ? 0x12 : 0x13, isHead ? HeadTrack : LiftTrack)   // M13-022: head type 0x12; lift 0x13 (R-ANIM pre-extraction)
        {
            Owner = owner; IsHead = isHead; Target = target; RequestedHeight = target; Tolerance = tolerance; What = what; Build = build;
            // fidelity: M4-016
            // The base IActionRunner warnings/infos (TimedOut, TracksLocked, Cancel, ...) reach the engine log.
            Log = line => Owner.Log(line);
            SourceLog = (level, channel, key, text) => Owner._robot.Engine.EmitSourceLog(level, channel, key, text);
            AckSubscription = Owner._robot.Engine.Robot?.SubscribeMessage(RobotMessageId.MotorActionAck,
                m => Owner.HandleActionAck(this, (MotorActionAck)m), IsHead ? "HeadAction" : "LiftAction");
        }

        // fidelity: M4-016
        // The runner's name string (+0x48), from the ctor's name argument: head "MoveHeadTo" + to_string((float)degrees) + "Deg",
        // lift "MoveLiftTo" + to_string((float)height) + "mm"; to_string of a float is printf "%f" (6 decimals).
        private string _name = "";
        internal void SetName(string name) => _name = name;
        protected override string ActionName => _name;
        // M11-083 / M4-016: native to_string(float)0x00547E66 and0x005489C0.
        internal static string HeadName(float requestedRadians) =>
            "MoveHeadTo" + LibcxxPrintf.FormatFixedFloat(requestedRadians * BitConverter.Int32BitsToSingle(unchecked((int)0x42652EE1))) + "Deg";
        internal static string LiftName(float requestedHeightMm) =>
            "MoveLiftTo" + LibcxxPrintf.FormatFixedFloat(requestedHeightMm) + "mm";

        // L7: the engine clock (BaseStationTimer::GetCurrentTimeInSeconds).
        protected override float EngineClockSeconds => Owner._robot.Engine.Timer.SecondsF;

        protected override bool AreAnyTracksLocked(uint mask) => Owner.AreAnyTracksLocked((byte)mask);
        protected override string? WhoIsLocking(uint mask) => AiOwnerCurrent ? Owner.WhoIsLocking((byte)mask) : null;
        // fidelity: M4-014
        // Row 3: IActionRunner::Update's LockTracks (0x00540584) passes the tag's decimal string as the key and the action's name (+0x48) as the debug name.
        protected override void LockTracks(uint mask, string owner) { if(AiOwner is null)Owner.LockTracks((byte)mask,owner,ActionName);else if(AiOwnerCurrent)Owner.LockTracksOwned((byte)mask,owner,ActionName,AiOwner); }
        private bool AiOwnerCurrent => AiOwner is null || !AiOwner.Lifetime.Destroying && ReferenceEquals(Owner._robot.Engine.Robot,AiOwner);
        private readonly object _aiCleanupGate = new();
        protected override void UnlockTracksInternal(uint mask, string owner) { if(AiOwner is null)Owner.UnlockTracks((byte)mask,owner);else LogCallbackDeferral.RunGated(_aiCleanupGate,()=>{if(AiOwnerCurrent)Owner.UnlockTracksOwned((byte)mask,owner,AiOwner);}); }
        protected override bool AreAllTracksLockedBy(uint mask, string owner) => AiOwnerCurrent && Owner.AreAllTracksLockedBy((byte)mask, owner);
        protected override void StopHeadTrack() { if(AiOwner is null)Owner.StopHead();else LogCallbackDeferral.RunGated(_aiCleanupGate,()=>{if(AiOwnerCurrent)Owner.StopHeadOwned(AiOwner);}); }
        protected override void StopLiftTrack() { if(AiOwner is null)Owner.StopLift();else LogCallbackDeferral.RunGated(_aiCleanupGate,()=>{if(AiOwnerCurrent)Owner.StopLiftOwned(AiOwner);}); }
        protected override void StopBodyTrack() { if(AiOwner is null)Owner.StopBody();else LogCallbackDeferral.RunGated(_aiCleanupGate,()=>{if(AiOwnerCurrent)Owner.StopBodyOwned(AiOwner);}); }
        protected override bool HeadTrackMoving => Owner._headMoving;
        protected override bool LiftTrackMoving => Owner._liftMoving;
        protected override bool BodyTrackMoving => Owner._bodyMoving;

        // IActionRunner::Interrupt 0x00540250 calls virtual +0x14 and acts only on a 1. MoveHeadToAngleAction's
        // vtable `_ZTVN4Anki5Cozmo21MoveHeadToAngleActionE` = 0x102197C (object vptr 0x1021984, +0x14 = 0x1021998)
        // and MoveLiftToHeightAction's `_ZTVN4Anki5Cozmo22MoveLiftToHeightActionE` = 0x10219B4 (object vptr
        // 0x10219BC, +0x14 = 0x10219D0) both resolve to the same target 0x0052B0B2 (Thumb 0x0052B0B3):
        // `movs r0,#0; bx lr`, which returns 0. Q14 NOW_AND_RESUME therefore refuses to interrupt a head or lift
        // move and falls back to QueueNow (Q15).
        public override bool CanInterrupt() => false;

        // fidelity: M4-002, M4-016
        /// <summary>
        /// MoveLiftToHeightAction::Init's height handling (0x0054903C..0x005491D2), run when the action starts, with the lift
        /// height read at that moment. A height that is not negative (and not NaN) and lies below 32 or above 92 logs the
        /// "MoveLiftToHeightAction.Init.InvalidHeight" warning, format "%f mm. Clipping to be in range." (0x0054936C, 0x00549398)
        /// with the double-widened height, then is stored back to +0x78 as 32 (below) or 92 (above). A negative height (after
        /// that) takes the nearer of preset 0 (32) and preset 2 (92) to GetLiftHeight (0x00549104..0x0054913C), strictly
        /// nearer for 32, and skips the second clamp (0x00549140 jumps to 0x005491CE). Otherwise +0x84 = the height and the
        /// second clamp into [32, 92] (0x0054918E..0x005491D2) stores a NaN as 32. A NaN height skips the first clamp (blt at
        /// 0x0054905C is true unordered), is not negative (bpl at 0x00549102 is true unordered) and so reaches the second clamp.
        /// The native height-variability step at 0x00549142..0x0054918A only draws RandDblInRange(-v,+v) if +0x80 > 0.
        /// Every supported admission/child here fixes v=0 (game SetLiftHeight 0x0052AC84..0x0052AC92), so it takes the no-draw branch.
        /// </summary>
        private void LiftInitHeightLocked()
        {
            float h = RequestedHeight;
            if (h >= 0f && (h < LowDockHeightMm || h > CarryHeightMm))
            {
                string shown = double.IsPositiveInfinity(h) ? "inf" : ((double)h).ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
                // fidelity: M4-032 (%f rendered by .NET fixed-point, invariant culture: the phone printf boundary)
                Owner._robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "MoveLiftToHeightAction.Init.InvalidHeight", $"{shown} mm. Clipping to be in range.");
                h = h < LowDockHeightMm ? LowDockHeightMm : CarryHeightMm;
                RequestedHeight = h;
            }
            if (h < 0f)
            {
                Target = NegativeHeightTarget(Owner.CurrentLiftHeightMm());   // no second clamp
                return;
            }
            Target = float.IsNaN(h) ? LowDockHeightMm : h < LowDockHeightMm ? LowDockHeightMm : h >= CarryHeightMm ? CarryHeightMm : h;
        }

        // fidelity: M4-016
        /// <summary>
        /// The concrete Init (MA15, C6 L1): in position sends nothing and latches; otherwise the next motor
        /// action id goes on the wire. A send failure is 0x03000016 (MA17). Init runs on the first gates-passing
        /// UpdateInternal tick, after the start time is stamped.
        /// </summary>
        public override int Init()
        {
            lock (Owner._gate)
            {
                if (!IsHead) LiftInitHeightLocked();
                if (AiOwner is { } original && (DestructionObserved || original.Lifetime.Destroying ||
                    !ReferenceEquals(Owner._robot.Engine.Robot, original) || AiParentCurrent is not null && !AiParentCurrent())) return unchecked((int)EngineActionResult.Running);
                if (Owner.InPositionLocked(this)) { InPositionLatched = true; return 0; }
                Id = Owner.NextActionId();                       // MA8: taken in MoveHeadToAngle / MoveLiftToHeight
                if (!(AiOwner is { } owner ? owner.SendCheckedOwned(Build(Id),()=>!DestructionObserved && (AiParentCurrent?.Invoke()??true)) : Owner._robot.SendMessage(Build(Id)))) return (int)ResultSendFailed;
                Sent = true;
                return 0;
            }
        }

        // fidelity: M4-016
        /// <summary>
        /// The concrete CheckIfDone, the same for the head (C1: MoveHeadToAngleAction 0x005485D8..0x005488B6) and
        /// the lift (C6 L2..L6: MoveLiftToHeightAction 0x005493F6..0x00549508):
        /// 1. sent and not acked: Running;
        /// 2. the in-position latch, which stays set once true;
        /// 3. has moved while the motor is moving;
        /// 4. in position: Success if not moving else Running; not in position: moving Running, stopped and has
        ///    moved 0x04000004 StoppedMakingProgress, otherwise Running.
        /// The head's eye-shift block (0x005485F8..0x00548728) never runs in this build (+0xA8 is never set), and
        /// the lift has none (C6), so neither changes the result.
        /// </summary>
        public override uint CheckIfDone()
        {
            lock (Owner._gate)
            {
                string name = IsHead ? "MoveHeadToAngleAction" : "MoveLiftToHeightAction";
                int tag = unchecked((int)Tag); // native %d, not unsigned formatting.
                if (Sent && !Acked)
                {
                    lock (DebugCounterGate)
                    {
                        ref ushort count = ref (IsHead ? ref _headWaitingAck : ref _liftWaitingAck);
                        if (Eleventh(ref count))
                        {
                            Owner._robot.Engine.EmitSourceLog(EngineLogLevel.Debug, null, $"{name}.CheckIfDone.WaitingForAck", FormattableString.Invariant($"[{tag}] ActionID: {Id}"));
                            count = 0; // native reset follows the log.
                        }
                    }
                    return EngineActionResult.Running;
                }
                if (Owner.InPositionLocked(this)) InPositionLatched = true;
                bool moving = Owner.MovingLocked(this);
                if (moving) HasMoved = true;
                if (InPositionLatched)
                {
                    if (IsHead && moving)
                    {
                        float degrees = BitConverter.Int32BitsToSingle(unchecked((int)0x42652EE1));
                        // fidelity: M4-032 (M4-016: the %.1f render is the phone printf boundary, .NET fixed-point, invariant culture)
                        Owner._robot.Engine.EmitSourceLog(EngineLogLevel.Info, null, "MoveHeadToAngleAction.CheckIfDone.HeadMovingInPosition", FormattableString.Invariant($"[{tag}] Head considered in position at {Target * degrees:F1}deg but still moving at {Owner._headAngle * degrees:F1}deg"));
                    }
                    return moving ? EngineActionResult.Running : EngineActionResult.Success;
                }
                lock (DebugCounterGate)
                {
                    ref ushort count = ref (IsHead ? ref _headNotInPosition : ref _liftNotInPosition);
                    if (Eleventh(ref count))
                    {
                        if (IsHead)
                        {
                            float degrees = BitConverter.Int32BitsToSingle(unchecked((int)0x42652EE1));
                            // Game/compound construction uses variability 0 (MA10), tolerance at +80, variability +88.
                            // fidelity: M4-032 (M4-016: the %.1f render is the phone printf boundary, .NET fixed-point, invariant culture)
                            Owner._robot.Engine.EmitSourceLog(EngineLogLevel.Debug, null, "MoveHeadToAngleAction.CheckIfDone.NotInPosition", FormattableString.Invariant($"[{tag}] Waiting for head to get in position: {Owner._headAngle * degrees:F1}deg vs. {Target * degrees:F1}deg(+/-{0f:F1}) tol:{Tolerance * degrees:F1}deg"));
                        }
                        // fidelity: M4-032 (M4-016: the %.1f and %f renders are the phone printf boundary, .NET fixed-point, invariant culture)
                        else Owner._robot.Engine.EmitSourceLog(EngineLogLevel.Debug, null, "MoveLiftToHeightAction.CheckIfDone.NotInPosition", FormattableString.Invariant($"[{tag}] Waiting for lift to get in position: {Owner.CurrentLiftHeightMm():F1}mm vs. {Target:F1}mm (tol: {Tolerance:F6})"));
                        count = 0;
                    }
                }
                if (!moving && HasMoved)
                {
                    Owner._robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, $"{name}.CheckIfDone.StoppedMakingProgress", FormattableString.Invariant($"[{tag}] giving up since we stopped moving"));
                    return ResultStoppedMakingProgress;
                }
                return EngineActionResult.Running;
            }
        }

        // L16/D5: the base runs the stop-before-unlock tail; then the Done task maps the stored result.
        public override void WatcherEnding()
        {
            // fidelity: M4-016
            // L11 (0x0054D138..0x0054D15A): ~MoveLiftToHeightAction releases its MotorActionAck subscription (+0xA0) first, then
            // tails to the IActionRunner destructor (the stop and unlock tail, the watcher's ActionEnding).
            // M2-020: head +0xB4 is also released before the base tail (0x005484B4..0x005484C4).
            Owner.ReleaseAckSubscription(this);
            base.WatcherEnding();
            Owner.ActionEnded(this);
            if (AiNativeEnded is { } ended && AiOwner is { } owner)
                ended.TrySetResult((State, owner.Lifetime.Destroying || !ReferenceEquals(Owner._robot.Engine.Robot, owner)));
        }
    }

    // fidelity: M4-016
    /// <summary>
    /// MA15 IsHeadInPosition: IsNear(robot+0x2FC, target, tolerance + 1e-5) (0x005484F4..0x0054852C, PLT
    /// 0x0084CC0A). Radians::IsNear (0x0084CC0A) returns |rescale(this − target)| &lt; |tolerance|, a strict &lt;.
    /// Both values are inside (−π, π] here, so rescaling the difference cannot change it.
    /// </summary>
    private bool IsHeadInPositionLocked(MoveAction a) => Math.Abs(_headAngle - a.Target) < a.Tolerance + HeadInPositionSlack;

    // fidelity: M4-016
    /// <summary>MA15 IsLiftInPosition: |target − height| &lt; tolerance and MC+0xB == 0 (0x00548FEA..0x00549034).</summary>
    private bool IsLiftInPositionLocked(MoveAction a) =>
        Math.Abs(a.Target - RobotState.LiftHeightMmFromAngle(_liftAngle ?? 0f)) < a.Tolerance && !_liftMoving;

    private bool InPositionLocked(MoveAction a) => a.IsHead ? IsHeadInPositionLocked(a) : IsLiftInPositionLocked(a);
    private bool MovingLocked(MoveAction a) => a.IsHead ? _headMoving : _liftMoving;

    // fidelity: M4-001, M4-016, M2-002
    /// <summary>
    /// Fed every robot message by <see cref="CozmoRobot"/> (after the state tracker). A MotorActionAck completes the
    /// ack step of the action whose id it carries, when that action's command was sent (MA16). A handled RobotState
    /// updates what the engine keeps: MC+0xA = !HEAD_IN_POS, MC+0xB = !LIFT_IN_POS, MC+0xC = ARE_WHEELS_MOVING (M2
    /// App. B status bits), Robot+0x300 = liftAngle (RS7), and Robot+0x2FC through RS6: ignored until the head is
    /// calibrated, a report below −28° stored as −25° and above 47.5° as 44.5°, with the HeadAngleOOB warning.
    /// Batch 2: the state/ack flags are stored here; CheckIfDone runs on the ActionList tick (L9), not in Handle.
    /// </summary>
    // fidelity: M4-016 — C4 head/lift 0x0054D624..0x0054D7B2.
    private void HandleActionAck(MoveAction a, MotorActionAck ack)
    {
        lock (_gate)
        {
            if (!a.Sent || a.Id != ack.ActionId) return;
            string name = a.IsHead ? "MoveHeadToAngleAction" : "MoveLiftToHeightAction";
            _robot.Engine.EmitSourceLog(EngineLogLevel.Info, "Actions", $"{name}.MotorActionAcked", FormattableString.Invariant($"[{unchecked((int)a.Tag)}] ActionID: {a.Id}"));
            a.Acked = true;
        }
    }

    internal void Handle(RobotMessage m)
    {
        lock (_gate)
        {
            switch (m)
            {
                case MotorActionAck: break; // Each action owns its constructor-ordered C4 subscription.
                case RobotState s:
                    _headMoving = !s.Has(RobotStatusFlag.HeadInPos);
                    _liftMoving = !s.Has(RobotStatusFlag.LiftInPos);
                    _bodyMoving = s.Has(RobotStatusFlag.AreWheelsMoving);
                    _liftAngle = s.LiftAngle;
                    if (_robot.State.HeadCalibrated)
                    {
                        float h = s.HeadAngle;
                        if (h < ReportedHeadLowOob) { _robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.GetCameraHeadPose.HeadAngleOOB", ""); h = MinHeadAngleRad; }
                        else if (h > ReportedHeadHighOob) { _robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.GetCameraHeadPose.HeadAngleOOB", ""); h = MaxHeadAngleRad; }
                        _headAngle = h;
                    }
                    break;
            }
        }
    }

    /// <summary>Waits until the robot's reported state satisfies a condition.</summary>
    private async Task<bool> AwaitState(Func<RobotState, bool> condition, TimeSpan within)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void watch(RobotState s) { if (condition(s)) done.TrySetResult(true); }
        _robot.State.StateUpdated += watch;
        try
        {
            if (_robot.State.Latest is { } now && condition(now)) return true;
            return await Task.WhenAny(done.Task, Task.Delay(within)) == done.Task;
        }
        finally { _robot.State.StateUpdated -= watch; }
    }
}

// fidelity: M13-029
/// <summary>
/// The engine's one PathComponent (Robot+0x5C): Abort/ClearPath below and the M12-032 state machine in NativePathComponent.cs.
/// Fields retain native offsets and P1 constructor values. The production constructor binds the doler and short planners;
/// the robot binds the origin owner, and NativePlannerSet selects the native planner. VizManager::ErasePath (0x006BFACE)
/// only constructs and clears a local Viz message; no robot/API effect. Detached receiver guards remain explicit.
/// </summary>
internal sealed partial class PathComponent
{
    /// <summary><c>PoseOriginList::UnknownOriginID</c> (GOT 0x0103E978 → 0x00C97B20), 0 (see <c>EngineRobotState</c>).</summary>
    internal const uint UnknownOriginId = 0;

    private readonly CozmoRobot _robot;
    private readonly HashSet<string> _missingReported = new();

    internal PathComponent(CozmoRobot robot) { _robot=robot; InitNativeShortPlanners(); PathDolerClearPath=ClearDoler; }

    /// <summary>
    /// +0x38: the ERobotDriveToPoseStatus (M12-023). 4 (Ready) from the constructor (PathComponent::PathComponent 0x00648B14 movs r0,#4;
    /// 0x00648B16 strd r0,r5,[fp,#0x38]). NativePathComponent.SetStatus writes this field (0x006492C4).
    /// NativePathComponent.ExecutePath increments +0x42 (0x0064A3C2..0x0064A3CA), and UpdateCurrentPathSegment
    /// writes +0x40 on matching nonzero path IDs (0x006493B4..0x00649434).
    /// </summary>
    internal int DriveToPoseStatus = 4;
    /// <summary>+0x3C: BaseStationTimer seconds, stored by ClearPath.</summary>
    internal float Field3C;
    /// <summary>+0x40: 0xFF from the constructor (0x00648B1A..0x00648B1C), and set to 0xFF by ClearPath.</summary>
    internal byte Field40 = 0xFF;
    /// <summary>+0x42 and +0x4A: ClearPath copies a non-zero +0x42 into +0x4A.</summary>
    internal ushort Field42, Field44, Field4A;
    internal bool Field48;
    /// <summary>+0x46 (cleared by Abort) and +0x47 (cleared only when a planner is set).</summary>
    internal bool Field46, Field47;
    /// <summary>The shared path pair at +0x30/+0x34: Abort nulls it and releases it.</summary>
    internal PathGoalIndex? SharedPath { get => _goalIndex; set => _goalIndex = value; }
    /// <summary>The 12-byte inline objects of the vector at [+0x50]; each one's destructor is its vtable slot 0.</summary>
    internal readonly List<Cozmo.Robot.Vision.Pose3d> PlannerObjects = new();
    internal Action<Cozmo.Robot.Vision.Pose3d>? PoseReleaseObservedForTest;
    /// <summary>[[+0x50]+0x0C]: Abort stores <see cref="UnknownOriginId"/> here after destroying the objects (0x006491AC..0x006491B4).</summary>
    internal uint PlannerObjectsField0C;

    /// <summary>The planner at +0x20, when set: Abort calls its virtual slot +0x10 (M11).</summary>
    internal Action? PlannerSlot10;
    /// <summary>The ERobotDriveToPoseStatus names, 0x0102F610 (row 4: strings 0x00BFC9C6.. ).</summary>
    internal static readonly string[] StatusNames =
    {
        "Failed", "ComputingPath", "WaitingToBeginPath", "FollowingPath", "Ready", "WaitingToCancelPath", "WaitingToCancelPathAndSetFailure",
    };
    /// <summary>Optional override of the name lookup (tests, M11).</summary>
    internal Func<int, string>? StatusName;
    /// <summary><c>PathComponent::SetDriveToPoseStatus</c> 0x006492C4 (M11).</summary>
    internal Action<int>? SetDriveToPoseStatusHook;
    /// <summary><c>VizManager::ErasePath(robotId)</c> 0x006BFACE (M11).</summary>
    internal Action<uint>? ErasePathHook;
    /// <summary>PathDolerOuter at +4, when set: <c>PathDolerOuter::ClearPath</c> 0x005082B0 (M11).</summary>
    internal Action? PathDolerClearPath;

    internal void ResetToConstructed()
    {
        DriveToPoseStatus = 4;
        Field3C = 0f;
        Field40 = 0xFF;
        Field42 = Field44 = Field4A = 0;
        Field48=false;ResetMachine();
        Field46 = Field47 = false;
        SharedPath = null;
        PlannerObjects.Clear();
        PlannerObjectsField0C = 0;
        _missingReported.Clear();
    }

    private void MissingOnce(string what)
    {
        if (_missingReported.Add(what)) _robot.Engine.EmitStackLog($"MISSING: {what}");
    }

    // fidelity: M13-029
    /// <summary>
    /// PathComponent::Abort (A3), in this order: Planner INFO "Aborting from status '%s'" (event "PathComponent.Abort", the
    /// status name from the table indexed by +0x38); when a planner is set, its virtual +0x10 and +0x47 = 0 (only then); the
    /// shared path pair nulled and released; ClearPath (its result is the return value); for a status of 0, 1 or 4 request
    /// status 4, for 2 or 3 request 5, above 4 nothing (0x0064916E..0x00649188); +0x46 = 0; the stored objects destroyed from the
    /// last to the first through their vtable slot 0, in place, with no operator delete (0x00649198..0x006491A4); then
    /// UnknownOriginID stored into [[+0x50]]+0x0C.
    /// </summary>
    internal int Abort(Func<RobotMessage, bool>? send = null,Func<bool>? current = null)
    {
        // Row 4: the static table at 0x0102F610 is indexed by +0x38 with no bounds check; slot 7 holds 0 in the file image, so a value of 7 or
        // more has no name and what the engine does with it is UNKNOWN (reported on the stack stream).
        string? name = StatusName?.Invoke(DriveToPoseStatus)
                      ?? ((uint)DriveToPoseStatus < StatusNames.Length ? StatusNames[DriveToPoseStatus] : null);
        if(current is not null&&!current())return 1;
        if (name is null) MissingOnce($"ERobotDriveToPoseStatus name for status {DriveToPoseStatus}, read past the table at 0x0102F610; PathComponent.Abort log is unported");
        else _robot.Engine.EmitSourceLog(EngineLogLevel.Info, "Planner", "PathComponent.Abort", $"Aborting from status '{name}'");
        if(current is not null&&!current())return 1;
        if (_nativePlanners?.Current is not null) { _nativePlanners.Stop(); if(current is not null&&!current())return 1; Field47=false; }
        else if (PlannerSlot10 is { } planner) { planner(); if(current is not null&&!current())return 1; Field47 = false; }
        if(current is not null&&!current())return 1;
        SharedPath = null;
        int cleared = ClearPath(send,current);
        if(current is not null&&!current())return cleared;
        int status = DriveToPoseStatus;
        if ((uint)status <= 4)
        {
            int request = ((0x13 >> status) & 1) != 0 ? 4 : 5;
            if (SetDriveToPoseStatusHook is { } set) set(request);
            else SetStatus(request,current);
        }
        if(current is not null&&!current())return cleared;
        Field46 = false;
        while (PlannerObjects.Count > 0)
        {
            var destroy = PlannerObjects[^1];
            PlannerObjects.RemoveAt(PlannerObjects.Count - 1);          // the end pointer moves before the call (0x0064919C)
            PoseReleaseObservedForTest?.Invoke(destroy);
            if(current is not null&&!current())return cleared;
            destroy.Dispose();
        }
        PlannerObjectsField0C = UnknownOriginId;
        return cleared;
    }

    // fidelity: M13-029
    /// <summary>
    /// PathComponent::ClearPath (A4): a non-zero u16 +0x42 is copied to +0x4A; <c>VizManager::ErasePath</c>(robot id); the
    /// PathDolerOuter's ClearPath when it is set; +0x40 = 0xFF; +0x3C = BaseStationTimer seconds; then ClearPath {u16 0}
    /// sent reliable and not hot, its result returned.
    /// </summary>
    internal int ClearPath(Func<RobotMessage, bool>? send = null,Func<bool>? current = null)
    {
        if (Field42 != 0) Field4A = Field42;
        ErasePath();
        if(current is not null&&!current())return 1;
        // PathDolerOuter at +4 is built when the context is set (0x00648B56) by the engine (ctor 0x00648B76..0x00648B92; call 0x0064924A..0x0064924E).
        if (PathDolerClearPath is { } doler) doler();
        else MissingOnce("PathDolerOuter::ClearPath 0x005082B0 (M11): the path doler is not built");
        if(current is not null&&!current())return 1;
        Field40 = 0xFF;
        Field3C = _robot.Engine.Timer.SecondsF;
        // Robot::SendMessage's Result: 0 success, 1 failure (not connected); ClearPath returns it (0x00649280).
        var message = new Cozmo.Protocol.ClearPath { Unknown = 0 };
        return (send is null ? _robot.SendMessage(message) : send(message)) ? 0 : 1;
    }
}
