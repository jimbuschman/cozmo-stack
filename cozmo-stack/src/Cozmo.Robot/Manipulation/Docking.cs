using Cozmo.Protocol;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot.Manipulation;

/// <summary><c>Anki::Cozmo::DockAction</c> (UNITY enum): what the robot's firmware does once the marker is in reach.</summary>
public enum DockAction : byte
{
    PickupLow = 0, PickupHigh = 1, PlaceHigh = 2, PlaceLow = 3, PlaceLowBlind = 4, RollLow = 5, DeepRollLow = 6, PostDockRoll = 7,
    FacePlant = 8, PopAWheelie = 9, Align = 10, AlignSpecial = 11, RampAscend = 12, RampDescend = 13, CrossBridge = 14,
}

/// <summary>
/// The docking method the engine sends in <c>DockWithObject</c> field 7, held at <c>IDockAction</c> +0xBB
/// and named by <c>DriveToPickupObjectAction::SetDockingMethod</c> 0x0055C5A2.
///
/// Only two values are observed in shipped code: the constructor leaves 0, and
/// <c>PickupObjectAction</c> 0x005536EA writes 2. The names of the values are not established, so they
/// are numbered; <c>AlignWithObjectAction</c>, <c>PlaceRelObjectAction</c> and <c>RollObjectAction</c>
/// each write this field too.
/// </summary>
public enum DockingMethod : byte { Default = 0, Method1 = 1, Method2 = 2, Method3 = 3 }

// fidelity: M2-014
/// <summary>
/// <c>PickAndPlaceResult.blockStatus</c>: 0 NO_BLOCK, 1 BLOCK_PLACED, 2 BLOCK_PICKED_UP. The names and values are
/// the engine's <c>EnumToString(BlockStatus)</c> 0x007C168C, whose table at 0x01034984 points to "NO_BLOCK",
/// "BLOCK_PLACED", "BLOCK_PICKED_UP"; <c>HandlePickAndPlaceResult</c> branches on +6 == 2 to its BlockPickedUp
/// log (0x005337A4) and on +6 == 1 to its BlockPlaced log (0x005337A8).
/// </summary>
public enum BlockStatus : byte { NoBlock = 0, BlockPlaced = 1, BlockPickedUp = 2 }

/// <summary>
/// The robot's report at the end of a dock: <c>PickAndPlaceResult {u32 timestamp, bool success, i8 DockingResult,
/// u8 blockStatus}</c> (Unpack 0x007C1AC6, <c>Read&lt;bool&gt;</c> 0x007C1ADA; the handler reads +5 with ldrsb).
/// </summary>
public sealed record DockResult(uint Timestamp, bool Succeeded, sbyte DockingResult, BlockStatus Status)
{
    public override string ToString() => $"{(Succeeded ? "succeeded" : "failed")} result={DockingResult} status={Status} t={Timestamp}";
}

/// <summary>
/// <c>MoveLiftToHeightAction::Preset</c>: LowDock, HighDock, HeightCarry, OutOfFOV (names and order from
/// <c>GetPresetName</c> 0x00548CD4: 0 LowDock, 1 HighDock, 2 HeightCarry, 3 OutOfFOV).
///
/// NATIVE heights, from the preset table at 0x00C54688: 32, 76, 92 and −1. This is the reading the source
/// fidelity sweep settled (CONTROL_LAYER.md "Errata", SOURCE_FIDELITY_AUDIT §"lift limits"); M12 regressed it
/// to 32 / 92 / 72 by taking the lift range limits for the dock heights and a later open-source constant for
/// the carry height. HighDock is 76 mm, and the carry height is 92 mm — which is what
/// <see cref="FlipBlockAction"/> raises the lift to, so the wrong value went straight into M13.
///
/// OutOfFOV is unresolved: the table's fourth entry is −1, which is not a height, and no other constant was
/// found. The carry height stands in for it and says so.
/// </summary>
public static class LiftPresets
{
    public const float LowDockMm = 32f;
    public const float HighDockMm = 76f;
    public const float CarryMm = 92f;
    /// <summary>Unresolved (the table holds −1); the carry height stands in.</summary>
    public const float OutOfFovMm = CarryMm;
}

/// <summary>
/// The engine's <c>CarryingComponent</c>: which object is on the lift, and where the lift is holding it.
/// <c>SetDockObjectAsAttachedToLift</c> runs when a pick-up result reports <c>BlockPickedUp</c>,
/// <c>SetCarriedObjectAsUnattached</c> when a place reports <c>BlockPlaced</c>
/// (<c>HandlePickAndPlaceResult</c>).
///
/// The engine keeps the object in its pose tree, hanging off the lift, so it moves with the robot without
/// anyone recomputing it. This stack has no pose tree, so the same chain is composed on demand - see
/// <see cref="LiftGeometry"/>, which holds every link of it with the address it came from.
/// </summary>
public sealed partial class CarryingComponent
{
    private readonly object _gate = new();
    private uint? _carried;
    // Host identity generation only: invalidates stale LLM lift-load evidence on release/reacquire.
    private ulong _carryGeneration;
    internal (uint? Id, ulong Generation) CarryIdentity { get { lock (_gate) return (_carried,_carryGeneration); } }
    private KnownMarker? _dockMarker;
    // fidelity: M12-040 — Carrying ctor 0x00632A68..0x00632A82, IDs -1 and marker 3.
    internal ushort NativeMarkerCode = 3;

    public bool IsCarryingObject { get { lock (_gate) return _carried is not null; } }
    public uint? CarriedObjectId { get { lock (_gate) return _carried; } }
    /// <summary>The marker the object was picked up by; the engine measures the hold from it.</summary>
    public KnownMarker? DockMarker { get { lock (_gate) return _dockMarker; } }
    public event Action<uint?>? Changed;

    /// <summary>
    /// The carried id ([+8]) equals <paramref name="objectId"/>: the carried ID only, as the engine's inline reads of <c>[[robot+0x284]+8]</c> compare it
    /// (census CARRIED-ONTOP-BINDING-CENSUS-1 Q1). It is NOT <c>CarryingComponent::IsCarryingObject(ObjectID)</c>, which also matches the object resting on
    /// the carried one; that is <see cref="IsCarryingObjectId"/>.
    /// </summary>
    public bool IsCarrying(uint objectId) { lock (_gate) return _carried == objectId; }

    /// <summary>
    /// <c>CarryingComponent::IsCarryingObject(ObjectID)</c> 0x00633F88: true for the carried id ([+8]) and for the id of the object resting on it ([+0x14]).
    /// Every engine call through PLT 0x004A6FAC reads this body (census CARRIED-ONTOP-BINDING-CENSUS-1 Q1, C1..C15): BlockWorld's and VisionSystem's shared
    /// <c>IsCarryingObject</c> binding (below), the Moved/Stopped broadcast exclusion (ManipulationSystem), DriveToObjectAction::InitHelper, the
    /// <c>FindCubesInBeacon</c> predicate (0x0056D142) and CubeLightComponent's RobotDelocalized handler (0x0063A3D0).
    /// </summary>
    // fidelity: M15-020, M11-043, M11-009, M12-008
    public bool IsCarryingObjectId(uint objectId) { lock (_gate) return _carried == objectId || _onTopId == objectId; }

    public void SetCarrying(uint objectId, KnownMarker? dockMarker = null)
    {
        lock (_gate) { _carried = objectId; _carryGeneration++; _dockMarker = dockMarker; }
        Changed?.Invoke(objectId);
    }

    /// <summary>
    /// <c>SetObjectAsAttachedToLift</c>'s state (M12-008): <c>SetCarryingObject</c> plus the object's pose with respect to the lift
    /// (step 6, rotation kept) and <c>this+0x14</c>, the object resting on the carried one (step 8; null is the engine's -1) with its
    /// pose with respect to the carried object.
    /// </summary>
    // fidelity: M12-008
    internal void AttachToLift(uint objectId, KnownMarker dockMarker, Pose3d objectWrtLift, uint? onTopId, Pose3d? topWrtCarried)
    {
        lock (_gate) { _carried = objectId; _carryGeneration++; _dockMarker = dockMarker; _objectWrtLift = objectWrtLift; _onTopId = onTopId; _topWrtCarried = topWrtCarried; }
        Changed?.Invoke(objectId);
    }

    // fidelity: M12-008, M12-046
    // The checked caller stores +14 before SetCarryingObject; that setter then chooses 1/2.
    internal void AttachToLiftChecked(BlockWorld world, uint objectId, KnownMarker marker,
        Pose3d objectWrtLift, uint? onTopId, Pose3d? topWrtCarried)
    {
        lock (_gate) { _dockMarker=marker; _objectWrtLift=objectWrtLift; _onTopId=onTopId; _topWrtCarried=topWrtCarried; }
        SetCarryingObject(world, objectId, (ushort)marker.Code);
    }

    internal bool AttachToLiftChecked(BlockWorld world, uint objectId, KnownMarker marker,
        Pose3d objectWrtLift, uint? onTopId, Pose3d? topWrtCarried, EngineRobot owner, Func<bool> current)
    {
        lock (_gate)
        {
            if (!current()) return false;
            _dockMarker=marker; _objectWrtLift=objectWrtLift; _onTopId=onTopId; _topWrtCarried=topWrtCarried;
        }
        return SetCarryingObject(world, objectId, (ushort)marker.Code, owner, current);
    }

    private Pose3d? _objectWrtLift;
    private uint? _onTopId;
    private Pose3d? _topWrtCarried;
    /// <summary>The carried object's pose with respect to the lift pose (translation <c>(L + 4, 0, -12.5)</c>, rotation kept); null before <c>AttachToLift</c>.</summary>
    public Pose3d? ObjectWrtLift { get { lock (_gate) return _objectWrtLift; } }
    /// <summary><c>CarryingComponent+0x14</c>: the object found resting on the carried one when it was attached; null is the engine's -1.</summary>
    public uint? CarriedOnTopId { get { lock (_gate) return _onTopId; } }
    /// <summary>The on-top object's pose with respect to the carried object: the engine parents it to the carried object (<c>SetParent(obj.pose)</c>, 0x00633006..0x00633010), so it moves with it.</summary>
    public Pose3d? TopWrtCarried { get { lock (_gate) return _topWrtCarried; } }

    // fidelity: M12-045
    internal Action<bool>? NativeUnset;
    public void UnsetCarrying(bool topOnly = false)
    {
        if (NativeUnset is {} unset) { unset(topOnly); return; }
        Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M12-045 UnSetCarryingObjects 0x00633C0C: world/robot recipient is not bound; preserve carrying state");
    }
    /// <summary>
    /// <c>CarryingComponent::UnSetCarryObject(id)</c> 0x00633F6C..0x00633F86: the carried id [+8] -> <c>UnSetCarryingObjects(false)</c> (moveq r1,#0 at
    /// 0x00633F74); the id resting on it [+0x14] -> <c>UnSetCarryingObjects(true)</c> (moveq r1,#1 at 0x00633F80), both through the veneer 0x008CCC7C
    /// (census CARRIED-ONTOP-BINDING-CENSUS-1 Q1). Any other id: neither branch. Called by <c>UpdatePoseInInstance</c> at 0x00505FBC (BlockWorld.UnSetCarryObject).
    /// </summary>
    // fidelity: M12-008, M11-007
    public void UnSetCarryObject(uint objectId)
    {
        bool carried, onTop;
        lock (_gate) { carried = _carried == objectId; onTop = _onTopId == objectId; }
        if (carried) UnsetCarrying(false);
        else if (onTop) UnsetCarrying(true);
    }
    internal uint[] GetCarryingObjects() { lock(_gate) return new[]{_carried,_onTopId}.Where(x=>x.HasValue).Select(x=>x!.Value).Distinct().OrderBy(x=>unchecked((int)x)).ToArray(); }
    internal void ClearNativeCarryingFields(bool topOnly)
    {
        lock(_gate){if(!topOnly){NativeMarkerCode=3;_carried=null;_carryGeneration++;} _onTopId=null;}
        Changed?.Invoke(CarriedObjectId);
    }
}

/// <summary>
/// The engine's <c>DockingComponent</c>: the firmware docks; the engine tells it to start
/// (<c>DockWithObject</c> 0x42) and then, for every camera frame, sends where the dock marker is relative to
/// the robot (<c>DockingErrorSignal</c> 0x48, <c>UpdateDockingErrorSignal</c> 0x0063BE80) until the robot
/// reports <c>PickAndPlaceResult</c> (0xB8). NATIVE from 0x0063C0B6..0x0063C1F0: the marker's pose is taken with
/// respect to the robot pose at the frame's timestamp, clamped flat within 40 degrees (0x3F32B8C2), and the
/// signal is {x = pose.x − placementOffsetX, y = pose.y + placementOffsetY, z = pose.z, angle = yaw + π/2 +
/// placementOffsetAngle, timestamp}; the signal is skipped while the body rotated faster than 22.9 deg/s
/// (0x41B758B4) around the frame time. Message field order is the engine's packing (0x0063BD50 / 0x0063C548);
/// Every field of <c>DockWithObject</c> is now read from the engine rather than guessed - see
/// <see cref="Message"/> - including the two words that are genuinely zero there. So is the error
/// signal's, and its timestamp turned out to come first: the name table had matched the 16-byte
/// <c>VizInterface::DockingErrorSignal</c> by prefix, which shifted every field of this 22-byte message
/// by one word. Its last two bytes the builder never writes at all.
/// </summary>
public sealed class DockingSystem : IDisposable
{
    /// <summary>
    /// The docking error signal's ClampPoseToFlat tolerance: binary32 0x3F32B8C2 (movw/movt 0x0063C182..0x0063C188, passed to
    /// <c>ClampPoseToFlat</c> 0x0063C194), 40 degrees. NOT the double 0.698132 (binary32 0x3F32B8C7).
    /// </summary>
    // fidelity: M12-019
    public static readonly double ClampToFlatAngleRad = BitConverter.UInt32BitsToSingle(0x3F32B8C2);
    public const double RotatingTooFastRadPerSec = 22.9183 * Math.PI / 180;

    private readonly CozmoRobot _robot;
    private readonly VisionSystem _vision;
    private readonly object _gate = new();
    private TaskCompletionSource<DockResult>? _pending;
    private (uint ObjectId, KnownMarker Marker, double OffX, double OffY, double OffAngle, DockAction Action)? _active;

    // fidelity: M4-009
    /// <summary>
    /// DockingComponent+0xC (C11.1 D1..D3): the engine ObjectID of the object the robot is currently docking
    /// with. Default −1 (represented as null); written by <c>DockWithObject</c> (0x0063BA88..0x0063BAB6) and reset to −1 with
    /// marker 3 by <c>IDockAction::~IDockAction</c> (0x00557474..0x0055748C, M12-040); <c>AbortDocking</c> alone does not reset it.
    /// The Moved (CD10a) and Stopped (CD10b) broadcasts exclude a cube whose id equals it.
    /// </summary>
    private readonly DockingComponentData _native;
    private readonly EngineRobot? _nativeOwner;
    private bool _nativeRequest; //explicit legacy Task adapter does not replace native retained-field ownership
    private volatile bool _legacyDockSelected;
    // Set when the legacy DockAsync timeout/cancel branch sent its AbortDocking; consumed by ResetDockTargetAtActionEnd.
    private bool _legacyAbortSent;
    private long _nativeDockGeneration;
    internal long NativeDockGeneration => Interlocked.Read(ref _nativeDockGeneration);

    public uint? DockTargetObjectId { get => _native.TargetId; private set => _native.TargetId = value; }

    public DockingSystem(CozmoRobot robot, VisionSystem vision)
        : this(robot,vision,robot.Engine.Robot) { }
    internal DockingSystem(CozmoRobot robot, VisionSystem vision, EngineRobot? nativeOwner)
    {
        _robot = robot; _vision = vision;
        _nativeOwner = nativeOwner;
        _native = nativeOwner?.DockingOwner ?? new DockingComponentData();
        Carrying = nativeOwner?.CarryingOwner ?? new CarryingComponent();
        _nativeUnset = UnsetCarryingObjects;
        Carrying.NativeUnset = _nativeUnset;
        // fidelity: M1-053
        // Publication reads this active supplier. Its replacement/lifetime semantics remain M12's.
        robot.Carrying = Carrying;
        robot.MessageInternal += OnMessage;
        robot.Engine.PickAndPlaceRoute += OnNativePickAndPlace;
        vision.DockingMarkersProcessed += OnFrame; // M11-064: signal before UpdateAllResults error
        vision.NativeDockingMarkersProcessed += OnNativeFrame;
        vision.C2DockingFrameWithoutMarkers += OnC2BridgeFrame;
        // Everything this instance installs on the vision system is remembered, so Dispose can take back
        // what it put there - and only what it put there. A replacement installs its own and owns them
        // from that moment; a late disposal of the old one must not clear the new one's.
        // fidelity: M11-043, M11-009, M12-008
        // The shared binding BlockWorld and VisionSystem read as CarryingComponent::IsCarryingObject(id): the engine body 0x00633F88 (carried [+8] OR on-top
        // [+0x14]), as every PLT 0x004A6FAC caller it stands for calls it: UpdatePoseInInstance 0x00505E0A, MarkObjectUnknown 0x00507270, MarkObjectDirty
        // 0x00507676, the Moved/Stopped dirty guards 0x0053411E/0x0053492C, AddAndUpdateObjects 0x00620F06, UpdatePoseOfStackedObjects 0x00621926 and
        // UpdateObjectOrigins lambda1 0x00628E60 (census CARRIED-ONTOP-BINDING-CENSUS-1 Q2/Q3). The engine's inline carried-only reads ([+8]) do not use
        // this binding: BlockWorld reads CarriedPrimaryId for them.
        _isCarrying = Carrying.IsCarryingObjectId;
        vision.IsCarryingObject = _isCarrying;
        // fidelity: M11-044, M12-040
        // CouldUseObjectForLocalization 0x0050D170..0x0050D1C6 compares the object's ID with [DockingComponent+0xC]: this component's dock target
        // (constructor -1, DockWithObject's write 0x0063BA88..0x0063BAB6, the IDockAction destructor's reset 0x00557474..0x0055748C).
        _dockTarget = () => DockTargetObjectId;
        vision.World.DockingObjectId = _dockTarget;
        // A delocalization forgets what was located in the origin that has gone, except what the robot is
        // holding: Robot::Delocalize moves the carried objects into the new origin instead (0x00510CF0).
        _carriedObjects = () => Carrying.CarriedObjectId is { } id
            ? new HashSet<uint> { id } : new HashSet<uint>();
        vision.CarriedObjects = _carriedObjects;
    }

    private readonly Action<bool> _nativeUnset;
    private readonly Func<uint?> _dockTarget;
    private readonly Func<uint, bool> _isCarrying;
    private readonly Func<IReadOnlySet<uint>> _carriedObjects;

    public CarryingComponent Carrying { get; }
    public List<RobotMessage> Sent { get; } = new();
    public int ErrorSignalsSent { get; private set; }
    public event Action<string>? Log;
    public SourceLogSink? SourceLog { get; set; }
    /// <summary>
    /// Raised when the robot reports it is moving the lift after a dock (<c>MovingLiftPostDock</c>, tag 0xC5) to a dock action that has registered
    /// its handler (<see cref="RegisterActionHandlers"/>): <c>IDockAction::Init</c> registers it (0x005516EA), so no action means no delivery.
    /// </summary>
    public event Action<bool>? MovingLiftPostDock;
    /// <summary>
    /// Raised when the robot reports a <c>LiftLoad</c> (0xDA) to a dock action that has registered its handler (<c>IDockAction::Init</c> 0x00551750);
    /// its body is the action's own state machine (M12-034, unbuilt), so the stack only receives it (M12-017).
    /// </summary>
    public event Action<bool>? LiftLoad;

    private readonly object _handlerGate = new();
    private readonly Dictionary<int, DockAction> _actionHandlers = new();
    private int _nextHandlerId;

    /// <summary>
    /// <c>IDockAction::Init</c> step 6 (0x005516EA tag 0xC5, 0x00551750 tag 0xDA; M12-017): the action registers its two message handlers and keeps them for its
    /// own lifetime, so the 0xC5/0xDA messages reach a handler only while a dock action is registered. <paramref name="action"/> is the action's
    /// <c>IDockAction+0x80</c>, which the 0xC5 handler compares the received byte with (M12-005). Dispose is the action's destruction (the registration goes with it).
    /// </summary>
    // fidelity: M12-017
    public IDisposable RegisterActionHandlers(DockAction action)
    {
        int id;
        lock (_handlerGate) { id = _nextHandlerId++; _actionHandlers[id] = action; }
        var lift = _robot.Engine.Robot!.SubscribeMessage(RobotMessageId.LiftLoad,
            m => LiftLoad?.Invoke(((Cozmo.Protocol.LiftLoad)m).Field0), "IDockAction");
        return new HandlerRegistration(this, id, lift);
    }

    // fidelity: M12-034 — live action-owned slots; public legacy helper above remains a host test adapter.
    internal IDisposable RegisterActionHandlers(DockActionBase owner, DockAction action)
    {
        DockActionSubscriptions? subscriptions = null;
        LogCallbackDeferral.RunGated(owner.NativeDockGate, () =>
        {
            owner.SetSelectedDockAction(action); // Init step 5 has selected +80 before H1 subscribes.
            owner.Subscriptions ??= new DockActionSubscriptions(_robot, owner);
            owner.Subscriptions.Init(action);
            subscriptions = owner.Subscriptions;
        });
        return subscriptions!;
    }

    internal IDisposable? RegisterActionHandlers(EngineRobot robot, DockActionBase owner, DockAction action)
    {
        if (!NativeOwnerCurrent(robot)) return null;
        DockActionSubscriptions? subscriptions = null;
        LogCallbackDeferral.RunGated(owner.NativeDockGate, () =>
        {
            if (!NativeOwnerCurrent(robot)) return;
            owner.SetSelectedDockAction(action);
            owner.Subscriptions ??= new DockActionSubscriptions(_robot, owner, robot);
            var installed = owner.Subscriptions;
            installed.Init(action);
            if (NativeOwnerCurrent(robot)) subscriptions = installed;
            else
            {
                installed.Dispose();
                if (ReferenceEquals(owner.Subscriptions, installed)) owner.Subscriptions = null;
            }
        });
        return subscriptions;
    }

    private bool NativeOwnerCurrent(EngineRobot owner) => ReferenceEquals(_nativeOwner, owner) &&
        !owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot, owner) && ReferenceEquals(owner.DockingOwner, _native);

    private sealed class HandlerRegistration : IDisposable
    {
        private readonly DockingSystem _owner; private readonly int _id; private int _disposed;
        private readonly IDisposable _lift;
        public HandlerRegistration(DockingSystem owner, int id, IDisposable lift) { _owner = owner; _id = id; _lift = lift; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _lift.Dispose();
            lock (_owner._handlerGate) _owner._actionHandlers.Remove(_id);
        }
    }

    private void Send(RobotMessage m) { Sent.Add(m); _robot.SendMessage(m, flush: true); }

    /// <summary>
    /// Puts the carried object where the lift is holding it, composing the chain the engine keeps as a
    /// pose tree: robot origin, lift pivot, arm, object. See <see cref="LiftGeometry"/>.
    ///
    /// The engine never recomputes this - the object is parented to the lift, so it follows for free -
    /// which is why this is called whenever the robot pose or the lift angle moves as well as on attach.
    /// </summary>
    /// <summary>
    /// Lets go of the carried object, as <c>CarryingComponent::SetCarriedObjectAsUnattached(bool)</c>
    /// 0x006333D4 does.
    ///
    /// The object keeps the pose it was being held at: the engine takes that pose with respect to the
    /// robot and hands it to <c>ObjectPoseConfirmer::AddRobotRelativeObservation(object, pose,
    /// PoseState 2)</c> at 0x00633458, so it stays located, and Dirty, exactly where the lift left it.
    /// It is not forgotten and it is not left Known: it is somewhere the robot put down and has not
    /// looked at since.
    ///
    /// <paramref name="forget"/> is the engine's argument, and it decides whether that survives. With it
    /// set, 0x00633930 also runs <c>BlockWorld::DeleteLocatedObjects</c> and the object goes. A put-down
    /// passes false (<c>BehaviorPutDownBlock</c> 0x005C84CE); a pick-up that turned out to have failed
    /// passes true (<c>PickupObjectAction::Verify</c> 0x00553CAA and 0x00553D2A), because then nobody
    /// knows where the cube is.
    /// </summary>
    public void ReleaseCarriedObject(bool forget = false) => SetCarriedObjectAsUnattached(forget);

    // fidelity: M12-006
    public uint SetCarriedObjectAsUnattached(bool deleteLocated)
    {
        if (_robot.Engine.Robot is not {} robot)
        { Behavior.SteppedBehavior.ReportMissing("M12-006 native Robot::GetPose recipient absent; preserve carrying state"); return 1; }
        return SetCarriedObjectAsUnattached(robot, deleteLocated, false, null);
    }

    internal bool ReleaseCarriedObject(EngineRobot owner, bool forget, Func<bool>? current = null)
        => SetCarriedObjectAsUnattached(owner, forget, true, current) == 0;

    private uint SetCarriedObjectAsUnattached(EngineRobot robot, bool deleteLocated, bool owned, Func<bool>? current)
    {
        bool Current() => !owned || NativeOwnerCurrent(robot) && ReferenceEquals(robot.CarryingOwner, Carrying) && (current?.Invoke() ?? true);
        if (!Current()) return 1;
        using var frameMutation = _vision.World.EnterPoseMutation();
        uint result=1;
        using var diagnostics=Pose3d.UseSourceLog((l,c,k,t)=>_robot.Engine.EmitSourceLog(l,c,k,t),_robot.Engine.Das.ForceFlushNow);
        LogCallbackDeferral.RunGated(robot.PoseTreeGate,()=>
        {
            if(!Current())return;
            if(Carrying.CarriedObjectId is not {} id)
            {
                CarrySource(EngineLogLevel.Warning,"CarryingObjectNotSpecified","Robot not carrying object, but told to place one. (Possibly actually rolling or balancing or popping a wheelie.");return;
            }
            if(!Place(id,false) || !Current())return; // A2/A4: neither UnSet nor deletion on primary failure.
            if(Carrying.CarriedOnTopId is {} topId)Place(topId,true); // A8: top failure still UnSets.
            if(!Current())return;
            var ids=Carrying.GetCarryingObjects();
            if(owned)
            {
                if(!UnsetCarryingObjects(robot,false,current) || !Current())return;
            }
            else Carrying.UnsetCarrying(false);
            if(!Current())return;
            if(deleteLocated)
            {
                var filter=new BlockWorldFilter();filter.AllowedIds.UnionWith(ids);
                // 0x0063388C..0x00633930 inserts the captured carrying IDs into AllowedIds and leaves origin-mode 0.
                // The shared 0x0061D038 implementation clears each matching located object and delivers 0x4C.
                _vision.World.DeleteLocatedObjects(filter);
            }
            result=0;
        });
        return Current() ? result : 1;

        bool Place(uint id,bool top)
        {
            string prefix=top?"Top":"";
            var obj=_vision.World.GetLocatedObjectByIdHelper(id);
            if(obj is null)
            {
                CarrySource(EngineLogLevel.Error,prefix+"CarryingObjectDoesNotExist",FormattableString.Invariant($"{(top?"Top carrying":"Carrying")} object with ID={unchecked((int)id)} no longer exists."));return false;
            }
            using var relative=new Pose3d("");
            if(!Pose3d.GetWithRespectTo(obj.NativePose,robot.GetCheckedMainPose(),relative))
            {
                CarrySource(EngineLogLevel.Error,prefix+"OriginMisMatch",top?"Could not get top carrying object's pose relative to robot's origin.":"Could not get carrying object's pose relative to robot's origin.");return false;
            }
            _vision.World.ApplyRobotRelativeObservation(obj,relative,robot.GetCheckedMainPose()); // always returns0; A6 log is dead.
            var position=obj.NativePose.Translation;
            CarrySource(EngineLogLevel.Info,prefix+"ObjectPlaced",FormattableString.Invariant($"Robot {unchecked((int)robot.NativeRobotId)} successfully placed object {unchecked((int)id)} at ({position.X:F2}, {position.Y:F2}, {position.Z:F2})."));
            return true;
        }
    }

    private void CarrySource(EngineLogLevel level,string suffix,string text)
    {
        _robot.Engine.EmitSourceLog(level,level==EngineLogLevel.Info?"Unnamed":null,"Robot.SetCarriedObjectAsUnattached."+suffix,text);
        if(level==EngineLogLevel.Error)Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
    }

    // fidelity: M12-045
    internal void UnsetCarryingObjects(bool topOnly)
    {
        if(_robot.Engine.Robot is not {} robot)
        {Behavior.SteppedBehavior.ReportMissing("M12-045 UnSetCarryingObjects Robot/LiftPose recipient absent; preserve state");return;}
        UnsetCarryingObjectsCore(robot,topOnly,false,null);
    }

    internal bool UnsetCarryingObjects(EngineRobot owner, bool topOnly, Func<bool>? current = null)
        => UnsetCarryingObjectsCore(owner, topOnly, true, current);

    private bool UnsetCarryingObjectsCore(EngineRobot robot, bool topOnly, bool owned, Func<bool>? current)
    {
        bool Current() => !owned || NativeOwnerCurrent(robot) && ReferenceEquals(robot.CarryingOwner, Carrying) && (current?.Invoke() ?? true);
        if(!Current())return false;
        bool completed=false;
        using var frameMutation=_vision.World.EnterPoseMutation();
        LogCallbackDeferral.RunGated(robot.PoseTreeGate,()=>
        {
            if(!Current())return;
            foreach(uint id in Carrying.GetCarryingObjects())
            {
                if(!Current())return;
                if(topOnly&&Carrying.CarriedOnTopId!=id)continue;
                var obj=_vision.World.GetLocatedObjectByIdHelper(id);
                if(obj is null)
                {
                    _robot.Engine.EmitSourceLog(EngineLogLevel.Error,null,"Robot.UnSetCarryingObjects.NullObject",FormattableString.Invariant($"Object {unchecked((int)id)} robot {unchecked((int)robot.NativeRobotId)} thought it was carrying no longer exists in the world."));
                    Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();continue;
                }
                var parent=obj.NativePose.Node?.Parent;
                if(ReferenceEquals(parent,robot.LiftPose.Node))
                    _robot.Engine.EmitSourceLog(EngineLogLevel.Warning,null,"Robot.UnSetCarryingObjects.StillAttached",FormattableString.Invariant($"Setting carried object '{unchecked((int)id)}' as not being carried, but the pose is still attached to the lift"));
                else if(parent is null && obj.NativePose.Node is not null)
                    _robot.Engine.EmitStackLog("M1-034/M12-045 UnSetCarryingObjects skipped the parent check at 0x00633CE4 (null node read at 0x008452BA)");
                else if(parent is not null&&parent.Parent is not null)
                    _robot.Engine.EmitSourceLog(EngineLogLevel.Warning,null,"Robot.UnSetCarryingObjects.StillAttachedToSomething",FormattableString.Invariant($"Setting carried object '{unchecked((int)id)}' as not being carried, but the pose is still attached to something (other cube?!)"));
            }
            if(!Current())return;
            if(!topOnly&&Carrying.CarriedObjectId is not null)
            {
                var message=new CarryStateUpdate{State=CarryState.CARRY_NONE};
                if(owned)
                {
                    robot.SendCheckedOwned(message,Current);
                    if(!Current())return;
                    Sent.Add(message);
                }
                else Send(message);
            }
            if(!Current())return;
            Carrying.ClearNativeCarryingFields(topOnly);
            completed=Current();
        });
        return completed && Current();
    }

    public void UpdateCarriedObjectPose()
    {
        using var frameMutation=_vision.World.EnterPoseMutation();
        if (Carrying.CarriedObjectId is not { } id || Carrying.DockMarker is not { } marker) return;
        if (_vision.World.GetObjectById(id) is not { } obj) return;
        // 0x00512D74 -> 0x00513664 updates MAIN via the normal odometry/history join.
        // The native attachment at 0x00533850 already parents the object to that live lift tree.
        if (obj.NativeCarryingTree) return;
        if (_vision.History.Latest is not { } state) return;
        // fidelity: M12-008
        // The pose it was attached at keeps its rotation (SetObjectAsAttachedToLift step 6); an object marked as carried
        // without an attach has only the marker to go by.
        var carriedPose = Carrying.ObjectWrtLift is { } wrtLift
            ? LiftGeometry.CarriedObjectWorldPose(state.RobotPose, state.LiftAngleRad, wrtLift)
            : LiftGeometry.CarriedObjectWorldPose(state.RobotPose, state.LiftAngleRad, marker);
        _vision.World.SetCarriedPose(id, carriedPose);
        if (Carrying.CarriedOnTopId is { } topId && Carrying.TopWrtCarried is { } topWrt)
            _vision.World.SetCarriedPose(topId, carriedPose.Compose(topWrt));
    }

    /// <summary>The <see cref="BlockConfigurationManager"/> whose dirty flag (<c>+0xC</c>) <c>SetObjectAsAttachedToLift</c> sets (step 9); wired by <see cref="ManipulationSystem"/>.</summary>
    public BlockConfigurationManager? Configurations { get; set; }

    /// <summary>
    /// The value the last pick-up's <c>SetObjectAsAttachedToLift</c> returned (M12-008); 0 is success. The engine discards it (0x00533848..0x00533854); this property only records it.
    /// </summary>
    public uint LastAttachResult { get; private set; }

    /// <summary>
    /// <c>DockingComponent+5</c>: the PickAndPlaceResult <c>success</c> byte <c>HandlePickAndPlaceResult</c> 0x00533780 stores before it branches on blockStatus
    /// (0x00533790..0x0053379A, M12-008). AlignWithObjectAction::Verify reads it at 0x00553518.
    /// </summary>
    // fidelity: M12-008
    public bool DockingSuccessByte { get => _native.Success; private set => _native.Success = value; }

    /// <summary>
    /// <c>DockingComponent::CanStackOnTopOfObject</c> 0x0063C5C4 (M12-012) = <see cref="CanInteractWithObjectHelper"/> 0x0063C654 and then
    /// <c>!IsPoseTooHigh(pose, 1.0, 15.0, 0.5)</c> (1.0 at 0x0063C614, 15.0 at 0x0063C60E, 0.5 at 0x0063C606, call 0x0063C618); it does not reuse the helper's found-object result.
    /// <c>IsPoseTooHigh</c> (0x00877955) is given the object's pose WITH RESPECT TO THE ROBOT'S POSE (the helper's out pose), so its z is the height above the robot's z, not the world z;
    /// the two differ once the robot's z is not 0. When the helper returns false (its <c>GetWithRespectTo</c> included) the answer is false and IsPoseTooHigh is not called.
    /// </summary>
    // fidelity: M12-012
    public bool CanStackOnTopOfObject(ObservableObject obj)
    {
        // fidelity: M12-012 — the out pose is a local Pose3d (0x0063C5DE/0x0063C5E6) passed to the helper (0x0063C5F8 add r2,sp,#0x14 -> 0x0063C5FE);
        // helper false -> 0 without IsPoseTooHigh (0x0063C602 cbz -> 0x0063C622); the SAME pose goes to IsPoseTooHigh (0x0063C60A add r1,sp,#0x14 -> 0x0063C618).
        using var wrt = new Pose3d();
        if (!CanInteractWithObjectHelper(obj, wrt)) return false;
        return !CubeGeometry.IsPoseTooHigh(obj, wrt, 1.0f, 15.0f, 0.5f);      // ObservableObject::IsPoseTooHigh 0x00877954 (M12-012 C-E4), binary32
    }

    /// <summary>
    /// <c>DockingComponent::CanPickUpObject(obj)</c> 0x0063C7F0..0x0063C850 (M15-020 as <c>FindUsableCubesOutOfBeacons</c>'s predicate uses it): <see cref="CanInteractWithObjectHelper"/> (with an out pose, the object's
    /// pose with respect to the robot) and then NOT <c>ObservableObject::IsPoseTooHigh(poseWrtRobot, 2.0f 0x40000000, 15.0f 0x41700000, 0.5f 0x3F000000)</c> (0x0063C832..0x0063C848, 0x00877954:
    /// <c>D*f1 + f2 + 1e-5 &lt; D*f3 + pose.z</c>), the same shape as <see cref="CanStackOnTopOfObject"/> with f1 = 2.0.
    /// </summary>
    // fidelity: M15-020, M12-012
    public bool CanPickUpObject(ObservableObject obj)
    {
        // fidelity: M12-012, M15-020 — the out pose 0x0063C824 -> helper 0x0063C82A; helper false -> 0 without IsPoseTooHigh (0x0063C82E cbz -> 0x0063C84E);
        // the same pose to IsPoseTooHigh (0x0063C836 -> 0x0063C844).
        using var wrt = new Pose3d();
        if (!CanInteractWithObjectHelper(obj, wrt)) return false;
        return !CubeGeometry.IsPoseTooHigh(obj, wrt, 2.0f, 15.0f, 0.5f);
    }

    /// <summary>
    /// <c>DockingComponent::CanInteractWithObjectHelper</c> 0x0063C654..0x0063C794 (M12-012; re-analysis/research/20260929-R-VIS-M12-gap3-extraction.md Q7, corrected by
    /// 20260929-R-VIS-verify-M12-fix2.md): it reads only the object's family (1 or 2: Block or LightCube), <c>IsRestingFlat(Radians(0x3E32B8C2))</c>, the carried compare
    /// (<c>[[robot+0x284]+8] != id</c>, 0x0063C686..0x0063C698), <c>GetWithRespectTo(obj pose, robot pose, out pose)</c> (0x0063C6A4..0x0063C6BE: a null node or a different root returns false, 0x00845A46..0x00845A58,
    /// 0x00845A62..0x00845A68, and the helper returns false before any filter is built or any search runs) and finally
    /// <c>FindObjectOnTopOrUnderneathHelper(obj, 15.0, default filter, onTop = 1) == null</c> (0x0063C6C0..0x0063C730, 0x0063C78A..0x0063C792; the search is M13-007's with the default filter, BlockWorld.FindObjectOnTopOrUnderneathDefaultFilter: the current origin's located
    /// objects of every family, the same-root predicate, with M13-023's stand-in for tilted/non-cube pairs). NO PoseState test exists in the unit. <c>CanPickUpObject</c> 0x0063C7F0 is <see cref="CanPickUpObject"/>; <c>CanPickUpObjectFromGround</c> 0x0063C880
    /// has no Docking counterpart (the stack's 0x0063C880 shape is NativePickupTargetCache.CanInteract(obj, 0.5, 10, 0)).
    /// The out pose is the object's pose with respect to the robot pose; the callers give it to IsPoseTooHigh (0x0063C5F8/0x0063C60A, 0x0063C824/0x0063C836).
    /// </summary>
    // fidelity: M12-012
    public bool CanInteractWithObjectHelper(ObservableObject obj)
    {
        using var relPose = new Pose3d();
        return CanInteractWithObjectHelper(obj, relPose);
    }

    /// <summary>The helper with its out pose (r2, kept in r7): on success it holds the object's pose with respect to the robot pose (0x0063C6B4 mov r2,r7; 0x0063C6B6).</summary>
    // fidelity: M12-012
    public bool CanInteractWithObjectHelper(ObservableObject obj, Pose3d relPose)
    {
        if (obj.Family is not (ObjectFamily.Block or ObjectFamily.LightCube)) return false;
        if (!obj.IsRestingFlat(BitConverter.Int32BitsToSingle(0x3E32B8C2))) return false;   // Radians(0x3E32B8C2), cited above
        if (Carrying.CarriedObjectId == obj.ObjectId) return false;
        // Stack-only (no engine counterpart, M12-012 unresolved): no robot state yet -> false; with no EngineRobot the robot pose falls back to a
        // parentless copy of the latest state's pose. Both kept as they were in the callers.
        if (_vision.History.Latest is not { } state) return false;
        using var robotPose=_robot.Engine.Robot?.CopyCheckedMainPose()??new Pose3d(state.RobotPose);
        // fidelity: M12-012 — E4 0x0063C6A4 GetPose, 0x0063C6AC Robot::GetPose 0x004EA398, 0x0063C6B4 mov r2,r7, 0x0063C6B6 GetWithRespectTo;
        // not 1 -> return 0 (0x0063C6BA..0x0063C6BE), before the on-top search. A null node or a different root fails (0x00845A46..0x00845A58, 0x00845A62..0x00845A68).
        if (!Pose3d.GetWithRespectTo(obj.NativePose, robotPose, relPose)) return false;
        // fidelity: M12-012, M13-007 — C11 0x0063C730: tol 15 (0x0063C728), onTop 1, the DEFAULT filter (0x0063C6C0..0x0063C71E): the current origin
        // only, every family, obj excluded, the same-root predicate, the first match in the walk order (census FIND-ON-TOP-SAME-ROOT-1 C11).
        return _vision.World.FindObjectOnTopOrUnderneathDefaultFilter(obj, BlockConfigurationManager.RestingOnToleranceMm, onTop: true, "CanInteractWithObjectHelper 0x0063C730") is null;
    }

    /// <summary><c>CarryingComponent::SetObjectAsAttachedToLift</c> 0x00632CC4 (M12-008): see <see cref="LiftGeometry.SetObjectAsAttachedToLift"/>. Returns 0 on success.</summary>
    // fidelity: M12-008
    public uint SetObjectAsAttachedToLift(uint? objectId, MarkerType markerCode)
    {
        using var frameMutation=_vision.World.EnterPoseMutation();
        uint result=LiftGeometry.SetObjectAsAttachedToLift(Carrying,_vision.World,Configurations,_vision.History.Latest,objectId,markerCode,Log,_robot.Engine.Robot?.LiftPose);
        if(result==0&&objectId is {} id&&_vision.World.GetObjectById(id) is {} obj&&Carrying.ObjectWrtLift is {} local&&_robot.Engine.Robot is {} robot)
        {
            // B-M11-8 item 4: tree writes share the robot's pose gate; log callbacks run after it is released.
            LogCallbackDeferral.RunGated(robot.PoseTreeGate,()=>
            {
            if (!obj.NativeCarryingTree) { obj.NativePose.Assign(local);obj.NativePose.SetParent(robot.LiftPose);obj.NativeCarryingTree=true; }
            if(Carrying.CarriedOnTopId is {} topId&&Carrying.TopWrtCarried is {} topLocal&&_vision.World.GetObjectById(topId) is {} top)
            {top.NativePose.Assign(topLocal);top.NativePose.SetParent(obj.NativePose);top.NativeCarryingTree=true;}
            });
        }
        return result;
    }

    private uint SetObjectAsAttachedToLift(EngineRobot owner, uint objectId, MarkerType markerCode, Func<bool> current)
    {
        if (!current()) return LiftGeometry.AttachFailed;
        uint result = LiftGeometry.AttachFailed;
        using var frameMutation = _vision.World.EnterPoseMutation();
        LogCallbackDeferral.RunGated(owner.PoseTreeGate, () =>
        {
            if (!current()) return;
            result = LiftGeometry.SetObjectAsAttachedToLift(Carrying, _vision.World, Configurations,
                owner.PoseHistory.Latest, objectId, markerCode, Log, owner.LiftPose, owner, current);
            if (!current() || result != 0) return;
            if (_vision.World.GetObjectById(objectId) is not { } obj || Carrying.ObjectWrtLift is not { } local) return;
            if (!obj.NativeCarryingTree) { obj.NativePose.Assign(local); obj.NativePose.SetParent(owner.LiftPose); obj.NativeCarryingTree=true; }
            if (!current()) return;
            if (Carrying.CarriedOnTopId is { } topId && Carrying.TopWrtCarried is { } topLocal &&
                _vision.World.GetObjectById(topId) is { } top)
            { top.NativePose.Assign(topLocal); top.NativePose.SetParent(obj.NativePose); top.NativeCarryingTree=true; }
        });
        return current() ? result : LiftGeometry.AttachFailed;
    }

    /// <summary>
    /// The engine's message for a dock, field for field.
    ///
    /// The builder at 0x0063BD50 fills the 21 bytes from arguments <c>DockingComponent::DockWithObject</c>
    /// 0x0063BA44 hands it, and <c>IDockAction::CheckIfDone</c> 0x005521AC is the only thing that calls
    /// that. Following the three of them through gives every field a source:
    ///
    /// <list type="bullet">
    /// <item><b>0</b> — a literal zero. <c>movs r4, #0</c> / <c>str r4, [sp, #0x1c]</c>, and that local is
    ///   what the builder dereferences into the first word. The engine has no other path here, so this
    ///   word is zero on every dock the app has ever sent.</item>
    /// <item><b>1, 2, 3</b> — speed, acceleration, deceleration, from <c>IDockAction</c> +0xAC, +0xB0 and
    ///   +0xB4. Named by their setters: <c>SetSpeed</c> writes +0xAC, <c>SetAccel</c> writes +0xB0 and
    ///   +0xB4, <c>SetSpeedAndAccel</c> writes all three. Defaults 60, 200, 500.</item>
    /// <item><b>4</b> — the <see cref="DockAction"/>, from +0x80.</item>
    /// <item><b>5</b> — <c>IDockAction</c> +0x95, the constructor's <c>bool</c>, passed straight down by
    ///   <c>PickupObjectAction</c>, <c>PopAWheelieAction</c> and <c>RollObjectAction</c> from their own
    ///   third argument. The same flag decides whether the lift track is locked (tracks 7 when it is
    ///   false, 3 when true), so the lift is left to whatever this asks for. Its CLAD name is not
    ///   established; its source is.</item>
    /// <item><b>6</b> — <c>IDockAction</c> +0xBA. The constructor clears it and no shipped action writes
    ///   it, so it is zero on every dock. Zero here is the engine's value, not a stand-in for one.</item>
    /// <item><b>7</b> — the docking method, +0xBB, named by
    ///   <c>DriveToPickupObjectAction::SetDockingMethod</c> 0x0055C5A2. <c>PickupObjectAction</c> sets 2.</item>
    /// <item><b>8</b> — <c>IDockAction</c> +0xC1, a <c>bool</c>; <c>PickupObjectAction</c> sets 1,
    ///   the constructor 0.</item>
    /// </list>
    ///
    /// Until this was read, the three speeds were written one field early — into words 0, 1 and 2, with
    /// zero in word 3 — so every dock this stack sent had its speed where the robot reads whatever word 0
    /// is, and no deceleration at all.
    /// </summary>
    public static DockWithObject Message(float speedMmps, float accelMmps2, float decelMmps2, DockAction action,
                                         bool unlockLiftTrack = false, DockingMethod method = DockingMethod.Default,
                                         bool flag8 = false) => new()
    {
        // fidelity: M12-005
        UnusedZero = 0,
        SpeedMmps = speedMmps,
        AccelMmps2 = accelMmps2,
        DecelMmps2 = decelMmps2,
        DockAction = (byte)action,
        Field5 = unlockLiftTrack,
        Field6 = 0,
        DockingMethod = (byte)method,
        Field8 = flag8,
    };

    /// <summary>
    /// Starts a dock on a located object's marker and completes with the robot's result (or null on timeout).
    /// While it runs, every processed frame that sees the marker sends a docking error signal.
    /// </summary>
    public async Task<DockResult?> DockAsync(ObservableObject target, KnownMarker marker, DockAction action, PathMotionProfile profile,
                                             double placementOffsetX = 0, double placementOffsetY = 0, double placementOffsetAngle = 0,
                                             bool unlockLiftTrack = false, DockingMethod method = DockingMethod.Default,
                                             bool flag8 = false, TimeSpan? timeout = null, CancellationToken cancel = default,
                                             Action? onPickingOrPlacingRise = null)
    {
        // fidelity: M12-003
        TaskCompletionSource<DockResult> tcs;
        lock (_gate)
        {
            if (_pending is not null) throw new InvalidOperationException("a dock is already running");
            tcs = _pending = new TaskCompletionSource<DockResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Increment(ref _nativeDockGeneration);
            _nativeRequest=false;
            _legacyDockSelected=true;
            _legacyAbortSent=false;
            _active = (target.ObjectId, marker, placementOffsetX, placementOffsetY, placementOffsetAngle, action);
            // fidelity: M4-009
            // C11.1 D2 (0x0063BAAC/0x0063BAB6): DockWithObject copies the docked object's ObjectID into +0xC.
            DockTargetObjectId = target.ObjectId;
            _native.MarkerCode=unchecked((ushort)marker.Code);
            ErrorSignalsSent = 0;
            // 0x0055233E: after DockWithObject succeeds CheckIfDone stores 0 in IDockAction+0x94, the previous value of the IS_PICKING_OR_PLACING mirror
            _prevPickingOrPlacing = false;
            _onPickingOrPlacingRise = onPickingOrPlacingRise;
        }
        _vision.World.MarkDirty(target.ObjectId);                          // ObjectPoseConfirmer::MarkObjectDirty in DockWithObject
        Log?.Invoke($"Docking with marker {marker.Code} using action {action}.");
        Send(Message(profile.DockSpeedMmps, profile.DockAccelMmps2, profile.DockDecelMmps2, action, unlockLiftTrack, method, flag8));
        // the error signal for the current frame, if the marker is in it right now
        if (_vision.LastResult is { } last) OnFrame(last);
        // fidelity: M12-017
        // The squint is NOT added here: CheckIfDone adds it on the first tick on which the robot reports IS_PICKING_OR_PLACING (see OnMessage, RobotState).
        Task done;
        using var reg = cancel.Register(() => tcs.TrySetCanceled());
        try { done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(20), CancellationToken.None)); }
        finally { lock (_gate) { _pending = null; _active = null; _onPickingOrPlacingRise = null; } }
        if (done != tcs.Task || tcs.Task.IsCanceled)
        {
            Log?.Invoke("dock did not report a result in time; aborting");
            Send(new AbortDocking());
            // The engine sends AbortDocking once, from ~IDockAction (0x0055747A..0x0055747C); this legacy abort stands in for it, so the
            // action-end reset must not send a second one for the same dock.
            lock (_gate) _legacyAbortSent = true;
            return null;
        }
        return tcs.Task.Result;
    }

    /// <summary>
    /// <c>CarryingComponent::PlaceObjectOnGround</c> → <c>PlaceObjectOnGround</c> (0x44); completes with the
    /// robot's <c>PickAndPlaceResult</c> (expected <c>BlockPlaced</c>), or null on timeout.
    /// </summary>
    public async Task<DockResult?> PlaceOnGroundAsync(PlaceObjectOnGround message, TimeSpan timeout, CancellationToken cancel)
    {
        TaskCompletionSource<DockResult> tcs;
        lock (_gate)
        {
            if (_pending is not null) throw new InvalidOperationException("a dock is already running");
            tcs = _pending = new TaskCompletionSource<DockResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Log?.Invoke("PlaceObjectOnGround sent");
        Send(message);
        using var reg = cancel.Register(() => tcs.TrySetCanceled());
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, CancellationToken.None));
        lock (_gate) _pending = null;
        return done == tcs.Task && !tcs.Task.IsCanceled ? tcs.Task.Result : null;
    }

    /// <summary>
    /// <c>CarryingComponent::PlaceObjectOnGround(bool)</c> 0x00632A88 as <c>PlaceObjectOnGroundAction::Init</c> calls it (M15-022): no carried object logs "Robot.PlaceObjectOnGround.NotCarryingObject"
    /// and returns 1 (0x00632A88..); otherwise <c>DockingComponent+5 = 0</c> (<c>strb r2,[r1,#5]</c> 0x00632A9E), then the <c>PlaceObjectOnGround</c> message (builder 0x00632B88) is sent and 0 is
    /// returned. Nothing waits for the robot's <c>PickAndPlaceResult</c>: <c>HandlePickAndPlaceResult</c> 0x00533780 handles it when it arrives (<see cref="OnMessage"/>).
    /// </summary>
    // fidelity: M15-022, M12-015
    public bool PlaceObjectOnGround(bool flag)
    {
        if (Carrying.CarriedObjectId is null)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "Robot.PlaceObjectOnGround.NotCarryingObject", "");
            return true;
        }
        DockingSuccessByte = false;
        Log?.Invoke("PlaceObjectOnGround sent");
        Send(GroundPlacement.Message(flag));
        return false;
    }

    internal bool PlaceObjectOnGroundOwned(EngineRobot owner, CarryingComponent carrying, Func<bool> current)
    {
        if ((carrying.CarriedObjectId ?? uint.MaxValue) == uint.MaxValue) return true;
        _native.Success = false;
        Log?.Invoke("PlaceObjectOnGround sent");
        if (!current()) return true;
        var message = GroundPlacement.Message(false);
        Sent.Add(message);
        return !owner.SendCheckedOwned(message);
    }

    // fidelity: M12-040
    /// <summary>
    /// <c>IDockAction::~IDockAction</c> 0x00557474..0x0055748C, run at the end of a legacy <see cref="DockActionBase"/> (success, failure or cancel): if
    /// DockingComponent+4 (the IS_PICKING_OR_PLACING byte) is non-zero, <c>AbortDocking</c> first; then, unconditionally, the marker code +0x10 := 3 and the
    /// dock target +0xC := -1 (none). The four native runners do the same in their own ending.
    /// </summary>
    internal void ResetDockTargetAtActionEnd()
    {
        bool alreadySent;
        lock (_gate) { alreadySent = _legacyAbortSent; _legacyAbortSent = false; }
        // At most one AbortDocking per dock: if the legacy DockAsync timeout/cancel branch already sent it, the engine's single
        // destructor abort has been delivered (its unconditional send is a pre-existing M12 deviation from the +4 gate).
        if (_native.Active != 0 && !alreadySent) Abort();
        _native.MarkerCode = 3;
        _native.TargetId = null;
    }

    /// <summary><c>DockingComponent::AbortDocking</c>.</summary>
    public bool Abort()
    {
        // fidelity: M12-018 — 0x0063BE10..0x0063BE5E: send result only, no state writes.
        var message = new AbortDocking();
        Sent.Add(message);
        return _robot.SendMessage(message, reliable: true);
    }

    internal bool AbortNativeDock(EngineRobot owner, Func<bool>? current = null)
    {
        if (!NativeOwnerCurrent(owner) || current is not null && !current()) return false;
        var message = new AbortDocking();
        bool sent = owner.SendCheckedOwned(message, () => NativeOwnerCurrent(owner) && (current?.Invoke() ?? true));
        if (sent) Sent.Add(message);
        return sent;
    }

    //0063BA44..BD50: retained canonical request state, independent of legacy pending Tasks.
    internal bool StartNativeDock(uint id,short code,DockAction action,PathMotionProfile profile,DockingMethod method=DockingMethod.Method2,bool flagC1=true)
        => StartNativeDockCore(_robot.Engine.Robot,id,code,action,profile,method,flagC1,false,null);

    internal bool StartNativeDock(EngineRobot owner,uint id,short code,DockAction action,PathMotionProfile profile,
        DockingMethod method=DockingMethod.Method2,bool flagC1=true,Func<bool>? current=null,float offsetX=0)
        => StartNativeDockCore(owner,id,code,action,profile,method,flagC1,true,current,offsetX);

    private bool StartNativeDockCore(EngineRobot? owner,uint id,short code,DockAction action,PathMotionProfile profile,
        DockingMethod method,bool flagC1,bool owned,Func<bool>? current,float offsetX=0)
    {
        bool OwnerCurrent() => !owned || owner is not null && NativeOwnerCurrent(owner) && (current?.Invoke() ?? true);
        if (!OwnerCurrent()) return false;
        long generation = Interlocked.Increment(ref _nativeDockGeneration);
        bool Current() => NativeDockGeneration == generation && OwnerCurrent() && NativeDockGeneration == generation;
        using var mutation=_vision.World.EnterPoseMutation();
        if (!Current()) return false;
        var target=_vision.World.GetLocatedObjectByIdHelper(id);if(target is null)return false;
        _nativeRequest=true;
        _native.MarkerCode=unchecked((ushort)code);_native.TargetId=id;
        var markers=target.Markers.Where(m=>unchecked((short)m.Code)==code).ToArray();
        if(markers.Length==0)return false;
        if(markers.Length>1)Log?.Invoke("DockWithObject.MultipleMarkers: first matching marker retained");
        if (!Current()) return false;
        bool child=false;
        for(var node=markers[0].PoseOnObject.Node?.Parent;node is not null;node=node.Parent)
            if(ReferenceEquals(node,target.NativePose.Node)){child=true;break;}
        if(!child)return false;
        _vision.World.MarkDirty(id);
        if (!Current()) return false;
        _native.Success=false;
        // DockWithObject copies the align action's +0x9C into the correction offset (0x005522AE, 0x0063BA44..0x0063BD50).
        _native.Slot14=BitConverter.SingleToUInt32Bits(offsetX);_native.Slot18=0;_native.Slot1C=0;
        _legacyDockSelected=false;
        var message=Message(profile.DockSpeedMmps,profile.DockAccelMmps2,profile.DockDecelMmps2,action,false,method,flagC1);
        if(!owned)
        {
            Sent.Add(message);
            if(owner is null)return _robot.SendMessage(message,reliable:true);
            return owner.SendCheckedOwned(message,Current) && Current();
        }
        bool sent=owner!.SendCheckedOwned(message,Current);
        if(!Current())return false;
        if(sent)Sent.Add(message);
        return sent;
    }
    private uint? _c2LastMarkerFrame;
    private long _c2LastMarkerGeneration=-1;
    internal const uint C2DockGapBridgeMs=1000; // Vector's no-correction approach window (research 2026-12-07)
    private void OnC2BridgeFrame(EngineRobot owner, uint timestamp)
    {
        if(_c2LastMarkerFrame is not {} last || _c2LastMarkerGeneration!=NativeDockGeneration)return;
        uint age=unchecked(timestamp-last);
        if(age==0 || age>C2DockGapBridgeMs)return;
        OnNativeFrame(owner,timestamp,bridged:true,age);
    }
    private void OnNativeFrame(EngineRobot owner, uint timestamp) => OnNativeFrame(owner,timestamp,false,0);
    private void OnNativeFrame(EngineRobot owner, uint timestamp, bool bridged, uint age)
    {
        if(!bridged){_c2LastMarkerFrame=timestamp;_c2LastMarkerGeneration=NativeDockGeneration;}
        long generation = NativeDockGeneration;
        if (!NativeOwnerCurrent(owner) || _legacyDockSelected) return;
        if((_native.TargetId??uint.MaxValue)==uint.MaxValue)return;
        if (_vision.NativeDockingRotatingTooFast(owner, timestamp))
        {
            // 0x0063BEC0..0x0063BEDA: this also covers an unavailable IMU bracket.
            owner.Engine.EmitSourceLog(EngineLogLevel.Info, "VisionComponent",
                "VisionComponent.UpdateDockingErrorSignal.RotatingTooFast", $"Body rotating too fast at time {timestamp}");
            return;
        }
        if (NativeDockGeneration != generation || !NativeOwnerCurrent(owner) || _legacyDockSelected) return;
        uint targetId = _native.TargetId!.Value;
        ushort code = _native.MarkerCode;
        DockingErrorSignal? signal = null;
        using (_vision.World.EnterPoseMutation())
        {
            LogCallbackDeferral.RunGated(owner.PoseTreeGate, () =>
            {
                if (NativeDockGeneration != generation || !NativeOwnerCurrent(owner) || _legacyDockSelected || _native.TargetId != targetId || _native.MarkerCode != code) return;
                var target = _vision.World.GetLocatedObjectByIdHelper(targetId);
                if (target is null)
                {
                    // 0x0063C0AC..0x0063C106
                    owner.Engine.EmitSourceLog(EngineLogLevel.Error, null, "VisionComponent.UpdateVisionMarkers.NullDockObject",
                        $"Dock object {unchecked((int)targetId)} is null, can't send docking error signal");
                    Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                    return;
                }
                var markers = target.Markers.Where(marker => unchecked((ushort)marker.Code) == code).ToArray();
                if (markers.Length != 1)
                {
                    // 0x0063C04C..0x0063C0A6
                    owner.Engine.EmitSourceLog(EngineLogLevel.Error, null, "VisionComponent.UpdateVisionMarkers.BadNumDockingMarkers",
                        $"Expecting 1 dockMarker have {markers.Length}");
                    Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                    return;
                }

                // Robot::GetComputedStateAt at 0x00517118 names a history key
                // output (0x00517122..0x0051712C), copies the pose, and reparents
                // the copy to the current origin (0x00517134..0x00517144).
                HistRobotState? computed = null;
                uint key = 0;
                uint resolvedTime = 0;
                // C2:dock-gap-bridge: a frame with no marker has no computed state yet (the engine computes one only for
                // marker frames, 0x00654D60), so the bridge computes it from the same history the marker path uses.
                uint status = bridged
                    ? owner.PoseHistory.ComputeAndInsertNative(timestamp, ref resolvedTime, ref computed, requestKey: true, ref key)
                    : owner.PoseHistory.GetComputedNative(timestamp, ref computed, requestKey: true, ref key);
                if (status != 0)
                {
                    // 0x0063C00A..0x0063C020
                    owner.Engine.EmitSourceLog(EngineLogLevel.Warning, null, "VisionComponent.UpdateVisionMarkers.GetHistoricRobotPoseFailed",
                        $"Failed to get computed state at time {timestamp}, result {status}");
                    return;
                }
                if (!owner.TryGetNativeOriginOwner(owner.CurrentOriginId, out var origin) || origin is null)
                {
                    Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M12-019 docking correction: current PoseOriginList pose unavailable at 0x00517144");
                    return;
                }
                using var statePose = new Pose3d(computed!.Pose);
                statePose.SetParent(origin);
                using var relative = new Pose3d("");
                if (!Pose3d.GetWithRespectTo(markers[0].PoseOnObject, statePose, relative))
                {
                    // 0x0063C1EC..0x0063C242
                    owner.Engine.EmitSourceLog(EngineLogLevel.Error, null, "VisionComponent.UpdateVisionMarkers.GetMarkerWRTRobotFailed",
                        $"Failed to get dockMarker {markers[0].Code} wrt robot");
                    Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                    return;
                }
                using var root = relative.GetWithRespectToRoot();
                Rotation3d flat = NativeDockingGeometry.Clamp(relative.Quaternion, root.Quaternion);
                float x = (float)relative.Translation.X - BitConverter.UInt32BitsToSingle(_native.Slot14);
                float y = (float)relative.Translation.Y + BitConverter.UInt32BitsToSingle(_native.Slot18);
                float z = (float)relative.Translation.Z;
                float yaw = flat.AngleAroundZ;
                double angle = (double)yaw + Math.PI / 2;
                angle += (double)BitConverter.UInt32BitsToSingle(_native.Slot1C);
                signal = new DockingErrorSignal { Timestamp=timestamp, XDist=x, YDist=y, ZDist=z,
                    Angle=(float)angle, Field5=false, Field6=false };
            });
        }
        if (signal is null) return;
        bool Current() => NativeDockGeneration == generation && NativeOwnerCurrent(owner) && !_legacyDockSelected && _native.TargetId == targetId && _native.MarkerCode == code;
        if (owner.SendCheckedOwned(signal, Current) && Current())
        {
            Sent.Add(signal); ErrorSignalsSent++;
            if(bridged)owner.Engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.DockGapBridgeName}: t={timestamp} no marker in frame; sent stored-pose error signal {age} ms after the last marker frame (x={signal.XDist:F1} y={signal.YDist:F1} angle={signal.Angle:F3})"));
        }
    }
    private void OnFrame(VisionFrameResult r)
    {
        // fidelity: M12-013, M12-014, M12-019
        (uint ObjectId, KnownMarker Marker, double OffX, double OffY, double OffAngle, DockAction Action) active;
        lock (_gate) { if (!_legacyDockSelected || _active is not { } a) return; active = a; }
        if (r.PoseData.RotatingTooFast) return;
        var seen = r.Markers.FirstOrDefault(m => m.Code == active.Marker.Code);
        if (seen is null) return;
        var obj = _vision.World.GetObjectById(active.ObjectId);
        var known = obj?.Markers.FirstOrDefault(k => k.Code == active.Marker.Code);
        if (obj is null || known is null || _vision.Calibration is null) return;
        // the marker's pose from this frame: solve it directly from the observed corners
        var cal = _vision.Calibration;
        var camera = new CameraModel(cal, r.PoseData.CameraPose);
        // the marker's own geometry, not a square of its width: the charger's marker is 20 x 27, and
        // solving it as square puts the pose the docking error signal is built from in the wrong place
        var solved = PoseEstimation.Solve(camera, known.Corners3d(), seen.Corners);
        if (solved is null) return;
        var markerInWorld = camera.Pose.Compose(solved.ObjectInCamera);
        var wrtRobot = markerInWorld.WithRespectTo(r.PoseData.RobotPose);
        var flat = NativeDockingGeometry.Clamp(wrtRobot.Quaternion, markerInWorld.Quaternion);
        double x = wrtRobot.Translation.X - active.OffX, y = wrtRobot.Translation.Y + active.OffY, z = wrtRobot.Translation.Z;
        double angle = flat.AngleAroundZ + Math.PI / 2 + active.OffAngle;
        // The timestamp is the first word, not the last: UpdateDockingErrorSignal writes its only
        // argument straight into it at 0x0063C14A, before any of the geometry.
        Send(new DockingErrorSignal { Timestamp = r.Timestamp, XDist = (float)x, YDist = (float)y, ZDist = (float)z,
                                      Angle = (float)angle, Field5 = false, Field6 = false });
        ErrorSignalsSent++;
    }

    private bool _prevPickingOrPlacing;
    private Action? _onPickingOrPlacingRise;

    private void OnNativePickAndPlace(RobotMessage m) => HandleMessage(m);
    private void OnMessage(RobotMessage m)
    {
        if (m is PickAndPlaceResult) return; // Impl owns this native B8 handler.
        HandleMessage(m);
    }
    private void HandleMessage(RobotMessage m)
    {
        switch (m)
        {
            // fidelity: M12-017
            // IDockAction::CheckIfDone 0x005521AC (0x0055234A..0x00552398): byte [[IDockAction+0xCC]+4] is the IS_PICKING_OR_PLACING mirror of the RobotState status word
            // (ubfx r1,r6,#2,#1; strb r1,[r0,#4] at 0x00512A9C..0x00512AA0); IDockAction+0x94 holds its previous value. When the bit is set and the previous value was 0 the
            // squint is added (the second gate, ShouldApplyDockingSquint 0x005524AC, is the action's callback); a bit that stays set is only RUNNING.
            case RobotState rs:
            {
                Action? rise = null;
                lock (_gate)
                {
                    if (_active is null || _onPickingOrPlacingRise is null) break;
                    bool bit = (rs.Status & (uint)RobotStatusFlag.IsPickingOrPlacing) != 0;
                    // +0x94 is stored only on the prev == 0 path (0x005522C4 `cbz r1,0x0055234A` -> 0x0055234C strb); with prev != 0 and the bit set CheckIfDone returns RUNNING at
                    // 0x005522CE without a store, and with the bit clear it takes the finish path: +0x94 never returns to 0 within a dock, so at most ONE squint is added.
                    if (!_prevPickingOrPlacing)
                    {
                        _prevPickingOrPlacing = bit;
                        if (bit) rise = _onPickingOrPlacingRise;
                    }
                }
                rise?.Invoke();
                break;
            }
            case PickAndPlaceResult r:
            {
                var result = new DockResult(r.Field0, r.Field1, r.Field2, (BlockStatus)r.Field3);
                bool owned = _nativeRequest;
                long generation = NativeDockGeneration;
                var owner = _nativeOwner;
                uint? originalTarget = _native.TargetId;
                ushort originalMarker = _native.MarkerCode;
                bool Current() => NativeDockGeneration == generation && (!owned || owner is not null && NativeOwnerCurrent(owner) &&
                    ReferenceEquals(owner.CarryingOwner, Carrying) && _nativeRequest &&
                    _native.TargetId == originalTarget && _native.MarkerCode == originalMarker);
                if (!Current()) break;
                Log?.Invoke($"PickAndPlaceResult: {result}");
                if (!Current()) break;
                // HandlePickAndPlaceResult 0x00533780 stores [msg+4] (success) into DockingComponent+5 (0x00533790..0x0053379A) before it branches on blockStatus (M12-008).
                // The native dock verification paths consume this byte, including AlignWithObjectAction at 0x00553518.
                // fidelity: M12-008
                DockingSuccessByte = result.Succeeded;
                // The dock in progress; a result that arrives with no dock running has neither an object nor a marker, so the attach below cannot
                // be reached without both (the previous code's "no marker" case was unreachable: object and marker come from the same tuple).
                (uint ObjectId, KnownMarker Marker)? dock;
                lock (_gate) dock = !_nativeRequest?(_active is {} a?(a.ObjectId,a.Marker):null):_native.TargetId is {} id&&id!=uint.MaxValue&&_vision.World.GetLocatedObjectByIdHelper(id) is {} target&&target.Markers.FirstOrDefault(m=>unchecked((ushort)m.Code)==_native.MarkerCode) is {} marker
                    ?(id,marker):null;
                if (result.Succeeded && result.Status == BlockStatus.BlockPickedUp && dock is { } d)
                {
                    // HandlePickAndPlaceResult 0x00533850 (blockStatus == 2 and success != 0) calls SetDockObjectAsAttachedToLift, i.e.
                    // SetObjectAsAttachedToLift 0x00632CC4, which places the object on the lift, so the world model stops holding it where it
                    // was last seen on the table. The engine DISCARDS the return value (0x00533848..0x00533854: r0 is not read, the next
                    // instruction returns): a failed attach changes nothing (no rollback, message or retry). LastAttachResult and the log line
                    // are this stack's observation only; nothing acts on them.
                    // fidelity: M12-008
                    uint attach = owned ? SetObjectAsAttachedToLift(owner!, d.ObjectId, d.Marker.Code, Current)
                                        : SetObjectAsAttachedToLift(d.ObjectId, d.Marker.Code);
                    if (!Current()) break;
                    LastAttachResult = attach;
                    if (attach != 0) Log?.Invoke($"SetObjectAsAttachedToLift returned {attach} (discarded by HandlePickAndPlaceResult, M12-008)");
                    if (!Current()) break;
                    // Native parent links are already installed, including the carried top at 0x00633006..0x00633010.
                    // Only host objects without that tree use the explicit pose update.
                    UpdateCarriedObjectPose();
                }
                if (result.Succeeded && result.Status == BlockStatus.BlockPlaced)
                {
                    if (owned) ReleaseCarriedObject(owner!, false, Current); else ReleaseCarriedObject();
                    if (!Current()) break;
                    _vision.EnableModeImmediately(1,true);
                }
                TaskCompletionSource<DockResult>? tcs; lock (_gate) tcs = _pending;
                tcs?.TrySetResult(result);
                break;
            }
            // M12-005 / R-P4: the engine compares the received byte for equality with IDockAction+0x80
            // (the DockAction this dock was started with), not for non-zero.
            // M12-017: IDockAction::Init registers the 0xC5 handler (0x005516EA) and the 0xDA handler (0x00551750) for the action; with no action registered
            // nothing receives the message (the earlier code raised MovingLiftPostDock(false) with no dock action at all).
            case MovingLiftPostDock ml:
            {
                DockAction[] registered; lock (_handlerGate) registered = _actionHandlers.Values.ToArray();
                foreach (var a in registered) MovingLiftPostDock?.Invoke(ml.Field0 == (byte)a);
                break;
            }
            case Cozmo.Protocol.LiftLoad: break; // Constructor/Init-ordered native subscriptions own DA.
        }
    }

    /// <summary>
    /// Gives the vision system back everything this instance installed on it, and nothing else.
    ///
    /// A disposed component that leaves a callback behind is still deciding: the carried-object updater
    /// would go on writing a pose into the world, and the carrying question the world asks before it
    /// dirties a moved cube would still be answered by a component nobody is using. But a replacement may
    /// already have installed its own, so each delegate is only cleared while it is still the one this
    /// instance put there.
    /// </summary>
    public void Dispose()
    {
        if(ReferenceEquals(Carrying.NativeUnset,_nativeUnset))Carrying.NativeUnset=null;
        _robot.MessageInternal -= OnMessage;
        _robot.Engine.PickAndPlaceRoute -= OnNativePickAndPlace;
        _vision.DockingMarkersProcessed -= OnFrame;
        _vision.NativeDockingMarkersProcessed -= OnNativeFrame;
        _vision.C2DockingFrameWithoutMarkers -= OnC2BridgeFrame;
        if (ReferenceEquals(_vision.IsCarryingObject, _isCarrying)) _vision.IsCarryingObject = null;
        if (ReferenceEquals(_vision.World.DockingObjectId, _dockTarget)) _vision.World.DockingObjectId = null;
        if (ReferenceEquals(_vision.CarriedObjects, _carriedObjects)) _vision.CarriedObjects = null;
    }
}
