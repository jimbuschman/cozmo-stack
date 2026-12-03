using Cozmo.Protocol;

namespace Cozmo.Robot;

// fidelity: M4-009
public sealed record CubeTimestampEvent(Cube Cube, uint Timestamp);
public sealed record CubeUpAxisEvent(uint Timestamp, int ObjectID, UpAxis UpAxis);

/// <summary>What is known about one of Cozmo's light cubes.</summary>
public sealed class Cube
{
    /// <summary>The cube's permanent identifier, reported when it advertises and when it connects.</summary>
    public uint FactoryId { get; internal set; }
    internal Cube SnapshotForApp(uint? worldObjectId = null)
    {
        var copy=(Cube)MemberwiseClone();
        copy.WorldObjectId = worldObjectId;
        if(LastTap is {} tap)copy.LastTap=new ObjectTapped{Timestamp=tap.Timestamp,ObjectID=tap.ObjectID,
            NumTaps=tap.NumTaps,TapTime=tap.TapTime,TapNeg=tap.TapNeg,TapPos=tap.TapPos};
        return copy;
    }
    /// <summary>The id the robot uses for this cube once connected. Null until a connection is reported.</summary>
    public uint? ObjectId { get; internal set; }
    /// <summary>The engine's world ID on movement and tap events, when available.</summary>
    public uint? WorldObjectId { get; private set; }
    /// <summary>Which of the three cubes this is, as the robot classifies it.</summary>
    public ObjectType Type { get; internal set; } = ObjectType.UnknownObject;
    /// <summary>Signal strength from the last advertisement, in the robot's own units.</summary>
    public sbyte? Rssi { get; internal set; }
    /// <summary>True while the robot reports a live connection to this cube.</summary>
    public bool Connected { get; internal set; }

    /// <summary>When this cube was last heard from, in local time.</summary>
    public DateTime LastSeenUtc { get; internal set; } = DateTime.UtcNow;
    /// <summary>How many advertisements have been seen from this cube.</summary>
    public int Advertisements { get; internal set; }

    /// <summary>
    /// The cube's battery level as the robot reports it. The scale is not established, so the raw byte is
    /// kept rather than converted to a percentage or a voltage.
    /// </summary>
    public byte? BatteryLevelRaw { get; internal set; }

    /// <summary>
    /// The cube's battery in volts: the raw byte is hundredths of a volt.
    /// <c>RobotToEngineImplMessaging::HandleObjectPowerLevel</c> 0x00537130 converts the byte at the
    /// message's +8 with <c>vcvt.f32.u32</c> and divides by 100 (0x00537162..0x00537172) before it reports
    /// anything about it.
    /// </summary>
    public float? BatteryVolts => BatteryLevelRaw is { } b ? b / 100f : null;

    /// <summary>
    /// The percentage the engine reports for that voltage: 100 at or above 1.5 V, zero at or below 1.0 V,
    /// and <c>(V - 1) * 200</c> between them - the compare against 1.5 at 0x00537176, the compare against 1
    /// at 0x00537184, and the <c>(V - 1) * 100</c> doubled at 0x00537196..0x0053719E.
    /// </summary>
    public float? BatteryPercent => BatteryVolts is { } v ? BatteryPercentOf(v) : null;

    // fidelity: M4-008
    /// <summary>
    /// U4/U5 (0x00537156..0x005371A8), in the engine's operations: the percentage starts at 100 (the divisor's register, 0x00537162);
    /// at 1.5 V or more it stays 100 (bge, 0x0053717E); at 1.0 V or less - or unordered, which the ble also takes - it is 0 (0x005371A4);
    /// otherwise <c>(V + -1) * 100</c>, then the result added to itself, which is not collapsed to <c>* 200</c> in the rounding order.
    /// </summary>
    internal static float BatteryPercentOf(float volts)
    {
        if (volts >= 1.5f) return 100f;
        if (!(volts > 1.0f)) return 0f;
        float x = (volts + -1f) * 100f;
        return x + x;
    }
    /// <summary>Packets the robot says it missed from this cube.</summary>
    public uint? MissedPackets { get; internal set; }

    /// <summary>Which way up the cube is, from the last report.</summary>
    public UpAxis? UpAxis { get; internal set; }
    /// <summary>The cube's accelerometer from its last movement report.</summary>
    public Vector3? Accel { get; internal set; }
    /// <summary>True between a moved and a stopped-moving report.</summary>
    public bool Moving { get; internal set; }
    /// <summary>How many ObjectTapped broadcasts this cube has had (taps that passed the tap filter, M4-023).</summary>
    public int Taps { get; internal set; }
    /// <summary>When it was last tapped.</summary>
    public DateTime? LastTapUtc { get; internal set; }
    /// <summary>The last broadcast tap: {timestamp, numTaps, tapTime, tapNeg, tapPos} (CD10e).</summary>
    public ObjectTapped? LastTap { get; internal set; }
    /// <summary>The robot timestamp of the last SetIsMoving (CD10a, CD10b).</summary>
    public uint MovingChangedAt { get; internal set; }
    // fidelity: M4-009 — each event's message timestamp, including repeated movement reports.
    public uint LastBroadcastTimestamp { get; internal set; }

    public override string ToString() =>
        $"Cube 0x{FactoryId:x8} {Type}{(ObjectId is { } o ? $" id={o}" : "")} " +
        $"{(Connected ? "connected" : "seen")}{(Rssi is { } r ? $" rssi={r}" : "")}" +
        $"{(BatteryLevelRaw is { } b ? $" batt={b}" : "")}{(Taps > 0 ? $" taps={Taps}" : "")}";
}

/// <summary>
/// Cozmo's light cubes.
///
/// The robot does the radio work: turning discovery on makes it advertise-scan and report every cube it
/// hears as <see cref="ObjectAvailable"/>, and a connection shows up as <see cref="ObjectConnectionState"/>.
/// Everything here is driven by those reports rather than by assuming a command worked.
///
/// This covers discovery, connection state and basic telemetry only. Cube lights, object pose and anything
/// that needs the vision pipeline are out of scope.
///
/// A cube only connects when the engine asks the robot for it, with <see cref="SetPropSlot"/>. Deciding which
/// cube and sending that is <see cref="Connections"/> - the engine's automatic block pool and its five
/// active-object slots - which does nothing until <see cref="EnableAutoBlockPool"/> is called, as the official
/// app does once it is connected.
///
/// The engine's side of this is four handlers in <c>RobotToEngineImplMessaging</c>, and the field offsets
/// they read match this stack's message layouts exactly:
///
/// <list type="bullet">
/// <item><c>HandleActiveObjectAvailable</c> 0x0053391C reads the factory id at +0, the object type at +4
/// and the RSSI at +8, takes the report only for a light cube or the charger, and writes the type, the
/// RSSI and the current timestamp into its table of active objects.</item>
/// <item><c>HandleActiveObjectConnectionState</c> 0x00533B3C reads the object id at +0, the factory id at
/// +4, the type at +8 and the connected flag at +0xC, drops anything whose object id is above 4, and on a
/// connection calls <c>BlockWorld::AddConnectedActiveObject(id, factoryId, type)</c> - on a disconnection
/// <c>RemoveConnectedActiveObject(id)</c> and <c>Robot::HandleDisconnectedFromObject</c>.</item>
/// <item><c>HandleActiveObjectMoved</c> 0x00533E30 reads the timestamp at +0, the id at +4, the three
/// accelerometer floats at +8, +0xC and +0x10 and the axis at +0x14, and looks the object up by that id
/// (<c>BlockWorld::GetConnectedActiveObjectByActiveIdHelper</c>) - which is what keying telemetry on the
/// object id here means.</item>
/// <item><c>HandleObjectPowerLevel</c> 0x00537130 reads the id at +0, the missed packets at +4 and the
/// battery byte at +8, in hundredths of a volt.</item>
/// </list>
/// </summary>
public sealed class CozmoCubes
{
    private readonly CozmoRobot _robot;
    private readonly object _gate = new();
    private readonly Dictionary<uint, Cube> _byFactoryId = new();
    private readonly Dictionary<uint, Cube> _byObjectId = new();
    private readonly HashSet<uint> _disconnectedWorldIds = new();
    // fidelity: M4-008
    // A7 (0x00537206..0x00537240): the two std::map<u32,u32> at this+0x138 and this+0x144 of RobotToEngineImplMessaging (the object the handler runs on, built with the
    // Robot): the time of the last DAS report and the missed-packets count at it, per activeID. They persist and are reset where the Robot is rebuilt.
    private readonly Dictionary<uint, uint> _lastReportTime = new();
    private readonly Dictionary<uint, uint> _lastReportMissed = new();

    /// <summary>
    /// A15 (0x005373C8..0x005373E4): the game-bound ObjectPowerLevel {objectID, missedPackets, cv} that Robot::Broadcast sends; objectID is the connected object's game ObjectID (A13).
    /// </summary>
    public event Action<ObjectPowerLevel>? PowerLevelBroadcast;

    /// <summary>
    /// The object types the engine will take an advertisement for.
    /// <c>HandleActiveObjectAvailable</c> 0x0053391C asks <c>IsValidLightCube</c> 0x007D1D08 and then
    /// <c>IsCharger</c> 0x007D1D50, and returns without recording anything when both say no. The cube test
    /// is a jump table over the object type whose only true entries are 1, 2 and 3 - the three light cubes,
    /// not the ghost at 4 - and the charger test is true for 13.
    /// </summary>
    public static bool IsTrackedActiveObject(ObjectType type) => IsLightCube(type) || type == ObjectType.Charger_Basic;

    /// <summary>The three light cube types, which is what <c>IsValidLightCube</c> 0x007D1D08 accepts.</summary>
    public static bool IsLightCube(ObjectType type) =>
        type is ObjectType.Block_LIGHTCUBE1 or ObjectType.Block_LIGHTCUBE2 or ObjectType.Block_LIGHTCUBE3;

    // fidelity: M4-009
    /// <summary>
    /// The largest slot a connection report from the robot may carry, the last of the engine's
    /// <c>MAX_NUM_ACTIVE_OBJECTS</c> = 5 radio slots. <c>HandleActiveObjectConnectionState</c> reads the slot first
    /// and ignores a report above 4 (S1, LC8a: <c>cmp r7, #4; bhi</c> at 0x00533B58). The id this stack keys cube
    /// telemetry on is that slot, the engine's activeID (S2: vbase+0x40).
    /// </summary>
    public const uint MaxActiveObjectSlot = 4;

    // fidelity: M4-025
    /// <summary>
    /// Robot+0x490: <c>Robot::BroadcastAvailableObjects</c> 0x00517DD8 is its only writer, it is 0 at the ctor
    /// (0x005101DE) and has no caller in the shipped engine, so the engine never broadcasts ObjectAvailable or
    /// ObjectUnavailable to the game (D1..D4; the two readers are 0x0053398E and 0x0051419A). This stack has no
    /// game-facing broadcast for either message either; <see cref="CubeDiscovered"/> is this stack's own
    /// advertisement notification, not the engine's gated broadcast.
    /// </summary>
    internal const bool BroadcastsAvailableObjects = false;

    internal CozmoCubes(CozmoRobot robot)
    {
        _robot = robot;
        // fidelity: M4-010
        // The connection path's clock is BaseStationTimer::GetCurrentTimeInSeconds (CD3, CD4, CD8).
        Seconds = () => _robot.Engine.Timer.SecondsF;
        Connections = new CubeConnections(m => _robot.SendMessage(m, reliable: true, flush: true),
                                          () => Seconds(), reconnectPooledCubes: _robot.Engine.Options.ReconnectPooledCubes);
        Connections.SourceLog += (level, channel, key, text) =>
        {
            if (key != "BlockFilter.Load.ParseError") _robot.Engine.EmitSourceLog(level, channel, key, text);
        }; // ParseError is delivered through the raw-byte sink; all other string consumers still receive it.
        Connections.SourceLogBytes += (level, channel, key, utf8) => _robot.Engine.EmitSourceLog(level, channel, key, utf8);
        Connections.StackLog += _robot.Engine.EmitStackLog;
        Connections.BlockPoolData += m => _robot.Engine.DeliverBlockPoolData(m);
    }

    /// <summary>The clock the connection path reads, in seconds (the engine clock); replaceable so tests can drive it.</summary>
    internal Func<float> Seconds { get; set; }

    /// <summary>
    /// The engine's connection path: which cube goes in which of the five slots, and the SetPropSlot that asks
    /// the robot to connect it. Fed from <see cref="Handle"/>; see <see cref="CubeConnections"/>.
    /// </summary>
    public CubeConnections Connections { get; }

    /// <summary>
    /// Turns the engine's automatic block pool on or off - what the game's <c>BlockPoolEnabledMessage</c> does.
    /// With it on, the closest cube of each of the three types is put in a slot and connected. The official
    /// app turns it on with a discovery time of 0 (<c>BlockPoolTracker.EnableAutoBlockPool</c>).
    /// </summary>
    public void EnableAutoBlockPool(bool enabled = true, float discoveryTimeSeconds = 0f)
        => Connections.EnableAutoBlockPool(enabled, discoveryTimeSeconds);

    /// <summary>Raised the first time a cube is heard from.</summary>
    public event Action<Cube>? CubeDiscovered;
    /// <summary>Raw radio-slot connection telemetry; engine world-ID reports use <see cref="ConnectionStateBroadcast"/>.</summary>
    public event Action<Cube>? ConnectionChanged;
    /// <summary>Queued when a cube is tapped; carries a publication-time snapshot, not the live Cube.</summary>
    public event Action<Cube>? CubeTapped;
    /// <summary>Queued when a cube starts or stops moving; carries a publication-time snapshot, not the live Cube.</summary>
    public event Action<Cube>? CubeMoved;
    // fidelity: M4-009 — immutable message timestamps beside the existing cube notices.
    /// <summary>Queued movement report with a publication-time Cube snapshot.</summary>
    public event Action<CubeTimestampEvent>? MovementBroadcast;
    /// <summary>Queued tap report with a publication-time Cube snapshot.</summary>
    public event Action<CubeTimestampEvent>? TapBroadcast;
    /// <summary>Queued up-axis report with a publication-time Cube snapshot.</summary>
    public event Action<CubeUpAxisEvent>? UpAxisBroadcast;

    /// <summary>True once discovery has been turned on and not turned off again.</summary>
    public bool DiscoveryEnabled { get; private set; }

    /// <summary>Every cube heard from since discovery started, newest advertisement first.</summary>
    public IReadOnlyList<Cube> DiscoveredCubes
    {
        get
        {
            lock (_gate)
                return _byFactoryId.Values.Where(c => IsLightCube(c.Type))
                                          .OrderByDescending(c => c.LastSeenUtc).ToArray();
        }
    }

    /// <summary>The cubes the robot currently reports as connected.</summary>
    public IReadOnlyList<Cube> ConnectedCubes
    {
        get { lock (_gate) return _byFactoryId.Values.Where(c => c.Connected && IsLightCube(c.Type)).ToArray(); }
    }

    /// <summary>
    /// The charger, if the robot has heard it advertise. The engine keeps it in the same table as the
    /// cubes - one <c>unordered_map&lt;u32, ActiveObjectInfo&gt;</c> at Robot+0x47C, written by
    /// <c>HandleActiveObjectAvailable</c> with the object type, the RSSI and the timestamp it was heard at
    /// (0x00533984..0x0053398A) - so it is tracked here and kept out of the cube lists.
    /// </summary>
    public Cube? Charger
    {
        get { lock (_gate) return _byFactoryId.Values.FirstOrDefault(c => c.Type == ObjectType.Charger_Basic); }
    }

    /// <summary>Looks up a cube by its permanent id.</summary>
    public Cube? ByFactoryId(uint factoryId) { lock (_gate) return _byFactoryId.GetValueOrDefault(factoryId); }
    /// <summary>Looks up the raw radio slot (not an engine world ObjectID). Native actions and lights use the BlockWorld identity.</summary>
    public Cube? ByObjectId(uint objectId) { lock (_gate) return _byObjectId.GetValueOrDefault(objectId); }

    /// <summary>
    /// Sends SetAccessoryDiscovery. The official engine never sends this message - its only references in
    /// libcozmoEngine.so are its own serializers - and the robot reports advertisements without it, so nothing
    /// on the connection path uses it. What the firmware does with it is not established from source.
    /// </summary>
    public void SetDiscovery(bool enable)
    {
        _robot.SendMessage(new SetAccessoryDiscovery { Enable = enable }, flush: true);
        DiscoveryEnabled = enable;
    }

    /// <summary>
    /// Turns discovery on and waits until at least this many distinct cubes have been heard, or the time
    /// runs out. Returns whatever was found either way; discovery is left on for the caller to turn off.
    /// </summary>
    public async Task<IReadOnlyList<Cube>> DiscoverAsync(int wantAtLeast = 1, TimeSpan? timeout = null)
    {
        SetDiscovery(true);
        var found = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void watch(Cube _)
        {
            lock (_gate)
            {
                if (_byFactoryId.Count >= wantAtLeast) found.TrySetResult(true);
            }
        }
        CubeDiscovered += watch;
        try
        {
            lock (_gate)
            {
                if (_byFactoryId.Count >= wantAtLeast) return DiscoveredCubes;
            }
            await Task.WhenAny(found.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(10)));
            return DiscoveredCubes;
        }
        finally { CubeDiscovered -= watch; }
    }

    /// <summary>Waits for the robot to report a cube connecting, or gives up.</summary>
    public async Task<Cube?> WaitForConnectionAsync(TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<Cube>(TaskCreationOptions.RunContinuationsAsynchronously);
        void watch(Cube c) { if (c.Connected) tcs.TrySetResult(c); }
        ConnectionChanged += watch;
        try
        {
            var already = ConnectedCubes;
            if (already.Count > 0) return already[0];
            return await Task.WhenAny(tcs.Task, Task.Delay(timeout)) == tcs.Task ? tcs.Task.Result : null;
        }
        finally { ConnectionChanged -= watch; }
    }

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the state right after construction, for a removed robot (CB33, CC26, CC27): no cube or charger known,
    /// discovery off, and the connection path as built (<see cref="CubeConnections.ResetToConstructed"/>). The clock
    /// and subscribers are kept.
    /// </summary>
    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            _byFactoryId.Clear();
            _byObjectId.Clear();
            _disconnectedWorldIds.Clear();
            DiscoveryEnabled = false;
            _tapFilterEnabled = true;
            _tapQueue.Clear();
            _tapDeadlineMs = 0;
            lock (_doubleTapGate) _doubleTaps.Clear();
            _lastReportTime.Clear();
            _lastReportMissed.Clear();
        }
        Connections.ResetToConstructed();
    }

    // ------------------------------------------------------ BlockTapFilterComponent (M4-023)

    /// <summary>CD10e: a tap at or below this intensity (tapPos − tapNeg) is dropped.</summary>
    public const int TapIntensityMin = 60;
    /// <summary>CD10e: a physical robot's taps queue this long from the first one.</summary>
    public const uint TapQueueMs = 75;
    /// <summary>CD10g: the double-tap window and movement suppression.</summary>
    public const uint DoubleTapWindowMs = 500;

    /// <summary>+0x18: enabled from the constructor (CD10d).</summary>
    private bool _tapFilterEnabled = true;
    private readonly List<(ObjectTapped Tap, Cube Cube, int Intensity, int? WorldId)> _tapQueue = new();
    private uint _tapDeadlineMs;

    /// <summary>DoubleTapInfo node: +0x18 u32 doubleTapTime, +0x1C u8 isMoving, +0x20 u32 ignoreMovementUntil, +0x24 u8 isIgnoring (CD10g).</summary>
    private sealed class DoubleTapInfo { public uint WindowEnd; public bool Moving; public uint IgnoreUntil; public bool Pending; }
    // fidelity: M4-023, M11-044
    /// <summary>
    /// BlockTapFilterComponent+0x20, <c>std::map&lt;ObjectID, DoubleTapInfo&gt;</c>: keyed on the World ObjectID value in signed int order
    /// (0x0063188A..0x0063188E), not on the object type. No entry is ever erased; the map dies with the Robot (0x00511202, 0x00630AD4).
    /// Guarded by its own lock, which is never held across a call out, so BlockWorld's localization guards can read it from any thread.
    /// </summary>
    private readonly SortedDictionary<int, DoubleTapInfo> _doubleTaps = new();
    private readonly object _doubleTapGate = new();

    // fidelity: M4-027
    /// <summary>
    /// The tap filter's deletion at 0x005111EA..0x00511224 (T1): the ObjectTapped list (+0x2C) and the DoubleTapInfo tree (+0x20)
    /// are destroyed, silently (no broadcast, no log), then its retained subscription vector is retired.
    /// Run by the Robot's Lifetime slot 0x450 (<see cref="CozmoMotion.BindRobotLifetime"/>).
    /// </summary>
    // fidelity: M4-027 — Robot+0x450 identity confirmed by small-reads-2 check.
    internal void DestroyTapFilter()
    {
        lock (_gate)
        {
            _tapQueue.Clear();
            lock (_doubleTapGate) _doubleTaps.Clear();
        }
        // M4-027: +0x14 owns G2E EnableBlockTapFilter (tag 0x62); the no-Robot host entry is dropped below.
        // Final subscription release: 0x00511206..0x0051120A. New component enabled at 0x00630874.
        _tapSubscriptions.Retire(); // M2-020: the component owns B6/B4/B5, not Impl.
    }
    private readonly SubscriptionOwners _tapSubscriptions = new();
    // fidelity: M2-020 — retain the same per-tag registration point, in the component's owner vector.
    internal void AttachRobot(EngineRobot robot)
    {
        // B6 DeviceRoute(m, true) currently has no effect; kept at the checked component registration point.
        _tapSubscriptions.Add(robot.SubscribeMessage(new ObjectTapped().Id,m=>_robot.Engine.DeviceRoute?.Invoke(m,true),"BlockTapFilter"));
        _tapSubscriptions.Add(robot.SubscribeMessage(RobotMessageId.ActiveObjectMoved,m=>_robot.Engine.TapFilterRoute?.Invoke(m),"BlockTapFilter"));
        _tapSubscriptions.Add(robot.SubscribeMessage(RobotMessageId.ActiveObjectStopped,m=>_robot.Engine.TapFilterRoute?.Invoke(m),"BlockTapFilter"));
    }

    /// <summary>Whether the tap filter is on (+0x18).</summary>
    public bool BlockTapFilterEnabled { get { lock (_gate) return _tapFilterEnabled; } }

    // fidelity: M4-023
    /// <summary>The game EnableBlockTapFilter (tag 0x62, CD10d): sets +0x18.</summary>
    public void SetBlockTapFilterEnabled(bool enable)
        => _robot.Engine.PostGameMessage(()=>{if(_robot.Engine.Robot is not null)lock(_gate)_tapFilterEnabled=enable;});

    private uint NowMs => _robot.Engine.Timer.TimeStampMs;
    private void Log(string l) => _robot.Engine.Log(l);
    private void Log(EngineLogLevel level, string? channel, string key, string text) => _robot.Engine.EmitSourceLog(level, channel, key, text);

    // fidelity: M4-023
    /// <summary>find, and on absence emplace {0,0,0,0} (CheckForDoubleTap entry 0x0063159E..0x006315D8; Stopped 0x00630F66..0x00630F86). Caller holds <see cref="_doubleTapGate"/>.</summary>
    private DoubleTapInfo TapInfo(int worldObjectId)
    {
        if (!_doubleTaps.TryGetValue(worldObjectId, out var d)) _doubleTaps[worldObjectId] = d = new DoubleTapInfo();
        return d;
    }

    /// <summary>
    /// Raised with the World ObjectID (the map key) of an entry whose isIgnoring flag the Update expiry cleared (0x00631228..0x00631242), for the
    /// MarkObjectDirty of every located Known copy with that ID in every origin (0x0063128A..0x00631360, <see cref="Vision.BlockWorld.MarkTapExpiredDirty"/>).
    /// </summary>
    internal event Action<uint>? DoubleTapPendingEnded;

    // fidelity: M4-023, M11-044
    /// <summary>
    /// <c>BlockTapFilterComponent::ShouldIgnoreMovementDueToDoubleTap(ObjectID)</c> 0x006316C0..0x006316DC, which <c>Robot::WasObjectTappedRecently</c>
    /// tail-calls on [Robot+0x450] (0x00515216..0x0051521A): an absent key is false; otherwise ignoreMovementUntil &gt; now, unsigned and strict (<c>hi</c>).
    /// It reads only +0x20. Keyed on the World ObjectID value.
    /// </summary>
    internal bool WasObjectTappedRecently(uint worldObjectId)
    {
        uint now = NowMs;
        lock (_doubleTapGate)
            return _doubleTaps.TryGetValue(unchecked((int)worldObjectId), out var d) && d.IgnoreUntil > now;
    }

    /// <summary>The DoubleTapInfo entry for a World ObjectID, or null when the map has none (for tests).</summary>
    internal (uint DoubleTapTime, bool IsMoving, uint IgnoreMovementUntil, bool IsIgnoring)? DoubleTapEntry(uint worldObjectId)
    {
        lock (_doubleTapGate)
            return _doubleTaps.TryGetValue(unchecked((int)worldObjectId), out var d) ? (d.WindowEnd, d.Moving, d.IgnoreUntil, d.Pending) : null;
    }

    // fidelity: M4-023
    /// <summary>
    /// <c>CheckForDoubleTap</c> 0x00631594..0x00631640, keyed on the World ObjectID: find, absent emplace {0,0,0,0} (0x0063159E..0x006315D8); isMoving
    /// set: doubleTapTime := 0 and return, the deadline and flag untouched (0x006315DE..0x006315E6); now &gt;= doubleTapTime (unsigned, <c>bhs</c>): a first tap,
    /// ignoreMovementUntil := doubleTapTime := now + 500, isIgnoring := 1, the only deadline writer (0x006315E8..0x0063163A); otherwise a double tap: the info
    /// log, doubleTapTime := 0, isIgnoring := 0, the deadline unchanged (0x006315F8..0x0063163A).
    /// </summary>
    private void CheckForDoubleTap(int worldObjectId, Action<EngineLogLevel, string?, string, string> sourceLog)
    {
        uint now = NowMs;
        bool doubleTap = false;
        lock (_doubleTapGate)
        {
            var d = TapInfo(worldObjectId);
            if (d.Moving) d.WindowEnd = 0;
            else if (now >= d.WindowEnd)
            {
                d.WindowEnd = d.IgnoreUntil = unchecked(now + DoubleTapWindowMs);
                d.Pending = true;
            }
            else
            {
                d.WindowEnd = 0;
                d.Pending = false;
                doubleTap = true;
            }
        }
        if (doubleTap)
            sourceLog(EngineLogLevel.Info, "BlockPool", "BlockTapFilterComponent.Update.DoubleTap", $"Detected double tap id:{unchecked((uint)worldObjectId)}");
    }

    private static void RecordTap(Cube c, ObjectTapped t)
    {
        c.Taps++;
        c.LastTap = t;
        c.LastBroadcastTimestamp = t.Timestamp;
        c.LastTapUtc = DateTime.UtcNow;
        c.LastSeenUtc = c.LastTapUtc.Value;
    }

    // fidelity: M4-023
    /// <summary>
    /// BlockTapFilterComponent::Update (called from Robot::Update 0x00513EA0..0x00513EA4, before AIComponent::Update 0x00513EA8): once now is past
    /// the deadline the queued tap with the greatest intensity is broadcast, strictly greater winning so the earliest
    /// wins a tie, and the queue cleared, CD10f; a pending double-tap entry past its ignore-until is cleared, CD10g - the
    /// MarkObjectDirty that follows is BlockWorld's, M11. The connection path (CheckDisconnected, ConnectToRequested,
    /// 0x00514230..0x00514236) is <see cref="CubeConnections.Update"/>, which the robot tick runs later.
    /// </summary>
    internal void Update()
    {
        Cube? tapped = null;
        int? tappedId = null;
        var ended = new List<uint>();
        lock (_gate)
        {
            uint now = NowMs;
            // fidelity: M4-023 — CD10f: now > deadline, unsigned (`cmp r0,r1; bls` 0x006310E0..0x006310E6).
            if (_tapQueue.Count > 0 && now > _tapDeadlineMs)
            {
                var best = _tapQueue[0];
                foreach (var q in _tapQueue) if (q.Intensity > best.Intensity) best = q;
                _tapQueue.Clear();
                RecordTap(best.Cube, best.Tap);
                tapped = best.Cube;
                tappedId = best.WorldId;
            }
            // fidelity: M4-023
            // Expiry flag 0x00631228..0x00631242, in key order: isIgnoring != 0 and ignoreMovementUntil <= now (unsigned): isIgnoring := 0. The dirty
            // marking that follows (0x0063128A..0x00631360) needs no connected cube: the key is the World ObjectID.
            lock (_doubleTapGate)
                foreach (var (key, d) in _doubleTaps)
                    if (d.Pending && d.IgnoreUntil <= now)
                    {
                        d.Pending = false;
                        ended.Add(unchecked((uint)key));
                    }
        }
        if (tapped is not null) PublishTap(tapped, tappedId);
        // CD10g (0x0063128A..0x00631360): MarkObjectDirty on every located copy with that ID, in every origin, whose pose state is Known (+0x24 == 1).
        foreach (var id in ended) EventFan.Raise(DoubleTapPendingEnded, id, null);
    }

    // M4-023: 0x00630C4C..0x00630C72 and 0x00631178..0x00631192 emit E2G ObjectTapped
    // with the world ID captured at input, plus the unchanged timestamp and four tap bytes.
    private void PublishTap(Cube cube, int? worldId)
    {
        uint? id = worldId is { } value ? unchecked((uint)value) : null;
        var tap = cube.LastTap!;
        // The native queued value contains the original world ID and tap bytes
        // (0x00631178..92), not a live radio connection. Host metadata must
        // describe that very ID/slot, not a later connection using the same cube.
        Cube snapshot;
        lock(_gate)
        {
            snapshot=cube.SnapshotForApp(id);
            snapshot.ObjectId=tap.ObjectID;
            if(ConnectedObjectIdForActiveId is { } lookup)
                snapshot.Connected=cube.Connected&&cube.ObjectId==tap.ObjectID&&id.HasValue&&lookup(tap.ObjectID)==id;
            if(!snapshot.Connected)snapshot.Moving=false;
        }
        _robot.Engine.QueueAppEvent(CubeTapped, snapshot);
        _robot.Engine.QueueAppBroadcast(TapBroadcast, new CubeTimestampEvent(snapshot.SnapshotForApp(id), tap.Timestamp));
        if (id is { } objectId && _robot.Engine.Robot?.HasExternalInterface == true)
        {
            var body = new CladWriter().U32(tap.Timestamp).U32(objectId)
                .U8(tap.NumTaps).U8(tap.TapTime).I8(tap.TapNeg).I8(tap.TapPos);
            _robot.Engine.DeliverAnimationReportToApp(0x13, body.ToArray());
        }
    }

    // ----------------------------------------------------------------- plumbing

    private Cube Track(uint factoryId)
    {
        if (_byFactoryId.TryGetValue(factoryId, out var c)) return c;
        c = new Cube { FactoryId = factoryId };
        _byFactoryId[factoryId] = c;
        return c;
    }

    /// <summary>The connected object for an activeID (GetConnectedActiveObjectByActiveIdHelper).</summary>
    // fidelity: M4-009, M4-023
    // The engine's only lookup is the BlockWorld's at Robot+0x34: Moved 0x00533E8A..0x00533EA4 (none: 0x00533EEE UnknownActiveID),
    // Stopped 0x00534662..0x00534686, UpAxisChanged 0x00534D78..0x00534D8C (none: 0x00534E20), BTF Tapped 0x00630B74..0x00630B80
    // (none: 0x00630C92), BTF Moved 0x00630DAE..0x00630DC2 and BTF Stopped 0x00630EE2..0x00630EF6 (none: their ObjectIDNull warnings).
    // This host registry also marks a slot connected when the world refused it (HandleActiveObjectConnectionState returned -1:
    // activeID > 4, or no object for the type), so with the world attached its answer decides: none there is the engine's not-found branch.
    private Cube? Connected(uint activeId) =>
        _byObjectId.TryGetValue(activeId, out var c) && c.Connected
        && (ConnectedObjectIdForActiveId is not { } inWorld || inWorld(activeId) is not null) ? c : null;

    /// <summary>
    /// The exclusion the Moved and Stopped broadcasts apply (CD10a, CD10b): the carried object
    /// (CarryingComponent+8, robot+0x284) and the dock target (DockingComponent+0xC, [robot+0x280]+0xC; C11.1
    /// D1..D3). The M12 manipulation layer wires both; nothing is excluded until it does.
    /// </summary>
    internal Func<Cube, bool>? ExcludeFromMovedBroadcast { get; set; }

    /// <summary>
    /// A12: the world's lookup of the connected object for an activeID, returning its ObjectID (BlockWorld.ConnectedObjectIdForActiveId). Null until a world is attached.
    /// </summary>
    internal Func<uint, uint?>? ConnectedObjectIdForActiveId { get; set; }
    // fidelity: M4-009 — 13.1: -1 at construction (Robot ctor 0x005100AC), only MountChargerAction.Init (M13-008, store 0x0054E120) writes it; never reset.
    // Init runs on the action's caller thread and the Moved/Stopped handlers read it on the message thread, so the int is published with Volatile.
    private int _chargerObjectId = -1;
    internal int ChargerObjectId => Volatile.Read(ref _chargerObjectId);
    internal void SetChargerObjectIdFromMountInit(uint id) => Volatile.Write(ref _chargerObjectId, unchecked((int)id));
    // Whether connected ObjectID -1 is possible belongs to M11-013/M11-041.
    private int? WorldId(Cube c, Action<string>? log = null)
    {
        var id = ConnectedObjectIdForActiveId?.Invoke(c.ObjectId ?? uint.MaxValue);
        // Wiring guard: CozmoRobot's constructor always builds the VisionSystem (only the internal OmitVisionForTest composition skips it), and its
        // constructor installs this lookup (VisionSystem.cs, M4-008 A12); Connected() above already took the world's answer.
        if (id is null) (log ?? Log)("MISSING: M4-009 / M11-004 | connected BlockWorld ObjectID lookup unavailable; id-dependent work skipped");
        return id is { } value ? unchecked((int)value) : null;
    }
    private bool IsCharger(Cube c, Action<string>? log = null) => WorldId(c, log) == ChargerObjectId;
    private string F6(float v) => float.IsNaN(v) ? "nan" : float.IsPositiveInfinity(v) ? "inf" : float.IsNegativeInfinity(v) ? "-inf" : v.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);


    /// <summary>Fed every robot message by <see cref="CozmoRobot"/>.</summary>
    // fidelity: M4-023 — constructor subscription precedes Impl on B4/B5.
    internal void HandleTapFilterMovement(RobotMessage message)
    {
        uint id = message is ObjectMoved moved ? moved.ObjectID : ((ObjectStoppedMoving)message).ObjectID;
        Cube? cube;
        lock (_gate) cube = Connected(id);
        bool missing = cube is null;
        if (cube is not null && WorldId(cube) is { } tapKey)
        {
            // fidelity: M4-023
            // Moved 0x00630DB4..0x00630E58: found and doubleTapTime == 0: isMoving := 1; found and != 0: nothing; absent: emplace {0,1,0,0}.
            // Stopped 0x00630F66..0x00630F86: found: isMoving := 0; absent: emplace {0,0,0,0}. Keyed on the World ObjectID.
            lock (_doubleTapGate)
            {
                var info = TapInfo(tapKey);
                if (message is ObjectStoppedMoving) info.Moving = false;
                else if (info.WindowEnd == 0) info.Moving = true;
            }
        }
        if (missing)
        {
            string key = message is ObjectMoved ? "BlockTapFilterComponent.HandleActiveObjectMoved.ObjectIDNull"
                : "BlockTapFilterComponent.HandleActiveObjectStopped.ObjectIDNull";
            _robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, key, $"Could not find match for active object ID {unchecked((int)id)}");
        }
    }

    internal void Handle(RobotMessage m)
    {
        Cube? discovered = null, connectionChanged = null, tapped = null, moved = null;
        int? tappedId = null;
        ObjectPowerLevel? powerBroadcast = null;
        CubeTimestampEvent? movementBroadcast = null;
        RobotMessage? nativeMovement = null;
        CubeUpAxisEvent? upAxisBroadcast = null;
        var callouts = new List<Action>();
        void Log(string line) => callouts.Add(() => this.Log(line));
        void SourceLog(EngineLogLevel level, string? channel, string key, string text) => callouts.Add(() => this.Log(level, channel, key, text));
        lock (_gate)
        {
            switch (m)
            {
                case ObjectAvailable a:
                {
                    // fidelity: M4-025
                    // D6: HandleActiveObjectAvailable records the advertisement in the active-object map, then gates
                    // the game-side ObjectAvailable broadcast on robot+0x490, which is never set (D1..D4), so the
                    // engine broadcasts nothing. This stack records the advertisement (the internal tracking the
                    // connection path needs) and raises no ObjectAvailable/ObjectUnavailable broadcast.
                    // The engine records an advertisement only for a light cube or the charger.
                    if (!IsTrackedActiveObject(a.ObjectType))
                    {
                        SourceLog(EngineLogLevel.Warning, null, "Robot.HandleActiveObjectAvailable.UnknownType", $"FactoryID: 0x{a.FactoryId:x}, ObjectType: '{CubeConnections.ObjectTypeName(a.ObjectType)}'");
                        break;
                    }
                    bool isNew = !_byFactoryId.ContainsKey(a.FactoryId);
                    var c = Track(a.FactoryId);
                    c.Type = a.ObjectType;
                    c.Rssi = a.Rssi;
                    c.LastSeenUtc = DateTime.UtcNow;
                    c.Advertisements++;
                    if (isNew) discovered = c;
                    callouts.Add(() => Connections.OnObjectAvailable(a.FactoryId, a.ObjectType, a.Rssi));
                    // 0x0053398E..0x005339C8: the ObjectAvailable log also requires +0x490 and signed RSSI <=49.
                    if (BroadcastsAvailableObjects && a.Rssi <= 49)
                        SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.HandleActiveObjectAvailable.ObjectAvailable", $"Type: {CubeConnections.ObjectTypeName(a.ObjectType)}, FactoryID 0x{a.FactoryId:x}, rssi {a.Rssi}, (currTime {unchecked((int)(_robot.Engine.Robot?.StoredState?.Timestamp ?? 0))})");
                    break;
                }
                case ObjectConnectionState s:
                {
                    // fidelity: M4-009, M11-041 — this host registry tracks radio slots.
                    // The migrated connection event comes from the Robot-owned BlockWorld
                    // result at 0x00533B3C..0x00533D2C through ConnectionStateBroadcast.
                    bool isNew = !_byFactoryId.ContainsKey(s.FactoryID);
                    var c = Track(s.FactoryID);
                    c.Type = s.ObjectType;
                    c.LastSeenUtc = DateTime.UtcNow;
                    if (s.Connected)
                    {
                        if (_byObjectId.TryGetValue(s.ObjectID, out var held) && !ReferenceEquals(held, c))
                        {held.Connected=false;held.Moving=false;}
                        c.ObjectId = s.ObjectID;
                        _byObjectId[s.ObjectID] = c;
                        // Native connected ActiveObject initializes motion false
                        // (0x004E0C84..86); duplicate same-slot connection keeps
                        // the existing object, 0x006230A6..0x0062319E.
                        if(_robot.VisionModeRecipient?.World.GetConnectedActiveObjectByActiveIdHelper(unchecked((int)s.ObjectID)) is {} connected)
                        {c.Moving=connected.IsMoving;c.MovingChangedAt=connected.NativeMotionChangedAt;}
                        if(!c.Moving)c.Accel=null;
                    }
                    else
                    {
                        c.Moving=false;c.MovingChangedAt=0;c.Accel=null;
                        if(_byObjectId.TryGetValue(s.ObjectID,out var removed)&&
                            (ReferenceEquals(removed,c)|| (s.ObjectID<=MaxActiveObjectSlot&&ConnectedObjectIdForActiveId is {} lookup&&lookup(s.ObjectID) is null)))
                        {
                            // Native removal is slot-keyed, 0x00533CA0, even
                            // when the raw factory differs from the old holder.
                            if(!ReferenceEquals(removed,c)){removed.Connected=false;removed.Moving=false;removed.MovingChangedAt=0;removed.Accel=null;}
                            _byObjectId.Remove(s.ObjectID);
                        }
                    }
                    if (c.Connected != s.Connected)
                    {
                        c.Connected = s.Connected;
                        connectionChanged = c;
                    }
                    if (isNew) discovered = c;
                    // Source pool/log/E2G ordering lives in CozmoRobot's handler.
                    // This registry is the retained host slot adapter, not its returned ObjectID.
                    break;
                }
                case ObjectPowerLevel p:
                {
                    // fidelity: M4-008, M4-032 (the %.2f renders of volts and percent, F2, are the phone printf boundary)
                    // HandleObjectPowerLevel 0x00537130..0x005373E8 (rows A1..A16). The log lines follow this file's convention (no channel prefix); the channel is "Unnamed".
                    uint robotId = CozmoEngine.RobotId;                                      // A2: Robot+0x10
                    float volts = p.BatteryLevel / 100f;                                      // A3
                    float percent = BatteryPercentOf(volts);
                    SourceLog(EngineLogLevel.Debug, "Unnamed", "RobotToEngine.ObjectPowerLevel.Log", $"RobotID {robotId} activeID {p.ObjectID} at {F2(volts)}V {F2(percent)}%");   // A4
                    // A6: BaseStationTimer::GetCurrentTimeInSeconds (the stack's engine clock, Seconds), truncated to u32 by vcvt.u32.f32.
                    float secs = Seconds();
                    uint now = secs >= 4294967296f ? uint.MaxValue : secs > 0f ? (uint)secs : 0u;
                    _lastReportTime.TryAdd(p.ObjectID, 0u);                                   // A7: operator[] inserts 0
                    _lastReportMissed.TryAdd(p.ObjectID, 0u);
                    uint then = _lastReportTime[p.ObjectID];
                    // A8: skipped only when a report was made, it was under 600 s ago ((now - then) >> 3 <= 0x4A, unsigned) and no more than 512 more packets were missed.
                    bool skip = then != 0 && unchecked(now - then) >> 3 <= 0x4A && unchecked(p.MissedPackets - _lastReportMissed[p.ObjectID]) <= 0x200;
                    if (!skip)
                    {
                        SourceLog(EngineLogLevel.Debug, "Unnamed", "RobotToEngine.ObjectPowerLevel.Report", $"Sending DAS report for robotID {robotId} activeID {p.ObjectID} now {now} then {then}");   // A9
                        callouts.Add(() => _robot.Engine.EmitEngineLog(EngineLogLevel.Event, null, "robot.accessory_powerlevel",
                            $"{p.ObjectID} {F2(volts)}V ({unchecked((int)p.MissedPackets)} lost)",
                            new Dictionary<string, string> { ["$data"] = $"{F2(volts)},{F2(percent)}" }));
                        _lastReportTime[p.ObjectID] = now;                                    // A11, report path only
                        _lastReportMissed[p.ObjectID] = p.MissedPackets;
                    }
                    if (_byObjectId.TryGetValue(p.ObjectID, out var known))
                    {
                        known.BatteryLevelRaw = p.BatteryLevel;
                        known.MissedPackets = p.MissedPackets;
                        known.LastSeenUtc = DateTime.UtcNow;
                    }
                    // A12 (0x00537360..0x0053736A, BlockWorld::GetConnectedActiveObjectByActiveIdHelper 0x0061F720 -> FindConnectedObjectHelper 0x0061F078): the first connected object, in
                    // family / type / ObjectID order, whose activeID (+0x40) is the message's; none: the epilogue, no Broadcast log and no broadcast.
                    // A13 (0x0053736C..0x0053737A, Anki::ObjectID slot 0 at 0x004EF772): objectID is the object's game ObjectID value, not the activeID.
                    if (ConnectedObjectIdForActiveId is null)
                        Log("MISSING: HandleObjectPowerLevel 0x00537360: no BlockWorld is attached, so the connected-object lookup (A12) has nothing to search; nothing is broadcast (M11-004: BlockWorld's connected-object helpers, FindConnectedObjectHelper 0x0061F078)");
                    else if (ConnectedObjectIdForActiveId(p.ObjectID) is { } objectId)
                    {
                        SourceLog(EngineLogLevel.Debug, "Unnamed", "RobotToEngine.ObjectPowerLevel.Broadcast", $"RobotID {robotId} activeID {p.ObjectID} objectID {objectId} at {p.BatteryLevel} cv");   // A14 (objectID is %u)
                        powerBroadcast = new ObjectPowerLevel { ObjectID = objectId, MissedPackets = p.MissedPackets, BatteryLevel = p.BatteryLevel };   // A15
                    }
                    break;
                }
                case ObjectTapped t:
                {
                    // fidelity: M4-023
                    // CD10e (0x00630B2E..0x00630C8C): intensity = tapPos − tapNeg; ≤ 60 is dropped; an unknown id is
                    // dropped with a warning; with the filter on and a physical robot (robot+0x14, SetPhysicalRobot from
                    // HandleFirmwareVersion) the tap is queued, the first one setting deadline = now + 75 ms; otherwise
                    // ObjectTapped is broadcast at once. CheckForDoubleTap follows.
                    int intensity = unchecked((sbyte)t.TapPos) - unchecked((sbyte)t.TapNeg);
                    if (intensity <= TapIntensityMin)
                    {
                        // Manager-checked sChanneledInfoF 0x00630B5C; signed-byte difference 0x00630B2E..0x00630B42.
                        SourceLog(EngineLogLevel.Info, "BlockPool", "BlockTapFilterComponent.HandleEnableTapFilter.Ignored", $"Tap ignored {intensity} <= 60");
                        break;
                    }
                    if (Connected(t.ObjectID) is not { } c)
                    {
                        // Identity 0x00630B72..0x00630B80: no connected object: sWarningF 0x00630CA6, no entry.
                        SourceLog(EngineLogLevel.Warning, null, "BlockTapFilterComponent.HandleActiveObjectTapped.UnknownActiveID", $"Could not find match for active object ID {unchecked((int)t.ObjectID)}");
                        break;
                    }
                    int? worldId = WorldId(c, Log);
                    bool physical = _robot.Engine.Robot?.IsPhysicalRobot ?? false;
                    if (_tapFilterEnabled && physical)
                    {
                        if (_tapQueue.Count == 0) _tapDeadlineMs = unchecked(NowMs + TapQueueMs);
                        _tapQueue.Add((t, c, intensity, worldId));
                    }
                    else
                    {
                        RecordTap(c, t);
                        tapped = c;
                        tappedId = worldId;
                    }
                    // Key 0x00630BF6..0x00630C04, 0x00630C8C: the found object's ObjectID value (object+0x18) goes to CheckForDoubleTap for every accepted tap.
                    if (worldId is { } tapKey) CheckForDoubleTap(tapKey, SourceLog);
                    break;
                }
                case ObjectMoved mv:
                {
                    // fidelity: M4-009
                    // CD10a (0x00533E4C..0x005341BA): the connected object by activeID (unknown: a warning, no
                    // broadcast); the charger's garbage moves and a movement inside the double-tap window stop here;
                    // otherwise SetIsMoving(true, ts) when not already moving, and ObjectMoved is broadcast. BTF's own
                    // Moved handler sets its moving flag only while no double-tap window is open (CD10g).
                    if (Connected(mv.ObjectID) is not { } c)
                    {
                        SourceLog(EngineLogLevel.Warning, null, "Robot.ActiveObjectMoved.UnknownActiveID", $"Could not find match for active object ID {unchecked((int)mv.ObjectID)}");
                        callouts.Add(() => MovementLocatedLoop(mv.ObjectID, -1, true, mv.Timestamp, "Robot.ActiveObjectMoved."));
                        SourceLog(EngineLogLevel.Warning, null, "ObjectMovedOrStoppedHelper.UnknownActiveID", $"Could not find match for active object ID {unchecked((int)mv.ObjectID)}"); break;
                    }
                    if (WorldId(c, Log) is not { } movedWorldId) break;
                    if (IsCharger(c, Log)) { SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.ActiveObjectMoved.Charger", "Charger sending garbage move messages"); break; }
                    SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.ActiveObjectMoved.ObjectMovedOrStopped", $"ObjectID: {movedWorldId} (Active ID {unchecked((int)mv.ObjectID)}), type: {c.Type}, axisOfAccel: {UpAxisName(mv.AxisOfAccel)}, accel: {F6(mv.Accel.X)} {F6(mv.Accel.Y)} {F6(mv.Accel.Z)}, time: {unchecked((int)mv.Timestamp)} ms");
                    if (WasObjectTappedRecently(unchecked((uint)movedWorldId))) { SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.ActiveObjectMoved.IgnoringMessage", $"Waiting for double tap id:{movedWorldId} ignoring movement message"); break; }
                    if (!c.Moving) { c.Moving = true; c.MovingChangedAt = mv.Timestamp; }
                    _robot.VisionModeRecipient?.World.SetConnectedMoving(unchecked((uint)movedWorldId),true,mv.Timestamp);
                    c.Accel = new Vector3(mv.Accel.X, mv.Accel.Y, mv.Accel.Z);
                    c.UpAxis = mv.AxisOfAccel;
                    c.LastSeenUtc = DateTime.UtcNow;
                    callouts.Add(() => MovementLocatedLoop(mv.ObjectID, movedWorldId, true, mv.Timestamp, "Robot.ActiveObjectMoved."));
                    if (ExcludeFromMovedBroadcast?.Invoke(c) != true)
                    {
                        c.LastBroadcastTimestamp = mv.Timestamp;
                        moved = c.SnapshotForApp(unchecked((uint)movedWorldId));
                        movementBroadcast = new CubeTimestampEvent(moved, c.LastBroadcastTimestamp);
                        // E2G ObjectMoved at 0x00534190..0x005341B0 substitutes the world ID.
                        nativeMovement = new ObjectMoved
                        {
                            Timestamp = mv.Timestamp,
                            ObjectID = unchecked((uint)movedWorldId),
                            Accel = mv.Accel,
                            AxisOfAccel = mv.AxisOfAccel
                        };
                    }
                    break;
                }
                case ObjectStoppedMoving sm:
                {
                    // fidelity: M4-009
                    // CD10b (0x00534636..0x00534AA4): the same lookup and charger filter; the double-tap test's result
                    // is discarded; SetIsMoving(false, ts) when moving; ObjectStoppedMoving is broadcast. BTF's Stopped
                    // handler clears its moving flag (CD10g).
                    if (Connected(sm.ObjectID) is not { } c)
                    {
                        SourceLog(EngineLogLevel.Warning, null, "Robot.ActiveObjectStopped.UnknownActiveID", $"Could not find match for active object ID {unchecked((int)sm.ObjectID)}");
                        callouts.Add(() => MovementLocatedLoop(sm.ObjectID, -1, false, sm.Timestamp, "Robot.ActiveObjectStopped."));
                        SourceLog(EngineLogLevel.Warning, null, "ObjectMovedOrStoppedHelper.UnknownActiveID", $"Could not find match for active object ID {unchecked((int)sm.ObjectID)}"); break;
                    }
                    if (WorldId(c, Log) is not { } stoppedWorldId) break;
                    if (IsCharger(c, Log)) { SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.ActiveObjectStopped.Charger", "Charger sending garbage move messages"); break; }
                    SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.ActiveObjectStopped.ObjectMovedOrStopped", $"ObjectID: {stoppedWorldId} (Active ID {unchecked((int)sm.ObjectID)}), type: {c.Type}, axisOfAccel: <unknown>, accel: 0.000000 0.000000 0.000000, time: {unchecked((int)sm.Timestamp)} ms");
                    _ = WasObjectTappedRecently(unchecked((uint)stoppedWorldId));
                    if (c.Moving) { c.Moving = false; c.MovingChangedAt = sm.Timestamp; }
                    _robot.VisionModeRecipient?.World.SetConnectedMoving(unchecked((uint)stoppedWorldId),false,sm.Timestamp);
                    c.LastSeenUtc = DateTime.UtcNow;
                    callouts.Add(() => MovementLocatedLoop(sm.ObjectID, stoppedWorldId, false, sm.Timestamp, "Robot.ActiveObjectStopped."));
                    if (ExcludeFromMovedBroadcast?.Invoke(c) != true)
                    {
                        moved = c;
                        c.LastBroadcastTimestamp = sm.Timestamp;
                        movementBroadcast = new CubeTimestampEvent(c.SnapshotForApp(unchecked((uint)stoppedWorldId)), sm.Timestamp);
                        // E2G ObjectStoppedMoving at 0x005349A6..0x005349AE uses the connected world ID.
                        nativeMovement = new ObjectStoppedMoving { Timestamp = sm.Timestamp, ObjectID = unchecked((uint)stoppedWorldId) };
                    }
                    break;
                }
                case ObjectUpAxisChanged ua:
                {
                    // fidelity: M4-009
                    // CD10c (0x00534D66..0x00534E1E): an unknown id is an error; otherwise ObjectUpAxisChanged is
                    // broadcast with the object's id. Nothing is stored on the engine's object; UpAxis here is the
                    // receiver's record of the broadcast.
                    if (Connected(ua.ObjectID) is not { } c) { SourceLog(EngineLogLevel.Error, null, "Robot.HandleActiveObjectUpAxisChanged.UnknownActiveID", $"Could not find match for active object ID {unchecked((int)ua.ObjectID)}"); callouts.Add(Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak); break; }
                    if (WorldId(c, Log) is not { } upWorldId) break;
                    SourceLog(EngineLogLevel.Info, "Unnamed", "Robot.HandleActiveObjectUpAxisChanged.UpAxisChanged", $"Type: {c.Type}, ObjectID: {upWorldId}, UpAxis: {UpAxisName(ua.UpAxis)}");
                    c.UpAxis = ua.UpAxis;
                    c.LastBroadcastTimestamp = ua.Timestamp;
                    upAxisBroadcast = new CubeUpAxisEvent(ua.Timestamp, upWorldId, ua.UpAxis);
                    c.LastSeenUtc = DateTime.UtcNow;
                    break;
                }
            }
        }
        foreach (var callout in callouts) callout();
        // fidelity: M4-025
        // D6/D5: HandleActiveObjectAvailable's game-side ObjectAvailable and the expiry ObjectUnavailable are
        // gated on robot+0x490, which is 0 at the ctor and has no writer in this build (D1..D4), so the engine
        // never broadcasts either. CubeDiscovered is this stack's availability notice, so it takes the same gate
        // and never fires in this build; the advertisement is still tracked for the connection path.
        if (discovered is not null && BroadcastsAvailableObjects) CubeDiscovered?.Invoke(discovered);
        if (connectionChanged is not null) ConnectionChanged?.Invoke(connectionChanged);
        if (tapped is not null) PublishTap(tapped, tappedId);
        if(moved is not null)_robot.Engine.QueueAppEvent(CubeMoved,moved);
        if(movementBroadcast is not null)_robot.Engine.QueueAppBroadcast(MovementBroadcast,new CubeTimestampEvent(
            movementBroadcast.Cube.SnapshotForApp(movementBroadcast.Cube.WorldObjectId),movementBroadcast.Timestamp));
        if (nativeMovement is not null && _robot.Engine.Robot?.HasExternalInterface == true)
        {
            var writer = new CladWriter();
            ushort tag = nativeMovement is ObjectMoved ? (ushort)0x0F : (ushort)0x10;
            nativeMovement.WriteBody(writer); // ObjectMoved::Pack 0x007B01C4 and the two-word stop body.
            _robot.Engine.DeliverAnimationReportToApp(tag, writer.ToArray());
            _robot.Engine.AnimationMessages.Deliver(tag, true, nativeMovement);
        }
        if(upAxisBroadcast is not null&&_robot.Engine.Robot?.HasExternalInterface==true)
        {
            //K24/534E14/511DE8: ONE app publication queued before synchronous local signal11.
            var writer=new CladWriter();writer.U32(upAxisBroadcast.Timestamp);writer.U32(unchecked((uint)upAxisBroadcast.ObjectID));writer.U8((byte)upAxisBroadcast.UpAxis);
            _robot.Engine.DeliverAnimationReportToApp(0x11,writer.ToArray(),_robot.Engine.CaptureAppEvent(UpAxisBroadcast,upAxisBroadcast));
            _robot.Engine.AnimationMessages.Deliver(0x11,true,upAxisBroadcast);
        }
        if(powerBroadcast is not null)_robot.Engine.QueueAppBroadcast(PowerLevelBroadcast,new ObjectPowerLevel{ObjectID=powerBroadcast.ObjectID,MissedPackets=powerBroadcast.MissedPackets,BatteryLevel=powerBroadcast.BatteryLevel});
    }

    /// <summary>The engine's ID-gated E2G tag 0x0D report, with its returned world ObjectID.</summary>
    public event Action<ObjectConnectionStateMessage>? ConnectionStateBroadcast;

    // fidelity: M11-085, M4-018
    internal void BroadcastConnectionState(ObjectConnectionStateMessage report)
    {
        _robot.Engine.QueueAppBroadcast(ConnectionStateBroadcast,report);
        _robot.Engine.AnimationMessages.Deliver(ObjectConnectionStateMessage.UnionTag, true, report);
        // Existing checked CubeLight recipient; CubeAccel's recipient is a no-op.
        // E2G 0x0D reaches the owners through their retained hub subscriptions (M15-056).
        _robot.Lights.Cubes.OnObjectConnectionState(report);
    }

    internal void RecordWorldConnection(ObjectConnectionStateMessage report)
    {
        // The app's Robot.cs HandleBlockDataConnectionChanged calls DeleteActiveObject
        // on the ID from 0x0D (0x00533D10..0x00533D2C). BlockWorld retains its pose.
        if (!IsLightCube(report.ObjectType)) return;
        lock (_gate)
        {
            if (report.ConnectedByte == 0) _disconnectedWorldIds.Add(report.ObjectID);
            else _disconnectedWorldIds.Remove(report.ObjectID);
        }
    }

    internal bool IsDisconnectedCubePose(uint objectId)
    {
        lock (_gate) return _disconnectedWorldIds.Contains(objectId);
    }

    internal void ReportObservedCube(uint objectId)
    {
        lock (_gate) _disconnectedWorldIds.Remove(objectId);
    }

    // fidelity: M4-009
    private void MovementLocatedLoop(uint activeId, int objectId, bool moving, uint timestamp, string prefix)
    {
        var world = _robot.VisionModeRecipient?.World;
        if (world is null)
        {
            Log("MISSING: M4-009 / M11-004 | FindLocatedMatchingObjects needs the attached BlockWorld"); return;
        }
        // Native message work is whole between frames (0x004ED62E before 0x004ED648).
        using var frameMutation = world.EnterPoseMutation();
        var filter = new Vision.BlockWorldFilter { OriginMode = Vision.OriginMode.InAnyFrame };
        filter.Predicates.Add(o => o.ActiveId == unchecked((int)activeId));
        var objects = world.FindLocatedMatchingObjects(filter);
        foreach (var o in objects)
        {
            // fidelity: M4-037
            if (unchecked((int)o.ObjectId) != objectId)
                _robot.Engine.EmitSourceLog(EngineLogLevel.Warning, null, prefix + "ActiveObjectInDifferentFramesWithDifferentIDs",
                    FormattableString.Invariant($"First object={unchecked((int)objects[0].ObjectId)} in '{world.RootName(objects[0])}'. This object={unchecked((int)o.ObjectId)} in '{world.RootName(o)}'."));
            world.ApplyMovedOrStopped(o,moving,timestamp);
        }
    }

    /// <summary>"%.2f": two decimals, the invariant point (ordinary values; the engine formats with the phone printf).</summary>
    // EnumToString(UpAxis) 0x007B9BE4..0x007B9BF6: unsigned >7 returns NULL; M4-032's %s renders (null).
    private static string UpAxisName(UpAxis axis) => (byte)axis <= 7 ? axis.ToString() : "(null)";

    private static string F2(double v) => v.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

    private static float BatteryPercentOf(float volts) => Cube.BatteryPercentOf(volts);
}
