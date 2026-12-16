using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Cozmo.Protocol;
using Cozmo.Transport;

namespace Cozmo.Robot;

// =====================================================================================================
// The engine's app layer for M1: CozmoInstanceRunner (the 60 ms tick), MessageHandler,
// RobotConnectionManager / RobotConnectionData, RobotManager with RobotInitialConnection, and the parts of
// Robot that the connection opens (time sync, ready to stream, first full state, idle timeout).
// Every behaviour here cites a row of re-analysis/inventory/M1-transport.md or a COMPATIBILITY_POLICY record.
// =====================================================================================================

// fidelity: M1-028, M1-015
/// <summary>RobotConnectionResult, as the engine produces it (B29, CB15, CB32). NeedsPin, InvalidPin and PinMax exist in the game's enum but the engine never produces them (CB35); their values are not in the inventory.</summary>
public enum RobotConnectionResult : byte
{
    Success = 0,
    ConnectionFailure = 1,
    ConnectionRejected = 2,
    OutdatedFirmware = 3,
    OutdatedApp = 4,
}

// fidelity: M1-025
/// <summary>RobotDisconnectReason 0..11 (CC18, 0x00775BEC, table 0x01033970). Its only reader is a DAS event (CC20).</summary>
public enum RobotDisconnectReason : byte
{
    Unknown = 0, WifiTimeout = 1, SleepSettings = 2, SleepEraseCozmo = 3, SleepPlacedOnCharger = 4,
    SleepBackground = 5, ExitSDKMode = 6, OutdatedFirmware = 7, OutdatedApp = 8, DebugForceDisconnect = 9,
    DebugDataPersistenceReset = 10, AppTerminated = 11,
}

// fidelity: M1-028
/// <summary>The game message RobotConnectionResponse (CB19): {result u8, fwVersion u32, serial u32, bodyHWVersion i32, bodyColor i8}, 14 bytes.</summary>
public sealed record RobotConnectionResponse(RobotConnectionResult Result, uint FwVersion, uint SerialNumber, int BodyHWVersion, sbyte BodyColor);

// fidelity: M1-015
/// <summary>The game message RobotDisconnected{timeSinceLastMsg_sec 0.0} (CB33).</summary>
public sealed record RobotDisconnectedMessage(float TimeSinceLastMsgSec)
{
    /// <summary>Host observation captured before the connection manager resets its reason.</summary>
    public RobotDisconnectReason Reason { get; init; }
}

// fidelity: M1-027
/// <summary>The game message RobotErrorPassThrough{code} for a non-fatal robotError (CC16).</summary>
public sealed record RobotErrorPassThrough(uint Code);

/// <summary>Thrown by <see cref="CozmoRobot.ConnectAsync"/> when the engine's RobotConnectionResponse is not Success.</summary>
public sealed class RobotConnectionException : IOException
{
    public RobotConnectionResponse Response { get; }
    public RobotConnectionException(RobotConnectionResponse response)
        : base($"RobotConnectionResponse {response.Result} (fw {response.FwVersion})") => Response = response;
}

/// <summary>Where the engine finds its inputs, and the app defaults policy M1-042 sends.</summary>
public sealed class CozmoEngineOptions
{
    /// <summary>Explicit host extensions; defaults to original engine behavior.</summary>
    public CozmoC2Settings C2 { get; init; } = CozmoC2Settings.Baseline;

    // fidelity: M1-063
    /// <summary>Operator-approved firmware-2457 guard from the recorded corpus.
    /// 8117 observed bytes minus a 745-byte audio frame and 2-byte start = 7370.
    /// This is not recovered firmware capacity. Set 8192 for the engine's original budget.</summary>
    public int AnimationStreamBudgetBytes { get; init; } = 7370;

    /// <summary>Optional initial camera calibration; null keeps the connection-time NV calibration path.</summary>
    public Vision.CameraCalibration? VisionCalibration { get; init; }
    /// <summary>Optional marker detector for the robot-owned vision system.</summary>
    public Vision.MarkerDetector? VisionDetector { get; init; }
    /// <summary>Optional OKAO recognizer boundary; null uses the existing default.</summary>
    public Vision.IOkaoFaceRecognizer? VisionOkaoRecognizer { get; init; }
    // Explicit unit-test composition only. Every public production construction keeps its world model.
    internal bool OmitVisionForTest { get; set; }
    /// <summary>Host nurture directory; production defaults to FilesPath/nurture. Offline callers must supply it explicitly.</summary>
    public string? NeedsDeviceDirectory { get; init; }
    /// <summary>Operator-approved app refill input: load stored needs, force full and pause changes. False keeps native decay.</summary>
    // fidelity: M15-112
    public bool KeepNeedsFull { get; init; } = true;
    // fidelity: M3-061 — host replacement for app DataPlatformFilesPath/persistentDataPath; scope 0 appends /output.
    /// <summary>Where saved robot data lives. COZMO_STACK_FILES overrides the default (the test suite points it at a temp folder
    /// so emulated robots never write into the real room, map and needs files).</summary>
    public string FilesPath { get; init; } = Environment.GetEnvironmentVariable("COZMO_STACK_FILES") is { Length: > 0 } files ? files
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"cozmo-stack");
    // fidelity: M3-062 — host supplies DataPlatformResourcesPath (scope 1; app input GetResourcesFolder).
    // fidelity: M1-029
    /// <summary>
    /// DataPlatformResourcesPath: the extracted <c>cozmo_resources</c> directory (G5.34, G5.35). The firmware
    /// header is read from <see cref="FirmwareHeader.ResourceRelativePath"/> under it (G5.17). Null: the header
    /// is not loaded and the expected version and time stay 0/0 (G5.31).
    /// The caller supplies scope 1; live tools resolve it before startup, and loading fails if absent (M1-058/M1-034).
    /// </summary>
    public string? ResourcesPath { get; init; }
    /// <summary>Local Wwise bank directory containing Init.bnk and English(US)/Cozmo.bnk for direct robot speech.</summary>
    public string? SpeechSoundBankDirectory { get; init; }
    /// <summary>Local AudioAssets.zip containing the authored streamed robot sounds.</summary>
    public string? SpeechAudioArchivePath { get; init; }

    /// <summary>Where the block pool is kept (<see cref="CubeConnections.Init"/>); an empty path turns persistence off.</summary>
    // fidelity: M3-064 — host supplies DataPlatformExternalPath (scope 4).
    public string? BlockPoolPath { get; init; }

    /// <summary>Re-request a pooled cube after its disconnected robot slot expires. Enabled by default.</summary>
    public bool ReconnectPooledCubes { get; init; } = true;

    // fidelity: M3-054
    // fidelity: M3-056 — app DataCollectionEnabled input, host default off.
    public bool DataCollectionEnabled { get; init; }
    // fidelity: M3-058 — persisted device-ID host setting, created once as a UUID.
    public string? DasDeviceIdPath { get; init; }
    // fidelity: M15-053 — COMPATIBILITY_POLICY: explicit stable Java DAS.getDeviceID app input.
    // Null leaves Lab input MISSING; no UUID is invented for Lab.
    public string? DasDeviceId { get; init; }
    // fidelity: M15-052 — COMPATIBILITY_POLICY: app Locale input, supplied by host settings.
    // Native LanguageToString/CountryISO2ToString spellings, before lowercase/prefix; null is Missing.
    public string? LabLocaleLanguage { get; init; }
    public string? LabLocaleCountry { get; init; }
    /// <summary>Optional Unix-epoch system clock in microseconds for Needs persistence; null uses the host UTC clock.</summary>
    public Func<long>? NeedsSystemClockMicroseconds {get;init;}
    /// <summary>Persisted app notification determinant tuple; null means the profile history is unavailable.</summary>
    public NotificationDeterminants? NotificationHistory {get;init;}
    internal bool OmitNotificationHistoryForTests {get;init;} // M15-111: the unavailable branch, for tests only
    // fidelity: M1-054, M1-060 - COMPATIBILITY_POLICY: replaces the app engine-config JSON input.
    public byte[]? EngineConfigJson { get; init; }
    /// <summary>Host audio controller; M1 connects its six app inputs, M6 owns their execution.</summary>
    public Animation.Wwise.WwiseAudioInputDispatch? AudioInputDispatch { get; init; }
    /// <summary>Attach public API handlers after construction and before StartEngine or any startup publication.</summary>
    public Action<CozmoEngine>? BeforeStart { get; init; }
    // fidelity: M5-060 — replaces app DataPlatformCachePath/temporaryCachePath.
    public string AnimationCachePath { get; init; } = Path.Combine(Path.GetTempPath(), "cozmo-stack");
    public bool VerboseLogDisplay { get; init; } // off by default; presentation only

    // fidelity: M3-041
    /// <summary>
    /// The directory DataPlatform resolves as its string at +0xC, under which the IMU logger's scope-2 "imu_logs"
    /// directory is made (rows L5/L6). The engine takes it from the app; null: the user's local application data folder,
    /// under "cozmo-stack". Host policy.
    /// </summary>
    public string? DataPlatformPersistentPath { get; init; }

    // fidelity: M1-042
    /// <summary>The stored robot volume the app sends after a Success response (policy M1-042; default 1.0).</summary>
    public float RobotVolume { get; init; } = 1.0f;
}

// fidelity: M1-019, M1-026
/// <summary>
/// What the app layer uses of the transport (R38, R39, R40, B21, B28): Start (RCM::Init's tail StartClient, B12),
/// Connect and Disconnect by address, SendData (always reliable, flush 0, B28), the +0xA1 timed-out flag (B36) and
/// the receiver (R40).
/// </summary>
internal interface IEngineTransport
{
    void Start();
    void Connect(IPAddress ip, bool isSimulated);
    void Disconnect(IPEndPoint address);
    void SendData(byte[] clad);
    bool TimedOut { get; }
    event Action<ReceiverEvent>? Received;
}

// fidelity: M1-026
/// <summary>The production port: the stack's <see cref="ReliableTransport"/>.</summary>
internal sealed class ReliableTransportPort : IEngineTransport
{
    private readonly ReliableTransport _t;
    /// <summary>The engine's log, set once the engine exists.</summary>
    internal Action<string>? Log;
    public ReliableTransportPort(ReliableTransport t) => _t = t;
    private void _log(string line) => Log?.Invoke(line);
    public void Start() => _t.Start();
    public void Connect(IPAddress ip, bool isSimulated) => _t.Connect(ip, isSimulated);
    public void Disconnect(IPEndPoint address) { try { _t.Disconnect(address); } catch (ObjectDisposedException) { } }

    /// <summary>
    /// B28: RT->SendData(reliable = 1, addr, buf, size, flush = 0) (0x0062F5CA..0x0062F5D2). The original posts the
    /// send and a SendMessage that finds no connection only warns "unconnected destination" (R13 send side, E9).
    /// Host mapping: the stack's transport facade refuses with an exception once its link has ended, which is the
    /// same drop; it is logged as that warning and not thrown at the caller (CB29: no exception).
    /// </summary>
    public void SendData(byte[] clad)
    {
        try { _t.SendData(clad, reliable: true, flush: false); }
        catch (ObjectDisposedException) { _log("warning: unconnected destination: the transport is disposed"); }
        catch (InvalidOperationException) { _log("warning: unconnected destination: robot message dropped by the transport"); }
    }

    public bool TimedOut => _t.TimedOut;
    public event Action<ReceiverEvent>? Received { add => _t.Received += value; remove => _t.Received -= value; }
}

// fidelity: M1-024
/// <summary>BaseStationTimer (CD9): the engine clock, updated once per tick in state 3 (CD8, CC10).</summary>
public sealed class BaseStationTimer
{
    private long _ns;
    private double _seconds;
    /// <summary>Nanoseconds since the run started, as of this tick's start (CD2, CD9).</summary>
    public long Nanoseconds => Volatile.Read(ref _ns);
    public double Seconds => Volatile.Read(ref _seconds);
    public float SecondsF => (float)Seconds;
    public double DeltaSeconds { get; private set; }
    public long TickCount { get; private set; }
    /// <summary>GetCurrentTimeStamp = (u32)(seconds × 1000) (CD9).</summary>
    public uint TimeStampMs => (uint)(Seconds * 1000.0);

    internal void UpdateTime(long ns)
    {
        double s = ns / 1e9;
        DeltaSeconds = s - Seconds;
        Volatile.Write(ref _ns, ns);
        Volatile.Write(ref _seconds, s);
        TickCount++;
    }
}

// fidelity: M1-024, M1-013
/// <summary>
/// CozmoInstanceRunner::Run (B24, CD1..CD5): a fixed-rate 60 ms loop on the monotonic clock.
///  - CD1: runStart = now; the first tick runs at once; the first target is runStart + 60 ms.
///  - CD2: the tick is given the ns elapsed since runStart at its start; a nonzero result logs and stops the loop.
///  - CD3: after the tick rem = target − now; it sleeps rem_us only if rem_ns ≥ 1000; next target = old + 60 ms,
///    so overrun ticks run back to back until caught up.
///  - CD4: "overtime" is a log only (debug below −10 ms, warning below −200 ms).
///  - CD5: if rem ≤ −240 ms the target moves forward by floor(−rem / 60 ms) × 60 ms; it never runs extra ticks.
/// The catch-up adds to the regular +60 ms: the target += period at 0x0065B5EE, then += n × period at 0x0065B63C
/// (batch 3 verifier reading of CD3/CD5's ranges).
/// Host realisation (policy M1-013): the thread holds <see cref="HighResolutionTimer"/>; a sleep is 1 ms steps
/// while more than 1.5 ms remain and a spin for the rest, as the transport scheduler does.
/// </summary>
internal sealed class EngineTickRunner
{
    /// <summary>B24: 0x3938700 ns = 60 ms (0x0065B3D2/0x0065B3D8).</summary>
    public const long PeriodNs = 0x3938700;
    public const long OvertimeDebugNs = -10_000_000;     // CD4
    public const long OvertimeWarnNs = -200_000_000;     // CD4
    public const long CatchupNs = -240_000_000;          // CD5

    private readonly Func<long> _nowNs;
    private readonly Action<long> _sleepNs;
    private readonly Func<long, int> _tick;
    private readonly Action<string> _log;
    private readonly SourceLogSink? _sourceLog;
    private volatile bool _stop;
    private Thread? _thread;
    internal bool IsCurrentThread => ReferenceEquals(Thread.CurrentThread,_thread);

    public EngineTickRunner(Func<long> nowNs, Action<long> sleepNs, Func<long, int> tick, Action<string> log, SourceLogSink? sourceLog = null)
    {
        _nowNs = nowNs; _sleepNs = sleepNs; _tick = tick; _log = log; _sourceLog = sourceLog;
    }

    /// <summary>The loop itself; returns when stopped or when a tick returns nonzero.</summary>
    public void Run()
    {
        long runStart = _nowNs();                        // CD1 (0x0065B3B8)
        long target = runStart + PeriodNs;               // CD1 (0x0065B3E0..0x0065B3EA)
        while (!_stop)
        {
            long start = _nowNs();
            int r = _tick(start - runStart);             // CD2 (0x0065B3F4..0x0065B42C)
            if (r != 0) { _log($"error: engine update returned {r}; the run loop stops"); return; }   // CD2 (0x0065B704..0x0065B712)
            long rem = target - _nowNs();                // CD3 (0x0065B432..0x0065B45E)
            // 0x0065B478..0x0065B54E compares against -200001000/-10001000 ns,
            // negates the truncated microseconds, converts to f32 and multiplies by 0.001f.
            if (rem <= OvertimeWarnNs - 1000)
            {
                SourceLogDispatch.Write(_sourceLog, _log, EngineLogLevel.Warning, null, "CozmoAPI.CozmoInstanceRunner.overtime",
                    FormattableString.Invariant($"Update() (60ms max) is behind by {(float)(-(rem / 1000)) * 0.001f:F3}ms"));
            }
            else if (rem <= OvertimeDebugNs - 1000)
            {
                SourceLogDispatch.Write(_sourceLog, _log, EngineLogLevel.Debug, "Unnamed", "CozmoAPI.CozmoInstanceRunner.overtime",
                    FormattableString.Invariant($"Update() (60ms max) is behind by {(float)(-(rem / 1000)) * 0.001f:F3}ms"));
            }
            if (rem >= 1000) _sleepNs(rem / 1000 * 1000);                                           // CD3: rem_us (0x0065B576..0x0065B5D2)
            target += PeriodNs;                                                                       // CD3 (0x0065B5EE)
            if (rem <= CatchupNs) target += -rem / PeriodNs * PeriodNs;                               // CD5 (0x0065B63C)
        }
    }

    public void Start(string name)
    {
        _thread = new Thread(() => { using var _ = new HighResolutionTimer(); Run(); }) { IsBackground = true, Name = name };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        var t = _thread;
        if (t is not null && t != Thread.CurrentThread && t.IsAlive) t.Join(TimeSpan.FromSeconds(2));
    }

    /// <summary>The host's monotonic clock in nanoseconds, standing in for steady_clock::now().</summary>
    public static long HostNowNs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);

    // fidelity: M1-013
    /// <summary>The host sleep for rem_us (policy M1-013).</summary>
    public static void HostSleepNs(long ns)
    {
        long end = HostNowNs() + ns;
        while (true)
        {
            long left = end - HostNowNs();
            if (left <= 0) return;
            if (left > 1_500_000) Thread.Sleep(1); else Thread.SpinWait(200);
        }
    }
}

// fidelity: M1-024
/// <summary>
/// RobotConnectionData: state (+4: 0 none, 1 connecting, 2 connected), the robot address (+0x30) and the
/// arrived-message queue filled by the transport's receiver under a mutex (B20).
/// </summary>
internal sealed class RobotConnectionData
{
    /// <summary>B20: the arrived-message kinds. 1 (connect request) is never pushed: RCD::ReceiveData drops that marker.</summary>
    internal enum ArrivedKind : byte { Data = 0, ConnectRequest = 1, Connected = 2, Disconnected = 3 }
    internal readonly record struct Arrived(ArrivedKind Kind, IPEndPoint? Address, byte[]? Data, double QueuedAtMs);
    private readonly Func<double> _netTime;
    internal RobotConnectionData(Func<double> netTime)=>_netTime=netTime;

    private readonly object _mutex = new();
    private readonly Queue<Arrived> _queue = new();
    private volatile int _state;
    private volatile IPEndPoint? _address;

    public int State { get => _state; set => _state = value; }
    public IPEndPoint? Address { get => _address; set => _address = value; }

    /// <summary>Raised after an arrival has been queued (the offline test seam runs the engine tick from it).</summary>
    internal Action? Queued;

    // fidelity: M1-024, M1-025
    /// <summary>
    /// RCD::ReceiveData (B20): the OnConnectRequest marker is dropped (0x0062E4BE); PushArrivedMessage maps
    /// OnConnected → 2, OnDisconnected → 3, anything else to data with the bytes copied (0x0062E274..0x0062E2C2),
    /// under the mutex. No address is compared here (CB38).
    /// </summary>
    public void ReceiveData(ReceiverEvent e)
    {
        ArrivedKind kind;
        switch (e.Marker)
        {
            case ReceiverMarker.OnConnectRequest: return;
            case ReceiverMarker.OnConnected: kind = ArrivedKind.Connected; break;
            case ReceiverMarker.OnDisconnected: kind = ArrivedKind.Disconnected; break;
            default: kind = ArrivedKind.Data; break;
        }
        lock (_mutex)
        {
            double stamp=_netTime(); // native takes the timestamp after lock, before vector copy.
            byte[]? data = e.Data is null ? null : (byte[])e.Data.Clone();
            _queue.Enqueue(new Arrived(kind,e.Address,data,stamp));
        }
        Queued?.Invoke();
    }

    // fidelity: M1-025
    /// <summary>QueueConnectionDisconnect (CC29): one OnDisconnected marker onto the queue, on the engine thread.</summary>
    public void QueueConnectionDisconnect()
    {
        lock (_mutex) _queue.Enqueue(new Arrived(ArrivedKind.Disconnected, _address, null,_netTime()));
        Queued?.Invoke();
    }

    public bool TryPop(out Arrived a)
    {
        lock (_mutex)
        {
            if (_queue.Count == 0) { a = default; return false; }
            a = _queue.Dequeue();
            return true;
        }
    }

    public bool HasArrivals { get { lock (_mutex) return _queue.Count > 0; } }

    /// <summary>
    /// RobotConnectionData::Clear (CB4, CC23; 0x0062E4CC..0x0062E50A, batch 3 verifier reading): the state goes to 0,
    /// the address becomes the default TransportAddress() (0x0062E4E2..0x0062E4F2, here null: unset), and the queue
    /// is cleared under the mutex (CC30: "RCD::Clear drops later items"). So a DisconnectCurrent after a handled
    /// disconnect addresses an unset address and sends nothing.
    /// </summary>
    public void Clear()
    {
        lock (_mutex)
        {
            _queue.Clear();
            _address = null;
            _state = 0;
        }
    }
}

// fidelity: M1-024, M1-025, M1-026, M1-015
/// <summary>RobotConnectionManager: the connection lifecycle and the data deque (+0x20) MessageHandler pops.</summary>
internal sealed class RobotConnectionManager
{
    private readonly CozmoEngine _engine;
    private readonly IEngineTransport _t;
    private readonly Queue<byte[]> _data = new();       // RCM+0x20, touched only on the engine thread
    public RobotConnectionData Rcd { get; }
    internal RecentStatsAccumulator ReceiveQueueStats { get; }=new(100);

    /// <summary>The disconnect reason byte, RCM+0x38 (CC19). Its only reader is a DAS event (CC20).</summary>
    public RobotDisconnectReason Reason { get; set; }

    public RobotConnectionManager(CozmoEngine engine, IEngineTransport t) { _engine = engine; _t = t; Rcd=new(()=>engine.NetTimeStampMs()); }

    // fidelity: M1-025
    /// <summary>RCM::Connect (CB4, B21): RCD Clear; address to RCD+0x30; RT Disconnect(addr); RT Connect(addr); state 1. It does not reset the reason (CC19).</summary>
    public void Connect(IPAddress ip, bool isSimulated)
    {
        var addr = new IPEndPoint(ip, RobotAddress.RemotePort(isSimulated));   // CB3 / B3 (M1-001)
        Rcd.Clear();
        Rcd.Address = addr;
        _t.Disconnect(addr);
        _t.Connect(ip, isSimulated);
        Rcd.State = 1;
    }

    // fidelity: M1-026
    /// <summary>RCM::SendData (B28): only in state 2, else "NotValidState" and failure; then RT->SendData(reliable 1, flush 0).</summary>
    public bool SendData(byte[] clad)
    {
        if (Rcd.State != 2) { _engine.EmitSourceLog(EngineLogLevel.Warning, null, "RobotConnectionManager.SendData.NotValidState", ""); return false; }
        _t.SendData(clad);
        return true;
    }

    // fidelity: M1-025
    /// <summary>
    /// DisconnectCurrent (B33, CC29): RT Disconnect(RCD+0x30), which queues the type 3 then DeleteConnection, then
    /// QueueConnectionDisconnect pushes one OnDisconnected marker; no state check. The marker is handled at the next
    /// ProcessArrivedMessages (CC30). The queue-stats DAS event is telemetry (B37) and not reproduced.
    /// With the address unset (never connected, or cleared by RCD::Clear) the original's RT Disconnect finds no
    /// connection, warns "unconnected destination" and sends nothing (CA14); skipping the transport call here is
    /// wire-equivalent.
    /// </summary>
    public void DisconnectCurrent()
    {
        if (Rcd.Address is { } a) _t.Disconnect(a);
        Rcd.QueueConnectionDisconnect();
    }

    /// <summary>RCM::ClearData (CC15): drops what is left in RCM+0x20.</summary>
    public void ClearData() => _data.Clear();

    public bool PopData(out byte[] data)
    {
        if (_data.Count == 0) { data = Array.Empty<byte>(); return false; }
        data = _data.Dequeue();
        return true;
    }

    // fidelity: M1-024
    /// <summary>
    /// RCM::Update (B25): ProcessArrivedMessages drains the RCD queue FIFO: 0 → HandleDataMessage, 2 →
    /// HandleConnectionResponseMessage, 3 → HandleDisconnectMessage (tbb 0x0062F434).
    /// The sync-mode RT::Update (B15) is not reached in production (M1-020) and is not reproduced.
    /// It pops until the queue is empty (0x0062F4B4..0x0062F4BC, batch 3 verifier reading of B25's range), so an
    /// arrival queued during the drain is handled in the same drain.
    /// </summary>
    public void Update()
    {
        while (Rcd.TryPop(out var a))
        {
            // fidelity: M1-061 — sample every arrival kind at pop, ignoring only the zero timestamp.
            if(a.QueuedAtMs!=0)ReceiveQueueStats.Add(_engine.NetTimeStampMs()-a.QueuedAtMs);
            switch (a.Kind)
            {
                case RobotConnectionData.ArrivedKind.Data: HandleDataMessage(a); break;
                case RobotConnectionData.ArrivedKind.Connected: HandleConnectionResponseMessage(); break;
                case RobotConnectionData.ArrivedKind.Disconnected: HandleDisconnectMessage(); break;
            }
        }
    }

    // fidelity: M1-024
    /// <summary>
    /// HandleDataMessage (B26): state ≠ 2 → "Connection not yet valid, dropping message" (0x0062F728); source ≠
    /// RCD+0x30 → "Expected messages from %s ... Dropping" (0x0062F744); otherwise onto the RCM deque (0x0062F7DE).
    /// The compare is TransportAddress::operator==, which compares the IP and not the port (0x0062F744 → 0x00838E5C;
    /// 0x00838E9A..0x00838EA4, batch 3 verifier reading).
    /// </summary>
    private void HandleDataMessage(RobotConnectionData.Arrived a)
    {
        if (Rcd.State != 2) { _engine.EmitStackLog("warning: Connection not yet valid, dropping message"); return; }
        if (a.Address is null || Rcd.Address is not { } expected || !a.Address.Address.Equals(expected.Address))
        {
            _engine.EmitStackLog($"warning: Expected messages from {Rcd.Address}, got one from {a.Address}. Dropping");
            return;
        }
        _data.Enqueue(a.Data ?? Array.Empty<byte>());
    }

    // fidelity: M1-025
    /// <summary>HandleConnectionResponseMessage (B23, CB10): state 1 → 2 and reason 0; otherwise an error. No address compare, nothing sent.</summary>
    private void HandleConnectionResponseMessage()
    {
        if (Rcd.State == 1) { Rcd.State = 2; Reason = RobotDisconnectReason.Unknown; }
        else _engine.EmitStackLog("error: Got connection response at unexpected time");
    }

    // fidelity: M1-015
    /// <summary>
    /// HandleDisconnectMessage (CC23, B31, CB32): the message fields are ignored; the RCD state is captured first;
    /// the +0xA1 timed-out flag gives reason 1; a DAS event with the reason (logged here); reason = 0; RCD Clear;
    /// then, if a robot exists, RemoveRobot(id, state == 1). It runs even with state 0.
    /// </summary>
    private void HandleDisconnectMessage()
    {
        int state = Rcd.State;
        if (_t.TimedOut) Reason = RobotDisconnectReason.WifiTimeout;
        var reportedReason = Reason;
        _engine.EmitStackLog($"info: disconnect_reason {reportedReason}");
        Reason = RobotDisconnectReason.Unknown;
        Rcd.Clear();
        if (_engine.Robots.RobotExists(CozmoEngine.RobotId)) _engine.Robots.RemoveRobot(CozmoEngine.RobotId, wasConnecting: state == 1, reportedReason);
    }
}

// fidelity: M1-024, M1-026, M1-027, M1-030
/// <summary>MessageHandler: the per-tick dispatch of robot messages (CC32) and the send path (B28, CB29).</summary>
internal sealed class MessageHandler
{
    private readonly CozmoEngine _engine;
    private readonly RobotConnectionManager _rcm;
    private int _sendCalls;       // MH+0x3C
    internal uint ReceivedPacketCount { get; private set; } // MH+0x38
    internal void ResetReceivedPacketCount(){ReceivedPacketCount=0;Interlocked.Exchange(ref _sendCalls,0);} // 0x004ED508, tick start.

    /// <summary>MH+0x28: set once the handler is initialised; ProcessMessages and SendMessage do nothing without it.</summary>
    public bool Initialised { get; set; }
    internal bool IsDispatchingDataForTest { get; private set; }

    public MessageHandler(CozmoEngine engine, RobotConnectionManager rcm) { _engine = engine; _rcm = rcm; }

    public int SendCalls => Volatile.Read(ref _sendCalls);

    // fidelity: M1-024, M1-027, M1-030
    /// <summary>
    /// ProcessMessages (CC32, B25, B27): if MH+0x28 == 0 skip everything; else RCM::Update, then PopData FIFO with
    /// no cap. Per message: no robot → silent drop (CC31); size 0 → error; filtered → silent drop before unpack
    /// (CB28); unpack size mismatch → error and drop; robotError 0xD9: fatal → event, Broadcast, ClearData,
    /// DisconnectCurrent and the loop exits (CC15); non-fatal → event, RobotErrorPassThrough to the game, then
    /// Broadcast (CC16); otherwise Broadcast.
    /// </summary>
    // fidelity: M2-022
    public void ProcessMessages()
    {
        if (!Initialised) return;
        _rcm.Update();
        IsDispatchingDataForTest=true;
        try
        {
            while (_rcm.PopData(out var data))
            {
                // fidelity: M2-023 — 0x0069D8BC..0x0069D8D8, before GetFirstRobot.
                ReceivedPacketCount = unchecked(ReceivedPacketCount + 1);
                var robot = _engine.Robots.Get(CozmoEngine.RobotId);
                if (robot is null) continue;
                if (data.Length == 0) { _engine.EmitStackLog("error: MessageHandler.ProcessMessages: message of size 0"); continue; }
                if (_engine.Robots.ShouldFilterMessage(CozmoEngine.RobotId, data[0], robotToEngine: true)) continue;
                if (!TryUnpack(data, out var msg, out int consumed))
                {
                    // sErrorF 0x0069D9FC: r3=tag name, stack={tag, Unpack return, received size}.
                    _engine.EmitSourceLog(EngineLogLevel.Error, null, "RobotMessageHandler.MessageUnpack",
                        FormattableString.Invariant($"Message unpack error, tag {RobotToEngineTagName(data[0])} (0x{data[0]:x2}) expecting {consumed} but have {data.Length}"));
                    Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak(); // 0x0069DA22..0x0069DA2E, after the log.
                    continue;
                }
                if (msg is RobotErrorReport err)
                {
                    // fidelity: M1-027
                    // CC12/CC13: {u32 code, bool fatal}; fatal is decided by the byte only.
                    if (err.Field1)
                    {
                        _engine.EmitStackLog($"error: robot.error.fatal code {err.Field0}");
                        _engine.Broadcast(msg);
                        _rcm.ClearData();
                        _rcm.DisconnectCurrent();
                        return;
                    }
                    _engine.EmitStackLog($"warning: robot.error.nonfatal code {err.Field0}");
                    _engine.RaiseRobotErrorPassThrough(new RobotErrorPassThrough(err.Field0));
                    _engine.Broadcast(msg);
                    continue;
                }
                _engine.Broadcast(msg);
            }
        }
        finally{IsDispatchingDataForTest=false;}
    }

    // fidelity: M1-027, M2-010, M2-011
    /// <summary>
    /// The unpack and its size check (B27, CC35; M2 inventory D1..D12). <c>RobotToEngine::Unpack</c> reads the tag
    /// and switches on tag - 0xB0 through the TBH table at 0x007B1B10 (D4). A tag outside 0xB0..0xF5, and each
    /// of the 14 in-range tags with no codec (0xCC, 0xDF..0xEB), takes the default at 0x007B1BBE, which returns
    /// GetBytesRead = 1 (D5): the tag alone is consumed, so a 1-byte message is kept and a longer one is a size
    /// error. The other 56 tags are the generated codecs. The unpack always returns the bytes consumed and every
    /// field read's failure is otherwise ignored (D7, D8, D10, D12, as <see cref="CladReader"/> reads), and
    /// ProcessMessages keeps the message only when that count equals the length (D1): trailing bytes drop it,
    /// an over-counted u8 array is kept shorter, and a truncated fixed message is kept when later smaller reads
    /// happen to consume exactly what is left (D11).
    /// </summary>
    // fidelity: M1-027
    // RobotToEngineTagToString 0x007B748C..0x007B74A4, pointer table 0x01034740.
    private static readonly string[] RobotToEngineTagNames =
    {
        "trace", "printText", "mainCycleTimeError", "goalPose", "activeObjectMoved", "activeObjectStopped",
        "activeObjectTapped", "dataDump", "pickAndPlaceResult", "objectTappedFiltered", "rampTraverseStarted", "rampTraverseCompleted",
        "bridgeTraverseStarted", "bridgeTraverseCompleted", "timeProfStat", "imuDataChunk", "cliffEvent", "potentialCliff",
        "syncTimeAck", "robotPoked", "motorActionAck", "movingLiftPostDock", "pathFollowingEvent", "imuRawDataChunk",
        "defaultCameraParams", "robotAvailable", "animStarted", "animEnded", "INVALID", "nvOpResult",
        "objectPowerLevel", "crashReport", "activeObjectConnectionState", "motorCalibration", "factoryFirmwareVersion", "dockingStatus",
        "robotStopped", "animEvent", "factoryTestParam", "activeObjectUpAxisChanged", "motorAutoEnabled", "robotError",
        "liftLoad", "backpackButton", "imuTemperature", "fallingStarted", "fallingStopped", "INVALID",
        "INVALID", "INVALID", "INVALID", "INVALID", "INVALID", "INVALID",
        "INVALID", "INVALID", "INVALID", "INVALID", "INVALID", "INVALID",
        "wifiFlashID", "mfgId", "firmwareVersion", "otaAck", "state", "animState",
        "image", "activeObjectAvailable", "imageGyro", "objectAccel",
    };
    internal static string RobotToEngineTagName(byte tag) => tag is >= 0xB0 and <= 0xF5
        ? RobotToEngineTagNames[tag - 0xB0] : "INVALID";

    internal static bool TryUnpack(byte[] data, out RobotMessage msg) => TryUnpack(data, out msg, out _);

    private static bool TryUnpack(byte[] data, out RobotMessage msg, out int consumed)
    {
        consumed = 1;
        var id = (RobotMessageId)data[0];
        if (data[0] < 0xB0 || data[0] > 0xF5)
        {
            // CC35 / D5: outside the robot-to-engine union the unpack reads the tag alone.
            msg = new RawRobotMessage(id, data[1..], "tag outside the robot-to-engine range");
            return data.Length == 1;
        }
        if (GeneratedMessages.Parsers.TryGetValue(id, out var parse))
        {
            var r = new CladReader(data.AsMemory(1));
            msg = parse(r);
            consumed += r.Position;
            return r.Remaining == 0;
        }
        // D5: 0xCC and 0xDF..0xEB have no codec; the default case consumes the tag alone.
        msg = new RawRobotMessage(id, data[1..], "no codec for this tag");
        return data.Length == 1;
    }

    // Host-only successful-send observation. Covers scheduler and direct 0x9A
    // routes; no native result, counter or message is changed.
    internal event Action? EndOfAnimationSent;

    // fidelity: M1-026, M1-030
    /// <summary>
    /// MessageHandler::SendMessage (B28, CB29): its reliable and hot arguments are ignored; it always counts the
    /// call (+0x3C) and returns failure silently (no exception, no log) when uninitialised, when the connection is
    /// not in state 2, or when the message is filtered (CB26); otherwise it packs and calls RCM::SendData. There is
    /// no batching: the transport gets the message at once (CD13).
    /// </summary>
    public bool SendMessage(RobotMessage m)
    {
        Interlocked.Increment(ref _sendCalls);
        if (!Initialised || _rcm.Rcd.State != 2) return false;
        if (_engine.Robots.ShouldFilterMessage(CozmoEngine.RobotId, (byte)m.Id, robotToEngine: false)) return false;
        bool sent = _rcm.SendData(m.ToBytes());
        if (sent && m.Id == RobotMessageId.AnimEndOfAnimation && EndOfAnimationSent is {} handlers)
            foreach (Action handler in handlers.GetInvocationList()) _engine.DeliverIsolated(handler);
        return sent;
    }

    // fidelity: M1-031, M1-025
    /// <summary>MessageHandler::Disconnect = RCM::DisconnectCurrent (CC9).</summary>
    public void Disconnect() => _rcm.DisconnectCurrent();
}

// fidelity: M1-029
/// <summary>
/// FirmwareUpdater::LoadHeader and ParseFirmwareHeader (G5.16..G5.20, G5.31): read the whole file on a loader
/// thread, parse the JSON in the first 0x800 bytes up to the first NUL, and on success hand "version" and "time"
/// to the RobotManager. A missing file, a file shorter than 0x800 bytes or a parse failure leave the values as
/// they are (0/0).
/// The checked byte Reader and real-number converter live in FirmwareJson.cs/FirmwareJsonDouble.cs.
/// Escaping JsonCpp exceptions are isolated under M1-034 (manager 2026-10-09).
/// </summary>
public static class FirmwareHeader
{
    /// <summary>G5.17: "config/engine/" + "firmware" + "/cozmo.safe" under the Scope 1 resources path.</summary>
    public const string ResourceRelativePath = "config/engine/firmware/cozmo.safe";
    /// <summary>G5.19: the header is the first 0x800 bytes.</summary>
    public const int HeaderBytes = 0x800;

    /// <summary>The header path under a resources directory (G5.17, G5.32 scope 1).</summary>
    public static string PathUnder(string resourcesPath) => Path.Combine(resourcesPath, "config", "engine", "firmware", "cozmo.safe");

    /// <summary>
    /// G5.19/G5.20 on bytes already read: null when the data is shorter than 0x800 or does not parse; otherwise
    /// the optional "version" and "time" values. A <see cref="JsonLogicError"/> from a non-number value propagates
    /// (row 11n/11q); the loader isolates it under approved M1-034 (row 11o).
    /// </summary>
    public static (uint? Version, uint? Time)? Parse(byte[] file)
    {
        if (file.Length < HeaderBytes) return null;
        var head = file.AsSpan(0, HeaderBytes);
        int nul = head.IndexOf((byte)0);
        if (nul >= 0) head = head[..nul];
        if (!Json.TryParseFirst(head.ToArray(), out var root)) return null;
        using (root)
            return (Json.OptionalUInt(root.RootElement, "version"), Json.OptionalUInt(root.RootElement, "time"));
    }

    // fidelity: M1-029
    /// <summary>G5.18/G5.25: starts the loader thread; <paramref name="parsed"/> runs on it only when the header parsed.</summary>
    internal static Thread LoadAsync(string path, Action<uint?, uint?> parsed, Action<string> log)
    {
        var t = new Thread(() =>
        {
            byte[] file;
            try { file = File.ReadAllBytes(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log($"error: FirmwareUpdater.LoadFirmwareFile: {path}: {e.Message}");
                return;
            }
            (uint? Version, uint? Time)? h;
            try { h = Parse(file); }
            catch (JsonLogicError e)
            {
                // 0x0052EA54..0x0052EA92 uses Json::asUInt; escaping JsonCpp throws are
                // isolated under M1-034 (manager 2026-10-09), retaining any prior header.
                log($"error: FirmwareUpdater.LoadHeaderData: {path}: {e.Message} (M1-034/M1-029: skipped malformed firmware header)");
                return;
            }
            if (h is null) { log($"error: FirmwareUpdater.LoadHeaderData: {path}: no header (size {file.Length} or unparsable)"); return; }
            parsed(h.Value.Version, h.Value.Time);
        }) { IsBackground = true, Name = "cozmo-firmware-header" };
        t.Start();
        return t;
    }
}

// fidelity: M1-029
/// <summary>
/// The engine's <c>Json::LogicError</c> (rows 11m, 11n, 11p). Escaping throws use the approved M1-034
/// host containment in Isolated/LoadAsync, not a recovered engine result.
/// </summary>
internal sealed class JsonLogicError : Exception
{
    public JsonLogicError(string message) : base(message) { }
}

// fidelity: M1-031
/// <summary>
/// RobotIdleTimeoutComponent (CC1..CC9, B34), built with the Robot. Two deadlines in float seconds, both −1.0f:
/// faceOff (+0x10) and disconnect (+0x14). It is updated first in Robot::Update (CC6), on the engine clock (CC10).
/// </summary>
internal sealed class IdleTimeoutComponent
{
    private readonly EngineRobot _robot;
    public float FaceOffDeadline { get; private set; } = -1.0f;
    public float DisconnectDeadline { get; private set; } = -1.0f;

    public IdleTimeoutComponent(EngineRobot robot) => _robot = robot;

    // C2-only host policy. Keep independent ownership of the native +0x10
    // and +0x14 deadlines so unrelated or explicit sleep requests stay native.
    internal const double ChargerAwakeWindowSeconds=120;
    private double? _lastMcpCall,_lastAccounted;
    private bool _previousContacts,_faceChargerAutomatic,_disconnectChargerAutomatic,_reportedHolding;
    private double _faceExact,_disconnectExact;
    private bool C2Enabled=>_robot.Engine.Options.C2.ChargerAwake;
    private bool Contacts=>_robot.StoredState?.Has(RobotStatusFlag.IsOnCharger)==true;
    private bool Active(double now)=>C2Enabled&&Contacts&&_lastMcpCall is double call&&now<call+ChargerAwakeWindowSeconds;
    private void AccountHold(double now)
    {
        if(!C2Enabled)return;
        // Integrate only the overlap of the previous contact interval and
        // the last call's lease; no retroactive pause across an expired lease.
        if(_lastAccounted is double last&&_previousContacts&&_lastMcpCall is double call)
        {
            double held=Math.Max(0,Math.Min(now,call+ChargerAwakeWindowSeconds)-Math.Max(last,call));
            if(_faceChargerAutomatic&&FaceOffDeadline>0){_faceExact+=held;FaceOffDeadline=(float)_faceExact;}
            if(_disconnectChargerAutomatic&&DisconnectDeadline>0){_disconnectExact+=held;DisconnectDeadline=(float)_disconnectExact;}
        }
        _lastAccounted=now;_previousContacts=Contacts;
    }
    private void ReportHold(double now)
    {
        bool holding=Active(now)&&((_faceChargerAutomatic&&FaceOffDeadline>0)||(_disconnectChargerAutomatic&&DisconnectDeadline>0));
        if(holding==_reportedHolding)return;
        _reportedHolding=holding;
        _robot.Engine.EmitStackLog(CozmoC2Settings.ChargerAwakeName+(holding?": automatic charger idle countdown held (recent MCP call)":": automatic charger idle countdown resumed"));
    }
    internal void NoteMcpCall()
    {
        if(!C2Enabled||_robot.Lifetime.Destroying||!ReferenceEquals(_robot.Engine.Robot,_robot))return;
        double now=_robot.Engine.Timer.Seconds;AccountHold(now);_lastMcpCall=now;ReportHold(now);
    }


    /// <summary>
    /// StartIdleTimeout {f32 faceOffTime_s, f32 disconnectTime_s} (CC2, CC3): now = BaseStationTimer seconds;
    /// faceOff is taken only if the first full state has been handled (+0x34E) and it is ≥ 0; disconnect if ≥ 0;
    /// each candidate now + t is stored if its deadline is −1, else only if it is earlier. 0 is accepted.
    /// </summary>
    public void Start(float faceOffTimeS, float disconnectTimeS,bool chargerAutomatic=false)
    {
        double preciseNow=_robot.Engine.Timer.Seconds;
        AccountHold(preciseNow);
        float now = (float)preciseNow;
        if (_robot.FirstFullStateHandled && faceOffTimeS >= 0)
        {
            float c = now + faceOffTimeS;
            if (FaceOffDeadline == -1.0f || c < FaceOffDeadline)
            {FaceOffDeadline=c;_faceChargerAutomatic=C2Enabled&&chargerAutomatic;_faceExact=c;}
            // A separate non-charger request (including explicit voice sleep)
            // takes precedence over a host pause even if native min keeps the
            // already-earlier deadline.
            if(!chargerAutomatic)_faceChargerAutomatic=false;
        }
        if (disconnectTimeS >= 0)
        {
            float c = now + disconnectTimeS;
            if (DisconnectDeadline == -1.0f || c < DisconnectDeadline)
            {DisconnectDeadline=c;_disconnectChargerAutomatic=C2Enabled&&chargerAutomatic;_disconnectExact=c;}
            if(!chargerAutomatic)_disconnectChargerAutomatic=false;
        }
        if(C2Enabled)ReportHold(preciseNow);
    }

    /// <summary>CancelIdleTimeout (CC5): both deadlines −1.0f.</summary>
    public void Cancel()
    {
        FaceOffDeadline=-1.0f;DisconnectDeadline=-1.0f;
        _faceChargerAutomatic=_disconnectChargerAutomatic=false;
        if(C2Enabled)ReportHold(_robot.Engine.Timer.Seconds);
    }

    /// <summary>
    /// CC6/CC7: sleep first: if 0 &lt; faceOff ≤ now, it becomes 0.0 and the go-to-sleep sequence is queued; then if
    /// 0 &lt; disconnect ≤ now, it becomes 0.0 and MessageHandler::Disconnect is called (no reason is written, CC9).
    /// A 0.0 deadline does nothing and blocks re-arming until a Cancel.
    /// </summary>
    public void Update()
    {
        double preciseNow=_robot.Engine.Timer.Seconds;
        AccountHold(preciseNow);ReportHold(preciseNow);
        bool held=Active(preciseNow);float now=(float)preciseNow;
        if (FaceOffDeadline > 0 && FaceOffDeadline <= now && !(_faceChargerAutomatic&&held))
        {
            FaceOffDeadline = 0.0f;
            _robot.Engine.QueueGoToSleep(_robot);
        }
        if (DisconnectDeadline > 0 && DisconnectDeadline <= now && !(_disconnectChargerAutomatic&&held))
        {
            DisconnectDeadline = 0.0f;
            _robot.Engine.Handler.Disconnect();
        }
    }
}

// fidelity: M1-041, M1-031
/// <summary>
/// The parts of the engine's Robot that the connection opens (M1-041): time sync (+0x29), ready to stream
/// (+0x2A), the first full state (+0x34E), the SyncTime sent time (+0x520), the idle component (+0x51C), and
/// TracePrinter's crash-report requests.
/// </summary>
public sealed partial class EngineRobot
{
    internal CozmoEngine Engine { get; }
    internal IdleTimeoutComponent Idle { get; }
    private int? _crashReportIndex;
    private volatile bool _timeSynced, _readyToStream, _firstFullState, _streamGate;

    internal EngineRobot(CozmoEngine engine, bool queueConnectionReads = false,uint robotId=CozmoEngine.RobotId)
    {
        Engine = engine;
        engine.NvStorage?.EnsureBackup(); // M15-038: the new Robot's NV owner precedes Messaging's first C9 subscription.
        NativeRobotId=robotId;
        Idle = new IdleTimeoutComponent(this);
        _actionList = new ActionList(engine.Log, (level, channel, key, text) => engine.EmitSourceLog(level, channel, key, text),NativeRobotId,()=>engine.Timer.SecondsF,engine.EnterSynchronousOwner);
        // D2: initially off until host lifetime binding wires GameSend to the E2G signal (M5-063).
        // The public completed-action payload/union boundary remains owned by M7-020.
        _actionList.Watcher.HasExternalInterface = false;
        InitDockingCarryingOwners();
        // Manager factory is reached inside InitLifetime; its recipient fields must already exist.
        InitTallStackRecipientStorage();
        InitLifetime();
        InitNurtureOwners();
        Engine.ConstructorMapCreated?.Invoke(); // M13-032 new MapComponent owner, before first Delocalize
        InitDelocalizationRecipients();
        ConstructorDelocalize();
        // 0x00510396 loads the already read reaction map after constructor Delocalize (0x00510324).
        Engine.InitializeRobotReactions?.Invoke(this);
        InitDelocalizationStrategyRecipients();
        if (queueConnectionReads) QueueConnectionReads();
        else
        {
            var vision=InvokeNativeVisionConstructor();
            if(vision.Available && vision.Result==0) Engine.NativeVisionComplete?.Invoke(this,vision.Epoch);
        }
    }

    // fidelity: M3-033, M3-034
    /// <summary>
    /// Robot::Robot queues the connection-time NV reads (nv-pass3-connection-queue.md Q2 2c..2g): #1
    /// ProgressionUnlock 0x182000 (0x64BEFA), #2 Inventory 0x195000 (0x63CA52), #3/#4 FaceAlbum/Enrollment
    /// 0x184000/0x183000 (0x6512F0/0x651330, VisionComponent::Init -> VisionSystem::Init ->
    /// LoadFaceAlbumFromRobot), then the configured RobotDataBackupManager reads in ascending order (#5..#12 with the shipped config)
    /// (0x51AD0A; backup_config.json "tagsToBackup": 0x180000, 0x181000, 0x182000, 0x183000, 0x184000,
    /// 0x194000, 0x195000, 0x196000). The reads sit in the FIFO before the handshake and go out one per
    /// Robot::Update after Gate A. Only the constructor path (<see cref="RobotManager.AddRobot"/> with a RIC)
    /// queues them; the offline test seam does not.
    /// M3-034: #3's empty callback fills the album bytes (the engine's VC+0x2F4); #4's terminal success raises
    /// <see cref="CozmoEngine.ConnectionFaceAlbumLoaded"/> with the album and the enrollment, and the result is
    /// kept for a VisionSystem built after ConnectAsync returns (the read completes after Gate A, which is after
    /// the connection response). ProgressionUnlock and Inventory use the actual bounded read owners (M15-034/M15-035); their command/default-producer gaps remain explicit.
    /// The backup sink is the counted RobotDataBackupManager path (M15-033).
    /// M11-059: the FaceAlbum/Enrollment pair is queued in the engine only past the branch at 0x00650E3C (VisionSystem::Init's
    /// outcome, then the album load-or-erase branch 0x00650FB4..0x0065108A), so it is gated on
    /// the original owner's known Init result and the source album selector. Unknown input holds this ordered tail;
    /// the optional <see cref="CozmoEngine.FaceAlbumReadsGate"/> remains a test extension only.
    /// </summary>
    private Vision.NativeVisionStageResult InvokeNativeVisionConstructor()
    {
        // CozmoRobot binds this before any physical Robot is created. A missing
        // recipient is possible only in detached/world-less host composition.
        if (Engine.NativeVisionConstructor is { } init) return init(this);
        Behavior.SteppedBehavior.ReportMissing("M11-059 original VisionComponent Init recipient unavailable");
        return Vision.NativeVisionStageResult.Missing;
    }

    private volatile bool _visionNvTailUnavailable;
    internal bool VisionNvTailUnavailable { get => _visionNvTailUnavailable; private set => _visionNvTailUnavailable=value; }
    private void QueueConnectionReads()
    {
        var nv = Engine.NvStorage;
        if (nv is not null) { Progression!.Init(); Inventory!.Init(); }
        var outcome = InvokeNativeVisionConstructor();
        bool CurrentVision() => !Lifetime.Destroying && Engine.NativeVisionAttemptCurrent?.Invoke(this,outcome.Epoch)==true;
        bool LiveVisionOwner() => !Lifetime.Destroying && Engine.NativeVisionOwnerCurrent?.Invoke(this)==true;
        void HoldPartialTail()
        {
            // Host ownership guard for a reentrant replacement of the Init epoch.
            // The native 0x00650FB4 continuation uses the same constructing component.
            if(!LiveVisionOwner())return;
            VisionNvTailUnavailable=true;
            Behavior.SteppedBehavior.ReportMissing("M11-059 superseded Vision Init left the ordered NV tail incomplete");
        }
        if (nv is null || Lifetime.Destroying) return;
        if (!outcome.Available)
        {
            VisionNvTailUnavailable = true;
            Behavior.SteppedBehavior.ReportMissing("M11-059 original Vision Init outcome unavailable; album and backup NV continuation deferred");
            return;
        }
        if (outcome.Result != 0) goto backupReads;
        if (!CurrentVision()) { HoldPartialTail(); return; }
        var root = Engine.VisionConfiguration;
        byte[] albumSelector;
        try
        {
            // GetValueOptional<string> 0x00650FD6, 0x004F9528..0x004F956E:
            // null/missing leaves the empty string, other values use asString (0x008400D8).
            if (root.Kind is not (FirmwareJsonKind.Null or FirmwareJsonKind.Object))
                throw new JsonLogicError("FaceAlbum lookup requires objectValue");
            var album = root.Members.GetValueOrDefault(Convert.ToHexString("FaceAlbum"u8));
            albumSelector = album is null ? Array.Empty<byte>() : Json.AsStringBytes(album);
        }
        catch (JsonLogicError)
        {
            VisionNvTailUnavailable = true;
            Behavior.SteppedBehavior.ReportMissing("M1-034/M11-059 invalid FaceAlbum selector reaches JsonCpp terminating access (0x00650FD6); ordered NV tail skipped");
            return;
        }
        if (albumSelector.Length != 0 && !albumSelector.AsSpan().SequenceEqual("robot"u8))
        {
            if(Engine.NativeVisionFileTail is null)
            {
                VisionNvTailUnavailable=true;
                Behavior.SteppedBehavior.ReportMissing("M11-059 file FaceAlbum selector or recipient unavailable");
                return;
            }
            string directory;
            try { directory=new System.Text.UTF8Encoding(false,true).GetString(albumSelector); }
            catch(System.Text.DecoderFallbackException)
            {
                VisionNvTailUnavailable=true;
                Behavior.SteppedBehavior.ReportMissing("M11-059 file FaceAlbum path cannot be represented by the host");
                return;
            }
            if(directory.Contains('\0'))
            {
                VisionNvTailUnavailable=true;
                Behavior.SteppedBehavior.ReportMissing("M11-059 file FaceAlbum path contains an unsupported NUL byte");
                return;
            }
            if(!Engine.NativeVisionFileTail(this,directory,outcome.Epoch) || !CurrentVision())
            { HoldPartialTail();return; }
            if(Engine.NativeVisionComplete?.Invoke(this,outcome.Epoch)!=true)
            { HoldPartialTail();return; }
            goto backupReads;
        }
        // 0x650FD6..65108A: absent, empty, or "robot" selects the NV pair.
        if (Engine.FaceAlbumReadsGate is { } faceGate)
        {
            bool enabled=faceGate();
            if (!CurrentVision()) { HoldPartialTail(); return; }
            if (!enabled)
            {
                if (Engine.NativeVisionComplete?.Invoke(this,outcome.Epoch)!=true) { HoldPartialTail(); return; }
                goto backupReads;
            }
        }
        if (!CurrentVision()) { HoldPartialTail(); return; }
        var albumData=new List<byte>();
        _faceAlbum=albumData;
        // #3 FaceAlbum 0x184000: the empty callback fills VC+0x2F4 (the album bytes).
        nv.Read(0x184000, _ => { }, albumData);
        if (!CurrentVision()) { HoldPartialTail(); return; }
        // #4 FaceEnrollment 0x183000: on terminal success the engine's callback consumes VC+0x2F4 and
        // installs both (0x65A860). Raised at completion, so a VisionSystem built after the response still
        // adopts it; with none subscribed the result is kept and the read still drains.
        // M3-034: the callback (0x65A85E..0x65A9DE) logs ReadFaceEnrollDataNotFound when the result is -1
        // (0x0065A8F0, channeled info, no fields) and ReadFaceEnrollDataFail for any other non-zero result
        // (0x0065A916, warning, "NVResult = %s").
        nv.Read(0x183000, r =>
        {
          try
          {
            if (!CurrentVision()) return;
            if (r.Result == -1)
                Engine.EmitSourceLog(EngineLogLevel.Info, null, "VisionComponent.LoadFaceAlbumFromRobot.ReadFaceEnrollDataNotFound", "");
            else if (r.Result != 0)
                Engine.EmitSourceLog(EngineLogLevel.Warning, null, "VisionComponent.LoadFaceAlbumFromRobot.ReadFaceEnrollDataFail", $"NVResult = {NvStorageComponent.NvResultName(r.Result)}");
            if (r.Result != 0 || !CurrentVision()) return;
            byte[] album=albumData.ToArray();
            Engine.NativeVisionNvRestore?.Invoke(this,outcome.Epoch,album,r.Data);
            if(CurrentVision())Engine.RaiseConnectionFaceAlbumLoaded(album,r.Data);
          }
          finally { albumData.Clear(); }
        });
        if (!CurrentVision()) { if(LiveVisionOwner())goto backupReads; return; }
        Engine.EmitSourceLog(EngineLogLevel.Info,"Unnamed","VisionComponent.LoadFaceAlbumToRobot.Initiated","Initiated load of album and enroll data from NVStorage");
        if (!CurrentVision() || Engine.NativeVisionComplete?.Invoke(this,outcome.Epoch)!=true)
        { if(LiveVisionOwner())goto backupReads; return; }
    backupReads:
        if (Lifetime.Destroying) return;
        Engine.Backup?.ReadAll(); // M15-033: configured ascending set and counted native backup sink.
    }

    /// <summary>The album bytes from #3 (the engine's VC+0x2F4); cleared when #3 is armed, filled on completion.</summary>
    private List<byte> _faceAlbum = new();

    // fidelity: M3-034
    /// <summary>
    /// M3-034: the Robot's VisionComponent (and its VC+0x2F4 album bytes) is destroyed with the Robot
    /// (0x0051116C, ~VisionComponent 0x0065258E). The removal path calls this before the EngineRobot is dropped,
    /// so nothing of the old album survives it.
    /// </summary>
    internal void ClearFaceAlbum() => _faceAlbum.Clear();

    // fidelity: M3-033
    /// <summary>Backup tags are read from the manager's resource-scope backup_config.json.</summary>

    /// <summary>Robot+0x29: set by SyncTimeAck (CD19), cleared by Robot::SyncTime (CB23).</summary>
    public bool TimeSynced { get => _timeSynced; internal set => _timeSynced = value; }
    /// <summary>Robot+0x2A: ready to stream animations, set by the NV on-idle callback (CB22, CD20).</summary>
    public bool ReadyToStream { get => _readyToStream; internal set => _readyToStream = value; }
    /// <summary>Robot+0x34E: the first full robot state after time sync has been handled (CC4, CD23).</summary>
    public bool FirstFullStateHandled { get => _firstFullState; internal set => _firstFullState = value; }
    // fidelity: M1-041
    /// <summary>
    /// Robot+0x520: when the SyncTime was sent, engine seconds; 0 when none is outstanding (CD18, CD19). The
    /// engine stores it and compares the 5 s deadline in f32 (0x00513C02..0x00513C14: <c>vldr s0,[r6]</c>,
    /// <c>vadd.f32 s0,s0,#5.0</c>, <c>vcmpe.f32 s16,s0</c>), so it is a float.
    /// </summary>
    public float SyncTimeSentAt { get; internal set; }
    /// <summary>
    /// Whether the last Robot::Update ran AnimationStreamer::Update: past the first-full-state return, time synced
    /// and ready to stream (CD12). The stack's animation loop streams only while this is set.
    /// </summary>
    public bool AnimationStreamingOpen { get => _streamGate; internal set => _streamGate = value; }

    /// <summary>
    /// Robot+0x250: the ActionList (20261004-actionlist-extraction.md A/T/Q/C, B-ACTIONS batch 1). Robot::Update
    /// ticks it at 0x005140BC, after the AIComponent step and before the animation streamer.
    /// </summary>
    internal ActionList ActionList => _actionList ?? throw new ObjectDisposedException(nameof(EngineRobot));

    // fidelity: M3-012
    private volatile int _animBytesPlayed, _audioFramesPlayed;
    private volatile bool _animationStateHandled;
    /// <summary>Robot+0x238: numAnimBytesPlayed, written only by the AnimationState handler (C10); 0 from the constructor (C13).</summary>
    public int NumAnimBytesPlayed => _animBytesPlayed;
    /// <summary>Robot+0x240: numAudioFramesPlayed, written only by the AnimationState handler (C10); 0 from the constructor (C13).</summary>
    public int NumAudioFramesPlayed => _audioFramesPlayed;
    /// <summary>Robot+0x348: enabledAnimTracks from the last AnimationState (C10).</summary>
    public byte EnabledAnimTracks { get; private set; }
    /// <summary>Robot+0x248: the tag from the last AnimationState (C10).</summary>
    public byte AnimationStateTag { get; private set; }
    /// <summary>Whether an AnimationState has been handled. Not an engine field: the offline seam's switch (RobotAnimationSink).</summary>
    internal bool AnimationStateHandled => _animationStateHandled;

    // fidelity: M3-012
    /// <summary>The AnimationState handler (C10, 0x00537FD0..0x0053800C): gated by +0x29; writes +0x238, +0x240, +0x348, +0x248.</summary>
    // fidelity: M3-057
    public byte ClientDropCount { get; private set; } // memclr8 +0x238 length0x12, 0x0050FD0A..10.
    internal void HandleAnimationState(AnimationState a)
    {
        if (!TimeSynced) return;
        _animBytesPlayed = a.NumAnimBytesPlayed;
        _audioFramesPlayed = a.NumAudioFramesPlayed;
        EnabledAnimTracks = a.EnabledAnimTracks;
        AnimationStateTag = a.Tag;
        _animationStateHandled = true;
        // 0x00538020 -> 0x00518A38: unsigned byte maximum, store before event.
        if (a.ClientDropCount > ClientDropCount)
        {
            ClientDropCount = a.ClientDropCount;
            Engine.EmitSourceLog(EngineLogLevel.Event, null, "Robot.ClientDropCount.Incremented",
                ClientDropCount.ToString(System.Globalization.CultureInfo.InvariantCulture)); // empty kv, 0x00518A58.
        }
    }

    // fidelity: M3-024
    /// <summary>
    /// The audio output source HandleFirmwareVersion sets (C1): <see cref="RobotAudioOutputSource.PlayOnRobot"/> when the
    /// firmware JSON's "sim" is null, else <see cref="RobotAudioOutputSource.PlayOnDevice"/>. Null until a firmware
    /// version has been handled. <c>CreateAudioAnimation</c> 0x00599FF0 switches on it (the live robot's scheduler reads it through
    /// <c>AnimationScheduler.OutputSource</c>): source 2 streams the animation's audio to the robot; source 1 (C2's RobotAudioAnimationOnDevice) streams none and
    /// its simulator device playback is outside the physical robot path (not built); the client's initial 0 clears the animation's audio track.
    /// </summary>
    public RobotAudioOutputSource? AudioOutputSource { get; private set; }
    // fidelity: M10-010
    /// <summary>
    /// Robot+0x14, the physical flag (M10 A4): 0 from the constructor until FirmwareVersion arrives, then
    /// json["sim"].isNull(). While it is 0: CheckForUnexpectedMovement does nothing (B2), the on-back centre is the sim
    /// value (A5), and the tap filter does not queue (M4 CD10e).
    /// </summary>
    public bool IsPhysicalRobot { get; private set; }

    // fidelity: M3-024, M10-010
    /// <summary>
    /// RobotToEngineImplMessaging::HandleFirmwareVersion 0x005368F4 (C1, 0x00536934..0x0053698E; "sim" at 0x00536A4C): the signature bytes are parsed with
    /// <c>Json::Reader::parse(doc, root, true)</c> (0x0053692E); <b>a parse failure ends the handler with nothing done</b> (<c>cbz r0, 0x00536992</c>
    /// at 0x00536932 skips to the destructors: no log, no SetPhysicalRobot, no SetOutputSource). On success <c>root["sim"].isNull()</c> (non-const
    /// <c>Value::operator[]</c>, 0x00536938..0x0053693C) feeds <c>Robot::SetPhysicalRobot</c> (0x00536980) and <c>RobotAudioClient::SetOutputSource</c>
    /// (0x0053698E: 2 = PlayOnRobot when it is null, else 1). A <b>null root</b> is turned into an object by <c>resolveReference</c> (type 0 at 0x008EACCE),
    /// so "sim" is a null entry: the robot is physical. Any other non-object root (array, string, number, bool) takes <c>resolveReference</c>'s
    /// <c>Json::throwLogicError</c> (0x008EADC2..0x008EAE64) out of the handler. Approved M1-034 isolates and logs
    /// that throw before either SetPhysicalRobot or SetOutputSource runs (manager 2026-10-09, M1-029 row 11o).
    /// </summary>
    internal void HandleFirmwareVersion(FirmwareVersion f)
    {
        if (!Json.TryParseFirst(f.Signature, out var doc)) return;          // 0x00536932: nothing happens
        using (doc)
        {
            var root = doc.RootElement;
            bool simIsNull;
            try { simIsNull = Json.IsNull(Json.Member(root, "sim")); }
            catch (JsonLogicError e)
            {
                // fidelity: M3-049, M1-034 — rows section 8 / ruling 12.4: isolate every throw before any stores.
                Engine.EmitStackLog($"event handler threw: {e.GetType().Name}: {e.Message}");
                return;
            }
            Engine.EmitSourceLog(EngineLogLevel.Info, "Unnamed", "RobotIsPhysical", simIsNull ? "1" : "0"); // 0x00536942..0x00536956
            // fidelity: M4-011
            // SetPhysicalRobot(true) calls BlockFilter::Init (0x0051391E..0x00513954) before its +0x14 store (0x0051397A) and
            // VisionComponent::SetPhysicalRobot (0x0051397C); a simulated robot (sim non-null) never takes this branch.
            if (simIsNull) Engine.RunIsolated(() => Engine.BlockFilterInit?.Invoke());
            // fidelity: M10-010
            // A4: Robot::SetPhysicalRobot's only caller passes json["sim"].isNull() (0x00536980); it writes robot+0x14
            // (0x0051397A), which the Robot constructor zeroed (0x0050FC36).
            IsPhysicalRobot = simIsNull;
            // fidelity: M11-037
            // Engine order (0x00536980 before 0x0053698E): Robot::SetPhysicalRobot, which passes the flag on to VisionComponent::SetPhysicalRobot (0x0051397C), then
            // RobotAudioClient::SetOutputSource. PhysicalRobotRecorded is this stack's own record for a vision system built after the event (not an engine field): the store is a full
            // fence (Interlocked) and the event's subscribe is one too, so a subscriber either hears the event or finds the record (a double delivery is harmless, the handler is idempotent).
            Interlocked.Exchange(ref _physicalRobotRecorded, 1);
            Engine.RaisePhysicalRobotSet(simIsNull);          // VisionComponent::SetPhysicalRobot (0x0051397C)
            AudioOutputSource = simIsNull ? RobotAudioOutputSource.PlayOnRobot : RobotAudioOutputSource.PlayOnDevice;
        }
    }

    private int _physicalRobotRecorded;
    /// <summary>True once <c>Robot::SetPhysicalRobot</c> ran (this stack's record of it, for a vision system built after the firmware version; M11-037). <see cref="IsPhysicalRobot"/> is the value.</summary>
    internal bool PhysicalRobotRecorded => Volatile.Read(ref _physicalRobotRecorded) != 0;

    // fidelity: M1-041, M4-020
    /// <summary>
    /// Robot::SyncTime (CB23, CD18): +0x29 = 0; RobotStateHistory::Clear; SendSyncTime; on success +0x520 = now.
    /// SendSyncTime, every send reliable through MessageHandler: SyncTime {u32 BaseStationTimer ms, 0xC1A00000};
    /// only if that was sent, InitController; only if that was sent, ImageRequest {Stream, QVGA 4}; then the log
    /// "Setting pose to (0,0,0)" and AbsoluteLocalizationUpdate {timestamp 0, frameId robot+0x2B0, originId the current
    /// pose origin, x 0, y 0, angle 0} (CD18; M4-020: frameId 0 and originId 1 from the constructor's Delocalize, SC4e,
    /// SC4g, SC4h). A failed send warns through Robot::SendMessage (0x005134F4) and stops, except the ImageRequest: its result is
    /// discarded (0x0051530C), so the AbsoluteLocalizationUpdate follows it either way. SendSyncTime returns the
    /// AbsoluteLocalizationUpdate send's result (0x005153AE), so +0x520 is set only when that send succeeds.
    /// The history clear reaches this stack's RobotStateHistory (VisionSystem) through
    /// <see cref="CozmoEngine.RobotStateHistoryClear"/>.
    /// </summary>
    internal void SyncTime()
    {
        TimeSynced = false;
        PoseHistory.Clear();
        if (Engine.RobotStateHistoryClear is { } clear) Engine.RunIsolated(clear);
        // fidelity: M2-004
        // SyncTime {u32 GetCurrentTimeStamp() (0x00515266), f32 -20.0 (0xC1A00000, 0x0051526C/0x00515270)}
        if (!Send(new Protocol.SyncTime(Engine.Timer.TimeStampMs, Protocol.SyncTime.EngineConstant), "SyncTime")
            || !Send(new InitController(), "InitController"))
        {
            // M1-041: both failures reach the same warning (0x005152C4, name 0x00515458).
            Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.SendSyncTime.FailedToSend", "");
            return;
        }
        // fidelity: M1-041, M4-020
        // CD18: the ImageRequest send result is discarded (0x0051530C) and SendSyncTime goes on to the
        // AbsoluteLocalizationUpdate; SendSyncTime returns that send's result (0x005153AE), so +0x520 is set
        // only when the AbsoluteLocalizationUpdate send succeeds.
        Send(new ImageRequest { Mode = ImageSendMode.Stream, ImageResolution = 4 }, "ImageRequest");
        Engine.EmitSourceLog(EngineLogLevel.Info, null, "Robot.SendSyncTime", "Setting pose to (0,0,0)");
        if (!SendAbsLocalizationUpdate()) return;
        SyncTimeSentAt = Engine.Timer.SecondsF;
    }

    // fidelity: M4-020
    // fidelity: M4-021 — the robot reporting these origin/frame values in RobotState is HARDWARE_ONLY.
    /// <summary>
    /// SendAbsLocalizationUpdate as SendSyncTime calls it (CD18, 0x00512734..0x005127B6): timestamp 0, the pose frame id
    /// (robot+0x2B0), the pose parent's id (the current origin) and the identity pose (0, 0, 0).
    /// </summary>
    private bool SendAbsLocalizationUpdate() => Send(new AbsoluteLocalizationUpdate
    {
        Timestamp = 0, PoseFrameId = PoseFrameId, PoseOriginId = CurrentOriginId, PoseX = 0f, PoseY = 0f, PoseAngleRad = 0f,
    }, "AbsoluteLocalizationUpdate");

    // ------------------------------------------------------------ pose origins (M4-020)

    // fidelity: M4-020
    /// <summary>PoseOriginList (SC4g): the next id starts at 1 (0x0084792C..0x0084793C); UnknownOriginID 0 is never added.</summary>
    private uint _nextOriginId = 1;
    private readonly List<uint> _origins = new();
    // fidelity: M4-037
    internal PoseOriginNames OriginNames { get; } = new();

    /// <summary>The current pose origin's id: 1 after the constructor's Delocalize.</summary>
    public uint CurrentOriginId { get; private set; }
    /// <summary>
    /// Robot+0x2B0, the pose frame id: initialized at construction and advanced by the vision-only pose writer.
    /// </summary>
    public uint PoseFrameId { get; private set; }
    /// <summary>The ids in the pose-origin list.</summary>
    public IReadOnlyList<uint> PoseOriginIds => _origins.ToArray();

    // fidelity: M11-019, M11-053
    /// <summary>
    /// The Robot constructor's Delocalize (manager spot-check, 0x00510A24): ClearCliffRunningStats (the cache is already
    /// 400, so nothing is sent, SC4d), PoseOriginList::AddNewOrigin (0x00510A66) creates origin 1, SetNewPose
    /// (0x00510B4C); the constructor then puts the frame id back to 0 (0x0051032C). Not time synced, so no
    /// AbsoluteLocalizationUpdate (0x00510BF4).
    /// </summary>
    private void ConstructorDelocalize()
    {
        // 0x0051027E..0x005102AE and 0x005102CE..0x005102FE prefix the unsigned Robot ID
        // with strings at 0x00510A04 and 0x00510A0C respectively, before constructor Delocalize.
        string id = NativeRobotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        MainPose.Name = "Robot_" + id;
        ForwardPose.Name = "RobotDriveCenter_" + id;
        LiftPivot.SetParent(MainPose);LiftPose.SetParent(LiftPivot);
        PoseHistory.SourceLog=(l,c,k,t)=>Engine.EmitSourceLog(l,c,k,t);
        PoseHistory.NativePoseTreeGate=PoseTreeGate;
        PoseHistory.ForceFlush=()=>Engine.Das.ForceFlushNow();
        Delocalize(false);
        PoseFrameId=0; // Constructor post-Delocalize write 0x0051032C.
        PoseHistory.Clear(); // B-M11-8 queued: RobotStateHistory::Clear on [+0x390] follows (0x00510328, 0x00510330).
    }

    // fidelity: M4-037 — AddOriginWithID 0x847BD8; duplicate verify-failed return.
    internal bool AddOriginWithId(uint id)
    {
        OriginNames.Missing = Engine.EmitStackLog;
        if (!OriginNames.AddOriginWithId(id, (l, c, k, t) => Engine.EmitSourceLog(l, c, k, t))) return false;
        _origins.Add(id); CurrentOriginId = id;
        _nativeOrigins[id]=new Vision.Pose3d(PoseOriginNames.NameOf(id)){Id=id};
        _nextOriginId = OriginNames.NextId;
        return true;
    }

    /// <summary>PoseOriginList::ContainsOriginID.</summary>
    internal bool ContainsOriginId(uint id) => _origins.Contains(id);

    /// <summary>
    /// The offline test seam only (<see cref="CozmoEngine.InitOfflineLink"/>): the seam feeds recorded or synthetic
    /// states that were never answered by an AbsoluteLocalizationUpdate exchange, so it takes whatever origin they report
    /// as known. Never set in production or by CozmoRobot.CreateForTest.
    /// </summary>
    internal bool OfflineSeamAcceptsAnyOrigin { get; set; }

    /// <summary>
    /// The last RobotState that passed the time-sync gate: what UpdateFullRobotState stores before the origin check
    /// (RS1 timestamp, RS7 lift angle, RS10 battery, RS11 status word; M2 App. B). Null before any.
    /// </summary>
    internal RobotState? StoredState { get; private set; }
    // MovementComponent+9, written by MovementComponent::Update at 0x0063E30A.
    internal bool NativeMovementIsMoving;
    internal bool NativeMovementHeadMoving; // +0xA, 0x0063E320..0x0063E328.

    // fidelity: M4-022
    /// <summary>Robot+0x34D: the RobotStates counted without IS_BODY_ACC_MODE since the last SetBodyRadioMode.</summary>
    private int _bodyNotInAccModeCount;

    // fidelity: M4-022
    /// <summary>
    /// SC10 (0x00512AD0..0x00512B52; C4): a synced state without IS_BODY_ACC_MODE counts; at 16 the warning
    /// "BodyNotInAccessoryMode", SetBodyRadioMode {1, 0} reliable (0x00512B46), and the count restarts; a state with the
    /// bit does not reset it. UFRS runs it after SetOnCharger (0x00512AB4) and before MovementComponent::Update
    /// (0x00512B5C), so it is called from the device route at that point (<see cref="CozmoSensors"/>), for every state
    /// that passed the time-sync gate, origin-rejected or not (M4 C3).
    /// </summary>
    internal void CountBodyRadioMode(RobotState s)
    {
        if ((s.Status & (uint)RobotStatusFlag.IsBodyAccMode) != 0) return;
        _bodyNotInAccModeCount++;
        if (_bodyNotInAccModeCount < 16) return;
        Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.UpdateFullRobotState.BodyNotInAccessoryMode", "");
        SendChecked(new SetBodyRadioMode { RadioMode = BodyRadioMode.BODY_ACCESSORY_OPERATING_MODE, WifiChannel = 0 });
        _bodyNotInAccModeCount = 0;
    }

    // fidelity: M3-047
    private bool Send(RobotMessage m, string what, bool guardOwner = false,Func<bool>? current = null)
    {
        // A test seam (not a production path): a non-null result forces that send's outcome so a test can make
        // one step of SyncTime fail without a real transport. It never runs in production.
        if (guardOwner && (Lifetime.Destroying || !ReferenceEquals(Engine.Robot, this) || current is not null && !current())) return false;
        // C2-DESK-EDGE-4 applies to direct body turns as well as planned
        // point turns (native MovementComponent::TurnInPlace 0x00640898).
        // Use the complete rotational envelope because the firmware's exact
        // interpolation and half-revolution direction are not host inputs.
        if(Engine.Options.C2.SurfaceBoundary && (m is SetBodyAngle || m is TurnInPlaceAtSpeed {SpeedRadPerSec: not 0}) &&
           Engine.DelocalizationWorld is {} world && Engine.SurfaceBoundary.Current(this,world) is {LearnedStops:{Length:>0}} boundary)
        {
            var centre=GetCheckedForwardPose().Translation;
            if(!boundary.AllowsTurn(new(centre.X,centre.Y)))
            {
                Engine.EmitStackLog(CozmoC2Settings.SurfaceBoundaryName+": body turn swept footprint too close to learned cliff; refusing turn");
                return false;
            }
        }
        bool? injected = SendFault?.Invoke(m);
        if (guardOwner && (Lifetime.Destroying || !ReferenceEquals(Engine.Robot, this) || current is not null && !current())) return false;
        bool sent = injected ?? Engine.Handler.SendMessage(m);
        if (sent) { C2ObserveTiltSend(m); return true; }
        // fidelity: M4-020
        // Robot::SendMessage 0x005134F4 makes this warning for every failed send: channel "Robot.SendMessage"
        // (0x00513558), format "Robot %d failed to send a message type %s" (0x0051356C), with Robot+0x10 (the
        // robot id) and EngineToRobotTagToString(tag) (0x007AF8D0, the catalog's CLAD member name).
        string tag = MessageCatalog.ById.TryGetValue(m.Id, out var info) ? info.Member : what;
        Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.SendMessage", $"Robot {CozmoEngine.RobotId} failed to send a message type {tag}",
            new Dictionary<string, string> { ["$data"] = tag });
        return false;
    }

    // fidelity: M4-026
    /// <summary>Robot::SendMessage with its failure warning (0x00513558/0x0051356C), for the AbortAll path (the same send as <see cref="Send"/>).</summary>
    internal bool SendChecked(RobotMessage m) => Send(m, m.GetType().Name);
    internal bool SendCheckedOwned(RobotMessage message,Func<bool>? current=null) => Send(message, message.GetType().Name, true,current);

    /// <summary>Test seam only (not a production path): a non-null return forces the send result.</summary>
    internal Func<RobotMessage, bool?>? SendFault;

    // fidelity: M1-041
    /// <summary>HandleSyncTimeAck (CD19): +0x520 = 0 and +0x29 = 1; nothing is sent.</summary>
    internal void HandleSyncTimeAck()
    {
        Engine.EmitSourceLog(EngineLogLevel.Info, null, "Robot.HandleSyncTimeAck", "");                 // M1-041, 0x0053667E
        SyncTimeSentAt = 0;
        TimeSynced = true;
    }

    // fidelity: M1-041, M4-020, M4-022
    /// <summary>
    /// UpdateFullRobotState's gates (CD23, CC4; SC4f; M4 correction C3). Before time sync the state is dropped (returns
    /// 0). Right after the +0x29 gate the first full state is marked, +0x34E = 1 (0x0051293C..0x00512948), ahead of the
    /// origin check. Then the part before the origin check: the stored fields (RS1..RS11; the robot clock the cube path
    /// reads, RS1; the head angle, lift angle, cliff data, IMU, treads, status bits, SetOnCharger, the body-radio-mode
    /// count (<see cref="CountBodyRadioMode"/>) and MovementComponent::Update, which the devices apply in that order, see
    /// CozmoRobot.RouteToDevices and CozmoSensors). BA/BB call SetOnRamp
    /// (0x005380D2/0x005381E6), but no Ramp instance is reachable (M2-024): entering warns without setting +0x316,
    /// leaving is an equality return. Every supported state takes the off-ramp branch: ContainsOriginID(state+8)
    /// (0x00512C3E..0x00512C4A) must pass, otherwise the warning "Received RobotState with originID" and the rest (the
    /// pose, the history and the later steps) is skipped (0x00512EC4..0x00512F12). Returns whether the state passed the
    /// time-sync gate; <see cref="AcceptedState"/> says whether it also passed the origin check.
    /// </summary>
    internal bool UpdateFullRobotState(RobotState s)
    {
        if (!TimeSynced) return false;
        FirstFullStateHandled = true;
        StoredState = s;
        ComputeLiftPose(s.LiftAngle); // OV01: after time-sync gate, before cliff/touch/path/treads and origin gate; no epsilon.
        if (Engine.StateStored is { } stored) Engine.RunIsolated(() => stored(s));
        // The origin gate follows the treads/charger/movement steps, inside Sensors' admission continuation.
        AcceptedState = null;
        return true;
    }

    // fidelity: M4-020
    /// <summary>
    /// The last state that also passed the origin check, so that the steps after it (the pose, the history, the cliff
    /// threshold schedule) run; null when the last synced state was origin-rejected (SC4f, C3).
    /// </summary>
    internal RobotState? AcceptedState { get; private set; }

    /// <summary>Whether this state passed the origin check (the steps after 0x00512C4A run for it).</summary>
    internal bool OriginAccepted(RobotState s) => ReferenceEquals(AcceptedState, s);

    // fidelity: M1-041
    /// <summary>
    /// NVStorage::AddOneShotOnIdleCallback (CD20; 0x00645C20..0x00645C32). The callback is appended and
    /// <see cref="NvStorageComponent.ProcessOnIdle"/> is called at once, so it runs immediately when the NV request
    /// deque is empty and nothing is in flight, else it waits for the state-0 path of a later
    /// <see cref="NvStorageComponent.Update"/>. The AnimationStreamer (ready to stream) therefore starts only after
    /// every queued NV request has drained; at connection the calibration/Lab/Needs reads queued in the same
    /// broadcast keep it waiting.
    /// </summary>
    internal void NvOnIdle(Action callback) => Engine.NvStorage?.OnIdle(callback);

    // fidelity: M1-041
    /// <summary>
    /// TracePrinter (CD22): SetAppRunID (16 bytes, all 0xFF with no DAS platform id), then RequestCrashReports{0}.
    /// </summary>
    internal void TracePrinterOnConnected()
    {
        if (!Engine.SendMessage(new SetAppRunID { Field0 = new[] { 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu } })) return;
        _crashReportIndex = 0;
        Engine.SendMessage(new RequestCrashReports { Field0 = 0 });
    }

    /// <summary>
    /// CD22: each crashReport received triggers the request for the next index, indices 0..3 inclusive
    /// (0x0053BC42..0x0053BC48, 0x0053D3CA..0x0053D3DC, 0x0053CA88..0x0053CA9E, batch 3 verifier reading).
    /// </summary>
    internal void TracePrinterOnCrashReport()
    {
        if (_crashReportIndex is not { } i || i >= 3) return;
        _crashReportIndex = i + 1;
        Engine.SendMessage(new RequestCrashReports { Field0 = (uint)(i + 1) });
    }

    // fidelity: M1-041, M1-031
    /// <summary>
    /// Robot::Update (CD12): the idle component always runs; then the SyncTimeAck check (CD19: +0x520 &gt; 0 and
    /// now &gt; +0x520 + 5.0 s warns "SyncTimeAckNotReceived" and sets +0x520 = 0; never retried); then, if the first
    /// full state has not been handled, it returns. After that: ActionList (none in this stack), the
    /// AnimationStreamer only if synced and ready to stream, then NVStorage (its state-0 path sends the queued
    /// request and then runs its on-idle callbacks when the request deque is empty and nothing is in flight, CD20,
    /// which is what opens ready to stream). The streamer gate is computed before NVStorage runs, so streaming
    /// opens on the Update after the queue drains (0x0051410C..0x0051411E before 0x0051416A). The later
    /// components (path, block filter, object connection, map, lights) run in their own layers in this stack.
    /// </summary>
    internal void Update()
    {
        float now = Engine.Timer.SecondsF; // 0x00513BE2..BEA, captured once before Vision.
        Idle.Update();
        // fidelity: M1-041
        // The deadline is f32 (0x00513C02..0x00513C14): the stored +0x520 is the float at +0x10, and the
        // engine adds 5.0 and compares in single precision (vcvt.f32.f64 at 0x0084BC80 feeds +0x10).
        if (SyncTimeSentAt > 0 && now > SyncTimeSentAt + 5.0f)
        {
            Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.Update.SyncTimeAckNotReceived", "");
            SyncTimeSentAt = 0;
        }
        // fidelity: M3-032
        // G1, Gate A 0x00513C5C..0x00513C62: robot+0x34E (the first full state handled) zero bypasses everything below, after the
        // channeled debug log of 0x00513DA6..0x00513DC2 (channel "Unnamed", key Robot.Update, no stored error flag). Gate B (G2)
        // remains dependent on M11's calibration pointer and UpdateAllResults result.
        if (!FirstFullStateHandled)
        {
            Engine.EmitSourceLog(EngineLogLevel.Debug, "Unnamed", "Robot.Update", "Waiting for first full robot state to be handled");
            AnimationStreamingOpen = false;
            return;
        }
        // 0x00513C66..0x00513C6A: VizManager::SendStartRobotUpdate (0x004A7DA4, through context+0x24) sits between the two gates. It is
        // debug visualisation on the app side and out of scope (manager, 2026-10-09); nothing is built for it.
        // fidelity: M3-032
        // 0x00513C76..0x00513C9A: VisionComponent::UpdateAllResults() non-zero warns and returns, skipping everything below.
        // The bound vision component supplies its FIFO aggregate; an absent hook remains a visible missing input.
        if (Engine.HasCameraCalibration?.Invoke() == true)
        {
            if (Engine.VisionUpdateAllResultsFailed is { } visionGate)
            {
                bool visionFailed=visionGate();
                if(Lifetime.Destroying || !ReferenceEquals(Engine.Robot,this))return;
                if (visionFailed)
                {
                    // G2 (0x00513C7E..0x00513C9A): warning, then return to 0x00514484.
                    Engine.EmitSourceLog(EngineLogLevel.Warning, null, "Robot.Update.VisionComponentUpdateFail", "");
                    return;
                }
            }
            // Synthetic/detached composition guard. VisionSystem binds DrainPreparedResults
            // in its constructor and removes it only on disposal.
            else Behavior.SteppedBehavior.ReportMissing("M11-035 detached UpdateAllResults status hook at Robot::Update 0x00513C6E..0x00513C9A; the bound VisionSystem normally supplies the FIFO aggregate");
        }
        if(Engine.Options.C2.HeadingScale) C2ApplyHeadingScale(); // C2 native pose update, before the existing send.
        SendPendingVisionLocalization(); // 0x00513CBE..CC, after successful vision and before map.
        if (Lifetime.Destroying || !ReferenceEquals(Engine.Robot, this)) return;
        // fidelity: M11-074 - Robot::Update 0x00513CD4, before the platform step.
        if(Engine.RobotMapUpdate is {} mapUpdate)Engine.RunIsolated(mapUpdate);
        // fidelity: M4-019
        // 0x00513CD8..0x00513E2A: the charger-platform step (the platform flag's clear) follows UpdateAllResults / SendAbsLocalizationUpdate / MapComponent::UpdateRobotPose
        // and precedes MoodManager::Update (0x00513E84) and so AIComponent::Update; it is owned by the world's owner (the VisionSystem), which sets this hook.
        if (Engine.ChargerPlatformUpdate is { } platform) Engine.RunIsolated(platform);
        UpdateNativeMood(now); // 0x00513E84..8A: same entry-captured float; unavailable host input is explicit.
        Inventory?.Update(); // 0x00513E90: owner system-clock retry, after mood and before AI.
        // fidelity: M4-023
        // 0x00513EA0..0x00513EA4: BlockTapFilterComponent::Update ([robot+0x450]) runs after InventoryComponent::Update (0x00513E94) and
        // ProgressionUnlockComponent::Update (0x00513E9C), and before AIComponent::Update (0x00513EA8..0x00513EAC), BehaviorManager::Update (0x00513EE6)
        // and ActionList::Update (0x005140BC). So the tap-queue flush, the tap broadcast and the double-tap expiry with its MarkObjectDirty are done
        // before the AI, the behaviours and the actions of the same tick read the world.
        if (Engine.BlockTapFilterUpdate is { } tapFilter) Engine.RunIsolated(tapFilter);
        // fidelity: M8-011
        // 0x00513EA8..0x00513EAC: AIComponent::Update (its BehaviorHelperComponent step) runs here, ahead of ActionList::Update (0x005140BC), the animation streamer
        // (0x0051410C) and NVStorage::Update (0x0051416A).
        if(NativeBehaviorRuntime is {} behaviorRuntime)Engine.RunIsolated(behaviorRuntime.UpdateAI);
        else if (Engine.AIComponentUpdate is { } ai) Engine.RunIsolated(ai);
        // fidelity: M8-011
        // A standalone FreeplayStack's own AIComponent (its behaviours delegate to it through ctx.AI) is ticked at this same AIComponent::Update point
        // (0x00513EA8..0x00513EAC): on the engine thread under the tick lock, past the first-full-state gate (0x00513C5C) and the UpdateAllResults
        // gate (0x00513C76) above, and before BehaviorManager::Update (0x00513EE6) and ActionList::Update (0x005140BC) below. Snapshot: an update may
        // dispose its stack, which unregisters it.
        foreach (var standaloneAI in Engine.StandaloneAIUpdatesSnapshot()) Engine.RunIsolated(standaloneAI);
        if(NativeBehaviorRuntime is {} managerRuntime)Engine.RunIsolated(()=>managerRuntime.UpdateManager(now));
        // fidelity: M4-016
        // CD12: Robot::Update runs the ActionList (IActionRunner::Update) after the first full state and before the
        // animation streamer; the M4 head/lift actions test their engine-clock timeout and run CheckIfDone there
        // (IAction::UpdateInternal 0x00540D4A..0x00540E80).
        // B-ACTIONS batch 1 (T5/T4): Robot::Update calls ActionList::Update at 0x005140BC. A non-zero list result
        // warns but does not abort the later components. Batch 2 moved the head/lift actions onto this list
        // (IAction::UpdateInternal), so there is no separate ActionRunnerUpdate hook.
        Engine.RunIsolated(() =>
        {
            int actionResult = ActionList.Update();
            if (actionResult != 0) Engine.EmitStackLog("warning: Robot.Update.ActionList failed");
        });
        AnimationStreamingOpen = TimeSynced && ReadyToStream;
        // fidelity: M3-013, M5-039
        // CD12: AnimationStreamer::Update runs here, only while synced and ready to stream; each call is one engine
        // Update of the streamer (C15).
        if (AnimationStreamingOpen && Engine.AnimationStreamerUpdate is { } streamer) Engine.RunIsolated(() =>
        {
            int result = streamer();
            if (result != 0) Engine.EmitEngineLog(EngineLogLevel.Warning, null, "Robot.Update.AnimationStreamer", $"Robot {CozmoEngine.RobotId} had an animation streamer failure ({result})");
        });
        // fidelity: M1-041, M3-022, M3-026, M3-031
        // CD12: NVStorage::Update runs here, after the animation streamer. M3-026/M3-027: in state 0 it pops and
        // sends the queued request (the connection reads queue on Read and go out only here) and then runs its
        // on-idle callbacks (0x006456EC), which is what gates ready to stream (CD20); M3-031: in state 2 it checks
        // the read's 5 s synchronised-clock deadline. Streaming opens on the next Update: the streamer gate above
        // is computed before this runs (0x0051410C..0x0051411E before 0x0051416A).
        Engine.NvStorage?.Update();
        if(Engine.PathComponentTick is {} pathTick)Engine.RunIsolated(pathTick); // M12-032 P28, after ActionList and NV.
        // fidelity: M4-010, M4-017, M4-018
        // CD2/CD12: after that, BlockFilter, CheckDisconnected, ConnectToRequested (0x0051422A..0x00514236), CubeLight::Update(true)
        // (0x00514468) and BodyLight (0x00514470). BlockTapFilter runs earlier, before AIComponent::Update (0x00513EA4, above).
        if (Engine.RobotComponentsUpdate is { } components) Engine.RunIsolated(components);
        UpdateCurrentImageLatency(now); // M1-061: full Robot.Update path only, 0x00514386.
        UpdateBehaviorPublicState(); // M13-038, 0x00514474..0x00514478.
    }
}

// fidelity: M3-024
/// <summary>The audio output sources of SetOutputSource (C1, C2): 0 none, 1 play on the device, 2 play on the robot.</summary>
public enum RobotAudioOutputSource : byte { None = 0, PlayOnDevice = 1, PlayOnRobot = 2 }

// fidelity: M1-028, M1-029, M1-030, M1-040, M1-015
/// <summary>
/// RobotInitialConnection (CB7..CB20, G5.1..G5.13, E1..E6). Built by RobotManager::AddRobot with the expected
/// firmware version and time copied from RobotManager+0x84/+0x88 at that moment (CB5, G5.14, G5.27).
/// </summary>
internal sealed class RobotInitialConnection
{
    /// <summary>Policy M1-040: the shipped header's version (G5.21), against which this stack only warns.</summary>
    public const uint ShippedFirmwareVersion = 2381;

    private readonly CozmoEngine _engine;
    private readonly List<Subscription> _handles = new();
    private readonly EngineRobot _registrationRobot;
    private readonly List<Subscription> _mfgId = new();
    private volatile bool _validated;

    public uint ExpectedVersion { get; }     // +0x1C
    public uint ExpectedTime { get; }        // +0x20
    public bool ResponseSent { get; private set; }            // +0x10
    public uint Serial { get; private set; }                  // +0x24
    public int BodyHwVersion { get; private set; } = -1;      // +0x28 (0xFFFFFFFF)
    public sbyte BodyColor { get; private set; } = -1;        // +0x2C (0xFF)
    /// <summary>+0x2D: while false, only the handshake messages pass either way (B30, CB25, CB26).</summary>
    public bool Validated => _validated;
    public bool RobotAvailableSeen { get; private set; }      // +0x2E
    /// <summary>The $session_id the Success path sets (CB18).</summary>
    public Guid? SessionId { get; private set; }

    private sealed class Subscription { public bool Active = true; public Action<RobotMessage> Fn = _ => { }; public RetainedSubscription? Handle; }

    // fidelity: M1-028
    /// <summary>
    /// The ctor (CB7): responseSent 0, serial 0, hw 0xFFFFFFFF, colour 0xFF, validated 0, robotAvailable 0, E_v and
    /// E_t stored. With an external interface it subscribes, in order, 0xD2 → HandleFactoryFirmware, 0xEE →
    /// HandleFirmwareVersion, 0xC9 → HandleRobotAvailable (CB8). No timer and no Update (CB7, CB31).
    /// </summary>
    public RobotInitialConnection(CozmoEngine engine, uint expectedVersion, uint expectedTime, EngineRobot robot)
    {
        _engine = engine;
        ExpectedVersion = expectedVersion;
        ExpectedTime = expectedTime;
        _registrationRobot = robot;
        Register(_handles, RobotMessageId.FactoryFirmwareVersion, _ => HandleFactoryFirmware());
        Register(_handles, RobotMessageId.FirmwareVersion, m => HandleFirmwareVersion((FirmwareVersion)m));
        Register(_handles, RobotMessageId.RobotAvailable, _ => HandleRobotAvailable());
    }

    /// <summary>
    /// The RIC's subscribers for one message, in subscription order. E3: a link is called only while its function
    /// is set, and next is read after the call, so a handle released during the emit is never reached.
    /// </summary>
    private void Register(List<Subscription> owners, RobotMessageId tag, Action<RobotMessage> fn)
    {
        var subscription = new Subscription { Fn = fn };
        subscription.Handle = _registrationRobot.SubscribeMessage(tag, m => { if (subscription.Active) fn(m); }, "RIC");
        owners.Add(subscription);
    }
    public void OnMessage(RobotMessage m)
    {
        for (int i = 0; i < _handles.Count; i++) if (_handles[i].Active) _handles[i].Fn(m);
        if (m.Id == RobotMessageId.MfgId)
            for (int i = 0; i < _mfgId.Count; i++) if (_mfgId[i].Active) _mfgId[i].Fn(m);
    }

    // fidelity: M1-030
    /// <summary>
    /// ShouldFilterMessage through the RIC (CB25, CB26, B30): with +0x2D set everything passes; otherwise robot →
    /// engine passes only 0xC9 robotAvailable, 0xD2 factoryFirmwareVersion, 0xEE firmwareVersion and 0xEF otaAck,
    /// and engine → robot only 0xA9 shutdownRobot and 0xAF otaWrite.
    /// </summary>
    public bool ShouldFilter(byte tag, bool robotToEngine)
    {
        if (_validated) return false;
        return robotToEngine ? tag is not (0xC9 or 0xD2 or 0xEE or 0xEF) : tag is not (0xA9 or 0xAF);
    }

    // fidelity: M1-028
    /// <summary>HandleRobotAvailable (CB12): +0x2E = 1, no guard, payload ignored.</summary>
    private void HandleRobotAvailable() => RobotAvailableSeen = true;

    // fidelity: M1-028, M1-040
    /// <summary>HandleFactoryFirmware (CB13): guard on +0x10/+0x14; info; event "0"; OnNotified(3, 0). It does not check +0x2E.</summary>
    private void HandleFactoryFirmware()
    {
        if (ResponseSent) return;
        _engine.EmitStackLog("info: robot.factory_firmware_version 0");
        _engine.EmitStackLog("warning: robot firmware: factory firmware, version unknown (policy M1-040: not " + ShippedFirmwareVersion + ")");
        OnNotified(3, 0);
    }

    // fidelity: M1-028, M1-029, M1-040
    /// <summary>
    /// HandleFirmwareVersion (G5.1..G5.13, CB14):
    ///  - G5.1: return if the response was sent;
    ///  - G5.2: the bytes are parsed as JSON; a failure is an error and OnNotified(3, 0);
    ///  - G5.3/G5.4: "build" == "FACTORY" logs FactoryFirmware or UnknownVersion and OnNotified(3, 0);
    ///  - G5.5/G5.6: v = version, t = time; sim = (v | t) == 0 and "sim" is not null;
    ///  - G5.7: the version log (telemetry only);
    ///  - G5.9/CB14: no robotAvailable and not sim: error, +0x2D = 1, SendConnectionResponse(1, 0) directly, +0x2D = 0;
    ///  - G5.10..G5.12: sim → 0; robotDev (v == t) ≠ appDev (E_v == E_t) → 3; E_v == v → 0; E_v &gt; v → 3; else 4;
    ///  - G5.13: OnNotified(result, v).
    /// Policy M1-040 logs the version on every connection and warns when it is not 2381.
    /// The accessor sequence is row 11l: json["build"].asString(), then json["version"].asUInt() and
    /// json["time"].asUInt(), and json["sim"].isNull(). A non-object root, or an asUInt/asString of a type the
    /// engine refuses, terminates natively (0x0052DA44); the M1-034 standing rule isolates this handler in the stack.
    /// </summary>
    private void HandleFirmwareVersion(FirmwareVersion f)
    {
        if (ResponseSent) return;
        if (!Json.TryParseFirst(f.Signature, out var doc))
        {
            _engine.EmitStackLog("error: RobotInitialConnection.HandleFirmwareVersion: firmware version JSON did not parse");
            _engine.EmitStackLog("warning: robot firmware: version unknown (policy M1-040: not " + ShippedFirmwareVersion + ")");
            OnNotified(3, 0);
            return;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (Json.AsStringBytes(Json.Member(root, "build")).AsSpan().SequenceEqual("FACTORY"u8))
            {
                bool f0 = Json.AsStringBytes(Json.Member(root, "version")).AsSpan().StartsWith("F"u8);
                _engine.EmitSourceLog(EngineLogLevel.Info, null, f0 ? "FactoryFirmware" : "UnknownVersion", "");
                _engine.EmitSourceLog(EngineLogLevel.Info, null, "robot.factory_firmware_version", "");
                _engine.EmitStackLog("warning: robot firmware: factory build (policy M1-040: not " + ShippedFirmwareVersion + ")");
                OnNotified(3, 0);
                return;
            }
            uint v = Json.AsUInt(Json.Member(root, "version")), t = Json.AsUInt(Json.Member(root, "time"));
            uint ev = ExpectedVersion, et = ExpectedTime;
            bool sim = (v | t) == 0 && !Json.IsNull(Json.Member(root, "sim"));

            // G5.7 (telemetry and log only)
            _engine.EmitStackLog($"info: robot firmware: {v}{(v == t ? " (dev)" : "")}{(sim ? " (SIM)" : "")} (app: {ev}{(ev == et ? " (dev)" : "")})");
            // fidelity: M1-040
            if (v != ShippedFirmwareVersion) _engine.EmitStackLog($"warning: robot firmware {v} is not {ShippedFirmwareVersion} (policy M1-040: accepted)");

            if (!RobotAvailableSeen && !sim)
            {
                _engine.EmitStackLog("error: RobotInitialConnection.HandleFirmwareVersion: no robotAvailable before firmwareVersion");
                _validated = true;
                SendConnectionResponse(RobotConnectionResult.ConnectionFailure, 0);
                _validated = false;
                return;
            }
            byte result;
            if (sim) result = 0;
            else if ((v == t) != (ev == et)) result = 3;
            else if (ev == v) result = 0;
            else result = ev > v ? (byte)3 : (byte)4;
            OnNotified(result, v);
        }
    }

    // fidelity: M1-028, M1-040
    /// <summary>
    /// OnNotified(result, fw) (CB15): 4 → reason 8, +0x2D = 0, response; 3 → reason 7, +0x2D = 0, response; any other
    /// value → +0x2D = 1, then the response if it is not 0, and CB16 if it is.
    /// Policy M1-040 overrides the outcome: a result of 3 or 4 (OutdatedFirmware, OutdatedApp) never refuses the
    /// robot; it goes on as a 0 with the same fw, so no reason 7/8 is written and the handshake proceeds as Success.
    /// </summary>
    private void OnNotified(byte result, uint fw)
    {
        if (result is 3 or 4)
        {
            _engine.EmitStackLog($"warning: policy M1-040: the original's result {(RobotConnectionResult)result} is not applied; the robot is accepted");
            result = 0;
        }
        _validated = true;
        if (result != 0) { SendConnectionResponse((RobotConnectionResult)result, fw); return; }
        OnSuccess(fw);
    }

    // fidelity: M1-028, M1-030
    /// <summary>
    /// CB16/CD15: +0x2D = 1 first; subscribe the mfgId lambda {this, 0, fw}; then GetManufacturingInfo (0x25, empty),
    /// reliable, hot 0. No timer and no retry. A second accepted firmwareVersion adds a second lambda and a second
    /// request (E1).
    /// </summary>
    private void OnSuccess(uint fw)
    {
        _validated = true;
        Register(_mfgId, RobotMessageId.MfgId, m => HandleMfgId((ManufacturingID)m, fw));
        _engine.Handler.SendMessage(new GetManufacturingInfo());
    }

    // fidelity: M1-028
    /// <summary>
    /// The mfgId lambda (CB18): +0x24 = serial (word 0); +0x28 = hw (word 1); +0x2C = colour only if the low byte of
    /// word 2 is in {0, 2, 3, 4}, else an error and 0xFF; $session_id = a new UUID; SendConnectionResponse(0, fw);
    /// then ReadLabAssignmentsFromRobot(serial) and ConnectRobotToNeedsManager(serial) (CD16).
    /// The needs connection is the serial edge raised here (M15-014, C2 rows 6-9). The robot-level NV component
    /// exists (<see cref="NvStorageComponent"/>).
    /// </summary>
    private void HandleMfgId(ManufacturingID id, uint fw)
    {
        Serial = id.SerialNumber;
        BodyHwVersion = unchecked((int)id.BodyHwVersion);
        byte c = (byte)(id.BodyColor & 0xFF);
        if (c is 0 or 2 or 3 or 4) BodyColor = (sbyte)c;
        else { _engine.EmitStackLog($"error: RobotInitialConnection: bad body colour {c}"); BodyColor = -1; }
        string sessionText = EngineUuid.GetUUIDString();
        SessionId = Guid.Parse(sessionText); // typed host view; DAS retains native byte order and case.
        _engine.Das.SetGlobal("$session_id", sessionText); // fidelity: M3-055 — 0x0052E38A.
        SendConnectionResponse(RobotConnectionResult.Success, fw);
        // fidelity: M3-033, M3-034, M1-028
        // 0x52E3AA: ReadLabAssignmentsFromRobot (CozmoExperiments, 0x6A5B1E) queues NV 0x196000; the lab layer
        // retains its original context/robot callback and precedes the
        // Needs read (0x52E3B2), which the NeedsManager queues on the serial edge below.
        _engine.Experiments.ReadLabAssignmentsFromRobot(id.SerialNumber);
        // fidelity: M15-014, M3-033
        // C2 row 10 / 0x0052E3B2 -> 0x006943F8: the Needs read 0x194000 follows the lab read. In the engine the
        // NeedsManager owns it (StartReadFromRobot 0x006944B4), but this stack builds the NeedsManager after the
        // handshake, so the engine queues it here and buffers the terminal NvResult for whichever NeedsManager
        // adopts it (the FaceAlbum pattern); a NeedsManager attached later reads ConnectionNeedsResult.
        if(!_engine.Needs.HasNativePersistence)_engine.QueueConnectionNeedsRead(); // native owner queues at serial edge
        // fidelity: M15-014
        // C2 row 6: after the response the callback calls ReadLabAssignmentsFromRobot(serial) and then
        // RobotManager::ConnectRobotToNeedsManager(serial), with mfgId word 0. The needs edge is raised after the
        // synchronous response broadcast (C2 row 8) and after the lab read, so the NeedsManager's 0x194000 read
        // follows 0x196000 (M3-033).
        _engine.RaiseSerialNumberAcquired(id.SerialNumber);
    }

    // fidelity: M1-028
    /// <summary>
    /// SendConnectionResponse (CB19): +0x10 = 1; every subscription handle is released (so a later firmwareVersion is
    /// ignored and a second mfgId lambda is never reached, E4, E5); the response {result, fw, serial, hw, colour}
    /// goes to the game first and then to the engine subscribers synchronously (CB21, CD17).
    /// </summary>
    private void SendConnectionResponse(RobotConnectionResult result, uint fw)
    {
        ResponseSent = true;
        for (int i = _mfgId.Count - 1; i >= 0; i--) { _mfgId[i].Active = false; _mfgId[i].Handle?.Dispose(); }
        for (int i = _handles.Count - 1; i >= 0; i--) { _handles[i].Active = false; _handles[i].Handle?.Dispose(); }
        _mfgId.Clear(); _handles.Clear(); // M2-020: native vector clear retains capacity, not its callable owners.
        _engine.BroadcastConnectionResponse(new RobotConnectionResponse(result, fw, Serial, BodyHwVersion, BodyColor));
    }

    // fidelity: M1-015
    /// <summary>
    /// RIC::HandleDisconnect (CC25, CB32): 0 if the response was already sent; else info, OnNotified(result, 0),
    /// which sets +0x2D = 1 and sends the response {result, 0, serial, hw, colour}, and 1.
    /// </summary>
    public bool HandleDisconnect(RobotConnectionResult result)
    {
        if (ResponseSent) return false;
        _engine.EmitSourceLog(EngineLogLevel.Info, null, "RobotInitialConnection.HandleDisconnect", $"{result}");
        OnNotified((byte)result, 0);
        return true;
    }
}

// fidelity: M1-025, M1-029, M1-015
/// <summary>RobotManager: Robot 1, its RobotInitialConnection, and the expected firmware values (+0x84/+0x88).</summary>
internal sealed partial class RobotManager
{
    private readonly CozmoEngine _engine;
    private uint _expectedVersion, _expectedTime;     // +0x84, +0x88: 0 from the ctor (G5.15)
    private readonly object _membershipGate = new();
    internal readonly Dictionary<uint, EngineRobot?> RobotEntries = new();
    internal readonly List<uint> RobotIds = new();
    private readonly Dictionary<uint, RobotInitialConnection> _rics = new();
    private readonly HashSet<uint> _constructingIds = new();

    public RobotManager(CozmoEngine engine) => _engine = engine;

    public uint ExpectedVersion => Volatile.Read(ref _expectedVersion);
    public uint ExpectedTime => Volatile.Read(ref _expectedTime);
    public EngineRobot? Get(uint id) { lock (_membershipGate) return RobotEntries.GetValueOrDefault(id); }
    // fidelity: M15-050 — GetFirstRobot0x0052F478 reads the first stored ID, then the existing lookup.
    internal EngineRobot? GetFirstRobot() { lock (_membershipGate) return RobotIds.Count == 0 ? null : RobotEntries.GetValueOrDefault(RobotIds[0]); }
    public bool RobotExists(uint id) { lock (_membershipGate) return RobotEntries.ContainsKey(id); }
    public RobotInitialConnection? Ric { get { lock (_membershipGate) return _rics.GetValueOrDefault(CozmoEngine.RobotId); } }

    // fidelity: M1-029
    /// <summary>ParseFirmwareHeader (G5.20): "version" → +0x84, "time" → +0x88 when present; a warning if either is 0.</summary>
    public void ParseFirmwareHeader(uint? version, uint? time)
    {
        if (version is { } v) Volatile.Write(ref _expectedVersion, v);
        if (time is { } t) Volatile.Write(ref _expectedTime, t);
        if (ExpectedVersion == 0 || ExpectedTime == 0) _engine.EmitStackLog("warning: RobotManager.ParseFirmwareHeader: version or time is 0");
    }

    // fidelity: M1-025, M1-028, M1-029
    /// <summary>
    /// RM::AddRobot(id) (CB5): if the id exists, a warning only; otherwise a new Robot and a RIC emplaced with
    /// (id, MessageHandler, IExternalInterface, the values at +0x84/+0x88 now). No check of the header load (G5.27).
    /// <paramref name="withRic"/> false is the offline test seam (no RIC: nothing is filtered, CB27).
    /// </summary>
    public EngineRobot? AddRobot(uint id, bool withRic = true)
    {
        bool alreadyExists;
        lock (_membershipGate)
        {
            alreadyExists=RobotEntries.ContainsKey(id);
            if (!alreadyExists && !_constructingIds.Add(id))
                throw new InvalidOperationException($"Robot {id} construction is already in progress");
        }
        if (alreadyExists) { _engine.EmitSourceLog(EngineLogLevel.Warning, null, "RobotManager.AddRobot", $"robot {id} already exists"); return Get(id); }
        // fidelity: M3-033
        // The engine's Robot constructor queues the connection-time NV reads; the RIC is the handshake path, so
        // the offline seam (withRic false) queues none.
        try
        {
            var r = new EngineRobot(_engine, queueConnectionReads: withRic,robotId:id);
            lock (_membershipGate)
            {
                RobotEntries.Add(id, r);
                RobotIds.Add(id);
                if (withRic) _rics.Add(id, new RobotInitialConnection(_engine, ExpectedVersion, ExpectedTime, r));
            }
            return r;
        }
        finally { lock (_membershipGate) _constructingIds.Remove(id); }
    }

    // fidelity: M1-030
    /// <summary>RM::ShouldFilterMessage (CB27, CC33): the RIC is looked up by robot id; with no RIC nothing is filtered.</summary>
    public bool ShouldFilterMessage(uint id, byte tag, bool robotToEngine)
    {
        RobotInitialConnection? ric;
        lock (_membershipGate) ric = _rics.GetValueOrDefault(id);
        return ric?.ShouldFilter(tag, robotToEngine) ?? false;
    }

    // fidelity: M5-055
    // RemoveRobots 0x0052F428..0x0052F472: destroy in tree-key order, then clear;
    // unlike RemoveRobot, shutdown has no disconnect broadcasts or device reconstruction.
    internal void RemoveRobots()
    {
        EngineRobot?[] robots;
        lock (_membershipGate) robots = RobotEntries.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
        // The host animation ticker can read membership while its destructor joins it.
        // As in RemoveRobot, never hold the membership lock across component teardown.
        foreach (var robot in robots)
            if (robot is not null) _engine.DestroyRobot(robot);
        lock (_membershipGate) { RobotEntries.Clear(); RobotIds.Clear(); _rics.Clear(); }
    }

    // fidelity: M1-015
    /// <summary>
    /// RemoveRobot(id, wasConnecting) (CB32, CB33, CC26): the result is 2 ConnectionRejected when the transport
    /// connect was never answered (RCD state 1) and 1 ConnectionFailure otherwise; if RIC::HandleDisconnect
    /// answered, OnRobotDisconnected, the RobotDisconnected broadcast and the $session_id clear are skipped,
    /// otherwise all three run. Either way the Robot is deleted and the map, id and RIC erased. No reconnect.
    /// T2–T9: the ordered Needs/Perf/DAS and lifetime interfaces run before membership cleanup;
    /// their higher-layer recipients remain explicit gaps in the cited ownership split.
    /// </summary>
    // fidelity: M1-044
    public void RemoveRobot(uint id, bool wasConnecting) => RemoveRobot(id, wasConnecting, RobotDisconnectReason.Unknown);

    internal void RemoveRobot(uint id, bool wasConnecting, RobotDisconnectReason reason)
    {
        EngineRobot? robot;
        RobotInitialConnection? ric;
        lock (_membershipGate)
        {
            if (!RobotEntries.TryGetValue(id, out robot))
            {
                _engine.EmitSourceLog(EngineLogLevel.Warning, null, "RobotManager.RemoveRobot", $"Robot {id} does not exist. Ignoring.");
                return;
            }
            ric = _rics.GetValueOrDefault(id);
        }
        _engine.EmitStackLog($"RobotManager.RemoveRobot: Removing robot with ID={id}");
        var result = wasConnecting ? RobotConnectionResult.ConnectionRejected : RobotConnectionResult.ConnectionFailure;
        bool answered = ric?.HandleDisconnect(result) ?? false;
        if (!answered)
        {
            // fidelity: M1-050
            _engine.NotifyExternalRobotDisconnected(id);
            _engine.RaiseRobotDisconnected(new RobotDisconnectedMessage(BitConverter.Int32BitsToSingle(0x00000000)) { Reason = reason });
            _engine.ClearGlobal("$session_id");
        }
        _engine.NotifyDisconnectServices();
        if (robot is not null) _engine.DestroyRobot(robot);
        // T9: erase map, first id only (List.Remove preserves survivor order), RIC,
        // then clear the telemetry globals. No component reset substitutes for Destroy.
        lock (_membershipGate)
        {
            RobotEntries.Remove(id);
            RobotIds.Remove(id);
            _rics.Remove(id);
        }
        _engine.ClearGlobal("$phys");
        _engine.ClearGlobal("$group");
        _engine.ClearAcquiredSerialNumber();
        // Existing host-reference cleanup is an unverified higher-layer candidate,
        // retained under the split records; it is not the native lifetime interface.
        if (robot is not null) robot.AnimationStreamingOpen = false;
        robot?.ClearFaceAlbum();
        _engine.RobotRemoved?.Invoke();
    }
}

// fidelity: M1-024, M1-025, M1-041, M1-042, M1-034, M15-014
/// <summary>
/// The engine for one robot: the game-message queue and the per-tick order (CD6..CD11), the connection manager,
/// MessageHandler, RobotManager and the firmware header load. Game messages are the calls on this class; they are
/// queued and dispatched synchronously at the start of the next tick (CD7).
/// </summary>
// fidelity: M1-061, M1-062
public sealed partial class CozmoEngine : IDisposable
{
    /// <summary>The only robot id the engine uses (B2: robot 1).</summary>
    public const uint RobotId = 1;

    // fidelity: M5-045
    // R45-1..R45-3: context+0x14, shared with the streamer and animation groups.
    internal Animation.EngineRandom ContextRandom { get; } = new();

    private readonly IEngineTransport _t;
    private readonly ConcurrentQueue<Action> _gameMessages = new();
    private readonly object _tickLock = new();
    private readonly Func<long> _nowNs;
    private readonly long _runStartNs;
    private EngineTickRunner? _runner;
    private bool _inTick;
    private bool _autoTick;
    private volatile bool _disposed;

    internal RobotConnectionManager Rcm { get; }
    internal MessageHandler Handler { get; }
    internal RobotManager Robots { get; }
    internal CozmoEngineOptions Options { get; }
    internal Behavior.FeatureGates? Features { get; set; }

    /// <summary>The engine clock (BaseStationTimer, CD9).</summary>
    public BaseStationTimer Timer { get; } = new();

    internal Action? RobotMapUpdate;
    // ---- the host's hooks (set by CozmoRobot)
    /// <summary>The stack's device handlers for one broadcast robot message, and whether a RobotState is handled (CD23).</summary>
    internal Action<RobotMessage, bool>? DeviceRoute;
    internal Action<EngineRobot,RobotMessage,bool>? DeviceRouteOwned;
    internal Action<RobotMessage>? TapFilterRoute;
    internal Action<RobotMessage>? CubeAccelRoute;
    internal Action<RobotMessage>? PickAndPlaceRoute;
    internal Action<RobotMessageId, string>? MessageDispatchObservedForTest;
    /// <summary>The public per-message event, raised last.</summary>
    internal Action<RobotMessage>? PublicRoute;
    /// <summary>Runs when Robot 1 is deleted (CB33), so the host can stop what belonged to it.</summary>
    internal Action? RobotRemoved;
    /// <summary>
    /// M15-014 (C2 rows 5-6): the serial-acquired edge. The mfgId tag-0xED callback raises it with mfgId word 0
    /// after the connection response; in the original the (unbuilt, M3-033) lab-assignment read precedes the
    /// needs connection, so it is raised at that point. The freeplay stack's NeedsManager subscriber is the
    /// needs connection (<c>RobotManager::ConnectRobotToNeedsManager</c> 0x0052FADC ->
    /// <c>NeedsManager::InitAfterSerialNumberAcquired</c>).
    /// </summary>
    internal Action<uint>? SerialNumberAcquired;
    /// <summary>M15-014: the serial from the last raised edge, so a stack created after the handshake can catch up.</summary>
    internal uint? AcquiredSerialNumber { get; private set; }
    /// <summary>
    /// M15-016 (J13): the ConnectToRobot game message's needs edge.
    /// <c>CozmoEngine::HandleMessage&lt;ConnectToRobot&gt;</c> 0x004ED018..0x004ED11C calls
    /// <c>NeedsManager::InitAfterConnection</c> at 0x004ED10E unconditionally after <c>AddRobot</c> (both the
    /// AddRobot-failed and the success path reach 0x004ED10A), before <c>DASPauseUploadingToServer(1)</c>.
    /// Raised from <see cref="ConnectToRobot"/> so the stack that owns the NeedsManager can subscribe.
    /// </summary>
    internal Action? ConnectToRobotHandled;
    /// <summary>The game side's reaction to a Success response (policy M1-042), run as a game message.</summary>
    internal Action? AfterSuccessDefaults;

    // fidelity: M4-011
    /// <summary>
    /// <c>Robot::SetPhysicalRobot(true)</c> 0x00513914 calls <c>BlockFilter::Init</c> 0x0061A1EC (0x0051391E..0x00513954),
    /// which loads the persistent block pool and asks for its five factory ids before any BlockPoolEnabledMessage.
    /// HandleFirmwareVersion is its only caller in the shipped engine (0x00536934..0x0053698E). The hook runs at that
    /// point, for a physical robot only; <see cref="CozmoRobot"/> keeps the stack's Init there rather than in the app
    /// defaults.
    /// </summary>
    internal Action? BlockFilterInit;
    /// <summary>Raised when a subscriber or handler threw (policy M1-034: isolated, and reported).</summary>
    internal Action<Exception>? Faulted;
    /// <summary>AnimationStreamer::Update, run by Robot::Update while synced and ready to stream (CD12, C15).</summary>
    internal Func<int>? AnimationStreamerUpdate;
    internal Action? AnimationAudioCallbacks;
    /// <summary>The VisionComponent's RobotConnectionResponse subscriber, run in its place in the Success broadcast (CD21, 1h). Its argument is the body hardware version (mfgId word 1, the engine Robot's +0x24).</summary>
    internal Action<int>? VisionConnected;
    // fidelity: M3-033, M3-034
    /// <summary>
    /// VisionComponent::Init's FaceAlbum/Enrollment reads (#3 0x184000, #4 0x183000). The reads are queued by
    /// the engine Robot constructor and complete after Gate A, i.e. after <c>CozmoRobot.ConnectAsync</c> returns;
    /// #4's terminal success raises this with the album (the engine's VC+0x2F4) and the enrollment. A
    /// VisionSystem built later subscribes and adopts it.
    /// </summary>
    internal event Action<byte[], byte[]>? ConnectionFaceAlbumLoaded;
    /// <summary>The FaceAlbum/Enrollment result once #4 completed, or null; a later subscriber adopts it.</summary>
    internal (byte[] Album, byte[] Enrollment)? ConnectionFaceAlbumResult { get; private set; }

    /// <summary>M3-034: raises <see cref="ConnectionFaceAlbumLoaded"/> and keeps the result for a later subscriber.</summary>
    internal void RaiseConnectionFaceAlbumLoaded(byte[] album, byte[] enrollment)
    {
        ConnectionFaceAlbumResult = (album, enrollment);
        if (ConnectionFaceAlbumLoaded is not { } handler) return;
        foreach (var t in handler.GetInvocationList()) Isolated(() => ((Action<byte[], byte[]>)t)(album, enrollment));
    }

    // fidelity: M15-014, M3-033
    /// <summary>
    /// The connection-time Needs read's completion (0x194000). The engine queues it from the mfgId handler
    /// (because this stack builds the NeedsManager after the handshake) and keeps the terminal result for a
    /// NeedsManager attached later; the event carries the result to one attached already. Mirrors
    /// <see cref="ConnectionFaceAlbumLoaded"/> / <see cref="ConnectionFaceAlbumResult"/>.
    /// </summary>
    internal event Action<NvResult>? ConnectionNeedsRead;
    /// <summary>The terminal Needs read result once it completed, or null; a later subscriber adopts it.</summary>
    internal NvResult? ConnectionNeedsResult { get; private set; }
    /// <summary>Whether the mfgId handler queued the connection Needs read; a NeedsManager adopts that read instead of queueing its own.</summary>
    internal bool ConnectionNeedsReadQueued { get; private set; }
    /// <summary>Bumped by every completion, so an adopter processes each read once.</summary>
    internal int ConnectionNeedsGeneration { get; private set; }

    // fidelity: M15-014, M3-033
    /// <summary>
    /// Queues the connection Needs read 0x194000 on the shared NV component and records that the engine owns it.
    /// Called from the mfgId handler after the lab read (0x0052E3B2), exactly once per mfgId.
    /// </summary>
    internal void QueueConnectionNeedsRead()
    {
        if (NvStorage is not { } nv) return;
        nv.Read(0x194000, r => RaiseConnectionNeedsRead(r));
        ConnectionNeedsReadQueued = true;
    }

    // fidelity: M15-014, M3-033
    /// <summary>M3-034: raises <see cref="ConnectionNeedsRead"/> and keeps the result for a later subscriber.</summary>
    internal void RaiseConnectionNeedsRead(NvResult r)
    {
        ConnectionNeedsResult = r;
        ConnectionNeedsGeneration++;
        if (ConnectionNeedsRead is not { } handler) return;
        foreach (var t in handler.GetInvocationList()) Isolated(() => ((Action<NvResult>)t)(r));
    }

    /// <summary>The robot-level NV storage owner (NVStorageComponent), set by CozmoRobot; one queue serves every read.</summary>
    internal NvStorageComponent? NvStorage { get; set; }
    /// <summary>RobotStateHistory::Clear, run by Robot::SyncTime (CD18).</summary>
    internal Action? RobotStateHistoryClear;

    // fidelity: M11-037
    /// <summary>
    /// <c>Robot::SetPhysicalRobot(bool)</c> 0x00513914 passes its argument on to <c>VisionComponent::SetPhysicalRobot</c> (0x0051397C), which writes the
    /// lift occluder points (M11-037). Raised by <see cref="EngineRobot"/>'s handling of the firmware version, with <c>json["sim"].isNull()</c>.
    /// </summary>
    internal event Action<bool>? PhysicalRobotSet;
    internal void RaisePhysicalRobotSet(bool physical) => PhysicalRobotSet?.Invoke(physical);
    /// <summary>UpdateFullRobotState's storage before the origin check (RS1: the robot clock), for a synced state.</summary>
    internal Action<RobotState>? StateStored;
    /// <summary>The M4 components Robot::Update runs after the animation streamer (CD2, CD12).</summary>
    internal Action? RobotComponentsUpdate;
    // fidelity: M4-023
    /// <summary><c>BlockTapFilterComponent::Update</c> as <c>Robot::Update</c> calls it (0x00513EA0..0x00513EA4), before <c>AIComponent::Update</c> (0x00513EA8).</summary>
    internal Action? BlockTapFilterUpdate;
    // fidelity: M8-011
    /// <summary>
    /// <c>AIComponent::Update</c> as <c>Robot::Update</c> calls it (0x00513ea8..0x00513eac), after the first-full-state gate (+0x34E, 0x00513C5C) and the
    /// <c>VisionComponent::UpdateAllResults</c> gate (0x00513C76), before <c>ActionList::Update</c> (0x005140BC) and, in the engine, before
    /// <c>BehaviorManager::Update</c> (0x00513EE6). The <c>AIComponent</c> is owned by <see cref="Behavior.FreeplayStack"/>, which sets this hook.
    /// </summary>
    internal Action? AIComponentUpdate;
    // fidelity: M8-011
    // Standalone FreeplayStack AIComponent ticks, run by EngineRobot.Update at the AIComponent::Update point (0x00513EAC). Mutated only through
    // InvokeEngineRequest and read only inside the engine tick, so both sides hold _tickLock.
    private readonly List<Action> _standaloneAIUpdates = new();
    internal void AddStandaloneAIUpdate(Action update) => InvokeEngineRequest(() => { _standaloneAIUpdates.Add(update); return 0; });
    internal void RemoveStandaloneAIUpdate(Action update) => InvokeEngineRequest(() => _standaloneAIUpdates.Remove(update));
    internal Action[] StandaloneAIUpdatesSnapshot() => _standaloneAIUpdates.Count == 0 ? Array.Empty<Action>() : _standaloneAIUpdates.ToArray();
    /// <summary>
    /// M4-019: <c>Robot::Update</c>'s charger-platform step (0x00513CD8..0x00513E2A), run by <see cref="EngineRobot.Update"/> after the first full state and the
    /// <c>UpdateAllResults</c> gate, ahead of <see cref="AIComponentUpdate"/>. The <c>VisionSystem</c> (the owner of the <c>BlockWorld</c> it reads) sets it.
    /// </summary>
    internal Action? ChargerPlatformUpdate;
    // fidelity: M3-032, M11-035
    /// <summary>
    /// The <c>VisionComponent::UpdateAllResults()</c> result as <c>Robot::Update</c> tests it (0x00513C76 <c>blx 0x4a7db0</c>; 0x00513C7C <c>cbz r6</c>): true is the non-zero
    /// result, after which <c>Robot::Update</c> warns and returns (0x00513C92..0x00513C9A).
    /// VisionSystem binds DrainPreparedResults to drain worker-prepared results and return the aggregate on the engine tick.
    /// Null means a detached/test composition and remains a visible wiring guard.
    /// </summary>
    internal Func<bool>? VisionUpdateAllResultsFailed;
    // fidelity: M11-059, M3-033
    /// <summary>
    /// The branch at 0x00650E3C that decides whether VisionComponent::Init goes on to queue the FaceAlbum/Enrollment reads (VisionSystem::Init's outcome and the
    /// album load-or-erase branch 0x00650FB4..0x0065108A). NativeVisionConstructor and the config selector own production admission;
    /// this optional override is used by tests only after successful Init and the NV selector.
    /// </summary>
    internal Func<bool>? FaceAlbumReadsGate;
    internal Func<EngineRobot, Vision.NativeVisionStageResult>? NativeVisionConstructor;
    internal Func<EngineRobot,int,bool>? NativeVisionAttemptCurrent;
    internal Func<EngineRobot,bool>? NativeVisionOwnerCurrent;
    internal Func<EngineRobot,int,bool>? NativeVisionComplete;
    internal Func<EngineRobot,string,int,bool>? NativeVisionFileTail;
    internal Func<EngineRobot,int,byte[],byte[],bool>? NativeVisionNvRestore;
    // fidelity: M1-024
    /// <summary>
    /// CD6..CD11: in engine state 3, after <c>UpdateRobotConnection</c> → <c>MessageHandler::ProcessMessages</c>
    /// and before <c>UpdateAllRobots</c> → <c>Robot::Update</c>, <c>CozmoEngine::Update</c> takes
    /// <c>BaseStationTimer::GetCurrentTimeInSeconds</c> and calls <c>NeedsManager::Update</c> with it
    /// (0x004ED632/0x004ED636 → r1, 0x004ED640 <c>blx</c>). The engine owns and initializes the NeedsManager and
    /// sets this hook; the argument is that same tick clock. The clock is the f32 at +0x10
    /// (<c>GetCurrentTimeInSeconds</c> 0x0084BCA8), so the hook takes a float (M1-024).
    /// </summary>
    internal Action<float>? NeedsUpdate;

    // fidelity: M4-019
    /// <summary>
    /// SC4d: <c>Robot::Delocalize</c> (0x00510A24) begins with <c>ClearCliffRunningStats</c> (0x00510A5A). This hook is
    /// the M4-019 part of the stack's Delocalize path, run by the constructor's Delocalize (M4-020
    /// <c>ConstructorDelocalize</c>, 0x00510324). The runtime Delocalize callers - the UFRS treads path
    /// (0x00512BA6) and the 101st frame mismatch (0x00512F82..0x00512F96) - run in VisionSystem (M11-019). Wired by CozmoRobot to <see cref="CozmoSensors.ClearCliffRunningStats"/>.
    /// </summary>
    internal Action? ConstructorMapCreated;
    internal Action? RobotDelocalized;

    // ---- the game-facing messages
    /// <summary>RobotConnectionResponse to the game (CB19); raised on the engine thread before the engine's own subscribers (CD17).</summary>
    public event Action<RobotConnectionResponse>? ConnectionResponse;
    /// <summary>RobotDisconnected to the game (CB33).</summary>
    public event Action<RobotDisconnectedMessage>? RobotDisconnected;
    /// <summary>RobotErrorPassThrough to the game (CC16).</summary>
    public event Action<RobotErrorPassThrough>? RobotErrorPassThrough;
    /// <summary>The engine's log: each line starts with its level (debug, info, warning, error).</summary>
    public event Action<string>? LogLine;
    /// <summary>
    /// Detached/test-host notification only: the live CozmoAnimations factory is bound before connection,
    /// and CC6 queues its native sleep compound NOW/retries0 (0x0052CE54..0x0052CE6A).
    /// </summary>
    public event Action? GoToSleepRequested;

    private readonly Action<string> _missingSink;

    internal CozmoEngine(IEngineTransport transport, CozmoEngineOptions? options, Func<long>? nowNs = null, bool productionHost = false)
    {
        _t = transport;
        Options = options ?? new CozmoEngineOptions();
        _needsDeviceDirectory = Options.NeedsDeviceDirectory ?? (productionHost ? Path.Combine(Options.FilesPath, "nurture") : null);
        Features = Options.ResourcesPath is { } featuresRoot ? Behavior.FeatureGates.Load(featuresRoot) : null;
        // fidelity: M3-052, M3-053
        _logDisplay.Configure(DasLogDisplay.ShippedConfiguration(), line => EmitStackLog(line.Line));
        VerboseLogDisplay = Options.VerboseLogDisplay;
        _nowNs = nowNs ?? EngineTickRunner.HostNowNs;
        // Every MISSING report (SteppedBehavior.ReportMissing, once per process per message) reaches this engine's log, so a handoff to an unbuilt record is visible
        // in production. The event add/remove is atomic and the callback may run on any thread: Log invokes the LogLine subscribers as for any engine line.
        _missingSink = line => { if (!_disposed) Log(line); };
        Behavior.SteppedBehavior.MissingReported += _missingSink;
        StackDiagnostics.Reported += _missingSink;
        _runStartNs = _nowNs();
        Rcm = new RobotConnectionManager(this, transport);
        Handler = new MessageHandler(this, Rcm);
        Robots = new RobotManager(this);
        InitAnnouncementOutput();
        // fidelity: M1-024
        // R40/B20: the transport's receiver is RobotConnectionData.
        _t.Received += Rcm.Rcd.ReceiveData;
        Rcm.Rcd.Queued = Kick;
        InitAnimationTransfer(); // fidelity: M5-059 — construction after DeviceDataManager, 0x004EB2CE.
        CaptureNativeNeedsConstructorTimes(); // two NeedsState ctor samples precede Lab.Init
        Experiments = new CozmoExperiments(this);
        NativeInitRecipients.UiInit=InitializeHostUiProcessing;
        // Checked native gates validate supplied host config; unread UI/core joins do not disable host startup.
        // Fail construction clearly and release constructor-owned subscriptions on a bad host input.
        try { InitCheckedHostConfig(); }
        catch { Dispose(); throw; }
        if(!UiMessageProcessingEnabled)InitializeHostUiProcessing(null);
        InitAppAudioInput(); // UI Init precedes InitInternal's audio registration (4EC84C before4EC970).
        // M1-054: config owners -> experiments -> manager. Higher-layer leaves keep their records.
        var dasConfig = RobotManager.ReadDasEventConfig(Options.ResourcesPath, this);
        LoadVisionConfiguration();
        Experiments.LoadRobotConfig();
        Experiments.InitBeforeNeeds(InitializeNeedsOwner);
        Robots.InitCheckedDasTail(dasConfig, _nowNs);
        EmitSourceLog(EngineLogLevel.Info,null,"CozmoEngine.Init.Version","1");
        EmitSourceLog(EngineLogLevel.Event,null,"cozmo_engine.init.build_configuration","SHIPPING");
        // M1-029: header load follows the manager event; it does not gate engine loading.
        if (Options.ResourcesPath is { } res) FirmwareHeaderLoader = FirmwareHeader.LoadAsync(FirmwareHeader.PathUnder(res), Robots.ParseFirmwareHeader, Log);
        else EmitStackLog("warning: FirmwareUpdater.LoadFirmwareFile: no ResourcesPath supplied; firmware header not loaded (M1-029 G5.31)");
    }

    // ------------------------------------------------------------------ running

    // Test-only ordering hook: pauses the real runner before its first tick; supplies no engine result.
    internal Action? BeforeFirstProductionTickForTest;
    /// <summary>B24/B12: production. The transport is started (RCM::Init's StartClient) and the 60 ms engine thread runs.</summary>
    internal void StartProduction(uint randomSeed = 0, Func<uint>? entropy = null)
    {
        StartEngineRandom(randomSeed, entropy);
        StartRuntimeAudio();
        StartHostEngine();
        _t.Start();
        _runner = new EngineTickRunner(_nowNs, EngineTickRunner.HostSleepNs, now=>
        {
            Interlocked.Exchange(ref BeforeFirstProductionTickForTest,null)?.Invoke();
            return TickAt(now);
        }, Log, (level, channel, key, message) => EmitSourceLog(level, channel, key, message));
        _runner.Start("cozmo-engine");
        DrainAppDelivery();
    }

    /// <summary>
    /// The offline test seam: no engine thread. With <paramref name="autoTick"/>, every arrival and every game
    /// message runs engine ticks on the calling thread until nothing is pending, so a replayed datagram reaches the
    /// handlers before the call that fed it returns.
    /// </summary>
    internal void StartOffline(bool autoTick, uint randomSeed = 0, Func<uint>? entropy = null, bool startReady = true)
    {
        IsOfflineEngine=true;
        StartEngineRandom(randomSeed, entropy);
        _autoTick = autoTick;
        if (RuntimeAudioSinkForTest is not null) StartRuntimeAudio();
        if(startReady) { _engineState=3;_hostReady=true; } // Explicit pre-initialized offline fixture, not production readiness.
        else StartHostEngine();
        DrainAppDelivery();
    }

    // fidelity: M5-045
    // fidelity: M5-048 (the app input: random_seed 0, supplied here at engine start)
    // R45-5: StartEngine reseeds before the started guard. The host replaces the app input (which is zero).
    // fidelity: M3-055 — host startup enters the libDAS control seam before starting the engine.
    private void StartEngineRandom(uint randomSeed = 0, Func<uint>? entropy = null)
    {
        StartDasControl();
        uint effective = ContextRandom.SetSeed(randomSeed, entropy);
        EmitSourceLog(EngineLogLevel.Event, null, "app.random_seed",
            effective.ToString(System.Globalization.CultureInfo.InvariantCulture),
            new Dictionary<string, string> { ["$data"] = "CozmoContext" }); // sEventF("%u"), 0x0082F914.
    }

    /// <summary>Whether the 60 ms engine thread runs (production), rather than one of the offline seams.</summary>
    internal bool IsProduction => _runner is not null;

    /// <summary>
    /// The offline test seam's starting state (see <see cref="CozmoRobot.CreateOffline"/>): RCD state 1 on
    /// <paramref name="peer"/>, whose connection the offline transport already has; Robot 1 without a RIC, time
    /// synced, ready to stream, first full state handled and streaming open. Not a production path.
    /// </summary>
    internal void InitOfflineLink(IPEndPoint peer)
    {
        Rcm.Rcd.Address = peer;
        Rcm.Rcd.State = 1;
        var r = Robots.AddRobot(RobotId, withRic: false)!;
        r.TimeSynced = true;
        r.ReadyToStream = true;
        r.FirstFullStateHandled = true;
        r.AnimationStreamingOpen = true;
        r.OfflineSeamAcceptsAnyOrigin = true;
    }

    /// <summary>One engine tick now, on the calling thread (the offline seam; tests).</summary>
    internal void Tick() => TickAt(_nowNs() - _runStartNs);
    internal Thread? FirmwareHeaderLoader { get; }
    internal event Action? TickCompleted;

    private void Kick()
    {
        if (!_autoTick || _disposed) return;
        lock (_tickLock)
        {
            if (_inTick) return;          // the running tick drains it (or the loop below runs another)
            do TickAt(_nowNs() - _runStartNs);
            while (!_disposed && (Rcm.Rcd.HasArrivals || !_gameMessages.IsEmpty));
        }
        DrainAppDelivery(); // The outer offline tick lock has also been released.
    }

    // fidelity: M1-024
    /// <summary>
    /// CozmoEngine::Update for one tick (CD6..CD11), state 3 (Running) only:
    ///  1. UiMessageHandler::Update: the queued game messages are dispatched synchronously (CD7);
    ///  2. BaseStationTimer::UpdateTime (CD8, CD9);
    ///  3. UpdateRobotConnection → MessageHandler::ProcessMessages: every robot-message handler runs here (CD10);
    ///  4. NeedsManager::Update on this tick's BaseStationTimer seconds (CD10/CC10, 0x004ED632..0x004ED640);
    ///  5. UpdateAllRobots → Robot::Update (CD11).
    ///  6. UpdateLatencyInfo (M1-061); the audio-controller tail remains M6's. Startup states 0/1/2 are handled before state3; firmware update is unsupported.
    /// </summary>
    private int TickAt(long elapsedNs)
    {
        try{return TickAtCore(elapsedNs);}
        finally{DrainAppDelivery();}
    }
    private int TickAtCore(long elapsedNs)
    {
        using var poseLogs=Vision.Pose3d.UseSourceLog((level,channel,key,text)=>EmitSourceLog(level,channel,key,text),Das.ForceFlushNow);
        lock (_tickLock)
        {
            _inTick = true;
            try
            {
                Handler.ResetReceivedPacketCount();
                while (UiMessageProcessingEnabled && _gameMessages.TryDequeue(out var g)) Isolated(g);
                // fidelity: M1-055
                if (UpdateCheckedNonConfigLoading())
                {
                    PublishLoadingProgress(); // 0x004ED612: every state2 tick, including the completion tick.
                    return 0;
                }
                if(_engineState==1)
                {
                    // M1-058: one connected C# host; desired count zero, but count must be nonzero.
                    if(HasDesiredHostDevice())
                    {
                        // M1-056: SupportInfo is not supported, operator2026-10-17.
                        SetEngineState(2);
                    }
                    return 0; // No loading or robot work on this transition tick.
                }
                if(_engineState!=3 || StartupFailed)return 0;
                Timer.UpdateTime(elapsedNs);
                Handler.ProcessMessages();
                UpdateHostNeeds(); // M15-112: supply app refill/pause inputs only after the stored copies resolve.
                // fidelity: M1-024
                // CozmoEngine::Update state 3 calls NeedsManager::Update between ProcessMessages and
                // UpdateAllRobots, on BaseStationTimer::GetCurrentTimeInSeconds (0x004ED632..0x004ED640).
                if (NeedsUpdate is { } needs) Isolated(() => needs(Timer.SecondsF));
                if (Robots.Get(RobotId) is { } r)
                {
                    r.Update();
                    // fidelity: M1-053
                    PublishRobotState(r); // UpdateAllRobots, 0x0052F6E4..0x0052F716.
                }
                UpdateLatencyInfo(); // M1-061, once per eligible state-3 tick after all robots.
                if (AnimationAudioCallbacks is { } audioCallbacks) Isolated(audioCallbacks); // 0x004ED6C4 -> 0x008D2928
            }
            finally { _inTick = false; }
        }
        TickCompleted?.Invoke();
        return 0;
    }

    private void Post(Action gameMessage)
    {
        _gameMessages.Enqueue(gameMessage);
        Kick();
    }

    // ------------------------------------------------------------------ game messages

    // fidelity: M1-025, M1-001
    /// <summary>
    /// The ConnectToRobot game message (B1, B2, CB1..CB6): if robot 1 exists, "Robot already connected" and nothing
    /// else (CB36). Otherwise AddRobotConnection (port 5552 simulated, else 5551, CB3; RCM::Connect, CB4) and then
    /// AddRobot(1) at once, before any transport exchange; "Connected to robot!" is logged; nothing goes to the game.
    /// The needs edge <see cref="ConnectToRobotHandled"/> is raised after AddRobot in both the failed and the
    /// success path (M15-016, J13).
    /// </summary>
    public void ConnectToRobot(IPAddress ip, bool isSimulated = false)
    {
        // fidelity: M1-057 - G2E ReadAnimationFile (0xB1) and RequestAvailableAnimations/Groups (0xB2/0xB3) have no handler
        // here: the app never sends them and SDK mode is not supported (COMPATIBILITY_POLICY, unreachable).
        // fidelity: M2-021 — app load timing does not gate this native ConnectToRobot handler.
        // 0x004ED020..0x004ED07C and AddRobot 0x004ED1E0..0x004ED1F2 have no load check.
        Post(() =>
    {
        if (Robots.RobotExists(RobotId)) { EmitStackLog("info: Robot already connected"); return; }
        Rcm.Connect(ip, isSimulated);
        if (Robots.AddRobot(RobotId) is null) EmitStackLog("error: CozmoEngine.AddRobot failed");
        else EmitStackLog("info: Connected to robot!");
        // fidelity: M15-016
        // J13: both the AddRobot-failed and the success path reach 0x004ED10A, so the needs edge is raised
        // unconditionally here; the already-connected branch above returns without it. DASPauseUploadingToServer(1)
        // follows this edge through the libDAS control endpoint.
        var handled = ConnectToRobotHandled;
        if (handled is not null) foreach (var t in handled.GetInvocationList()) Isolated((Action)t);
        Das.Pause(true); // fidelity: M3-055 — 0x004ED114, after the needs edge at0x004ED10A.
    });
    }

    // fidelity: M2-021 — retained host input; the app's load timing is not a construction/connect rejection.
    internal Action<EngineRobot>? InitializeRobotReactions;
    internal IReadOnlyList<Behavior.ReactionMapEntry> HostReactionMap { get; private set; } = Array.Empty<Behavior.ReactionMapEntry>();
    internal bool HostBehaviorMapLoaded { get; private set; }
    internal IReadOnlyDictionary<Behavior.BehaviorID,System.Text.Json.JsonElement>? HostBehaviorMap { get; private set; }
    internal void LoadHostBehaviorMap()
    {
        HostBehaviorMap = Options.ResourcesPath is { } resources
            ? Behavior.BehaviorConfigLoader.LoadResources(resources, EmitStackLog, (level,channel,key,text)=>EmitSourceLog(level,channel,key,text))
            : new Dictionary<Behavior.BehaviorID,System.Text.Json.JsonElement>(); // Null ResourcesPath is supported: no resource load to await.
        // RobotDataLoader 0x0051F45E -> 0x00520C2E retains the parsed map at +0x130 before Robot construction.
        if (Options.ResourcesPath is { } root)
        {
            try { HostReactionMap = Behavior.ReactionTriggerMap.LoadFromFile(Path.Combine(root, Behavior.ReactionTriggerMap.RelativePath)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException or InvalidOperationException)
            {
                EmitSourceLog(EngineLogLevel.Error, null, "RobotDataLoader.ReactionTriggerMap",
                    $"Failed to read '{Behavior.ReactionTriggerMap.RelativePath}'"); // 0x00520C54.
                EmitStackLog(error.Message);
                EngineErrorState.StoreAndMaybeBreak(); // 0x00520C8A; the retained map stays empty.
            }
        }
        HostBehaviorMapLoaded = true;
    }
    internal Action<EngineRobot>? BindCubeMessageOwners;

    // fidelity: M1-051, M1-052
    // SDK mode is not supported (AGENTS.md "Scope: the app boundary"): it is never entered here, so the engine's SDK
    // entry/state writers (M1-051) and SDK connection callbacks (M1-052) are unreachable. The robot-side ExitSdkMode
    // path (M1-025) stays exact.
    // fidelity: M1-025
    /// <summary>
    /// This stack's disconnect request: DisconnectCurrent on the engine thread (B33, CC29). The type 3 is queued on
    /// the transport and one OnDisconnected marker is handled in the same tick's UpdateRobotConnection (CC30).
    /// The original's game-message callers are ExitSdkMode (CC22) and the idle timeout (CC9); this API stands in for them.
    /// </summary>
    public void DisconnectCurrent() => Post(() => Rcm.DisconnectCurrent());

    // fidelity: M1-031
    /// <summary>StartIdleTimeout (game tag 83, CC1..CC3); handled by Robot 1's idle component if it exists.</summary>
    public void StartIdleTimeout(float faceOffTimeS, float disconnectTimeS)
        => Post(() => Robots.Get(RobotId)?.Idle.Start(faceOffTimeS, disconnectTimeS));

    // fidelity: M1-031
    /// <summary>CancelIdleTimeout (game tag 84, CC5).</summary>
    public void CancelIdleTimeout() => Post(() => Robots.Get(RobotId)?.DeliverCancelIdleTimeout());

    // fidelity: M1-025
    /// <summary>SetRobotDisconnectReason (game tag 88, B35, CC19): writes the reason byte (DAS only, CC20).</summary>
    public void SetRobotDisconnectReason(RobotDisconnectReason reason) => Post(() => Rcm.Reason = reason);

    // fidelity: M1-042
    /// <summary>
    /// SetRobotVolume (policy M1-042; CD27): the engine sends SetAudioVolume {u16 vol × 65535}; see <see cref="AudioVolumeLevel"/>.
    /// </summary>
    public void SetRobotVolume(float volume) => Post(() => SendRobotVolume(volume));

    internal void SendRobotVolume(float volume) => SendMessage(new SetAudioVolume { Level = AudioVolumeLevel(volume) });

    // fidelity: M1-042
    /// <summary>
    /// CD27's conversion (0x0059A22A..0x0059A244, batch 3 verifier reading): vmul.f32 by 65535.0f (literal at
    /// 0x0059A2B0), vcvt.u32.f32 — truncating toward zero, saturating to [0, 2^32 − 1], NaN → 0 — then strh, which
    /// stores the low 16 bits. So 1.0 → 0xFFFF and 1.5 → 98302 → 0x7FFE.
    /// </summary>
    internal static ushort AudioVolumeLevel(float volume)
    {
        float p = volume * 65535.0f;
        uint u;
        if (float.IsNaN(p) || p <= 0f) u = 0;
        else if (p >= 4294967296.0f) u = uint.MaxValue;
        else u = (uint)p;
        return (ushort)(u & 0xFFFF);
    }

    /// <summary>Runs <paramref name="gameMessage"/> as a game message at the start of the next tick (CD7).</summary>
    internal void PostGameMessage(Action gameMessage) => Post(gameMessage);

    // A vision/frame callback can hold a gate ordered after _tickLock. Queue immediately,
    // but never synchronously acquire _tickLock on that thread.
    internal void PostGameMessageFromVisionGate(Action gameMessage)
    {
        _gameMessages.Enqueue(gameMessage);
        if (_autoTick && !_disposed) _ = Task.Run(Kick);
    }

    // M3-021: public camera requests join the same engine-thread queue as native game inputs.
    // Keep the synchronous host result, without waiting on the engine thread itself.
    internal T InvokeCameraRequest<T>(Func<T> request)
        => InvokeEngineRequest(request);

    // Synchronous host execution ownership: no queue post or synthetic tick. A caller already on
    // this owner may reenter it; an off-owner caller must not wait while holding the world frame gate.
    internal Action? SynchronousOwnerWaitingForTest;
    internal IDisposable EnterSynchronousOwner()
    {
        if (!Monitor.IsEntered(_tickLock) && DelocalizationWorld is { } world && Monitor.IsEntered(world.FrameGate))
            throw new InvalidOperationException("A synchronous engine owner cannot be entered while the caller holds BlockWorld.FrameGate.");
        if (!Monitor.IsEntered(_tickLock)) SynchronousOwnerWaitingForTest?.Invoke();
        Monitor.Enter(_tickLock);
        return new SynchronousOwnerLease(_tickLock);
    }
    private sealed class SynchronousOwnerLease(object gate) : IDisposable
    {
        private object? _held = gate;
        public void Dispose() { var held = Interlocked.Exchange(ref _held, null); if (held is not null) Monitor.Exit(held); }
    }

    // fidelity: M4-018, M4-051 — game-facing light commands share the same native engine-thread ingress.
    internal T InvokeEngineRequest<T>(Func<T> request)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(_runner is null || _runner.IsCurrentThread || Monitor.IsEntered(_tickLock))
        {
            lock(_tickLock)return request(); // Before startup / manually ticked units have no competing engine worker.
        }
        if(DelocalizationWorld is {} world&&Monitor.IsEntered(world.FrameGate))
            throw new InvalidOperationException("A synchronous engine request cannot be posted while the caller holds BlockWorld.FrameGate. Deliver public callbacks after leaving the frame window.");
        var done=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(()=>{try{done.TrySetResult(request());}catch(Exception ex){done.TrySetException(ex);}});
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    // ------------------------------------------------------------------ robot → engine

    // fidelity: M4-020, M3-013, M3-023, M3-026, M4-017
    /// <summary>
    /// The robot send of every EngineToRobot message in the stack except the connection handshake's own (RobotInitialConnection's GetManufacturingInfo,
    /// which is a MessageHandler send, not a Robot one): CozmoRobot.SendMessage, SendRobotVolume (0x0059A256), the TracePrinter sends (0x0053D430, 0x0053D342), the
    /// body radio mode (0x00512B46) and the components' sends come through here or <see cref="EngineRobot.SendChecked"/>, except the path segments (<see cref="SendToHandler"/>). The engine routes them through
    /// Robot::SendMessage (PLT 0x004A5368; blx sites 0x0057BFAA, 0x00658314, 0x0064539E, 0x00632380), which sends through
    /// MessageHandler::SendMessage (B28, CB29) and warns "Robot %d failed to send a message type %s" on failure
    /// (0x005134F4/0x0051356C). True when the message was handed to the transport. With no EngineRobot there is no
    /// Robot::SendMessage to run, so only the handler's send happens.
    /// </summary>
    public bool SendMessage(RobotMessage m)
    {
        bool sent = Robot is { } r ? r.SendChecked(m) : Handler.SendMessage(m);
        if (sent)
        {
            // Host-only observation of accepted wire sends. Do not keep native component state alive:
            // the per-robot VisionComponent and BodyLightComponent reset on removal as before.
            if (m is EnableColorImages color) LastSentColorImages = color.Enable;
            else if (m is SetHeadlight light) LastSentHeadlight = light.Enable;
        }
        return sent;
    }

    internal bool? LastSentColorImages { get; private set; }
    internal bool? LastSentHeadlight { get; private set; }

    // fidelity: M3-047
    /// <summary>
    /// A send straight to the MessageHandler, with no Robot::SendMessage warning: the engine's PathDolerOuter::Dole sends each path
    /// segment through the handler's virtual SendMessage (PointTurn 0x00507F9E, Line 0x00507FF0, Arc 0x00508046; r3 = 1, [sp] = 0).
    /// </summary>
    internal bool SendToHandler(RobotMessage m) => Handler.SendMessage(m);

    /// <summary>RCD state: 0 none, 1 connecting, 2 connected (B21, B23).</summary>
    public int ConnectionState => Rcm.Rcd.State;
    /// <summary>The robot address (RCD+0x30): set by ConnectToRobot, reset to unset (null) by RCD::Clear when a disconnect is handled (CC23).</summary>
    public IPEndPoint? RobotAddressInUse => Rcm.Rcd.Address;
    public RobotDisconnectReason DisconnectReason => Rcm.Reason;
    /// <summary>Robot 1, or null when there is none (B2, CB33).</summary>
    public EngineRobot? Robot => Robots.Get(RobotId);
    /// <summary>The firmware version and time from the header (RobotManager+0x84/+0x88; 0 until loaded, G5.15, G5.31).</summary>
    public uint ExpectedFirmwareVersion => Robots.ExpectedVersion;
    public uint ExpectedFirmwareTime => Robots.ExpectedTime;
    /// <summary>The RobotInitialConnection's +0x2D: whether the robot has been validated (null when there is no RIC).</summary>
    public bool? RobotValidated => Robots.Ric?.Validated;
    /// <summary>Whether the animation streamer ran in the last Robot::Update (CD12).</summary>
    public bool AnimationStreamingOpen => Robots.Get(RobotId)?.AnimationStreamingOpen ?? false;

    // fidelity: M1-024, M1-041, M1-028, M1-034
    /// <summary>
    /// MessageHandler's Broadcast (CC36) to the engine's subscribers of the tag, in the stack's order: the Robot's
    /// per-tag signal in native registration order (including component/action/RIC subscriptions), then
    /// the public host endpoint. Each native subscriber is isolated (policy M1-034).
    /// </summary>
    internal void Broadcast(RobotMessage m)
    {
        var robot = Robots.Get(RobotId);
        // fidelity: M1-046
        robot?.DeliverMessage(m);
        // All native subscribers, including the RIC, are on the robot's per-tag signal.
        // fidelity: M2-020 — native wildcard ID is 0x101CF (0x0069D004..0x0069D00E).
        // The lookup after the own-robot signal (0x0069DE66..0x0069DE74) always misses: no registration uses it.
        // ProcessMessages supplies the only constructed robot ID, 1. The all-signals branch is unreachable,
        // so it is deliberately not implemented. The host endpoint follows synchronous native delivery.
        if (PublicRoute is { } p) Isolated(() => p(m));
    }

    // fidelity: M1-041, M1-042, M1-028
    /// <summary>
    /// The response's broadcast (CB21, CD17): app enqueue first, then engine subscribers synchronously in their
    /// subscription order. On Success: RobotEventHandler (Robot::SyncTime, then the NV on-idle callback that sets
    /// ready to stream, CB22, CD18, CD20), VisionComponent (CD21, 1h: the NV CameraCalib read queued, then
    /// SetCameraParams; <see cref="CameraSettings.OnRobotConnected"/>), TracePrinter (CD22). Policy M1-042 then queues
    /// the app's own reaction (stored volume, block pool) as a game message.
    /// </summary>
    internal void BroadcastConnectionResponse(RobotConnectionResponse resp)
    {
        var host=CaptureAppEvent(ConnectionResponse,resp);
        QueueAppDelivery(()=>
        {
            if(resp.Result==RobotConnectionResult.Success&&!_requestedInitialBlockPool)
            {
                _requestedInitialBlockPool=true;
                if(RequestInitialBlockPool is {} request)RunIsolated(request);
                else Behavior.SteppedBehavior.ReportMissing("M1-042 GetBlockPool 0x00619F00: app input has no bound BlockFilter owner");
            }
            host?.Invoke();
        });
        if (resp.Result != RobotConnectionResult.Success) return;
        if (Robots.Get(RobotId) is not { } robot) return;
        Isolated(() =>
        {
            robot.SyncTime();
            EmitSourceLog(EngineLogLevel.Info, null, "RobotEventHandler.HandleRobotConnectionResponse.SendingSyncTime", ""); // 0x005289EC, after SyncTime at 0x005289D2
            EmitSourceLog(EngineLogLevel.Info, null, "RobotEventHandler.HandleRobotConnectionResponse.QueueingSetReadyToStreamAnims", ""); // 0x00528A34
            robot.NvOnIdle(() =>
            {
                if (robot.Lifetime.Destroying || robot.VisionNvTailUnavailable)
                {
                    if (robot.VisionNvTailUnavailable)
                        Behavior.SteppedBehavior.ReportMissing("M11-059 ready-to-stream waits for the unresolved ordered vision NV tail");
                    return;
                }
                robot.ReadyToStream = true;
                EmitSourceLog(EngineLogLevel.Info, null, "RobotEventHandler.HandleRobotConnectionResponse.SettingReadyToStreamAnims", ""); // 0x0052C3B6, after +0x2A store at 0x0052C3A6
            });
        });
        // fidelity: M3-019, M3-022
        if (VisionConnected is { } vision) Isolated(() => vision(resp.BodyHWVersion));
        Isolated(robot.TracePrinterOnConnected);
        // fidelity: M1-042
        if (AfterSuccessDefaults is { } defaults) Post(defaults);
    }

    internal void RaiseRobotDisconnected(RobotDisconnectedMessage m) => QueueAppEvent(RobotDisconnected,m);
    internal void RaiseRobotErrorPassThrough(RobotErrorPassThrough m) => QueueAppEvent(RobotErrorPassThrough,m);

    // fidelity: M15-014
    /// <summary>
    /// M15-014 (C2 rows 5-6): the mfgId callback's serial edge. It records the serial for a later subscriber
    /// and raises <see cref="SerialNumberAcquired"/>. The needs connection runs as that subscriber, after
    /// <c>SendConnectionResponse(Success)</c> has delivered synchronously (C2 row 8).
    /// </summary>
    internal void RaiseSerialNumberAcquired(uint serial)
    {
        AcquiredSerialNumber = serial;
        FanOut(SerialNumberAcquired, serial);
    }

    // fidelity: M15-014, M3-034
    /// <summary>
    /// M15-014: end the serial edge on a robot removal, so a stack created after a reconnect does not catch up
    /// on the previous robot's serial. The next mfgId raises <see cref="SerialNumberAcquired"/> again. The
    /// connection Needs read and its buffered result belong to the removed robot too, so they are cleared with
    /// the serial (the engine destroys the Robot and its components on removal).
    /// M3-034: the FaceAlbum/Enrollment result also belongs to the removed robot. The engine destroys the
    /// VisionComponent with the Robot (0x0051116C, ~VisionComponent 0x0065258E), freeing VC+0x2F4/VC+0x300, so a
    /// VisionSystem built after a reconnect must not adopt the old album. <see cref="EngineRobot"/> clears its
    /// own album bytes as the read's sink.
    /// </summary>
    internal void ClearAcquiredSerialNumber()
    {
        AcquiredSerialNumber = null;
        ConnectionNeedsResult = null;
        ConnectionNeedsReadQueued = false;
        ConnectionFaceAlbumResult = null;
    }

    // fidelity: M1-045
    internal void QueueGoToSleep(EngineRobot robot)
    {
        // 0x0052CE54..0x0052CE6A uses the idle component's own robot and ActionList (+0x250).
        if (robot.Lifetime.Destroying || !ReferenceEquals(Robot, robot)) return;
        if (CreateGoToSleepSequence is { } factory)
        {
            var action = factory(robot);
            if (action is not null)
            {
                _ = robot.ActionList.QueueActionGuardedNow(action, 0,
                    () => !robot.Lifetime.Destroying && ReferenceEquals(Robot, robot));
                return;
            }
            // The test factory can decline construction. There is no native null-action input here.
        }
        else EmitStackLog("warning: GoToSleepRequested raised without an attached sleep factory");
        var h = GoToSleepRequested;
        if (h is null) return;
        var subscribers=h.GetInvocationList();
        QueueAppDelivery(()=>{foreach(Action subscriber in subscribers)RunIsolated(subscriber);});
    }

    private void DisplayLogLine(string line)
    {
        var h = LogLine;
        if (h is null) return;
        foreach (var t in h.GetInvocationList())
        {
            try { ((Action<string>)t)(line); } catch (Exception e) { ReportFault(e); }
        }
    }

    /// <summary>Runs a host hook isolated (policy M1-034).</summary>
    internal void RunIsolated(Action a) => Isolated(a);

    // fidelity: M1-034
    private void FanOut<T>(Action<T>? handler, T arg)
    {
        if (handler is null) return;
        foreach (var t in handler.GetInvocationList()) Isolated(() => ((Action<T>)t)(arg));
    }

    // fidelity: M1-034
    /// <summary>Policy M1-034: a handler that throws is reported and the rest of the dispatch goes on.</summary>
    private void Isolated(Action a)
    {
        try { a(); }
        catch (Exception e) { ReportFault(e); }
    }

    private void ReportFault(Exception e)
    {
        _isolatedFaultProbe?.Invoke(e);
        try { Faulted?.Invoke(e); }
        catch (Exception subscriberError) { _isolatedFaultProbe?.Invoke(subscriberError); }
    }

    private readonly Action<Exception>? _isolatedFaultProbe = IsolatedFaultProbe.Capture?.Invoke();

    // fidelity: M5-022
    /// <summary>
    /// Stops the 60 ms engine thread and waits for it (a production engine; the test seams have none), so no Robot::Update
    /// runs after it: ~Robot's AbortAll runs on the engine thread with no Update after it (M5 A37).
    /// </summary>
    internal void StopTick() => _runner?.Stop();

    // fidelity: M5-055, M5-056
    internal Action? DestroyDataLoader;
    internal Action<string>? DestructionObserved; // internal order observer; no production behavior.
    internal UiSubscriptionHub AnimationMessages { get; } = new();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Das.DisableNetwork(4); // fidelity: M3-055 — cozmo_shutdown0x006668E2.
        Das.Dispose(); // join the stand-in worker before releasing host callback recipients.
        Behavior.SteppedBehavior.MissingReported -= _missingSink;
        StackDiagnostics.Reported -= _missingSink;
        _runner?.Stop();
        _t.Received -= Rcm.Rcd.ReceiveData;
        // fidelity: M5-059, M5-061, M5-064 — quiet members before context; 0x004EC6C0..0x004EC6CC. The excluded
        // F7/E0/DB/DC..DF subscriptions (never sent by the stack, M5-061) are released here.
        DestroyAnimationTransferMembers();
        // Context +0x34 precedes UiMessageHandler +0x30 (0x004EC6F8..0x004EC710).
        Robots.RemoveRobots();
        DestructionObserved?.Invoke("robots");
        DestroyDataLoader?.Invoke(); // context +0x1C, after RobotManager: abort then join.
        StopStartupLoading();
        DestructionObserved?.Invoke("loader");
        DisposeAppAudioInput();
        RuntimeWwiseAudio?.Retire();
        RuntimeWwiseAudio = null;
        ClearAppDelivery();
        Experiments?.RetireLab(); // context-owned Lab subscriber, not Robot lifetime.
        NativeLocalNotifications?.Dispose(); // context-owned D4/D5/D6 subscriptions
        AnimationMessages.Dispose(); // G2E map, then E2G map (0x0066016E..0x00660184).
        _backupUnlockHandle?.Dispose(); // expired context signal; no callback.
        DestructionObserved?.Invoke("hub");
    }
}
