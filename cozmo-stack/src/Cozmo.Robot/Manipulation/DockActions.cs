using Cozmo.Protocol;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot.Manipulation;

/// <summary>
/// The marker code <c>TurnTowardsObjectAction</c> is given by <c>SetupTurnAndVerifyAction</c> (M12-037): the dock's own marker code <c>[+0x82]</c>, or
/// <c>*(short*)Marker::ANY_CODE</c> (GOT 0x0103EA10) when <c>[+0xF7]</c> is set. The numeric value of <c>ANY_CODE</c> is not in the inventory, so it is a named case
/// and not a number.
/// </summary>
// fidelity: M12-037
public readonly record struct DockTurnCode(short? Code)
{
    /// <summary><c>Marker::ANY_CODE</c>.</summary>
    public static readonly DockTurnCode Any = new(null);
    public bool IsAny => Code is null;
    public override string ToString() => IsAny ? "ANY_CODE" : Code!.Value.ToString();
}

/// <summary>A sub-action <c>SetupTurnAndVerifyAction</c> adds to its compound (M12-037). Each one stores 1 at <c>[action+0x56]</c> (<see cref="Field0x56"/>).</summary>
// fidelity: M12-037
public abstract record DockSubAction
{
    /// <summary><c>[action+0x56] = 1</c> (0x00551F9C..0x00552164); its meaning is not in the inventory.</summary>
    public bool Field0x56 => true;
}

/// <summary>
/// <c>VisuallyVerifyNoObjectAtPoseAction(robot, pose, halfSize)</c> (0x10C bytes) with <c>AddIgnoreID(obj.ID)</c>: <see cref="Pose"/> is the target's pose in its root frame with the
/// translation raised by the object's Z extent, <see cref="HalfSize"/> is 0.5 * (dx, dy, dz) (M12-037). Its body is M8's and unread.
/// </summary>
public sealed record VisuallyVerifyNoObjectAtPose(Pose3d Pose, Vec3 HalfSize, IReadOnlyList<uint> IgnoreIds) : DockSubAction;

/// <summary>
/// <c>TurnTowardsObjectAction(robot, ObjectID [this+0x7C], short code, Radians(0), true, false)</c> (0x198 bytes, M12-037). The names of its last three arguments are not in the
/// inventory, so they are carried as the literals the record gives. Its body is M13's and unread.
/// </summary>
public sealed record TurnTowardsObject(uint ObjectId, DockTurnCode Code) : DockSubAction
{
    /// <summary>The <c>Radians(0)</c> argument.</summary>
    public double RadiansArgument => 0.0;
    /// <summary>The <c>true</c> argument.</summary>
    public bool BoolArgument5 => true;
    /// <summary>The <c>false</c> argument.</summary>
    public bool BoolArgument6 => false;
}


/// <summary>
/// The <c>CompoundActionSequential(robot, {})</c> (0xAC bytes, <c>[compound+0x56] = 1</c>) that <c>SetupTurnAndVerifyAction</c> stores at <c>IDockAction+0x98</c> (M12-037): the
/// verify action first, then the turn action. The async model runs it to completion: the first sub-action that does not succeed ends it with its result.
/// </summary>
// fidelity: M12-037
public sealed class DockCompound
{
    private readonly List<DockSubAction> _actions = new();
    public IReadOnlyList<DockSubAction> Actions => _actions;
    /// <summary><c>[compound+0x56] = 1</c>.</summary>
    public bool Field0x56 => true;
    internal void Add(DockSubAction a) => _actions.Add(a);

    /// <summary><c>IActionRunner::Update</c> on the compound, run until it is done.</summary>
    public async Task<ActionResult> RunAsync(IDockSubActionExecutor executor, List<string> trace, CancellationToken cancel)
    {
        foreach (var a in _actions)
        {
            var r = await executor.RunAsync(a, trace, cancel);
            if (r != ActionResult.Success) return r;
        }
        return ActionResult.Success;
    }
}

/// <summary>Runs the sub-actions of <see cref="DockCompound"/>. Their engine bodies are M8's and M13's and unread, so the default is <see cref="StandInDockSubActions"/>.</summary>
public interface IDockSubActionExecutor
{
    Task<ActionResult> RunAsync(DockSubAction action, List<string> trace, CancellationToken cancel);
}

/// <summary>
/// LABELLED STAND-IN for the two sub-action bodies the inventory does not settle (M12-037: "VisuallyVerifyNoObjectAtPoseAction / TurnTowardsObjectAction bodies are M8/M13"),
/// which differs from the engine:
/// <list type="bullet">
/// <item><c>VisuallyVerifyNoObjectAtPoseAction</c>: no action exists here; it is a COUNTED NO-OP that returns success (<see cref="UnreadVerifyCalls"/>, and a trace line on every call). The
///   engine's action can fail the dock when an object stands in the box above the target; this stack never does.</item>
/// <item><c>TurnTowardsObjectAction</c>: the existing <see cref="ManipulationSystem.TurnTowardsObjectAsync"/> with its maximum turn set to pi (the turn's <c>Radians(0)</c> argument
///   and the two bools are not mapped; the earlier stand-in used pi) followed by the two-second wait for a visible marker of the object that the earlier stand-in also made
///   (<see cref="ManipulationSystem.WaitForVisibleMarkerAsync"/>); not seeing it is 0x0300001D.</item>
/// </list>
/// </summary>
// fidelity: M12-037
public sealed class StandInDockSubActions : IDockSubActionExecutor
{
    private readonly ManipulationSystem _m;
    public StandInDockSubActions(ManipulationSystem m) { _m = m; }
    /// <summary>How many times the no-op <c>VisuallyVerifyNoObjectAtPoseAction</c> stub ran.</summary>
    public int UnreadVerifyCalls { get; private set; }

    public async Task<ActionResult> RunAsync(DockSubAction action, List<string> trace, CancellationToken cancel)
    {
        switch (action)
        {
            case VisuallyVerifyNoObjectAtPose v:
                UnreadVerifyCalls++;
                trace.Add($"SetupTurnAndVerifyAction: VisuallyVerifyNoObjectAtPoseAction body unread (M8): stub, assumed clear (pose {v.Pose.Translation}, half size {v.HalfSize})");
                return ActionResult.Success;
            case TurnTowardsObject t:
                trace.Add($"SetupTurnAndVerifyAction: TurnTowardsObjectAction body unread (M13): existing turn stand-in for object {t.ObjectId}, code {t.Code}");
                await _m.TurnTowardsObjectAsync(t.ObjectId, Math.PI, cancel);
                var seen = await _m.WaitForVisibleMarkerAsync(t.ObjectId, TimeSpan.FromSeconds(2), cancel);
                if (seen is null) { trace.Add("IDockAction.CheckIfDone.VisualVerifyFailed: VisualVerification of object failed, stopping IDockAction."); return ActionResult.VisualObservationFailed; }
                return ActionResult.Success;
            default:
                throw new NotSupportedException($"unknown dock sub-action {action}");
        }
    }
}

/// <summary>
/// <c>TurnTowardsObjectAction(robot, ObjectID, short markerCode, Radians maxTurn, bool, bool)</c> (ctor 0x00549DC0, vtable 0x01021A24, name "TurnTowardsObject", type 0x2C) as
/// <c>PlaceObjectOnGroundAction</c> builds it (M15-022): maxTurn <c>Radians(0.0f)</c> (the <c>TurnTowardsPoseAction</c> base's +0x170), the first bool (<see cref="TurnTowardsObject.BoolArgument5"/>) at +0x180
/// and the second (<see cref="TurnTowardsObject.BoolArgument6"/>) at +0x192, the "verify visually" flag; the ctor also sets +0x193 = 1 and the pan tolerance +0x194 = 0x3DB2B8C2.
/// <para><c>Init</c> 0x0054A1F0: an object that <c>GetLocatedObjectByIdHelper</c> does not find is 0x03000004 (BAD_OBJECT, 0x0054A44A: the base value 0x03000002 + 2); with the marker code equal to
/// <c>*Marker::ANY_CODE</c> the pose is <c>ObservableObject::GetClosestMarkerPose(robot pose, planar = 1)</c> (0x0054A27C), a failure being the base value 0x03000002 (BAD_MARKER, 0x0054A2F6 -> 0x0054A6FE);
/// otherwise the object's markers with that code (0x0054A372), none being 0x03000002, and of those the one nearest the robot by <c>x*x + y*y + z*z</c> of its pose with respect to the robot (strictly
/// smaller, 0x0054A3C4..0x0054A438). The pose goes to <c>+0x164</c> (<c>+0x178 = 1</c>, 0x0054A6D8..0x0054A6E4) and the result is <c>TurnTowardsPoseAction::Init</c> (0x0054A6EA, the stack's
/// <see cref="Cozmo.Robot.Vision.TurnTowardsPoseAction"/>, M13-020).</para>
/// <para><c>CheckIfDone</c> 0x0054ADD4: the first call runs the pose turn (the compound at +0x78) to its result; a non-zero result is the action's. Then, with the visual-verify byte +0x192 clear, the action ends
/// with 0 (0x0054ADF2..0x0054ADF8 -> 0x0054AF60): the <c>PlaceObjectOnGroundAction</c> case (+0x180 = 1, +0x192 = 0). With +0x192 SET and an object ID ([+0x188] != -1) the engine instead builds a
/// <c>TrackObjectAction</c> (0x130 bytes at 0x0054AE08, ctor PLT 0x004A952C at 0x0054AE1E) and queues it with <c>QueueAction(3)</c> (0x0054AE2C). A <c>VisuallyVerifyObjectAction</c> (0x9C bytes, ctor
/// PLT 0x004A9688, 0x0054AED8..0x0054AF1E) is built when +0x180 is set and +0x193 is 0 (0x0054AE3A..0x0054AE46, 0x0054AECE..0x0054AED4); with +0x193 set (the ctor's 1) the finished turn instead calls the reset at PLT
/// 0x004A9970, clears +0x193, sets the pan tolerance from +0x194 and returns RUNNING (0x0054AE48..0x0054AEBC). <c>NativeTurnTowardsObjectRunner</c> models that as a second turn pass followed
/// by the verify step.</para>
/// <para><b>Not on a production path</b> (FLIP-DOCK-COMPOUND-GAPS-1, 2026-11-25): this executor is constructed only by tests (callers searched: <c>new TurnTowardsObjectExecutor(</c>;
/// <see cref="DockActionBase"/> defaults to <see cref="StandInDockSubActions"/>), and <see cref="TurnTowardsObject.BoolArgument6"/> is the constant false, so the +0x192 branch below never runs.
/// The production dock, roll, wheelie, place-relative, pickup and charger runners use <c>NativeTurnTowardsObjectRunner</c>, which builds the VisuallyVerifyObjectAction step
/// (<c>NativeVerifyObjectRunner</c>) and is constructed with track = false at every production site (the TrackObjectAction ctor's only callers are 0x0052AD20, the app's TrackToObject message,
/// and 0x0054AE1E; TrackObjectAction is excluded, M13-036).</para>
/// <para><c>[verify+0x56] = 1</c> set by <c>PlaceObjectOnGroundAction::Init</c> is <c>IActionRunner</c>'s suppress-track-lock byte (<c>UnlockTracks</c> 0x005408EC skips it, M8-009); this stack's actions take no
/// track locks, so it has no effect here.</para>
/// </summary>
// fidelity: M15-022
public sealed class TurnTowardsObjectExecutor : IDockSubActionExecutor
{
    private readonly ManipulationSystem _m;
    public TurnTowardsObjectExecutor(ManipulationSystem m) { _m = m; }

    public async Task<ActionResult> RunAsync(DockSubAction action, List<string> trace, CancellationToken cancel)
    {
        if (action is not TurnTowardsObject t) throw new NotSupportedException($"TurnTowardsObjectExecutor runs only TurnTowardsObject, not {action}");
        // Init 0x0054A1F0
        var obj = _m.World.GetLocatedObjectById(t.ObjectId);                                                  // 0x0054A21C GetLocatedObjectByIdHelper(id, -1)
        if (obj is null) { trace.Add($"TurnTowardsObjectAction.Init: object {t.ObjectId} not found"); return ActionResult.BadObject; }
        if (_m.Vision.History.Latest is not { } latest) { trace.Add("TurnTowardsObjectAction.Init: no robot pose"); return ActionResult.BadPose; }     // the engine always has Robot::GetPose(); the stack's TurnTowardsPoseAction answers BAD_POSE the same way
        using var robot = _m.CopyPreActionRobotPose()??new Pose3d(latest.RobotPose);
        Pose3d markerPose;
        if (t.Code.IsAny)
        {
            if (ObjectPoseQueries.GetClosestMarkerPose(obj, robot, planar: true, out var wrt) is null)
            { trace.Add("TurnTowardsObjectAction.Init: GetClosestMarkerPose failed"); return ActionResult.BadMarker; }       // 0x03000002
            markerPose = robot.Compose(wrt);wrt.Dispose();
            if(robot.HasParent){Pose3d parent=null!;if(robot.TryGetParent(ref parent))using(parent)markerPose.SetParent(parent);}
        }
        else
        {
            float best = Cozmo.Robot.Behavior.BeaconFloorGeometry.FltMax;                                        // 0x0054A3B8 vldr s16 (0x0054A744 = 0x7F7FFFFF)
            Pose3d? chosen = null;
            foreach (var m in obj.Markers.Where(k => unchecked((short)(int)k.Code) == t.Code.Code))
            {
                using var world=m.PoseOnObject.GetWithRespectToRoot();
                using var relative=world.WithRespectTo(robot);
                var rel=relative.Translation;
                float x = (float)rel.X, y = (float)rel.Y, z = (float)rel.Z;
                float d2 = x * x;
                d2 += y * y;
                d2 += z * z;
                float dist = MathF.Sqrt(d2);                                                                    // vsqrt.f32 0x0054A402 (sqrtf for a NaN, 0x0054A410)
                if (dist < best) { best = dist; chosen?.Dispose();chosen = new Pose3d(world); }                                               // vcmpe s18,s16; bpl skips (0x0054A41C..0x0054A424)
                // a marker whose pose cannot be taken with respect to the robot ends Init with 0x03000005 (0x0054A65C..0x0054A6B8); the stack's one origin makes that impossible here
            }
            if (chosen is null) { trace.Add($"TurnTowardsObjectAction.Init: object {t.ObjectId} has no marker with code {t.Code}"); return ActionResult.BadMarker; }
            markerPose = chosen.Value;
        }
        using var markerOwner=markerPose;
        var turn = new Cozmo.Robot.Vision.TurnTowardsPoseAction(_m.Vision, markerPose, t.RadiansArgument);
        ActionResult r;
        try
        {
            uint init = turn.Init();                                                                            // 0x0054A6EA
            if (init != 0) return (ActionResult)init;
            // CheckIfDone 0x0054ADD4
            r = (ActionResult)(uint)await turn.ExecuteAsync(cancel);
        }
        catch (NotSupportedException e)
        {
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("TurnTowardsObjectAction -> TurnTowardsPoseAction: an unread engine function was reached: " + e.Message + "; the verify action fails with Abort 0x03000000");
            return ActionResult.Abort;
        }
        if (r != ActionResult.Success) return r;
        // TurnTowardsObject.BoolArgument6 ([+0x192]) is the constant false, so TurnTowardsObjectAction::CheckIfDone's TrackObjectAction branch (0x0054ADF2..0x0054AE2C) is not reached here
        // (the production path is NativeTurnTowardsObjectRunner; see the class remarks).
        return ActionResult.Success;
    }
}

/// <summary>
/// <c>RotationMatrix3d::GetRotatedParentAxis&lt;'Z'&gt;</c> 0x005507A0..0x00550852 (M12-030, verified in 20260929-R-VIS-verify-M12-gap3.md Q6): it reads the row
/// <c>v = (R(2,0), R(2,1), R(2,2))</c> and returns +-1 (X), +-2 (Y) or +-3 (Z), the sign being + when the dominant component is strictly &gt; 0 and - otherwise, the dominant
/// axis chosen with strict &gt; comparisons (ties prefer X, then Y, over Z); 0 is never returned. The 'X' and 'Y' instantiations that
/// <c>SetupTurnAndVerifyAction</c> uses (<c>GetDimInParentFrame&lt;'X'/'Y'&gt;</c>, M12-037) are taken to read rows 0 and 1 in the same way (the record verifies only 'Z').
/// </summary>
// fidelity: M12-030, M12-037
public static class RotatedParentAxis
{
    // STACK-BLOCKS-1 O3-O5,005507A0..00550854: exact float matrix row2 at native cache callers.
    // The existing public/double specification and its other callers retain their contract.
    internal static int GetNativeZ(Mat3 r)
    {
        float x=(float)r[2,0],y=(float)r[2,1],z=(float)r[2,2];
        float dominant=MathF.Abs(x),value=x;int axis=1;
        if(MathF.Abs(y)>dominant){axis=2;dominant=MathF.Abs(y);value=y;}
        if(MathF.Abs(z)>dominant){axis=3;value=z;}
        return value>0f?axis:-axis;
    }
    /// <param name="parentAxis">0 for 'X', 1 for 'Y', 2 for 'Z'.</param>
    public static int Get(Mat3 r, int parentAxis)
    {
        double x = r[parentAxis, 0], y = r[parentAxis, 1], z = r[parentAxis, 2];
        double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
        int axis = 1; double dominant = ax, value = x;
        if (ay > dominant) { axis = 2; dominant = ay; value = y; }
        if (az > dominant) { axis = 3; value = z; }
        return value > 0 ? axis : -axis;
    }

    /// <summary><c>ObservableObject::GetDimInParentFrame&lt;'X'/'Y'/'Z'&gt;</c> 0x00557794 (M12-033): +-3 gives size.z, +-2 size.y, else size.x.</summary>
    public static double DimInParentFrame(ObservableObject o, int parentAxis)
    {
        var size = o.CustomDefinition is {ValidGrip:true} grip?grip.Size:CubeGeometry.SizeOf(o.Type);
        return Math.Abs(Get(o.Pose.Rotation, parentAxis)) switch { 3 => size.Z, 2 => size.Y, _ => size.X };
    }
}

/// <summary>
/// The engine's <c>IDockAction</c> (0x005502D8..0x00552560) as the base of the dock actions. <see cref="RunAsync"/> is <c>Init</c> in the engine's
/// 14-step order (M12-017; the doc there lists which steps are modelled) followed by <c>CheckIfDone</c>'s dock: the object must be located ("Dock object is
/// null"); with <c>[+0xB9]</c> (<see cref="CheckPreActionPose"/>) <c>GetPreActionPoses</c> (M12-031, <see cref="DockPreActionPoses"/>) decides whether the robot is
/// within the threshold of a pre-action pose (0x04000001 when it is too far); the subclass's <c>SelectDockAction</c> picks the firmware action; <c>InitInternal</c>
/// runs last; the docking squint is added by <c>CheckIfDone</c> (0x00552394), which sends <c>DockWithObject</c> ("Docking with marker %d (%s) using action %s").
/// The subclass's <c>Verify</c> judges the result. The default pre-action angle tolerance is 7.5 degrees from the constructor
/// (<see cref="PreActionAngleToleranceRad"/>). The turn-and-verify compound (<c>SetupTurnAndVerifyAction</c>, M12-037) is built exactly; its two sub-action bodies are M8/M13's
/// and run through <see cref="SubActions"/> (default <see cref="StandInDockSubActions"/>, a labelled stand-in).
/// </summary>
public abstract partial class DockActionBase
{
    // fidelity: M12-017, M12-020
    /// <summary>
    /// The <c>IDockAction</c> constructor's pre-action angle tolerance <c>[this+0x88]</c>: Radians of 7.5 degrees (M12-017, research Q6.19). The
    /// inventory gives the value in degrees, not as a literal; the float used is 0x3E060A92, the literal the same record family uses for the same 7.5 degrees
    /// (<c>DriveToObjectAction+0x14C</c>, 0x0055850C).
    /// </summary>
    public static readonly double PreActionAngleToleranceRad = BitConverter.UInt32BitsToSingle(0x3E060A92);

    protected readonly ManipulationSystem M;
    protected readonly List<string> _trace = new();

    protected DockActionBase(ManipulationSystem m, uint objectId) { M = m; ObjectId = objectId; SubActions = new StandInDockSubActions(m); }

    // Host async action continuations share this gate with native message callbacks.
    internal readonly object NativeDockGate = new();
    private uint _objectId;
    public uint ObjectId { get { lock (NativeDockGate) return _objectId; } private set { lock (NativeDockGate) _objectId = value; } }
    internal void InvalidateDockTarget() => ObjectId = uint.MaxValue;
    private byte _liftLoadState;
    internal byte LiftLoadState { get { lock (NativeDockGate) return _liftLoadState; } set { lock (NativeDockGate) _liftLoadState = value; } } // +C2; direct DA body belongs to M2-023.
    internal DockActionSubscriptions? Subscriptions;
    internal int LiftAnimationTrigger => this switch { PickupObjectAction => 0x207, PlaceRelObjectAction place => place.Field0xF0, RollObjectAction => 0x20A, _ => 0x23F };
    internal ActionResult CheckDeletedTarget() => ObjectId == uint.MaxValue ? (ActionResult)0x03000004 : ActionResult.Running;
    public PathMotionProfile Profile { get; set; } = PathMotionProfile.Default;
    /// <summary>The engine's <c>_shouldCheckPreActionPose</c> (set false by the helpers when they just drove there).</summary>
    public bool CheckPreActionPose { get; set; } = true;
    private DockAction? _selectedDockAction;
    public DockAction? SelectedDockAction { get { lock (NativeDockGate) return _selectedDockAction; } protected set { lock (NativeDockGate) _selectedDockAction = value; } }
    internal void SetSelectedDockAction(DockAction selected) => SelectedDockAction=selected;
    public DockResult? Result { get; protected set; }
    /// <summary>The bool <c>IDockAction::CheckIfDone</c> stores from <c>AddSquint</c> at <c>IDockAction+0xF4</c> (M12-017).</summary>
    public bool DockSquintAdded { get; private set; }
    public IReadOnlyList<string> Trace => _trace;

    /// <summary>
    /// <c>[+0xF7]</c> (M12-037): selects <c>Marker::ANY_CODE</c> instead of <c>[+0x82]</c> as the turn action's code. The wire factories store 1 for Align, FacePlant, Pickup, PopAWheelie,
    /// RollObject and (through a register) PlaceRelObject (0x00529CF6..0x0052AAC6). The <c>IDockAction</c> constructor
    /// clears the word at +0xF4 (0x005503DA), including +0xF7; it is false unless a caller sets it.
    /// </summary>
    // fidelity: M12-037
    public bool Field0xF7 { get; set; }
    /// <summary><c>[+0x82]</c> (M12-017 steps 7 and 8): 3 after step 7, then the chosen marker's code at the join 0x00551844.</summary>
    public short Field0x82 { get; private set; } = 3; // ctor 0x00550354..0x00550358.
    /// <summary>Constructor and Init use 3. At the pre-action join, vtbl+0x34 in IDock, Pickup, PlaceRel, Roll, PopAWheelie
    /// and Align resolves to 0x00557382 (return null). CrossBridge alone overrides it (0x0055722C); not on the supported dock paths.</summary>
    public short Field0x84 { get; private set; } = 3;
    /// <summary>The compound <c>SetupTurnAndVerifyAction</c> stored at <c>IDockAction+0x98</c> on the last <see cref="RunAsync"/>; null before <c>Init</c> reaches step 9.</summary>
    public DockCompound? TurnAndVerify { get; private set; }
    /// <summary>Runs the compound's sub-actions (M12-037); the default is the labelled stand-in <see cref="StandInDockSubActions"/>.</summary>
    public IDockSubActionExecutor SubActions { get; set; }

    /// <summary><c>[+0xC0]</c>: when non-zero <c>SetupTurnAndVerifyAction</c> adds the verify-no-object action; the <c>IDockAction</c> default is 1 (M12-037). <see cref="PlaceRelObjectAction"/> stores 0 (M12-025).</summary>
    protected virtual bool VerifyNoObjectAtPoseEnabled => true;
    /// <summary><c>[+0xC8]</c>: when non-zero <c>SetupTurnAndVerifyAction</c> adds the turn action; the default is 1 (M12-037).</summary>
    protected virtual bool TurnTowardsObjectEnabled => true;

    protected abstract PreActionType PreActionType { get; }
    protected abstract DockAction? SelectDockAction(ObservableObject target);
    /// <summary>
    /// <c>IDockAction::Init</c> step 5 (vptr+0x38, 0x00551654): the subclass's <c>SelectDockAction</c> returns an ActionResult and a non-zero one is returned
    /// by <c>Init</c> after the warning "IDockAction.Init.DockActionSelectionFailure" (research Q6.5). The default adapts the older nullable form: null is
    /// <c>Abort</c> 0x03000000, which is the C# dock actions' existing result for it (the inventory gives no engine result for them; only
    /// <see cref="PlaceRelObjectAction"/>'s, M12-017, is itemised).
    /// </summary>
    protected virtual ActionResult SelectDockActionResult(ObservableObject target, out DockAction action)
    {
        var selected = SelectDockAction(target);
        action = selected.GetValueOrDefault();
        return selected is null ? ActionResult.Abort : ActionResult.Success;
    }
    protected abstract ActionResult Verify(ObservableObject? target, DockResult result);
    protected virtual Task<ActionResult> VerifyAsync(ObservableObject? target,DockResult result,CancellationToken cancel)=>Task.FromResult(Verify(target,result));
    protected virtual void ResetVerification() { }
    protected virtual void RetireVerification() { }
    /// <summary>
    /// The virtual <c>InitInternal</c> (vptr+0x30) that <c>IDockAction::Init</c> calls as its LAST setup step (0x00551C0C..0x00551C14: after the pre-action
    /// check, <c>SelectDockAction</c>, the handler registration, <c>SetupTurnAndVerifyAction</c>, the reaction lock, the cube light and <c>RemoveSquint</c>),
    /// returning early on a non-zero result (M12-017 step 13; <c>PlaceRelObjectAction</c>'s body is M12-025).
    /// </summary>
    protected virtual ActionResult InitInternal() => ActionResult.Success;
    protected virtual (double X, double Y, double Angle) PlacementOffset => (0, 0, 0);
    /// <summary>
    /// <c>DockWithObject</c> byte 7, held at <c>IDockAction</c> +0xBB (M12-005): the constructor leaves 0 (the 0x100 word at 0x005503AA) and the complete list of writers
    /// is <c>AlignWithObjectAction</c> 0x005533F6 (2, one alignment type), <c>PickupObjectAction</c> 0x005536EA (2), <c>PlaceRelObjectAction::InitInternal</c> 0x00554E12
    /// (3 iff |B'| &gt;= 1e-5), <c>PlaceRelObjectAction::SelectDockAction</c> 0x005554D0 (0), <c>RollObjectAction</c> 0x005565D6 (0; the 5 stored at 0x005565DC is the
    /// DockAction byte) and <c>DriveToPickupObjectAction::SetDockingMethod</c> 0x0055C5A2 (its argument; that class is not built here). Each subclass overrides this.
    /// </summary>
    // fidelity: M12-005
    protected virtual DockingMethod DockingMethod => DockingMethod.Default;

    /// <summary>
    /// <c>DockWithObject</c> field 5, the <c>IDockAction</c> constructor's last bool held at <c>IDockAction+0x95</c> (0x00550382, read at 0x00552278; M12-005).
    /// The C# dock actions other than <see cref="PlaceRelObjectAction"/> have no constructor argument for it and keep the value they always sent (false).
    /// </summary>
    protected virtual bool DockFlag95 => false;

    /// <summary>
    /// <c>DockWithObject</c> field 8, held at <c>IDockAction</c> +0xC1. The constructor leaves 0 and
    /// <c>PickupObjectAction</c> 0x005536F8 writes 1. Its CLAD name is not established.
    /// </summary>
    protected virtual bool DockFlag8 => false;

    /// <summary>
    /// True for the LEGACY <see cref="PlaceRelObjectAction"/> (the constructor <c>(m, id, onTop)</c>, M12-028): its callers' behaviour that the inventory does not settle is kept as it was
    /// before this batch: no <c>SetupTurnAndVerifyAction</c> compound and no observed-marker choice; after <c>InitInternal</c> the turn towards the object (existing stand-in), the marker facing
    /// the robot (<see cref="MarkerFacing"/>) and <see cref="VerifyNoObjectAtPlacementPose"/> as the earlier code did, with NO visible-marker wait.
    /// </summary>
    protected virtual bool UsesLegacyTurnAndVerify => false;

    /// <summary>The target's side marker whose outward normal points most towards the robot (the pre-batch stand-in, kept for the legacy place callers).</summary>
    protected static KnownMarker? MarkerFacing(ObservableObject target, Pose3d robot)
    {
        KnownMarker? best = null; double bestDot = 0.2;
        foreach (var m in target.Markers)
        {
            var n = (target.Pose.Rotation * m.NormalOnObject).Normalized();
            if (Math.Abs(n.Z) > 0.5) continue;
            var toRobot = (robot.Translation - target.Pose.Apply(m.PoseOnObject.Translation)) with { Z = 0 };
            double dot = n.Dot(toRobot.Normalized());
            if (dot > bestDot) { bestDot = dot; best = m; }
        }
        return best;
    }

    /// <summary>The pre-batch stand-in for <c>VisuallyVerifyNoObjectAtPoseAction</c> against the world model (kept for the legacy place callers): no other located object within half a cube of where the carried object goes.</summary>
    protected bool VerifyNoObjectAtPlacementPose(ObservableObject target, Pose3d robot)
    {
        var (ox, oy, _) = PlacementOffset;
        var toTarget = (target.Pose.Translation - robot.Translation) with { Z = 0 };
        var ahead = toTarget.Normalized(); var side = new Vec3(-ahead.Y, ahead.X, 0);
        var where = target.Pose.Translation + ahead * ox + side * oy;
        uint? carried = M.Docking.Carrying.CarriedObjectId;
        foreach (var o in M.World.LocatedObjects)
        {
            if (o.ObjectId == target.ObjectId || o.ObjectId == carried) continue;
            var d = (o.Pose.Translation - where) with { Z = 0 };
            if (d.Length < CubeGeometry.CubeSizeMm / 2) return false;
        }
        return true;
    }

    /// <summary>
    /// <c>ObservableObject::GetObservedMarkers(vec&amp;, sinceTime)</c> 0x00876C50 (M12-037): <c>sinceTime == 0</c> gives an empty vector; otherwise every marker of the object's
    /// list (in list order) whose last-observed time (<c>marker+0x48</c>) is &gt;= <paramref name="sinceTime"/>. This stack keeps no per-marker time (a CHOICE): the markers of the object's
    /// last observation (<see cref="ObservableObject.LastObservedMarkers"/>) carry the object's <see cref="ObservableObject.LastObservedTimestamp"/> and every other marker 0, so
    /// <c>Init</c>'s call with <c>sinceTime = [obj+0x1C]</c> (the object's own last-observed time) returns exactly the last observation's markers.
    /// </summary>
    // fidelity: M12-037
    public static IReadOnlyList<KnownMarker> GetObservedMarkers(ObservableObject obj, uint sinceTime)
    {
        if (sinceTime == 0) return Array.Empty<KnownMarker>();
        if (obj.LastObservedTimestamp < sinceTime) return Array.Empty<KnownMarker>();
        return obj.Markers.Where(m => obj.LastObservedMarkers.Contains(m.Code)).ToList();
    }

    /// <summary>
    /// The marker choice of <c>IDockAction::Init</c> when <c>[+0xB9]</c> is 0 (0x00551960; M12-017): <see cref="GetObservedMarkers"/> with <c>[obj+0x1C]</c>; none is an error log and
    /// 0x0300001D (0x00551A30..0x00551A82), exactly one is that marker with no distance check; two or more go through the engine's distance loop, ported once in
    /// <see cref="NativeDockMarkerSelection.Closest"/> (S7..S15: the marker pose parented to the object pose, <c>GetWithRespectTo</c> the robot pose, f32 d2 compared with
    /// f32(best*best), best = sqrtf(d2) on a win; a marker whose <c>GetWithRespectTo</c> fails is logged and skipped).
    /// Whether the engine can reach that failure is UNKNOWN (census S19, RECOVERABLE_GAP in M12-017): the target comes from the current-origin bucket (S18), but no read
    /// establishes that a current-origin object's pose root always equals the robot pose's root. In this stack one input that reaches it is the parentless robot pose
    /// <see cref="ManipulationSystem.CopyPreActionRobotPose"/> builds when <c>Robot.Engine.Robot</c> is null.
    /// When nothing wins (every marker skipped, or every d2 NaN) the engine calls <c>GetCodeName(null)</c> (0x0055199A..0x005519A0 -> 0x0087E1D0) and reads address 0
    /// (S17): under the M1-034 standing rule the stack skips this dock action, logs that visibly (naming M1-034 and M12-017) and returns BadMarker 0x03000002, the result it
    /// already produced for a null marker. That result is a stack choice for the crash path; the engine's NullDockMarker join (0x00551844) is not reached from this branch.
    /// </summary>
    // fidelity: M12-017, M12-037
    internal static ActionResult ChooseObservedMarker(ObservableObject target, Pose3d robot, out KnownMarker? marker, List<string> trace,
        SourceLogSink? log = null, Func<short,string?>? codeName = null, Action<string>? stackLog = null)
    {
        marker = null;
        var observed = GetObservedMarkers(target, target.LastObservedTimestamp);
        if (observed.Count == 0)
        {
            trace.Add("IDockAction.Init: no observed markers on the dock object (error); 0x0300001D");
            return ActionResult.VisualObservationFailed;
        }
        if (observed.Count == 1) { marker = observed[0]; return ActionResult.Success; }
        marker = NativeDockMarkerSelection.Closest(observed, robot, log, codeName);
        if (marker is null)
        {
            // fidelity: M12-017 (S17, M1-034 standing rule)
            const string skip = "M1-034 M12-017: IDockAction.Init: no observed marker won the distance compare; the original reads address 0 in Marker::GetCodeName (0x0055199A..0x005519A0 -> 0x0087E1D0); the stack skips this dock action (BadMarker 0x03000002) and keeps prior state";
            trace.Add(skip);
            stackLog?.Invoke(skip);
            return ActionResult.BadMarker;
        }
        return ActionResult.Success;
    }

    /// <summary>
    /// <c>IDockAction::SetupTurnAndVerifyAction</c> 0x00551F9C (M12-037): the compound at <c>[+0x98]</c> is replaced by a new <c>CompoundActionSequential</c>; when <c>[+0xC0]</c> is set the verify
    /// action is added: the target's pose in its root frame with the translation <c>(x, y, z + dz)</c>, half extents <c>0.5 * (dx, dy, dz)</c> with
    /// <c>dx, dy, dz = GetDimInParentFrame&lt;X/Y/Z&gt;</c>, and the target's id ignored; then, when <c>[+0xC8]</c> is set, the turn action for <c>ObjectID [+0x7C]</c> with the code
    /// <c>[+0xF7] ? ANY_CODE : [+0x82]</c>, after it.
    /// </summary>
    // fidelity: M12-037
    protected void SetupTurnAndVerifyAction(ObservableObject target)
    {
        var compound = new DockCompound();
        if (VerifyNoObjectAtPoseEnabled)
        {
            var pose = target.Pose;
            double dx = RotatedParentAxis.DimInParentFrame(target, 0), dy = RotatedParentAxis.DimInParentFrame(target, 1), dz = RotatedParentAxis.DimInParentFrame(target, 2);
            var raised = new Pose3d(pose, new Vec3(pose.Translation.X, pose.Translation.Y, pose.Translation.Z + dz));
            compound.Add(new VisuallyVerifyNoObjectAtPose(raised, new Vec3(0.5 * dx, 0.5 * dy, 0.5 * dz), new[] { target.ObjectId }));
        }
        if (TurnTowardsObjectEnabled)
            compound.Add(new TurnTowardsObject(ObjectId, Field0xF7 ? DockTurnCode.Any : new DockTurnCode(Field0x82)));
        TurnAndVerify = compound;
    }

    /// <summary>
    /// <c>IDockAction::Init</c> 0x005514FC..0x00551C8A in the engine's order (M12-017; research Q6.1-Q6.15, verified in 20260929-R-VIS-verify-M12-gap2.md and
    /// 20260929-R-VIS-verify-M12-gap3.md Q10), then <c>IDockAction::CheckIfDone</c> 0x005521AC's dock:
    /// <list type="number">
    /// <item>(1) remove the reaction locks - NOT MODELLED (M8);</item>
    /// <item>(2) look the object up: missing is 0x03000004 ("IDockAction.NullDockObject");</item>
    /// <item>(3) <c>IsValidLightCube</c> - NOT MODELLED (feeds the cube light, M10);</item>
    /// <item>(4) only if <c>[+0xB9]</c> (<see cref="CheckPreActionPose"/>): <c>GetPreActionPoses</c> with flag A set (M12-031), a non-zero result returned;</item>
    /// <item>(5) <c>SelectDockAction</c>, a non-zero result returned;</item>
    /// <item>(6) subscribe to tags 0xC5 and 0xDA and the external interface - the bodies are unread (M12-034); <see cref="DockingSystem.RegisterActionHandlers"/> scopes the delivery to this action;</item>
    /// <item>(7) <c>[+0x82]</c>/<c>[+0x84]</c> := 3 (<see cref="Field0x82"/>, <see cref="Field0x84"/>);</item>
    /// <item>(8) the marker: with <c>[+0xB9]</c> the closest pose's marker, without it <see cref="ChooseObservedMarker"/>; both join at 0x00551844: a null marker is 0x03000002
    ///   (NullDockMarker), otherwise <c>[+0x82]</c> is the marker's code and <c>[+0x84]</c> is 3;</item>
    /// <item>(9) <see cref="SetupTurnAndVerifyAction"/> builds the compound (M12-037);</item>
    /// <item>(10) <c>DisableReactionsWithLock</c>, (11) the cube light, (12) <c>RemoveSquint(250)</c> when <c>[+0xF4]</c> - NOT MODELLED;</item>
    /// <item>(13) <c>InitInternal</c>, a non-zero result returned;</item>
    /// <item>(14) the compound's <c>Update</c> (0x00551C16..0x00551C1A): here it runs to completion; only {0, RUNNING} continue (to <c>DisableReactionsWithLock('dockActions')</c>, not modelled), any other result is returned.</item>
    /// </list>
    /// </summary>
    // fidelity: M12-017, M12-031, M12-037
    private double _actionStartSec;

    public async Task<ActionResult> RunAsync(CancellationToken cancel)
    {
        ResetVerification();
        try
        {
        _actionStartSec = M.ClockSec();
        // FLIP-DOCK-COMPOUND-GAPS-1 (2026-11-25), callers of this adapter searched (new PickupObjectAction/PlaceRelObjectAction/RollObjectAction/PopAWheelieAction/AlignWithObjectAction,
        // .RunAsync method groups): no bridge command and no freeplay-selectable behaviour reaches it. The bridge's pickup/roll/stack/flip/wheelie/mount-charger commands (Motion.cs
        // QueueAi*Async) and the native freeplay behaviours run the native IDock runners (NativePickupObjectRunner, NativeRollObjectRunner, NativePlaceRelRunner, NativePopAWheelieRunner,
        // NativeDriveToMountChargerRunner.AlignRunner). The remaining reachers are: MountChargerBehavior ("DockingTestSimple", excluded in SCOPE.md E; the shipped OBB names it only in
        // devBehaviors/dockingTestSimple.json, no chooser) via MountChargerAction -> AlignWithObjectAction; PlaceRelObjectHelper via ManipulationBehavior.DelegatePlacement, which has no
        // caller; PlaceRelObjectAction.FromWireMessage (no caller, see there); and the Cozmo.Conformance ManipTool --mount harness. The unbuilt steps therefore stay a visible MISSING here.
        _trace.Add("MISSING: legacy async IDockAction adapter does not model the native tick's reaction locks, interacting light or squint removal; supported robot commands use the native runners (0x00551528..0x00551C5E); reached only from the excluded DockingTestSimple adapter and test/harness callers");
        // (2)
        var target = M.World.GetLocatedObjectById(ObjectId);
        if (target is null) { _trace.Add("IDockAction.NullDockObject: Dock object is null"); return ActionResult.BadObject; }
        using var robot = M.CopyPreActionRobotPose();
        if (robot is null) return ActionResult.Abort;
        // (4) GetPreActionPoses(flag A = [+0xB9], tolerance [+0x88], distanceFromMarker [+0xBC] = 0, no approach angle). The default of [+0xBC] is not itemised
        // (the drive-then-dock compound sets it from its own distance, research Q7.7); 0 is the value every path this stack builds passes (M12-001 E7).
        PreActionPoseOutput? pre = null;
        if (CheckPreActionPose)
        {
            // fidelity: M12-020
            pre = DockPreActionPoses.Get(new PreActionPoseInput(target, PreActionType, FlagA: true, PreActionAngleToleranceRad, 0.0, UseApproachAngle: false, 0.0),
                                         robot.Value, M.Docking.Carrying.CarriedObjectId, () => M.GetObstacles(robot.Value), _trace);
            if (pre.Result != ActionResult.Success) return pre.Result;
        }
        // (5)
        var selection = SelectDockActionResult(target, out var action);
        if (selection != ActionResult.Success) { _trace.Add("IDockAction.Init.DockActionSelectionFailure"); return selection; }
        SelectedDockAction = action;
        // (6) 0x005516EA / 0x00551750: the action's own 0xC5 and 0xDA handlers, registered here and gone with the action (M12-034).
        // fidelity: M12-017
        using var handlerRegistration = M.Docking.RegisterActionHandlers(this, action);
        Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M12-017/M12-034 legacy async dock adapter: deleted target is checked on task resumption; native IDock updates check it on every action tick at 0x005521BE. The legacy adapter also has separate cleanup from 0x0055745C..0x00557582.");
        // (7)
        Field0x82 = 3; Field0x84 = 3;
        KnownMarker? marker = null;
        if (!UsesLegacyTurnAndVerify)
        {
            // (8), both [+0xB9] branches
            if (pre is not null)
            {
                marker = pre.Poses[pre.ClosestIndex].Marker;
                _trace.Add($"Robot is within ({pre.OffsetX:F1},{pre.OffsetY:F1}) of the nearest pre-action pose, proceeding with docking.");
                _trace.Add("IDockAction.Init.BeginDockingFromPreActionPose");
            }
            else
            {
                var chosen = ChooseObservedMarker(target, robot.Value, out marker, _trace,
                    (l, c, k, t) => M.Robot.Engine.EmitSourceLog(l, c, k, t), M.World.MarkerCodeNameInput, M.Robot.Engine.EmitStackLog);
                if (chosen != ActionResult.Success) return chosen;
            }
            // the join at 0x00551844
            if (marker is null) { _trace.Add("IDockAction.Init.NullDockMarker"); return ActionResult.BadMarker; }
            Field0x82 = (short)marker.Code;
            Field0x84 = 3;
            // (9)
            SetupTurnAndVerifyAction(target);
        }
        else if (pre is not null) _trace.Add("IDockAction.Init.BeginDockingFromPreActionPose");
        // (13)
        var init = InitInternal();
        if (init != ActionResult.Success) { _trace.Add($"InitInternal -> {init}"); return init; }
        if (UsesLegacyTurnAndVerify)
        {
            // the legacy place callers keep the pre-batch stand-in (see UsesLegacyTurnAndVerify): turn (result ignored as before), the marker facing the robot, and the placement-clear check, no wait
            _trace.Add("SetupTurnAndVerifyAction: legacy PlaceRelObjectAction keeps the pre-batch stand-in (M12-028)");
            await M.TurnTowardsObjectAsync(ObjectId, Math.PI, cancel);
            using var robotNow = M.CopyPreActionRobotPose() ?? new Pose3d(robot.Value);
            marker = MarkerFacing(target, robotNow);
            if (marker is null) { _trace.Add("IDockAction.CheckIfDone.NoMarkerFacingRobot"); return ActionResult.VisualObservationFailed; }
            if (!VerifyNoObjectAtPlacementPose(target, robotNow)) { _trace.Add("IDockAction.CheckIfDone.VisualVerifyFailed: an object is located at the placement pose"); return ActionResult.VisualObservationFailed; }
            _trace.Add("VisuallyVerifyNoObjectAtPose: the placement pose is clear");
        }
        else
        {
            // (14)
            var compound = await TurnAndVerify!.RunAsync(SubActions, _trace, cancel);
            if (compound != ActionResult.Success) return compound;
        }

        if (CheckDeletedTarget() != ActionResult.Running) return CheckDeletedTarget();

        // IDockAction::CheckIfDone 0x005521AC: DockWithObject is called first (0x005522AE). The docking squint (0x00552394; AddDockSquint below installs it) is added on the
        // first tick on which the robot reports IS_PICKING_OR_PLACING (byte [[+0xCC]+4], +0x94 the previous value; DockingSystem.OnMessage) and only while
        // ShouldApplyDockingSquint 0x005524AC holds: [[[robot+0x264]+0x30]+0x14] (the severe-need id) != 1.
        _trace.Add($"IDockAction.DockWithObjectHelper.BeginDocking: Docking with marker {marker.Code} using action {action}.");
        var (ox, oy, oa) = PlacementOffset;
        var result = await M.Docking.DockAsync(target, marker, action, Profile, ox, oy, oa,
                                               unlockLiftTrack: DockFlag95, method: DockingMethod, flag8: DockFlag8, cancel: cancel,
                                               onPickingOrPlacingRise: () => { if (ShouldApplyDockingSquint()) DockSquintAdded = AddDockSquint(); });
        if (CheckDeletedTarget() != ActionResult.Running) return CheckDeletedTarget();
        if (result is null) return cancel.IsCancellationRequested ? ActionResult.CancelledWhileRunning : ActionResult.Timeout;
        Result = result;
        _trace.Add($"dock result {result}");
        var verified = await VerifyAsync(M.World.GetObjectById(ObjectId), result,cancel);
        _trace.Add($"Verify -> {verified}");
        // fidelity: M12-007
        // A Verify that returns RUNNING (0x01000000, 0x00554056) is called again on the next update (PickupObjectAction::Verify 0x00553BE0 keeps its
        // first-call stamp at +0x10C across the calls). CHOICE (not in the inventory): an "update" here is the next RobotState message with a new timestamp,
        // which is the clock Verify reads ([robot+0x2C]); the engine's 30.0 s IAction timeout (below) and the cancel token end the wait.
        // The IAction timeout slot (vtable+0x2C, 0x0052B0C3 = 30.0f, IAction::UpdateInternal 0x00540D1C: start at the first Update, fail 0x03000018 "IAction.Update.TimedOut")
        // bounds the whole action; here the clock (ManipulationSystem.ClockSec) is taken at RunAsync entry and applied while Verify keeps returning RUNNING.
        while (verified == ActionResult.Running)
        {
            if (M.ClockSec() >= _actionStartSec + 30.0) { _trace.Add("IAction.Update.TimedOut: the action timed out after 30.0 seconds."); return ActionResult.Timeout; }
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("IDockAction::CheckIfDone re-entry while Verify returns RUNNING: the engine calls it on every action update; this stack waits for the next RobotState message with a new timestamp (not itemised)");
            if (!await NextRobotStateAsync(cancel)) return ActionResult.CancelledWhileRunning;
            if (CheckDeletedTarget() != ActionResult.Running) return CheckDeletedTarget();
            verified = await VerifyAsync(M.World.GetObjectById(ObjectId), result,cancel);
            _trace.Add($"Verify -> {verified}");
        }
        return verified;
        }
        finally
        {
            RetireVerification();
            // fidelity: M12-040
            // IDockAction::~IDockAction 0x00557474..0x0055748C: every IDockAction-family end resets the dock target (AbortDocking first iff picking-or-placing).
            M.Docking.ResetDockTargetAtActionEnd();
        }
    }

    /// <summary>Completes (true) when the robot reports a state with a timestamp different from the latest one now; false when cancelled.</summary>
    private async Task<bool> NextRobotStateAsync(CancellationToken cancel)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        uint? before = M.Robot.State.Latest?.Timestamp;
        void OnMessage(RobotMessage m) { if (m is RobotState st && st.Timestamp != before) tcs.TrySetResult(); }
        M.Robot.MessageInternal += OnMessage;
        try
        {
            using var reg = cancel.Register(() => tcs.TrySetCanceled());
            await tcs.Task;
            return true;
        }
        catch (OperationCanceledException) { return false; }
        finally { M.Robot.MessageInternal -= OnMessage; }
    }

    /// <summary>
    /// <c>IDockAction::CheckIfDone</c>'s docking squint (0x00552394, M12-017 C-E5):
    /// <c>AddSquint(robot+0xC0, "DockSquint", 1.05, 0.35, -10.0)</c> adds a persistent face layer named
    /// "DockSquint". <c>FaceLayerManager::GenerateSquint</c> 0x0058D738 ignores its float arguments and
    /// clips <c>EyeScaleY = 0.35</c>, <c>EyeScaleX = 1.05</c> and <c>UpperLidAngle = -10.0</c> on both eyes,
    /// with a reset keyframe at 250 ms. The engine stores the returned bool at <c>IDockAction+0xF4</c>.
    /// </summary>
    /// <summary>
    /// <c>ShouldApplyDockingSquint</c> 0x005524AC: <c>[[[robot+0x264]+0x30]+0x14] != 1</c>, the SevereNeedsComponent's severe NeedId (3, none, from its constructor 0x00572A0E;
    /// this stack has no component with the engine's writers, as in StrategyExpressNeedsTransition). 3 != 1, so the gate passes; the gap is reported once.
    /// </summary>
    // fidelity: M12-017
    internal bool ShouldApplyDockingSquint()
    {
        if (M.AiExpressedNeedValue is { } expressed) return (expressed() is { } need ? (int)need : 3) != 1;
        Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("ShouldApplyDockingSquint 0x005524AC [[[robot+0x264]+0x30]+0x14]: this stack has no SevereNeedsComponent with the engine's writers; the value is its constructed 3 (none), so the squint gate passes");
        return true;
    }

    // fidelity: M12-017
    private bool AddDockSquint() => AddDockSquintLayer() != 0;

    internal byte AddDockSquintLayer()
    {
        var face = new ProceduralFacePose();
        foreach (var eye in new[] { face.Left, face.Right })
        {
            eye[EyeParam.EyeScaleY] = 0.35f;
            eye[EyeParam.EyeScaleX] = 1.05f;
            eye[EyeParam.UpperLidAngle] = -10.0f;
        }
        var track = new StreamTrack<FaceFrame>();
        track.AddKeyFrameToBack(new FaceFrame(0, face));
        track.AddKeyFrameToBack(new FaceFrame(250, new ProceduralFacePose()));
        return M.Robot.Animations.Scheduler.Layers.Face.AddPersistentLayer("DockSquint", track);
    }
}

/// <summary>
/// <c>PickupObjectAction</c> (0x00553648): <c>SelectDockAction</c> compares the object's height with 33.85
/// (0x42076666): a block resting on the ground (its centre at 22 mm) is a <c>PickupLow</c>, one on top of
/// another (66 mm) a <c>PickupHigh</c>; already carrying → "Already carrying object. Can't pickup object."
/// <c>Verify</c> (0x00553BE0): the robot must think it is carrying the object ("Expecting robot to think
/// it's carrying an object at this point"), and seeing the object still in its original pose means the
/// pick-up failed ("Object pick-up FAILED! (Still seeing object in same place.)"); otherwise "Object
/// pick-up SUCCEEDED!".
///
/// Two timed checks sit alongside those, both of which end with
/// <c>CarryingComponent::SetCarriedObjectAsUnattached(true)</c>. <c>Verify</c> stamps the time of its
/// first call at +0x10C and then:
///
/// <list type="bullet">
/// <item>if the object still reports itself moving, and more than +0x118 = <b>500 ms</b> have passed
///   since that stamp, the pick-up failed: "PickupObjectAction.Verify.ObjectStillMoving" (0x00553C98);</item>
/// <item>otherwise the stamp must not be later than the object's motion-state timestamp plus a timeout
///   picked by the dock action at +0x80: +0x11C =
///   <b>500 ms</b> for a low dock, +0x120 = <b>2000 ms</b> for a high one (0x00553D0A).</item>
/// </list>
///
/// The constructor sets all four numbers at 0x005536CC onwards.
/// </summary>
public sealed class PickupObjectAction : DockActionBase, IDisposable
{
    // fidelity: M12-007
    public const double HighDockHeightMm = 33.85;

    /// <summary>+0x118: how long the object may still be moving after the verify starts.</summary>
    public const uint StillMovingAllowanceMs = 500;
    /// <summary>+0x11C: the timeout added to the motion-state timestamp for a low dock.</summary>
    public const uint LowDockObservationTimeoutMs = 500;
    /// <summary>+0x120: the timeout added to the motion-state timestamp for a high dock.</summary>
    public const uint HighDockObservationTimeoutMs = 2000;

    private Pose3d? _savedPose;
    private uint _verifyStartedAt,_loadDeadline;
    private bool _turnDone;
    internal EngineRobot? ScopedOwner { get; set; }
    internal Func<bool>? ScopedActionCurrent { get; set; }
    private bool ScopedCurrent => (ScopedOwner is null || !ScopedOwner.Lifetime.Destroying && ReferenceEquals(M.Robot.Engine.Robot,ScopedOwner)) && (ScopedActionCurrent?.Invoke() ?? true);
    internal Pose3d? SavedVerificationPose=>_savedPose;
    internal ActionResult SelectNative(ObservableObject target,out DockAction action)=>SelectDockActionResult(target,out action);
    internal uint VerifyStartedAt=>_verifyStartedAt;
    internal uint LoadDeadline=>_loadDeadline;
    public PickupObjectAction(ManipulationSystem m,uint objectId):base(m,objectId) { }
    protected override PreActionType PreActionType=>PreActionType.Docking;
    protected override DockingMethod DockingMethod=>DockingMethod.Method2;
    protected override bool DockFlag8=>true;
    protected override void ResetVerification()
    {_verifyStartedAt=0;_loadDeadline=0;_turnDone=false;_savedPose?.Dispose();_savedPose=null;}
    protected override void RetireVerification(){_savedPose?.Dispose();_savedPose=null;}
    public void Dispose()=>RetireVerification();
    protected override DockAction? SelectDockAction(ObservableObject target)=>
        SelectDockActionResult(target,out var action)==ActionResult.Success?action:null;
    protected override ActionResult SelectDockActionResult(ObservableObject target,out DockAction action)
    {
        using var mutation=M.World.EnterPoseMutation();
        action=DockAction.PickupLow;
        var robot=ScopedOwner??M.Robot.Engine.Robot;
        if(!ScopedCurrent)return ActionResult.CancelledWhileRunning;
        if(robot?.CarryingOwner is not {} carrying)
        {Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("Pickup Select00553A1C actual Robot/carry owner unavailable");return ActionResult.Running;}
        if((carrying.CarriedObjectId??uint.MaxValue)!=uint.MaxValue)return (ActionResult)0x03000017;
        var main=robot.GetCheckedMainPose();
        Pose3d parentValue=null!;
        if(!main.TryGetParent(ref parentValue))return ActionResult.BadObject;
        using(parentValue)
        {
            _savedPose?.Dispose();_savedPose=new Pose3d();
            if(!Pose3d.GetWithRespectTo(target.NativePose,parentValue,_savedPose))return ActionResult.BadObject;
        }
        float height=(float)_savedPose.Translation.Z-(float)main.Translation.Z;
        if(height>BitConverter.UInt32BitsToSingle(0x42076666))action=DockAction.PickupHigh;
        return ActionResult.Success;
    }
    internal ActionResult VerifyPrefix(ObservableObject? target,DockResult result)
    {
        if(!ScopedCurrent)return ActionResult.CancelledWhileRunning;
        var owner=ScopedOwner??M.Robot.Engine.Robot;
        if(owner?.StoredState is not {} state)
        {Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("Pickup Verify00553BF8 requires actual synchronized Robot.StoredState.Timestamp; no public history/result/manual clock fallback");return ActionResult.Running;}
        uint now=state.Timestamp;if(_verifyStartedAt==0)_verifyStartedAt=now;
        if(!result.Succeeded)return ActionResult.Success; //00553C06/0A bypasses the entire C1/C2/moving/recent prefix.
        if(LiftLoadState==0)
        {
            if(_loadDeadline==0)_loadDeadline=unchecked(now+500);
            if(now>_loadDeadline)_trace.Add("PickupObjectAction.Verify.WaitingForLiftLoad: deadline expired; still running");
            return ActionResult.Running;
        }
        if(LiftLoadState==2&&target is null)return ActionResult.BadObject;
        if(LiftLoadState==2 && target is {ActiveId:>=0})
        {
            if(target.GetNativeMotionState(out uint motionTimestamp))
            {
                if(now>unchecked(_verifyStartedAt+StillMovingAllowanceMs))
                {_trace.Add("PickupObjectAction.Verify.ObjectStillMoving");if(ScopedOwner is null)M.Docking.ReleaseCarriedObject(forget:true);else M.Docking.ReleaseCarriedObject(ScopedOwner,true,()=>ScopedCurrent);return ScopedCurrent?ActionResult.PickupObjectStillMoving:ActionResult.CancelledWhileRunning;}
                return ActionResult.Running;
            }
            uint timeout=SelectedDockAction==DockAction.PickupLow?LowDockObservationTimeoutMs:HighDockObservationTimeoutMs;
            if(_verifyStartedAt>unchecked(motionTimestamp+timeout))
            {if(ScopedOwner is null)M.Docking.ReleaseCarriedObject(forget:true);else M.Docking.ReleaseCarriedObject(ScopedOwner,true,()=>ScopedCurrent);return ScopedCurrent?ActionResult.PickupObjectNotSeenRecently:ActionResult.CancelledWhileRunning;}
        }
        return ActionResult.Success;
    }
    protected override ActionResult Verify(ObservableObject? target,DockResult result)
    {
        var prefix=VerifyPrefix(target,result);if(prefix!=ActionResult.Success)return prefix;
        if(!_turnDone)return ActionResult.Running;
        return VerifyCarrying();
    }
    protected override async Task<ActionResult> VerifyAsync(ObservableObject? target,DockResult result,CancellationToken cancel)
    {
        if(cancel.IsCancellationRequested)return ActionResult.CancelledWhileRunning;
        var prefix=VerifyPrefix(target,result);if(prefix!=ActionResult.Success)return prefix;
        if(!_turnDone)
        {
            if(_savedPose is null)return ActionResult.BadObject;
            var turn=new TurnTowardsPoseAction(M.Vision,_savedPose,0);
            uint init=turn.Init();
            if(init==0)await turn.ExecuteAsync(cancel); // terminal child result is deliberately ignored while the parent remains active.
            if(cancel.IsCancellationRequested)return ActionResult.CancelledWhileRunning;
            _turnDone=true;
        }
        if(cancel.IsCancellationRequested)return ActionResult.CancelledWhileRunning;
        return VerifyCarrying();
    }
    internal ActionResult VerifyCarrying()
    {
        using var mutation=M.World.EnterPoseMutation();
        if(!ScopedCurrent)return ActionResult.CancelledWhileRunning;
        uint raw=(ScopedOwner?.CarryingOwner??M.Docking.Carrying).CarriedObjectId??uint.MaxValue;
        if(raw==uint.MaxValue){_trace.Add("PickupObjectAction.Verify.ExpectedCarryingObject");return ActionResult.PickupRetry;}
        var carried=M.World.GetLocatedObjectByIdHelper(raw);
        if(carried is null)return ActionResult.BadObject;
        if(!CubeGeometry.IsCube(carried.Type)&&!carried.C2Pickable(ScopedOwner))
        {Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("Pickup Verify passive virtual30/34/38 tolerances/ambiguities unavailable; no empty ambiguity fallback");return ActionResult.Running;}
        var main=(ScopedOwner??M.Robot.Engine.Robot!).GetCheckedMainPose();Pose3d parent=null!;
        if(!main.TryGetParent(ref parent))return ActionResult.BadObject;
        using(parent)_savedPose!.SetParent(parent); //00553EB2..EC8, AFTER the stored-pose turn and carried lookup.
        var size=carried.CustomDefinition is {ValidGrip:true} grip?grip.Size:CubeGeometry.SizeOf(carried.Type);
        float T(double dim){float scaled=(float)dim*BitConverter.UInt32BitsToSingle(0x3F4CCCCD);return scaled*.5f;}
        var tolerance=new Vec3(T(size.X),T(size.Y),T(size.Z));
        var filter=new BlockWorldFilter();filter.AllowedTypes.Add(carried.Type);
        ObservableObject? matched=null;
        foreach(var candidate in M.World.FindLocatedMatchingObjects(filter))
            if(candidate.NativePose.IsSameAs(_savedPose!,tolerance,BitConverter.UInt32BitsToSingle(0x3F490FDB),out _)){matched=candidate;break;}
        if(matched is null){_trace.Add("PickupObjectAction.Verify.Success: Object pick-up SUCCEEDED!");return ActionResult.Success;}
        if(matched.ObjectId!=raw)
        {
            M.World.CopyWithNewPose(carried,matched.NativePose,matched);
            if(!ScopedCurrent)return ActionResult.CancelledWhileRunning;
            var delete=new BlockWorldFilter();delete.AllowedIds.Add(matched.ObjectId);M.World.DeleteLocatedObjects(delete);
        }
        if(!ScopedCurrent)return ActionResult.CancelledWhileRunning;
        if(ScopedOwner is null)M.Docking.UnsetCarryingObjects(false);
        else if(!M.Docking.UnsetCarryingObjects(ScopedOwner,false,()=>ScopedCurrent))return ActionResult.CancelledWhileRunning;
        return ActionResult.PickupRetry;
    }

}

/// <summary>
/// <c>PlaceRelObjectAction</c> (0x00554BE0): place the carried object relative to a target object (on top of it
/// for a stack: <c>PlaceHigh</c>; beside it: <c>PlaceLow</c>). "Not carrying object" aborts. Success
/// when the robot reports <c>BlockPlaced</c> and the carried object is no longer carried.
///
/// M12-025. The constructor stores <c>A</c> (+0x108) and <c>B</c> (+0x10C), the third argument at +0xA8 (with +0xF0 = 0x208, or 0x209
/// when it is set), the ctor bool at +0x110 (a set bool skips the offset transform), and <c>+0xFC = -1</c>, <c>+0x100 = 0</c>,
/// <c>+0xC0 = 0</c>; the <c>IDockAction</c> type is 0x15. When either <c>|A|</c> or <c>|B|</c> is at least 9.99999975e-06 (0x3727C5AC) it clears
/// <c>+0xB9</c> (here <see cref="DockActionBase.CheckPreActionPose"/>) and logs
/// "PlaceRelObjectAction.Constructor.WillNotCheckPreDockPoses" (0x00554C86..0x00554CDE; the verifier corrected the extractor's inverted
/// condition). <c>InitInternal</c> 0x00554DCC, <c>TransformPlacementOffsetsRelativeObject</c> 0x00554E40 and the wire routes follow.
/// </summary>
public sealed class PlaceRelObjectAction : DockActionBase
{
    /// <summary>9.99999975e-06, the float 0x3727C5AC (0x00554D80).</summary>
    public static readonly double TinyOffset = BitConverter.UInt32BitsToSingle(0x3727C5AC);
    /// <summary>-16.000009, the float 0xC1800005 (0x00555110).</summary>
    public static readonly double MinAdjustedA = BitConverter.UInt32BitsToSingle(0xC1800005);
    /// <summary>The transform's alignment tolerance, 0x3E860A92 = 0.2617994 (15 degrees; 0x005550F0).</summary>
    public static readonly double AlignmentToleranceRad = BitConverter.UInt32BitsToSingle(0x3E860A92);
    /// <summary>The "z-rotated point above the object centre" height argument the transform passes: 0.5 (0x00554E8C).</summary>
    public const double TransformPointAboveCentre = 0.5;

    private double _angle;
    private (double X, double Y)? _initialised;

    /// <summary>
    /// The engine-shaped constructor: <c>PlaceRelObjectAction(robot, id, bool +0xA8, float A, float B, bool IDockAction ctor bool, bool +0x110)</c>.
    /// </summary>
    // fidelity: M12-025
    public PlaceRelObjectAction(ManipulationSystem m, uint targetObjectId, bool flagAt0xA8, double a, double b,
                                bool dockActionFlagAt0x95, bool skipOffsetTransform) : base(m, targetObjectId)
    {
        OffsetA = a; OffsetB = b;
        FlagAt0xA8 = flagAt0xA8; Field0xF0 = flagAt0xA8 ? 0x209 : 0x208;
        DockActionFlagAt0x95 = dockActionFlagAt0x95;
        SkipOffsetTransform = skipOffsetTransform;
        ApplyOffsetRuleOfTheConstructor();
    }

    /// <summary>
    /// The LEGACY constructor, for the callers whose engine arguments are not in the inventory (M12-028: the producers of the pyramid and stack behaviours'
    /// <c>PlaceRelObjectParameters</c> are unread). What is settled: <paramref name="onTop"/> false stands for the engine's +0xA8 set (DockAction 3, place low) and true for
    /// +0xA8 clear, in which case <c>SelectDockAction</c> 0x00555434 (M12-017) picks DockAction 2 only when <c>CanStackOnTopOfObject</c> holds and is otherwise 0x03000004
    /// (the callers' result changes from the earlier code, which never asked). A=B=0 as the engine's constructor is given them, so +0xB9 is left set (the pre-action check stays on),
    /// +0xBB stays 0 (<see cref="DockingMethod.Default"/>), the transform is skipped (+0x110 = 1, as on the wire path) and +0x95 is false.
    /// <para>CHOICE, visible here and in M12-025 / M12-028: <see cref="Offsets"/> set on a legacy action are NOT the engine's A and B. They are kept apart
    /// (they never reach A, B, +0xB9, +0xBB or the transform, because no record maps a behaviour's Y offset to B with the transform skipped) and are sent unchanged as the
    /// docking error signal's placement offsets (x, y, angle), which is what these callers always did.</para>
    /// </summary>
    public PlaceRelObjectAction(ManipulationSystem m, uint targetObjectId, bool onTop = true)
        : this(m, targetObjectId, flagAt0xA8: !onTop, a: 0, b: 0, dockActionFlagAt0x95: false, skipOffsetTransform: true) { _legacy = true; }

    private readonly bool _legacy;
    private (double X, double Y, double Angle)? _legacyOffsets;

    /// <summary>True when <c>+0xA8</c> is clear: the engine tries to stack on top (M12-017 SelectDockAction).</summary>
    public bool OnTop => !FlagAt0xA8;
    /// <summary><c>+0x108</c>: A, replaced by A' when the offset transform runs.</summary>
    public double OffsetA { get; private set; }
    /// <summary><c>+0x10C</c>: B, replaced by B' when the offset transform runs.</summary>
    public double OffsetB { get; private set; }
    /// <summary><c>+0xA8</c>, the third constructor argument.</summary>
    public bool FlagAt0xA8 { get; }
    /// <summary><c>+0xF0</c>: 0x208, or 0x209 when <see cref="FlagAt0xA8"/> is set.</summary>
    public int Field0xF0 { get; }
    /// <summary>The <c>IDockAction</c> constructor's bool, held at <c>IDockAction+0x95</c>; it is <c>DockWithObject</c> byte 5 (M12-005).</summary>
    public bool DockActionFlagAt0x95 { get; }
    /// <summary><c>+0x110</c>: when set, <c>InitInternal</c> skips <c>TransformPlacementOffsetsRelativeObject</c>.</summary>
    public bool SkipOffsetTransform { get; }
    /// <summary><c>+0xFC</c>: -1 from the constructor.</summary>
    public int Field0xFC { get; } = -1;
    /// <summary><c>+0x100</c>: 0 from the constructor.</summary>
    public int Field0x100 { get; }
    /// <summary><c>+0xC0</c>: 0 from the constructor.</summary>
    public int Field0xC0 { get; }
    // +0xF7 (set to 1 by the non-pre-dock wire route, 0x0052A750) is DockActionBase.Field0xF7.
    /// <summary>
    /// <c>+0xBB</c>, which is <c>DockWithObject</c> byte 7 (M12-005): 0 from the constructor; <c>SelectDockAction</c> stores 0 on its stack-on-top branch
    /// (0x005554D0); <c>InitInternal</c> then stores 3 iff <c>|B'| &gt;= 9.99999975e-06</c> (0x00554E12), so the final value is 3 or 0 and the
    /// order is fixed by <c>Init</c> (M12-017): <c>SelectDockAction</c> (step 5) before <c>InitInternal</c> (step 13).
    /// </summary>
    public int Field0xBB { get; private set; }
    /// <summary>The <c>ObservableObject</c> queries the transform needs (M12-033); the default is the engine's.</summary>
    public ObjectPoseQueries Queries { get; set; } = ObjectPoseQueries.Engine;

    /// <summary><c>DockWithObject</c> byte 7 is <c>[this+0xBB]</c>.</summary>
    protected override DockingMethod DockingMethod => (DockingMethod)Field0xBB;
    /// <summary><c>DockWithObject</c> byte 5 is <c>[this+0x95]</c>.</summary>
    protected override bool DockFlag95 => DockActionFlagAt0x95;

    /// <summary>
    /// The placement offsets relative to the target (x along the approach, y sideways, angle), the engine's <c>placementOffsetX/Y_mm</c>: (A, B, angle) before <c>InitInternal</c>; on an
    /// engine-shaped action setting them stands for passing A and B to the constructor. On a LEGACY action (<see cref="PlaceRelObjectAction(ManipulationSystem, uint, bool)"/>) they are
    /// the raw error-signal offsets and touch nothing else (see that constructor).
    /// </summary>
    public (double X, double Y, double Angle) Offsets
    {
        get => _legacy ? _legacyOffsets ?? (0, 0, 0) : (OffsetA, OffsetB, _angle);
        set
        {
            if (_legacy) { _legacyOffsets = value; return; }
            OffsetA = value.X; OffsetB = value.Y; _angle = value.Angle; ApplyOffsetRuleOfTheConstructor();
        }
    }

    // fidelity: M12-025
    private void ApplyOffsetRuleOfTheConstructor()
    {
        if (!(Math.Abs((float)OffsetA) < (float)TinyOffset) || !(Math.Abs((float)OffsetB) < (float)TinyOffset))
        {
            CheckPreActionPose = false;                    // +0xB9 = 0 (0x00554CC8..0x00554CDE)
            M.Robot.Engine.EmitSourceLog(EngineLogLevel.Info, "Actions", "PlaceRelObjectAction.Constructor.WillNotCheckPreDockPoses", "Pre-dock pose is at an offset, so preDock pose check won't run");
            _trace.Add("PlaceRelObjectAction.Constructor.WillNotCheckPreDockPoses");
        }
    }

    /// <summary>
    /// The wire <c>PlaceRelObject</c> message (M12-025). <c>usePreDockPose</c> false builds
    /// <c>PlaceRelObjectAction(robot, id, true, A = [msg+0x30], B = 0.0, [msg+0x3A], true)</c> then stores 1 at +0xF7 and 0 at +0xB9
    /// (0x0052A72E..0x0052A754). <c>usePreDockPose</c> true builds <c>DriveToPlaceRelObjectAction(robot, id, true, A, 0.0, useApproachAngle,
    /// angle, useManualSpeed, Radians(0), false, true)</c> (0x0052A6C2..0x0052A700), a drive-then-dock compound this stack does not have.
    /// NO PRODUCTION CALLER: nothing in this stack decodes the app's <c>PlaceRelObject</c> message (the C# behaviours build the action directly), so this factory is
    /// reached only from tests.
    /// <para>FLIP-DOCK-COMPOUND-GAPS-1 (2026-11-25): the <c>DriveToPlaceRelObjectAction</c> constructor (PLT 0x004A9430, body 0x0055C7D0) has exactly one call in the engine, 0x0052A700 in this
    /// message factory (BL/BLX scan of .text for 0x004A9430 and 0x0055C7D0). The stack's place-relative paths (StackBlocks / BuildPyramidBase through <c>NativePlaceRelObjectHelper</c> ->
    /// <c>NativePlaceRelRunner</c>, the bridge's <c>stack</c> command through <c>QueueAiStackOnCubeAsync</c>) never build it, and the bridge has no place-relative message. So the compound is
    /// unreachable in this system and is not built; the <c>usePreDockPose</c> branch throws rather than guess it.</para>
    /// </summary>
    // fidelity: M12-025
    public static PlaceRelObjectAction FromWireMessage(ManipulationSystem m, uint objectId, bool usePreDockPose,
                                                       double placementOffsetXmm, bool useManualSpeed)
    {
        if (usePreDockPose)
            throw new NotSupportedException("not reachable: DriveToPlaceRelObjectAction (0x0055C7D0; inner PlaceRelObjectAction built at 0x0055C862) is constructed only by the app's PlaceRelObject message (0x0052A700), which this stack does not decode; it is not built.");
        var act = new PlaceRelObjectAction(m, objectId, flagAt0xA8: true, a: placementOffsetXmm, b: 0.0,
                                           dockActionFlagAt0x95: useManualSpeed, skipOffsetTransform: true);
        act.Field0xF7 = true;
        act.CheckPreActionPose = false;                    // 0x0052A754 strb 0,[obj+0xB9]
        return act;
    }

    /// <summary>
    /// <c>InitInternal</c> 0x00554DCC: with <c>+0x110 == 0</c> it calls <see cref="TransformPlacementOffsetsRelativeObject"/> (0x00554DDC); then
    /// <c>+0x9C = A'</c> (0 if A' &lt; -16.000009), <c>+0xA0 = B'</c>, and <c>+0xBB = 3</c> when <c>|B'| &gt;= 9.99999975e-06</c>: the test reads the
    /// POST-transform <c>+0x10C</c> (0x00554DE0) and is <c>movpl</c> (0x00554E10/0x00554E12), so a NaN B' also sets it. The result is the transform's (0 when
    /// skipped); the stores are not conditional on it. <c>IDockAction::Init</c> calls this as its last setup step (M12-017 step 13).
    /// </summary>
    // fidelity: M12-025
    protected override ActionResult InitInternal()
    {
        var result = ActionResult.Success;
        if (!SkipOffsetTransform) result = TransformPlacementOffsetsRelativeObject();
        _initialised = (OffsetA < MinAdjustedA ? 0.0 : OffsetA, OffsetB);
        if (!(Math.Abs(OffsetB) < TinyOffset)) Field0xBB = 3;
        return result;
    }

    /// <summary>
    /// <c>TransformPlacementOffsetsRelativeObject</c> 0x00554E40: the object's z-rotated point above its centre (0.5) with respect to the robot gives
    /// psi = its angle around Z; within 15 degrees (0.2617994) of 0: (A', B') = (-A, B); of +pi/2: (B, A); of -pi/2: (-B, -A); of +-pi: (A, -B); none:
    /// 0x04000001. The compares are raw STRICT compares against 0x3E860A92 (0x00554EC8..0x00554ED8, 0x00554F0A..0x00554F12, 0x00554F38..0x00554F40), not
    /// <c>Radians::IsNear</c>, and a NaN psi is near none. A' &lt; -16.000009 is an error, 0x03000000. A missing object is 0x03000004. Otherwise the pair is
    /// stored into +0x108/+0x10C and 0 is returned.
    /// </summary>
    // fidelity: M12-025
    internal ActionResult TransformPlacementOffsetsRelativeObject()
    {
        var obj = M.World.GetLocatedObjectById(ObjectId);
        if (obj is null) return ActionResult.BadObject;
        using var robot = M.CopyPreActionRobotPose();
        if (robot is null) return ActionResult.Abort;
        var centre = Queries.ZRotatedPointAboveObjectCenter(obj, TransformPointAboveCentre);
        double psi = centre.WithRespectTo(robot.Value).AngleAroundZ;
        double halfPi = BitConverter.UInt32BitsToSingle(0x3FC90FDB), pi = BitConverter.UInt32BitsToSingle(0x40490FDB);
        double a = OffsetA, b = OffsetB, a2, b2;
        if (IsWithinAlignmentTolerance(psi)) { a2 = -a; b2 = b; }
        else if (IsWithinAlignmentTolerance(psi - halfPi)) { a2 = b; b2 = a; }
        else if (IsWithinAlignmentTolerance(psi + halfPi)) { a2 = -b; b2 = -a; }
        else if (IsWithinAlignmentTolerance(psi - pi) || IsWithinAlignmentTolerance(psi + pi)) { a2 = a; b2 = -b; }
        else
        {
            _trace.Add("PlaceRelObjectAction.TransformPlacementOffsetsRelativeObject: robot and block are not within alignment threshold");
            return ActionResult.DidNotReachPreActionPose;
        }
        if (a2 < MinAdjustedA) return ActionResult.Abort;
        OffsetA = a2; OffsetB = b2;
        return ActionResult.Success;
    }

    /// <summary>
    /// One of the transform's raw compares: <c>|difference| &lt; 0x3E860A92</c>, STRICT (<c>vcmpe</c> then <c>bpl</c> at 0x00554EC8..0x00554ED8, 0x00554F0A..0x00554F12,
    /// 0x00554F38..0x00554F40); not <c>Radians::IsNear</c>, and a NaN difference is near nothing.
    /// </summary>
    // fidelity: M12-025
    internal static bool IsWithinAlignmentTolerance(double difference) => Math.Abs(difference) < AlignmentToleranceRad;

    /// <summary>Runs <c>InitInternal</c> on its own (a test seam; the dock action's <c>Init</c> calls it as its last setup step).</summary>
    internal ActionResult RunInitInternal() => InitInternal();
    /// <summary>The placement offset the dock uses: <c>+0x9C</c>/<c>+0xA0</c> once <c>InitInternal</c> has run.</summary>
    internal (double X, double Y, double Angle) InitialisedPlacementOffset => PlacementOffset;

    protected override (double X, double Y, double Angle) PlacementOffset =>
        _legacy && _legacyOffsets is { } legacy ? legacy
        : _initialised is { } i ? (i.X, i.Y, _angle) : (OffsetA, OffsetB, _angle);
    protected override PreActionType PreActionType => PreActionType.PlaceRelative;
    /// <summary>The legacy constructor's callers keep the pre-batch turn/marker/placement-clear stand-in (M12-028); an engine-shaped action runs the M12-037 compound.</summary>
    protected override bool UsesLegacyTurnAndVerify => _legacy;
    /// <summary><c>[+0xC0] = 0</c> from the constructor (M12-025), so <c>SetupTurnAndVerifyAction</c> adds only the turn action (M12-037).</summary>
    // fidelity: M12-025, M12-037
    protected override bool VerifyNoObjectAtPoseEnabled => Field0xC0 != 0;

    /// <summary>The nullable form of <see cref="SelectDockActionResult"/>, for the base class's abstract member.</summary>
    protected override DockAction? SelectDockAction(ObservableObject target) =>
        SelectDockActionResult(target, out var action) == ActionResult.Success ? action : null;

    /// <summary>
    /// <c>PlaceRelObjectAction::SelectDockAction</c> 0x00555434..0x005555B5 (M12-017): not carrying is 0x03000011; <c>+0xA8</c> non-zero selects DockAction 3
    /// (<c>PlaceLow</c>; the <c>IDockAction</c> type 0x18 is not modelled); otherwise, if <c>CanStackOnTopOfObject</c> holds, DockAction 2 (<c>PlaceHigh</c>),
    /// <c>+0xBB = 0</c> (0x005554D0) and type 0x19 (not modelled); otherwise a warning and 0x03000004.
    /// </summary>
    // fidelity: M12-017, M12-005
    protected override ActionResult SelectDockActionResult(ObservableObject target, out DockAction action)
    {
        action = default;
        if (!M.Docking.Carrying.IsCarryingObject) { _trace.Add("PlaceRelObjectAction.SelectDockAction.NotCarryingObject"); return ActionResult.NotCarryingObjectAbort; }
        if (FlagAt0xA8) { action = DockAction.PlaceLow; return ActionResult.Success; }
        if (M.Docking.CanStackOnTopOfObject(target)) { action = DockAction.PlaceHigh; Field0xBB = 0; return ActionResult.Success; }
        _trace.Add("PlaceRelObjectAction.SelectDockAction: the target cannot be stacked on");
        return ActionResult.BadObject;
    }

    protected override ActionResult Verify(ObservableObject? target, DockResult result)
    {
        if (!result.Succeeded || result.Status != BlockStatus.BlockPlaced) return ActionResult.Retry;
        return M.Docking.Carrying.IsCarryingObject ? ActionResult.StillCarryingObject : ActionResult.Success;
    }
}

/// <summary>
/// <c>RollObjectAction</c>: <c>RollLow</c> (or <c>DeepRollLow</c> when deep roll is enabled). The behaviour that
/// uses it judges success by the object's up axis changing; here the dock result is returned and the
/// caller compares up axes.
/// </summary>
public sealed class RollObjectAction : DockActionBase
{
    public RollObjectAction(ManipulationSystem m, uint objectId) : base(m, objectId) { }
    public bool DeepRoll { get; set; }
    protected override PreActionType PreActionType => PreActionType.Rolling;
    protected override DockAction? SelectDockAction(ObservableObject target) =>
        M.Docking.Carrying.IsCarryingObject ? null : DeepRoll ? DockAction.DeepRollLow : DockAction.RollLow;
    protected override ActionResult Verify(ObservableObject? target, DockResult result) => result.Succeeded ? ActionResult.Success : ActionResult.Retry;
}

/// <summary>Legacy public async Pop adapter. Configured native execution uses NativePopAWheelieRunner (Select/Verify/typed completion); this facade is not that production lifecycle.</summary>
public sealed class PopAWheelieAction : DockActionBase
{
    public PopAWheelieAction(ManipulationSystem m, uint objectId) : base(m, objectId) { }
    protected override PreActionType PreActionType => PreActionType.Docking;
    protected override DockAction? SelectDockAction(ObservableObject target) => M.Docking.Carrying.IsCarryingObject ? null : DockAction.PopAWheelie;
    protected override ActionResult Verify(ObservableObject? target, DockResult result) => result.Succeeded ? ActionResult.Success : ActionResult.Retry;
}

/// <summary><c>MoveLiftToHeightAction</c>: a lift preset through <c>SetLiftHeight</c>.</summary>
public sealed class MoveLiftToHeightAction
{
    private readonly ManipulationSystem _m;
    public MoveLiftToHeightAction(ManipulationSystem m, float heightMm) { _m = m; HeightMm = heightMm; }
    public float HeightMm { get; }
    public async Task<ActionResult> RunAsync(CancellationToken cancel)
    {
        var o = await _m.Robot.Motion.SetLiftHeightAsync(HeightMm, requireCalibration: false);
        return o.Result == MotionResult.Acknowledged ? ActionResult.Success : ActionResult.Timeout;
    }
}
