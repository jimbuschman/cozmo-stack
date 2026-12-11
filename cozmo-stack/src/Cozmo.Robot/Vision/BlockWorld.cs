using Cozmo.Transport;
using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;

namespace Cozmo.Robot.Vision;

/// <summary>
/// <c>Anki::PoseState</c>: the engine prints "Known" and "Dirty" (<c>EnumToString(PoseState)</c>); Unknown is the
/// engine's Invalid (0). An object is <b>located</b> (<c>GetLocatedObjectByIdHelper</c> returns it) while it is in the
/// world's located map; the engine never stores Invalid on a located object: <c>SetPoseStateHelper</c> 0x0050612C
/// refuses it and <c>MarkObjectUnknown</c> deletes the object instead (M11-007).
/// </summary>
public enum PoseState { Unknown = 0, Known = 1, Dirty = 2 }

/// <summary>
/// The markerless objects the engine can put in the world without having seen a marker: a proximity
/// obstacle, a cliff, and the collision obstacle an unexpected movement leaves behind.
///
/// <c>MarkerlessObject::GetSizeByType</c> 0x005026EC builds one static map on first use - three entries of
/// sixteen bytes, walked at 0x0050276A until the offset reaches 0x30 - and the sizes are the literals it
/// stores: ProxObstacle (10, 10, 50), CliffDetection (20, 40, 50) and CollisionObstacle
/// (20, 54.2, 67.7), in millimetres.
/// </summary>
public static class MarkerlessObject
{
    public static (float X, float Y, float Z)? SizeByType(ObjectType type) => type switch
    {
        ObjectType.ProxObstacle => (10f, 10f, 50f),
        ObjectType.CliffDetection => (20f, 40f, 50f),
        ObjectType.CollisionObstacle => (20f, 54.2f, 67.7f),
        _ => null,
    };

    /// <summary>
    /// <c>MarkerlessObject::GetSameDistanceTolerance</c> 0x00502B06 (vtable+0x30 of MarkerlessObject; census LOCALIZE-CROSS-ORIGIN-1 6a): the size the ctor
    /// stores at +0x58 (0x00502994..0x005029B0, <c>GetSizeByType</c>), each component times 0.5f in f32 (0x00502B08 vmov.f32 s0,#0.5; 0x00502B26 vmul.f32).
    /// </summary>
    // fidelity: M11-043
    internal static Vec3? SameDistanceTolerance(ObjectType type)
    {
        if (SizeByType(type) is not { } size) return null;
        float half = 0.5f;
        return new Vec3((float)(size.X * half), (float)(size.Y * half), (float)(size.Z * half));
    }
}

/// <summary>
/// Why a marker or object is not visible: the engine's <c>KnownMarker::NotVisibleReason</c>, with its own
/// names and its own values.
///
/// <c>Anki::Vision::NotVisibleReasonToString</c> 0x0087E96C is one indexed load from a table of nine
/// string pointers, so the enum is read rather than guessed: IS_VISIBLE, CAMERA_NOT_CALIBRATED,
/// POSE_PROBLEM, BEHIND_CAMERA, NORMAL_NOT_ALIGNED, TOO_SMALL, OUTSIDE_FOV, OCCLUDED, NOTHING_BEHIND.
/// This stack had seven values in a different order, which mattered as soon as anything compared them -
/// <c>SearchForBlockHelper::ShouldBeAbleToFindTarget</c> tests the reason against 7, Occluded.
/// </summary>
// fidelity: M11-010
public enum NotVisibleReason
{
    IsVisible = 0,
    CameraNotCalibrated = 1,
    PoseProblem = 2,
    BehindCamera = 3,
    NormalNotAligned = 4,
    TooSmall = 5,
    OutsideFieldOfView = 6,
    Occluded = 7,
    NothingBehind = 8,
}

/// <summary>
/// One entry of the engine's <c>Anki::Vision::OccluderList</c>: four corners of an image-space
/// bounding rectangle and its depth. <c>BlockWorld::UpdateObservedMarkers</c> clears the list and
/// adds the lift (0x00624F98–0x00624FA4). Observed markers join it through
/// <c>Camera::AddOccluder(KnownMarker)</c> at 0x006211CC.
/// </summary>
// fidelity: M11-010
public readonly record struct Occluder(Vec2[] Quad, double DepthMm);

/// <summary>
/// <c>Anki::ObjectID</c> as the engine keeps it process-wide (M11-013). <c>ObjectID::UniqueIDCounter</c> is one 4-byte
/// word in .bss at 0x0105DFF0 (zero at load, no initialiser, GOT slot 0x0103FE30); its only readers and writers are
/// <c>ObjectID::Set</c> 0x008412D8 (reads c, stores c + 1, hands out c: the first ID ever assigned is 0) and
/// <c>ResetObjectIDCounter</c> 0x008412C8, which stores 0 and has no caller in the engine. <c>ObservableObject::SetID</c>
/// 0x004EF468 hands a non-unique type the next counter value and a unique type (<c>IsUnique</c>, vtable +0x5C: ActiveCube and
/// Charger) the value stored for its type in a function-static <c>map&lt;ObjectType, ObjectID&gt;</c>, taking the next counter
/// value and storing it when the type has none. Both are static, so they outlive a Robot and its BlockWorld.
/// </summary>
// fidelity: M11-013
internal static class ObjectIdSpace
{
    private static readonly object Gate = new();
    private static uint s_counter;                                                   // Anki::ObjectID::UniqueIDCounter
    private static readonly Dictionary<ObjectType, uint> s_uniqueIds = new();       // SetID's static map<ObjectType, ObjectID>

    /// <summary><c>ObjectID::Set</c> 0x008412D8: the next value of the counter.</summary>
    internal static uint Set() { lock (Gate) return s_counter++; }

    /// <summary><c>Anki::ResetObjectIDCounter</c> 0x008412C8: the engine has no caller for it; the tests use it.</summary>
    internal static void ResetObjectIDCounter() { lock (Gate) s_counter = 0; }

    /// <summary><c>ObservableObject::SetID</c> 0x004EF468 for an object of <paramref name="type"/>.</summary>
    internal static uint SetIdFor(ObjectType type, bool isUnique)
    {
        lock (Gate)
        {
            if (!isUnique) return s_counter++;
            if (s_uniqueIds.TryGetValue(type, out var id)) return id;
            id = s_counter++;
            s_uniqueIds[type] = id;
            return id;
        }
    }

    /// <summary>The ID the unique-type map holds for a type, or <see cref="ObservableObject.UnassignedId"/> before its first <c>SetID</c>.</summary>
    internal static uint UniqueIdOrUnassigned(ObjectType type)
    {
        lock (Gate) return s_uniqueIds.TryGetValue(type, out var id) ? id : ObservableObject.UnassignedId;
    }

    /// <summary>Test seam: the engine's process starts with a zero counter and an empty map; this puts both back.</summary>
    internal static void ResetForTests()
    {
        lock (Gate) { s_counter = 0; s_uniqueIds.Clear(); }
        BlockWorld.ResetUnconnectedWarningsForTests();
    }

    /// <summary>Test seam: a fixture that needs a known ID for a unique type stores it in the map the way a first <c>SetID</c> would have.</summary>
    internal static void SeedUniqueIdForTests(ObjectType type, uint id)
    {
        lock (Gate) s_uniqueIds[type] = id;
    }
}

/// <summary>
/// One <c>ObjectPoseConfirmer</c> map entry (<c>PoseConfirmation</c>, keyed by ObjectID): the pose it is measured against
/// (+0x18), the pending instance it holds until it is confirmed, the sighting count (+0x24), the miss count (+0x28), the time
/// the pose was last updated (+0x2C, <c>GetLastPoseUpdatedTime</c> 0x0050781E) and the time of the last visual match (+0x30).
/// </summary>
// fidelity: M11-007
internal sealed class PoseConfirmation
{
    // fidelity: M12-027, M11-007 — embedded Pose3d at node+18 is assigned in place, never a borrowed object wrapper.
    private readonly Pose3d _pose = new("");
    public Pose3d Pose { get => _pose; set => _pose.AssignInputValue(value); }
    public ObservableObject? Stored;
    public int Count;
    public int Misses;
    public uint LastPoseUpdatedTime;
    public uint LastVisuallyMatchedTime;
}

/// <summary>The engine's <c>BlockWorldFilter</c> origin mode, the byte at filter+0x6D (M11-004).</summary>
public enum OriginMode : byte
{
    /// <summary>0: only the robot's current world origin.</summary>
    InRobotFrame = 0,
    /// <summary>1: everything except the robot's current world origin.</summary>
    NotInRobotFrame = 1,
    /// <summary>2: every origin.</summary>
    InAnyFrame = 2,
    /// <summary>Any other value: the origin must be absent from ignoreOrigins and, when allowedOrigins is not empty, present in it.</summary>
    Custom = 3,
}

/// <summary>
/// <c>BlockWorldFilter</c> as <c>FindLocatedObjectHelper</c> 0x0061EB78 copies and reads it: ignoreIDs +0, allowedIDs +0xC,
/// ignoreTypes +0x18, allowedTypes +0x24, ignoreFamilies +0x30, allowedFamilies +0x3C, ignoreOrigins +0x48, allowedOrigins +0x54,
/// the predicate list +0x60, <c>onlyLatest</c> byte +0x6C and <c>originMode</c> byte +0x6D. An empty allowed set passes everything.
/// </summary>
// fidelity: M11-004
public sealed class BlockWorldFilter
{
    public HashSet<uint> IgnoreIds { get; } = new();
    public HashSet<uint> AllowedIds { get; } = new();
    public HashSet<ObjectType> IgnoreTypes { get; } = new();
    public HashSet<ObjectType> AllowedTypes { get; } = new();
    public HashSet<ObjectFamily> IgnoreFamilies { get; } = new();
    public HashSet<ObjectFamily> AllowedFamilies { get; } = new();
    public HashSet<uint> IgnoreOrigins { get; } = new();
    public HashSet<uint> AllowedOrigins { get; } = new();
    public List<Func<ObservableObject, bool>> Predicates { get; } = new();
    /// <summary>filter+0x6C: only objects observed in the current frame (<c>obj[+0x1C] == BlockWorld[+0x90]</c>).</summary>
    public bool OnlyConsiderLatestUpdate { get; set; }
    /// <summary>filter+0x6D.</summary>
    public OriginMode OriginMode { get; set; } = OriginMode.InRobotFrame;

    /// <summary>The copy constructor <c>0x005C6A88</c> makes before the walk.</summary>
    public BlockWorldFilter Clone()
    {
        var f = new BlockWorldFilter { OnlyConsiderLatestUpdate = OnlyConsiderLatestUpdate, OriginMode = OriginMode };
        f.IgnoreIds.UnionWith(IgnoreIds); f.AllowedIds.UnionWith(AllowedIds);
        f.IgnoreTypes.UnionWith(IgnoreTypes); f.AllowedTypes.UnionWith(AllowedTypes);
        f.IgnoreFamilies.UnionWith(IgnoreFamilies); f.AllowedFamilies.UnionWith(AllowedFamilies);
        f.IgnoreOrigins.UnionWith(IgnoreOrigins); f.AllowedOrigins.UnionWith(AllowedOrigins);
        f.Predicates.AddRange(Predicates);
        return f;
    }
}

/// <summary>
/// The engine's <c>Cozmo::ObservableObject</c> for a light cube or the charger: identity, markers, pose and pose state, and the
/// visibility test the behaviours ask.
/// </summary>
public sealed partial class ObservableObject
{
    /// <summary>ObjectID -1: what <c>Vision::ObservableObject</c>'s constructor stores at +0x18 (0x0087660E), so a fresh instance has no ID until <see cref="SetID"/> or a match's ID is copied.</summary>
    public const uint UnassignedId = uint.MaxValue;

    public ObservableObject(uint objectId, ObjectType type, IReadOnlyList<KnownMarker> markers)
    {
        ObjectId = objectId; Type = type;
        if(type==ObjectType.Charger_Basic)
        {
            // fidelity: M13-009, M12-001 - AddMarker result retained at Charger+0xFC (0x004E9C38..3C).
            var definition=ChargerGeometry.Markers[0];
            var markerPose=new Pose3d(definition.PoseOnObject.Quaternion,definition.PoseOnObject.Translation,parent:_pose);
            ChargerMarker=new KnownMarker(definition.Code,definition.Face,markerPose,definition.SizeMm){HeightMm=definition.HeightMm};
            Markers=new[]{ChargerMarker};
        }
        else Markers = markers.Select(m =>
        {
            var pose=HasEmbeddedBlockMarkerPose?new Pose3d(m.PoseOnObject):m.PoseOnObject;
            if(HasEmbeddedBlockMarkerPose)pose.SetParent(_pose);
            return m with{LastObservedTimestamp=null,PoseOnObject=pose};
        }).ToArray();
        foreach (var marker in Markers)
        {
            short code = unchecked((short)marker.Code);
            if (!MarkerCodeIndex.TryGetValue(code, out var entries)) MarkerCodeIndex.Add(code, entries = new());
            entries.Add(marker);
        }
        Family = FamilyOf(type);
    }

    /// <summary>A fresh instance, as <c>ActiveCube::Clone</c> 0x004E3954 builds one (<c>new ActiveCube(type)</c>): ObjectID -1, ActiveID -1, FactoryID 0.</summary>
    public ObservableObject(ObjectType type, IReadOnlyList<KnownMarker> markers) : this(UnassignedId, type, markers) { }

    internal static ObjectFamily FamilyOf(ObjectType type) =>
        CubeGeometry.IsCube(type) ? ObjectFamily.LightCube
        : type == ObjectType.Charger_Basic ? ObjectFamily.Charger
        : CustomObjectDefinition.IsCustomType(type) ? ObjectFamily.CustomObject
        : MarkerlessObject.SizeByType(type) is not null ? ObjectFamily.MarkerlessObject
        : ObjectFamily.Unknown;

    /// <summary>The ObjectID (obj+0x18). <see cref="UnassignedId"/> until assigned.</summary>
    public uint ObjectId { get; internal set; }
    //0087E276..27C: only NEW canonical native construction calls this, never query/repair.
    internal void InitializeNativeMarkerTimes(){foreach(var marker in Markers)marker.LastObservedTimestamp=0;}
    internal ObservableObject CloneNative(){var copy=Clone();copy.InitializeNativeMarkerTimes();return copy;}
    public ObjectType Type { get; }
    public ObjectFamily Family { get; }
    public IReadOnlyList<KnownMarker> Markers { get; }
    internal KnownMarker? ChargerMarker {get;} // exact owned AddMarker identity; never reselected during generation
    /// <summary>obj+0x40: the radio slot of the connected cube this object was matched with, -1 by default (ActiveCube ctor 0x004E0C4C, Charger ctor 0x004E9CD4).</summary>
    public int ActiveId { get; internal set; } = -1;
    /// <summary>obj+0x44: the cube's factory ID, 0 by default (0x004E0C58).</summary>
    public uint FactoryId { get; internal set; }
    /// <summary>The pose origin this object's pose is expressed in (the located map's first key). LOCAL: this stack has one origin.</summary>
    public uint OriginId { get; internal set; }
    // fidelity: M4-037 — optional concrete pose tree for names; flattened poses retain their root origin ID.
    internal PoseTreeNameNode? PoseNameNode;
    /// <summary>obj+0x10 <c>fromDistance</c>, stored by <c>SetPose</c>; -1 when set without one.</summary>
    public double FromDistance { get; internal set; } = -1.0;
    /// <summary>OV10 F2: vtable +0x0C is 1 for ActiveCube and Charger; localization eligibility is a separate slot.</summary>
    // fidelity: M11-013
    public bool IsActive => CubeGeometry.IsCube(Type) || Type == ObjectType.Charger_Basic;
    // fidelity: M4-041 — ActiveObject ctor 0x004E0C6E..0x004E0CAC: four zero color/period states per identity.
    internal LedPattern[] ActiveLedState = new LedPattern[4];
    /// <summary>vtable +0x5C, <c>IsUnique</c>: 1 for ActiveCube (0x004E3882) and Charger (0x004E3883), 0 in the base (0x004E02AE).</summary>
    public bool IsUnique => ObservableMapSlot5C == 1;
    /// <summary>Pose in the robot's world origin; meaningful while <see cref="PoseState"/> is not Unknown.</summary>
    private Pose3d _pose=Pose3d.Identity;
    private bool HasEmbeddedBlockMarkerPose => CubeGeometry.IsCube(Type) || Type == ObjectType.Block_LIGHTCUBE_GHOST || CustomObjectDefinition.IsCustomType(Type);
    private Pose3d? _publicPose;
    private string? _publicPoseSourceName;
    internal Pose3d NativePose=>_pose;
    internal BlockWorld? PoseWorld; // host serialization owner; not a recovered native object field
    // fidelity: M12-008 -- stack machinery (no engine field): true exactly while the native node's parent is not a root (the lift, or
    // another object's node). Recomputed after every in-place write of the node (Pose setter below, which SetContactObservationPose and
    // SetCarryingObservationPose also reach) and set by the lift attaches (Docking.SetObjectAsAttachedToLift). The engine re-parents a
    // carried object to the world origin only at AddRobotRelativeObservation 0x00506B82..0x00506BAA (place: callers 0x005338A0,
    // 0x00553CAA/0x00553D2A, 0x005C84CE) and at UpdatePoseInInstance's write helper 0x00505F38/0x00505F56 (sighting, before UnSetCarryObject
    // 0x00505FBC); UnSetCarryingObjects alone keeps the lift parent, so the flag (and the public world view) stays set then.
    internal bool NativeCarryingTree;
    // The public value must survive a later SetPose. NativePose alone exposes the embedded shared node.
    public Pose3d Pose
    {
        get
        {
            if(NativeCarryingTree){using var flat=_pose.GetWithRespectToRoot();return Pose3d.FromFlatRotation(flat.Quaternion,flat.Translation);}
            if(Type!=ObjectType.Charger_Basic && !HasEmbeddedBlockMarkerPose)return _pose;
            // Preserve the API's stable value between writes without lending out the native mutable node.
            // Stack machinery, no engine counterpart (POSE-SNAPSHOT-FLAG-CACHE-1): the C# legacy frame flag is part of the cache key too.
            var snapshot=_publicPose;
            if(snapshot?.Node is null || !snapshot.Transform.Equals(_pose.Transform) ||
               !ReferenceEquals(snapshot.Node.Parent,_pose.Node!.Parent) || _publicPoseSourceName!=_pose.Name ||
               snapshot.HasLegacyFrameInput!=_pose.HasLegacyFrameInput)
            {snapshot=new Pose3d(_pose);_publicPose=snapshot;_publicPoseSourceName=_pose.Name;}
            return snapshot;
        }
        internal set
        {
            using var mutation=PoseWorld?.EnterPoseMutation();
            if(Type==ObjectType.Charger_Basic || HasEmbeddedBlockMarkerPose)
            {
                // 0x004EF598..0x004EF5A2 assigns into the object's embedded pose; marker children retain that node.
                if(_pose.Node is null)_pose=new Pose3d(value); // host fixture may have released its initial wrapper
                else _pose.AssignInputValue(value);
                // fidelity: M12-008 -- the in-place write carries the argument's parent (0x004EF598..0x004EF5A2); a placed (0x00506B9A..0x00506BAA)
                // cube is root-parented again (0x00506B9A..0x00506BAA), so the world-frame view ends with it. A sighted cube (0x00505F38/0x00505F56) takes the
                // observed pose's parent; that the engine's observed pose is root-parented is open (census Q1, 0x00625544), so the flag simply follows the parent.
                NativeCarryingTree=_pose.Node?.Parent is { Parent: not null };
            }
            else _pose=value;
            foreach(var marker in Markers)if(Type==ObjectType.Charger_Basic || HasEmbeddedBlockMarkerPose)marker.PoseOnObject.SetParent(_pose);
        }
    }
    public PoseState PoseState { get; internal set; } = PoseState.Unknown;
    public bool IsLocated => PoseState != PoseState.Unknown;
    /// <summary>Robot timestamp of the frame that last observed the object (obj+0x1C).</summary>
    public uint LastObservedTimestamp { get; internal set; }

    /// <summary>
    /// Whether the cube is reporting itself in motion: true between an <c>ObjectMoved</c> and the
    /// <c>ObjectStoppedMoving</c> that ends it. The engine asks the object this through a virtual on
    /// <c>ObservableObject</c> - <c>PickupObjectAction::Verify</c> 0x00553C8E calls it - so it lives on
    /// the object here too rather than in a tracker beside it.
    /// </summary>
    public bool IsMoving { get; internal set; }
    // fidelity: M4-009, M12-007
    // ActiveObject+8: ctor4E0C84/86 defines stamp0/false. Clone constructs fresh; pose copies never write these fields.
    internal uint NativeMotionChangedAt {get;private set;}
    internal bool GetNativeMotionState(out uint timestamp){timestamp=NativeMotionChangedAt;return IsMoving;}
    internal void SetNativeMotionState(bool moving,uint timestamp)
    {
        //534140..15C/53494E..96A: each canonical object changes only on its own state transition.
        if(IsMoving==moving)return;
        IsMoving=moving;NativeMotionChangedAt=timestamp;
    }
    public int TimesObserved { get; internal set; }

    /// <summary>The <c>ObjectPoseConfirmer</c> entry for this object's ID, or null while it has none. <see cref="BlockWorld"/> links and unlinks it.</summary>
    internal PoseConfirmation? Confirmation { get; set; }

    /// <summary>
    /// M11-007 / C3.4: the <c>ObjectPoseConfirmer</c> sighting count (entry+0x24). A new entry starts at 1
    /// (<c>PoseConfirmation</c> ctor 0x5062E0 stores 1 at +0xc); a matching second sighting increments it
    /// (<c>AddVisualObservation</c> 0x506A04..0x506A26); a mismatching sighting resets it to 1
    /// (0x506A46..0x506A4E); <c>MarkObjectUnobserved</c> zeroes it (0x00506FE0). <see cref="IsPoseConfirmed"/> is <c>count &gt; 1</c>
    /// (<c>IsReferencePoseConfirmed</c> 0x506340).
    /// </summary>
    // fidelity: M11-007
    public int PoseConfirmationCount
    {
        get => Confirmation?.Count ?? 0;
        internal set => (Confirmation ??= new PoseConfirmation()).Count = value;
    }
    /// <summary>The pose the confirmation count is measured against (the entry's stored pose, entry+0x18).</summary>
    public Pose3d ReferencePose
    {
        get => Confirmation?.Pose ?? Pose3d.Identity;
        internal set => (Confirmation ??= new PoseConfirmation()).Pose = value;
    }
    /// <summary><c>IsReferencePoseConfirmed</c> 0x506340: <c>count &gt; 1</c>.</summary>
    public bool IsPoseConfirmed => PoseConfirmationCount > 1;
    /// <summary>The confirmer's miss count (entry+0x28): consecutive <c>MarkObjectUnobserved</c> calls since the last visual match.</summary>
    public int UnobservedCount
    {
        get => Confirmation?.Misses ?? 0;
        internal set => (Confirmation ??= new PoseConfirmation()).Misses = value;
    }
    /// <summary>The marker codes seen in the last observation.</summary>
    public IReadOnlyList<MarkerType> LastObservedMarkers { get; internal set; } = Array.Empty<MarkerType>();
    /// <summary>Bounding box of the last observation in the image, for <c>RobotObservedObject.img_rect</c>.</summary>
    public (double X, double Y, double Width, double Height)? LastImageRect { get; internal set; }
    public double LastReprojectionRmsPx { get; internal set; }

    /// <summary><c>ObservableObject::SetID()</c> 0x004EF468 (vtable +0x24): a non-unique type takes the next counter value, a unique type the one stored for its type.</summary>
    // fidelity: M11-013
    public void SetID() => ObjectId = ObjectIdSpace.SetIdFor(Type, IsUnique);

    /// <summary>
    /// <c>ObservableObject::SetPose(pose, fromDistance, poseState)</c> (vtable +0x28, body 0x004EF580/0x004EF590): stores the pose, the
    /// distance and the state byte at +0x24 (0x004EF5A8). <c>InitPose(pose, state)</c> 0x004EF562 is this with fromDistance -1.0.
    /// </summary>
    internal void SetPose(Pose3d pose, double fromDistance, PoseState state)
    {
        using var mutation=PoseWorld?.EnterPoseMutation(); // cache clear and embedded write are one native-thread unit
        ClearPreActionPosesForSetPose();
        SetPoseAfterCacheClear(pose, fromDistance, state);
    }

    private void SetPoseAfterCacheClear(Pose3d pose, double fromDistance, PoseState state)
    {
        Pose = pose; PoseState = state;
        if (fromDistance >= 0) FromDistance = fromDistance;
        PoseNameNode ??= new PoseTreeNameNode("Object");
        PoseNameNode.Name = "Object_" + unchecked((int)ObjectId).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // fidelity: M12-001, M12-045, M13-040 — 0x004E01E4..0x004E0226, before the base pose write.
    // Cubes and chargers are the supported ActionableObject implementations. Equal values still clear.
    private void ClearPreActionPosesForSetPose()
    {
        if (CubeGeometry.IsCube(Type) || Type == ObjectType.Charger_Basic)
            CubePreActionPoses.ClearForSetPose(this);
    }

    // fidelity: M13-040 -- actionable SetPose 0x004E01E4..226, common 0x004EF590..646.
    // Retain the native node and its root parent. The argument is a temporary copy owned by the confirmer.
    internal void SetContactObservationPose(Pose3d pose)
    {
        ClearPreActionPosesForSetPose();
        _pose.AssignInputValue(pose);
        SetPoseAfterCacheClear(_pose, -1.0f, PoseState.Known);
        _pose.Name = "Object_" + unchecked((int)ObjectId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var root = _pose.FindRoot();
        OriginId = root.Id;
    }

    // fidelity: M12-045 -- B4 native in-place pose assignment for carried release.
    internal void SetCarryingObservationPose(Pose3d pose, PoseState state)
    {
        ClearPreActionPosesForSetPose();
        _pose.Assign(pose);
        SetPoseAfterCacheClear(_pose,-1.0,state);
        _pose.Name="Object_"+unchecked((int)ObjectId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(CubeGeometry.IsCube(Type))PoseInitialized=1;
    }

    // fidelity: M11-062 — InitPose 0x004EF562..0x004EF57E: virtual SetPose, then obj+0x50 = 1.
    internal byte PoseInitialized;
    internal void InitPose(Pose3d pose, PoseState state)
    { SetPose(pose,-1,state); PoseInitialized = 1; }

    internal void DisposeC2ChargerGeometry()
    {
        // Only the C2 mount's detached geometry snapshot reaches this method.
        // Retire cached marker-relative poses before their owning marker nodes.
        Manipulation.CubePreActionPoses.ClearForSetPose(this);
        _publicPose?.Dispose(); _publicPose=null;
        foreach(var marker in Markers) marker.PoseOnObject.Dispose();
        _pose.Dispose();
    }

    /// <summary>
    /// OV10 F2 fresh clone contracts: no ID, pose, observation timestamps or active/factory IDs are copied.
    /// Existing type/marker definitions remain the constructor input; full per-type geometry remains separately owned.
    /// </summary>
    // fidelity: M11-013
    public ObservableObject Clone() => CustomDefinition is {} custom?FromCustomDefinition(custom):new(Type, Type == ObjectType.Charger_Basic || CubeGeometry.IsCube(Type)
        ? CubeGeometry.MarkersFor(Type) : Markers); // fresh definitions, never observation timestamps or connection IDs

    /// <summary>
    /// The engine's <c>ObservableObject::GetTopFaceOrientation</c>-style up axis: the object axis nearest world +Z.
    /// </summary>
    public UpAxis UpAxisFromPose()
    {
        var r = Pose.Rotation;
        // world Z expressed in the object frame is the third row of R (R^T * ez)
        var zInObj = new Vec3(r[2, 0], r[2, 1], r[2, 2]);
        double ax = Math.Abs(zInObj.X), ay = Math.Abs(zInObj.Y), az = Math.Abs(zInObj.Z);
        if (az >= ax && az >= ay) return zInObj.Z > 0 ? UpAxis.ZPositive : UpAxis.ZNegative;
        if (ax >= ay) return zInObj.X > 0 ? UpAxis.XPositive : UpAxis.XNegative;
        return zInObj.Y > 0 ? UpAxis.YPositive : UpAxis.YNegative;
    }

    /// <summary>
    /// Whether the object is sitting squarely on one of its faces, within <paramref name="toleranceRad"/>.
    ///
    /// <c>ObservableObject::IsRestingFlat</c> 0x0087751C takes the object's rotation matrix, asks
    /// <c>GetRotatedParentAxis&lt;'Z'&gt;</c> which parent axis its own Z lies closest to and how closely
    /// (the dot product), and returns <c>acos(|dot|) &lt; tolerance</c>. The absolute value is what makes
    /// a cube resting on any of its six faces count: only one balanced on an edge or a corner fails.
    /// </summary>
    public bool IsRestingFlat(double toleranceRad)
    {
        using var flat=NativePose.GetWithRespectToRoot();var r=flat.Rotation;
        float dot=(float)r[2,0];float y=(float)r[2,1],z=(float)r[2,2];
        if(MathF.Abs(y)>MathF.Abs(dot))dot=y;if(MathF.Abs(z)>MathF.Abs(dot))dot=z;
        float angle=MathF.Acos(MathF.Abs(dot)); // EQUIVALENT_IMPLEMENTATION M13-023(e): unshipped acosf, no clamp.
        return new Radians(angle)<new Radians((float)toleranceRad); // 0x0087755C -> R2 operator<, excludes IsNear.
    }


    /// <summary>
    /// <c>ObservableObject::IsVisibleFrom(camera, maxFaceNormalAngle, minMarkerImageSize, xBorderPad,
    /// yBorderPad, bool&amp; hasNothingBehind)</c> 0x00876774: any of the object's markers passes
    /// <c>KnownMarker::IsVisibleFrom</c>, and the out-flag is set whenever a marker comes back
    /// <see cref="NotVisibleReason.NothingBehind"/> - the overload's <c>requireSomethingBehind</c> is
    /// true (<c>movs r4, #1</c> at 0x0087679C).
    /// </summary>
    public bool IsVisibleFrom(CameraModel camera, double maxFaceNormalAngleRad, double minMarkerImageSizePx,
                              double xPad, double yPad, out NotVisibleReason reason, out bool hasNothingBehind)
        => IsVisibleFrom(camera, maxFaceNormalAngleRad, minMarkerImageSizePx, xPad, yPad,
            out reason, out hasNothingBehind, ownedMarkerPoses: false);

    internal bool IsVisibleFrom(CameraModel camera, double maxFaceNormalAngleRad, double minMarkerImageSizePx,
                                double xPad, double yPad, out NotVisibleReason reason, out bool hasNothingBehind,
                                bool ownedMarkerPoses)
    {
        reason = NotVisibleReason.PoseProblem;
        hasNothingBehind = false;
        var worst = NotVisibleReason.PoseProblem;
        foreach (var m in Markers)
        {
            var r = ownedMarkerPoses
                ? OwnedMarkerVisibility(m, camera, (float)maxFaceNormalAngleRad, (float)minMarkerImageSizePx, xPad, yPad, true)
                : MarkerVisibility(m, camera, maxFaceNormalAngleRad, minMarkerImageSizePx, xPad, yPad, requireSomethingBehind: true);
            if (r == NotVisibleReason.NothingBehind) hasNothingBehind = true;
            if (r == NotVisibleReason.IsVisible) { reason = r; return true; }
            if (r > worst) worst = r;
        }
        reason = worst;
        return false;
    }

    /// <summary>
    /// <c>ObservableObject::IsVisibleFrom(camera, maxFaceNormalAngle, minMarkerImageSize,
    /// requireSomethingBehind, xBorderPad, yBorderPad)</c> 0x00876678, where the caller chooses. Only the
    /// out-parameter overload above hard-codes the flag, and only CheckForUnobservedObjects uses that
    /// one; a behaviour asking whether it can see a cube asks this.
    /// </summary>
    public bool IsVisibleFrom(CameraModel camera, double maxFaceNormalAngleRad, double minMarkerImageSizePx,
                              double xPad, double yPad, out NotVisibleReason reason,
                              bool requireSomethingBehind = false)
    {
        reason = NotVisibleReason.PoseProblem;
        var worst = NotVisibleReason.PoseProblem;
        foreach (var m in Markers)
        {
            var r = MarkerVisibility(m, camera, maxFaceNormalAngleRad, minMarkerImageSizePx, xPad, yPad,
                                     requireSomethingBehind);
            if (r == NotVisibleReason.IsVisible) { reason = r; return true; }
            if (r > worst) worst = r;
        }
        reason = worst;
        return false;
    }

    public bool IsVisibleFrom(CameraModel camera, double? maxFaceNormalAngleRad = null, double minMarkerImageSizePx = 10, double pad = 0)
        => IsVisibleFrom(camera, maxFaceNormalAngleRad ?? BlockWorld.VisibilityNormalAngleRad, minMarkerImageSizePx, pad, pad, out _);

    // 0x008767D4 returns the highest failed reason, or 0 for early success and an empty list.
    internal NotVisibleReason IsVisibleFromWithReason(CameraModel? camera, float maximumFaceAngle)
    {
        var reason = NotVisibleReason.IsVisible;
        foreach (var marker in Markers)
        {
            if (camera is null) return NotVisibleReason.CameraNotCalibrated; // 0x0087E4C6.
            var current = OwnedMarkerVisibility(marker, camera, maximumFaceAngle, 0, 0, 0, false);
            if (current == NotVisibleReason.IsVisible) return current;
            if (current > reason) reason = current;
        }
        return reason;
    }

    private static NotVisibleReason OwnedMarkerVisibility(KnownMarker marker, CameraModel camera,
        float maxAngle, float minSize, double xPad, double yPad, bool requireSomethingBehind)
    {
        using var markerInCamera = new Pose3d("");
        return marker.PoseOnObject.TryWithRespectTo(camera.Pose, markerInCamera)
            ? MarkerVisibilityInCamera(marker, camera, markerInCamera, maxAngle, minSize, xPad, yPad, requireSomethingBehind)
            : NotVisibleReason.PoseProblem; // 0x0087E504..0x0087E50A.
    }

    /// <summary>
    /// <c>KnownMarker::IsVisibleFrom</c> 0x0087E4A8 for one marker, in the engine's own order and in binary32: the marker's
    /// pose with respect to the camera; behind the camera when its origin's camera-frame Z (<c>Transform3d+0x28</c>, 0x0087E514)
    /// is not positive (3); the normal <c>(c1-c0).MakeUnitLength() x (c2-c0).MakeUnitLength()</c> of the camera-frame corners
    /// dotted with <c>Z_AXIS_3D</c> (0x0087E550..0x0087E622): a positive dot, or <c>acosf(-dot)</c> above the angle, is 4
    /// (0x0087E646); the two projected diagonals <c>|p3-p0|</c> then <c>|p1-p2|</c> against the minimum size (5,
    /// 0x0087E6F2..0x0087E7B6); <c>IsWithinFieldOfView</c> on p0, p2, p1, p3 (6); <c>IsOccluded</c> on p0, p2, p1, p3 with the
    /// corners' camera-frame Z (7, 0x0087E800..0x0087E836); and finally, when <paramref name="requireSomethingBehind"/> is set
    /// and nothing in the camera's occluder list lies behind the quad, NOTHING_BEHIND (8, at 0x0087E87A), asked about the depth
    /// <c>(((z0+z2)+z1)+z3)*0.25f</c> (0x0087E850..0x0087E864).
    ///
    /// Boundaries still in double: the stack's <see cref="Pose3d"/> (the marker pose in the camera frame is composed in double and rounded to
    /// binary32 per coordinate) and the <see cref="OccluderList"/>, whose bodies (0x00878278, 0x008783C8) are not the engine's. Projection
    /// (<see cref="ProjectPoint"/>) and the field-of-view test (<see cref="IsWithinFieldOfView"/>) are the engine's, in binary32; a corner with z &lt;= 0
    /// projects to NaN, which fails the field-of-view test (reason 6), not reason 3.
    /// </summary>
    // fidelity: M11-008, M11-010
    public NotVisibleReason MarkerVisibility(KnownMarker m, CameraModel camera, double maxFaceNormalAngleRad,
                                             double minMarkerImageSizePx, double xPad, double yPad,
                                             bool requireSomethingBehind = false)
    {
        using var markerWorld = Pose.Compose(m.PoseOnObject);
        using var inverse = camera.Pose.Inverse();
        using var markerInCamera = inverse.Compose(markerWorld);
        return MarkerVisibilityInCamera(m, camera, markerInCamera, (float)maxFaceNormalAngleRad,
            (float)minMarkerImageSizePx, xPad, yPad, requireSomethingBehind);
    }

    private static NotVisibleReason MarkerVisibilityInCamera(KnownMarker m, CameraModel camera, Pose3d markerInCamera,
        float maxAngle, float minSize, double xPad, double yPad, bool requireSomethingBehind)
    {
        // 0x0087E514..0x0087E520: s0 = Transform3d[+0x28] (translation z); vcmpe s0,#0 / bls: not positive -> 3 (NaN continues).
        if ((float)markerInCamera.Translation.Z <= 0f) return NotVisibleReason.BehindCamera;

        var local = m.Corners3d();
        var cx = new float[4]; var cy = new float[4]; var cz = new float[4];
        for (int i = 0; i < 4; i++)
        {
            var c = markerInCamera.Apply(local[i]);
            cx[i] = (float)c.X; cy[i] = (float)c.Y; cz[i] = (float)c.Z;
        }
        // 0x0087E550..0x0087E5A0: b = (c2 - c0).MakeUnitLength(), a = (c1 - c0).MakeUnitLength()
        float bx = cx[2] - cx[0], by = cy[2] - cy[0], bz = cz[2] - cz[0];
        MakeUnitLength(ref bx, ref by, ref bz);
        float ax = cx[1] - cx[0], ay = cy[1] - cy[0], az = cz[1] - cz[0];
        MakeUnitLength(ref ax, ref ay, ref az);
        // 0x0087E5A8..0x0087E5E4: n = a x b, every product rounded to binary32
        float nx = ay * bz - by * az;
        float ny = az * bx - bz * ax;
        float nz = by * ax - ay * bx;
        // 0x0087E5E8..0x0087E61C: dot with Z_AXIS_3D = (0, 0, 1) (0x00842CF4..0x00842D08): (nx*0 + ny*0) + nz*1
        float dot = nx * 0f + ny * 0f;
        dot = dot + nz * 1f;
        if (dot > 0f) return NotVisibleReason.NormalNotAligned;                       // 0x0087E622 bgt -> 4
        // MISSING (libm f32 stand-in): the engine calls bionic acosf (0x0087E634); MathF.Acos is not claimed bit-equal to it.
        float angle = MathF.Acos(-dot);
        if (angle > maxAngle) return NotVisibleReason.NormalNotAligned;               // 0x0087E63C vcmpe s0,s18 / ble

        // Camera::Project3dPoints 0x0085E507: four Project3dPoint calls (0x0085E264), the return value ignored; a corner with z <= 0 is (NaN, NaN)
        var px = new Vec2[4];
        var pf = new float[8];
        for (int i = 0; i < 4; i++)
        {
            ProjectPoint(camera.Calibration, cx[i], cy[i], cz[i], out pf[2 * i], out pf[2 * i + 1]);
            px[i] = new Vec2(pf[2 * i], pf[2 * i + 1]);
        }
        // 0x0087E6F2..0x0087E730: d = p3 - p0; len = sqrtf((dx*dx) + (dy*dy)); 0x0087E74A vcmpe s0,s16 / bmi -> 5
        float dx = pf[6] - pf[0], dy = pf[7] - pf[1];
        float sq = dx * dx; sq = sq + dy * dy;
        if (MathF.Sqrt(sq) < minSize) return NotVisibleReason.TooSmall;
        // 0x0087E754..0x0087E792: d = p1 - p2, the same length test
        dx = pf[2] - pf[4]; dy = pf[3] - pf[5];
        sq = dx * dx; sq = sq + dy * dy;
        if (MathF.Sqrt(sq) < minSize) return NotVisibleReason.TooSmall;

        // 0x0087E7BA..0x0087E7FE: IsWithinFieldOfView(p0), (p2), (p1), (p3) with the u16 pads
        uint xp = PadWord(xPad), yp = PadWord(yPad);
        foreach (int i in new[] { 0, 2, 1, 3 })
            if (!IsWithinFieldOfView(pf[2 * i], pf[2 * i + 1], xp, yp, camera.Calibration.Columns, camera.Calibration.Rows))
                return NotVisibleReason.OutsideFieldOfView;
        // 0x0087E800..0x0087E832: IsOccluded(p0, z0), (p2, z2), (p1, z1), (p3, z3)
        foreach (int i in new[] { 0, 2, 1, 3 })
            if (camera.Occluders.IsOccluded(px[i], cz[i])) return NotVisibleReason.Occluded;

        if (requireSomethingBehind)
        {
            float mean = cz[0] + cz[2] + cz[1] + cz[3];                                // 0x0087E850..0x0087E860: ((z0+z2)+z1)+z3
            mean = mean * 0.25f;                                                       // 0x0087E864
            if (!camera.Occluders.IsAnythingBehind(px, mean)) return NotVisibleReason.NothingBehind;
        }
        return NotVisibleReason.IsVisible;
    }

    /// <summary>
    /// <c>Camera::IsWithinFieldOfView(point, xPad, yPad)</c> 0x0085E13C..0x0085E1C6 (u16 pads, binary32): an INSIDE test with insets. NaN in x (isnanf 0x0085E158) or y
    /// (0x0085E168) is false; otherwise <c>y &gt;= yPad &amp;&amp; x &gt;= xPad</c> (0x0085E180..0x0085E192), <c>x &lt; (cols - xPad)</c> (the u16 at +2, 0x0085E196..0x0085E1AC) and
    /// <c>y &lt; (rows - yPad)</c> (the u16 at +0, 0x0085E1AE..0x0085E1C4). The upper bounds are exclusive and a pad shrinks the area.
    /// </summary>
    // fidelity: M11-010
    internal static bool IsWithinFieldOfView(float x, float y, uint xPad, uint yPad, int columns, int rows)
    {
        if (float.IsNaN(x) || float.IsNaN(y)) return false;
        if (!(y >= (float)yPad && x >= (float)xPad)) return false;
        if (!(x < (float)unchecked((int)((uint)(ushort)columns - xPad)))) return false;
        return y < (float)unchecked((int)((uint)(ushort)rows - yPad));
    }

    // fidelity: M11-037 - VCVT.U32.F32, truncating with saturation (OV10 O3).
    private static uint PadWord(double value) => !(value > 0) ? 0 : value >= 4294967296d ? uint.MaxValue : (uint)value;
    internal static uint SaturatingU32(float value) => !(value > 0) ? 0 : value >= 4294967296f ? uint.MaxValue : (uint)value;

    /// <summary>
    /// <c>Camera::Project3dPoint</c> 0x0085E264..0x0085E418 in binary32: <c>z &lt;= 0</c> (<c>vcmpe s0,#0 / bls</c>; a NaN z goes on) writes (NaN, NaN); otherwise x/z and y/z, then,
    /// when the calibration holds distortion coefficients (the engine's vector, normally 8), the OpenCV radial and tangential terms in the engine's operation order
    /// (0x0085E2AE..0x0085E37C): <c>1 + k0 r2 + k1 r4</c>, plus <c>k4 r6</c> from 5 coefficients, divided (as a multiply by the reciprocal) by <c>1 + k5 r2 + k6 r4 + k7 r6</c> with 8;
    /// <c>xd = (radial x + 2xy k2) + (r2 + 2x^2) k3</c>, <c>yd = (radial y + (r2 + 2y^2) k2) + 2xy k3</c>; then <c>cx + fx xd</c> and <c>y: fy yd + cy</c>. The skew is not used.
    /// A coefficient count of 1 to 3 reads past the engine's vector (undefined): reported MISSING once, the missing ones read as 0.
    /// </summary>
    // fidelity: M11-010
    internal static void ProjectPoint(CameraCalibration cal, float x, float y, float z, out float px, out float py)
    {
        if (z <= 0f) { px = py = float.NaN; return; }
        float xp = x / z, yp = y / z;
        var d = cal.DistortionCoefficients;
        int n = d.Length;
        float xd = xp, yd = yp;
        if (n != 0)
        {
            if (n < 4)
                Behavior.SteppedBehavior.ReportMissing("Camera::Project3dPoint (0x0085E2AE..0x0085E33A) reads distortion coefficients 0..3 whatever the vector's length, i.e. heap past the end of a 1..3 element vector: the engine's value is undefined and not modelled; missing coefficients are read as 0");
            float k0 = n > 0 ? (float)d[0] : 0f, k1 = n > 1 ? (float)d[1] : 0f, k2 = n > 2 ? (float)d[2] : 0f, k3 = n > 3 ? (float)d[3] : 0f;
            float x2 = xp * xp, y2 = yp * yp;
            float twoX = xp + xp, twoXsq = x2 + x2;
            float r2 = y2 + x2;
            float twoYsq = y2 + y2;
            float twoXY = yp * twoX;
            float num = k0 * r2;
            float r4 = r2 * r2;
            twoYsq = twoYsq + r2;
            num = num + 1.0f;
            float t = k1 * r4;
            float rx = r2 + twoXsq;
            num = num + t;
            if (n >= 5)
            {
                float r6 = r2 * r4;
                float t4 = r6 * (float)d[4];
                num = num + t4;
                if (n == 8)
                {
                    float a = r2 * (float)d[5];
                    float b = r4 * (float)d[6];
                    float c = r6 * (float)d[7];
                    a = a + 1.0f;
                    a = a + b;
                    a = a + c;
                    float inv = 1.0f / a;
                    num = num * inv;
                }
            }
            float sx = num * xp;
            float sy = num * yp;
            float tx = twoXY * k2;
            float ty = rx * k3;
            sx = sx + tx;
            sx = sx + ty;
            float ux = twoYsq * k2;
            float uy = twoXY * k3;
            sy = sy + ux;
            sy = sy + uy;
            xd = sx; yd = sy;
        }
        float fxp = (float)cal.FocalLengthX * xd;
        float fyp = (float)cal.FocalLengthY * yd;
        px = (float)cal.CenterX + fxp;
        py = fyp + (float)cal.CenterY;
    }

    /// <summary>
    /// <c>Point&lt;3,float&gt;::MakeUnitLength</c> 0x0050E0C0: <c>s = (x*x + y*y) + z*z</c>; only when <c>s &gt; 0</c> (a NaN or
    /// non-positive sum leaves the point alone), <c>inv = 1.0f / sqrtf(s)</c> and each component is <c>inv * c</c>.
    /// </summary>
    // fidelity: M11-010
    internal static void MakeUnitLength(ref float x, ref float y, ref float z)
    {
        float s = x * x;
        s = s + y * y;
        s = s + z * z;
        if (!(s > 0f)) return;
        float inv = 1.0f / MathF.Sqrt(s);
        x = inv * x; y = inv * y; z = inv * z;
    }

    public override string ToString() => $"object {ObjectId} {Type} {PoseState} at {Pose.Translation} yaw={Pose.AngleAroundZ * 180 / Math.PI:F0}deg";
}

/// <summary>What one frame did to the world model, for logs and tests.</summary>
public sealed record ObjectObservation(ObservableObject Object, uint Timestamp, IReadOnlyList<MarkerType> Markers, Pose3d PreviousPose, PoseState PreviousState, bool IsNew, double RmsPx);

/// <summary>What <c>BlockWorld::UpdateObservedMarkers</c> produced for one frame.</summary>
public sealed record BlockWorldFrameResult(IReadOnlyList<ObjectObservation> Objects, IReadOnlyList<ObservableObject> Forgotten)
{ public uint Status { get; init; } }

/// <summary>One <c>PoseChange</c> list node (BlockWorld+0x68): the object's ID, its OLD pose (+0x10) and its OLD pose state (+0x1C).</summary>
internal readonly record struct PoseChange(uint Id, Pose3d Pose, PoseState State);

/// <summary>
/// The engine's <c>BlockWorld</c> for light cubes and the charger: the located-object map, the connected-object map, the
/// <c>ObjectPoseConfirmer</c> (M11-007) and the per-frame update <c>UpdateObservedMarkers</c> (M11-037).
///
/// A marker observation does not make an object. <c>CreateObjectsFromMarkers</c> builds an instance per cluster with a fresh
/// ObjectID (-1) and PoseState Dirty; <c>AddAndUpdateObjects</c> gives it the ID of the object it matches or a fresh one
/// (<c>SetID</c>, M11-013) and hands it to the confirmer, whose first sighting only records it and whose second matching sighting
/// decides Known or Dirty (<c>UpdatePoseInInstance</c>) and only then puts it in the located map (<c>AddLocatedObject</c>). Two
/// consecutive frames in which an object should have been seen and was not delete it and the objects stacked on it.
///
/// NATIVE rules transcribed: an unconnected observed active object warns with a 10 s cooldown and is kept (H1); unobserved checks
/// are skipped while the robot was moving (the <c>IS_MOVING</c> status bit) or rotating faster than 0.174533 rad/s (head
/// <c>rateY</c> / body <c>rateZ</c> from the ImuDataHistory). Pose clustering across an object's markers uses the engine's own
/// tolerances, 5 mm and 5 degrees.
///
/// Built: <c>PotentialObjectsForLocalizingTo</c> (<c>Insert</c>, <c>UseDiscardedObservation</c>, <c>CouldUseObjectForLocalization</c>), which is what refreshes a
/// confirmed object's pose (M11-044), and <c>LocalizeRobot</c>'s <c>LocalizeToObject</c> with its cross-origin <c>Rejigger</c> branch (M11-044). Not built, each visible where it would run:
/// the collision dirty pass (<c>CheckForCollisionWithRobot</c>'s vtable +0x58, M11-042), the game-side broadcasts (no EngineToGame message types in this stack, M11-038).
/// </summary>
public sealed partial class BlockWorld
{
    /// <summary><c>CheckForUnobservedObjects</c>'s rotation gate: 0.174533 rad/s (10 deg/s).</summary>
    // fidelity: M11-004
    public const double MaxRotationRateRadPerSec = 0.174533;

    /// <summary>
    /// 5 mm. <c>ObservableObjectLibrary::CreateObjectsFromMarkers</c> passes it to
    /// <c>ClusterObjectPoses(poses, object, distThreshold, angleThreshold, clusters)</c> as the third
    /// argument: <c>0x40A00000</c> built at 0x006254F4.
    /// </summary>
    // fidelity: M11-006
    public const double ClusterDistanceMm = 5.0;

    /// <summary>
    /// 5 degrees as the engine's binary32: the angle threshold of the same call, built from <c>0x3DB2B8C3</c> at
    /// 0x00625498 through the <c>Radians</c> constructor at 0x006254E0.
    /// </summary>
    // fidelity: M11-006
    public const uint ClusterAngleBits = 0x3DB2B8C3;
    public static readonly double ClusterAngleRad = BitConverter.Int32BitsToSingle(unchecked((int)ClusterAngleBits));

    /// <summary>
    /// 20 degrees as the engine's binary32: the angle <c>ObjectPoseConfirmer::UpdatePoseInInstance</c> passes to
    /// <c>ObservableObject::ClampPoseToFlat</c> (<c>0x3EB2B8C2</c>, movw/movt at 0x00505F10/0x00505F16) for the docking object.
    /// </summary>
    // fidelity: M11-006
    public const uint FlatClampAngleBits = 0x3EB2B8C2;
    public static readonly double FlatClampAngleRad = BitConverter.Int32BitsToSingle(unchecked((int)FlatClampAngleBits));

    /// <summary>
    /// The angle <c>CreateObjectsFromMarkers</c> clamps an active instance's pose to: <c>Radians(vtable[+0x1C]() * 0x3C8EFA35)</c>, an f32 product
    /// (literal 0x3C8EFA35 at 0x006256FC loaded into s16 at 0x006254A0; vmul.f32 0x00625566; Radians ctor 0x00625570), and <c>vtable[+0x1C]</c>
    /// is 0x004E024E (movs r0,#0; movt r0,#0x40A0 = 5.0f) for ActiveCube and Charger, so the angle is binary32 0x3DB2B8C2; the clamp runs only
    /// when the instance is active (row 1.6, 0x00625578).
    /// </summary>
    // fidelity: M11-013
    // NOT SOURCED as a bit pattern: the decimal 0.0174533 as the C# has always evaluated it (double 0x3F91DF4722D4405F); the record cites no literal address for it here.
    // Now used only by the IsRestingFlat call in this file, which is not part of M11-006.
    private static readonly double DegToRadDecimal = BitConverter.Int64BitsToDouble(0x3F91DF4722D4405FL);
    // fidelity: M11-006, M11-013 — 5.0f (0x004E024E) * 0x3C8EFA35 (0x006256FC) in f32 at 0x00625566, through Radians(float) 0x00625570 = 0x3DB2B8C2.
    private static readonly float CreationDegToRad = BitConverter.UInt32BitsToSingle(0x3C8EFA35);
    private static readonly float CreationClampDegrees = BitConverter.UInt32BitsToSingle(0x40A00000);
    public static readonly double CreationFlatClampAngleRad = new Radians(CreationClampDegrees * CreationDegToRad).Value;

    /// <summary>
    /// M11-004 / C3.3: the object-match translation factor, 0.8 (thunk 0x4E025C, literal 0x3F4CCCCD at
    /// 0x4E028C). The thunk multiplies the object's stored extent (<c>+0x88</c>) by it, so a light cube's
    /// tolerance is <c>(35.2, 35.2, 35.2)</c> mm.
    /// </summary>
    // fidelity: M11-004
    public const double ObjectMatchDistanceFactor = 0.8;

    /// <summary>M11-004 / C3.3: the object-match rotation tolerance, pi/4 (thunk 0x4E0290, 0x3F490FDB).</summary>
    // fidelity: M11-004
    public const double ObjectMatchAngleRad = Math.PI / 4;
    /// <summary>
    /// The visibility angle the world model and the cube-moved strategy use: 45 deg as the engine's binary32 <c>0x3F490FDB</c>
    /// (movw/movt 0x006220E2..0x006220EC in <c>CheckForUnobservedObjects</c>; 0x0060BCF0/0x0060BCFA in the cube-moved strategy).
    /// </summary>
    // fidelity: M11-008
    public const uint VisibilityNormalAngleBits = 0x3F490FDB;
    public static readonly double VisibilityNormalAngleRad = BitConverter.Int32BitsToSingle(unchecked((int)VisibilityNormalAngleBits));

    /// <summary>
    /// <c>ObservableObject::GetMaxLocalizationDistance_mm</c> 0x004EF460: 250.0 (<c>0x437A0000</c>). <c>UpdatePoseInInstance</c> compares
    /// the observation distance with it plus 1e-5 (literal 0x3727C5AC at 0x00506024) in float32.
    /// </summary>
    // fidelity: M11-007
    public const double MaxLocalizationDistanceMm = 250.0;

    /// <summary>15.0: the tolerance <c>UpdatePoseOfStackedObjects</c> 0x00621908, <c>MarkObjectDirty</c> 0x0050765A and <c>MarkObjectUnknown</c> 0x00507258 pass to <c>FindObjectOnTopOrUnderneathHelper</c>.</summary>
    // fidelity: M11-037
    public const double StackToleranceMm = 15.0;

    /// <summary>
    /// The miss count at which <c>MarkObjectUnobserved</c> forgets an object: it acts when the count it read was already at least 1
    /// (<c>cmp r3, #1 / blt</c> at 0x00506FDE), i.e. on the second consecutive miss (M11-007).
    /// </summary>
    // fidelity: M11-007
    public int UnobservedMissesToUnknown { get; set; } = 2;

    /// <summary>
    /// 40 pixels: what <c>BlockWorld::CheckForUnobservedObjects</c> 0x006220F0 passes as the minimum
    /// projected marker size (0x42200000), alongside a face-normal angle of 0.785398.
    /// </summary>
    // fidelity: M11-008
    public double MinVisibleMarkerSizePx { get; set; } = 40;
    /// <summary>Markers whose pose solve leaves more than this reprojection error are ignored (LOCAL, 3 px).</summary>
    public double MaxReprojectionRmsPx { get; set; } = 3.0;

    /// <summary>
    /// The pose origin the robot is in (<c>[[Robot+0x294]+0x10]</c>, the id origin mode 0 compares with). LOCAL: this stack keeps every
    /// pose in the robot's one world origin (<see cref="Pose3d"/>), so objects are created in this origin and only
    /// <see cref="UpdateObjectOrigins"/> ever moves an object out of it.
    /// </summary>
    // fidelity: M11-004
    private uint _currentOriginId=1;
    public uint CurrentOriginId
    {
        get=>_currentOriginId;
        set { using var frameMutation=EnterPoseMutation();lock(_gate)_currentOriginId=value; }
    }
    // fidelity: M4-037
    internal SourceLogSink? SourceLog;
    // M11-013: Marker::GetCodeName 0x0087E1D0 -> GetNameForCode 0x0087E0D4.
    private Func<short,string?>? _markerCodeNameForTest;
    internal Func<short,string?>? MarkerCodeNameInput
    {
        get => _markerCodeNameForTest ?? GetMarkerCodeName;
        set => _markerCodeNameForTest = value;
    }
    private string GetMarkerCodeName(short code) => MarkerLibrary.GetCodeName(code, PublicSafeSourceSink);
    internal string RootName(ObservableObject obj) => obj.PoseNameNode?.FindRoot(SourceLog).Name ?? PoseOriginNames.NameOf(obj.OriginId);


    // fidelity: M13-032, M13-031
    internal Action<Cozmo.Robot.Manipulation.WhiteboardClearQuad>? MapClearQuad;
    internal SourceMapComponent Maps { get; private set; } = new();
    internal void ConstructMapComponent()
    {
        Maps.Dispose();
        Maps = new SourceMapComponent();
        BindMapInputs();
        // fidelity: M11-075 — 0x006807EA writes the Viz-render flag (DrawMap 0x0067EA5A is bx lr).
        // The shipped app sends no frequency input (G2E145); the constructor's -1 interval gates the stream.
    }
    // 0x0067ED98 / 0x0067EFCE: borrow the existing live robot-pose and camera-time owners.
    // Robot::GetPose returns the main pose even when its diagnostic verifies fail.
    private void BindMapInputs()
    {
        Maps.OriginPose=GetNativeOrigin; // UpdateMapOrigins uses the existing origin-list owner, not public-pose subtraction.
        Maps.RobotPose=()=>CurrentRobotPose?.Invoke();
        // 0x0067EFCE/0x0067F0A6/0x0067F32C -> Robot::GetLastImageTimeStamp (VC+0xE8).
        Maps.ImageTimestamp=()=>LastImageTimestamp is {} clock ? clock() : MissingMapImageTimestamp();
    }
    private static uint? MissingMapImageTimestamp()
    {
        Behavior.SteppedBehavior.ReportMissing("M11-074 Robot::GetLastImageTimeStamp 0x00516EC0: BlockWorld camera-time owner is unbound");
        return null;
    }
    internal Func<uint>? RobotTimestamp;
    internal Func<uint, PoseTreeNameNode?>? OriginNode;
    internal Func<bool>? RobotPoseTreeIsUnbuilt;
    internal uint RobotId = 1;
    internal Action<NativeObservedObject>? NativeObjectObserved;
    internal uint? SelectedObjectId;
    internal Func<uint?>? CarriedPrimaryId;
    internal Action<bool>? UnsetCarryingObjects;
    internal Func<uint>? LocalizeRobotResultForTest;
    internal Action<uint, PoseState>? SetObjectPoseChanged;
    internal Cozmo.Robot.Manipulation.NativeConfigurationManager? NativeConfigurations;
    public event Action<uint>? LocatedObjectDeleted;
    internal bool PoseChangeWindow => _appendPoseChanges;
    internal int PoseChangeCount => _poseChanges.Count;
    private float _lastPlayAreaTime;
    private SourceLogSink? PublicSafeSourceSink=>SourceLogDispatch.GetSink(SourceLog,Log is null?null:EmitPublicLog);
    private void Source(EngineLogLevel level, string? channel, string key, string text) => PublicSafeSourceSink?.Invoke(level, channel, key, text);
    private void Missing(string text) => EmitPublicLog("MISSING: " + text);
    internal void CreateLocalizedMemoryMap(uint origin)
    {
        using var frameMutation=EnterPoseMutation();
        Maps.SourceLog = SourceLog; Maps.Missing = text => EmitPublicLog(text);
        Maps.CreateLocalizedMemoryMap(origin, id => id != CurrentOriginId && !_located.Values.Any(o => o.OriginId == id && CanBeUsedForLocalization(o)));
    }
    private readonly object _gate = new();
    // Native pose writers and vision run on one engine thread. Every host pose mutation takes this gate first,
    // before _gate or the robot's PoseTreeGate. World callbacks run without _gate.
    // A subscriber running inside a frame MUST NOT synchronously post a game message: Post -> Kick -> _tickLock
    // would invert the engine tick's _tickLock -> FrameGate order. Public events are deferred after frame release;
    // synchronous native recipients must not post a blocking engine request while holding the frame gate.
    internal readonly object FrameGate = new();
    private bool _missingPoseChangedReported;
    private readonly HashSet<string> _footprintUnavailableSitesReported = new(); // M13-007 unavailable-slot MISSING: once per find-on-top caller site
    // M11-045: MemoryMap virtual +0x38 (0x00681934) reads the root content's uint Last.
    private uint MapLastObservedTime => Maps.Current?.LastObservedTime ?? 0;
    /// <summary>BlockWorld+0x3C: <c>map&lt;origin, map&lt;family, map&lt;type, map&lt;ObjectID, shared_ptr&gt;&gt;&gt;&gt;</c>, walked in ascending key order.</summary>
    private readonly SortedDictionary<(uint Origin, int Family, int Type, int Id), ObservableObject> _located = new();
    /// <summary>BlockWorld+0x30: <c>map&lt;family, map&lt;type, map&lt;ObjectID, shared_ptr&gt;&gt;&gt;</c> of connected active objects.</summary>
    private readonly SortedDictionary<(int Family, int Type, int Id), ObservableObject> _connectedObjects = new();
    /// <summary>
    /// LOCAL: objects the stack's own <see cref="MarkUnknown"/> and <see cref="OnRobotDelocalized"/> forgot (state Unknown) but whose
    /// reference callers still ask for by ID. They are not in the located map, so no engine query sees them.
    /// </summary>
    private readonly Dictionary<uint, ObservableObject> _forgotten = new();
    /// <summary>The <c>ObjectPoseConfirmer</c>'s <c>map&lt;ObjectID, PoseConfirmation&gt;</c> (Robot+0x26C).</summary>
    private readonly SortedDictionary<int, PoseConfirmation> _confirmations = new();

    // per-frame BlockWorld fields
    private uint _markerTimestamp;              // this+0x90: the first marker's timestamp, 0 for an empty list
    private bool _appendPoseChanges;            // this+0x74
    private bool _didObjectsChange;             // this+0x54
    private uint _lastImageTimestamp;           // Robot::GetLastImageTimeStamp
    private readonly List<PoseChange> _poseChanges = new();
    // fidelity: M11-063 — the queue owns each copied old pose (0x0062496E..0x006249A8), released by its list clear (0x00624F78).
    private void ClearPoseChanges()
    {
        foreach (var change in _poseChanges) change.Pose.Dispose();
        _poseChanges.Clear();
    }
   // this+0x68

    /// <summary>
    /// M11-004: the native <c>static unordered_map&lt;int,float&gt;</c> at 0x0105B388 that rate-limits the "not connected"
    /// warning, keyed by the observed object's ID. It is a function-static, so it is shared by every BlockWorld in the process.
    /// The value is the time until which the warning is suppressed (now + 10.0, the literal at 0x00620B1E).
    /// </summary>
    private static readonly Dictionary<int, float> s_unconnectedWarnUntil = new();
    private static readonly object s_unconnectedWarnGate = new();
    private const double UnconnectedWarnCooldownSec = 10.0;

    internal static void ResetUnconnectedWarningsForTests()
    {
        lock (s_unconnectedWarnGate) s_unconnectedWarnUntil.Clear();
    }

    /// <summary>Hooks to state the engine reads from other components. Each is null until the owner wires it; the doc names the engine field.</summary>
    /// <summary>
    /// <c>CarryingComponent::IsCarryingObject(id)</c> 0x00633F88 (Robot+0x284): the carried object [+8] OR the one resting on it [+0x14]. DockingSystem binds
    /// <c>CarryingComponent.IsCarryingObjectId</c>. The engine's inline carried-only reads ([+8]) do not use it: they read <see cref="CarriedPrimaryId"/>
    /// (census CARRIED-ONTOP-BINDING-CENSUS-1). Unwired means not carrying.
    /// </summary>
    // fidelity: M11-043
    public Func<uint, bool>? IsCarryingObject { get; set; }
    /// <summary><c>Robot+0x355 == OnTreads</c> (OffTreadsState 0). Unwired means OnTreads, the engine's zero default.</summary>
    public Func<bool>? OnTreads { get; set; }
    /// <summary>The ObjectID at <c>[Robot+0x280]+0xC</c>, the DockingComponent's dock target (DockWithObject 0x0063BA88..0x0063BAB6; reset by ~IDockAction 0x00557474..0x0055748C). Wired by <see cref="Manipulation.DockingSystem"/>; unwired means none.</summary>
    public Func<uint?>? DockingObjectId { get; set; }
    internal Func<bool>? PickingOrPlacing;
    /// <summary>
    /// <c>CarryingComponent::UnSetCarryObject(id)</c> 0x00633F6C, called by <c>UpdatePoseInInstance</c> 0x00505F5A..0x00505FBC. ManipulationSystem binds
    /// <c>CarryingComponent.UnSetCarryObject</c> in production. Unwired (a standalone world with no carrying component): the call is counted, not made.
    /// </summary>
    // fidelity: M11-007
    public Action<uint>? UnSetCarryObject { get; set; }
    /// <summary>The <c>BlockConfigurationManager</c> byte [+0xC] set to 1 by <c>UpdateObjectOrigins</c> (0x006206EA). Unwired: the call is counted.</summary>
    public Action? BlockConfigurationManagerForceUpdate { get; set; }

    /// <summary>Counts of the calls made to an unwired hook or an unbuilt engine function, so that nothing pretends they happened.</summary>
    public int UnwiredCarryUnsetCalls { get; private set; }
    public int UnbuiltBroadcastLocatedObjectStatesCalls { get; private set; }
    public int UnbuiltDeleteIntersectingObjectsCalls { get; private set; }
    public int UnwiredForceUpdateCalls { get; private set; }
    /// <summary>
    /// How many times <c>LocalizeRobot</c> ran (once per <c>AddAndUpdateObjects</c>) (M11-044).
    /// </summary>
    public int UnbuiltLocalizeRobotCalls { get; internal set; }
    /// <summary>How many times <c>LocalizeToObject</c> took the stack's fields-only guard (<c>NativeSetLocalizedToRouteUsable</c>) and fell back to the <c>SetLocalizedTo</c> field writes (M11-044).</summary>
    public int UnbuiltLocalizeToObjectCalls { get; internal set; }

    // ---- state the localization candidates (PotentialObjectsForLocalizingTo) read from the robot; each is null until the owner wires it (M11-044)
    /// <summary>
    /// <c>Robot+0x2B8</c>: the ObjectID the robot is localized to, null for none (-1). Written by <see cref="SetLocalizedTo"/> (an object's ID, 0x00512458; -1 for null, 0x005124F6) and,
    /// for OnTreads, by the tread-state commit (M10, +0x2B8 = -1).
    /// </summary>
    public uint? LocalizedToObjectId { get { lock (_gate) return _localizedTo == ObservableObject.UnassignedId ? null : _localizedTo; } }
    /// <summary><c>Robot+0x2BC</c>: the robot has moved since it last localized. <see cref="SetLocalizedTo"/> writes 0 for an object (0x00512468); <see cref="NoteRobotState"/> ORs in 1 (0x00512B56..0x00512B8E). 0 from construction (0x0050FF0C).</summary>
    public bool RobotMovedSinceLocalized { get { lock (_gate) return _movedSinceLocalized != 0; } }
    private uint _localizedTo = ObservableObject.UnassignedId;
    private byte _movedSinceLocalized;

    /// <summary>
    /// <c>Robot+0x2C4</c>: written 1 by <see cref="SetLocalizedTo"/> (0x0051245E, 0x005124EE) and the OnTreads commit (0x0051217C), 0 by <c>Delocalize</c> (0x00510A24). The engine has native readers
    /// (<c>LocalizeToObject</c> 0x0051570A, <c>LocalizeToMat</c> 0x00515F64 (uncalled code: LOCALIZE-TO-MAT-HISTORY-1), <c>GetRobotState</c> 0x00518210, <c>CubeLightComponent::Update</c> 0x00637930); of them only <c>LocalizeToObject</c>'s height blend reads it here.
    /// </summary>
    public byte Robot2C4 { get { lock (_gate) return _robot2C4; } }
    /// <summary><c>Robot+0x2C5</c>: written 0 by <c>Delocalize</c>. Nothing in this stack reads it.</summary>
    public byte Robot2C5 { get { lock (_gate) return _robot2C5; } }
    /// <summary>
    /// <c>Robot+0x2C8</c>: written -1.0f by <c>Delocalize</c>; <see cref="SetLocalizedTo"/> stores the minimum, over the object's markers, of the squared length of the marker pose's translation in the camera
    /// frame (0x005123AE..0x00512456: skip older markers and retain the existing minimum). The attached explicit recipient uses the current camera; automatic localization retains its partial adapter.
    /// </summary>
    public float Robot2C8 { get { lock (_gate) return _robot2C8; } }
    /// <summary><c>Robot+0x2C0</c>: the frame-id-mismatch counter of <c>UpdateFullRobotState</c> (M11-053: incremented on a state whose frame id differs from Robot+0x2B0, Delocalize at 101; not built here). Both Delocalize callers write 0 before the call: the tread boundary (0x00512B9C) and the frame mismatch (0x00512F88); the counting itself is CozmoSensors'.</summary>
    public byte Robot2C0 { get { lock (_gate) return _robot2C0; } }
    private byte _robot2C0;
    // The Robot constructor calls Delocalize (M4-020), so these start where Delocalize leaves them.
    private byte _robot2C4;
    private byte _robot2C5;
    private float _robot2C8 = -1.0f;

    /// <summary>
    /// The marker loop of <c>SetLocalizedTo</c> (0x005123AE..0x00512456): for each marker of the object <c>GetWithRespectTo(marker pose, [Robot+0x258]+0x30)</c> (the camera pose); false when any
    /// of those calls fails. This optional host fixture adapter remains separate from the attached current-camera recipient.
    /// </summary>
    public Func<ObservableObject, bool>? MarkerPosesRelativeToCamera { get; set; }
    // fidelity: M11-044 - supplied native GetWithRespectTo result per marker, in list order.
    internal Func<ObservableObject, KnownMarker, Pose3d?>? MarkerPoseInCamera;
    internal Func<EngineRobot, EngineRobot.CurrentCameraScope>? NativeCurrentCamera;
    internal Func<int>? NativeLocalizationGeneration;
    /// <summary>How many times <see cref="SetLocalizedTo"/> ran an object through it without <see cref="MarkerPosesRelativeToCamera"/> (the loop was not run; M11-044).</summary>
    public int UnbuiltSetLocalizedToMarkerLoops { get; private set; }

    /// <summary>
    /// <c>Robot::SetLocalizedTo(obj)</c> 0x0051238C. An object whose ID is -1 is the IdNotSet error (0x005123A0 -> 0x005124FC): returns 1 and writes nothing. Otherwise the marker loop
    /// (0x005123AE..0x00512456): a failed marker conversion returns false while preserving any earlier minimum writes; then Robot+0x2B8 = the object's ID
    /// (0x00512458), Robot+0x2BC = 0 (0x00512468) and Robot+0x2C4 = 1 (0x0051245E). Null: Robot+0x2B8 = -1 (0x005124F6) and Robot+0x2C4 = 1 (0x005124EE), Robot+0x2BC untouched. Returns
    /// false where the engine returns 1. The relocalization callback and visualizer call remain unbuilt.
    /// </summary>
    // fidelity: M11-044
    public bool SetLocalizedTo(ObservableObject? obj) => SetLocalizedToCore(obj, true);

    /// <summary>
    /// Whether <see cref="SetLocalizedToCore"/> with the camera route can pass its own native-owner check for <paramref name="obj"/>: the same conditions as
    /// its "original camera or native marker owner unavailable" stop, without the per-call generation test. False for an object whose pose carries the
    /// stack's legacy frame flag (a genuinely flat host or offline input). A live sighting's stored pose is unflagged: the flag it used to carry came from
    /// <see cref="ClampPoseToFlat"/> picking up the Mat3 constructor's flag, not from Pose3d.FromObservedPoseInCamera (dropped at CreateObservedCameraChild
    /// and GetWithRespectToRoot), and the clamp now keeps its input's frame context like the engine's in-place write (0x008774D0..0x008774E8).
    /// Stack machinery, not engine behaviour.
    /// </summary>
    // fidelity: M11-044
    private bool NativeSetLocalizedToRouteUsable(ObservableObject obj)
    {
        var owner = NativeSnapshotOwner?.Invoke();
        bool offlineFlat = obj.Markers.Count != 0 && owner?.Engine.IsOfflineEngine == true &&
            (!ReferenceEquals(obj.PoseWorld, this) || obj.Pose.HasLegacyFrameInput);
        bool native = NativeSnapshotOwner is not null && !offlineFlat && MarkerPoseInCamera is null && MarkerPosesRelativeToCamera is null;
        return !(native && obj.Markers.Count != 0 && (NativeCurrentCamera is null || !ReferenceEquals(obj.PoseWorld, this) || obj.Pose.HasLegacyFrameInput));
    }

    private bool SetLocalizedToCore(ObservableObject? obj, bool useNativeCamera)
    {
        using var frameMutation=EnterPoseMutation();
        if (obj is null) { lock(_gate){_localizedTo=ObservableObject.UnassignedId;_robot2C4=1;}return true; }
        if (obj.ObjectId == ObservableObject.UnassignedId)
        {
            Source(EngineLogLevel.Error,null,"Robot.SetLocalizedTo.IdNotSet","Cannot localize to an object with no ID set");
            EngineErrorState.StoreAndMaybeBreak(); return false;
        }
        var owner = useNativeCamera ? NativeSnapshotOwner?.Invoke() : null;
        int generation = NativeLocalizationGeneration?.Invoke() ?? 0;
        // Explicit offline/host fixtures may supply the legacy flattened object model.
        // Real attached objects with checked native poses take the owned camera route.
        bool offlineFlat = obj.Markers.Count != 0 && owner?.Engine.IsOfflineEngine == true &&
            (!ReferenceEquals(obj.PoseWorld, this) || obj.Pose.HasLegacyFrameInput);
        bool native = useNativeCamera && NativeSnapshotOwner is not null && !offlineFlat && MarkerPoseInCamera is null && MarkerPosesRelativeToCamera is null;
        bool Current() => !native || owner is not null && !owner.Lifetime.Destroying && ReferenceEquals(owner.Engine.Robot, owner) &&
            ReferenceEquals(NativeSnapshotOwner?.Invoke(), owner) && (NativeLocalizationGeneration?.Invoke() ?? 0) == generation;
        if (native && obj.Markers.Count != 0 && (!Current() || NativeCurrentCamera is null || !ReferenceEquals(obj.PoseWorld, this) || obj.Pose.HasLegacyFrameInput))
        {
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 SetLocalizedTo: original camera or native marker owner unavailable; marker loop withheld");
            return false;
        }
        using var poseGate = native && owner is not null ? LogCallbackDeferral.EnterGated(owner.PoseTreeGate) : null;
        using var camera = native && obj.Markers.Count != 0 ? NativeCurrentCamera!(owner!) : null;
        if (!Current()) return false;
        Func<ObservableObject, KnownMarker, Pose3d?>? relative = MarkerPoseInCamera;
        if (native && camera is not null) relative = (_, marker) =>
        {
            var result = new Pose3d("");
            if (marker.PoseOnObject.TryWithRespectTo(camera.Pose, result)) return result;
            result.Dispose(); return null;
        };
        if (relative is not null)
        {
            uint threshold=0;
            foreach(var marker in obj.Markers)
            {
                if(marker.LastObservedTimestamp is not {} observed)
                {
                    Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 SetLocalizedTo 0x005123AE: marker timestamp producer/default is unbuilt; marker loop stopped without inventing its threshold input");
                    return false;
                }
                if(observed < threshold)continue;
                if (native && marker.PoseOnObject.Node is null)
                {
                    Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 SetLocalizedTo: native marker pose node unavailable");
                    return false;
                }
                using var pose=relative(obj,marker);
                if (!Current()) return false;
                if(pose is null)
                {
                    Source(EngineLogLevel.Error,null,"Robot.SetLocalizedTo.MarkerOriginProblem","Could not get pose of marker w.r.t. robot camera");
                    EngineErrorState.StoreAndMaybeBreak();return false;
                }
                float x=(float)pose.Translation.X,y=(float)pose.Translation.Y,z=(float)pose.Translation.Z;
                float squared=x*x;squared+=y*y;squared+=z*z;
                lock(_gate)if(_robot2C8<0 || squared<_robot2C8)
                {_robot2C8=squared;threshold=observed;}
            }
        }
        else if (native && obj.Markers.Count == 0) { }
        else if (MarkerPosesRelativeToCamera is { } loop)
        {
            if (!loop(obj))
            {
                Source(EngineLogLevel.Error,null,"Robot.SetLocalizedTo.MarkerOriginProblem","Could not get pose of marker w.r.t. robot camera");
                EngineErrorState.StoreAndMaybeBreak();return false;
            }
        }
        else
        {
            UnbuiltSetLocalizedToMarkerLoops++;
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 SetLocalizedTo marker loop 0x005123AE..0x00512456: native marker-node pose/camera owner binding is unbuilt; no squared-distance producer is inferred from the retained flat model");
        }
        if (!Current()) return false;
        lock (_gate)
        {
            _localizedTo = obj.ObjectId;
            _movedSinceLocalized = 0;
            _robot2C4 = 1;
            return true;
        }
    }

    /// <summary>
    /// The robot-field writes of <c>Robot::Delocalize</c> 0x00510A24, which <c>UpdateFullRobotState</c> calls at 0x00512BA6 right after the Robot+0x2BC OR: Robot+0x2B8 = -1 (0x00510A46),
    /// +0x2C4 = 0, +0x2C8 = -1.0f, +0x2C5 = 0. It does not clear the state history and does not touch +0x2BC.
    /// </summary>
    // fidelity: M11-044
    internal void DelocalizeRobotFields()
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate) { _localizedTo = ObservableObject.UnassignedId; _robot2C4 = 0; _robot2C8 = -1.0f; _robot2C5 = 0; }
    }

    /// <summary>
    /// <c>BlockWorld::AnyRemainingLocalizableObjects()</c> 0x006270F4 -> 0x00626EF4: a filter whose origin mode byte is 3 (0x00626FAC; Custom) with no origin added for the no-argument overload
    /// (0x00626FB0), so EVERY origin; one predicate, the object's vtable+0x18 (<see cref="CanBeUsedForLocalization"/>, the slot <c>CouldUseObjectForLocalization</c> uses at 0x0050D17C);
    /// <c>FindLocatedObjectHelper(filter, empty modify, returnFirst = 1)</c> (0x00626FD2); the result is normalised to 0/1 (0x0062704C).
    /// </summary>
    // fidelity: M11-044
    public bool AnyRemainingLocalizableObjects()=>AnyRemainingLocalizableObjects(0);
    // fidelity: M11-070
    public bool AnyRemainingLocalizableObjects(uint origin)
    {
        var f = new BlockWorldFilter { OriginMode = (OriginMode)3 };
        if(origin!=0)f.AllowedOrigins.Add(origin);
        f.Predicates.Add(CanBeUsedForLocalization);
        return FindLocatedObjectHelper(f, null, true) is not null;
    }

    /// <summary>
    /// The stores <c>CheckAndUpdateTreadsState</c> makes when nothing localizable remains after the commit to OnTreads: Robot+0x2C4 = 1 (0x0051217C), Robot+0x2B8 = -1 (0x00512184). The caller
    /// (the M10 classifier, 0x005120F6..0x00512188) runs them only when <see cref="AnyRemainingLocalizableObjects"/> is false; Robot+0x2BC is untouched.
    /// </summary>
    // fidelity: M11-044
    internal void ClearLocalizationOnTreads()
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate) { _robot2C4 = 1; _localizedTo = ObservableObject.UnassignedId; }
    }

    /// <summary>
    /// The store <c>Robot::UpdateFullRobotState</c> makes to Robot+0x2BC for every robot state (0x00512B56..0x00512B8E): it ORs in 1 when <c>MovementComponent</c> +0xA (head NOT in
    /// position) or +0xC (wheels moving) is non-zero, and otherwise ORs in whether the OffTreads byte (Robot+0x355) is not OnTreads.
    /// </summary>
    // fidelity: M11-044
    public void NoteRobotState(bool movementBytesNonZero, bool notOnTreads)
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate) _movedSinceLocalized |= (byte)(movementBytesNonZero || notOnTreads ? 1 : 0);
    }

    /// <summary><c>Robot::ShouldIgnoreMovementDueToDoubleTap</c> (BlockTapFilterComponent), which <c>LocalizeToObject</c> asks first (0x0051551A..0x00515580). Unwired: false.</summary>
    public Func<uint, bool>? ShouldIgnoreMovementDueToDoubleTap { get; set; }

    /// <summary>
    /// <c>Robot::LocalizeToObject(observed, existing)</c> 0x005154B0. Preconditions (0x005154C0..0x00515580): a null object is an error returning 1; an object that
    /// cannot be used for localization (<c>vtable+0x18 != 1</c>) or whose movement the tap filter says to ignore is the UnlocalizedObject error returning 1. Before them, the
    /// head debug log when the object is not the one the robot is localized to (S0, 0x005154C4..0x005154F4). The same-origin path (S2..S15, 0x00515612..0x00515AA4):
    /// the computed history state at the observation's time, the robot pose w.r.t. the observed object re-parented to the existing one and flattened, the height blend
    /// while localized, <c>AddVisionOnlyStateToHistory</c>, the computed state overwritten in place, <c>UpdateCurrPoseFromHistory</c>, the native <c>SetLocalizedTo</c> with
    /// the current camera, then [Robot+0x2C6] := 1 and 0. Each failure exit logs its error, sets the error flag and returns, keeping the writes already made.
    /// After S10, an existing object under another root takes the cross-origin branch (<see cref="LocalizeAcrossOrigins"/>, 0x00515854..0x005159B2), then S12..S15.
    /// </summary>
    // fidelity: M11-044
    internal uint LocalizeToObject(ObservableObject? observed, ObservableObject? existing, bool c2Charger = false)
    {
        using var frameMutation=EnterPoseMutation();
        if (existing is null) { EmitPublicLog("Robot.LocalizeToObject.ExistingObjectPieceNullPointer"); return 1; }
        // fidelity: M11-044 — S0 0x005154C4..0x005154F4: only when E's ID differs from [Robot+0x2B8]; EnumToString(E[+0x4C]) and E[+0x18].
        uint localizedTo; lock (_gate) localizedTo = _localizedTo;
        if (existing.ObjectId != localizedTo)
            Source(EngineLogLevel.Debug, "Unnamed", "Robot.LocalizeToObject",
                FormattableString.Invariant($"Robot attempting to localize to {CubeConnections.ObjectTypeName(existing.Type)} object {unchecked((int)existing.ObjectId)}"));
        if (!(CanBeUsedForLocalization(existing) || (c2Charger && C2CanLocalizeChargerPair(observed, existing))) ||
            (ShouldIgnoreMovementDueToDoubleTap?.Invoke(existing.ObjectId) ?? false))
        {
            EmitPublicLog($"Robot.LocalizeToObject.UnlocalizedObject: Refusing to localize to object {existing.ObjectId}, which claims not to be localizable.");
            return 1;
        }
        // S1 0x00515612: a null O takes 0x00515686 (the current-pose branch). Both callers pass node+0x14, never null; not built.
        if (observed is null)
        {
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 LocalizeToObject null-observed branch 0x00515686..0x005156AC not built (both LocalizeRobot callers pass a filled pair); nothing written");
            return 1;
        }
        // Robot+0x390 (history), +0x294 (origins), +0x2B0 (frame) and +0x2C6 live on the native Robot owner.
        var owner = NativeSnapshotOwner?.Invoke();
        if (owner is null)
        {
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 LocalizeToObject: no native Robot owner (history Robot+0x390, origin list Robot+0x294) is bound to this world; S2..S15 not run, nothing written");
            return 1;
        }
        using var poseGate = LogCallbackDeferral.EnterGated(owner.PoseTreeGate);
        var origin = owner.GetNativeOrigin(owner.CurrentOriginId);               // [[Robot+0x294]+0x14]
        // C2 policy: refuse the 0x0051583C..50 cross-root branch before S2 can write history.
        if(owner.Engine.Options.C2.MapFreshOrigin && !PoseTreeNode.HasSameRoot(existing.NativePose.Node,origin.Node))
        {
            owner.Engine.EmitStackLog($"C2:map-fresh-origin: refused cross-origin localization to {existing.OriginId} (0x00515992)");
            return 1;
        }
        // The S11 split (0x0051583C..0x00515850) is tested at its engine position, after S10 (LOCALIZE-CROSS-ORIGIN-1, census X0/X1).
        // Stack limitation, visible: S14 (the native SetLocalizedTo with the camera, 0x0051238C) cannot run for an existing object whose pose carries the
        // stack's legacy frame flag. A live sighting's stored pose no longer does (the flag came from ClampPoseToFlat, which now keeps its input's frame
        // context like the engine's in-place write 0x008774D0..0x008774E8), so the live path is not refused here; only a genuinely flat host or offline
        // input still is. Running S2..S13 and then failing S14 would leave the robot unlocalized while S10's +0x2C6 makes every such frame send an
        // AbsoluteLocalizationUpdate, so that case keeps the stack's previous result: only the SetLocalizedTo field writes, no history or pose change, nothing sent.
        if (!NativeSetLocalizedToRouteUsable(existing))
        {
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 LocalizeToObject: the native SetLocalizedTo (S14, 0x0051238C) cannot run (the existing object's pose carries the stack's legacy frame flag of a flat host/offline input, or there is no current camera); S2..S13 skipped, only the SetLocalizedTo field writes made, no localization update sent (stack guard, LIVE-OBJECT-POSE-NATIVE-1)");
            UnbuiltLocalizeToObjectCalls++;
            return SetLocalizedToCore(existing, false) ? 0u : 1u;
        }
        // RETIRE-LEGACY-DRIVE-API-1 (operator 2026-11-13): the PATH-ORIGIN-CHANGE-REPLAN-1 cross-origin hold for legacy-entry paths is removed with that
        // entry; every path now replans through HandlePossibleOriginChanges (0x0064980C) -> RejiggerTargetsAndReplan (0x006499D0) as the engine does.
        // fidelity: M11-044 — S2 0x00515614..0x00515622: GetComputedStateAt(O[+0x1C], &hist, &key), exact time, key requested.
        HistRobotState? hist = null; uint key = 0;
        uint lookup = owner.PoseHistory.GetComputedNative(observed.LastObservedTimestamp, ref hist, true, ref key);
        if (lookup != 0)
        {
            // S2f 0x00515624..0x00515684: no writes; the lookup's own result is returned.
            Source(EngineLogLevel.Error, null, "Robot.LocalizeToObject.CouldNotFindHistoricalPose",
                FormattableString.Invariant($"Time {unchecked((int)observed.LastObservedTimestamp)}"));
            EngineErrorState.StoreAndMaybeBreak();
            return lookup;
        }
        using var robotWrtObject = new Pose3d("");                                // P, sp+0x5C (0x005155F8..0x00515600)
        float head, lift;
        using (var copy = new Pose3d(hist!.Pose))                                // S3 0x005156AE..0x005156C0: a deep copy, not aliased
        {
            copy.SetParent(origin);                                              // S4 0x005156C2..0x005156CA
            if (!Pose3d.GetWithRespectTo(copy, observed.NativePose, robotWrtObject))   // S5 0x005156CE..0x005156DA
            {
                // S5f 0x0051592C..0x00515984: nothing written; 1.
                Source(EngineLogLevel.Error, null, "Robot.LocalizeToObject.ObjectPoseOriginMisMatch", "Could not get HistRobotState w.r.t. seen object pose.");
                EngineErrorState.StoreAndMaybeBreak();
                return 1;
            }
            head = hist.State.HeadAngle; lift = hist.State.LiftAngle;            // S6 0x005156E4..0x005156EA: hist[+0x34], hist[+0x38]
        }
        robotWrtObject.SetParent(existing.NativePose);                           // S7 0x005156F4..0x005156FE
        // S8 0x00515702..0x00515706 (body 0x004DF628..0x004DF6DC): N = GetWithRespectToRoot(P). Its failure needs the M11-066 loop-bound
        // overflow, which no stack pose tree reaches (manager decision 1, 2026-11-11): not built, a visible skip with nothing written.
        using var newPose = new Pose3d("");
        if (robotWrtObject.IsRoot) newPose.Assign(robotWrtObject);
        else
        {
            using var root = robotWrtObject.FindRoot();
            if (!Pose3d.GetWithRespectTo(robotWrtObject, root, newPose))
            {
                Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M1-034/M11-044 LocalizeToObject S8 GetWithRespectToRoot failure (0x004DF628..0x004DF6DC; needs the M11-066 loop-bound overflow) is unreachable in this stack: localization skipped, nothing written");
                return 1;
            }
        }
        // fidelity: M11-044 — S9 0x0051570A..0x00515760: only while byte [Robot+0x2C4] != 0 (read before this call writes it):
        // z = f32(f32(zN * 0.1f) + f32(zRobot * 0.9f)), zRobot = Robot::GetPose() transform +0x28 (parent-relative); x, y unchanged.
        byte localized; lock (_gate) localized = _robot2C4;
        if (localized != 0)
        {
            var t = newPose.Translation;
            float zN = (float)t.Z;
            float zRobot = (float)owner.GetCheckedMainPose().Translation.Z;
            float fromObservation = zN * LocalizeHeightObservationWeight;       // vmul.f32 0x00515744
            float fromRobot = zRobot * LocalizeHeightRobotWeight;               // vmul.f32 0x00515748
            float z = fromObservation + fromRobot;                              // vadd.f32 0x0051574C
            newPose.Node!.Transform = new Transform3d(newPose.Quaternion, new Vec3(t.X, t.Y, z));
        }
        // fidelity: M11-044 — S10 0x00515762..0x00515778: AddVisionOnlyStateToHistory(O[+0x1C], N, head, lift).
        uint added = c2Charger ? owner.C2AddVisionOnlyState(observed.LastObservedTimestamp, newPose, head, lift) : owner.AddVisionOnlyStateToHistory(observed.LastObservedTimestamp, newPose, head, lift);
        if (added != 0)
        {
            // S10f 0x0051577A..0x005157DA: the +0x2C6 and +0x2B0 writes persist; the add's result is returned.
            Source(EngineLogLevel.Error, null, "Robot.LocalizeToObject.FailedAddingVisionOnlyPoseToHistory", "");
            EngineErrorState.StoreAndMaybeBreak();
            return added;
        }
        // fidelity: M11-044 — S11/X0/X1 0x0051577A..0x00515850: reached only after S10 succeeds; HasSameRootAs(E.GetPose(), [[Robot+0x294]+0x14])
        // (0x0051583C..0x0051584A; E's pose root, not O's). A different root takes the cross-origin branch (0x00515854..0x005159B2), which
        // rejoins S12 at 0x005159B6 whatever its outcome (X8, X14).
        var currentOrigin = owner.GetNativeOrigin(owner.CurrentOriginId);
        if (!PoseTreeNode.HasSameRoot(existing.NativePose.Node, currentOrigin.Node))
            LocalizeAcrossOrigins(owner, existing, robotWrtObject, newPose, currentOrigin);
        // fidelity: M11-044 — S12 0x005159B6..0x005159C8: HistRobotState::SetPose(hist, [Robot+0x2B0], N, head, lift), in the computed map.
        hist.SetPose(owner.PoseFrameId, newPose, head, lift);
        // fidelity: M11-044 — S13 0x005159CC..0x005159D2: UpdateCurrPoseFromHistory.
        if (!owner.UpdateCurrPoseFromHistory())
        {
            // S13f 0x00515A34..0x00515A86: S10 and S12 persist; 1.
            Source(EngineLogLevel.Error, null, "Robot.LocalizeToObject.FailedUpdateCurrPoseFromHistory", "");
            EngineErrorState.StoreAndMaybeBreak();
            return 1;
        }
        // fidelity: M11-044 — S14 0x005159D4..0x005159DC: SetLocalizedTo(E) 0x0051238C with its marker-camera loop on the current camera.
        if (!SetLocalizedToCore(existing, true))
        {
            // S14f 0x005159DE..0x00515A32: S10, S12 and S13 persist; SetLocalizedTo's 1 is returned.
            Source(EngineLogLevel.Error, null, "Robot.LocalizeToObject.SetLocalizedToFail", "");
            EngineErrorState.StoreAndMaybeBreak();
            return 1;
        }
        owner.MarkVisionPoseUpdated();                                           // S15 0x00515A88..0x00515A8C: [Robot+0x2C6] := 1
        owner.C2ResetDriftFromLandmark(); // host estimate reset only after native localization succeeds
        return 0;
    }

    /// <summary><c>FaceWorld::UpdateFaceOrigins(old, new)</c> at Robot+0x38 (called at 0x005159A8). Wired by <see cref="VisionSystem"/>; unwired is a visible MISSING.</summary>
    internal Func<uint, uint, int>? FaceWorldUpdateFaceOrigins;

    /// <summary>
    /// The cross-origin branch of <c>Robot::LocalizeToObject</c> (0x00515854..0x005159B2; census LOCALIZE-CROSS-ORIGIN-1 X2..X13): the RejiggeringOrigins DAS
    /// event, the old current ID, T = T_N · inverse(T_robot), <c>PoseOriginList::Rejigger(FindRoot(P), T)</c>; on failure the RejiggerFailed VERIFY and nothing else;
    /// on success the new ID, then <c>BlockWorld::UpdateObjectOrigins</c>, <c>MapComponent::UpdateMapOrigins</c>, <c>FaceWorld::UpdateFaceOrigins</c> and
    /// <c>PoseOriginList::Flatten(new)</c>, in that order, results ignored. The caller goes on to S12 either way; nothing here is rolled back (X14).
    /// </summary>
    // fidelity: M11-044
    private void LocalizeAcrossOrigins(EngineRobot owner, ObservableObject existing, Pose3d robotWrtObject, Pose3d newPose, Pose3d currentOrigin)
    {
        using var diagnostics = Pose3d.UseSourceLog((l, c, k, t) => owner.Engine.EmitSourceLog(l, c, k, t), () => owner.Engine.Das.ForceFlushNow());
        // X2 0x00515854..0x005158D0: sEventF("Robot.LocalizeToObject.RejiggeringOrigins", {}, format 0x00BE6D07, [Robot+0x10], name(current), name(FindRoot(E.pose))).
        using (var existingRoot = existing.NativePose.FindRoot())
            owner.Engine.EmitSourceLog(EngineLogLevel.Event, null, "Robot.LocalizeToObject.RejiggeringOrigins",
                FormattableString.Invariant($"Robot {unchecked((int)owner.NativeRobotId)}'s current origin is {PoseDiagnostics.CString(currentOrigin.Name)}, about to localize to origin {PoseDiagnostics.CString(existingRoot.Name)}."));
        uint oldOriginId = owner.CurrentOriginId;                                // X3 0x005158D8: [[Robot+0x294]+0x10]
        // X4 0x005158DC..0x005158F6: Robot::GetPose (with its VERIFYs) -> GetTransform -> GetInverse; then PreComposeWith(GetTransform(N)): T = T_N * inverse(T_robot).
        var oldWrtNew = owner.GetCheckedMainPose().Transform.Inverse();
        var nTransform = newPose.Transform;
        oldWrtNew.PreComposeWith(ref nTransform);
        uint result;
        using (var newRoot = robotWrtObject.FindRoot())                         // X5 0x005158FE..0x00515902: FindRoot(P), the root of E since S7
            result = owner.RejiggerOrigins(newRoot, oldWrtNew);                  // X5 0x00515906..0x0051590C
        if (result != 0)
        {
            // X8 0x0051591A..0x0051592A: sVerifyFailedReturnFalse, then b 0x5159B6: no recipients, no Flatten.
            PoseDiagnostics.Verify("Robot.LocalizeToObject.RejiggerFailed", "VERIFY(RESULT_OK == result): ");
            return;
        }
        uint newOriginId = owner.CurrentOriginId;                                // X9 0x0051598A
        CurrentOriginId = newOriginId;                                           // this world's mirror of [[Robot+0x294]+0x10] (origin mode 0)
        UpdateObjectOrigins(oldOriginId, newOriginId);                           // X10 0x00515992, result ignored
        // Stack machinery, not engine behaviour: X10's LocatedObjectStates delivery runs local subscribers synchronously, and one may replace this
        // Robot (as in UpdateObjectOrigins' own tail check). A retired owner's origin change must not reach the shared map, faces or origin list.
        if (owner.Lifetime.Destroying || !ReferenceEquals(NativeSnapshotOwner?.Invoke(), owner))
        {
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 stack re-entrancy guard, LocalizeToObject cross-origin branch: the Robot was replaced during UpdateObjectOrigins' broadcast; X11..X13 skipped for the retired owner");
            return;
        }
        // C2:charger-memory copies the actual joined pose roots before native Flatten
        // at 0x005159B2. No attempt to join unrelated origins from object IDs alone.
        if (owner.Engine.Options.C2.ChargerMemory || owner.Engine.Options.C2.MapReanchor)
        {
            using var oldInNew = new Pose3d();
            if (Pose3d.GetWithRespectTo(owner.GetNativeOrigin(oldOriginId),owner.GetNativeOrigin(newOriginId),oldInNew))
            {
                if (owner.Engine.Options.C2.ChargerMemory)
                    owner.Engine.C2ChargerMemory.Reanchor(owner,oldOriginId,newOriginId,oldInNew);
                if (owner.Engine.Options.C2.MapReanchor)
                    owner.Engine.RoomMap.NativeJoin(owner,oldOriginId,newOriginId,oldInNew,CubeGeometry.IsCube(existing.Type)?existing.FactoryId:0);
            }
        }
        // fidelity: M13-032 — X11 0x0051599E MapComponent::UpdateMapOrigins(old, new); its object update is UpdateOriginsOfObjects (X11a, 0x0067DE70).
        Maps.UpdateMapOrigins(oldOriginId, newOriginId, () => Maps.UpdateOriginsOfObjects(oldOriginId, newOriginId, GetLocatedObjectByIdHelper));
        // X12 0x005159A8: FaceWorld::UpdateFaceOrigins(old, new); its count is ignored.
        if (FaceWorldUpdateFaceOrigins is { } faces) faces(oldOriginId, newOriginId);
        else Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-044 LocalizeToObject X12 FaceWorld::UpdateFaceOrigins 0x005159A8: no FaceWorld is bound to this world; faces not moved to the new origin");
        owner.FlattenOrigins(newOriginId);                                       // X13 0x005159B2
        // The PathComponent sees the new current origin on its next status-3 update (HandlePossibleOriginChanges 0x0064980C, M12-032); a legacy-entry
        // path, which cannot replan, never reaches here (the guard before S2 holds the pair off).
    }

    /// <summary>S9's weights: 0.1f, the literal 0x3DCCCCCD at 0x00515ABC, on the observation's z; 0.9f, 0x3F666666 at 0x00515AC0, on the robot's z.</summary>
    // fidelity: M11-044
    internal static readonly float LocalizeHeightObservationWeight = BitConverter.Int32BitsToSingle(0x3DCCCCCD);
    internal static readonly float LocalizeHeightRobotWeight = BitConverter.Int32BitsToSingle(0x3F666666);

    /// <summary>The <c>MovementComponent</c> bytes +0xA (head NOT in position, status bit 0x200 clear) and +0xC (wheels moving, 0x8000), from the newest robot state. Unwired: both 0.</summary>
    public Func<(bool HeadNotInPosition, bool WheelsMoving)>? MovementBytes { get; set; }
    /// <summary>
    /// The ObjectID at <c>[MovementComponent+0x20]</c>, the tracked-object ID: constructor -1 (0x0063DA76..0x0063DA86); its only writers are TrackObjectAction's
    /// (InitInternal 0x00567AF2, UpdateTracking 0x00567D32, both destructors 0x005679E4/0x00567A14). TrackObjectAction is excluded (M13-036, operator 2026-10-16),
    /// so it stays unwired: none, the engine's constant -1 in this stack.
    /// </summary>
    public Func<uint?>? MovementComponentObjectId { get; set; }
    /// <summary><c>Robot::WasObjectTappedRecently(ObjectID)</c> (0x0050D19A). Unwired: false.</summary>
    public Func<uint, bool>? WasObjectTappedRecently { get; set; }
    /// <summary><c>RobotStateHistory::GetComputedStateAt(ts)</c>: the robot's pose at a time, null when that call fails.</summary>
    public Func<uint, Pose3d?>? ComputedRobotPoseAt { get; set; }
    /// <summary><c>Robot::GetPose()</c> (Robot+0x298), the robot's CURRENT pose. Unwired: the frame's paired pose is used.</summary>
    public Func<Pose3d?>? CurrentRobotPose { get; set; }
    /// <summary><c>Robot::GetLastImageTimeStamp()</c>, the last consumed result stamp. Frame handlers run before this stamp advances.</summary>
    public Func<uint>? LastImageTimestamp { get; set; }
    /// <summary><c>BaseStationTimer::GetCurrentTimeInSeconds()</c>. Unwired: the process's tick count in seconds.</summary>
    public Func<double>? BaseStationSeconds { get; set; }

    /// <summary>BlockWorld+0x54: whether any object changed in the last <c>UpdateObservedMarkers</c> (its readers are unread).</summary>
    public bool DidObjectsChange => _didObjectsChange;
    /// <summary>BlockWorld+0x58: <c>(u32)fmax((double)ts, MemoryMap.vt+0x38())</c> as <c>AddAndUpdateObjects</c> last stored it (0x00621214).</summary>
    public uint TimeOfLastChangeField => _timeOfLastChange;
    private uint _timeOfLastChange;

    /// <summary>OV10 O3 pad arithmetic is built. The existing flat camera/object input adapter does not establish complete native pose binding.</summary>
    public const bool PaddingIsBuilt = true;

    private bool Carrying(uint id) => IsCarryingObject?.Invoke(id) ?? false;
    // fidelity: M11-043
    // The engine's inline carried-only test, [[robot+0x284]+8] == id, without the on-top slot [+0x14]: FindObjectMatchForObservation's $_0 predicate
    // 0x00507CF6..0x00507D06, CheckForUnobservedObjects 0x00621D70..0x00621D78 and ClearLocatedObjectHelper 0x00625CF0..0x00625CF8 (census
    // CARRIED-ONTOP-BINDING-CENSUS-1 Q1). Unwired means not carrying.
    private bool CarriedOnly(uint id) => CarriedPrimaryId?.Invoke() == id;
    internal void LogLine(string line) => EmitPublicLog(line);
    internal void SourceLine(EngineLogLevel level, string? channel, string key, string text) => Source(level, channel, key, text);

    /// <summary>
    /// <c>PotentialObjectsForLocalizingTo::CouldUseObjectForLocalization(obj)</c> 0x0050D170..0x0050D1C6: <c>(obj.ID != [DockingComponent+0xC]) &amp;&amp; CanBeUsedForLocalization
    /// &amp;&amp; (obj.ID != [MovementComponent+0x20]) &amp;&amp; !WasObjectTappedRecently(obj.ID)</c>; the virtual and the tap test are both called before the branches (0x0050D19A).
    /// The dock target is the DockingComponent's (<see cref="DockingObjectId"/>); the tracked-object ID is constant none (<see cref="MovementComponentObjectId"/>).
    /// </summary>
    // fidelity: M11-044
    internal bool CouldUseObjectForLocalization(ObservableObject obj)
    {
        bool usable = CanBeUsedForLocalization(obj);
        bool tapped = WasObjectTappedRecently?.Invoke(obj.ObjectId) ?? false;
        uint? dock = DockingObjectId?.Invoke();
        uint? mc = MovementComponentObjectId?.Invoke();
        return !(dock is { } d && d == obj.ObjectId) && usable && !(mc is { } m && m == obj.ObjectId) && !tapped;
    }
    private bool OnTreadsNow() => OnTreads?.Invoke() ?? true;

    /// <summary>Creates a world with no connected objects; they arrive through <see cref="AddConnectedActiveObject"/>.</summary>
    // BlockWorld+0x48, family 2: ctor defines ActiveCube1/2/3 successfully
    // (0061BDD4..0061BE4E, 0061C23C..25A). This is world-lifetime
    // definition bookkeeping, not a count of located or connected objects.
    // No current host API redefines built-in cubes; a future one must implement
    // the native successful-definition increment branch, not treat 3 as universal.
    internal uint LightCubeDefinitionCount { get; } = 3;
    public BlockWorld() : this(deferMap: false) { }
    private readonly bool _deferMap; // host fixture: production waits for Robot::Delocalize
    internal BlockWorld(bool deferMap) { _deferMap = deferMap; if (!deferMap) CreateLocalizedMemoryMap(1); }

    /// <summary>
    /// The earlier constructor took a delegate that answered "which cubes are connected". The engine keeps them in
    /// <c>m_connectedObjects</c>, filled by <c>AddConnectedActiveObject</c> (M11-041), so the delegate is not read.
    /// </summary>
    public BlockWorld(Func<IEnumerable<(uint ObjectId, ObjectType Type)>> connectedActiveObjects) : this() { }

    public event Action<ObjectObservation>? ObjectObserved;
    // fidelity: M11-038
    // BroadcastObjectObservation 0x0061FED8 is this observation event. PoseStateChanged is this stack's consumer channel for the
    // pose-state broadcasts and for a located object being deleted. RobotMarkedObjectPoseUnknown is delivered separately as tag 0x52.
    public event Action<ObservableObject, PoseState, PoseState>? PoseStateChanged;
    // fidelity: M4-049 — native vtable +0xC gate precedes this recipient.
    internal Action<uint,PoseState,PoseState>? ActiveObjectPoseStateChanged;
    /// <summary>Lines the world model would log, for the conformance tool.</summary>
    public event Action<string>? Log;

    /// <summary>Every object the world holds, located or forgotten.</summary>
    public IReadOnlyList<ObservableObject> Objects
    {
        get { lock (_gate) return _located.Values.Concat(_forgotten.Values).ToList(); }
    }

    /// <summary>
    /// <c>BlockWorld::AddCollisionObstacle</c> 0x00624A16 is one call:
    /// <c>AddMarkerlessObject(pose, ObjectType::CollisionObstacle)</c>. That routine 0x00622380 makes a
    /// <c>MarkerlessObject</c> of the type, builds a local pose of no rotation about Z and translation
    /// (0, 0, size.z / 2) - the <c>vmov.f32 s0, #0.5</c> and the multiply at 0x006223CC, which stands the
    /// box on the ground - and multiplies the pose given by it before adding it to the world.
    ///
    /// Markerless IDs use the same process counter as cubes. The angle getter's pi/4 is overridden by pi,
    /// all overlap matches are stamped, and the map quad uses the original input pose.
    /// </summary>
    // fidelity: M11-062, M13-030, M4-038
    public ObservableObject AddMarkerlessObject(Pose3d pose, ObjectType type) => AddMarkerless(pose, type, RobotTimestamp?.Invoke() ?? 0);

    private ObservableObject AddMarkerless(Pose3d input, ObjectType type, uint timestamp)
    {
        using var frameMutation=EnterPoseMutation();return AddMarkerlessInFrame(input,type,timestamp);
    }
    private ObservableObject AddMarkerlessInFrame(Pose3d input, ObjectType type, uint timestamp)
    {
        var size = MarkerlessObject.SizeByType(type) ?? throw new ArgumentException($"{type} is not markerless", nameof(type));
        var candidate = new ObservableObject(type, Array.Empty<KnownMarker>()) { OriginId = CurrentOriginId, LastObservedTimestamp = timestamp };
        var owner = NativeSnapshotOwner?.Invoke();
        using var height = new Pose3d(Mat3.Identity, new Vec3(0, 0, (float)size.Z * 0.5f));
        var standing = input.Compose(height); // 0x006223CC..0x00622408
        if (owner is not null)
        {
            // 0x0062240E..0x0062241E: verify MAIN, then set its parent on the product.
            // SetParent keeps the product's transform, even when MAIN has an intermediate parent.
            using var poseGate = LogCallbackDeferral.EnterGated(owner.PoseTreeGate);
            Pose3d parent = null!;
            if (owner.GetCheckedMainPose().TryGetParent(ref parent))
                using (parent) standing.SetParent(parent);
        }
        else if (RobotPoseTreeIsUnbuilt?.Invoke() == true)
            Missing("M11-062 / M12 pose records: Pose3d reparent to Robot::GetPose parent 0x00622418; tree transform unavailable");
        candidate.InitPose(standing, PoseState.Known); // InitPose before SetID: Object_-1.
        standing.Name = candidate.PoseNameNode!.Name;
        candidate.PoseNameNode.Parent = OriginNode?.Invoke(CurrentOriginId) ?? new PoseTreeNameNode(PoseOriginNames.NameOf(CurrentOriginId));
        List<ObservableObject> overlaps;
        lock (_gate) overlaps = _located.Values.Where(o => o.OriginId == CurrentOriginId && o.Family == candidate.Family && o.Type == type)
            .Where(o =>
            {
                try{return MarkerlessSameAs(o,candidate,new Vec3(size.X,size.Y,size.Z),owner is not null);}
                catch(NotSupportedException){Missing($"M11-062 overlap candidate {unchecked((int)o.ObjectId)} pose-tree comparison is unbuilt; candidate skipped");return false;}
            }).ToList();
        if (overlaps.Count != 0)
        {
            foreach (var match in overlaps) match.LastObservedTimestamp = timestamp;
            return overlaps[0]; // Host return view; native AddMarkerlessObject returns status 0.
        }
        var quad = QuadFor(candidate);
        var filter = new BlockWorldFilter();
        if (LocalizedToObjectId is not null) filter.AllowedFamilies.UnionWith(new[] { ObjectFamily.LightCube, ObjectFamily.MarkerlessObject });
        filter.Predicates.Add(o =>
        {
            try{return QuadFor(o).Intersects(quad);}
            catch(NotSupportedException){Missing($"M13-025 candidate {unchecked((int)o.ObjectId)} GetBoundingQuadXY at 0x0062255E is unbuilt for this pose; candidate skipped");return false;}
        });
        if (FindLocatedMatchingObjects(filter).Count != 0) return candidate;
        candidate.SetID();
        AddLocatedObject(candidate);
        _didObjectsChange = true;
        if (type == ObjectType.CliffDetection)
        {
            var robotPose = CurrentRobotPose?.Invoke();
            if (robotPose is { } rp)
            {
                var r = rp.Rotation;
                float nx = ((float)r[0,0]*1f + (float)r[0,1]*0f) + (float)r[0,2]*0f;
                float ny = ((float)r[1,0]*1f + (float)r[1,1]*0f) + (float)r[1,2]*0f;
                var data = new CliffMapData(new Vec2(nx,ny),timestamp); // constructor before GetBoundingQuad
                var mapQuad = QuadFor(candidate, input, 0f); // r8: input, not standing/object pose.
                if(Maps.Current is {} map)map.InsertCliff(Enumerable.Range(0, 4).Select(i => new Vec2(mapQuad[i].X, mapQuad[i].Y)).ToArray(),data);
                else Missing("M13-032 current map unavailable during robot reconstruction; cliff map insertion skipped");
            }
            else Missing("M13-030 / M11-053: Robot::GetPose 0x006225A8 current pose unavailable; cliff normal/insert skipped");
        }
        else if (type == ObjectType.ProxObstacle)
        {
            // 0x00622646..0x0062267E: root the current robot pose and rotate +X for the direction.
            if (CurrentRobotPose?.Invoke() is { } robotPose && Maps.Current is { } map)
            {
                using var rootedRobot = robotPose.GetWithRespectToRoot();
                var forward = rootedRobot.Quaternion.Rotate(new Vec3(1, 0, 0));
                var data = new ProxObstacleMapData(new Vec2(forward.X, forward.Y), timestamp);
                // 0x0062268C..0x006226C6: zero-padding quad from the supplied pose before the height lift.
                var mapQuad = QuadFor(candidate, input, 0f);
                map.InsertObject(Enumerable.Range(0, 4).Select(i => new Vec2(mapQuad[i].X, mapQuad[i].Y)).ToArray(), data);
            }
            else Missing("M13-030: robot pose or current map unavailable; skip proximity map insertion at 0x00622646..0x006226C6");
        }
        _timeOfLastChange = Math.Max(timestamp, MapLastObservedTime);
        return candidate;
    }

    internal void AddCliffFromCheckedPose(Pose3d input, uint timestamp, Action<string> missing) => AddMarkerless(input, ObjectType.CliffDetection, RobotTimestamp?.Invoke() ?? timestamp);

    private bool MarkerlessSameAs(ObservableObject existing, ObservableObject candidate, Vec3 size, bool native)
    {
        // Getter order is distance, angle, then type/family. IsSameAs overrides the getter with pi (0x40490FDB).
        var tol = new Vec3((float)size.X * 0.5f, (float)size.Y * 0.5f, (float)size.Z * 0.5f);
        _ = BitConverter.UInt32BitsToSingle(0x3F490FDB);
        if (existing.Type != candidate.Type || existing.Family != candidate.Family) return false;
        if (ReferenceEquals(existing, candidate)) return true;
        // 0x0061FD98..0x0061FDD6 gets tolerance from the existing object and compares
        // its pose to the new one. The markerless ambiguity path uses pi.
        if (native)
            return existing.NativePose.IsSameAs(candidate.NativePose,tol,Radians.Pi,out _);
        Pose3d otherInFrame = candidate.Pose;
        var parent = existing.PoseNameNode?.Parent;
        if (parent is not null && ReferenceEquals(parent,candidate.PoseNameNode))
            otherInFrame = Pose3d.Identity; // third checked frame case: temp identity, parent=other
        else if (existing.OriginId != candidate.OriginId)
        {
            if (parent is null)
                Source(EngineLogLevel.Warning, null, "Pose3d.IsSameAs.PosesHaveDifferentOrigins", "Could not get other pose w.r.t. this pose. Returning not same.");
            return false; // parented conversion failure is silent
        }
        else if (parent is null || parent.Parent is not null || RobotPoseTreeIsUnbuilt?.Invoke() == true)
        {
            // Off the production path: this non-native branch runs only with no snapshot owner (NativeSnapshotOwner is () => Engine.Robot,
            // CozmoRobot.cs). Both production callers hold that robot: the cliff insert (Sensors' cliff handler breaks unless its source owner is
            // Engine.Robot) and the unexpected-movement obstacle (ApplyNativeResponse checks Current() before AddCollisionObstacle, 0x0063E916).
            // QuadFor's throw below is unreachable there too: cubes, the charger and markerless objects always produce a quad.
            const string gap = "M11-062 / M12 pose records: IsSameAs_WithAmbiguity GetWithRespectTo 0x00846F7A..0x00846FDE; no-parent/deep-tree conversion has no checked pose-tree owner";
            Missing(gap);
            throw new NotSupportedException("MISSING: " + gap);
        }
        var a = existing.Pose.Translation; var b = otherInFrame.Translation;
        float x = (float)b.X - (float)a.X, y = (float)b.Y - (float)a.Y, z = (float)b.Z - (float)a.Z;
        float epsilon = BitConverter.UInt32BitsToSingle(0x3727C5AC);
        if (MathF.Abs((float)tol.X - (float)tol.Y) < epsilon && MathF.Abs((float)tol.X - (float)tol.Z) < epsilon)
            return (x*x + y*y) + z*z <= (float)tol.X * (float)tol.X;
        var r = existing.Pose.Rotation;
        float dx = ((float)r[0,0]*x + (float)r[1,0]*y) + (float)r[2,0]*z;
        float dy = ((float)r[0,1]*x + (float)r[1,1]*y) + (float)r[2,1]*z;
        float dz = ((float)r[0,2]*x + (float)r[1,2]*y) + (float)r[2,2]*z;
        // Native bgt rejects; NaN does not compare greater. AngleTol >= pi returns true, no ambiguity walk.
        return !(MathF.Abs(dx) > tol.X || MathF.Abs(dy) > tol.Y || MathF.Abs(dz) > tol.Z);
    }

    // 0x00622920..0x00622934 and 0x0062464C: use the object's +0x50 override on its owned pose.
    private static Quadrilateral QuadFor(ObservableObject obj,float padding) => QuadFor(obj,obj.NativePose,padding);
    private static Quadrilateral QuadFor(ObservableObject obj,Pose3d pose,float padding)
    {
        if(obj.TryObservableBoundingQuad50(pose,padding,out var quad))return quad!;
        throw new NotSupportedException("M11-088 bounding quad reached an unbound shared recipient");
    }
    private Quadrilateral QuadFor(ObservableObject obj) => QuadFor(obj,0f);

    /// <summary>The collision obstacle an unexpected movement leaves where the robot was blocked.</summary>
    public ObservableObject AddCollisionObstacle(Pose3d pose) => AddMarkerlessObject(pose, ObjectType.CollisionObstacle);

    /// <summary>LOCAL: where this stack starts numbering markerless objects, clear of the cube ids.</summary>
    public const uint FirstMarkerlessObjectId = 1000;


    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the state right after construction, for a removed robot (CB33, CC26, CC27): no objects, no connected objects, no
    /// confirmer entries. The process-wide markerless ID counter is retained. No pose event is raised. The tuning properties and
    /// subscribers are kept. The process-static ObjectID counter, unique-type map and warning cooldowns are kept too: the engine's
    /// live in .bss and outlive the Robot.
    /// </summary>
    internal void ResetToConstructed()
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate)
        {
            _located.Clear();
            _forgotten.Clear();
            _connectedObjects.Clear();
            CurrentOriginId=1;NativeOrigin=null;NativeForceFlush=null;_fixtureOrigins.Clear();
            UnbuiltBroadcastLocatedObjectStatesCalls=0;
            _confirmations.Clear();
            ClearPoseChanges();
            _appendPoseChanges = false;
            _didObjectsChange = false;
            _markerTimestamp = 0;
            _lastImageTimestamp = 0;
            _lastPlayAreaTime = 0; _timeOfLastChange = 0; SelectedObjectId = null;
            _missingPoseChangedReported = false;
            lock (_footprintUnavailableSitesReported) _footprintUnavailableSitesReported.Clear();
            Maps.Dispose();
            Maps = new SourceMapComponent(); // discard removed robot's owner; next Robot constructs its own

            _localizedTo = ObservableObject.UnassignedId;
            _movedSinceLocalized = 0;
            _robot2C0=0;_robot2C4 = 0; _robot2C5 = 0; _robot2C8 = -1.0f;
            LiftOccluderPoints = Array.Empty<Vec3>();          // the VisionComponent that held them is deleted with the Robot
        }
        if (!_deferMap) CreateLocalizedMemoryMap(1);
        Missing("M11-055 / M11-045 MapComponent destructor 0x0067DC00..0x0067DC28: recursive native teardown effects remain unread; managed owner discarded");
    }

    // BlockWorld destructor 0x0061CD78..0x0061CDB4: pose-change list then the located
    // and connected shared-object maps. The retained host facade's scalar reset comes later.
    internal void RetireLocatedStorage()
    {
        using var mutation = EnterPoseMutation();
        lock (_gate)
        {
            ClearPoseChanges();
            _located.Clear(); _forgotten.Clear(); _connectedObjects.Clear();
            NativeOrigin = null; NativeForceFlush = null; _fixtureOrigins.Clear();
        }
    }

    private static (uint Origin, int Family, int Type, int Id) KeyOf(ObservableObject o) =>
        (o.OriginId, (int)o.Family, (int)o.Type, (int)o.ObjectId);

    public IReadOnlyList<ObservableObject> LocatedObjects
    {
        get { lock (_gate) return _located.Values.Where(o => o.IsLocated).ToList(); }
    }

    /// <summary>
    /// <c>BlockWorld::GetLocatedObjectByIdHelper(id, family = -1)</c>: the object with that ID in the robot's current origin (a default
    /// filter, origin mode 0), or null. It is the walk of <see cref="FindLocatedObjectHelper"/> with the ID allowed.
    /// </summary>
    // fidelity: M11-004
    public ObservableObject? GetLocatedObjectById(uint objectId)
    {
        var o = GetLocatedObjectByIdHelper(objectId);
        return o is { IsLocated: true } ? o : null;
    }

    internal ObservableObject? GetLocatedObjectByIdHelper(uint objectId)
    {
        var f = new BlockWorldFilter();
        f.AllowedIds.Add(objectId);
        return FindLocatedObjectHelper(f, null, true);
    }

    // fidelity: M11-004 — 0x006263A4..0x00626404 adds a predicate with an initial
    // timestamp of zero. 0x0062C14A..0x0062C15C advances it on strictly newer observations.
    internal ObservableObject? FindMostRecentlyObservedObject(BlockWorldFilter filter)
    {
        uint newest = 0;
        var recent = filter.Clone();
        recent.Predicates.Add(o =>
        {
            if (o.LastObservedTimestamp <= newest) return false;
            newest = o.LastObservedTimestamp;
            return true;
        });
        return FindLocatedObjectHelper(recent, null, false);
    }

    /// <summary>Any object of the world with that ID, located or forgotten (LOCAL: the stack's own forgotten objects stay readable).</summary>
    public ObservableObject? GetObjectById(uint objectId)
    {
        if (GetLocatedObjectByIdHelper(objectId) is { } o) return o;
        lock (_gate) return _forgotten.GetValueOrDefault(objectId);
    }

    // ------------------------------------------------------------------------------------------ the filter walk

    /// <summary>
    /// <c>BlockWorld::FindLocatedObjectHelper(filter, modifyFn, returnFirstOnly)</c> 0x0061EB78 (M11-004). The filter is copied
    /// (0x0061EB94); <c>onlyLatest</c> appends the predicate <c>obj[+0x1C] == BlockWorld[+0x90]</c> (0x0061EB98..0x0061EBCE,
    /// lambda 0x00627EAA); the walk is the located map in ascending origin, family, type, ObjectID order; the origin test is by
    /// <c>originMode</c> (0 the robot's origin, 1 everything else, 2 everything, otherwise the ignore/allowed origin sets); the
    /// family, type and ID tests skip a key in the ignore set or outside a non-empty allowed set; every predicate must pass; a
    /// passing object goes to the modify function (when set) and becomes the running result, and with
    /// <paramref name="returnFirstOnly"/> the walk stops there, else the result is the LAST passing object. There is no distance or
    /// recency comparison (0x0061ED82..0x0061ED8E, 0x0061EE12..0x0061EE36, return 0x0061EF1C).
    /// </summary>
    // fidelity: M11-004
    /// <summary>An object's pose read under the world's lock, so a concurrent update is never seen half written.</summary>
    internal Pose3d PoseOf(ObservableObject o) { lock (_gate) return o.Pose; }

    public ObservableObject? FindLocatedObjectHelper(BlockWorldFilter filter, Action<ObservableObject>? modifyFn, bool returnFirstOnly)
    {
        using var frameMutation=modifyFn is not null ? EnterPoseMutation() : (FrameMutationScope?)null;
        var f = filter.Clone();
        if (f.OnlyConsiderLatestUpdate)
        {
            uint stamp = _markerTimestamp;                                         // captured at 0x0061EBA4
            f.Predicates.Add(o => o.LastObservedTimestamp == stamp);
        }
        List<KeyValuePair<(uint Origin, int Family, int Type, int Id), ObservableObject>> snapshot;
        lock (_gate) snapshot = _located.ToList();
        ObservableObject? result = null;
        uint? bucket = null; uint bucketCurrentOrigin = 0;
        foreach (var (key, obj) in snapshot)
        {
            // 61EBF0..61EC00: capture once per origin bucket, including callback changes within it.
            if (bucket != key.Origin) { bucket = key.Origin; bucketCurrentOrigin = CurrentOriginId; }
            switch (f.OriginMode)
            {
                case OriginMode.InRobotFrame: if (key.Origin != bucketCurrentOrigin) continue; break;
                case OriginMode.NotInRobotFrame: if (key.Origin == bucketCurrentOrigin) continue; break;
                case OriginMode.InAnyFrame: break;
                default:
                    if (f.IgnoreOrigins.Contains(key.Origin)) continue;
                    if (f.AllowedOrigins.Count != 0 && !f.AllowedOrigins.Contains(key.Origin)) continue;
                    break;
            }
            if (!PassesBucket(f, key.Family, key.Type)) continue;
            if (obj is null)
            {
                var origin = OriginNode?.Invoke(key.Origin)?.Name;
                if (origin is null) Behavior.SteppedBehavior.ReportMissing("M11-004/M11-066 null-slot warning origin-name input at 0x0061EDB4..0x0061EDE4 (GetOriginByID); no generated-name substitute");
                else Source(EngineLogLevel.Warning, null, "BlockWorld.FindObjectHelper.NullExistingObject",
                    $"Origin:{origin} Family:{(ObjectFamily)key.Family} Type:{CubeConnections.ObjectTypeName((ObjectType)key.Type)} ID:{key.Id} is NULL");
                continue;
            }
            if (!Passes(f, obj, key.Family, key.Type, key.Id)) continue;
            modifyFn?.Invoke(obj);
            result = obj;
            if (returnFirstOnly) break;
        }
        return result;
    }

    private static bool PassesBucket(BlockWorldFilter f, int family, int type)
    {
        if (f.IgnoreFamilies.Contains((ObjectFamily)family)) return false;
        if (f.AllowedFamilies.Count != 0 && !f.AllowedFamilies.Contains((ObjectFamily)family)) return false;
        if (f.IgnoreTypes.Contains((ObjectType)type)) return false;
        if (f.AllowedTypes.Count != 0 && !f.AllowedTypes.Contains((ObjectType)type)) return false;
        return true;
    }
    private static bool Passes(BlockWorldFilter f, ObservableObject obj, int family, int type, int id)
    {
        if (!PassesBucket(f, family, type)) return false;
        uint objId = obj.ObjectId;
        if (f.IgnoreIds.Contains(objId)) return false;
        if (f.AllowedIds.Count != 0 && !f.AllowedIds.Contains(objId)) return false;
        foreach (var p in f.Predicates) if (!p(obj)) return false;
        return true;
    }

    /// <summary><c>BlockWorld::FindLocatedMatchingObjects</c> 0x006215CC: <c>FindLocatedObjectHelper</c> with returnFirstOnly false and a modify function that appends, so the list is every passing object in ascending order (0x006215EC).</summary>
    // fidelity: M11-004
    public List<ObservableObject> FindLocatedMatchingObjects(BlockWorldFilter filter)
    {
        var list = new List<ObservableObject>();
        FindLocatedObjectHelper(filter, list.Add, false);
        return list;
    }

    /// <summary><c>BlockWorld::FindConnectedObjectHelper</c> 0x0061F078: the connected map in ascending family, type, ID order with the ID, family, type and predicate tests and no origin test; the result is the last passing object, or the first with returnFirstOnly.</summary>
    // fidelity: M11-004
    public ObservableObject? FindConnectedObjectHelper(BlockWorldFilter filter, Action<ObservableObject>? modifyFn, bool returnFirstOnly)
    {
        using var frameMutation=modifyFn is not null ? EnterPoseMutation() : (FrameMutationScope?)null;
        var f = filter.Clone(); // 61F086: copy sets, predicates and flags; no onlyLatest append here.
        List<KeyValuePair<(int Family, int Type, int Id), ObservableObject>> snapshot;
        lock (_gate) snapshot = _connectedObjects.ToList();
        ObservableObject? result = null;
        foreach (var (key, obj) in snapshot)
        {
            if (!PassesBucket(f, key.Family, key.Type)) continue;
            if (obj is null)
            {
                Source(EngineLogLevel.Warning, null, "BlockWorld.FindConnectedObjectHelper.NullObject",
                    $"Family:{(ObjectFamily)key.Family} Type:{CubeConnections.ObjectTypeName((ObjectType)key.Type)} ID:{key.Id} is NULL");
                continue;
            }
            if (!Passes(f, obj, key.Family, key.Type, key.Id)) continue;
            modifyFn?.Invoke(obj);
            result = obj;
            if (returnFirstOnly) break;
        }
        return result;
    }

    /// <summary><c>BlockWorld::GetConnectedActiveObjectByIdHelper(ObjectID)</c> 0x0061F58C: a pure lookup, <c>FindConnectedObjectHelper</c> with the ID allowed and returnFirstOnly (0x0061F61C).</summary>
    // fidelity: M11-004
    public ObservableObject? GetConnectedActiveObjectByIdHelper(uint objectId)
    {
        var f = new BlockWorldFilter();
        f.AllowedIds.Add(objectId);
        return FindConnectedObjectHelper(f, null, true);
    }

    /// <summary><c>GetConnectedActiveObjectByActiveIdHelper(activeId)</c>: the connected object whose activeID (obj+0x40) is that slot.</summary>
    // fidelity: M11-041
    public ObservableObject? GetConnectedActiveObjectByActiveIdHelper(int activeId)
    {
        var f = new BlockWorldFilter();
        f.Predicates.Add(o => o.ActiveId == activeId);
        return FindConnectedObjectHelper(f, null, true);
    }

    /// <summary>The ObjectID the connected object in radio slot <paramref name="activeId"/> has, or null when the slot is empty.</summary>
    public uint? ConnectedObjectIdForActiveId(uint activeId) =>
        activeId > int.MaxValue ? null : GetConnectedActiveObjectByActiveIdHelper((int)activeId)?.ObjectId;

    /// <summary>The connected objects, ascending family, type, ID.</summary>
    public IReadOnlyList<ObservableObject> ConnectedObjects { get { lock (_gate) return _connectedObjects.Values.ToList(); } }

    private BlockWorldFilter FamilyTypeFilter(ObservableObject o, OriginMode mode = OriginMode.InRobotFrame)
    {
        var f = new BlockWorldFilter { OriginMode = mode };
        f.AllowedFamilies.Add(o.Family);
        f.AllowedTypes.Add(o.Type);
        return f;
    }

    // ------------------------------------------------------------------------------------- the frame sequence

    /// <summary>
    /// <c>BlockWorld::UpdateObservedMarkers</c> 0x00624EE8 (M11-037): the per-frame sequence. <paramref name="camera"/>
    /// is the camera at the frame's timestamp and <paramref name="pd"/> the robot state paired with it.
    ///
    /// The prologue clears the PoseChange list and sets this+0x74 (0x00624F74..0x00624F7E); the play-area-size event that also runs
    /// there belongs to the map (M13) and is not built. An EMPTY list sets this+0x90 to 0 and, only when the last image timestamp is
    /// not 0, clears the occluders, adds the lift occluder and runs CheckForUnobservedObjects, then falls into the tail
    /// (0x00625020..0x00625052); it never creates objects and never updates stacked poses. A non-empty list sets this+0x90 to the first
    /// marker's timestamp, clears the occluders, adds the lift occluder, clears this+0x54, creates the objects, adds and updates them,
    /// and only when both succeed (r7 == 1, 0x006250C0) runs CheckForUnobservedObjects and UpdatePoseOfStackedObjects; a failure
    /// returns without the tail and leaves this+0x74 set. The tail clears this+0x74, runs the collision dirty pass,
    /// <c>BlockConfigurationManager::Update</c> (0x0062520C) and <c>UpdateMarkerlessObjects</c> (0x0062521A).
    /// </summary>
    // fidelity: M11-036, M11-037, M11-006, M11-010
    public BlockWorldFrameResult UpdateObservedMarkers(IReadOnlyList<ObservedMarker> markers, CameraModel camera, uint timestamp, VisionPoseData pd, Func<uint,bool>? worldRotatingGate=null)
    {
        return UpdateObservedMarkers(markers,camera,timestamp,pd,worldRotatingGate,null,null);
    }
    internal BlockWorldFrameResult UpdateObservedMarkers(IReadOnlyList<ObservedMarker> markers, CameraModel camera, uint timestamp, VisionPoseData pd, Func<uint,bool>? worldRotatingGate, Action<ObservableObject,NativeObservedObject>? nativeObjectReport, Func<uint,Pose3d?>? nativeComputedPose=null, Func<uint,bool>? nativeCameraMovingAt=null)
    {
        using var frameMutation=EnterPoseMutation();return UpdateObservedMarkersInFrame(markers,camera,timestamp,pd,worldRotatingGate,nativeObjectReport,nativeComputedPose,nativeCameraMovingAt);
    }
    private BlockWorldFrameResult UpdateObservedMarkersInFrame(IReadOnlyList<ObservedMarker> markers, CameraModel camera, uint timestamp, VisionPoseData pd, Func<uint,bool>? worldRotatingGate, Action<ObservableObject,NativeObservedObject>? nativeObjectReport, Func<uint,Pose3d?>? nativeComputedPose, Func<uint,bool>? nativeCameraMovingAt)
    {
        _missingPoseChangedReported = false;
        // fidelity: M11-064 — event precedes queue clear; float unordered skips.
        float now = (float)(BaseStationSeconds?.Invoke() ?? Environment.TickCount64 * 0.001);
        if (_lastPlayAreaTime + 60f < now)
        {
            _lastPlayAreaTime = now;
            // 0x00624F2A..0x00624F4E: this value is used only by sEventF here, with empty
            // metadata. The remaining map producer gaps are owned by the map, not this log.
            if (Maps.Current is { } map)
                Source(EngineLogLevel.Event, null, "robot.play_area_size", LibcxxPrintf.FormatFixedDouble(map.ExploredRegionAreaM2, 2));
            else
                EmitPublicLog("M1-034/M13-031: skipped robot.play_area_size null map virtual call at 0x00624F2E..0x00624F32");
        }
        // Robot::GetLastImageTimeStamp: the empty-list branch (0x00625028), UpdatePoseOfStackedObjects and UpdateMarkerlessObjects (0x0062521A) use it
        uint lastImage = LastImageTimestamp?.Invoke() ?? timestamp;
        lock (_gate) { ClearPoseChanges(); _appendPoseChanges = true; _lastImageTimestamp = lastImage; }
        var observations = new List<ObjectObservation>();
        var forgotten = new List<ObservableObject>();
        bool r7 = true;
        uint resultStatus = 0;
        if (markers.Count == 0)
        {
            _markerTimestamp = 0;                                                  // 0x00625024
            if (lastImage != 0)                                                    // 0x00625030
            {
                camera.Occluders.Clear();                                          // 0x0062503A
                AddLiftOccluder(camera, pd);                                       // 0x00625046
                forgotten.AddRange(CheckForUnobservedObjects(camera, lastImage, pd.Moving, pd.RotatingTooFast, worldRotatingGate, nativeComputedPose is not null));   // 0x0062504E
            }
        }
        else
        {
            uint ts = markers[0].Timestamp;                                        // 0x00624F8C
            _markerTimestamp = ts;                                                 // 0x00624F8E
            camera.Occluders.Clear();                                              // 0x00624F98
            AddLiftOccluder(camera, pd);                                           // 0x00624FA4
            _didObjectsChange = false;                                             // 0x00624FAC
            var instances = CreateObjectsFromMarkers(markers, camera, pd, nativeComputedPose);             // 0x00624FC4 (always succeeds, 0x00625616)
            uint status = AddAndUpdateObjects(instances, camera, ts, pd, observations,nativeObjectReport,nativeComputedPose,nativeCameraMovingAt,markers);   // 0x0062505A
            if (status != 0)
            {
                Source(EngineLogLevel.Error, null, "BlockWorld.UpdateObservedMarkers.AddAndUpdateFailed", "");
                EngineErrorState.StoreAndMaybeBreak();
                resultStatus = status;
                r7 = false;
            }
            if (r7)
            {
                forgotten.AddRange(CheckForUnobservedObjects(camera, ts, pd.Moving, pd.RotatingTooFast, worldRotatingGate, nativeComputedPose is not null));   // 0x006250CA
                UpdatePoseOfStackedObjects();                                      // 0x006250D0
            }
        }
        if (!r7) return new BlockWorldFrameResult(observations, forgotten) { Status = resultStatus };       // 0x00625220: the error return skips the tail
        lock (_gate) _appendPoseChanges = false;                                   // 0x006250D8
        CollisionDirtyPass();
        NativeConfigurations?.Update();                                           // 0x0062520C: actual native producer first.
        BlockConfigurationManagerUpdate?.Invoke();                                 // Separate public host extension, D1.
        UpdateMarkerlessObjects(lastImage, pd.RobotPose);                          // 0x0062521A
        return new BlockWorldFrameResult(observations, forgotten);
    }

    /// <summary>
    /// The tail's dirty pass (0x006250E8..0x0062519C): <c>FindLocatedObjectHelper</c> with the default filter, the predicate
    /// <c>BlockWorld::CheckForCollisionWithRobot</c> 0x0062593C and the modify function <c>MarkObjectDirty(obj, true)</c>
    /// at 0x0062B6DE. DockingComponent+4 skips the pass while picking or placing (0x006250DC..0x006250E4).
    /// </summary>
    // fidelity: M11-037, M11-042
    private void CollisionDirtyPass()
    {
        if (PickingOrPlacing?.Invoke() == true) return;
        if (NativeSnapshotOwner?.Invoke() is not { Lifetime.Destroying: false } owner)
        {
            UnbuiltCollisionDirtyPassRuns++;
            if (NativeSnapshotOwner is not null)
                Missing("M11-037 CheckForCollisionWithRobot 0x0062593C: native Robot/world pose owner unavailable");
            return;
        }
        var filter = new BlockWorldFilter();
        filter.Predicates.Add(obj => CheckForCollisionWithRobot(obj, owner));
        FindLocatedObjectHelper(filter, obj => MarkObjectDirty(obj, true), false);
    }

    /// <summary>How many frames reached the collision dirty pass without a bound native robot.</summary>
    public int UnbuiltCollisionDirtyPassRuns { get; private set; }

    private bool CheckForCollisionWithRobot(ObservableObject obj, EngineRobot owner)
    {
        // ObservableObject +0x58 excludes Charger (0x004EA67E) and MarkerlessObject (0x00502DD4).
        // ActiveCube returns zero at 0x004E02AA. SDK/custom and app play pieces are outside this world.
        if (!CubeGeometry.IsCube(obj.Type) || obj.LastObservedTimestamp >= _lastImageTimestamp ||
            obj.PoseState != PoseState.Known || Carrying(obj.ObjectId) || DockingObjectId?.Invoke() == obj.ObjectId)
            return false;

        var origin = owner.GetNativeOrigin(owner.CurrentOriginId);
        using var objectInWorld = new Pose3d("");
        var typeName = CubeConnections.ObjectTypeName(obj.Type);
        int objectId = unchecked((int)obj.ObjectId);
        if (!obj.NativePose.TryWithRespectTo(origin, objectInWorld))
        {
            using var root = obj.NativePose.FindRoot();
            Source(EngineLogLevel.Warning, null, "BlockWorld.CheckForCollisionWithRobot.BadOrigin",
                $"Could not get {typeName} {objectId} pose (origin: {root.Name}) w.r.t. robot origin ({origin.Name})");
            return false;
        }

        using var objectAtRoot = obj.NativePose.GetWithRespectToRoot(); // 0x006259EA -> 0x004DF628.
        float halfHeight = (float)CubeGeometry.DimInParentFrameZ(obj, objectAtRoot.Rotation) * 0.5f;
        var robotPose = owner.GetCheckedMainPose(); // 0x00625A18
        float robotZ = (float)robotPose.Translation.Z;
        float z = (float)objectInWorld.Translation.Z;
        if (!(z >= robotZ - halfHeight && z <= halfHeight + (robotZ + 67.7f))) return false;
        if (!obj.TryObservableBoundingQuad50(objectInWorld, 0f, out var objectQuad)) return false;

        using var robotQuadPose = owner.GetCheckedMainPose().GetWithRespectToRoot(); // 0x00625A6A..0x00625A82.
        var robotQuad = ObjectFootprint.RobotBoundingQuadXY(robotQuadPose, -10f);
        if (!robotQuad.Intersects(objectQuad!)) return false;

        Source(EngineLogLevel.Info, "BlockWorld", "BlockWorld.CheckForCollisionWithRobot.ObjectRobotIntersection",
            $"Marking object {typeName} {objectId} as 'dirty', because it intersects robot {owner.NativeRobotId}'s bounding quad.");
        return true;
    }

    /// <summary>
    /// <c>BlockConfigurationManager::Update(Robot)</c> 0x616D7C (C3.2/Q2.2). The engine gates it on
    /// <c>[this+0x24]</c>/<c>[this+0xc]</c> and <c>DidAnyObjectsMovePastThreshold</c>, then runs
    /// <c>UpdateAllBlockConfigs</c>, <c>PruneFullPyramids</c>, <c>UpdateLastConfigCheckBlockPoses</c> and
    /// <c>NotifyBroadcasterOfConfigurationManagerUpdate</c>. The gate's inputs (the ids <c>SetObjectPoseChanged</c> collects, the
    /// forced flag) are the manager's; this stack's <c>BlockConfigurationManager.Update()</c> is hooked here (M12 sets it) and is
    /// gated on pending IDs, force and movement.
    /// </summary>
    // fidelity: M11-037
    public Action? BlockConfigurationManagerUpdate { get; set; }

    // -------------------------------------------------------------------------------- CreateObjectsFromMarkers

    /// <summary>
    /// <c>ObservableObjectLibrary::CreateObjectsFromMarkers</c> 0x0062539C: one candidate pose per marker, grouped and clustered by
    /// object type; each cluster becomes an instance, a fresh <c>Clone</c> of the library prototype (ObjectID -1, ActiveID -1,
    /// FactoryID 0), its pose clamped flat by <see cref="CreationFlatClampAngleRad"/> when it is active, <c>InitPose(pose, Dirty)</c>
    /// (0x0062554E..0x00625582), and the first marker's timestamp at +0x1C (0x006255AC). The instances are ordered by the squared
    /// distance of the cluster pose from the world origin, nearest first, ties in creation order (the multimap at 0x006255B2..0x006255BA).
    /// </summary>
    // fidelity: M11-006, M11-013
    internal static Pose3d CreateObservedCameraChild(CameraModel camera,Pose3d objectInCamera)
        // 85D902/85D90C retains the camera as the solved object's immediate parent.
        // Parentless public camera inputs retain their existing flat specification adapter.
        =>camera.Pose.HasParent?new Pose3d(objectInCamera.Transform,parent:camera.Pose):camera.Pose.Compose(objectInCamera);
    internal static (Pose3d RootPose,float Key) PrepareObservedCluster(Pose3d cluster)
    {
        var t=cluster.Translation;float x=(float)t.X,y=(float)t.Y,z=(float)t.Z;
        float key=x*x;key=key+y*y;key=key+z*z; //62551A..53E: ORIGINAL local cluster, before root conversion.
        return(cluster.GetWithRespectToRoot(),key);
    }
    private List<ObservableObject> CreateObjectsFromMarkers(IReadOnlyList<ObservedMarker> markers, CameraModel camera, VisionPoseData pd, Func<uint,Pose3d?>? nativeComputedPose)
    {
        var made = new List<(double Key, ObservableObject Instance)>();
        // one candidate pose per marker, grouped by object type
        var candidates = new List<(ObjectType Type, KnownMarker Known, ObservedMarker Seen, Pose3d World, double Rms)>();
        foreach (var seen in markers)
        {
            var lk=CubeGeometry.LookupMarker(seen.Code);
            if(lk is null)
            {
                var owner=NativeSnapshotOwner?.Invoke();
                if(owner is null||!owner.Engine.Options.C2.CustomObjects||owner.Lifetime.Destroying)continue;
                var definition=owner.C2CustomObjectDefinitions.FirstOrDefault(d=>d.Markers.Contains(seen.Code));
                if(definition is null)continue;
                // Repeated cube/wall patterns have ambiguous physical orientation.
                // For C2 observations choose the most upright pose; break ties
                // with the existing pose (if any), not an invented distinct identity.
                var solved=definition.MakeMarkers().Where(m=>m.Code==seen.Code).SelectMany(m=>
                {
                    // C2 grip-face orientation: preserve the native front-face
                    // normal/centre (Block 0x004E54EA, CustomObject AddFace
                    // 0x004EFBAC..0x004EFE06). An upside-down print on the
                    // same face is a half-turn of the canonical corner order
                    // 0x004DD7D8, not a different physical grip face.
                    var choices=definition is {ValidGrip:true,Markers.Length:1}
                        ? new[]{seen,seen with {Corners=[seen.Corners[3],seen.Corners[2],seen.Corners[1],seen.Corners[0]]}} : new[]{seen};
                    return choices.Select(s=>(Known:m,Seen:s,Solve:PoseEstimation.Solve(camera,m.CornersOnObject(),s.Corners)));
                })
                    .Where(x=>x.Solve is not null&&x.Solve.RmsReprojectionPx<=MaxReprojectionRmsPx).ToArray();
                if(solved.Length==0)continue;
                var previous=FindLocatedMatchingObjects(new BlockWorldFilter{AllowedTypes={definition.Type}}).FirstOrDefault();
                var ranked=solved.Select(x=>
                {
                    var world=CreateObservedCameraChild(camera,x.Solve!.ObjectInCamera);
                    using var root=world.GetWithRespectToRoot();
                    return (x.Known,x.Seen,x.Solve,World:world,Upright:Math.Round((root.Rotation*new Vec3(0,0,1)).Z,3),
                        Turn:previous is null?0:root.Rotation.AngularDistance(previous.Pose.Rotation));
                }).OrderByDescending(x=>x.Upright).ThenBy(x=>x.Turn).ToArray();
                var selected=ranked[0];
                foreach(var other in ranked.Skip(1))other.World.Dispose();
                candidates.Add((definition.Type,selected.Known,selected.Seen,selected.World,selected.Solve!.RmsReprojectionPx));
                continue;
            }
            var (type, known) = lk.Value;
            var res = PoseEstimation.Solve(camera, known.CornersOnObject(), seen.Corners);
            if (res is null) { EmitPublicLog($"marker {seen.Code}: pose solve failed"); continue; }
            // fidelity: M11-100 (no engine counterpart: ComputePossiblePoses 0x008769F0 has no residual test)
            if (res.RmsReprojectionPx > MaxReprojectionRmsPx) { EmitPublicLog($"marker {seen.Code}: reprojection {res.RmsReprojectionPx:F1} px too large"); continue; }
            var world = CreateObservedCameraChild(camera,res.ObjectInCamera);
            candidates.Add((type, known, seen, world, res.RmsReprojectionPx));
        }

        foreach (var group in candidates.GroupBy(c => c.Type))
        {
            // cluster the per-marker poses of this type; each cluster is one physical object
            var remaining = group.OrderByDescending(c => QuadArea(c.Seen.Corners)).ToList();
            while (remaining.Count > 0)
            {
                var seed = remaining[0];
                var cluster = remaining.Where(c => c.World.IsSameAs(seed.World, ClusterDistanceMm, ClusterAngleRad)).ToList();
                foreach (var c in cluster) remaining.Remove(c);
                var pose = seed.World; double rms = seed.Rms;
                if (cluster.Count > 1)
                {
                    // refine with every corner of every marker in the cluster
                    var obj = cluster.SelectMany(c => c.Known.CornersOnObject()).ToList();
                    var img = cluster.SelectMany(c => c.Seen.Corners).ToList();
                    var joint = PoseEstimation.Solve(camera, obj, img);
                    if (joint is not null && joint.RmsReprojectionPx <= MaxReprojectionRmsPx * 2) { pose = CreateObservedCameraChild(camera,joint.ObjectInCamera); rms = joint.RmsReprojectionPx; }
                }
                var seenMarkers = cluster.Select(c => c.Seen).ToList();
                var customDefinition=NativeSnapshotOwner?.Invoke()?.C2CustomObjectDefinitions.FirstOrDefault(d=>d.Type==group.Key);
                var instance=customDefinition is {} custom?ObservableObject.FromCustomDefinition(custom):new ObservableObject(group.Key,CubeGeometry.MarkersFor(group.Key));
                instance.OriginId=CurrentOriginId;instance.PoseWorld=this;
                instance.InitializeNativeMarkerTimes();
                // 625540/44 -> 4DF628: preserve all camera/history ancestors until this source root-conversion boundary.
                var prepared=PrepareObservedCluster(pose);
                using var rootPose=prepared.RootPose;
                double key=prepared.Key;
                // Native cube symmetry 0x004EF904..0x004EF9BA; the C2
                // representation selects an equivalent upright rotation after
                // solve/cluster, without changing the measured centre.
                var priorCube=customDefinition is {Kind:"cube",Pickable:false}
                    ? FindLocatedMatchingObjects(new BlockWorldFilter{AllowedTypes={group.Key}}).FirstOrDefault():null;
                using var uprightCube=customDefinition is {Kind:"cube",Pickable:false}
                    ? new Pose3d(CustomObjectDefinition.UprightCubeRotation(rootPose.Quaternion,priorCube?.Pose.Quaternion),
                        rootPose.Translation,parent:GetNativeOrigin(CurrentOriginId)):null;
                // C2: the operator fixes charger on the floor. Constrain the
                // root observation before either InitPose or the confirmer can consume it.
                var flatOwner = instance.Type==ObjectType.Charger_Basic ? NativeSnapshotOwner?.Invoke() : null;
                bool constrain = flatOwner?.Engine.Options.C2.ChargerFlat==true;
                using var chargerFlat = constrain
                    ? C2FlattenObservedCharger(flatOwner!,rootPose,seenMarkers[0].Timestamp,pd,nativeComputedPose,camera,seed.Known,seed.Seen) : null;
                if(constrain && (chargerFlat is null || flatOwner!.Lifetime.Destroying || !ReferenceEquals(NativeSnapshotOwner?.Invoke(),flatOwner)))
                    continue; // no historical ground plane or planar normal: do not store a guessed pose.
                var placed = chargerFlat ?? uprightCube ?? (instance.IsActive ? ClampPoseToFlat(rootPose, CreationFlatClampAngleRad) : rootPose);   // 0x00625578
                // The solver/clamp adapter returns root-relative coordinates; bind the existing native origin owner.
                // Native CreateObjectsFromMarkers passes an origin-parented pose to InitPose (0x00625578..0x00625580).
                if(!placed.HasParent)placed.SetParent(GetNativeOrigin(CurrentOriginId));
                instance.SetPose(placed, -1.0, PoseState.Dirty);                                            // InitPose 0x00625580
                foreach (var seen in seenMarkers)
                    instance.SetMarkerAsObserved(seen, seenMarkers[0].Timestamp, BitConverter.UInt32BitsToSingle(0x3DCCCCCD), camera,
                        PublicSafeSourceSink, MarkerCodeNameInput, chargerFlat is null?null:rootPose); // setup0x0062559C, call0x006255A0
                instance.LastObservedTimestamp = seenMarkers[0].Timestamp;                                   // 0x006255AC, after marker stores
                instance.LastObservedMarkers = seenMarkers.Select(s => s.Code).ToList();
                var xs = seenMarkers.SelectMany(s => s.Corners).Select(p => p.X).ToList();
                var ys = seenMarkers.SelectMany(s => s.Corners).Select(p => p.Y).ToList();
                instance.LastImageRect = (xs.Min(), ys.Min(), xs.Max() - xs.Min(), ys.Max() - ys.Min());
                instance.LastReprojectionRmsPx = rms;
                made.Add((key, instance));
            }
        }
        // multimap<float, ObservableObject*>: ascending key, an equal key goes after the ones already there
        var ordered = new List<(double Key, ObservableObject Instance)>();
        foreach (var m in made)
        {
            int i = ordered.Count;
            while (i > 0 && ordered[i - 1].Key > m.Key) i--;
            ordered.Insert(i, m);
        }
        return ordered.Select(o => o.Instance).ToList();
    }

    // -------------------------------------------------------------------------------- AddAndUpdateObjects

    /// <summary>
    /// <c>BlockWorld::AddAndUpdateObjects</c> 0x00620AD4 (M11-013, M11-004, M11-007, M11-044), per instance, nearest first. A
    /// <see cref="PotentialObjectsForLocalizingTo"/> is made first (0x00620B0C); then for each instance:
    /// <list type="number">
    /// <item>dist is the 3-D norm of the vector from the robot's CURRENT pose (<c>Robot::GetPose()</c>, 0x00620BE2) to the instance's pose (0x00620BD4..0x00620C34);</item>
    /// <item><c>IsObjectConfirmedAtObservedPose(instance, &amp;match)</c>; the instance's ObjectID is the match's when there is one, else
    ///   <c>SetID()</c> (0x00620C40..0x00620C5A), whether or not the pose was confirmed;</item>
    /// <item>when confirmed the Insert flag is 0 and <c>AddVisualObservation</c> is skipped; when not:
    ///   <c>AddVisualObservation(instance, GetLocatedObjectByIdHelper(id), WasCameraMoving(ts), dist)</c>; a false return drops the instance with the
    ///   NonConfirmingObservation log (0x00620C5C..0x00620D86); a true one makes the flag 1;</item>
    /// <item>an active instance with no connected counterpart (by ObjectID) warns at most once per 10 s and CONTINUES (0x00620DF0..0x00620EDE);</item>
    /// <item>the located object is found (a unique type: every located object of the type, a carried one in the current origin drops the observation, the one in the
    ///   current origin is used; else by ID) or the observation is skipped with an error (0x00620EDE..0x00621282);</item>
    /// <item>the located object takes the instance's timestamp and the marker observation times (0x00621146..0x0062114A);
    ///   <c>Insert(instance, located, dist, flag)</c> and, when it returns 1, <c>Insert(instance, other, dist, true)</c> for every other origin's object in ascending
    ///   origin order (0x0062115E..0x006211A4);</item>
    /// <item>one occluder per observed marker, the RobotObservedObject broadcast, this+0x54 = 1 and this+0x58 = (u32)fmax((double)ts, MemoryMap.vt+0x38())
    ///   (0x006211A6..0x00621214).</item>
    /// </list>
    /// After the loop <c>LocalizeRobot</c> runs and its result is the return (0x00621304, 0x00621320). <c>Robot::LocalizeToObject</c>'s same-origin path and
    /// its cross-origin branch (<c>Rejigger</c>, 0x00515854..0x005159B2) are built.
    /// </summary>
    // fidelity: M11-013, M11-004, M11-007, M11-044
    private uint AddAndUpdateObjects(List<ObservableObject> instances, CameraModel camera, uint timestamp, VisionPoseData pd, List<ObjectObservation> observations, Action<ObservableObject,NativeObservedObject>? nativeObjectReport, Func<uint,Pose3d?>? nativeComputedPose, Func<uint,bool>? nativeCameraMovingAt,IReadOnlyList<ObservedMarker> observedMarkers)
    {
        var c2Owner = NativeSnapshotOwner?.Invoke();
        // C2 prepass uses the previous located anchor before the native confirmer can update it.
        bool chargerCorrected = c2Owner is { } chargerOwner && chargerOwner.Engine.Options.C2.ChargerLocalize &&
            C2LocalizeChargerFrame(chargerOwner, instances, pd.CameraMoving, nativeCameraMovingAt, camera);
        var robotPos = (CurrentRobotPose?.Invoke() ?? pd.RobotPose).Translation;
        var potentials = new PotentialObjectsForLocalizingTo(this,nativeComputedPose,nativeCameraMovingAt); // 0x00620B0C
        foreach (var instance in instances)
        {
            float dx = (float)(instance.Pose.Translation.X - robotPos.X);
            float dy = (float)(instance.Pose.Translation.Y - robotPos.Y);
            float dz = (float)(instance.Pose.Translation.Z - robotPos.Z);
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);                  // 0x00620BF4..0x00620C18

            bool confirmed = IsObjectConfirmedAtObservedPose(instance, out var match);
            // C2 accepted the fixed matched charger before confirmation; do
            // not let this frame's native discarded-observation path re-pose
            // or dirty our localization anchor. Other objects run normally.
            bool correctedCharger = chargerCorrected && instance.Type==ObjectType.Charger_Basic &&
                match is {PoseState:PoseState.Known} && match.OriginId==CurrentOriginId;
            if(correctedCharger)confirmed=true;
            if (match is not null) instance.ObjectId = match.ObjectId;
            // C2 keeps only the charger ID, not the old confirmation/pose. Native ID
            // selection for all other types is unchanged (0x00620C4E..0x00620C5A).
            else if(instance.Type==ObjectType.Charger_Basic && c2Owner?.Engine.Options.C2.MapFreshOrigin==true && c2Owner.C2FreshChargerId is uint preserved)
                instance.ObjectId=preserved;
            else instance.SetID();

            var before = GetLocatedObjectByIdHelper(instance.ObjectId);
            var prevPose = before?.Pose ?? Pose3d.Identity;
            var prevState = before?.PoseState ?? PoseState.Unknown;
            bool flag = false;                                                     // [sp+0x20]
            if (!confirmed)
            {
                var existing = before;                                             // GetLocatedObjectByIdHelper(id, -1)
                // 0x00620C7E queries raw history at this observation's time while the result is committed.
                bool wasMoving = nativeCameraMovingAt?.Invoke(instance.LastObservedTimestamp) ?? pd.CameraMoving;
                if (!AddVisualObservation(instance, existing, wasMoving, dist))
                {
                    EmitPublicLog($"BlockWorld.AddAndUpdateObjects.NonConfirmingObservation: Added non-confirming visual observation for {(int)instance.ObjectId}");
                    continue;
                }
                flag = true;
            }

            if (instance.IsActive) WarnIfNotConnected(instance);                   // 0x00620DF0..0x00620EDE

            var located = FindLocatedForObserved(instance, out var byOrigin, out bool drop);
            if (drop || located is null) continue;

            located.LastObservedTimestamp = instance.LastObservedTimestamp;        // 0x00621146
            UpdateMarkerObservationTimes(located, instance);                       // 0x0062114A
            // C2:charger-memory samples this accepted observation, before localization
            // combines it with another origin. The native object path is left intact.
            if (instance.Type==ObjectType.Charger_Basic && c2Owner is { } memoryOwner &&
                memoryOwner.Engine.Options.C2.ChargerMemory && ReferenceEquals(NativeSnapshotOwner?.Invoke(),memoryOwner) &&
                nativeComputedPose?.Invoke(instance.LastObservedTimestamp) is { } robotAtSighting)
                // The public VisionPoseData facade is flat; the existing keyed
                // native history supplier retains the actual observation origin.
                {
                    var marker=observedMarkers.FirstOrDefault(m=>m.Code==ChargerGeometry.Markers[0].Code && m.Timestamp==instance.LastObservedTimestamp);
                    memoryOwner.Engine.C2ChargerMemory.Observe(memoryOwner,instance,located.ObjectId,robotAtSighting,
                        marker is null ? null : C2ChargerMemory.MarkerLooksSquare(marker,camera.Calibration));
                }
            if (c2Owner is { } roomOwner && (roomOwner.Engine.Options.C2.MapReanchor || roomOwner.Engine.Options.C2.MapFreshOrigin))
                roomOwner.Engine.RoomMap.Observe(roomOwner, instance, located);
            if (c2Owner is { } anchorOwner && before is null && instance.Type==ObjectType.Charger_Basic &&
                anchorOwner.Engine.Options.C2.ChargerLocalize)
                C2EstablishChargerAnchor(anchorOwner,located,pd.CameraMoving,nativeCameraMovingAt);
            if(instance.Type==ObjectType.Charger_Basic && c2Owner is {} learnedOwner && learnedOwner.Engine.Options.C2.SurfaceBoundary)
                learnedOwner.Engine.SurfaceBoundary.ObserveChargerForLearning(learnedOwner,this);
            if (!correctedCharger && potentials.Insert(instance, located, dist, flag, pd.CameraMoving) == 1)   // 0x0062115E
                foreach (var kv in byOrigin.OrderBy(k => k.Key))
                    if (!ReferenceEquals(kv.Value, located)) potentials.Insert(instance, kv.Value, dist, true, pd.CameraMoving);   // 0x00621182
            AddObservedMarkerOccluders(camera, located, instance.LastObservedMarkers);   // 0x006211CC
            var observation = new ObjectObservation(located, timestamp, located.LastObservedMarkers, prevPose, prevState, before is null, located.LastReprojectionRmsPx);
            EmitPublicLog($"{(before is null ? "new" : "seen")} {located} via {string.Join(",", located.LastObservedMarkers)} rms={located.LastReprojectionRmsPx:F2}px");
            observations.Add(observation);
            if(c2Owner is {} customOwner && located.CustomDefinition is not null)
                customOwner.C2ObserveCustom(located);
            if(!(located.IsActive&&located.Family==(ObjectFamily)2&&!CubeGeometry.IsCube(located.Type)))
            {
                var prefix=new NativeObservedObject(located.LastObservedTimestamp,(uint)located.Family,(uint)located.Type,located.ObjectId);
                // 0x006211DC calls the common broadcast. The charger's family skips only the top-marker path at 0x0061FF30.
                if (nativeObjectReport is not null && (CubeGeometry.IsCube(located.Type) || located.Type == ObjectType.Charger_Basic || located.CustomDefinition is not null))
                    nativeObjectReport(located, prefix);
                else NativeObjectObserved?.Invoke(prefix);
            }
            else Source(EngineLogLevel.Error,null,"BlockWorld.BroadcastObjectObservation.InvalidActiveCube","Active family2 object is not an ActiveCube");
            DeliverPublic(ObjectObserved,observation);                                   // BroadcastObjectObservation 0x0061FED8 (0x006211DC)
            _didObjectsChange = true;                                              // 0x006211E6
            _timeOfLastChange = Math.Max(timestamp, MapLastObservedTime);   // 0x00621214: AddAndUpdateObjects's own ts argument (0x00620B9C)
        }
        uint localization=LocalizeRobotResultForTest?.Invoke() ?? potentials.LocalizeRobot(); // 0x00621304
        // Anchor only from an accepted fresh, current-origin charger after native localization.
        if(c2Owner is {} surfaceOwner && surfaceOwner.Engine.Options.C2.SurfaceBoundary &&
            observations.Any(o=>o.Object.Type==ObjectType.Charger_Basic))surfaceOwner.Engine.SurfaceBoundary.Status(surfaceOwner,this);
        return localization;
    }

    /// <summary>OV10 O4: positional unsigned-max merge; object timestamp is the preceding plain store.</summary>
    // fidelity: M11-013
    internal static void UpdateMarkerObservationTimes(ObservableObject located, ObservableObject instance)
    {
        int count=Math.Min(located.Markers.Count,instance.Markers.Count);
        if(located.Markers.Take(count).Any(m=>!m.LastObservedTimestamp.HasValue) || instance.Markers.Take(count).Any(m=>!m.LastObservedTimestamp.HasValue))
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-013 UpdateMarkerObservationTimes 0x00876CB4/0x00876CB6: unmatched-marker constructor defaults or native pose binding have not supplied all timestamp inputs; merge unit skipped, prior times retained");
        else for (int i=0;i<count;++i)
            located.Markers[i].LastObservedTimestamp=Math.Max(located.Markers[i].LastObservedTimestamp!.Value,instance.Markers[i].LastObservedTimestamp!.Value);
    }

    /// <summary>
    /// One occluder per observed marker, its projected quad at its depth (<c>AddAndUpdateObjects</c> 0x006211CC), so the next object's
    /// visibility test knows what the camera could actually see through.
    /// </summary>
    // fidelity: M11-010
    private static void AddObservedMarkerOccluders(CameraModel camera, ObservableObject located, IReadOnlyList<MarkerType> observed)
    {
        foreach (var m in located.Markers)
        {
            if (!observed.Contains(m.Code)) continue;
            var world = m.CornersInWorld(located.Pose);
            var px = new Vec2[4];
            double depth = 0;
            bool ok = true;
            for (int i = 0; i < 4 && ok; i++)
            {
                var p = camera.Project(world[i]);
                if (p is null) { ok = false; break; }
                px[i] = p.Value;
                depth += camera.ToCamera(world[i]).Z;
            }
            if (ok) camera.Occluders.Add(new[] { px[0], px[2], px[3], px[1] }, depth / 4);
        }
    }

    /// <summary>
    /// M11-004 / M11-013: the connected-counterpart check at 0x00620DF0..0x00620EDE. Only an active instance gets it. The static
    /// <c>unordered_map&lt;int,float&gt;</c> is read at the instance's ObjectID (an absent key inserts 0.0); when now is before the entry
    /// nothing more happens; otherwise <c>GetConnectedActiveObjectByIdHelper(ObjectID)</c> runs and a null result warns "Observed active
    /// object of type %s but it's not connected. Is the battery plugged in?" and stores now + 10.0. Either way the observation goes on.
    /// <c>now</c> is <c>BaseStationTimer::GetCurrentTimeInSeconds()</c> (0x00620E42..0x00620E5E), the engine's wall clock in seconds, read through
    /// <see cref="BaseStationSeconds"/>, not the frame's timestamp.
    /// </summary>
    // fidelity: M11-013, M11-004
    private void WarnIfNotConnected(ObservableObject instance)
    {
        double now = BaseStationSeconds?.Invoke() ?? Environment.TickCount64 / 1000.0;
        int key = (int)instance.ObjectId;
        float until;
        lock (s_unconnectedWarnGate)
        {
            if (!s_unconnectedWarnUntil.TryGetValue(key, out until)) s_unconnectedWarnUntil[key] = until = 0f;   // operator[] inserts 0.0
        }
        if (now < until) return;                                                   // 0x00620E66..0x00620E6E
        if (GetConnectedActiveObjectByIdHelper(instance.ObjectId) is not null) return;   // 0x00620E78
        lock (s_unconnectedWarnGate) s_unconnectedWarnUntil[key] = (float)(now + UnconnectedWarnCooldownSec);   // 0x00620ED6..0x00620EDA
        EmitPublicLog($"Observed active object of type {instance.Type} but it's not connected. Is the battery plugged in?");
    }

    /// <summary>
    /// The located object <c>AddAndUpdateObjects</c> updates (0x00620EDE..0x00621282). A unique type (<c>IsUnique</c>, vtable +0x5C): the located objects
    /// of its family and type in every origin (origin mode 2) whose predicate passes (the plain function pointer 0x006215C4, which is <c>IsUnique()</c> and so
    /// always true there); an object in the current origin that the robot is carrying drops the observation with the SeeingCarriedObject warning; a second
    /// object in one origin warns and keeps the first; none in the current origin is the AddAndUpdateNoCurrentOriginMatch error and the instance is skipped.
    /// A non-unique type: <c>GetLocatedObjectByIdHelper(id, -1)</c> (0x00620FE0) with no other predicate, else the NonUnique variant of the error.
    /// <paramref name="byOrigin"/> is the engine's <c>map&lt;originRootID, object&gt;</c> the Insert loop walks.
    /// </summary>
    // fidelity: M11-013
    private ObservableObject? FindLocatedForObserved(ObservableObject instance, out Dictionary<uint, ObservableObject> byOrigin, out bool drop)
    {
        drop = false;
        byOrigin = new Dictionary<uint, ObservableObject>();
        if (instance.IsUnique)
        {
            var f = FamilyTypeFilter(instance, OriginMode.InAnyFrame);
            f.Predicates.Add(o => o.IsUnique);                                     // 0x006215C4
            var all = FindLocatedMatchingObjects(f);
            foreach (var o in all)
            {
                if (o.OriginId == CurrentOriginId && Carrying(o.ObjectId))
                {
                    EmitPublicLog($"Blockworld.AddAndUpdateObjects.SeeingCarriedObject: object {o.ObjectId} of type {o.Type} is being carried; the observation is dropped");
                    drop = true;
                    return null;
                }
                if (byOrigin.ContainsKey(o.OriginId))
                {
                    EmitPublicLog($"BlockWorld.AddAndUpdateObjects.MultipleMatchesForUniqueObjectInSameFrame: {o.Type} {o.ObjectId}; keeping the first");
                    continue;
                }
                byOrigin[o.OriginId] = o;
            }
            if (!byOrigin.TryGetValue(CurrentOriginId, out var located))
            {
                EmitPublicLog($"BlockWorld.UpdateObjectPoses.AddAndUpdateNoCurrentOriginMatch: Must find match in current origin, since object is confirmed ({instance.Type} {instance.ObjectId}).");
                return null;
            }
            return located;
        }
        var found = GetLocatedObjectByIdHelper(instance.ObjectId);
        if (found is null)
            EmitPublicLog($"BlockWorld.UpdateObjectPoses.AddAndUpdateNoCurrentOriginMatchNonUnique: Must find match in current origin, since object is confirmed ({instance.Type} {instance.ObjectId}).");
        else byOrigin[found.OriginId] = found;
        return found;
    }

    // ------------------------------------------------------------------------------ the ObjectPoseConfirmer

    internal PoseConfirmation? EntryFor(uint id)
    {
        lock (_gate) return _confirmations.TryGetValue((int)id, out var e) ? e : null;
    }

    private PoseConfirmation EntryForOrCreate(uint id)
    {
        lock (_gate)
        {
            if (!_confirmations.TryGetValue((int)id, out var e)) _confirmations[(int)id] = e = new PoseConfirmation();
            return e;
        }
    }

    /// <summary>The object-match tolerance: the object's stored extent scaled by 0.8 (thunk 0x004E025C; a light cube's extent is (44,44,44), so (35.2,35.2,35.2) mm).</summary>
    // fidelity: M11-004
    public static Vec3 ObjectMatchToleranceMm(ObjectType type)
    {
        var size = CubeGeometry.SizeOf(type);
        return new Vec3(size.X * ObjectMatchDistanceFactor, size.Y * ObjectMatchDistanceFactor, size.Z * ObjectMatchDistanceFactor);
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::FindObjectMatchForObservation</c> 0x005063CC (M11-004): the object an observation is the same as.
    /// A UNIQUE type: (a) the located objects of its family and type in the current origin, when there is exactly one, else (b) a
    /// pending instance a confirmer entry holds of that family and type, else (c) the first located object of that family and type in
    /// any other origin, else (d) the last connected object of that family and type, else none.
    /// The non-unique route is reachable for the C2 custom-object extension.
    /// The custom branch uses half-size tolerance 0x004F03DA and ignores angle as
    /// the native callable 0x006280DA / 0x008769A8 does. The old non-custom
    /// candidate remains for offline callers only.
    /// </summary>
    // fidelity: M11-004
    public ObservableObject? FindObjectMatchForObservation(ObservableObject observed)
    {
        if (observed.IsUnique)
        {
            var located = FindLocatedMatchingObjects(FamilyTypeFilter(observed));           // (a) 0x00506498
            if (located.Count == 1) return located[0];
            lock (_gate)                                                                    // (b) 0x005064E0..0x00506502
                foreach (var e in _confirmations.Values)
                    if (e.Stored is { } s && s.Family == observed.Family && s.Type == observed.Type) return s;
            var other = FindLocatedObjectHelper(FamilyTypeFilter(observed, OriginMode.NotInRobotFrame), null, true);   // (c) 0x00506524..0x00506540
            if (other is not null)
            {
                if(NativeSnapshotOwner?.Invoke() is not {} owner || !owner.Engine.Options.C2.MapFreshOrigin)return other;
                owner.Engine.EmitStackLog($"C2:map-fresh-origin: ignored candidate from origin {other.OriginId} (0x00506524..40)");
            }
            return FindConnectedObjectHelper(FamilyTypeFilter(observed), null, false);      // (d) 0x0050669C
        }
        // C2 custom-object path uses the native custom tolerance; old non-custom candidate is unchanged.
        var tol = observed.CustomDefinition?.MatchTolerance??ObjectMatchToleranceMm(observed.Type);
        var filter = new BlockWorldFilter();
        filter.AllowedTypes.Add(observed.Type);
        filter.IgnoreIds.Add(observed.ObjectId);                                            // 0x0061FAA6: the observed object's own ID
        filter.Predicates.Add(o => !CarriedOnly(o.ObjectId));                               // 0x005064CC; $_0 0x00507CF6..0x00507D06 compares the carried ID [+8] only
        var capturedT = tol;
        double capturedA = ObjectMatchAngleRad;
        filter.Predicates.Add(o =>                                                          // legacy candidate; native callable 0x006280DA
        {
            var delta = o.Pose.Translation - observed.Pose.Translation;
            double ang = o.Pose.Rotation.AngularDistance(observed.Pose.Rotation);
            // Custom non-unique matching uses the half-size virtual tolerance
            // (0x004F03DA) and native predicate 0x006280DA / IsSameAs 0x008769A8
            // which ignores the angle parameter.
            if (Math.Abs(delta.X) > capturedT.X || Math.Abs(delta.Y) > capturedT.Y || Math.Abs(delta.Z) > capturedT.Z ||
                (observed.CustomDefinition is null&&ang>capturedA)) return false;
            capturedT = new Vec3(Math.Abs(delta.X), Math.Abs(delta.Y), Math.Abs(delta.Z));  // legacy candidate, unreachable in scope; not the native predicate
            capturedA = ang;                                                                 // legacy candidate, unreachable in scope; native never tests angle here
            return true;
        });
        var closest = FindLocatedObjectHelper(filter, null, false);
        if (closest is not null) return closest;
        ObservableObject? match = null;                                                     // 0x005065C4..0x005066B4
        var narrowed = tol;
        List<ObservableObject> pending;
        lock (_gate) pending = _confirmations.Values.Select(e => e.Stored).Where(s => s is not null && s.Type == observed.Type).Select(s => s!).ToList();
        foreach (var p in pending)
        {
            if (!p.Pose.IsSameAs(observed.Pose, narrowed, Math.PI, out var d)) continue;
            narrowed = new Vec3(Math.Abs(d.X), Math.Abs(d.Y), Math.Abs(d.Z));
            match = p;
        }
        return match;
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::IsObjectConfirmedAtObservedPose(instance, &amp;match)</c> 0x0050634C: fills <paramref name="match"/> from
    /// <see cref="FindObjectMatchForObservation"/>, then looks the confirmer entry up by the MATCH's ID and requires its count to be at
    /// least 2 (0x00506376) and the instance's pose to match the entry's pose within the instance's tolerances (0x005063B8).
    /// </summary>
    // fidelity: M11-007
    internal bool IsObjectConfirmedAtObservedPose(ObservableObject instance, out ObservableObject? match)
    {
        match = FindObjectMatchForObservation(instance);
        if (match is null) return false;
        var entry = EntryFor(match.ObjectId);
        if (entry is null || entry.Count < 2) return false;
        return instance.Pose.IsSameAs(entry.Pose, instance.CustomDefinition?.MatchTolerance??ObjectMatchToleranceMm(instance.Type), instance.CustomDefinition is null?ObjectMatchAngleRad:Math.PI, out _);
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::AddVisualObservation(observed, existing, wasCameraMoving, dist)</c> 0x0050684C; the return is the entry's
    /// count &gt; 1 (0x00506AC2..0x00506ACC).
    /// <list type="bullet">
    /// <item>No entry for the ID, or an entry while neither an existing located object nor a stored one is there: the entry becomes
    ///   <c>PoseConfirmation(observed, 1, 0)</c> holding the instance itself; false (0x0050689A..0x00506982). Nothing else is written.</item>
    /// <item>Otherwise <c>Pose3d::IsSameAs(observed, entry pose)</c> (0x005069FC). Match: the count increments; an old count of 0 (after
    ///   a miss) updates only a stored instance; an old count of 1 or more runs <c>UpdatePoseInInstance(stored, ...)</c> then
    ///   <c>AddLocatedObject(stored)</c> then clears the stored pointer, or with none stored <c>UpdatePoseInInstance(existing, ...)</c>
    ///   (0x00506A04..0x00506A98). Mismatch: the count is 1 and the entry pose is the observed pose (0x00506A46..0x00506A4E), then a stored
    ///   instance is updated. Then the miss count is 0 and +0x30 is the observed timestamp (0x00506A9C..0x00506AA4).</item>
    /// </list>
    /// Matching confirmation calls <c>MapComponent::ClearRobotToMarkers</c> at 0x00506A98, before the confirmer timestamp write.
    /// </summary>
    // fidelity: M11-007
    internal bool AddVisualObservation(ObservableObject observed, ObservableObject? existing, bool wasCameraMoving, double dist)
    {
        using var frameMutation=EnterPoseMutation();
        var mapOwner = NativeSnapshotOwner?.Invoke();
        var maps = Maps;
        bool MapOwnerCurrent() => mapOwner is not null && !mapOwner.Lifetime.Destroying &&
            ReferenceEquals(NativeSnapshotOwner?.Invoke(), mapOwner) && ReferenceEquals(Maps, maps);
        PoseConfirmation entry;
        bool remade;
        lock (_gate)
        {
            bool found = _confirmations.TryGetValue((int)observed.ObjectId, out entry!);
            remade = !found || (existing is null && entry!.Stored is null);
            if (remade)
                _confirmations[(int)observed.ObjectId] = entry = new PoseConfirmation { Pose = observed.Pose, Stored = observed, Count = 1, Misses = 0, LastVisuallyMatchedTime = observed.LastObservedTimestamp };   // the ctor stores observed[+0x1C] (0x00506310), copied to node+0x30 (0x005068BE, 0x00506990)
        }
        observed.Confirmation = entry;
        if (existing is not null) existing.Confirmation = entry;
        if (remade)
        {
            EmitPublicLog($"ObjectPoseConfirmer.AddVisualObservation.NewEntry: ObjectID:{(int)observed.ObjectId} at {observed.Pose.Translation}, currently {observed.PoseState}");
            return false;
        }

        var pose = observed.Pose;
        if (observed.Pose.IsSameAs(entry.Pose, observed.CustomDefinition?.MatchTolerance??ObjectMatchToleranceMm(observed.Type), observed.CustomDefinition is null?ObjectMatchAngleRad:Math.PI, out _))     // 0x005069FC
        {
            int oldCount = entry.Count;
            entry.Count = oldCount + 1;                                                                                  // 0x00506A04..0x00506A0C
            if (oldCount >= 1)
            {
                var storedOrExisting = entry.Stored ?? existing;
                if (entry.Stored is { } stored)
                {
                    UpdatePoseInInstance(stored, observed, existing, pose, wasCameraMoving, dist);                       // 0x00506A26
                    AddLocatedObject(stored);                                                                            // 0x00506A32
                    entry.Stored = null;                                                                                 // 0x00506A38..0x00506A44
                }
                else if (existing is not null)
                    UpdatePoseInInstance(existing, observed, existing, pose, wasCameraMoving, dist);                     // 0x00506A86
                if (MapOwnerCurrent() && storedOrExisting is { } target)
                    maps.ClearRobotToMarkers(target, MapClearQuad, MapOwnerCurrent); // 0x00506A8E..0x00506A98: same instance just updated.
            }
            else if (entry.Stored is { } pending)
                UpdatePoseInInstance(pending, observed, existing, pose, wasCameraMoving, dist);                          // 0x00506A52
        }
        else
        {
            entry.Count = 1; entry.Pose = observed.Pose;                                                                 // 0x00506A46..0x00506A4E
            if (entry.Stored is { } pending)
                UpdatePoseInInstance(pending, observed, existing, pose, wasCameraMoving, dist);                          // 0x00506A52
        }
        entry.Misses = 0;                                                                                                // 0x00506A9C..0x00506AA4
        entry.LastVisuallyMatchedTime = observed.LastObservedTimestamp;
        return entry.Count > 1;                                                                                          // 0x00506AC2..0x00506ACC
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::UpdatePoseInInstance(instance, observed, existing, pose, wasCameraMoving, dist)</c> 0x00505DE0..0x00505FEC:
    /// where Known or Dirty is decided (M11-007). <c>isCarried</c> is <c>IsCarryingObject(existing.ID)</c> when there is an existing object;
    /// <c>notMoving</c> is <c>!IsMoving</c> of the connected object with the instance's ID, else of the existing object, else true;
    /// <c>closeAndSteady = OnTreads &amp;&amp; (250.0 + 1e-5 &gt;= dist) &amp;&amp; !wasCameraMoving &amp;&amp; notMoving</c> in float32 (the comparison
    /// is true for a NaN distance, 0x00505E5E..0x00505E92); the new state is Known when closeAndSteady, else Dirty (0x00505EB4..0x00505EBA).
    /// The update is SKIPPED when the instance is not the docking object and not carried and either (there is an existing object and the
    /// camera was moving) or (instance is existing, the object is localizable, not closeAndSteady and Known) (0x00505E98..0x00505EFA).
    /// A different instance just takes <c>SetPose(pose, dist, state)</c> (0x00505EC4..0x00505ECE); the existing object goes through the write
    /// helper 0x0050609C with the pose clamped flat by 20 degrees when it is the docking object (0x00505F10..0x00505F56), and a carried one
    /// is then unset as carried; the entry's +0x2C is the observed timestamp (0x00505FC0..0x00505FE2).
    /// The second skip clause's <c>CanBeUsedForLocalization</c> is <see cref="CanBeUsedForLocalization"/>. UNREAD (M11-042): whether the "not docking and not carried" test guards both skip clauses or only the first (the row's
    /// wording is ambiguous; this reads it as guarding both).
    /// </summary>
    // fidelity: M11-007
    private void UpdatePoseInInstance(ObservableObject instance, ObservableObject observed, ObservableObject? existing, Pose3d pose, bool wasCameraMoving, double dist)
    {
        bool isCarried = existing is not null && Carrying(existing.ObjectId);                                            // 0x00505DFE..0x00505E0E
        var connected = GetConnectedActiveObjectByIdHelper(instance.ObjectId);                                           // 0x00505E2A
        bool notMoving = connected is not null ? !connected.IsMoving : existing is not null ? !existing.IsMoving : true; // 0x00505E36..0x00505E52
        float thresholdF = (float)MaxLocalizationDistanceMm + 1e-5f;
        bool closeEnough = !((float)dist > thresholdF);                                                                  // vcmpe + pl: true for NaN
        bool closeAndSteady = OnTreadsNow() && closeEnough && !wasCameraMoving && notMoving;
        var newState = closeAndSteady ? PoseState.Known : PoseState.Dirty;
        bool isDockObject = DockingObjectId?.Invoke() is { } dock && dock == instance.ObjectId;                          // 0x00505EA8
        if (!isDockObject && !isCarried)
        {
            if (existing is not null && wasCameraMoving) return;                                                          // first clause
            if (ReferenceEquals(instance, existing) && !closeAndSteady && instance.PoseState == PoseState.Known
                && CanBeUsedForLocalization(instance)) return;                                                            // second clause (vtable +0x18, 0x00505E1E)
        }
        if (!ReferenceEquals(instance, existing))
        {
            instance.SetPose(pose, dist, newState);                                                                       // 0x00505EC4..0x00505ECE
        }
        else
        {
            if (isDockObject) WritePoseHelper(instance, ClampPoseToFlat(pose, FlatClampAngleRad), dist, newState);        // "UpdateClampedPoseInInstance"
            else WritePoseHelper(instance, pose, dist, newState);                                                         // "UpdatePoseInInstance"
            if (isCarried)
            {
                EmitPublicLog($"ObjectPoseConfirmer.SeeingCarriedObject: We changed the pose of {existing!.ObjectId}, we must not be carrying it anymore. Unsetting as carried object.");
                if (UnSetCarryObject is { } unset) unset(existing!.ObjectId); else UnwiredCarryUnsetCalls++;
            }
        }
        var entry = EntryFor(instance.ObjectId);
        if (entry is not null) entry.LastPoseUpdatedTime = observed.LastObservedTimestamp;                                // 0x00505FC0..0x00505FE2
    }

    /// <summary>
    /// <c>ObservableObject</c> vtable +0x18, <c>CanBeUsedForLocalization</c>. An ActiveCube's is <c>ActiveObject::CanBeUsedForLocalization</c> 0x004E49AC (thunk 0x004E4ACC): the object's
    /// PoseState must be Known (<c>[+0x24] == 1</c>); then vptr+8 is called with (this, 0) (0x004E49C2..0x004E49CE), which in the ActiveObject group is <c>IsMoving(uint*)</c> 0x004E3844
    /// (it returns byte [this+4]), and a result of 1 warns (0x004E49DE) and returns 0: a cube reported as moving is not usable; then its activeID (<c>[+0x40]</c>) and its fromDistance
    /// (<c>[+0x10]</c>) must be at least 0 (0x004E4A06..0x004E4A28), and then it is <c>IsRestingFlat(Radians(5.0 * 0.0174533))</c> (vtable +0x1C returns 5.0, 0x004E4A30). The movement flag is
    /// the one this stack tracks from the cube's own moved and stopped reports (<see cref="ObservableObject.IsMoving"/>, M11-009). The Charger's slot (group vptr 0x0101E1C4, +0x18 =
    /// 0x0101E1DC) is 0x004EA66E, <c>movs r0,#0; bx lr</c>: false; every other non-cube type reaches the <c>ObservableObject</c> default 0x004E024A: false.
    /// </summary>
    // fidelity: M11-007, M11-044
    // C2:custom-localize (operator 2026-12-10: "why would we clear the map every single time?"). Stock Cozmo keeps an
    // old origin's map only while it holds a localizable object (0x00626FB0 predicate, vtable+0x18) and rejoins it
    // only through one (Robot::LocalizeToObject cross-origin Rejigger 0x00515854); only resting connected cubes
    // qualify. A unique marker custom object (the light) is made a landmark the same way, so seeing it after a
    // pick-up brings the old map back. Our design: the object has no motion sensor, so a moved light misplaces
    // the old map, as a cube moved while disconnected would.
    private bool C2CustomLandmark(ObservableObject o)=>
        o.CustomDefinition is {Unique:true} && o.PoseState==PoseState.Known && !o.IsMoving &&
        NativeSnapshotOwner?.Invoke() is {Lifetime.Destroying:false} owner && owner.Engine.Options.C2.CustomLocalize &&
        !CarriedOnly(o.ObjectId);

    internal bool CanBeUsedForLocalization(ObservableObject o)
    {
        if (C2CustomLandmark(o)) return true;
        if (!CubeGeometry.IsCube(o.Type)) return false;
        if (o.PoseState != PoseState.Known) return false;
        if (o.IsMoving)
        {
            EmitPublicLog($"ActiveObject.CanBeUsedForLocalization: object {o.ObjectId} is moving");
            return false;
        }
        return o.ActiveId >= 0 && o.FromDistance >= 0 && o.IsRestingFlat(5.0 * DegToRadDecimal);
    }

    /// <summary>
    /// The write helper 0x0050609C(obj, pose, dist, newState): state 0 is <c>MarkObjectUnknown(obj, true)</c> (0x0050610A..0x00506116);
    /// state 2 (Dirty, 0x005060AC/0x005060AE) first calls <c>SetLocalizedTo(nullptr)</c> when [[Robot]+0x2B8] equals the object's ID (0x005060B2..0x005060C4); then the old pose and state are kept, <c>SetPose(pose, dist, state)</c> stores them, and
    /// <c>BroadcastObjectPoseChanged(obj, oldPose, oldState)</c> follows (0x005060E0..0x005060FA).
    /// </summary>
    // fidelity: M11-007
    private void WritePoseHelper(ObservableObject obj, Pose3d pose, double dist, PoseState newState, bool carryingObservation=false)
    {
        if (newState == PoseState.Unknown) { MarkObjectUnknown(obj, true); return; }
        if (newState == PoseState.Dirty && LocalizedToObjectId == obj.ObjectId) SetLocalizedTo(null);
        // fidelity: M11-007, M13-007 — the old pose is a copy of the object's own pose, parent kept: GetPose 0x005060CA, Pose3d copy ctor 0x005060D2
        // (FIND-ON-TOP-SAME-ROOT-1 verifier fix). Never the public Pose, whose carried-tree view is a parentless flat copy (stack API machinery).
        using var oldPose = new Pose3d(obj.NativePose); var oldState = obj.PoseState;
        if(carryingObservation)obj.SetCarryingObservationPose(pose,newState);
        else obj.SetPose(pose, dist, newState);
        BroadcastObjectPoseChanged(obj, oldPose, oldState);
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::SetPoseStateHelper(obj, state)</c> 0x0050612C: Invalid is refused with the
    /// <c>CantSetInvalidPoseState</c> error and nothing is written (0x0050617A); otherwise the state byte is stored and, when the pose is in
    /// the world origin, <c>BroadcastObjectPoseStateChanged(obj, oldState)</c> follows (0x0050614E..0x00506176). A Dirty state first clears
    /// <c>SetLocalizedTo(nullptr)</c> when [[Robot]+0x2B8] equals the object's ID (0x0050613C..0x0050614A).
    /// </summary>
    // fidelity: M11-007, M4-049
    internal bool SetPoseStateHelper(ObservableObject obj, PoseState state)
    {
        using var frameMutation=EnterPoseMutation();
        if (state == PoseState.Unknown)
        {
            EmitPublicLog("ObjectPoseConfirmer.SetPoseStateHelper.CantSetInvalidPoseState: cannot set PoseState to Invalid");
            return false;
        }
        var old = StorePoseState(obj, state);
        if (old is { } previous)
        {
            if(obj.OriginId==CurrentOriginId)BroadcastObjectPoseStateChanged(obj,previous); // 0x00506162..0x00506176
            DeliverPublic(PoseStateChanged,obj,previous,state);
        }
        return true;
    }

    // fidelity: M4-049, M11-074 — shared native state tail 0x00506288..0x005062DA.
    private void BroadcastObjectPoseStateChanged(ObservableObject obj,PoseState oldState)
    {
        if(oldState==obj.PoseState)return;
        if(obj.PoseState!=PoseState.Unknown)
        {
            Maps.SourceLog=SourceLog;
            Maps.UpdateObjectPose(obj,obj.Pose,oldState); // 0x005062B4, before the IsActive virtual gate
        }
        if(obj.IsActive)ActiveObjectPoseStateChanged?.Invoke(obj.ObjectId,oldState,obj.PoseState);
    }

    // Shared state mutation; callers deliver PoseStateChanged after releasing any world lock.
    private PoseState? StorePoseState(ObservableObject obj, PoseState state)
    {
        if (state == PoseState.Dirty && LocalizedToObjectId == obj.ObjectId) SetLocalizedTo(null);
        var old = obj.PoseState;
        obj.PoseState = state;
        return old != state ? old : null;
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::MarkObjectDirty(obj, propagate)</c> 0x005075A4: <c>SetPoseStateHelper(obj, Dirty)</c> (0x005075B2) and, with
    /// <paramref name="propagate"/>, the object on top within 15 mm (a filter that ignores the object's own ID and families 6 and 7, then
    /// <c>FindObjectOnTopOrUnderneathHelper(obj, 15.0, filter, true)</c>, 0x0050762C..0x00507664) is marked Dirty in turn unless it is carried
    /// (0x005076C2).
    /// </summary>
    // fidelity: M11-007
    internal void MarkObjectDirty(ObservableObject obj, bool propagate)
    {
        using var frameMutation=EnterPoseMutation();
        SetPoseStateHelper(obj, PoseState.Dirty);
        if (!propagate) return;
        if (FindObjectOnTopOrUnderneathHelper(obj, StackToleranceMm, true, site: "MarkObjectDirty 0x00507664") is { } other)
        {
            if (Carrying(other.ObjectId)) EmitPublicLog($"ObjectPoseConfirmer.MarkObjectDirty: object {other.ObjectId} is carried; not marked dirty");
            else MarkObjectDirty(other, true);
        }
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::MarkObjectUnobserved(obj)</c> 0x00506FBC: the entry's count becomes 0 and its miss count the old value plus one
    /// (<c>strd r2,r1,[r0,#0x24]</c> at 0x00506FE0); when the miss count read was already 1 or more (0x00506FDE) it logs MakingUnknown and calls
    /// <c>MarkObjectUnknown(obj, true)</c> (0x0050702E). It returns 1 only when the object has no entry (the ObjectNotFound error). So two
    /// consecutive misses forget an object, and a sighting in between (miss count 0, +0x00506A9C) restarts the count.
    /// </summary>
    // fidelity: M11-007
    internal uint MarkObjectUnobserved(ObservableObject obj, List<ObservableObject>? forgotten = null)
    {
        using var frameMutation=EnterPoseMutation();
        var entry = EntryFor(obj.ObjectId);
        if (entry is null)
        {
            EmitPublicLog($"ObjectPoseConfirmer.MarkObjectUnobserved.ObjectNotFound: object {obj.ObjectId}");
            return 1;
        }
        int oldMisses = entry.Misses;
        entry.Count = 0;
        entry.Misses = oldMisses + 1;
        if (oldMisses + 1 >= UnobservedMissesToUnknown)
        {
            EmitPublicLog($"ObjectPoseConfirmer.MarkObjectUnobserved.MakingUnknown: object {obj.ObjectId}");
            var gone = MarkObjectUnknown(obj, true);
            forgotten?.AddRange(gone);
        }
        return 0;
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::MarkObjectUnknown(obj, propagate)</c> 0x00507128 (M11-007, verified in 20260929-R-VIS-verify-M11-batchA.md objection 1 and -batchA2.md objection 1):
    /// it writes NO PoseState. With propagate (0x00507162) the set starts as {the object's ID} (0x0050715E) and the walk goes UPWARD ONLY: each round builds a filter that ignores the
    /// current object's ID (0x00507220) and families 6 and 7 (0x00507224..0x00507240) and calls <c>FindObjectOnTopOrUnderneathHelper(current, 15.0, filter, onTop = true)</c>
    /// (0x00507252..0x00507258, the only call of that helper in the function). A result that is not carried joins the set and becomes the current object (0x005072C6). A carried result
    /// is warned about (0x00507288) and is NOT added, but it still becomes the current object (<c>mov r7, fp</c> at 0x0050728E, then <c>cmp r7,#0; bne 0x005071D2</c> at 0x0050731C..0x0050731E):
    /// the walk CONTINUES and the objects on top of the carried cube are found and deleted. The walk ends when nothing is found on top. Nothing underneath is ever looked at. Then
    /// <c>RobotMarkedObjectPoseUnknown</c> is broadcast once per set entry, each with the ORIGINAL object's ID (0x005073AA..0x005073B8), and <c>DeleteLocatedObjects</c> removes the set
    /// (0x005073F4); the confirmer entry is not erased. The deleted objects are returned, and <see cref="PoseStateChanged"/> reports each deletion.
    /// </summary>
    // fidelity: M11-007
    internal IReadOnlyList<ObservableObject> MarkObjectUnknown(ObservableObject obj, bool propagate, EngineRobot? expectedOwner = null, Func<bool>? admissionCurrent = null, string? driverReason=null)
    {
        var owner = expectedOwner ?? NativeSnapshotOwner?.Invoke();
        using var frameMutation=EnterPoseMutation();
        uint origin = CurrentOriginId;
        uint ownerOrigin = owner?.CurrentOriginId ?? 0;
        bool Current() => (admissionCurrent?.Invoke() ?? true) && (owner is null || (!owner.Lifetime.Destroying &&
            ReferenceEquals(owner.Engine.Robot, owner) && ReferenceEquals(NativeSnapshotOwner?.Invoke(), owner) &&
            CurrentOriginId == origin && owner.CurrentOriginId == ownerOrigin));
        if (!Current()) return Array.Empty<ObservableObject>();
        var victims = new List<ObservableObject> { obj };
        if (propagate)
        {
            var current = obj;
            var visited = new HashSet<ObservableObject> { obj };
            while (true)
            {
                var above = FindObjectOnTopOrUnderneathHelper(current, StackToleranceMm, true, site: "MarkObjectUnknown 0x00507258");
                if (above is null) break;
                if (!visited.Add(above)) break;                      // stand-in: the engine has no revisit guard (a cycle of poses would spin); geometry does not allow one, so this never fires
                if (Carrying(above.ObjectId))
                    EmitPublicLog($"ObjectPoseConfirmer.MarkObjectUnknown: object {above.ObjectId} is carried; it is not marked unknown");
                else victims.Add(above);
                current = above;                                      // the carried object is the next current object too (0x0050728E)
            }
        }
        var f = new BlockWorldFilter();
        foreach (var v in victims) f.AllowedIds.Add(v.ObjectId);
        foreach (var _ in f.AllowedIds)
        {
            if (!Current()) return Array.Empty<ObservableObject>();
            if (owner?.HasExternalInterface == true) owner.Engine.PublishObjectPoseUnknown(obj.ObjectId,driverReason);
        }
        if (!Current()) return Array.Empty<ObservableObject>();
        return DeleteLocatedObjects(f);
    }

    /// <summary>
    /// <c>BlockWorld::DeleteLocatedObjects(filter)</c>: every located object the filter passes leaves the located map (and reaches
    /// <see cref="PoseStateChanged"/> as Unknown, this stack's channel for the pose-changed broadcast at 0x0061D5C8). The deleted object's
    /// own fields are not written: in the engine the object is freed. The engine's other effects there (the map's RemoveObservableObject,
    /// the pose-changed broadcast's arguments) are unread (M11-042).
    /// </summary>
    // fidelity: M11-007, M11-042
    // fidelity: M11-062
    internal List<ObservableObject> DeleteLocatedObjects(BlockWorldFilter filter)
    {
        var owner = NativeSnapshotOwner?.Invoke();
        using var frameMutation=EnterPoseMutation();
        uint origin = CurrentOriginId;
        uint ownerOrigin = owner?.CurrentOriginId ?? 0;
        bool Current() => CurrentOriginId == origin && ReferenceEquals(NativeSnapshotOwner?.Invoke(),owner) &&
            (owner is null || (!owner.Lifetime.Destroying && ReferenceEquals(owner.Engine.Robot,owner) &&
            owner.CurrentOriginId == ownerOrigin));
        if (!Current()) return new();
        // Null entries are erased before ID/predicate filtering (native 0x0061D402).
        KeyValuePair<(uint Origin,int Family,int Type,int Id),ObservableObject>[] nulls;
        lock (_gate) nulls=_located.Where(kv => kv.Value is null).ToArray();
        foreach (var pair in nulls)
        {
            if (!Current()) return new();
            Source(EngineLogLevel.Warning, null, "BlockWorld.DeleteLocatedObjects.NullObject",
                $"Deleting null object in origin {unchecked((int)pair.Key.Origin)} with Family:{(ObjectFamily)pair.Key.Family} Type:{(ObjectType)pair.Key.Type} ID:{pair.Key.Id}");
            if (!Current()) return new();
            lock (_gate) { if (_located.TryGetValue(pair.Key, out var entry) && entry is null) _located.Remove(pair.Key); }
        }
        var victims = FindLocatedMatchingObjects(filter);
        var deleted = new List<ObservableObject>();
        var notifications = new List<(ObservableObject Original,ObservableObject Clone,Pose3d Pose,PoseState State)>();
        foreach (var o in victims)
        {
            if (!Current()) return deleted;
            var key = KeyOf(o);
            lock (_gate) { if (!_located.TryGetValue(key, out var initial) || !ReferenceEquals(initial,o)) continue; }
            (ObservableObject Original,ObservableObject Clone,Pose3d Pose,PoseState State)? notification = null;
            if (o.OriginId == CurrentOriginId)
            {
                ClearLocatedObjectHelper(o);
                if (!Current()) return deleted;
                var clone = o.CloneNative(); clone.ObjectId = o.ObjectId;
                if (clone.IsActive) { clone.ActiveId = o.ActiveId; clone.FactoryId = o.FactoryId; }
                // fidelity: M11-042, M11-074, M13-007 — the notification's old pose copies the object's own pose with its parent (GetPose 0x0061D290, copy ctor
                // 0x0061D2A6), broadcast at 0x0061D5C8; never the public Pose, whose carried-tree view is a parentless flat copy (map remove by root, 0x0067EC3C).
                notification = (o,clone,new Pose3d(o.NativePose),o.PoseState);
            }
            lock (_gate) { if (!_located.TryGetValue(key, out var found) || !ReferenceEquals(found,o) || !_located.Remove(key)) continue; }
            deleted.Add(o);
            if (notification is { } n) notifications.Add(n);
        }
        foreach (var n in notifications)
        {
            if (!Current()) return deleted;
            lock (_gate) { _confirmations.Remove(unchecked((int)n.Clone.ObjectId)); n.Original.Confirmation = null; } // DeletedObjectInCurrentOrigin, before broadcast
            BroadcastObjectPoseChanged(n.Clone,n.Pose,n.State);
            if (!Current()) return deleted;
            if (owner?.HasExternalInterface == true) owner.Engine.PublishLocatedObjectDeleted(n.Clone.ObjectId);
            if (!Current()) return deleted;
            DeliverPublic(LocatedObjectDeleted,n.Clone.ObjectId); // RobotDeletedLocatedObject, uint32/Size 4 API view
        }
        return deleted;
    }

    // Host C2 selective undefine: native 0x0061DC94 first deletes custom
    // marker objects; native DefineObject 0x0061C1BC..1DE removes all
    // locations of the replaced type. Reuse that same deletion owner.
    internal void C2RemoveCustomType(ObjectType type)
    {
        using var mutation=EnterPoseMutation();
        var filter=new BlockWorldFilter{OriginMode=OriginMode.InAnyFrame,AllowedTypes={type}};
        DeleteLocatedObjects(filter);
        lock(_gate)
        {
            foreach(var id in _forgotten.Where(p=>p.Value.Type==type).Select(p=>p.Key).ToArray())
            {_forgotten.Remove(id);_confirmations.Remove(unchecked((int)id));}
        }
    }

    internal void ClearLocatedObjectHelper(ObservableObject? obj)
    {
        using var frameMutation=EnterPoseMutation();
        if (obj is null)
        { Source(EngineLogLevel.Warning,null,"BlockWorld.ClearObjectHelper.NullObjectPointer","BlockWorld asked to clear a null object pointer."); return; }
        if (LocalizedToObjectId == obj.ObjectId)
        {
            Source(EngineLogLevel.Info,"BlockWorld","BlockWorld.ClearObjectHelper.LocalizeRobotToNothing",
                $"Setting robot {RobotId} as localized to no object, because it is currently localized to {obj.Type} object with ID={unchecked((int)obj.ObjectId)}, which is about to be cleared.");
            SetLocalizedTo(null);
        }
        if (CarriedOnly(obj.ObjectId))                                                      // 0x00625CF0..0x00625CF8: the carried ID [+8] only
        {
            Source(EngineLogLevel.Info,"BlockWorld","BlockWorld.ClearObjectHelper.ClearingCarriedObject",
                $"Clearing {obj.Type} object {unchecked((int)obj.ObjectId)} which robot {RobotId} thinks it is carrying.");
            if (UnsetCarryingObjects is { } unset) unset(false);
            else Missing("M12-007/M12-008: UnSetCarryingObjects(false) 0x00625D4E owner unavailable");
        }
        if (SelectedObjectId == obj.ObjectId)
        {
            Source(EngineLogLevel.Info,"BlockWorld","BlockWorld.ClearObjectHelper.ClearingSelectedObject",$"Clearing {obj.Type} object {unchecked((int)obj.ObjectId)} which is currently selected.");
            SelectedObjectId = null;
        }
        // fidelity: M13-007 — C9 0x00625E1A: the DEFAULT filter only (0x00625DAA..0x00625E06), no family 6/7 exclusion (census FIND-ON-TOP-SAME-ROOT-1 C9).
        var top = FindObjectOnTopOrUnderneathHelper(obj,15,true,null,null,ignoreMarkerlessAndCustom:false,site:"ClearLocatedObjectHelper 0x00625E1A");
        if (top is not null) ClearLocatedObjectHelper(top);
        _didObjectsChange = true;
        _timeOfLastChange = Math.Max(RobotTimestamp?.Invoke() ?? 0, MapLastObservedTime);
    }
    // P9 0062712C..140: source current-origin lookup then existing Clear; no delete/broadcast substitution.
    internal void ClearLocatedObjectByIdInCurrentOrigin(uint id)=>ClearLocatedObjectHelper(GetLocatedObjectByIdHelper(id));

    // fidelity: M12-031 — SF9:00627148..1EC, guarded native pre-action selection recipient.
    internal bool SelectNativeObject(uint id)
    {
        using var mutation=EnterPoseMutation();
        if(GetLocatedObjectByIdHelper(id) is null)
        {Source(EngineLogLevel.Warning,null,"BlockWorld.SelectObject.InvalidID",$"Cannot select missing located object {unchecked((int)id)}");return false;}
        SelectedObjectId=id;
        Source(EngineLogLevel.Debug,"BlockWorld","BlockWorld.SelectObject",$"Selected object {unchecked((int)id)}");
        return true;
    }

    /// <summary>
    /// <c>BlockWorld::AddLocatedObject(obj)</c> 0x00622ADE..0x00622E4E (M11-013): a connected object with the object's ID hands its ActiveID
    /// and FactoryID to an active object (else the NotActive warnings); with no connected object they stay -1 and 0, so there is NO
    /// connection requirement. A ghost cube is an error and is not added. <c>DeleteIntersectingObjects</c> runs, the object goes into the
    /// map under its origin, family, type and ID, "Adding new ..." is logged and <c>BroadcastObjectPoseChanged(obj, null, Invalid)</c>
    /// follows (0x00622E4E, so the old state is Invalid).
    /// </summary>
    // fidelity: M11-013
    internal void AddLocatedObject(ObservableObject obj)
    {
        using var frameMutation=EnterPoseMutation();
        obj.PoseWorld=this;
        var connected = GetConnectedActiveObjectByIdHelper(obj.ObjectId);
        if (connected is not null)
        {
            if (obj.IsActive) { obj.ActiveId = connected.ActiveId; obj.FactoryId = connected.FactoryId; }
            else
            {
                Source(EngineLogLevel.Warning,null,"ObservableObject.SetActiveID.NotActive",$"ID: {unchecked((int)obj.ObjectId)}");
                Source(EngineLogLevel.Warning,null,"ObservableObject.SetFactoryID.NotActive",$"ID: {unchecked((int)obj.ObjectId)}");
            }
        }
        if (obj.Type == ObjectType.Block_LIGHTCUBE_GHOST)
        {
            Source(EngineLogLevel.Error,null,"BlockWorld.AddLocatedObject.AddingGhostObject","Adding ghost objects to BlockWorld is not permitted");
            EngineErrorState.StoreAndMaybeBreak();
            return;
        }
        DeleteIntersectingObjects(obj);
        lock (_gate)
        {
            _located[KeyOf(obj)] = obj;
            _forgotten.Remove(obj.ObjectId);
        }
        var link = EntryFor(obj.ObjectId);
        if (link is not null) obj.Confirmation = link;
        Source(EngineLogLevel.Info,"BlockWorld","BlockWorld.AddLocatedObject",string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "Adding new {0}{1} object and ID={2} ActID={3} FacID=0x{4:x} at ({5:F1}, {6:F1}, {7:F1}), in frame {8}.",
            obj.IsActive ? "active " : "", obj.Type, unchecked((int)obj.ObjectId), obj.ActiveId, obj.FactoryId, (double)(float)obj.Pose.Translation.X,(double)(float)obj.Pose.Translation.Y,(double)(float)obj.Pose.Translation.Z,RootName(obj)));
        Source(EngineLogLevel.Event,null,"robot.object_located",obj.Type.ToString());
        BroadcastObjectPoseChanged(obj, null, PoseState.Unknown);
    }

    /// <summary>
    /// <c>DeleteIntersectingObjects(obj, 0, filter)</c>, called by <c>AddLocatedObject</c> at 0x00622C84. Built from M11-062; owned footprints can still stop the filter with a visible M13-023 MISSING.
    /// </summary>
    // fidelity: M11-042
    // fidelity: M11-062
    private void DeleteIntersectingObjects(ObservableObject obj)
    {
        var filter = new BlockWorldFilter(); filter.AllowedTypes.Add(ObjectType.ProxObstacle);
        // Native allowed-type set {14}, even for the newly added object; current origin only.
        try { DeleteIntersectingObjects(obj,0,filter); }
        catch (NotSupportedException e)
        { Missing("M11-062 / M13-023 DeleteIntersectingObjects footprint 0x0062464C; " + e.Message); }
    }

    // fidelity: M11-062 - OV10 O5, 0x0062464C..0x00624732; source filters alone control self deletion.
    internal List<ObservableObject> DeleteIntersectingObjects(ObservableObject target,float padding,BlockWorldFilter filter)
    {
        using var frameMutation=EnterPoseMutation();
        var quad=QuadFor(target,padding);
        return DeleteIntersectingObjects(quad,padding,filter);
    }
    internal List<ObservableObject> DeleteIntersectingObjects(Quadrilateral target,float padding,BlockWorldFilter filter)
    {
        using var frameMutation=EnterPoseMutation();
        var copy=filter.Clone();
        copy.Predicates.Add(candidate=>QuadFor(candidate,padding).Intersects(target));
        return DeleteLocatedObjects(copy);
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::BroadcastObjectPoseChanged(obj, oldPose, oldState)</c> 0x00506F88 reaches <c>BlockWorld::OnObjectPoseChanged</c>
    /// 0x00624808 (0x00506F98), which appends a <c>PoseChange</c> (the object's ID, old pose, old state) to the list at this+0x68 only while
    /// this+0x74 is set (0x00624814) and passes the object's current state to the BlockConfigurationManager (0x0062488C..0x00624892). Built from M11-063: a first pose logs only during the flag window and never appends.
    /// <see cref="PoseStateChanged"/> carries the state change for this stack's consumers.
    /// </summary>
    // fidelity: M11-037, M11-042
    // fidelity: M11-063, M11-037
    internal void BroadcastObjectPoseChanged(ObservableObject obj, Pose3d? oldPose, PoseState oldState)
    {
        using var frameMutation=EnterPoseMutation();
        string? key=null,text=null,missing=null;
        lock (_gate)
        if (_appendPoseChanges)
        {
            if (_poseChanges.Any(c => c.Id == obj.ObjectId))
                {key="BlockWorld.OnObjectPoseChanged.MultipleChanges";text=$"Object '{unchecked((int)obj.ObjectId)}' is changing its pose again this tick. Ignoring second change";}
            else if (oldState == PoseState.Unknown)
                {key="BlockWorld.OnObjectPoseChanged.FirstPoseForObject";text=$"Object '{unchecked((int)obj.ObjectId)}' is setting its first pose. Not queueing change.";}
            else if (oldPose is { } pose) _poseChanges.Add(new PoseChange(obj.ObjectId,new Pose3d(pose),oldState));
            else missing="M11-063 oldPose dereference 0x00624884: nonzero old state requires a pose";
        }
        if(key is not null)Source(EngineLogLevel.Info,"BlockWorld",key,text!);
        if(missing is not null)Missing(missing);
        NativeConfigurations?.SetObjectPoseChanged(obj.ObjectId,obj.PoseState);
        if (SetObjectPoseChanged is { } set) set(obj.ObjectId,obj.PoseState);
        else if(NativeConfigurations is null && !_missingPoseChangedReported){_missingPoseChangedReported=true;Missing("M11-037 BlockConfigurationManager::SetObjectPoseChanged 0x00624892: configuration manager owner has not been attached");}
        // fidelity: M11-074 — 0x00506FA8, after BlockWorld::OnObjectPoseChanged.
        Maps.SourceLog=SourceLog;
        Maps.UpdateObjectPose(obj,oldPose,oldState);
        BroadcastObjectPoseStateChanged(obj,oldState);
        if (obj.Family != ObjectFamily.MarkerlessObject && oldState != obj.PoseState)
            DeliverPublic(PoseStateChanged,obj,oldState,obj.PoseState);
    }

    // ------------------------------------------------------------------------- CheckForUnobservedObjects

    /// <summary>
    /// <c>BlockWorld::CheckForUnobservedObjects(ts)</c> 0x00621C6C (M11-037, M11-004, M11-007, M11-008). It does nothing when the robot is not on
    /// its treads (Robot+0x355), was moving at the timestamp (<c>WasMoving</c>, the IS_MOVING bit), was rotating too fast
    /// (<c>WasRotatingTooFast(ts, 0.174533, 0.174533, 0)</c>) or the current origin holds no objects (0x00621C7C..0x00621CFA). Candidates are the
    /// objects of the current origin not visually matched this frame, not carried, not the docking object and not of family 4 (0x00621D54..0x00621E80);
    /// an object with no markers is skipped silently (0x00621EE8..0x00621EEC). Each is tested with <c>IsVisibleFrom(camera, 0.785398, 40.0, xPad,
    /// yPad, hasNothingBehind)</c> and <c>MarkObjectUnobserved</c> runs when it is visible, or when it is not, hasNothingBehind is set and its
    /// pose is Dirty (0x00622106..0x0062218E). The objects that leave the world are returned.
    ///
    /// The pads use the camera-relative distance, the first marker's dimensions and the outer camera's focal lengths
    /// (0x00621F36..0x006220DA).
    /// </summary>
    // fidelity: M11-004, M11-007, M11-008, M11-010, M11-037, M11-042
    public IReadOnlyList<ObservableObject> CheckForUnobservedObjects(CameraModel camera, uint timestamp, bool robotMoving, bool rotatingTooFast, Func<uint,bool>? worldRotatingGate=null)
        => CheckForUnobservedObjects(camera, timestamp, robotMoving, rotatingTooFast, worldRotatingGate, ownedPoses: false);

    private IReadOnlyList<ObservableObject> CheckForUnobservedObjects(CameraModel camera, uint timestamp,
        bool robotMoving, bool rotatingTooFast, Func<uint,bool>? worldRotatingGate, bool ownedPoses)
    {
        using var frameMutation=EnterPoseMutation();
        var forgotten = new List<ObservableObject>();
        if (!OnTreadsNow() || robotMoving)
        {
            NativeSnapshotOwner?.Invoke()?.C2CheckCustomVisibility(camera,timestamp,false,MinVisibleMarkerSizePx);
            return forgotten;
        }
        if (worldRotatingGate?.Invoke(timestamp) ?? rotatingTooFast)
        {
            NativeSnapshotOwner?.Invoke()?.C2CheckCustomVisibility(camera,timestamp,false,MinVisibleMarkerSizePx);
            return forgotten;
        }
        NativeSnapshotOwner?.Invoke()?.C2CheckCustomVisibility(camera,timestamp,true,MinVisibleMarkerSizePx);
        List<ObservableObject> current;
        lock (_gate) current = _located.Where(kv => kv.Key.Origin == CurrentOriginId).Select(kv => kv.Value).ToList();
        if (current.Count == 0) return forgotten;
        uint? dock = DockingObjectId?.Invoke();
        var candidateIds = new List<uint>();
        foreach (var o in current)
        {
            // GetLastVisuallyMatchedTime(ID) < ts (0x00621D64, cmp r0,r5; bhs skip at 0x00621D68): the getter reads [confirmer entry + 0x30], 0 without an entry
            // (0x00507824..0x0050783A). AddVisualObservation writes it (0x00506A9C..0x00506AA4), and a confirmed object reaches that every frame through Insert.
            if (!((EntryFor(o.ObjectId)?.LastVisuallyMatchedTime ?? 0) < timestamp)) continue;
            if (CarriedOnly(o.ObjectId)) continue;                                         // 0x00621D70..0x00621D78: the carried ID [+8] only, not the on-top one
            if ((dock is { } d && d == o.ObjectId) || o.Family == ObjectFamily.Charger) continue;
            candidateIds.Add(o.ObjectId);
        }
        foreach (var id in candidateIds)
        {
            var o = GetLocatedObjectByIdHelper(id);
            if (o is null) continue;
            if (o.Markers.Count == 0) continue;
            using var relative = new Pose3d("");
            if (ownedPoses)
            {
                if (!o.NativePose.TryWithRespectTo(camera.Pose, relative))
                {
                    Source(EngineLogLevel.Error, null, "BlockWorld.CheckForUnobservedObjects.ObjectNotInCameraPoseOrigin",
                        $"Object {unchecked((int)id)} (PosePath:{o.NativePose.GetNamedPathToRoot(false)})");
                    EngineErrorState.StoreAndMaybeBreak(); // 0x00621FEC..0x00621FFC.
                    continue;
                }
            }
            else
            {
                using var inverse = camera.Pose.Inverse();
                using var flat = inverse.Compose(o.Pose);
                relative.AssignInputValue(flat);
            }
            var (xPad,yPad) = ObservationPads(relative.Translation, camera.Calibration, o.Markers[0]);
            bool visible = o.IsVisibleFrom(camera, VisibilityNormalAngleRad, MinVisibleMarkerSizePx, xPad, yPad,
                                           out var reason, out bool hasNothingBehind, ownedPoses);
            // CUBE-UNOBSERVED-1: host diagnostic for the exact native decision
            // inputs, not a new visibility gate (0x006220E2..0x0062218E).
            Source(EngineLogLevel.Debug,null,"CozmoStack.BlockWorld.CheckForUnobservedObjects.Visibility",
                FormattableString.Invariant($"t={timestamp} object={o.ObjectId} state={o.PoseState} lastMatched={EntryFor(o.ObjectId)?.LastVisuallyMatchedTime??0} pad=({xPad},{yPad}) visible={visible} reason={reason} hasNothingBehind={hasNothingBehind} occluders={camera.Occluders.Count}"));
            bool dirtyWithNothingBehind = !visible && hasNothingBehind && o.PoseState == PoseState.Dirty;
            if (!visible && !dirtyWithNothingBehind) continue;
            EmitPublicLog($"object {o.ObjectId} unobserved (shouldBeVisible:{visible} hasNothingBehind:{hasNothingBehind} reason:{reason})");
            if (MarkObjectUnobserved(o, forgotten) != 0) EmitPublicLog("BlockWorld.CheckForUnobservedObjects.MarkObjectUnobservedFailed");
        }
        return forgotten;
    }

    // fidelity: M11-037 - OV10 O3 0x00621E8C..0x00622102. Input is object translation in camera frame.
    internal static (uint X,uint Y) ObservationPads(Vec3 translation, CameraCalibration calibration, KnownMarker first)
    {
        float x=(float)translation.X,y=(float)translation.Y,z=(float)translation.Z;
        float squared=x*x; squared+=y*y; squared+=z*z;
        float distance=MathF.Sqrt(squared);
        float factor=2f-distance/250f;
        float xp=(float)calibration.FocalLengthX*(float)first.SizeMm; xp*=factor; xp/=250f;
        float height=double.IsNaN(first.HeightMm)?(float)first.SizeMm:(float)first.HeightMm;
        float yp=(float)calibration.FocalLengthY*height; yp=factor*yp; yp/=250f;
        return (ObservableObject.SaturatingU32(xp),ObservableObject.SaturatingU32(yp));
    }

    // ----------------------------------------------------------------------------------- lift occluder

    /// <summary>
    /// The eight occluder points <c>VisionComponent</c> carries at +4 (M11-037). They start empty (the constructor zeroes the vector,
    /// 0x006500CA/0x006500D0) and are written only by <c>VisionComponent::SetPhysicalRobot</c> 0x00657F3C, see <see cref="SetPhysicalRobot"/>.
    /// </summary>
    // fidelity: M11-037
    public IReadOnlyList<Vec3> LiftOccluderPoints { get; set; } = Array.Empty<Vec3>();

    /// <summary>
    /// <c>VisionComponent::SetPhysicalRobot(bool)</c> 0x00657F3C (called by <c>Robot::SetPhysicalRobot</c> 0x0051397C, whose only caller is
    /// <c>HandleFirmwareVersion</c> 0x00536980 with <c>json["sim"].isNull()</c>): builds eight points (4,-15,-20), (4,15,-20), (-1,-15,-20),
    /// (-1,15,-20) and the same four with z = s, where s is -36.5 for a non-zero argument (0xC2120000 at 0x00658050) and -28.5 for zero
    /// (0xC1E40000 at 0x0065804C) (<c>cmp r1,#0; vmovne</c> at 0x00657F54..0x00657F5A).
    /// </summary>
    // fidelity: M11-037
    public void SetPhysicalRobot(bool physical)
    {
        double s = physical ? -36.5 : -28.5;
        LiftOccluderPoints = new[]
        {
            new Vec3(4, -15, -20), new Vec3(4, 15, -20), new Vec3(-1, -15, -20), new Vec3(-1, 15, -20),
            new Vec3(4, -15, s), new Vec3(4, 15, s), new Vec3(-1, -15, s), new Vec3(-1, 15, s),
        };
    }

    /// <summary>
    /// <c>VisionComponent::AddLiftOccluder(unsigned int)</c> 0x006564D8 (C3.2/Q2.1, Q8): the raw robot state at the timestamp ->
    /// <c>Robot::GetLiftTransformWrtCamera(liftAngle, headAngle)</c> 0x004BA6F8 -> <c>Transform3d::ApplyTo</c> the occluder points (0x0065653E) ->
    /// <c>Camera::Project3dPoints</c> (0x00656550) -> <c>Camera::AddOccluder(points, f)</c> (0x00656598) where f is the LENGTH of the transform's
    /// translation, <c>sqrt(x^2 + y^2 + z^2)</c> of the three floats at Transform3d+0x20..+0x28 (0x00656554..0x00656598), not a z scale. With no
    /// points (before <see cref="SetPhysicalRobot"/>) it files nothing.
    /// </summary>
    // fidelity: M11-037
    public void AddLiftOccluder(CameraModel camera, VisionPoseData pd)
    {
        if (LiftOccluderPoints.Count == 0) return;
        using var cameraInverse = camera.Pose.Inverse();
        using var liftInRobot = LiftGeometry.LiftPoseInRobotFrame(pd.LiftAngleRad);
        using var liftInWorld = pd.RobotPose.Compose(liftInRobot);
        using var liftInCamera = cameraInverse.Compose(liftInWorld);
        var px = new Vec2[LiftOccluderPoints.Count];
        for (int i = 0; i < px.Length; i++)
        {
            // 0x0065653E transforms into camera space before projection at 0x00656550.
            var p = camera.ProjectCameraPoint(liftInCamera.Apply(LiftOccluderPoints[i]));
            if (p is null) return;
            px[i] = p.Value;
        }
        var t = liftInCamera.Translation;
        float x = (float)t.X, y = (float)t.Y, z = (float)t.Z;
        float lengthSquared = x * x;
        lengthSquared += y * y;
        lengthSquared += z * z;
        camera.Occluders.Add(px, MathF.Sqrt(lengthSquared));
    }

    // ------------------------------------------------------------------------------ stacked and markerless

    /// <summary>
    /// <c>BlockWorld::UpdatePoseOfStackedObjects()</c> 0x00621794 (M11-037; it is BlockWorld's, not M10's or M12's). For each <c>PoseChange</c> (an
    /// object's old pose and state) whose object is still located: a clone (fresh instance) is given the OLD pose and state; the stacked object is
    /// the first located object of the current origin, not the object itself, not of family 6 or 7, not observed in the last 100 ms
    /// (<c>ts + 100 &lt; GetLastImageTimeStamp</c>, 0x00629BAE), that <c>FindObjectOnTopOrUnderneathHelper(clone, 15.0, filter, true)</c> (M13-007's)
    /// finds; it is skipped when none, when carried or when its own ID is in the list; its new pose is its pose with respect to the clone's old pose
    /// pre-composed with the object's new pose, written by <c>AddObjectRelativeObservation</c> (0x006219C0). The list is not cleared here.
    /// </summary>
    // fidelity: M11-037
    public void UpdatePoseOfStackedObjects()
    {
        using var frameMutation=EnterPoseMutation();
        uint lastImage = _lastImageTimestamp;
        for (int index = 0; ; index++)
        {
            PoseChange[] changes;
            lock (_gate) changes=_poseChanges.ToArray(); // Refresh each iteration: native appends during the walk are visited too.
            if(index>=changes.Length)break;
            PoseChange e=changes[index];
            var obj = GetLocatedObjectByIdHelper(e.Id);
            if (obj is null)
            {
                Source(EngineLogLevel.Info,"BlockWorld","BlockWorld.UpdateStacks",$"'{(int)e.Id}' does not exist in current frame. Ignoring change.");
                continue;
            }
            var clone = obj.CloneNative();
            clone.InitPose(e.Pose, e.State);
            var stacked = FindObjectOnTopOrUnderneathHelper(clone, StackToleranceMm, true, obj.ObjectId,
                                                            c => unchecked(c.LastObservedTimestamp + 100) < lastImage,
                                                            referenceOrigin: obj.OriginId, site: "UpdatePoseOfStackedObjects 0x0062190C"); // fidelity: M13-007 (C8 0x0062190C; the clone holds obj's old pose)
            if (stacked is null || Carrying(stacked.ObjectId)) continue;
            bool queued;lock(_gate)queued=_poseChanges.Any(c=>c.Id==stacked.ObjectId);
            if(queued)continue;
            if (RobotPoseTreeIsUnbuilt?.Invoke() == true)
            { Missing("M11-037 / M12 pose records GetWithRespectTo/PreComposeWith/SetParent 0x0062196E..0x006219A8; stacked tree transform skipped"); continue; }
            // fidelity: M13-007 — the find already applied the lambda's P1 (0x0062BA0E..0x0062BA48, census FIND-ON-TOP-SAME-ROOT-1): `stacked` shares the
            // clone's (old pose's) root, so this same-root test (the engine's predicate, in place of the earlier OriginId compare) never fails here.
            if (!SharesReferenceRoot(clone, obj.OriginId, stacked))
            {
                Source(EngineLogLevel.Warning,null,"BlockWorld.UpdateStacks.OriginMismatch","Can't obtain topPose wrt old, but that's exactly how we found the object in topPose.");
                continue;
            }
            using var topPose=new Pose3d(stacked.NativePose);
            using var oldPose=new Pose3d(e.Pose);
            using var currentPose=new Pose3d(obj.NativePose);
            // The standalone component's existing host API accepts flat world-coordinate inputs.
            // Bind those values to its origin before the native operations; never invent GetParent(root).
            if(NativeOrigin is null && !topPose.HasParent && !oldPose.HasParent && !currentPose.HasParent &&
               topPose.HasLegacyFrameInput && oldPose.HasLegacyFrameInput && currentPose.HasLegacyFrameInput)
            {
                var origin=GetNativeOrigin(obj.OriginId);
                topPose.SetParent(origin);oldPose.SetParent(origin);currentPose.SetParent(origin);
            }
            using var relative=topPose.WithRespectTo(oldPose);
            using var newPose=new Pose3d(relative);
            newPose.PreComposeWith(currentPose);
            Pose3d parent=null!;
            if(!currentPose.TryGetParent(ref parent))continue;
            using(parent)newPose.SetParent(parent); // 0x0062196E..0x006219A8
            if (AddObjectRelativeObservation(stacked, newPose, obj) != 0)
            {
                Source(EngineLogLevel.Warning,null,"BlockWorld.UpdateRotationOfObjectsStackedOn.AddRelativeObservationFailed","Giving up on rest of stack");
                continue;
            }
        }
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::AddObjectRelativeObservation(obj, pose, observed)</c> 0x00506CD8 (M11-037): an object that is not in the world is the
    /// NotABlockWorldObject error, and the rest still runs (0x00506D56); <c>SetPose(pose, -1.0, Dirty)</c> (0x00506D3C..0x00506D3E), the pose-changed
    /// broadcast, and the confirmer entry's pose and +0x2C (the observed object's timestamp). It returns 0. (The robot's
    /// <c>SetLocalizedTo(null)</c> when localized to the object is the robot's.)
    /// </summary>
    // fidelity: M11-037
    private uint AddObjectRelativeObservation(ObservableObject obj, Pose3d pose, ObservableObject observed)
    {
        bool inWorld;
        lock (_gate) inWorld = _located.ContainsKey(KeyOf(obj));
        if (!inWorld) EmitPublicLog($"ObjectPoseConfirmer.AddObjectRelativeObservation.NotABlockWorldObject: {obj.ObjectId}");
        // fidelity: M11-037, M13-007 — the old pose copies the object's own pose, parent kept (0x00506D1C, 0x00506D2C), not the public flat view.
        using var oldPose = new Pose3d(obj.NativePose); var oldState = obj.PoseState;
        if (inWorld) { obj.SetPose(pose, -1.0, PoseState.Dirty); BroadcastObjectPoseChanged(obj, oldPose, oldState); }
        var entry = EntryForOrCreate(obj.ObjectId);
        obj.Confirmation = entry;
        entry.Pose = pose;
        entry.LastPoseUpdatedTime = observed.LastObservedTimestamp;
        return 0;
    }

    /// <summary>
    /// The candidates <c>FindObjectOnTopOrUnderneathHelper(obj, tolerance, filter, onTop)</c> 0x0062601C is given, in the walk order of
    /// <c>FindLocatedObjectHelper</c> 0x0061EB78 with returnFirst = 1 (census FIND-ON-TOP-SAME-ROOT-1 F2/F3/F6: origin, family, type, ID ascending; the
    /// <see cref="_located"/> key order): the located objects of the CURRENT origin only (the default filter's originMode 0, 0x0061EBF2..0x0061EC2A), not
    /// <c>obj</c>'s ID (H6, 0x006260AC..0x006260B8) nor the caller's ignored ID, none of family 6 or 7 when the caller's filter excludes them (C1 0x00507224..
    /// 0x00507240, C2 0x0050762C..0x0050764C, C8 0x006218C0..0x006218DC; the default filter of C9/C10/C11 does not), the caller's predicate (C8), then the
    /// lambda's first step P1 (0x0062BA0E..0x0062BA48): the candidate pose with respect to the reference's parent, which is <c>obj</c>'s ROOT (H2 0x00626048
    /// GetWithRespectToRoot; P1a SetParent 0x00845DFE), fails for a different root (0x00845A62..0x00845A68) or a null node (0x00845A46..0x00845A58), and the
    /// candidate is skipped with no log. The rest of the lambda (P2..P6) is M13-007's
    /// <see cref="BlockConfigurationManager.FindObjectOnTopOrUnderneath(ObservableObject, IReadOnlyList{ObservableObject}, bool, double)"/>, which returns
    /// the first passing candidate of the list in its order (F6).
    /// </summary>
    // fidelity: M11-037, M13-007
    private ObservableObject? FindObjectOnTopOrUnderneathHelper(ObservableObject obj, double toleranceMm, bool onTop, uint? ignoreId = null,
                                                                Func<ObservableObject, bool>? extra = null, bool ignoreMarkerlessAndCustom = true,
                                                                uint? referenceOrigin = null, string site = "")
    {
        uint skip = ignoreId ?? obj.ObjectId;
        List<ObservableObject> candidates;
        lock (_gate)
            candidates = _located.Where(kv => kv.Key.Origin == CurrentOriginId).Select(kv => kv.Value)
                                 .Where(o => o.ObjectId != skip &&
                                             (!ignoreMarkerlessAndCustom || o.Family != ObjectFamily.MarkerlessObject && o.Family != ObjectFamily.CustomObject))
                                 .ToList();
        if (extra is not null) candidates = candidates.Where(extra).ToList();
        candidates = candidates.Where(c => SharesReferenceRoot(obj, referenceOrigin ?? obj.OriginId, c)).ToList();                    // P1 0x0062BA0E..0x0062BA48
        var found = BlockConfigurationManager.FindObjectOnTopOrUnderneathInRootFrame(obj, candidates, onTop, toleranceMm, out bool unavailable); // P2..P6, root frame
        bool first; lock (_footprintUnavailableSitesReported) first = unavailable && _footprintUnavailableSitesReported.Add(site);
        if (first) Missing($"M13-007 / M11-088 FindObjectOnTopOrUnderneathHelper 0x0062601C at {site}: the reference's or a candidate's slot +0x50/+0x2C is not " +
                           "produced for its class (SDK custom object, outside the stack's build), so that reference found nothing or that candidate was skipped; reported once per caller site");
        return found;
    }

    /// <summary>
    /// <c>FindObjectOnTopOrUnderneathHelper(obj, tol, defaultFilter, onTop)</c> with the default filter every inline caller builds (census
    /// FIND-ON-TOP-SAME-ROOT-1: all sets empty, no predicates, onlyLatest 0 and originMode 0, e.g. 0x00632E86..0x00632F02): the current origin
    /// only, every family, <c>obj</c>'s ID excluded, the same-root predicate, the first match in the walk order. The callers are
    /// <c>CarryingComponent::SetObjectAsAttachedToLift</c> 0x00632F14 (C10) and <c>DockingComponent::CanInteractWithObjectHelper</c> 0x0063C730 (C11).
    /// </summary>
    // fidelity: M13-007
    internal ObservableObject? FindObjectOnTopOrUnderneathDefaultFilter(ObservableObject obj, double toleranceMm, bool onTop, string site)
        => FindObjectOnTopOrUnderneathHelper(obj, toleranceMm, onTop, null, null, ignoreMarkerlessAndCustom: false, site: site); // callers keep their own gating (unchanged)

    /// <summary>
    /// P1 of the lambda 0x0062B9FC (census FIND-ON-TOP-SAME-ROOT-1 P1/P1a): <c>GetWithRespectTo(cand.GetPose(), refPose.GetParent(), tmp)</c> where
    /// <c>refPose = GetWithRespectToRoot(obj.GetPose())</c> (0x00626048). For an <c>obj</c> pose with a parent that parent is <c>obj</c>'s root, so the
    /// test is the same-root test (0x00845A62..0x00845A68); a root <c>obj</c> pose is copied (0x004DF65E..0x004DF66A), its parent is null and the call
    /// fails (0x00845A46..0x00845A58). Stack host convention, not engine behaviour: a flat legacy host-fixture pose with no parent, in a world with no
    /// native origin owner, stands for a pose in its object's origin (the same binding UpdatePoseOfStackedObjects already applies, see its
    /// GetNativeOrigin(obj.OriginId) step); it applies only while NativeOrigin is unbound (NativeDelocalization.cs binds it for the live robot).
    /// </summary>
    // fidelity: M13-007
    private bool SharesReferenceRoot(ObservableObject obj, uint objOrigin, ObservableObject candidate)
    {
        var reference = FrameNode(obj.NativePose, objOrigin, out bool referenceBound);
        if (reference is null) return false;
        if (!referenceBound && !obj.NativePose.HasParent) return false;                                // root obj pose: refPose.GetParent() is null
        return PoseTreeNode.HasSameRoot(reference, FrameNode(candidate.NativePose, candidate.OriginId, out _));
    }

    private PoseTreeNode? FrameNode(Pose3d pose, uint originId, out bool hostBound)
    {
        hostBound = NativeOrigin is null && pose.Node is not null && !pose.HasParent && pose.HasLegacyFrameInput;
        return hostBound ? GetNativeOrigin(originId).Node : pose.Node;
    }

    /// <summary>
    /// <c>BlockWorld::UpdateMarkerlessObjects(ts)</c> 0x00625704 (M11-037): <c>DeleteLocatedObjects</c> over the objects of family 6 and type 15
    /// (CliffDetection) whose predicate 0x0062B764 is true: the object's timestamp + 30000 is before ts ("RemovingExpired"); else false when the
    /// object's timestamp is not before ts; else true when its z lies within [robotZ, robotZ + 67.7] (0x42876666) and its footprint intersects the
    /// robot's bounding quad ("RemovingIntersectWithRobot"): the robot quad is <c>Robot::GetBoundingQuadXY(pose, 0)</c> (0x006257D6), the object's
    /// is its +0x50 quad at padding 0 (0x0062B83C), and the test is <c>robotQuad.Intersects(objectQuad)</c> (0x0062B842). The markerless quad
    /// itself is M11-091's partial build; a quad the stack cannot compute is a visible MISSING and keeps the object.
    /// </summary>
    // fidelity: M11-037
    public void UpdateMarkerlessObjects(uint timestamp, Pose3d robotPose)
    {
        using var frameMutation=EnterPoseMutation();
        var f = new BlockWorldFilter();
        f.AllowedFamilies.Add(ObjectFamily.MarkerlessObject);
        f.AllowedTypes.Add(ObjectType.CliffDetection);
        float robotZ = (float)robotPose.Translation.Z;
        // 0x006257A8..0x006257D6: Robot::GetBoundingQuadXY(robot pose, 0), computed once before the filter runs (captured at +0x14).
        var robotQuad = Cozmo.Robot.Manipulation.ObjectFootprint.RobotBoundingQuadXY(robotPose, 0f);
        f.Predicates.Add(o =>
        {
            if (unchecked(o.LastObservedTimestamp + 30000) < timestamp)
            {
                EmitPublicLog($"BlockWorld.UpdateMarkerlessObjects.RemovingExpired: object {o.ObjectId}");
                return true;
            }
            if (o.LastObservedTimestamp >= timestamp) return false;
            float z = (float)o.Pose.Translation.Z;
            if (!(z >= robotZ && z <= robotZ + 67.7f)) return false;                       // 0x0062B810..0x0062B82E (blt / bhi: NaN false)
            // 0x0062B830..0x0062B83C: the object's +0x50 quad at its world pose, padding 0; 0x0062B83E..0x0062B846: robotQuad.Intersects(objectQuad).
            Quadrilateral objectQuad;
            try { objectQuad = QuadFor(o); }
            catch (NotSupportedException)
            {
                Missing($"M11-091 UpdateMarkerlessObjects 0x0062B83C: the quad of object {o.ObjectId} is unbuilt for this pose; object kept");
                return false;
            }
            if (!robotQuad.Intersects(objectQuad)) return false;
            EmitPublicLog($"BlockWorld.UpdateMarkerlessObjects.RemovingIntersectWithRobot: object {o.ObjectId}");
            return true;
        });
        DeleteLocatedObjects(f);
    }

    private static double QuadArea(Vec2[] c)
    {
        var q = new[] { c[0], c[2], c[3], c[1] };
        double a = 0;
        for (int i = 0; i < 4; i++) a += q[i].X * q[(i + 1) % 4].Y - q[(i + 1) % 4].X * q[i].Y;
        return Math.Abs(a) / 2;
    }

    /// <summary>
    /// <c>ObservableObject::ClampPoseToFlat(Pose3d&amp;, Radians const&amp;)</c> 0x00877330..0x008774EC for a stack pose. The gate reads the pose's
    /// rotation with respect to its root (GetWithRespectToRoot 0x004DF628, called at 0x00877342..0x00877346; on failure the engine logs
    /// Pose3d.GetWithRespectToRoot.Failed and uses a default pose, which <see cref="Pose3d.GetWithRespectToRoot"/> reproduces); the correction is
    /// applied to the pose's own rotation (<see cref="ClampRotationToFlat"/>). When the engine returns true it has written only the rotation
    /// into its input (0x008774D0..0x008774E8): the result here is the input's translation, parent, name, ID and frame context with the new
    /// rotation. When it returns false the input is returned unchanged. The tolerance is narrowed to binary32 (every caller passes an engine
    /// binary32 word).
    /// </summary>
    // fidelity: M11-006
    public static Pose3d ClampPoseToFlat(Pose3d pose, double? toleranceRad = null)
    {
        var tolerance = new Radians((float)(toleranceRad ?? FlatClampAngleRad));                            // Radians ctor at the call sites
        Rotation3d root;
        using (var rootPose = pose.GetWithRespectToRoot()) root = rootPose.Quaternion;                    // C2 0x00877342..0x00877346
        if (!ClampRotationToFlat(pose.Quaternion, root, tolerance, out var rotation)) return pose;        // C6/C13/C16 return false
        // fidelity: M11-006, M11-044 — the engine writes the new rotation into the INPUT pose's own transform (GetTransform() 0x008774D0, vstr loop
        // 0x008774D6..0x008774E8); translation, parent, name and ID are untouched and no new pose is made. So the result keeps its input's parent and its
        // input's frame context (a parented, unflagged world pose stays a native world pose).
        var result = new Pose3d(rotation, pose.Translation, pose.Name) { Id = pose.Id };
        result.KeepInputFrameContextOf(pose);
        if(pose.HasParent){Pose3d parent=null!;if(pose.TryGetParent(ref parent))using(parent)result.SetParent(parent);}
        return result;
    }

    private static readonly float ClampEpsilon = BitConverter.UInt32BitsToSingle(0x3727C5AC);   // literal at 0x00877518, loaded 0x00877422

    /// <summary>
    /// The arithmetic of <c>ObservableObject::ClampPoseToFlat</c> 0x00877330..0x008774EC (census CLAMP-FLAT-NUMERICS-1 C3..C18), shared by the
    /// world clamps (<see cref="ClampPoseToFlat"/>) and the docking error signal (<c>NativeDockingGeometry.Clamp</c>). <paramref name="root"/> is the
    /// pose's rotation with respect to its root, <paramref name="local"/> its own rotation. Returns the engine's bool; when true,
    /// <paramref name="result"/> is the rotation the engine writes back, otherwise <paramref name="local"/>. acosf/cosf/sinf/sqrtf are the host's
    /// (M13-023(e)).
    /// </summary>
    // fidelity: M11-006
    internal static bool ClampRotationToFlat(Rotation3d local, Rotation3d root, Radians tolerance, out Rotation3d result)
    {
        result = local;
        Mat3 rootMatrix = root.Matrix();                                                   // C3 0x0087734A..0x0087735A
        int axis = RotatedParentAxis.GetNativeZ(rootMatrix);                               // C4 0x005507A0
        int column = Math.Abs(axis) - 1;                                                   // C8 table 0x008774FC..0x00877514
        float dominant = (float)rootMatrix[2, column];
        if (!(new Radians(MathF.Acos(MathF.Abs(dominant))) < tolerance)) return false;     // C5/C6 0x0087736A..0x00877384 (operator< 0x0084CD12)

        Mat3 matrix = local.Matrix();                                                      // C7 0x00877388..0x00877394
        float sign = axis > 0 ? 1f : -1f;                                                  // C9 0x008773A0..0x008773D0: (+-0, +-0, +-1)
        float zero = axis > 0 ? 0f : -0f;
        float x = (float)matrix[0, column], y = (float)matrix[1, column], z = (float)matrix[2, column];   // C10 0x0084986C
        float dot = x * zero;                                                              // C11 0x008773DE..0x0087740C
        dot += y * zero;
        dot += z * sign;
        float angle = new Radians(MathF.Acos(dot)).Value;                                  // C12 0x0087740E..0x0087741A
        if (MathF.Abs(angle) < ClampEpsilon) return false;                                 // C13 0x0087741E..0x00877440
        float crossX = y * sign - z * zero;                                                // C14 0x00877442..0x00877484
        float crossY = z * zero - x * sign;
        float crossZ = x * zero - y * zero;
        var unit = RotationVector3d.MakeUnit(new Vec3(crossX, crossY, crossZ));            // C15 0x0050E0C0
        if (unit.Length < ClampEpsilon) return false;                                      // C16 0x0087748C..0x008774AA
        result = Rotation3d.FromAngleAxis(angle, unit.Axis) * local;                       // C17 0x0084A506, C18 0x0084AC5C (q left, local right)
        return true;                                                                       // C20 0x008774EA
    }

    // ------------------------------------------------------------------------------ connected objects

    /// <summary>
    /// <c>BlockWorld::AddConnectedActiveObject(activeID, factoryID, type)</c> 0x0062302C (M11-041), returning the ObjectID or -1.
    /// <list type="number">
    /// <item>A signed <c>activeID &gt;= 5</c> warns InvalidActiveID and returns -1 (0x00623040, 0x0062305A..0x0062309E); a negative one passes.</item>
    /// <item>The slot occupied: the same factoryID and type returns that object's ID; otherwise a ConflictingActiveID error and
    ///   <c>RemoveConnectedActiveObject(activeID)</c> (0x006230A6..0x0062319E).</item>
    /// <item>A connected object with the same factoryID only logs FactoryIDAlreadyUsed (0x006231A2..0x0062328C).</item>
    /// <item><c>CreateActiveObjectByType</c>; null returns -1 (0x00623296..0x00623348).</item>
    /// <item>The located objects of the type in EVERY origin with this activeID: the first, r6: the same factoryID gives the new object r6's ID;
    ///   a factoryID of 0 in r6 adopts (a non-zero given factoryID and the activeID are written to every such object) and takes r6's ID; any other
    ///   factoryID is the MismatchedFactoryID error, <c>DeleteLocatedObjects</c> of r6's ID in the current origin and a fresh <c>SetID</c>
    ///   (0x0062339A..0x00623474, 0x006237E4..0x006238E6, 0x00623B76..0x00623E04).</item>
    /// <item>None with that activeID: every located object of the type in every origin: none gives a fresh <c>SetID</c>; otherwise each is marked Dirty
    ///   (<c>MarkObjectDirty(o, false)</c>, 0x00623550) and updated (activeID -1: both set; the same factoryID: activeID set; otherwise both set when
    ///   the given factoryID is not 0) and the new object takes the first one's ID (0x00623476..0x00623956).</item>
    /// <item>The new object is registered in the connected map with no pose and no PoseState (0x006239D0..0x00623A8C).</item>
    /// </list>
    /// </summary>
    // fidelity: M11-041
    public int AddConnectedActiveObject(int activeId, uint factoryId, ObjectType type)
    {
        using var frameMutation=EnterPoseMutation();
        if (activeId >= 5)
        {
            EmitPublicLog($"BlockWorld.AddConnectedActiveObject.InvalidActiveID: activeID {activeId}");
            return -1;
        }
        var occupant = GetConnectedActiveObjectByActiveIdHelper(activeId);
        if (occupant is not null)
        {
            if (occupant.FactoryId == factoryId && occupant.Type == type)
            {
                EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FoundMatchingObjectAtSameSlot: {occupant.Type} {occupant.ObjectId}");
                return (int)occupant.ObjectId;
            }
            EmitPublicLog($"BlockWorld.AddConnectedActiveObject.ConflictingActiveID: ActiveID:{activeId} found with factory 0x{occupant.FactoryId:x} {occupant.Type}. Disconnecting previous.");
            RemoveConnectedActiveObject(activeId);
        }
        var sameFactory = new BlockWorldFilter();
        sameFactory.Predicates.Add(o => o.FactoryId == factoryId);
        if (FindConnectedObjectHelper(sameFactory, null, true) is not null)
            EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FactoryIDAlreadyUsed: 0x{factoryId:x}");
        var created = CreateActiveObjectByType(type, activeId, factoryId);
        if (created is null) return -1;

        var withActiveId = new BlockWorldFilter { OriginMode = OriginMode.InAnyFrame };
        withActiveId.AllowedTypes.Add(type);
        withActiveId.Predicates.Add(o => o.ActiveId == activeId);
        var v1 = FindLocatedMatchingObjects(withActiveId);
        if (v1.Count > 0)
        {
            EmitPublicLog($"BlockWorld.AddConnectedActiveObject.ConflictingActiveID: Objects with ActiveID:{activeId} were found");
            var first = v1[0];
            if (first.FactoryId == factoryId)
            {
                EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FoundMatchingActiveObject: {first.Type} {first.ObjectId}");
                created.ObjectId = first.ObjectId;
            }
            else if (first.FactoryId == 0)
            {
                EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FoundMatchingActiveObjectThatWasNeverConnected: {first.Type} {first.ObjectId}");
                if (factoryId != 0)
                {
                    foreach (var o in v1)
                    {
                        if (o.IsActive) { o.FactoryId = factoryId; o.ActiveId = activeId; }
                        else EmitPublicLog("ObservableObject.SetFactoryID.NotActive: the object is not active");
                    }
                    EmitPublicLog($"BlockWorld.AddConnectedActiveObject.UpdateExistingObjectsFactoryID: 0x{factoryId:x}");
                }
                created.ObjectId = first.ObjectId;
            }
            else
            {
                EmitPublicLog($"BlockWorld.AddConnectedActiveObject.MismatchedFactoryID: object {first.ObjectId} has factory 0x{first.FactoryId:x}, connecting 0x{factoryId:x}");
                var del = new BlockWorldFilter();
                del.AllowedIds.Add(first.ObjectId);
                DeleteLocatedObjects(del);
                created.SetID();
            }
        }
        else
        {
            var ofType = new BlockWorldFilter { OriginMode = OriginMode.InAnyFrame };
            ofType.AllowedTypes.Add(type);
            var v2 = FindLocatedMatchingObjects(ofType);
            if (v2.Count == 0) created.SetID();
            else
            {
                foreach (var o in v2)
                {
                    MarkObjectDirty(o, false);
                    if (o.ActiveId == -1)
                    {
                        if (o.IsActive) { o.ActiveId = activeId; o.FactoryId = factoryId; }
                        else EmitPublicLog("ObservableObject.SetActiveID.NotActive: the object is not active");
                        EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FoundMatchingObjectWithNoActiveID: {o.Type} {o.ObjectId}");
                    }
                    else if (o.FactoryId == factoryId)
                    {
                        EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FoundIdenticalObjectOnDifferentSlot: {o.Type} {o.ObjectId}");
                        o.ActiveId = activeId;
                    }
                    else
                    {
                        EmitPublicLog($"BlockWorld.AddConnectedActiveObject.FoundOtherActiveObjectOfSameType: {o.Type} {o.ObjectId}");
                        if (factoryId != 0) { o.ActiveId = activeId; o.FactoryId = factoryId; }
                    }
                }
                created.ObjectId = v2[0].ObjectId;
            }
        }
        lock (_gate) _connectedObjects[(((int)created.Family), (int)created.Type, (int)created.ObjectId)] = created;
        return (int)created.ObjectId;
    }

    /// <summary>OV10 F1: types1-3 or13; unsupported types log Error and return null.</summary>
    // fidelity: M11-041
    private ObservableObject? CreateActiveObjectByType(ObjectType type, int activeId, uint factoryId)
    {
        if (!CubeGeometry.IsCube(type) && type != ObjectType.Charger_Basic)
        {
            Source(EngineLogLevel.Error, null, "CreateActiveObjectByType.UnsupportedObjectType",
                $"Cannot create active object for given '{CubeConnections.ObjectTypeName(type)}' object type");
            EngineErrorState.StoreAndMaybeBreak();
            return null;
        }
        var result=new ObservableObject(type, CubeGeometry.MarkersFor(type)) { ActiveId = activeId, FactoryId = factoryId, OriginId = CurrentOriginId };
        result.InitializeNativeMarkerTimes();return result;
    }

    /// <summary>
    /// OV10 C2: erase a matching connected entry and clear connection IDs on located instances in every origin.
    /// Return the saved ObjectID, retaining located pose/state; an erased ID -1 skips the remaining entries of that type.
    /// </summary>
    // fidelity: M11-041
    public int RemoveConnectedActiveObject(int activeId)
    {
        using var frameMutation=EnterPoseMutation();
        int id = -1;
        lock (_gate)
        {
            foreach (var family in _connectedObjects.GroupBy(k => k.Key.Family).ToArray())
            foreach (var type in family.GroupBy(k => k.Key.Type))
            foreach (var entry in type.ToArray())
            {
                if (entry.Value.ActiveId != activeId) continue;
                id = unchecked((int)entry.Value.ObjectId);
                _connectedObjects.Remove(entry.Key);
                if (id == -1) break; // Skip the remaining IDs in this type, then continue the outer walk.
                goto Found;
            }
        }
        return -1;
    Found:
        var filter = new BlockWorldFilter { OriginMode = OriginMode.InAnyFrame };
        filter.AllowedIds.Add(unchecked((uint)id));
        FindLocatedObjectHelper(filter, obj =>
        {
            if (obj.IsActive) obj.ActiveId = -1;
            else Source(EngineLogLevel.Warning,null,"ObservableObject.SetActiveID.NotActive",$"ID: {unchecked((int)obj.ObjectId)}");
            if (obj.IsActive) obj.FactoryId = 0;
            else Source(EngineLogLevel.Warning,null,"ObservableObject.SetFactoryID.NotActive",$"ID: {unchecked((int)obj.ObjectId)}");
        }, false);
        return id;
    }

    /// <summary>
    /// The connection half of <c>RobotToEngineImplMessaging::HandleActiveObjectConnectionState</c> 0x00533B3C (M11-041): the range test is
    /// unsigned (<c>cmp r7,#4; bhi</c> 0x00533B58), so an activeID above 4 (and a negative one, which the message cannot carry) never reaches
    /// <see cref="AddConnectedActiveObject"/>; a connection calls it and, for an ID other than -1, logs Connected (0x00533BF4) and calls
    /// <c>Robot::HandleConnectedToObject(activeID, factoryID, type)</c> (0x00533C34); a disconnection calls <see cref="RemoveConnectedActiveObject"/>
    /// (0x00533CA0). The caller in CozmoRobot retains this returned ID through the checked pool gate,
    /// common Recvd and ID-gated E2G tail (M11-085). CubeConnections owns the pool bodies; they are not repeated here.
    /// Returns the ObjectID, or -1.
    /// </summary>
    // fidelity: M11-041
    public int HandleActiveObjectConnectionState(uint activeId, uint factoryId, ObjectType type, bool connected)
    {
        using var frameMutation=EnterPoseMutation();
        if (activeId > 4) return -1;
        if (!connected)
        {
            return RemoveConnectedActiveObject((int)activeId);
        }
        int id = AddConnectedActiveObject((int)activeId, factoryId, type);
        if (id == -1) return -1;
        Source(EngineLogLevel.Info,"Unnamed","Robot.HandleActiveObjectConnectionState.Connected",
            $"Object {id} (activeID {activeId}, factoryID 0x{factoryId:x}, objectType '{CubeConnections.ObjectTypeName(type)}')");
        return id;
    }

    // ------------------------------------------------------------------------------------ origins

    /// <summary>
    /// <c>BlockWorld::UpdateObjectOrigins(oldOrigin, newOrigin)</c> 0x00620534 (M11-043), which <c>Robot::LocalizeToObject</c> 0x005154B0 calls at
    /// 0x00515992 after a successful <c>Rejigger</c> (census LOCALIZE-CROSS-ORIGIN-1 X10, 6a, 6b). Either ID equal to UnknownOriginID (0) is a VERIFY
    /// returning 1 (0x00620554..0x00620570). Otherwise it clears the confirmer (0x00620594) and runs lambda1 (0x00628E18) over every object of the old
    /// origin: a carried object's pose is copied as is (0x00628E72), any other is converted with <c>GetWithRespectTo(obj.pose, newOrigin)</c> through the
    /// pose tree (0x00628E82; a failure is the OriginFail error, result word 1, object skipped, 0x00628FB2..0x00629026). The counterpart in the new origin
    /// is, for a unique type, the located object with the same family, type and ID (0x00628F5E..0x0062904A) and, for a non-unique type, the closest
    /// object of that family and type to the object's OLD-origin pose within its <c>GetSameDistanceTolerance</c> (vt+0x30,
    /// <c>FindLocatedObjectClosestToHelper</c> 0x0061F8EC, 0x00628F8E..0x00628FAC). A found counterpart takes the moved object's ID, re-keyed when it
    /// differs; with none the object is cloned and the clone takes the ID; either way <c>SetObservationTimes</c> (0x006292DC) and <c>CopyWithNewPose</c>
    /// (0x006292EE, its result into the result word), and a clone is added with <c>AddLocatedObject</c> (0x0062931E). The old origin's entries are erased
    /// only when the LAST result word is 0 (0x00620642..0x0062064C); then <c>AddInExistingPose</c> over the current (new) origin (0x006206E0), the
    /// LocatedObjectStates broadcast (0x006206E6) and BlockConfigurationManager [+0xC] := 1 (0x006206EA); the result word is returned.
    /// </summary>
    // fidelity: M11-043
    public uint UpdateObjectOrigins(uint oldOriginId, uint newOriginId)
    {
        using var frameMutation=EnterPoseMutation();
        // 0x00620554 cmp r0,r4 / cmpne r0,r5 against PoseOriginList::UnknownOriginID (GOT 0x0103E978 -> 0x00C97B20, value 0) -> VERIFY, return 1.
        if (oldOriginId == UnknownOriginId || newOriginId == UnknownOriginId)
        {
            Source(EngineLogLevel.Error, null, "BlockWorld.UpdateObjectOrigins.OriginFail",
                "VERIFY(PoseOriginList::UnknownOriginID != oldOriginID && PoseOriginList::UnknownOriginID != newOriginID): Old and new origin IDs must not be Unknown");
            EngineErrorState.ErrorFlagSet = true; // 0x0062056A, sVerifyFailedReturnFalse.
            NativeForceFlush?.Invoke();
            return 1;
        }
        using var diagnostics = Pose3d.UseSourceLog((l,c,k,t)=>Source(l,c,k,t),NativeForceFlush);
        var newOrigin = GetNativeOrigin(newOriginId);                                                                 // 0x00620588 GetOriginByID(new)
        var snapshotOwner=NativeSnapshotOwner?.Invoke();
        ClearConfirmer();                                                                                              // 0x00620594
        uint flag = 0;
        var first = new BlockWorldFilter { OriginMode = OriginMode.Custom };
        first.AllowedOrigins.Add(oldOriginId);
        FindLocatedObjectHelper(first, o => MoveObjectToNewOrigin(o, newOriginId, newOrigin, ref flag), false);       // 0x0062060A..0x0062063E
        if (flag == 0)
        {
            var erased = new List<ObservableObject>();
            lock (_gate)                                                                                               // 0x00620642..0x0062064C
                foreach (var k in _located.Keys.Where(k => k.Origin == oldOriginId).ToList()) { erased.Add(_located[k]); _located.Remove(k); }
            ErasedObjectPosesDestroyed(erased);
        }
        FindLocatedObjectHelper(new BlockWorldFilter(), AddInExistingPose, false);                                     // 0x006206BE..0x006206E0
        if(snapshotOwner is {} owner)
        {
            if(!owner.Lifetime.Destroying && ReferenceEquals(NativeSnapshotOwner?.Invoke(),owner))BroadcastLocatedObjectStates(owner,()=>!owner.Lifetime.Destroying && ReferenceEquals(NativeSnapshotOwner?.Invoke(),owner)); // 0x006206E6
        }
        else UnbuiltBroadcastLocatedObjectStatesCalls++; // standalone fixture without a Robot/UI owner
        if(snapshotOwner is not null && (snapshotOwner.Lifetime.Destroying || !ReferenceEquals(NativeSnapshotOwner?.Invoke(),snapshotOwner)))return flag;
        NativeConfigurations?.ForceUpdate(); // source 0x006206EA, independent from host extension flags.
        if (BlockConfigurationManagerForceUpdate is { } force) force(); else if(NativeConfigurations is null)UnwiredForceUpdateCalls++;
        return flag;
    }

    /// <summary>
    /// The old origin's erase (__erase_unique 0x0062064C) destroys each old object, and with it its pose: <c>~PoseBase</c> 0x008450F4 removes the wrapper's
    /// owner (0x0084510A). When that leaves the node with no owner, <c>_areUnownedParentsAllowed</c> (GOT 0x0103FE58) is 0 and the node's shared control
    /// block still has other owners (0x0084511E..0x00845124), it is the VERIFY "PoseBase.Destructor.NotLastOwner" (sVerifyFailedReturnFalse 0x00845156 ->
    /// 0x0080D9A4: logged, no abort); then only the wrapper's own reference is released (0x0084515E), so the node lives on in whatever still holds it.
    /// In a carried-stack origin move that holder is the moved top cube's pose (and its confirmer entry's copy), parented to the OLD carried object's node by
    /// lambda1's copy (census CARRIED-ONTOP-BINDING-CENSUS-1 Q4; M11-084 A8-15): the node keeps its own parent, the lift, and its transform, so the top cube
    /// keeps following the lift. The stack's nodes are garbage collected, so the node survives here the same way; what this adds is the error log.
    /// The other owners are counted from what this world holds: located objects and confirmer entries whose pose is parented to the node.
    /// Not built: the error flag _errG (0x0080D9E8..0x0080D9F4), the call-stack dump and the logger provider's vtable +0x14 (0x0080DA1A..0x0080DA28): the
    /// original's error machinery (AGENTS.md "Failures that can happen here"); and the owner-count decrement itself, which only feeds later VERIFY logs.
    /// </summary>
    // fidelity: M11-043, M11-084
    private void ErasedObjectPosesDestroyed(List<ObservableObject> erased)
    {
        foreach (var o in erased)
        {
            if (o.NativePose.Node is not { } node || node.Owners != 1 || Pose3d.UnownedParentsAllowed) continue;    // 0x0084510A: this wrapper is the last owner
            int holders;
            lock (_gate)
                holders = _located.Values.Count(x => ReferenceEquals(x.NativePose.Node?.Parent, node))
                        + _confirmations.Values.Count(e => ReferenceEquals(e.Pose.Node?.Parent, node));
            if (holders == 0) continue;                                                                                // use_count() == 1: the node dies with it
            Source(EngineLogLevel.Error, null, "PoseBase.Destructor.NotLastOwner",
                "VERIFY(_node.use_count() == 1): Removing pose " + PoseDiagnostics.Integer(node.Id) + "(" + PoseDiagnostics.CString(node.Name) +
                ")'s node's last known owner, but it still has use_count=" + (1 + holders).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary><c>PoseOriginList::UnknownOriginID</c>: GOT 0x0103E978 -> 0x00C97B20, .rodata word 0.</summary>
    // fidelity: M11-043
    internal const uint UnknownOriginId = 0;

    // fidelity: M11-043 — lambda1 0x00628E18..0x00629390 (census X10, 6a, 6b).
    private void MoveObjectToNewOrigin(ObservableObject o, uint newOriginId, Pose3d newOrigin, ref uint result)
    {
        var pose = new Pose3d("");
        // fidelity: M11-043, M12-008 — IsCarryingObject 0x00628E60 -> 0x00633F88 is true for the carried object AND the one resting on it ([+0x14]), so the
        // top cube's pose is copied with its parent kept: the OLD carried object's pose node (census CARRIED-ONTOP-BINDING-CENSUS-1 C14, Q4).
        bool carried = Carrying(o.ObjectId);
        if (carried) pose.Assign(o.NativePose);                                                                        // 0x00628E60 / 0x00628E72: operator=
        else if (!Pose3d.GetWithRespectTo(o.NativePose, newOrigin, pose))                                              // 0x00628E82, newOrigin = [functor+8]
        {
            // 0x00628E88 beq 0x628FB2: sErrorF OriginFail (0x00BF8428, format 0x0062954C), errG, result word := 1 (0x00629022..0x00629024), object skipped.
            Source(EngineLogLevel.Error, null, "BlockWorld.UpdateObjectOrigins.OriginFail",
                FormattableString.Invariant($"Could not get object {unchecked((int)o.ObjectId)} w.r.t new origin {PoseDiagnostics.CString(newOrigin.Name)}"));
            EngineErrorState.StoreAndMaybeBreak();
            pose.Dispose();
            result = 1;
            return;
        }
        // 0x00628EA2..0x00628F4A: origin mode 3, allowed {new ID}, the object's family and type.
        var f = new BlockWorldFilter { OriginMode = OriginMode.Custom };
        f.AllowedOrigins.Add(newOriginId);
        f.AllowedFamilies.Add(o.Family);
        f.AllowedTypes.Add(o.Type);
        ObservableObject? counterpart;
        if (o.IsUnique)                                                                                                // 0x00628F54 vt+0x5C == 1
        {
            f.AllowedIds.Add(o.ObjectId);                                                                              // 0x0062902E..0x00629038
            f.Predicates.Add(x => x.IsUnique);                                                                         // 0x00628F5E..0x00628F7A
            counterpart = FindLocatedObjectHelper(f, null, true);                                                      // 0x0062904A, returnFirst 1
        }
        else
        {
            // 0x00628F9E vt+0x30 GetSameDistanceTolerance; 0x00628FA8 FindLocatedObjectClosestToHelper(obj.GetPose(), the OLD-origin pose read at
            // 0x00628F90, tolerance, filter), body 0x0061F8EC with the predicate 0x00627F9A.
            // Not reachable for a cube or the charger: their ObservableObject sub-vtables (ActiveCube _ZTV 0x0101CD24 + 0xC8, VTT entry 0x0101CE6C;
            // Charger _ZTV 0x0101E0F0 + 0xD4, VTT entry 0x0101E244) hold vt+0x5C = 0x004E3883 (at 0x0101CE48 and 0x0101E220), `movs r0,#1`, so both
            // take the unique branch above. The world holds only cubes, the charger (CubeGeometry.LookupMarker, CreateActiveObjectByType) and
            // markerless objects (handled here); the remaining non-unique class is the SDK CustomObject, and SDK mode is not supported (AGENTS.md).
            var customTolerance=o.CustomDefinition?.MatchTolerance;
            if ((customTolerance??MarkerlessObject.SameDistanceTolerance(o.Type)) is not { } tolerance)
                throw new NotSupportedException("MISSING: M11-043 UpdateObjectOrigins vt+0x30 GetSameDistanceTolerance for a non-unique object that is not a MarkerlessObject: the inventory reads only MarkerlessObject's slot (0x00502B06)");
            counterpart = NativeClosestSpatialQuery.Find(this, o.NativePose, tolerance, f);
        }
        if (counterpart is not null)                                                                                   // 0x00629066 cmp sb,#0
        {
            EmitPublicLog($"BlockWorld.UpdateObjectOrigins.ObjectOriginChanged: object {o.ObjectId} {o.Type}");
            if (counterpart.ObjectId != o.ObjectId)                                                                    // 0x00629174..0x0062922A
            {
                lock (_gate)
                {
                    _located.Remove(KeyOf(counterpart));
                    counterpart.ObjectId = o.ObjectId;
                    _located[KeyOf(counterpart)] = counterpart;
                }
                EmitPublicLog("BlockWorld.UpdateObjectOrigins.MovedSharedPointerDueToIDChange");
            }
            SetObservationTimes(counterpart, o);                                                                       // 0x006292DC
            result = CopyWithNewPose(counterpart, pose, o);                                                            // 0x006292EE / 0x006292F6
            if (carried) counterpart.NativeCarryingTree = o.NativeCarryingTree;                                        // stack machinery: the public world-frame view (no engine field)
        }
        else
        {
            EmitPublicLog($"BlockWorld.UpdateObjectOrigins.NoMatchFound: object {o.ObjectId} {o.Type}");
            var clone = o.CloneNative();                                                                               // 0x006292CC vtable[0]
            clone.ObjectId = o.ObjectId;                                                                               // 0x006292D4
            clone.OriginId = newOriginId;
            SetObservationTimes(clone, o);
            result = CopyWithNewPose(clone, pose, o);
            if (carried) clone.NativeCarryingTree = o.NativeCarryingTree;                                              // stack machinery: the public world-frame view (no engine field)
            AddLocatedObject(clone);                                                                                   // 0x0062931E "NoMatchingObjectInNewFrame"
        }
    }

    /// <summary>
    /// <c>Vision::ObservableObject::SetObservationTimes(other)</c> 0x00877706 (census 6b): dst[+0x1C] := max_u32(dst[+0x1C], other[+0x1C]) (0x00877708..0x00877716),
    /// then the positional marker walk taking the u32 maximum of each pair's +0x50 (0x00877718..0x0087773E), the shape <see cref="UpdateMarkerObservationTimes"/> ports.
    /// </summary>
    // fidelity: M11-043
    internal static void SetObservationTimes(ObservableObject dst, ObservableObject other)
    {
        dst.LastObservedTimestamp = Math.Max(dst.LastObservedTimestamp, other.LastObservedTimestamp);
        UpdateMarkerObservationTimes(dst, other);
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::CopyWithNewPose(obj, newPose, src)</c> 0x00506EF8: <c>obj->SetPose(newPose, src.fromDistance, src.PoseState)</c>
    /// (vtable +0x28, 0x00506F02..0x00506F16), so the moved or cloned object takes the SOURCE's state and nothing is set Dirty; then the entry for the
    /// object's ID is created when absent and its pose set. Returns 0.
    /// </summary>
    // fidelity: M11-043
    internal uint CopyWithNewPose(ObservableObject obj, Pose3d newPose, ObservableObject src)
    {
        obj.SetPose(newPose, src.FromDistance, src.PoseState);
        var entry = EntryForOrCreate(obj.ObjectId);
        obj.Confirmation = entry;
        entry.Pose = newPose;
        return 0;
    }

    /// <summary><c>ObjectPoseConfirmer::AddInExistingPose(obj)</c> 0x00506F48: an entry keyed by the object's ID with count, misses, times and pointer all zero and the object's current pose; an entry already there is kept (emplace).</summary>
    // fidelity: M11-043, M11-070
    private void AddInExistingPose(ObservableObject obj)
    {
        LogCallbackDeferral.RunGated(_gate,()=>
        {
            if (!_confirmations.TryGetValue((int)obj.ObjectId, out var entry))
                _confirmations[(int)obj.ObjectId] = entry = new PoseConfirmation{Pose=new Pose3d("")};
            entry.Pose.Assign(obj.NativePose); // C5: existing entry keeps counts/times, but always assigns the native pose.
            obj.Confirmation = entry;
        });
    }

    /// <summary><c>ObjectPoseConfirmer::Clear()</c> 0x005077EC: every entry, with all its counts and misses, is dropped.</summary>
    // fidelity: M11-043
    internal void ClearConfirmer()
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate)
        {
            foreach (var o in _located.Values) o.Confirmation = null;
            foreach (var o in _forgotten.Values) o.Confirmation = null;
            foreach (var entry in _confirmations.Values) entry.Pose.Dispose();
            _confirmations.Clear();
        }
    }

    // ----------------------------------------------------------------------- what the rest of the stack calls

    /// <summary>
    /// A cube that reports movement over the radio has a Dirty pose until it is seen again.
    ///
    /// <c>RobotToEngineImplMessaging::HandleActiveObjectMoved</c> 0x00533E30 calls
    /// <c>ObjectPoseConfirmer::MarkObjectDirty(object, false)</c> at 0x0053413C behind one guard, at
    /// 0x00534116: the robot must not be carrying the object <em>and</em> its pose state must be exactly
    /// Known. Either condition failing skips the call, which is why a cube on the lift reporting its own
    /// motion does not dirty the pose the lift is holding it at.
    /// </summary>
    // fidelity: M11-009
    // fidelity: M4-009, M11-009 — manager-checked 0x00534924..0x0053494A.
    // Two-argument entry is the preserved host/test boolean adapter, with no native timestamp input.
    internal void ApplyMovedOrStopped(ObservableObject matched,bool moving)=>ApplyMovedOrStoppedCore(matched,moving,null);
    internal void ApplyMovedOrStopped(ObservableObject matched,bool moving,uint timestamp)=>ApplyMovedOrStoppedCore(matched,moving,timestamp);
    private void ApplyMovedOrStoppedCore(ObservableObject matched,bool moving,uint? timestamp)
    {
        using var frameMutation=EnterPoseMutation();
        bool carried=IsCarryingObject?.Invoke(matched.ObjectId)==true;
        if(!carried && matched.PoseState==PoseState.Known)MarkObjectDirty(matched,false); // 0x0053413C -> SetPoseStateHelper
        lock (_gate)
        {
            if(timestamp is {} stamp)matched.SetNativeMotionState(moving,stamp);else matched.IsMoving=moving;
        }
    }

    // fidelity: M4-023
    /// <summary>
    /// The expiry tail of <c>BlockTapFilterComponent::Update</c> for one key whose isIgnoring flag was just cleared (0x0063128A..0x00631360): a filter over
    /// every origin (mode 2) with the predicate <c>IsActive() == 1 &amp;&amp; ID == key</c> (0x00631836..0x0063184C), FindLocatedMatchingObjects at 0x006312E6. Then,
    /// once per key and before any marking, the engine looks up the connected object with the key's ObjectID value passed as an active ID
    /// (0x006312EE..0x006312FA) and, only if one is found, logs ExpiredTap with that object's ID (+0x18; 0x0063130C..0x0063131A), whether or not anything
    /// matched. Then each match whose pose state (+0x24) is Known (1) gets <c>ObjectPoseConfirmer::MarkObjectDirty([Robot+0x26C], obj, false)</c>
    /// (0x0063134C..0x00631360). No connected cube is needed for the marking.
    /// </summary>
    internal void MarkTapExpiredDirty(uint objectId)
    {
        using var frameMutation=EnterPoseMutation();
        var filter = new BlockWorldFilter { OriginMode = OriginMode.InAnyFrame };
        filter.Predicates.Add(o => o.IsActive && o.ObjectId == objectId);
        var matches = FindLocatedMatchingObjects(filter).ToList();
        if (objectId <= int.MaxValue && GetConnectedActiveObjectByActiveIdHelper((int)objectId) is { } logged)
            Source(EngineLogLevel.Debug, "BlockTapFilterComponent", "BlockTapFilterComponent.Update.ExpiredTap", $"Marking object {unchecked((int)logged.ObjectId)} as dirty due to tap timeout");
        foreach (var obj in matches)
        {
            if (obj.PoseState != PoseState.Known) continue;
            MarkObjectDirty(obj, false);
        }
    }

    public void MarkDirty(uint objectId)
    {
        using var frameMutation=EnterPoseMutation();
        var o = GetLocatedObjectByIdHelper(objectId);
        if (o is null || o.PoseState != PoseState.Known) return;
        MarkObjectDirty(o, false);
    }

    /// <summary>
    /// Places an object the robot is holding. The engine does not do this by assignment - the object is
    /// parented to the lift and follows it - but the effect on the world model is the same, and this is
    /// the only way anything moves an object here without having seen it.
    /// </summary>
    public void SetCarriedPose(uint objectId, Pose3d pose)
    {
        using var frameMutation=EnterPoseMutation();
        if (GetLocatedObjectByIdHelper(objectId) is { } o) LogCallbackDeferral.RunGated(_gate,()=>o.Pose=pose);
    }

    /// <summary>
    /// Legacy flat-pose test adapter. Production put-down uses ApplyRobotRelativeObservation and preserves its native node.
    /// </summary>
    internal void DetachFromLift(ObservableObject o, Pose3d pose)
    {
        using var frameMutation=EnterPoseMutation();
        LogCallbackDeferral.RunGated(_gate,()=>{o.Pose=pose;o.NativeCarryingTree=false;});
    }

    /// <summary>
    /// An object the robot has just let go of: still located, at the pose it was released at, but Dirty.
    /// <c>SetCarriedObjectAsUnattached</c> 0x006333D4 re-registers it through
    /// <c>AddRobotRelativeObservation(object, poseWrtRobot, PoseState 2)</c>, and 2 is Dirty.
    /// </summary>
    public void MarkReleased(uint objectId)
    {
        using var frameMutation=EnterPoseMutation();
        var o = GetObjectById(objectId);
        if (o is null) return;
        PoseState prev;
        lock (_gate) { prev = o.PoseState; o.PoseState = PoseState.Dirty; }
        if (prev == PoseState.Dirty) return;
        DeliverPublic(PoseStateChanged,o,prev,PoseState.Dirty);
    }

    /// <summary>
    /// The pose write of the two <c>ObjectPoseConfirmer</c> relative-observation entry points <c>SetObjectAsAttachedToLift</c> calls
    /// (<c>AddObjectRelativeObservation</c> 0x00506CD8, <c>AddLiftRelativeObservation</c> 0x00506E5C; M12-008): the pose, the pose state, the confirmer's
    /// reference pose and (when given) the sighting count are set under the world's lock, and the pose-changed broadcast follows (0x00506D48, 0x00506E9E;
    /// <see cref="BroadcastObjectPoseChanged"/>, which raises <see cref="PoseStateChanged"/> when the state changed, as <see cref="MarkReleased"/> and
    /// <see cref="MarkDirty"/> do). <c>SetObjectAsAttachedToLift</c>'s <c>AddObjectRelativeObservation</c> now goes through
    /// <see cref="ApplyObjectRelativeObservation"/>; this method has no production caller left.
    /// </summary>
    // fidelity: M12-008
    internal void ApplyRelativeObservation(ObservableObject obj, Pose3d pose, PoseState state, int? confirmationCount)
    {
        using var frameMutation=EnterPoseMutation();
        PoseState prev=default;Pose3d? oldPose=null;
        try
        {
            LogCallbackDeferral.RunGated(_gate,()=>
            {
                prev = obj.PoseState; oldPose = new Pose3d(obj.NativePose);             // own pose, parent kept (0x00506D1C, 0x00506D2C), not the public flat view
                obj.SetPose(pose, -1.0, state);
                var entry = EntryForOrCreate(obj.ObjectId);
                obj.Confirmation = entry;
                entry.Pose = pose;
                if (confirmationCount is { } count) entry.Count = count;
            });
            BroadcastObjectPoseChanged(obj, oldPose, prev);
        }
        finally { oldPose?.Dispose(); }
    }

    /// <summary>
    /// <c>ObjectPoseConfirmer::AddObjectRelativeObservation(obj, pose, objSeen)</c> 0x00506CD8 as <c>SetObjectAsAttachedToLift</c> calls it (M12-008,
    /// census LIFT-RELATIVE-OBSERVATION-PARENT-1 rows 12..12b): the object found (0x00506CE6..0x00506CF6); <c>SetLocalizedTo(nullptr)</c> when
    /// [robot+0x2B8] equals its ID (0x00506D02..0x00506D0E); the old pose and state kept (0x00506D1C, 0x00506D2C); vtable +0x28
    /// <c>SetPose(pose as given, -1.0f, Dirty)</c> (0x00506D30..0x00506D3E), which assigns transform AND parent in place, never flattened
    /// (0x004EF5A2); the broadcast (0x00506D48); then the confirmer entry's pose (+0x18, 0x00506DCA..0x00506DD0) and +0x2C = objSeen's last-observed
    /// time [objSeen+0x1C] (0x00506DDC/0x00506DEA); no count write; returns 0 (0x00506DEC, the only return).
    /// </summary>
    // fidelity: M12-008
    internal uint ApplyObjectRelativeObservation(ObservableObject obj, Pose3d pose, ObservableObject observed)
    {
        using var frameMutation=EnterPoseMutation();
        if (GetLocatedObjectByIdHelper(obj.ObjectId) is null)
        {
            // Census row 12c (0x00506D56..0x00506DA4): unreachable from SetObjectAsAttachedToLift, which passes a located object it just found.
            Missing("M12-008 AddObjectRelativeObservation 0x00506D56..0x00506DA4 NotABlockWorldObject branch is not built (unreachable from SetObjectAsAttachedToLift); nothing written");
            return 0;
        }
        if (LocalizedToObjectId == obj.ObjectId) SetLocalizedTo(null);           // 0x00506D02..0x00506D0E
        PoseState prev=default;Pose3d oldPose=null!;
        LogCallbackDeferral.RunGated(_gate,()=>
        {
            prev = obj.PoseState; oldPose = new Pose3d(obj.NativePose);          // 0x00506D1C, 0x00506D2C
            obj.SetPose(pose, -1.0f, PoseState.Dirty);                          // 0x00506D30..0x00506D3E: transform and parent as given
            // Stack machinery (public API view, not an engine field): an object whose node is a child of another object's node is
            // reported in the world frame by ObservableObject.Pose, as DockingSystem already does after the attach.
            if (pose.Node?.Parent is { Parent: not null }) obj.NativeCarryingTree = true;
        });
        try { BroadcastObjectPoseChanged(obj, oldPose, prev); }                 // 0x00506D48
        finally { oldPose.Dispose(); }
        LogCallbackDeferral.RunGated(_gate,()=>
        {
            var entry = EntryForOrCreate(obj.ObjectId);
            obj.Confirmation = entry;
            entry.Pose = pose;                                                  // +0x18, 0x00506DCA..0x00506DD0: parent kept
            entry.LastPoseUpdatedTime = observed.LastObservedTimestamp;         // +0x2C = [objSeen+0x1C], 0x00506DDC/0x00506DEA
        });
        return 0;                                                               // 0x00506DEC
    }

    // fidelity: M13-040 -- A2-A9, SetOnCharger 0x005119AA..0x00511B4C.
    internal ObservableObject ObserveChargerFromContacts(Pose3d robotPose)
    {
        using var mutation = EnterPoseMutation();
        using var dock = ChargerGeometry.DockPoseRelativeToRobot(robotPose);
        var filter = new BlockWorldFilter();
        filter.AllowedFamilies.Add(ObjectFamily.Charger);
        filter.AllowedTypes.Add(ObjectType.Charger_Basic);
        var charger = FindLocatedObjectHelper(filter, null, true);
        if (charger is null)
        {
            charger = CreateActiveObjectByType(ObjectType.Charger_Basic, -1, 0)!;
            var connected = FindConnectedObjectHelper(filter, null, false);
            if (connected is not null) charger.ObjectId = connected.ObjectId;
            else if(NativeSnapshotOwner?.Invoke() is {} owner && owner.Engine.Options.C2.MapFreshOrigin && owner.C2FreshChargerId is uint preserved)
                charger.ObjectId=preserved;
            else charger.SetID();
        }
        AddContactChargerObservation(charger, dock, robotPose);
        return charger;
    }

    // fidelity: M13-040 -- Known/new-object branch of AddRobotRelativeObservation 0x00506B70..0x00506C48.
    private void AddContactChargerObservation(ObservableObject obj, Pose3d pose, Pose3d robotPose)
    {
        using var copy = new Pose3d(pose);
        copy.SetParent(robotPose);
        using (var root = copy.GetWithRespectToRoot()) copy.Assign(root);
        bool existing = GetLocatedObjectByIdHelper(obj.ObjectId) is not null;
        using var oldPose = existing ? new Pose3d(obj.NativePose) : null;
        var oldState = obj.PoseState;
        obj.SetContactObservationPose(copy); // Known skips state2's SetLocalizedTo(null); -1 preserves distance.
        obj.PoseNameNode!.Parent = OriginNode?.Invoke(obj.OriginId);
        if (existing) BroadcastObjectPoseChanged(obj, oldPose, oldState);
        else AddLocatedObject(obj); // obstacle deletion, insertion and null-old-pose Invalid broadcast
        LogCallbackDeferral.RunGated(_gate, () =>
        {
            var entry = EntryForOrCreate(obj.ObjectId);
            obj.Confirmation = entry;
            entry.Count = 1;
            entry.Pose = copy;
            entry.LastPoseUpdatedTime = obj.LastObservedTimestamp;
        });
    }

    // fidelity: M12-045 -- AddRobotRelativeObservation 0x00506B78..0x00506C48; caller guarantees located object.
    internal void ApplyRobotRelativeObservation(ObservableObject obj, Pose3d pose, Pose3d robotPose)
    {
        using var frameMutation=EnterPoseMutation();
        using var copy=new Pose3d(pose);copy.SetParent(robotPose);
        using(var root=copy.GetWithRespectToRoot())copy.Assign(root);
        WritePoseHelper(obj,copy,-1.0,PoseState.Dirty,carryingObservation:true);
        LogCallbackDeferral.RunGated(_gate,()=>
        {
            var entry=EntryForOrCreate(obj.ObjectId);obj.Confirmation=entry;
            entry.Count=1;entry.Pose=copy;entry.LastPoseUpdatedTime=obj.LastObservedTimestamp;
        });
    }

    // fidelity: M12-027 — AddLiftRelativeObservation direct body only.
    internal void ApplyLiftObservation(ObservableObject obj, Pose3d pose)
    {
        using var frameMutation=EnterPoseMutation();
        PoseState prev=default;Pose3d oldPose=null!;
        LogCallbackDeferral.RunGated(_gate,()=>
        {
            prev = obj.PoseState; oldPose = new Pose3d(obj.NativePose);
            obj.SetPose(pose, -1.0f, PoseState.Known);
        });
        // fidelity: M12-027 — SetPose, broadcast, then confirmer entry (0x00506E94/9E/EC0..ED6).
        try { BroadcastObjectPoseChanged(obj, oldPose, prev); }
        finally { oldPose.Dispose(); }
        LogCallbackDeferral.RunGated(_gate,()=>
        {
            var entry = EntryForOrCreate(obj.ObjectId);
            obj.Confirmation = entry;
            entry.Count = 1; // 0x00506ECC, before Pose3d assignment.
            entry.Pose = pose; // argument pose, assigned in place, not the post-broadcast object pose.
            entry.LastPoseUpdatedTime = obj.LastObservedTimestamp;
        });
    }

    /// <summary>
    /// Records what the cube's radio says about its own motion; see <see cref="ObservableObject.IsMoving"/>. It is set on the connected object (the one
    /// <c>HandleActiveObjectMoved</c> finds, whose <c>IsMoving</c> <c>UpdatePoseInInstance</c> reads) and on the located objects with the ID.
    /// </summary>
    // fidelity: M4-009 — connected-object SetIsMoving 0x005343C8..0x00534402 / 0x00534A62..0x00534AA0.
    internal void SetConnectedMoving(uint objectId,bool moving,uint timestamp)
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate)
            foreach (var o in _connectedObjects.Values) if (o.ObjectId == objectId) o.SetNativeMotionState(moving,timestamp);
    }

    // Preserved host/test bool-only adapter: no recovered engine timestamp is supplied or invented.
    public void SetMoving(uint objectId, bool moving)
    {
        using var frameMutation=EnterPoseMutation();
        lock (_gate)
        {
            foreach (var o in _located.Values) if (o.ObjectId == objectId) o.IsMoving = moving;
            foreach (var o in _connectedObjects.Values) if (o.ObjectId == objectId) o.IsMoving = moving;
        }
    }

    /// <summary>
    /// The robot has been delocalized: it is in a new origin, and everything that was located in the old
    /// one is in a coordinate frame that no longer exists.
    ///
    /// <c>Robot::Delocalize</c> 0x00510A24 allocates a new origin, puts the robot at it, clears the pose
    /// confirmer, and moves only what the robot is carrying into the new origin
    /// (<c>BlockWorld::UpdateObjectOrigin</c> for each carried object, 0x00510CF0);
    /// <c>BlockWorld::OnRobotDelocalized</c> 0x006249C4 then deletes what is left in origins nobody
    /// references and asks the map component for a fresh map for the new origin
    /// (<c>CreateLocalizedMemoryMap</c>). So an object that is not being carried stops being located - its
    /// pose is not stale by a little, it is expressed in a frame that has gone.
    ///
    /// Returns the objects that stopped being located.
    /// </summary>
    // fidelity: M11-019
    public IReadOnlyList<ObservableObject> OnRobotDelocalized(IReadOnlySet<uint>? carriedObjectIds = null)
    {
        using var frameMutation=EnterPoseMutation();
        if(DelocalizeRuntime is {} runtime){runtime();return Array.Empty<ObservableObject>();}
        return FinishDelocalization(CurrentOriginId); // Standalone world entry has no Robot owner.
    }

    /// <summary>
    /// <c>MarkObjectUnknown</c> on request (LOCAL: used when a cube disconnects, and by the manipulation code): the object leaves the located
    /// map with its state Unknown and stays readable by ID. NOT the engine's <c>MarkObjectUnknown</c> (see <see cref="MarkObjectUnknown"/>),
    /// which deletes the object and its stack.
    /// </summary>
    public void MarkUnknown(uint objectId)
    {
        using var frameMutation=EnterPoseMutation();
        ObservableObject? o; PoseState prev;
        lock (_gate)
        {
            o = _located.Values.FirstOrDefault(x => x.ObjectId == objectId && x.OriginId == CurrentOriginId);
            if (o is null || o.PoseState == PoseState.Unknown) return;
            prev = o.PoseState; o.PoseState = PoseState.Unknown;
            _located.Remove(KeyOf(o));
            _forgotten[o.ObjectId] = o;
        }
        DeliverPublic(PoseStateChanged,o,prev,PoseState.Unknown);
    }

    /// <summary>Distance between a located object and a robot pose, millimetres, or null.</summary>
    public double? DistanceFromRobotMm(uint objectId, Pose3d robotPose)
    {
        var o = GetLocatedObjectById(objectId);
        return o is null ? null : (o.Pose.Translation - robotPose.Translation).Length;
    }
}

/// <summary>
/// <c>PotentialObjectsForLocalizingTo</c> (M11-044): a stack local of <c>AddAndUpdateObjects</c> (constructed at 0x00620B0C, destroyed at 0x0062130E) holding a
/// <c>map&lt;rootOriginID, ObservedAndMatchedPair&gt;</c>. <see cref="Gate"/> (this+0x10) is <c>([Robot+0x2B8] != -1) ? byte [Robot+0x2BC] : 1</c>, computed once
/// (0x00512B56..0x00512B8E). <c>Insert</c> is 0x0050CE00..0x0050D120 and <c>UseDiscardedObservation</c> 0x0050CD90..0x0050CDFC; the rules are those of
/// 20260929-R-VIS-M11-gap3-insert.md P0..P8. This is the path that refreshes an already-confirmed object's pose (Case X1..X4 there): a sighting inside the match tolerance
/// skips <c>AddVisualObservation</c> in <c>AddAndUpdateObjects</c>, and <c>Insert</c> reaches it through <c>UseDiscardedObservation</c>.
/// </summary>
// fidelity: M11-044
internal sealed class PotentialObjectsForLocalizingTo
{
    /// <summary><c>ObservedAndMatchedPair</c>: the observed instance, the matched object, the distance (+0x14) and the flag byte (+0x18) that says <c>AddVisualObservation</c> was already called.</summary>
    internal sealed class Pair
    {
        public ObservableObject Observed = null!;
        public ObservableObject Matched = null!;
        public float Dist;
        public bool Flag;
    }

    private readonly BlockWorld _w;
    private readonly Func<uint,Pose3d?>? _computedPose;
    private readonly Func<uint,bool>? _cameraMovingAt;
    private readonly SortedDictionary<uint, Pair> _map = new();

    public PotentialObjectsForLocalizingTo(BlockWorld world,Func<uint,Pose3d?>? computedPose=null, Func<uint,bool>? cameraMovingAt=null)
    {
        _w = world;
        _computedPose = computedPose;
        _cameraMovingAt = cameraMovingAt;
        bool localized = _w.LocalizedToObjectId is not null;
        Gate = (localized ? _w.RobotMovedSinceLocalized : true) &&
            _w.NativeSnapshotOwner?.Invoke()?.C2HeadingCalibrating!=true; // C2 calibration measures raw yaw; do not relocalize on its marker frames.
    }

    /// <summary>this+0x10: "the robot is not localized, or has moved since it last localized".</summary>
    public bool Gate { get; }

    public IReadOnlyDictionary<uint, Pair> Pairs => _map;

    private static readonly Vec3 SameRobotTolerance = new(1, 1, 1);
    private static readonly double SameRobotAngle = BitConverter.Int32BitsToSingle(0x3C8EFA35);         // the engine's float literal, widened

    /// <summary>
    /// <c>Insert(observed, matched, dist, flag)</c>; returns 1 when the pair was stored, kept against or replaced another, and 0 otherwise.
    /// <list type="number">
    /// <item>P2 discard: <c>(250.0f + 1e-5f) &lt; dist</c>, or <see cref="Gate"/> false, or <c>CouldUseObjectForLocalization(matched) == 0</c> (0x0050CE64..0x0050CE8E; a NaN
    ///   distance does not discard). P3: a discarded pair whose matched object is in the world origin goes to <c>UseDiscardedObservation(pair, wasCameraMoving)</c>; return 0.</item>
    /// <item>P4: return 0 when <c>MovementComponent+0xA</c> (head not in position) or +0xC (wheels moving) is set or the camera was moving (0x0050CE92..0x0050CEB0).</item>
    /// <item>P5, only for a matched object in the world origin: the robot poses at the matched object's last pose update and at ts (both <c>GetComputedStateAt</c> calls must succeed) the
    ///   same within (1,1,1) mm and 1 degree while the observed and matched poses are NOT: <c>UseDiscardedObservation(pair, false)</c>; return 0 (0x0050CEB4..0x0050CF86, 0x0050D122).</item>
    /// <item>P6: one pair per matched pose root: none: store, return 1; a stored pair at least as near as the new one (a NaN compares here): keep it, and a new pair in the world origin goes to
    ///   <c>UseDiscardedObservation(new, false)</c>; a nearer new pair replaces it and, when the root is the current origin, the old one goes to <c>UseDiscardedObservation(old, false)</c>.</item>
    /// </list>
    /// </summary>
    public int Insert(ObservableObject observed, ObservableObject matched, float dist, bool flag, bool wasCameraMoving)
    {
        var pair = new Pair { Observed = observed, Matched = matched, Dist = dist, Flag = flag };
        uint ts = observed.LastObservedTimestamp;
        bool inWorldOrigin = matched.OriginId == _w.CurrentOriginId;            // Robot::IsPoseInWorldOrigin (0x0050CE54)
        bool could = _w.CouldUseObjectForLocalization(matched);                  // 0x0050CE5E
        float threshold = (float)BlockWorld.MaxLocalizationDistanceMm + 1e-5f;
        if (threshold < dist || !Gate || !could)
        {
            if (inWorldOrigin) UseDiscardedObservation(pair, _cameraMovingAt?.Invoke(ts) ?? wasCameraMoving);   // 0x0050CFE2
            return 0;
        }
        var mc = _w.MovementBytes?.Invoke() ?? (false, false);
        if (mc.HeadNotInPosition || mc.WheelsMoving || (_cameraMovingAt?.Invoke(ts) ?? wasCameraMoving)) return 0;
        if (inWorldOrigin)
        {
            uint lastUpdated = _w.EntryFor(matched.ObjectId)?.LastPoseUpdatedTime ?? 0;   // GetLastPoseUpdatedTime 0x0050780C
            var a = (_computedPose ?? _w.ComputedRobotPoseAt)?.Invoke(lastUpdated);
            var b = a is null ? null : (_computedPose ?? _w.ComputedRobotPoseAt)?.Invoke(ts);
            if (a is { } pa && b is { } pb && pb.IsSameAs(pa, SameRobotTolerance, SameRobotAngle, out _)
                && !observed.Pose.IsSameAs(matched.Pose, SameRobotTolerance, SameRobotAngle, out _))
            {
                UseDiscardedObservation(pair, false);                            // 0x0050D122
                return 0;
            }
        }
        uint key = matched.OriginId;                                             // matched->GetPose().GetRootID()
        if (!_map.TryGetValue(key, out var stored)) { _map[key] = pair; return 1; }
        if (!(dist < stored.Dist))
        {
            if (inWorldOrigin) UseDiscardedObservation(pair, false);             // 0x0050D108..0x0050D120
            return 1;
        }
        if (key == _w.CurrentOriginId) UseDiscardedObservation(stored, false);   // 0x0050D030..0x0050D046
        _map[key] = pair;
        return 1;
    }

    /// <summary>
    /// <c>UseDiscardedObservation(pair, b)</c> 0x0050CD90: nothing when the pair's flag says <c>AddVisualObservation</c> already ran (0x0050CDE0); otherwise
    /// <c>AddVisualObservation(observed, matched, b, dist)</c> (0x0050CDF6) with the result ignored.
    /// </summary>
    public void UseDiscardedObservation(Pair pair, bool b)
    {
        if (pair.Flag) return;
        _w.AddVisualObservation(pair.Observed, pair.Matched, b, pair.Dist);
    }

    /// <summary>
    /// <c>LocalizeRobot()</c> 0x0050D1CC..0x0050D4DA. Empty map: 0. One entry whose key is the current origin: <c>LocalizeToObject(observed, matched)</c>; a non-zero result is the
    /// LocalizeFailure error and is returned (0x0050D2D4..0x0050D34E). Otherwise (more than one entry, or one in another origin): every pair is copied into a multimap ordered by distance,
    /// farthest first; when the first one's matched object is not in the current origin, the first whose matched object is has its ID value set to the matched object's and its matched
    /// pointer cleared (StoringMatchedObjectID, 0x0050D354..0x0050D3D6); each is then localized to in order, a cleared one through <c>GetLocatedObjectByIdHelper(id)</c> (a null one warns
    /// MissingMatchedObjectInCurrentFrame and is skipped), a failure warning CrossFrameLocalizeFailure; the result is 1 if any failed (0x0050D3DA..0x0050D4D2). It writes nothing but what
    /// <c>LocalizeToObject</c> writes (<see cref="BlockWorld.LocalizeToObject"/>, including its cross-origin branch).
    /// </summary>
    public uint LocalizeRobot()
    {
        _w.UnbuiltLocalizeRobotCalls++;
        if (_map.Count == 0) return 0;
        uint cur = _w.CurrentOriginId;
        if (_map.Count == 1 && _map.Keys.First() == cur)
        {
            var only = _map.Values.First();
            uint r = _w.LocalizeToObject(only.Observed, only.Matched);
            if (r != 0)
            {
                // fidelity: M11-044 — single path failure (census callers): sErrorF with O's type and E's ID, errG, the raw code.
                _w.SourceLine(EngineLogLevel.Error, null, "PotentialObjectsForLocalizingTo.LocalizeRobot.LocalizeFailure",
                    FormattableString.Invariant($"Failed to localize to {Cozmo.Robot.CubeConnections.ObjectTypeName(only.Observed.Type)} object {unchecked((int)only.Matched.ObjectId)}."));
                EngineErrorState.StoreAndMaybeBreak();
            }
            return r;
        }
        var list = _map.Values.OrderByDescending(p => p.Dist).Select(p => (Pair: p, Matched: (ObservableObject?)p.Matched, Id: p.Matched.ObjectId)).ToList();
        if (list[0].Pair.Matched.OriginId != cur)
        {
            int i = list.FindIndex(e => e.Pair.Matched.OriginId == cur);
            if (i >= 0)
            {
                _w.LogLine($"PotentialObjectsForLocalizingTo.LocalizeRobot.StoringMatchedObjectID: Match in current frame not farthest. Storing ID={list[i].Pair.Matched.ObjectId} to recheck");
                list[i] = (list[i].Pair, null, list[i].Pair.Matched.ObjectId);
            }
        }
        bool failed = false;
        foreach (var e in list)
        {
            var m = e.Matched ?? _w.GetLocatedObjectByIdHelper(e.Id);
            // fidelity: M11-044 — the stored-ID lookup is GetLocatedObjectByIdHelper(id, family -1) (no family restriction); the warning names O's ID (census, multi path).
            if (m is null) { _w.LogLine($"PotentialObjectsForLocalizingTo.LocalizeRobot.MissingMatchedObjectInCurrentFrame: {e.Pair.Observed.ObjectId}"); continue; }
            if (_w.LocalizeToObject(e.Pair.Observed, m) != 0)
            {
                _w.LogLine($"PotentialObjectsForLocalizingTo.LocalizeRobot.CrossFrameLocalizeFailure: {m.ObjectId}");
                failed = true;
            }
        }
        return failed ? 1u : 0u;
    }
}
