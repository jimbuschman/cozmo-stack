using System.Net;
using Cozmo.Protocol;
using Cozmo.Robot.Animation;
using Cozmo.Transport;

namespace Cozmo.Robot;

/// <summary>Everything the robot reports about itself, kept current from the telemetry stream.</summary>
public sealed class RobotStateTracker
{
    public RobotAvailable? Available { get; private set; }
    public FirmwareVersion? Firmware { get; private set; }
    public ManufacturingID? Manufacturing { get; private set; }
    public RobotState? Latest { get; private set; }
    public AnimationState? Animation { get; private set; }
    public bool TimeSynced { get; private set; }
    /// <summary>True once the robot has answered the animation-controller init with its own state stream.</summary>
    public bool AnimationsEnabled => Animation is not null;

    public int StateCount { get; private set; }
    public DateTime? FirstStateUtc { get; private set; }
    public DateTime? LastStateUtc { get; private set; }

    /// <summary>Written on the transport's dispatch thread; read it through the members below.</summary>
    private readonly Dictionary<RobotMessageId, int> _histogram = new();
    private readonly object _gate = new();

    /// <summary>A copy of the message counts, safe to enumerate while the robot is still talking.</summary>
    public Dictionary<RobotMessageId, int> HistogramSnapshot()
    {
        lock (_gate) return new Dictionary<RobotMessageId, int>(_histogram);
    }

    /// <summary>How many of this message have arrived.</summary>
    public int CountOf(RobotMessageId id)
    {
        lock (_gate) return _histogram.GetValueOrDefault(id);
    }

    /// <summary>How many distinct message types have arrived.</summary>
    public int DistinctMessageTypes { get { lock (_gate) return _histogram.Count; } }

    /// <summary>The robot recalibrates head and lift on every connect; motors should wait for this.</summary>
    public bool CalibratingMotors => HeadCalibrating || LiftCalibrating;

    /// <summary>Whether any MotorCalibration message has arrived at all.</summary>
    public bool CalibrationSeen { get; private set; }

    /// <summary>Whether the head is calibrating right now.</summary>
    public bool HeadCalibrating { get; private set; }
    // Host observation of the incoming D1 head start/finish pair, not a change
    // to the calibration handler. F0 timestamp marks the last state before finish.
    internal uint HeadCalibrationCompletionEpoch { get; private set; }
    internal uint? HeadCalibrationCompletedAtState { get; private set; }
    /// <summary>Whether the lift is calibrating right now.</summary>
    public bool LiftCalibrating { get; private set; }

    /// <summary>Whether the head has been seen to start and then finish calibrating.</summary>
    public bool HeadCalibrated { get; private set; }
    /// <summary>Whether the lift has been seen to start and then finish calibrating.</summary>
    public bool LiftCalibrated { get; private set; }

    /// <summary>
    /// Whether both motors have completed calibration.
    ///
    /// Head and lift are tracked apart because the robot calibrates them separately and reports each with
    /// its own <c>MotorID</c>. Collapsing both into one flag meant the lift finishing cleared it while the
    /// head was still moving, so motion was allowed too early. It also means an arriving RobotState is not
    /// on its own evidence of readiness: the calibration messages are.
    /// </summary>
    public bool CalibrationComplete => HeadCalibrated && LiftCalibrated && !CalibratingMotors;

    public event Action<RobotState>? StateUpdated;

    public uint? SerialNumber => Available?.SerialNumberHead;
    public int? FirmwareVersionNumber => Firmware?.Version;
    public float? HeadAngleRad => Latest?.HeadAngle;
    /// <summary>The lift arm angle in radians, as the robot reports it (see <see cref="RobotState.LiftAngleRad"/>).</summary>
    public float? LiftAngleRad => Latest?.LiftAngle;
    /// <summary>The lift height in millimetres, converted as the engine's <c>Robot::GetLiftHeight</c> converts it.</summary>
    public float? LiftHeightMm => Latest?.LiftHeightMm;
    public float? BatteryVolts => Latest?.BatteryVoltage;
    public bool OnCharger => Latest?.Has(RobotStatusFlag.IsOnCharger) ?? false;
    public bool Charging => Latest?.Has(RobotStatusFlag.IsCharging) ?? false;
    public bool PickedUp => Latest?.Has(RobotStatusFlag.IsPickedUp) ?? false;
    public bool CliffDetected => Latest?.Has(RobotStatusFlag.CliffDetected) ?? false;
    public double StateRateHz => StateCount > 1 && FirstStateUtc is { } f && LastStateUtc is { } l && l > f
        ? (StateCount - 1) / (l - f).TotalSeconds : 0;

    public void Handle(RobotMessage m)
    {
        RobotState? newState = null;
        lock (_gate)
        {
        _histogram[m.Id] = _histogram.GetValueOrDefault(m.Id) + 1;
        switch (m)
        {
            case RobotAvailable a: Available = a; break;
            case FirmwareVersion f: Firmware = f; break;   // fidelity: M2-006
            case ManufacturingID i: Manufacturing = i; break;
            case SyncTimeAck: TimeSynced = true; break;
            case AnimationState a: Animation = a; break;
            case MotorCalibration c:
                CalibrationSeen = true;
                switch (c.MotorID)
                {
                    case MotorID.MOTOR_HEAD:
                        // A motor that starts calibrating is no longer calibrated: CalibrationComplete must not
                        // stay true while the head or lift is being re-zeroed, or normal motion would be accepted
                        // in the middle of it.
                        if (!c.CalibStarted && HeadCalibrating)
                        {
                            HeadCalibrationCompletionEpoch++;
                            HeadCalibrationCompletedAtState = Latest?.Timestamp;
                        }
                        HeadCalibrating = c.CalibStarted;
                        if (c.CalibStarted) HeadCalibrated = false; else HeadCalibrated = true;
                        break;
                    case MotorID.MOTOR_LIFT:
                        LiftCalibrating = c.CalibStarted;
                        if (c.CalibStarted) LiftCalibrated = false; else LiftCalibrated = true;
                        break;
                }
                break;
            case RobotState s:
                Latest = s; StateCount++;
                LastStateUtc = DateTime.UtcNow; FirstStateUtc ??= LastStateUtc;
                newState = s;
                break;
        }
        }
        // The public event goes out one subscriber at a time. A plain multicast invoke runs the whole
        // list as a single call, so a subscriber that throws takes the rest of the list with it - and,
        // because this handler runs first in the robot's routing, the exception would escape into
        // CozmoRobot.OnData and leave the camera, the sensors, the cubes and every Message subscriber
        // without the message at all. A public subscriber must not be able to do that.
        if (newState is not null) EventFan.Raise(StateUpdated, newState, HandlerFaulted);
    }

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the state right after construction, for a removed robot (CB33, CC26: the Robot is deleted; CC27: a
    /// later ConnectToRobot builds it afresh). Subscribers are kept.
    /// </summary>
    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            _histogram.Clear();
            Available = null; Firmware = null; Manufacturing = null; Latest = null; Animation = null;
            TimeSynced = false;
            StateCount = 0; FirstStateUtc = null; LastStateUtc = null;
            CalibrationSeen = false;
            HeadCalibrating = false; LiftCalibrating = false;
            HeadCalibrationCompletionEpoch = 0; HeadCalibrationCompletedAtState = null;
            HeadCalibrated = false; LiftCalibrated = false;
        }
    }

    /// <summary>
    /// Raised when a subscriber to one of this tracker's events threw, with what it threw. The fault is
    /// contained rather than hidden: the internal routing carries on, and this says that it did.
    /// </summary>
    public event Action<Exception>? HandlerFaulted;
}

/// <summary>
/// Raising an event without letting one subscriber decide for the others.
///
/// The transport already does this for its own events (<c>ReliableTransport.Fan</c>); the device layer
/// needs it for the same reason. Every target is invoked separately, a fault is reported against that
/// target alone, and the rest of the list still runs.
/// </summary>
internal static class EventFan
{
    public static void Raise<T>(Action<T>? handler, T arg, Action<Exception>? faulted)
    {
        if (handler is null) return;
        foreach (var t in handler.GetInvocationList())
        {
            try { ((Action<T>)t)(arg); }
            catch (Exception e) { try { faulted?.Invoke(e); } catch { } }
        }
    }
}

/// <summary>
/// A connected Cozmo, exposed as devices rather than protocol messages.
///
/// <code>
/// using var robot = await CozmoRobot.ConnectAsync(IPAddress.Parse("172.31.1.1"));
/// robot.Camera.FrameReceived += f =&gt; f.Save($"frame{f.ImageId}.jpg");
/// robot.StartCamera();
/// robot.Display.Show(FaceBitmap.TestPattern());
/// robot.Audio.PlayTone(440, TimeSpan.FromSeconds(1));
/// </code>
///
/// This is the device layer only: it turns the verified protocol into camera frames, face images,
/// audio and robot state. Actions, animations, navigation and behaviours belong above it.
/// </summary>
public sealed partial class CozmoRobot : IDisposable
{
    /// <summary>Supplies the app's wake notification (G2E166), also sent once when each connection is ready.</summary>
    // fidelity: M15-073
    public void NotifyCozmoWakeup()=>Engine.PostGameMessage(()=>Engine.AnimationMessages.Deliver(166,false,null));
    /// <summary>Queue the source VisionWhileMoving input for the current robot.</summary>
    public void SetVisionWhileMoving(bool enabled)
    {var owner=Engine.Robot;Engine.PostGameMessage(()=>{if(owner is not null&&ReferenceEquals(Engine.Robot,owner))Engine.AnimationMessages.Deliver(0x86,false,enabled);});}
    /// <summary>Queue a configured behavior request to the native Selection chooser.</summary>
    public void ExecuteBehaviorById(byte id,int numRuns=-1)
    { var owner=Engine.Robot;var body=new Cozmo.Protocol.ExecuteBehaviorByIDMessage(id,numRuns).PackBody();Engine.PostGameMessage(()=>{if(owner is not null&&ReferenceEquals(Engine.Robot,owner))Engine.AnimationMessages.Deliver(0x94,false,body);}); }
    /// <summary>Queue an executable-type request to the native Selection chooser.</summary>
    public void ExecuteBehaviorByExecutableType(byte type,int numRuns=-1)
    { var owner=Engine.Robot;var body=new Cozmo.Protocol.ExecuteBehaviorByExecutableTypeMessage(type,numRuns).PackBody();Engine.PostGameMessage(()=>{if(owner is not null&&ReferenceEquals(Engine.Robot,owner))Engine.AnimationMessages.Deliver(0x93,false,body);}); }
    /// <summary>Sets the default head and lift posture through the engine's game input.</summary>
    public void SetDefaultHeadAndLiftState(bool enable, float headRadians, float liftHeightMm)
        => Engine.PostGameMessage(()=>Engine.AnimationMessages.Deliver(0xA2, false, new DefaultHeadAndLiftState(enable, headRadians, liftHeightMm)));
    /// <summary>The manager owned by the current native robot; null before connection or after removal.</summary>
    internal Behavior.BehaviorManager? BehaviorManager => Engine.Robot?.BehaviorManagerOwner;
    private void BindNativeBehaviorManager(EngineRobot native)
    {
        var animations=Animations;
        var context=new Behavior.BehaviorContext{Robot=this,Triggers=animations.DrivingTriggerMap??new Behavior.AnimationTriggerMap(),NativeTriggersProvider=()=>animations.DrivingTriggerMap,
            ClockSec=()=>Engine.Timer.Seconds,Needs=Engine.Needs};
        var manager=new Behavior.BehaviorManager(context,null,bindSensorOwner:true,nativeOwner:native);
        // fidelity: M8-012, M10-004, M10-008: bind the actual robot and movement owners.
        manager.UpdateRobotPropertiesForReaction=active=>{ Motion.DirectDriveDisabled=active; native.ActionList.ExternalActionsDisabled=active; };
        if(native.HasExternalInterface)
            manager.BindHostReactionTransitionSender(Engine.BroadcastReactionTransition);
        manager.SourceLog=(l,c,k,t)=>Engine.EmitSourceLog(l,c,k,t);
        native.BehaviorManagerOwner=manager;
        native.NativeBehaviorRuntimeConstructing=true;
        try { native.NativeBehaviorRuntime=new(this,native,manager,context,_vision); }
        catch { native.NativeConfiguredScoreFields=null; throw; }
        finally { native.NativeBehaviorRuntimeConstructing=false; }
        if (native.HasExternalInterface) { manager.AttachSparkInput(); manager.AttachDefaultPostureInput(); }
    }

    private void BindNativeReactionMap(EngineRobot native)
    {
        var manager = native.BehaviorManagerOwner!;
        var runtime = native.NativeBehaviorRuntime!;
        manager.InitializeRobotReactions(Engine.HostReactionMap, _vision, runtime.Manipulation, runtime.Bound, native);
        manager.BindReactionDependencies(runtime.Manipulation, runtime.Bound, native);
        BindNativeSevereNeeds(native);
    }
    private bool _severeNeedsConstructed;
    private volatile bool _connectionReadyForWake;
    private bool _automaticWakeSent;
    private Action? _severeNeedsUpdate;
    // fidelity: M15-072, M15-073 -- the native owner exists even without the host Freeplay handle.
    private void BindNativeSevereNeeds(EngineRobot native)
    {
        _connectionReadyForWake=false;_automaticWakeSent=false;
        var ai=native.NativeBehaviorRuntime!.AI;
        var severe=ai.SevereNeeds;
        severe.SourceLog=(l,c,k,t)=>Engine.EmitSourceLog(l,c,k,t);
        severe.PushDriving=(start,loop,end,name)=>Animations.DrivingAnimations.Push(new(start,loop,end),name);
        severe.RemoveDriving=Animations.DrivingAnimations.Remove;
        severe.PushIdle=Animations.Scheduler.PushIdleAnimation;
        severe.RemoveIdle=name=>Animations.Scheduler.RemoveIdleAnimation(name,Engine.Timer.TimeStampMs);
        severe.DisableReactions=native.BehaviorManagerOwner!.DisableReactionsWithLock;
        severe.RemoveReactions=native.BehaviorManagerOwner.RemoveDisableReactionsLock;
        severe.Subscribe(Engine,native.HasExternalInterface);
        if(_severeNeedsConstructed||Engine.AIComponentUpdate is null)Engine.AIComponentUpdate=_severeNeedsUpdate;
        _severeNeedsConstructed=true;
        // 0x00572A30 retires the severe-needs handle vector. The managed owner retains its actual wake subscription.
        ai.BindDestructionRecipient(0x30,severe.Dispose);
        native.Lifetime.Bind(0x264,_=>ai.DestroyDirect()); // tracker storage retires at +2C; no second ForceUpdate
    }
    public ReliableTransport Transport { get; }
    public CozmoCamera Camera { get; } = new();
    /// <summary>The camera's exposure, gain and colour settings, and the connection-time calibration read (M3-019..M3-023).</summary>
    public CameraSettings CameraSettings { get; }
    public CozmoDisplay Display { get; }
    public CozmoAudio Audio { get; }
    public RobotStateTracker State { get; } = new();
    /// <summary>Wheels, head and lift.</summary>
    public CozmoMotion Motion { get; }
    /// <summary>The robot's carrying component, shared by docking and outgoing engine state.</summary>
    public Manipulation.CarryingComponent Carrying { get; internal set; } = new();
    internal Vision.BlockWorld LocalizationWorld { get; set; } = new(deferMap: true);
    // fidelity: M4-017
    internal Vision.VisionSystem? VisionModeRecipient { get; set; }
    private readonly Vision.VisionSystem? _vision;
    /// <summary>The robot-owned vision system and world model, constructed before connection.</summary>
    public Vision.VisionSystem Vision => _vision ?? throw new InvalidOperationException("World-less unit-test composition has no VisionSystem.");
    internal bool IsCanonicalVision(Vision.VisionSystem vision) => ReferenceEquals(_vision, vision);
    /// <summary>
    /// The canonical VisionSystem's worker init flag (VisionSystem::IsInitialized, +0x58) for <paramref name="owner"/>, for
    /// the M11-059 gate in <see cref="CameraSettings"/>; null without a VisionSystem or when the flag is not knowable.
    /// </summary>
    internal bool? NativeVisionWorkerInitialized(EngineRobot owner) => _vision?.NativeWorkerInitializedFor(owner);
    /// <summary>Backpack LEDs and the infrared headlight.</summary>
    public CozmoLights Lights { get; }
    /// <summary>Everything the robot reports about itself: power, motion, IMU and cliffs.</summary>
    public CozmoSensors Sensors { get; }
    /// <summary>Light cube discovery, connection state and basic telemetry.</summary>
    public CozmoCubes Cubes { get; }
    /// <summary>Cube accelerometer streams and the shake listeners on them.</summary>
    public CubeAccelStreams CubeAccel { get; }
    /// <summary>Cozmo's own animation clips and groups, on one deterministic timeline.</summary>
    public CozmoAnimations Animations { get; }
    /// <summary>The procedural face: nineteen parameters per eye, and named expressions.</summary>
    public CozmoFace Face { get; }

    /// <summary>Every decoded robot message, after the devices have seen it.</summary>
    public event Action<RobotMessage>? Message;
    internal event Action<RobotMessage>? MessageInternal;

    // fidelity: M1-024, M1-025, M1-026, M1-027, M1-028, M1-029, M1-030, M1-031, M1-041, M1-040, M1-042
    /// <summary>
    /// The engine's app layer for this robot (<see cref="CozmoEngine"/>): the 60 ms tick, the connection manager,
    /// MessageHandler and the initial-connection handshake. Robot messages reach the devices only from its per-tick
    /// drain (M1-024), and every message the devices send goes through its send path (M1-026).
    /// </summary>
    public CozmoEngine Engine { get; }
    private string? _ownedOfflineAnimationCache;

    // Test/replay seam only. Production Create keeps CozmoEngineOptions' app cache default unchanged.
    private static CozmoRobot CreateWithOfflineCache(TransportOptions? options,ReliableTransport transport,
        CozmoEngineOptions settings,IEngineTransport? port=null,Func<long>? engineClock=null,
        Action<CozmoEngine>? engineCreated=null,Action<string>? beforeAnimationFileStat=null)
    {
        string? owned=null;
        if(settings.AnimationCachePath==new CozmoEngineOptions().AnimationCachePath)
        {
            owned=Directory.CreateTempSubdirectory("cozmo-offline-cache-").FullName;
            settings=new CozmoEngineOptions {
                FilesPath=settings.FilesPath,ResourcesPath=settings.ResourcesPath,SpeechSoundBankDirectory=settings.SpeechSoundBankDirectory,SpeechAudioArchivePath=settings.SpeechAudioArchivePath,BlockPoolPath=settings.BlockPoolPath,ReconnectPooledCubes=settings.ReconnectPooledCubes,NeedsDeviceDirectory=settings.NeedsDeviceDirectory,NeedsSystemClockMicroseconds=settings.NeedsSystemClockMicroseconds,NotificationHistory=settings.NotificationHistory,OmitNotificationHistoryForTests=settings.OmitNotificationHistoryForTests,
                DataCollectionEnabled=settings.DataCollectionEnabled,DasDeviceIdPath=settings.DasDeviceIdPath,DasDeviceId=settings.DasDeviceId,LabLocaleLanguage=settings.LabLocaleLanguage,LabLocaleCountry=settings.LabLocaleCountry,EngineConfigJson=settings.EngineConfigJson,AudioInputDispatch=settings.AudioInputDispatch,BeforeStart=settings.BeforeStart,
                AnimationCachePath=owned,VerboseLogDisplay=settings.VerboseLogDisplay,AnimationStreamBudgetBytes=settings.AnimationStreamBudgetBytes,C2=settings.C2,
                VisionCalibration=settings.VisionCalibration,VisionDetector=settings.VisionDetector,
                VisionOkaoRecognizer=settings.VisionOkaoRecognizer,OmitVisionForTest=settings.OmitVisionForTest,
                DataPlatformPersistentPath=settings.DataPlatformPersistentPath,RobotVolume=settings.RobotVolume,
            };
        }
        t_constructingOffline=true;
        try{return new CozmoRobot(options,transport,settings,port,engineClock,engineCreated,beforeAnimationFileStat){_ownedOfflineAnimationCache=owned};}
        catch{if(owned is not null)Directory.Delete(owned,true);throw;}
        finally{t_constructingOffline=false;}
    }

    /// <summary>Set while CreateOffline/CreateForTest construct a robot: such a robot never talks to a real Cozmo, so with no
    /// explicit BlockPoolPath it keeps no block pool file instead of the user's real one (DefaultBlockPoolPath).</summary>
    [ThreadStatic] private static bool t_constructingOffline;
    private readonly bool _offlineHost = t_constructingOffline;

    private CozmoRobot(TransportOptions? options, ReliableTransport? transport, CozmoEngineOptions? engineOptions,
                       IEngineTransport? port = null, Func<long>? engineClock = null,
                       Action<CozmoEngine>? engineCreated = null, Action<string>? beforeAnimationFileStat = null)
    {
        Transport = transport ?? new ReliableTransport(options);
        var realPort = port is null ? new ReliableTransportPort(Transport) : null;
        // fidelity: M1-054 — B-M1-3 N1: this constructor owns the transport even when engine construction fails.
        try { Engine = new CozmoEngine(port ?? realPort!, engineOptions, engineClock, productionHost: !_offlineHost); }
        catch { Transport.Dispose(); throw; }
        engineCreated?.Invoke(Engine); // Test-only observer, attached before any device constructor runs.
        BeforeAnimationFileStat = beforeAnimationFileStat;
        if (realPort is not null) realPort.Log = Engine.EmitStackLog;
        // fidelity: M3-012
        // The raw-bitmap face (MD3) and the single-frame audio sends go out at once, but in the stream counters
        // (C11), since the robot counts what it plays of them in the AnimationState the budget is refreshed from.
        Display = new CozmoDisplay(SendStreamDirect,
                                   Transport.Options.MaxFramePayloadBytes - CozmoDisplay.MessageOverhead);
        Audio = new CozmoAudio(m => SendMessage(m, flush: true));
        CameraSettings = new CameraSettings(this, m => SendMessage(m));
        Engine.HasCameraCalibration = () => CameraSettings.Calibration is not null;
        // Each raw face frame is paired with an audio frame, unless a Play is feeding audio frames (MD3, M3-017).
        Display.BeforeFrame = () => { if (!Audio.Busy) SendStreamDirect(new AudioSilence()); };
        Motion = new CozmoMotion(this);
        // fidelity: M4-017, M4-018
        // M4-036: retain the host containers at construction; emit loader logs only at L0 after StartEngine.
        SourceLogSink loadingLog = (level, channel, key, text) =>
            _lightLoadingLogs.Add((level, channel, key, text));
        Lights = new CozmoLights(this, BackpackLightAnimations.Load(Engine.Options.ResourcesPath, Engine.Log, loadingLog,
                                     deferLoaderLogs: true, beforeStat: beforeAnimationFileStat),
                                 CubeLightAnimations.CreateDeferred(Engine.Options.ResourcesPath, Engine.Log, (level, channel, key, text) =>
                                 { lock (_lightLoadingLogs) _cubeLoadingLogs.Add((level, channel, key, text)); }));
        LocalizationWorld.SourceLog = (l, c, k, t) => Engine.EmitSourceLog(l, c, k, t);
        Engine.DelocalizationWorld=LocalizationWorld;
        LocalizationWorld.NativeSnapshotOwner=()=>Engine.Robot;
        LocalizationWorld.NativeCurrentCamera = owner => owner.CopyCurrentCameraPose(Motion.ObservationHeadAngleRad);
        // fidelity: M12-032 — the PathComponent's origin dispatch (0x0064980C) and its Rejigger (0x006499D0)
        // read the live Robot's PoseOriginList (Robot+0x294) and drive-center pose (0x005477A0).
        Motion.Path.OriginOwnerInput = () => Engine.Robot;
        LocalizationWorld.DelocalizeRuntime=()=>Engine.Robot?.Delocalize(Carrying.IsCarryingObject);
        LocalizationWorld.Log += Engine.EmitStackLog;
        // fidelity: M13-032 — bind the constructor's first delocalization to this robot's live map owner.
        Engine.ConstructorMapCreated = () =>
        {
            LocalizationWorld.ConstructMapComponent();
            // fidelity: M13-030 — seed each map from Robot+0x2C, the stored RobotState timestamp (zero before the first state).
            // Separate construction input: existing producer-clock gaps are not changed by this job.
            LocalizationWorld.Maps.ConstructionRobotTimestamp = () => Engine.Robot?.StoredState?.Timestamp ?? 0u;
            if (Engine.Options.C2.ObstacleMemory || Engine.Options.C2.SurfaceBoundary)
            {
                var component = LocalizationWorld.Maps;
                component.ConfigureHazardMemory = (origin, map) =>
                {
                    bool Current() => ReferenceEquals(component, LocalizationWorld.Maps) &&
                        ReferenceEquals(component.Current, map) && Engine.Robot?.CurrentOriginId == origin;
                    map.RememberC2Hazard = (polygon, data) =>
                    {
                        if (Current() && Engine.Robot is { } owner && (Engine.Options.C2.ObstacleMemory || data.Type == Cozmo.Robot.Vision.MemoryMapContentType.Cliff))
                            Engine.RoomMap.RememberHazard(owner, origin, polygon, data);
                    };
                    if(Engine.Options.C2.ObstacleMemory) map.ReadC2Hazards = () => Current() ? Engine.RoomMap.Hazards(Engine.Robot,forPlanning:true) : [];
                    if(Engine.Options.C2.SurfaceBoundary) map.ReadC2SurfaceBoundary = () => Current() ? Engine.SurfaceBoundary.Current(Engine.Robot,LocalizationWorld) : null;
                    map.ReadC2KeepOutZones = () => Current() ? Engine.RoomMap.KeepOutZones(Engine.Robot) : [];
                    map.C2HazardDecision = message => Engine.EmitStackLog(CozmoC2Settings.ObstacleMemoryName + ": " + message);
                };
            }
            if (Engine.Options.C2.CliffEdge)
            {
                // C2:cliff-edge on every map this component builds, and on the one already built.
                var maps = LocalizationWorld.Maps;
                var prior = maps.ConfigureHazardMemory;
                maps.ConfigureHazardMemory = (origin, map) => { prior?.Invoke(origin, map); map.C2CliffEdges = true; };
                foreach (var built in maps.Maps.Values) built.C2CliffEdges = true;
            }
            if (Engine.Options.C2.EdgeWalls)
            {
                // C2:edge-walls on every map this component builds, and on the one already built.
                var maps = LocalizationWorld.Maps;
                var prior = maps.ConfigureHazardMemory;
                maps.ConfigureHazardMemory = (origin, map) => { prior?.Invoke(origin, map); map.C2EdgeWalls = true; };
                foreach (var built in maps.Maps.Values) built.C2EdgeWalls = true;
            }
        };
        LocalizationWorld.RobotTimestamp = () => State.Latest?.Timestamp ?? 0;
        LocalizationWorld.CurrentRobotPose = () => Engine.Robot?.MainPose; // borrowed native Robot::GetPose; admission updates it
        // 0x00516EC0 -> VisionComponent+0xE8 (0x006527A2). Bind before the first MapComponent is constructed.
        LocalizationWorld.LastImageTimestamp = () => CameraSettings.LastProcessedImageTimestamp;
        LocalizationWorld.OriginNode = id => Engine.Robot?.OriginNames.Get(id);
        LocalizationWorld.BaseStationSeconds = () => Engine.Timer.Seconds;

        Sensors = new CozmoSensors(this, State);
        Cubes = new CozmoCubes(this);
        CubeAccel = new CubeAccelStreams(this);
        Engine.BindCubeMessageOwners = robot => { CubeAccel.AttachRobot(robot); Cubes.AttachRobot(robot); };
        Animations = new CozmoAnimations(this);
        Face = new CozmoFace(this);
        // fidelity: M3-017, M3-013
        // Play (policy M3-017) goes through the engine's send buffer and budget; each of its frames is followed by
        // the face, so a tone keeps the face on screen.
        Audio.AttachStream(Animations.Scheduler.Stream, Animations.KickStream);
        Audio.PairedMessage = () => new Protocol.FaceImage { Image = Display.LastPayload ?? BlankFace };
        Audio.TrySend = m => SendMessage(m);
        // fidelity: M3-002, M3-005
        Camera.TimeSynced = () => Engine.Robot?.TimeSynced ?? false;
        Camera.EventTime = () => Engine.Timer.Seconds;
        Camera.CompletedImageEventTime=t=>Engine.Robot?.ObserveCompletedImageEvent(t);
        Camera.Log += l => Engine.Log(l);
        Camera.SourceLog = (level, channel, key, text) => Engine.EmitSourceLog(level, channel, key, text);
        CameraSettings.SourceLog += (level, channel, key, text) => Engine.EmitSourceLog(level, channel, key, text);
        // fidelity: M3-022
        // One robot-level NV storage owner serves every read (NVStorageComponent): the VisionComponent's
        // connection-time calibration read is queued on it rather than subscribing on its own.
        Engine.NvStorage = new NvStorageComponent(this);
        Engine.InitBackupContext(); // M15-043: context-owned static unlock handler, also usable without a Robot.
        // fidelity: M3-019, M3-022, M3-013
        Engine.VisionConnected = CameraSettings.OnRobotConnected;
        Engine.AnimationStreamerUpdate = Animations.EngineUpdate;
        Engine.AnimationAudioCallbacks = () =>
        {
            if (Engine.RuntimeWwiseAudio is { } audio) audio.UpdateMusicAtEngineTail();
            else Engine.Robot?.UpdateFixtureMusicAtEngineTail();
            Animations.DrainAuthoredAudioCallbacks();
        };
        // fidelity: M4-010, M4-017, M4-018, M4-020, M4-023, M1-041
        Engine.StateStored = s => Cubes.Connections.SetRobotTime(s.Timestamp);
        // fidelity: M1-053
        Engine.PublicationPose = Sensors.PublicationPose;
        Engine.CarryingOwnerConstructed = value => Carrying = value; // M12-040: fresh +284 storage, before constructor Delocalize.
        Engine.PublicationCarrying = () => (unchecked((int)(Carrying.CarriedObjectId ?? uint.MaxValue)),
            unchecked((int)(Carrying.CarriedOnTopId ?? uint.MaxValue)));
        Engine.PublicationHeadTracking = () => Motion.HeadTrackingObjectId;
        Engine.PublicationHeadAngle = () => Motion.HeadAngleRad;
        Engine.PublicationImageTimestamp = () => CameraSettings.LastProcessedImageTimestamp;
        Engine.PublicationLocalizedTo = () => unchecked((int)(LocalizationWorld.LocalizedToObjectId ?? uint.MaxValue));
        Engine.PublicationGameStatus = () => (LocalizationWorld.Robot2C4, (sbyte)Sensors.OffTreadsState);
        Engine.RobotComponentsUpdate = UpdateComponents;
        Engine.BlockTapFilterUpdate = UpdateTapFilter;
        // fidelity: M11-074
        Engine.RobotMapUpdate = () => LogCallbackDeferral.RunGated(LocalizationWorld.FrameGate, () =>
        {
            if(Engine.Robot is {} native)LocalizationWorld.Maps.UpdateRobotPose(native.MainPose,
                Sensors.CliffDetectedByEvent,native.StoredState?.Timestamp ?? 0,LocalizationWorld.MapClearQuad);
        });
        // fidelity: M4-019
        Engine.ChargerPlatformUpdate = ChargerPlatformStepWithoutWorld;
        Engine.RobotStateHistoryClear = () => StateHistoryCleared?.Invoke();
        // fidelity: M4-019, M4-018
        // SC4d: Robot::Delocalize calls ClearCliffRunningStats (D2, 0x00510A5A) on every call: the constructor's
        // (M4-020 ConstructorDelocalize) and the two runtime callers in VisionSystem (the tread boundary 0x00512BA6 and the
        // 101st frame mismatch 0x00512F96, M11-019). C11.2: Delocalize also sets robot+0x2C4 = 0 and raises RobotDelocalized,
        // which the CubeLightComponent hears (M4-048: it sets comp+0x21, held until the flag returns to 1).
        Engine.ClearDelocalizationCliffs = () =>
        {
            Sensors.ClearCliffRunningStats();
            Sensors.OffTreads.MarkDelocalized();
        };
        Engine.DelocalizationCubeHook=Lights.Cubes.OnRobotDelocalized;
        LocalizationWorld.ActiveObjectPoseStateChanged=Lights.Cubes.OnActiveObjectPoseStateChanged;
        // fidelity: M11-069
        Engine.DelocalizationComponentHook=(native,stage)=>
        {
            // B-M11-8 item 1: FaceWorld::OnRobotDelocalized (0x004F55E4..0x004F563A) only erases each face's viz object
            // (0x004F5614) and stores the sentinel; VizManager produces no output (V1-V6), so nothing observable happens.
            if(stage=="FaceWorld")return;
            if(stage=="AIComponent" && native.NativeBehaviorRuntime?.Manipulation is {} manipulation)
            {
                // 0x00569F4E -> veneer 0x008CB6CC -> AIWhiteboard::OnRobotDelocalized (0x0056A686):
                // the existing zombie-object cleanup, render and beacon clear are the entire AI callback.
                manipulation.Whiteboard.OnRobotDelocalized();
                return;
            }
            if(stage=="BehaviorManager")return; // 0x005A470C is bx lr.
            if(stage=="MovementComponent")
            {
                Sensors.UnexpectedMovement.Reset(); // 0x0063E2E4..0x0063E2F2: +A0, +94, +98, +9C = 0.
                return;
            }
            Behavior.SteppedBehavior.ReportMissing("M11-069 "+stage+".OnRobotDelocalized body/recipient is not built here (0x00510D66..0x00510D80)");
        };
        // fidelity: M4-018
        // C11.2 L6: the cube-light refresh gate reads robot+0x2C4, the stack's OffTreadsClassifier.Robot2C4.
        Lights.Cubes.IsLocalized = () => Sensors.OffTreads.Robot2C4 != 0;
        // fidelity: M1-024
        // Messages reach the devices only from the engine's per-tick drain (B25, CD10), not from the transport.
        Engine.DeviceRoute = RouteToDevices;
        Engine.DeviceRouteOwned = RouteToDevicesOwned;
        Engine.TapFilterRoute = m => Cubes.HandleTapFilterMovement(m);
        Engine.CubeAccelRoute = m => CubeAccel.Handle(m);
        Engine.MovementExitSdkMode = Motion.OnExitSdkMode;
        Engine.PublicRoute = m =>
        {
            // Freeze the raw host view at publication; internal engine consumers remain synchronous.
            Engine.QueueAppEvent(Message,m is RawRobotMessage raw
                ? new RawRobotMessage(raw.Id,(byte[])raw.Body.Clone(),raw.ParseNote)
                : RobotMessage.Parse(m.ToBytes()));
            EventFan.Raise(MessageInternal,m,e=>Fault(e));
        };
        Engine.Faulted = Fault;
        // fidelity: M1-025, M1-015
        // CB33, CC26: RemoveRobot deletes the Robot, and with it every Robot component; CC27: a later ConnectToRobot
        // builds everything afresh. The M1 device objects on this robot (and the VisionSystem built on it) stay here,
        // because callers hold them, so each is put back in its as-constructed state instead (ResetDevices).
        // NOT YET RESET (named residual for M12-M15): the upper-layer Robot components the engine also builds in
        // Robot::Robot 0x0050FBF1 and deletes with it - DockingSystem's Carrying (CarryingComponent), DockingComponent,
        // PathFollower, MoodManager, ReactiveBehavior - are
        // built by callers here and keep their state across a removal.
        Engine.RobotRemoved = ResetDevices;
        // fidelity: M4-026, M4-027
        // ~Robot's AbortAll and the component deletions the M4 devices stand for, at the Robot's Lifetime slots.
        Engine.BindRobotLifetime = robot =>
        {
            Motion.BindRobotLifetime(robot);
            Animations.BindRobotLifetime(robot);
            robot.Lifetime.Bind(0x394, _ => Camera.RetireEncodedImageStorage());
            robot.Lifetime.Bind(0x47C, _ => Cubes.Connections.RetireAdvertisementTable());
        };
        // fidelity: M4-011
        // Robot::SetPhysicalRobot(true), reached only from HandleFirmwareVersion, loads the block pool.
        Engine.BlockFilterInit = LoadBlockPool;
        Engine.BlockFilterFactory = () => Cubes.Connections; // M10-014: the existing live filter state, not a parallel pool.
        Engine.RequestInitialBlockPool=Cubes.Connections.GetBlockPool;
        Engine.BindNeedsRobotServices();
        _severeNeedsUpdate=()=>Engine.Needs.SevereNeeds.Update();
        Engine.AIComponentUpdate=_severeNeedsUpdate;
        // fidelity: M7-017 — the streamer reads the engine-owned component even without a Freeplay handle.
        Animations.Scheduler.DesiredFaceDistortion=()=>Engine.Needs.GetCurrentDesiredDistortion();
        // fidelity: M1-042
        Engine.AfterSuccessDefaults = SendAppDefaults;
        Engine.ReadyDeliveredInternal += () =>
        {
            if (_connectionReadyForWake) Engine.PostGameMessage(TryAutomaticWake);
        };
        Engine.LoadHostBehaviorMap();
        Engine.ConfigureStartupLoaders(Animations);
        // fidelity: M4-009, M4-018, M4-019, M4-027
        // B-M3M4-36 operator decision: the engine always owns VisionComponent/BlockWorld with Robot.
        // Subscribe before any connection event; retain the existing NV calibration and worker start gates.
        if (!Engine.Options.OmitVisionForTest)
            _vision = new Vision.VisionSystem(this,Engine.Options.VisionCalibration,Engine.Options.VisionDetector,Engine.Options.VisionOkaoRecognizer);
        Engine.BindRobotLifetime += native => _vision?.BindNativeGroundOwner(native);
        Engine.NativeVisionConstructor = native => _vision is { } vision
            ? vision.InitializeNativeVision(native,null,true) : global::Cozmo.Robot.Vision.NativeVisionStageResult.Missing;
        Engine.NativeVisionAttemptCurrent = (native,epoch) => _vision?.NativeVisionAttemptCurrent(native,epoch) == true;
        Engine.NativeVisionOwnerCurrent = native => _vision?.NativeVisionOwnerCurrent(native) == true;
        Engine.NativeVisionComplete = (native,epoch) => _vision?.CompleteNativeVisionComponent(native,epoch) == true;
        Engine.NativeVisionFileTail = (native,path,epoch) => _vision?.StartupFileAlbum(native,path,epoch) == true;
        Engine.NativeVisionNvRestore = (native,epoch,album,enrollment) => _vision?.RestoreStockNv(native,epoch,album,enrollment) == true;
        if (Engine.Robot is { } groundOwner) _vision?.BindNativeGroundOwner(groundOwner);
        Engine.BindRobotLifetime += native => { BindNativeMood(native); BindNativeBehaviorManager(native); };
        Engine.InitializeRobotReactions = BindNativeReactionMap;
        if (Engine.Robot is { } existing)
        {
            BindNativeMood(existing);
            BindNativeBehaviorManager(existing);
            BindNativeReactionMap(existing);
        }

    }

    private readonly List<(EngineLogLevel Level, string? Channel, string Key, string Text)> _lightLoadingLogs = new();

    private readonly List<(EngineLogLevel Level, string? Channel, string Key, string Text)> _cubeLoadingLogs = new();

    internal Action<string>? BeforeAnimationFileStat { get; }

    // L0: constructor-loaded containers are retained; replay cube diagnostics before backpack diagnostics.
    internal void EmitLightLoadingLogs()
    {
        (EngineLogLevel Level, string? Channel, string Key, string Text)[] entries;
        lock (_lightLoadingLogs)
        {
            entries = _cubeLoadingLogs.Concat(_lightLoadingLogs).ToArray();
            _cubeLoadingLogs.Clear();
            _lightLoadingLogs.Clear();
        }
        foreach (var entry in entries)
            Engine.EmitSourceLog(entry.Level, entry.Channel, entry.Key, entry.Text);
    }

    // fidelity: M4-011
    /// <summary>
    /// Robot::SetPhysicalRobot(true) also calls BlockFilter::Init 0x0061A1EC (0x0051391E..0x00513954), reached only
    /// from HandleFirmwareVersion; it loads the persistent pool from the platform's resource path and asks for its
    /// five factory ids before any BlockPoolEnabledMessage. A simulated robot never takes that branch.
    /// </summary>
    // Host plumbing, not engine behaviour: an offline or test robot with no explicit path persists nothing ("" is BlockFilter's
    // no-path case, Save 0x0061B014), so tests and simulations never write the user's real block pool.
    private void LoadBlockPool() => Cubes.Connections.Init(Engine.Options.BlockPoolPath ?? (_offlineHost ? "" : DefaultBlockPoolPath));

    // fidelity: M1-042
    /// <summary>
    /// Policy M1-042: after a Success RobotConnectionResponse this stack does what the phone app would: it sends
    /// the stored volume (SetRobotVolume → SetAudioVolume {u16 vol × 65535}, CD27) and enables the block pool the
    /// way BlockPoolEnabledMessage {true, 0} does (CD28; <see cref="CubeConnections.EnableAutoBlockPool"/>). It runs
    /// as a game message, at the start of the tick after the response. The pool load is not here: the engine loads
    /// it from Robot::SetPhysicalRobot(true) (M4-011, <see cref="LoadBlockPool"/>).
    /// </summary>
    private void SendAppDefaults()
    {
        Engine.SendRobotVolume(Engine.Options.RobotVolume);
        Cubes.EnableAutoBlockPool(enabled: true, discoveryTimeSeconds: 0f);
        _connectionReadyForWake=true;
        TryAutomaticWake();
    }

    // M15-073 operator policy 2026-10-25: same readiness contract as ConnectAsync: Gate A delivered + Success.
    // Both entry points marshal here through the engine game-message queue; no live state crosses threads.
    private void TryAutomaticWake()
    {
        if (_automaticWakeSent || !_connectionReadyForWake || !Engine.IsReadyDelivered || Engine.Robot is null) return;
        _automaticWakeSent=true;
        NotifyCozmoWakeup();
    }

    /// <summary>
    /// A robot with no socket, driven by feeding datagrams to <see cref="ReliableTransport.ProcessIncoming"/>.
    /// Used by the replay tool and by tests, so the whole device layer can be exercised against captured
    /// traffic without a robot present. Outgoing messages land in the transport's offline frame list.
    ///
    /// Test seam, not a production path: the engine has no 60 ms thread here. Every arrival (and every game
    /// message) runs the engine tick on the calling thread until nothing is pending, so a fed datagram still goes
    /// through the per-tick drain (M1-024) but reaches the devices before the call that fed it returns. The link
    /// starts in the state after a completed handshake: the connection is Connecting on the transport's own
    /// loopback peer (it becomes Connected when a ConnectionResponse is fed, B23), Robot 1 exists with no
    /// RobotInitialConnection (so nothing is filtered, CB27), and it is time synced, ready to stream and has had
    /// its first full state (CD12, CD19, CD20, CD23). No handshake, post-connect or app-default message is sent.
    /// </summary>
    public static CozmoRobot CreateOffline(TransportOptions? options = null, INetClock? clock = null, CozmoEngineOptions? engineOptions = null)
    {
        var transport = ReliableTransport.CreateOffline(options, clock);
        Func<long>? nowNs = clock is null ? null : () => (long)(clock.NowMs * 1_000_000.0);
        var robot = CreateWithOfflineCache(options,transport,engineOptions??new CozmoEngineOptions(),null,nowNs);
        robot.Transport.OfflineConnect();
        robot.Engine.InitOfflineLink(transport.Peer!);
        robot.Engine.StartOffline(autoTick: true);
        robot.Engine.Das.WaitForPendingCallbacksForTest();
        return robot;
    }

    /// <summary>
    /// Test seam: a robot whose engine talks to <paramref name="port"/> and is ticked only by
    /// <see cref="CozmoEngine.Tick"/>. <see cref="Transport"/> is an unused offline transport.
    /// </summary>
    internal static CozmoRobot CreateForTest(IEngineTransport port, Func<long> engineClock, CozmoEngineOptions? engineOptions = null,
        Action<CozmoEngine>? engineCreated = null, Action<string>? beforeAnimationFileStat = null, bool startReady = true)
    {
        var robot = CreateWithOfflineCache(null,ReliableTransport.CreateOffline(),engineOptions??new CozmoEngineOptions(),port,engineClock,
            engineCreated, beforeAnimationFileStat);
        robot.Engine.StartOffline(autoTick: false,startReady:startReady);
        robot.Engine.Das.WaitForPendingCallbacksForTest();
        return robot;
    }

    // fidelity: M1-024, M1-019
    /// <summary>
    /// The engine without a connection: the transport is started (RCM::Init's StartClient, B12) and the 60 ms engine
    /// thread runs (B24). Connect with <see cref="ConnectToRobot"/> and watch <see cref="CozmoEngine.ConnectionResponse"/>.
    /// </summary>
    public static CozmoRobot Create(TransportOptions? options = null, CozmoEngineOptions? engineOptions = null)
    {
        var robot = new CozmoRobot(options, null, engineOptions);
        try
        {
            engineOptions?.BeforeStart?.Invoke(robot.Engine);
            robot.Engine.StartProduction();
            return robot;
        }
        catch { robot.Dispose(); throw; }
    }

    // fidelity: M1-001, M1-025
    /// <summary>
    /// The ConnectToRobot game message (B1, B2, CB1). With no <paramref name="address"/> the IP is the one Unity
    /// uses: 172.31.1.1, or 127.0.0.1 when <paramref name="isSimulated"/>. The remote port is 5552 when simulated,
    /// else 5551 (B3). Ignored while Robot 1 exists ("Robot already connected", CB36).
    /// </summary>
    public void ConnectToRobot(IPAddress? address = null, bool isSimulated = false)
        => Engine.ConnectToRobot(address ?? RobotAddress.DefaultFor(isSimulated), isSimulated);

    // fidelity: M1-001, M1-025, M1-015, M1-028
    /// <summary>
    /// Creates the engine (<see cref="Create"/>), sends ConnectToRobot and returns once the engine's
    /// RobotConnectionResponse arrives. There is no connect timer (CB1, CB31): the answer comes from the handshake,
    /// or, for a robot that never answers the transport connect, from its 5 s timeout as ConnectionRejected (B31,
    /// CB32). A response other than Success disposes the robot and throws <see cref="RobotConnectionException"/>;
    /// <paramref name="cancellationToken"/> lets a caller stop waiting (the robot is then disposed too).
    /// </summary>
    public static async Task<CozmoRobot> ConnectAsync(IPAddress? address = null, bool isSimulated = false,
                                                      TransportOptions? options = null,
                                                      CozmoEngineOptions? engineOptions = null,
                                                      CancellationToken cancellationToken = default)
    {
        address ??= RobotAddress.DefaultFor(isSimulated);
        var robot = Create(options, engineOptions);
        var response = new TaskCompletionSource<RobotConnectionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void on(RobotConnectionResponse r)=>response.TrySetResult(r);
        void delivered()=>ready.TrySetResult(true);
        void failed(EngineStartupFailure failure)
        {var error=new IOException(failure.Reason);ready.TrySetException(error);response.TrySetException(error);}
        robot.Engine.ConnectionResponse+=on;robot.Engine.ReadyDeliveredInternal+=delivered;robot.Engine.EngineStartupFailed+=failed;
        RobotConnectionResponse resp;
        try
        {
            using var reg=cancellationToken.Register(()=>{ready.TrySetCanceled(cancellationToken);response.TrySetCanceled(cancellationToken);});
            if(robot.Engine.IsReadyDelivered)ready.TrySetResult(true);
            else if(robot.Engine.StartupFailed)failed(new(robot.Engine.StartupFailureReason!));
            await ready.Task.ConfigureAwait(false); // M2-021: host app waits; direct ConnectToRobot itself retains no state gate.
            robot.ConnectToRobot(address,isSimulated);
            resp=await response.Task.ConfigureAwait(false);
        }
        catch {robot.Dispose();throw;}
        finally
        {robot.Engine.ConnectionResponse-=on;robot.Engine.ReadyDeliveredInternal-=delivered;robot.Engine.EngineStartupFailed-=failed;}
        if (resp.Result != RobotConnectionResult.Success)
        {
            robot.Dispose();
            throw new RobotConnectionException(resp);
        }
        return robot;
    }

    // fidelity: M1-026
    /// <summary>
    /// Sends a robot message the way the engine sends every one: MessageHandler::SendMessage (B28, CB29). The
    /// <paramref name="reliable"/> and <paramref name="flush"/> arguments are ignored as the engine ignores them:
    /// every message goes reliable with no flush hint (R42), at once (CD13). It returns false, silently, when there
    /// is no connection in state 2 or the handshake has not validated the robot (M1-030).
    /// </summary>
    public bool SendMessage(RobotMessage m, bool reliable = true, bool flush = false) => Engine.SendMessage(m);
    /// <summary>A handler send without the Robot::SendMessage warning (the path doler's segment sends; see CozmoEngine.SendToHandler).</summary>
    internal bool SendToHandler(RobotMessage m) => Engine.SendToHandler(m);

    /// <summary>Whether the engine's animation streamer is running (CD12): the animation loop streams only then.</summary>
    public bool AnimationStreamingOpen => Engine.AnimationStreamingOpen;

    /// <summary>Where the block pool is kept between sessions unless the engine options say otherwise.</summary>
    public static string DefaultBlockPoolPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cozmo-stack", "blockPool.txt");

    /// <summary>
    /// Starts the robot's animation controller. Face images and audio frames are animation keyframes: until
    /// this is sent the robot receives them and does nothing visible. It answers by streaming AnimationState.
    /// </summary>
    public void EnableAnimations() => SendMessage(new InitController(), flush: true);

    /// <summary>Stops whatever animation is playing and clears the robot's keyframe buffer (counted as C12 counts it).</summary>
    public void EndAnimation() => SendStreamDirect(new EndOfAnimation());

    // fidelity: M3-012, M3-014
    /// <summary>
    /// A stream message sent at once, not budget-gated, but counted in the stream counters (C11, C12). Like every stream
    /// message it goes reliable and not hot: this stack's one send path sends everything reliably (C14, M1-026).
    /// </summary>
    private void SendStreamDirect(RobotMessage m) => Animations.Scheduler.Stream.SendDirect(m, x => SendMessage(x));

    /// <summary>Waits until the robot confirms the animation controller is running.</summary>
    public async Task<bool> WaitForAnimationsAsync(TimeSpan? timeout = null)
    {
        var end = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));
        while (DateTime.UtcNow < end)
        {
            if (State.AnimationsEnabled) return true;
            await Task.Delay(25);
        }
        return false;
    }

    /// <summary>
    /// Waits until the robot is ready to be driven: telemetry flowing, the animation controller running and
    /// the head and lift calibration it performs on every connect finished. Returns false if any of that
    /// does not happen in time, with <paramref name="why"/> saying which.
    ///
    /// Motion commands refuse to run before this completes, so a program that drives the robot should await
    /// it once after connecting rather than sleeping and hoping.
    /// </summary>
    public async Task<bool> WaitUntilReadyAsync(TimeSpan? timeout = null)
    {
        var (ok, _) = await WaitUntilReadyAsync(timeout, describe: true);
        return ok;
    }

    /// <summary>As <see cref="WaitUntilReadyAsync(TimeSpan?)"/>, but also says what it was still waiting for.</summary>
    public async Task<(bool Ready, string Detail)> WaitUntilReadyAsync(TimeSpan? timeout, bool describe)
    {
        _ = describe;
        var end = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (DateTime.UtcNow < end)
        {
            bool telemetry = State.StateCount > 0;
            bool anim = State.AnimationsEnabled;
            bool calibrated = State.CalibrationComplete;
            if (telemetry && anim && calibrated) return (true, "telemetry, animation controller and motor calibration all ready");
            await Task.Delay(50);
        }
        var missing = new List<string>();
        if (State.StateCount == 0) missing.Add("no telemetry");
        if (!State.AnimationsEnabled) missing.Add("animation controller not running");
        if (!State.CalibrationSeen) missing.Add("motor calibration never reported");
        else if (State.CalibratingMotors)
            missing.Add($"motor calibration still running ({(State.HeadCalibrating ? "head" : "")}" +
                        $"{(State.HeadCalibrating && State.LiftCalibrating ? " and " : "")}" +
                        $"{(State.LiftCalibrating ? "lift" : "")})");
        else if (!State.CalibrationComplete)
            missing.Add($"waiting for calibration to complete (head {(State.HeadCalibrated ? "done" : "pending")}, " +
                        $"lift {(State.LiftCalibrated ? "done" : "pending")})");
        return (false, missing.Count == 0 ? "timed out" : string.Join("; ", missing));
    }

    /// <summary>Waits for the head and lift calibration the robot runs on connect, so motor commands are not fought.</summary>
    public async Task WaitForMotorCalibrationAsync(TimeSpan? timeout = null)
    {
        var end = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(8));
        while (DateTime.UtcNow < end)
        {
            if (State.CalibrationComplete) return;
            await Task.Delay(50);
        }
    }

    // fidelity: M3-044 (tool-only policy: no engine counterpart; production camera control is the game-message path)
    /// <summary>
    /// Starts the camera: this stack's call, not the engine's (the engine requests the stream at SyncTime, A16, and
    /// never sends EnableColorImages at connection, A24). The colour flag goes through
    /// <see cref="CameraSettings.EnableColorImages"/>.
    /// </summary>
    public void StartCamera(bool color = false, bool singleShot = false)
    {
        Camera.Restart();
        CameraSettings.EnableColorImages(color);
        SendMessage(new ImageRequest { Mode = singleShot ? ImageSendMode.SingleShot : ImageSendMode.Stream }, flush: true);
    }

    public void StopCamera() => SendMessage(new ImageRequest { Mode = ImageSendMode.Off }, flush: true);

    /// <summary>
    /// Waits for the next usable camera frame. Frames from the sensor's warm-up are torn and are skipped
    /// unless <paramref name="includeWarmUp"/> says otherwise, so this can take about half a second longer
    /// than the frame interval right after the camera starts.
    /// </summary>
    public async Task<CameraFrame> NextFrameAsync(TimeSpan? timeout = null, bool includeWarmUp = false)
    {
        var tcs = new TaskCompletionSource<CameraFrame>();
        void handler(CameraFrame f) { if (includeWarmUp || !f.IsWarmUp) tcs.TrySetResult(f); }
        Camera.FrameReceived += handler;
        try
        {
            var t = timeout ?? TimeSpan.FromSeconds(5);
            if (await Task.WhenAny(tcs.Task, Task.Delay(t)) != tcs.Task)
                throw new TimeoutException($"no usable camera frame within {t.TotalSeconds:F1}s");
            return await tcs.Task;
        }
        finally { Camera.FrameReceived -= handler; }
    }

    /// <summary>Sends a head angle without waiting for the acknowledgement. Prefer <see cref="Motion"/>.</summary>
    public void SetHeadAngle(float radians, byte actionId = 1)
        => SendMessage(new SetHeadAngle(radians, actionId: actionId), flush: true);

    /// <summary>Sets the backpack from raw light states. Prefer <see cref="Lights"/>.</summary>
    public void SetBackpackLights(LightState top, LightState middle, LightState bottom)
        => SendMessage(new BackpackLightsMiddle(top, middle, bottom), flush: true);

    /// <summary>Prefer <see cref="Lights"/>.</summary>
    public void SetHeadlight(bool on) => Lights.SetHeadlight(on);

    // fidelity: M4-018
    /// <summary>
    /// Robot.SetEnableFreeplayLightStates (unity/scripts/csharp/Robot.cs:1902-1907; game tag 0xBB EnableLightStates,
    /// C12.2). The engine receives enable = (msg.byte0 == 0); see
    /// <see cref="CubeLightComponent.SetEnableFreeplayLightStates"/>.
    /// </summary>
    public void SetEnableFreeplayLightStates(bool enable, int objectID = -1)
        => Lights.Cubes.SetEnableFreeplayLightStates(enable, objectID);

    /// <summary>
    /// Stops every motor immediately. Safe to call at any time, including before the robot is ready, and
    /// does not wait for confirmation; <see cref="CozmoMotion.StopAllAsync"/> is the checked version.
    /// </summary>
    // fidelity: M4-007, M4-015
    public void EmergencyStop()
    {
        // MovementComponent::StopAllMotors: the unlock preamble (0x9E for every track direct drive holds), then 0x3B (MA5).
        Motion.StopAllMotors();
        // NOTE: this extra zero wheel command is this stack's (the shutdown decision note in PROJECT_STATE), not the engine's.
        SendMessage(new DriveWheels(0f, 0f, 0f, 0f), flush: true);
    }

    // fidelity: M1-025
    /// <summary>
    /// Asks the engine to disconnect: DisconnectCurrent at the next tick (B33, CC29), then the usual disconnect
    /// handling (RobotDisconnected, the robot removed, CB33). There is no automatic reconnect (CC27).
    /// </summary>
    public void Disconnect() => Engine.DisconnectCurrent();

    /// <summary>
    /// Stops the motors, stops the engine, then disposes the transport. The stop commands are sent like every
    /// robot message (only while connected); the transport's dispose then makes its one DisconnectRequest send
    /// attempt and closes the socket without waiting for anything queued to drain (see
    /// <see cref="ReliableTransport.Dispose"/>).
    /// AbortAll precedes streamer destruction (M4-026, M5-022).
    /// </summary>
    public void Dispose()
    {
        // Same order as the former host-owned using scopes: vision joins/detaches before robot teardown.
        _vision?.Dispose();
        try
        {
        // fidelity: M5-022
        // M4-026 owns the complete AbortAll path, before the no-send M5 streamer destruction.
        try { Engine.StopTick(); } catch { }
        int pendingLoaderLogs;
        lock (_lightLoadingLogs)
        {
            pendingLoaderLogs = _cubeLoadingLogs.Count + _lightLoadingLogs.Count;
            _cubeLoadingLogs.Clear();
            _lightLoadingLogs.Clear();
        }
        if (pendingLoaderLogs != 0)
            Engine.EmitStackLog($"MISSING: M4-036 deferred light loader logs: disposed with {pendingLoaderLogs} captured loader logs still pending; the engine never loads lights outside LoadNonConfigData");
        // fidelity: M5-055 — engine context removes Robots before loader abort/join and hub.
        Engine.Dispose();
        try { Animations.Dispose(); } catch { } // host object also exists when no Robot was added.
        try { Engine.NvStorage?.Dispose(); } catch { }
        Transport.Dispose();
        }
        finally
        {
            string? owned=Interlocked.Exchange(ref _ownedOfflineAnimationCache,null);
            if(owned is not null&&Directory.Exists(owned))Directory.Delete(owned,true);
        }
    }

    /// <summary>The engine's idle face: two "skip 64 columns" commands, i.e. nothing lit.</summary>
    private static readonly byte[] BlankFace = { 0x3F, 0x3F };

    // fidelity: M1-024, M1-041, M4-020, M2-002
    /// <summary>
    /// The stack's devices as engine subscribers of one broadcast message (CC36), called from the engine's per-tick
    /// dispatch. A RobotState the Robot drops before time sync (CD23) does not reach them. A synced state whose origin
    /// the Robot rejects still does: what UpdateFullRobotState stores before the origin check (M4 correction C3: the
    /// RS6 head angle, the lift angle, SC2 cliff data, the IMU filter, the treads state, the status bits and SetOnCharger,
    /// MovementComponent::Update, SC10) is applied by the devices, and only the steps after the check (the pose, the
    /// history, the cliff threshold schedule) test <see cref="EngineRobot.OriginAccepted"/>.
    ///
    /// Each device is isolated (policy M1-034): anything throwing part way through would otherwise leave the rest of
    /// the devices without the message - a partial update of the robot's own state, which nothing downstream can
    /// detect. A fault is reported through <see cref="HandlerFaulted"/>.
    /// </summary>
    private void RouteToDevices(RobotMessage m, bool stateHandled)
        => RouteToDevicesOwned(Engine.Robot,m,stateHandled);
    private void RouteToDevicesOwned(EngineRobot? sourceOwner,RobotMessage m, bool stateHandled)
    {
        if(sourceOwner is not null && (sourceOwner.Lifetime.Destroying || !ReferenceEquals(Engine.Robot,sourceOwner)))return;
        if (m is RobotState && !stateHandled) return;
        // HandleMotorCalibration writes the calibrated flags after the source event and any carry detach.
        if (m is not MotorCalibration) Route(() => State.Handle(m));
        Route(() => Motion.Handle(m));
        sourceOwner?.C2ObserveTiltInbound(m);
        if (m is RobotState && sourceOwner is not null && _vision is not null && State.HeadCalibrated)
            Route(() => _vision.StoreLiveOuterMarkerCamera(sourceOwner, Motion.ObservationHeadAngleRad)); // 0x0051295A, before the pose-origin gate.
        Route(() => Camera.Handle(m));
        // fidelity: M3-021
        if (m is DefaultCameraParams dcp) Route(() => CameraSettings.Handle(dcp));
        Route(() => Sensors.Handle(m,sourceOwner));
        // AddConnectedActiveObject (0x00533BD6) precedes the broadcast (0x00533D2C).
        if (m is ObjectConnectionState cs)
        {
            // M2-001 Read<bool> normalizes the incoming wire byte. The handler itself
            // keeps its native byte unchanged (including explicit noncanonical inputs).
            Route(() => HandleActiveObjectConnectionState(cs.ObjectID, cs.FactoryID, cs.ObjectType, (byte)(cs.Connected ? 1 : 0)));
            return;
        }
        Route(() => Cubes.Handle(m));
        // CubeAccel owns its early native F5 subscription; it is not an Impl continuation.
    }

    // fidelity: M11-041, M11-085, M4-010
    internal void HandleActiveObjectConnectionState(uint activeId, uint factoryId, ObjectType type, byte connected)
    {
        // Retained host slot registry is separate from the native world-ID path.
        var hostReport = new ObjectConnectionState { ObjectID=activeId, FactoryID=factoryId, ObjectType=type, Connected=connected!=0 };
        if (activeId > CozmoCubes.MaxActiveObjectSlot) { Cubes.Handle(hostReport); return; } // source returns at 0x00533B58
        Engine.EmitSourceLog(EngineLogLevel.Event, null, "robot.accessory_connection", $"0x{factoryId:x},{CubeConnections.ObjectTypeName(type)}",
            new Dictionary<string, string> { ["$data"] = connected != 0 ? "connected" : "disconnected" });
        // This is the Robot-owned world, also used by VisionSystem. Its returned ID
        // is distinct from the incoming radio slot; -1 skips only the pool and E2G.
        var connectionOwner=Engine.Robot;
        int id = LocalizationWorld.HandleActiveObjectConnectionState(activeId, factoryId, type, connected != 0);
        if (id != -1) Cubes.Connections.OnConnectionState(activeId, factoryId, connected != 0, type);
        Engine.EmitSourceLog(EngineLogLevel.Info, "Unnamed", "Robot.HandleActiveObjectConnectionState.Recvd", $"FactoryID 0x{factoryId:x}, connected {connected}");
        // 0x006C05EE..0x006C0608 constructs and clears the Viz message. No send,
        // persistent state, log or callback; managed temporary storage is elided.
        var worldReport = id == -1 ? null : new ObjectConnectionStateMessage(unchecked((uint)id), factoryId, type, connected);
        if (worldReport is not null) Cubes.RecordWorldConnection(worldReport);
        Cubes.Handle(hostReport); // host view is ready before synchronous game recipients read it
        if (worldReport is not null) Cubes.BroadcastConnectionState(worldReport);
        if(connected!=0 && id!=-1 && Engine.Options.C2.MapReanchor && connectionOwner is {} owner &&
            ReferenceEquals(Engine.Robot,owner) && !owner.Lifetime.Destroying && CozmoCubes.IsLightCube(type))
        {
            using var mutation=LocalizationWorld.EnterPoseMutation();
            if(LocalizationWorld.GetLocatedObjectById(unchecked((uint)id)) is {} located && located.Type==type)
                Engine.RoomMap.ConfirmCubeFactory(owner,located,factoryId);
        }
    }

    // fidelity: M1-025, M1-015
    /// <summary>
    /// RemoveRobot's deletion of the Robot as this stack has it (CB33, CC26; CC27: the next ConnectToRobot starts from
    /// a fresh robot). Called on the engine thread from RemoveRobot. Whatever is playing ends first, as the deleted
    /// AnimationStreamer's animation does; then every device goes back to its as-constructed state, keeping its
    /// subscribers and the hooks this object installed; then the systems built on this robot are told
    /// (<see cref="RobotRemoved"/>). Each step is isolated like the message routing (policy M1-034).
    /// </summary>
    private void ResetDevices()
    {
        // fidelity: M3-022
        // A disconnect discards the NV queue and the in-flight read without invoking its callback.
        Route(() => Engine.NvStorage?.OnDisconnected());
        Route(() => Animations.Stop());
        Route(Animations.ResetToConstructed);
        Route(Face.ResetToConstructed);
        Route(State.ResetToConstructed);
        Route(Camera.ResetToConstructed);
        Route(CameraSettings.ResetToConstructed);
        Route(Display.ResetToConstructed);
        Route(Audio.ResetToConstructed);
        Route(Motion.ResetToConstructed);
        Route(Lights.ResetToConstructed);
        Route(Sensors.ResetToConstructed);
        Route(Cubes.ResetToConstructed);
        Route(CubeAccel.ResetToConstructed);
        if (RobotRemoved is { } removed)
            foreach (var d in removed.GetInvocationList()) Route((Action)d);
    }

    // fidelity: M4-010, M4-017, M4-018, M4-023
    /// <summary>
    /// The M4 components of Robot::Update, in the engine's order (CD2): BlockTapFilterComponent, then BlockFilter,
    /// CheckDisconnected and ConnectToRequested, then CubeLight::Update(true), then BodyLight. Robot::Update reaches them
    /// only after the first full state (CD12), so a state has always been stored by then; the offline test seam forces
    /// that flag, so they wait here for a stored state as well.
    /// </summary>
    // fidelity: M4-019
    /// <summary>
    /// The engine tick's charger-platform step (Robot::Update 0x00513CD8..0x00513E2A) for a robot with no world model (no <c>VisionSystem</c>, which sets the real step): it cannot run, so
    /// while the platform flag is set it reports MISSING once and the flag is never cleared by it.
    /// </summary>
    internal void ChargerPlatformStepWithoutWorld()
    {
        if (Sensors.OnChargerPlatform)
            Behavior.SteppedBehavior.ReportMissing("Robot::Update 0x00513CD8..0x00513E2A (the charger-platform step) needs the BlockWorld, and this robot has no VisionSystem: the step does not run and +0x34A is never cleared by it");
    }

    // fidelity: M4-023
    /// <summary>BlockTapFilterComponent::Update at its engine position, Robot::Update 0x00513EA0..0x00513EA4 (before AIComponent::Update 0x00513EA8).</summary>
    private void UpdateTapFilter()
    {
        if (Engine.Robot?.StoredState is null) return;
        Route(Cubes.Update);
    }

    private void UpdateComponents()
    {
        if (Engine.Robot?.StoredState is not { } stored) return;
        // fidelity: M4-010 — CheckDisconnectedObjects / ConnectToRequestedObjects, 0x00514230..0x00514236.
        Route(Cubes.Connections.Update);
        // fidelity: M11-075 — 0x0051423C, after ConnectToRequestedObjects, before light updates.
        Route(() => LogCallbackDeferral.RunGated(LocalizationWorld.FrameGate,
            () => LocalizationWorld.Maps.Update(stored.Timestamp, Engine.Timer.SecondsF)));
        Route(Lights.Cubes.Update);
        Route(() => Lights.Body.Update(stored, Engine.Log, (level, channel, key, text) => Engine.EmitSourceLog(level, channel, key, text)));
    }

    // fidelity: M1-041
    /// <summary>Raised on the engine thread by Robot::SyncTime's RobotStateHistory::Clear (CD18), for the VisionSystem's history.</summary>
    internal event Action? StateHistoryCleared;

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Raised on the engine thread after <see cref="ResetDevices"/> has reset the devices, so a system built on this
    /// robot (<see cref="Vision.VisionSystem"/>) can reset what it keeps for it too.
    /// </summary>
    internal event Action? RobotRemoved;

    private void Route(Action a)
    {
        try { a(); }
        catch (Exception e) { Fault(e); }
    }

    private void Fault(Exception e)
    {
        _isolatedFaultProbe?.Invoke(e);
        try { HandlerFaulted?.Invoke(e); }
        catch (Exception subscriberError) { _isolatedFaultProbe?.Invoke(subscriberError); }
    }

    private readonly Action<Exception>? _isolatedFaultProbe = IsolatedFaultProbe.Capture?.Invoke();

    /// <summary>
    /// Raised when a message consumer or a subscriber to <see cref="Message"/> threw. The rest of the
    /// routing carried on; this is how that is made visible rather than silent.
    /// </summary>
    public event Action<Exception>? HandlerFaulted;
}

// fidelity: M7-014 -- Robot+0x44; retained until the existing native +0x44 destruction recipient.
public sealed partial class EngineRobot
{
    internal Behavior.BehaviorManager? BehaviorManagerOwner;
}
