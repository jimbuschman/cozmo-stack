using System.Buffers.Binary;
using Cozmo.Robot.Behavior;

namespace Cozmo.Robot.Emulation;

/// <summary>
/// Single-owner native Wwise voice session with an OpenSL buffer queue. The caller supplies clock
/// advances and platform consumption; this owner does not set real-time pacing or robot framing.
/// A session accepts one post, and callers must drain its bounded 512-frame capture queue.
/// </summary>
internal sealed class NativeWwiseVoiceHost : IDisposable
{
    private readonly ArmMachine _m;
    private readonly uint _base;
    private readonly Dictionary<uint, int> _semaphores = new();
    private readonly Dictionary<uint, (uint Entry, uint Owner)> _workers = new();
    private uint _nextWorker;
    private uint _clock;
    private readonly List<float[]> _frames = new();
    private readonly uint _interface;
    private readonly NativeOpenSlBridge _openSl;
    private readonly NativeWwiseArchiveIo? _archiveIo;
    private uint _device, _deviceId;
    private readonly uint? _fixedSeed;
    private readonly bool _shared;
    private readonly bool _musicEnabled;
    private uint _musicConductor;
    private long _musicNowMilliseconds;
    private readonly Dictionary<uint, (uint Playing, uint Event)> _sharedEvents = new();
    private uint _sharedCallback;
    private readonly Queue<(uint Cookie, uint Playing, uint Event)> _completedShared = new();
    internal event Action<uint, uint, uint>? SharedEventEnded;
    private bool _posted;
    private bool _offered;
    private bool _configured;
    private bool _disposed;
    private uint _playingId, _activeHijack;
    private bool _hijackStarted, _hijackEnded;
    internal bool TerminatedCleanly { get; private set; }
    internal string? ShutdownDiagnostic { get; private set; }
    internal bool HijackEnded => _hijackEnded;
    internal bool HasPosted => _posted;
    internal bool HasPendingMusic => _musicConductor != 0 && _m.R32(_musicConductor + 0x18) != 0;
    internal uint ClockMicroseconds => _clock;
    internal (int Before, int After) OutputBufferChanges => (_openSl.ChangedBeforeSubmission, _openSl.ChangedAfterSubmission);
    internal bool IsQuiescent => _shared ? _sharedEvents.Count == 0 && _activeHijack == 0
        : !_posted || (EndOfEvent is not null && _hijackEnded);
    internal event Action? HijackOpened;
    internal event Action<float[]>? HijackFrame;
    internal event Action? HijackClosed;
    internal event Action? EventEnded;
    public (uint Cookie, uint GameObject, uint PlayingId, uint EventId)? EndOfEvent { get; private set; }
    private readonly int _thread = Environment.CurrentManagedThreadId;

    private void RequireOwner()
    {
        if (Environment.CurrentManagedThreadId != _thread) throw new InvalidOperationException("native voice oracle must remain on its owner thread");
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>Runs native termination after completion, then releases the guest machine.</summary>
    public void Dispose() => Release(null);

    internal void ReleaseAfterFailure(Exception cause) => Release(cause);

    private void Release(Exception? cause)
    {
        if (Environment.CurrentManagedThreadId != _thread) throw new InvalidOperationException("native voice host must remain on its owner thread");
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!IsQuiescent)
            {
                ShutdownDiagnostic = cause is null
                    ? "Wwise output stopped before native event and effect completion. The active guest was released."
                    : $"Wwise output failed before native event and effect completion. The active guest was released. {cause.Message}";
                return;
            }
            if (_offered && !_posted) Run(0x8DC229, new[] { _interface });
            Run(0x99DCEC); // 0x99DCEC's return register is not a sourced status contract
            if (_archiveIo is not null)
            {
                uint manager = _m.R32(A(0x108D7A8));
                Run(0x9606C4, new uint[] { 0 });
                Ok(Run(0x9606E8, new[] { _deviceId }), "device destroy");
                if (_archiveIo.OpenHandles != 0) throw new EmulationAbort("native device retained archive handles");
                _m.Call(_m.R32(_m.R32(manager) + 8), new[] { manager });
            }
            if (!_openSl.IsDestroyed || _workers.Count != 0 || _openSl.PendingCount != 0)
                throw new EmulationAbort("native Wwise termination left device or worker ownership alive");
            TerminatedCleanly = true;
        }
        catch (Exception ex)
        {
            ShutdownDiagnostic = $"M1-034 VOICE-LIVE-SINK-1: native termination failed; guest owner released: {ex.Message}";
        }
        finally
        {
            try { _archiveIo?.Dispose(); }
            finally { _m.Dispose(); }
            if (ShutdownDiagnostic is not null) System.Diagnostics.Trace.TraceError(ShutdownDiagnostic);
        }
    }

    public IReadOnlyList<float[]> Frames => _frames;

    /// <summary>Removes the captured Hijack frames so a caller can keep the bounded queue drained.</summary>
    public float[][] TakeFrames()
    {
        RequireOwner();
        float[][] frames = _frames.ToArray();
        _frames.Clear();
        return frames;
    }

    /// <summary>Transfers the provider data to the native pending WavePortal slot.</summary>
    public void Offer(float[] samples, int sampleRate)
    {
        SpeechTiming.Mark("offer-start");
        RequireOwner();
        ArgumentNullException.ThrowIfNull(samples);
        if (_offered) throw new InvalidOperationException("native voice data is already pending");
        if (sampleRate <= 0 || samples.Length == 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        uint byteCount = checked((uint)samples.Length * 4);
        _offered = true;
        uint audio = _m.Malloc(byteCount), data = _m.Malloc(16);
        if (audio == 0 || data == 0) throw new EmulationAbort("WavePortal allocation failed");
        Span<byte> bytes = _m.Span(audio, byteCount);
        for (int i = 0; i < samples.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.Slice(i * 4, 4), F(samples[i]));
        _m.W32(data, (uint)sampleRate); _m.W16(data + 4, 1); _m.W16(data + 6, 0);
        _m.W32(data + 8, (uint)samples.Length); _m.W32(data + 12, audio);
        Run(0x8DC1B9, new[] { _interface, data });
        SpeechTiming.Mark("offer-ready");
    }

    /// <summary>Posts the authored Sentence event after its provider data has been offered.</summary>
    public uint PostOffered(bool applyDefaultVolume = false)
    {
        RequireOwner();
        if (!_offered || _posted) throw new InvalidOperationException("native voice data must be offered once before posting");
        if (!_configured) ConfigureVoice(0x36089802, 0f);
        _posted = true;
        uint callback = _m.Stub("native_voice_end");
        _m.Libc["native_voice_end"] = m =>
        {
            if (m.Reg(0) != 1 || EndOfEvent is not null) throw new EmulationAbort("unexpected native event callback");
            uint p = m.Reg(1);
            var info = (Cookie: m.R32(p), GameObject: m.R32(p + 4), PlayingId: m.R32(p + 8), EventId: m.R32(p + 12));
            if (info != (0xC0FFEEu, 7u, _playingId, 0xBF0BACE1u))
                throw new EmulationAbort("native event callback did not match the posted voice");
            EndOfEvent = info;
            EventEnded?.Invoke();
            return 0;
        };
        uint playing = Run(0x9A6704, new uint[] { 0xBF0BACE1, 7, 1, callback }, new uint[] { 0xC0FFEE, 0, 0, 0 });
        if (playing == 0) throw new EmulationAbort("native event did not return a playing ID");
        _playingId = playing;
        if (applyDefaultVolume) SetEventVolume(playing, 1);
        return playing;
    }

    /// <summary>Injects a mono provider buffer and posts the authored Sentence event.</summary>
    public uint Post(float[] samples, int sampleRate)
    {
        Offer(samples, sampleRate);
        return PostOffered(applyDefaultVolume: true);
    }

    internal void ConfigureVoice(uint voiceSwitch, float pitch)
    {
        RequireOwner();
        if (!_offered || (!_shared && (_posted || _configured))) throw new InvalidOperationException("voice must be configured after offer and before post");
        Ok(Run(0x99FE1C, new uint[] { 0x15D4FD9E, voiceSwitch, 7 }), "voice switch");
        Ok(Run(0x99FA24, new uint[] { 0x78DEBD05, F(pitch), 7, 0 }, new uint[] { 4, 0 }), "pitch");
        _configured = true;
    }

    // Separate per-event cookies belong to one persistent object 7 recipient.
    internal uint PostShared(uint eventId, uint cookie)
    {
        RequireOwner();
        if (!_shared || cookie == 0 || _sharedEvents.ContainsKey(cookie)) throw new InvalidOperationException("invalid shared event cookie");
        if (_sharedCallback == 0)
        {
            _sharedCallback = _m.Stub("native_shared_voice_end");
            _m.Libc["native_shared_voice_end"] = m =>
            {
                uint info = m.Reg(1), key = m.R32(info);
                if (m.Reg(0) != 1 || !_sharedEvents.Remove(key, out var expected) || m.R32(info + 4) != 7 ||
                    m.R32(info + 8) != expected.Playing || m.R32(info + 12) != expected.Event)
                    throw new EmulationAbort("shared Wwise callback did not match its event owner");
                _completedShared.Enqueue((key, expected.Playing, expected.Event));
                return 0;
            };
        }
        _sharedEvents.Add(cookie, (0, eventId));
        uint playing = Run(0x9A6704, new[] { eventId, 7u, 1u, _sharedCallback }, new[] { cookie, 0u, 0u, 0u });
        if (playing == 0) { _sharedEvents.Remove(cookie); return 0; }
        _sharedEvents[cookie] = (playing, eventId);
        return playing;
    }

    internal void ClearPending()
    {
        RequireOwner();
        Run(0x8DC229, new[] { _interface });
        if (_shared) { _offered = false; _configured = false; }
    }
    /// <summary>Drops words that were offered but never taken by a posted event.</summary>
    internal void ClearUnclaimed() { RequireOwner(); if (_shared && _offered) ClearPending(); }
    internal void SetEventVolume(uint playing, float volume)
    {
        RequireOwner();
        Ok(Run(0x99FB14, new uint[] { 0xD2687048, F(volume), playing, 0 }, new uint[] { 4, 0 }), "event volume");
    }

    /// <summary>Advances the supplied Wwise clock and renders once; no real-time pacing is implied.</summary>
    public void Render(uint elapsedMicroseconds)
    {
        SpeechTiming.Mark("render-start");
        RequireOwner();
        _clock = _shared ? unchecked(_clock + elapsedMicroseconds) : checked(_clock + elapsedMicroseconds);
        Run(0x99F130, new uint[] { 1 });
        DrainSharedCallbacks();
        SpeechTiming.Mark("render-ready");
    }

    internal void AdvanceClock(uint elapsedMicroseconds)
    {
        RequireOwner();
        _clock = _shared ? unchecked(_clock + elapsedMicroseconds) : checked(_clock + elapsedMicroseconds);
    }

    internal void ServiceOutput(uint elapsedMicroseconds)
    {
        RequireOwner();
        AdvanceClock(elapsedMicroseconds);
        PumpIo();
        Run(0x99F130, new uint[] { 1 });
        PumpIo();
        DrainSharedCallbacks();
    }

    /// <summary>Consumes one output-device block at the host's explicit consumption boundary.</summary>
    public byte[]? ConsumeOutputBlock()
    {
        RequireOwner();
        return _openSl.ConsumeOne();
    }

    internal NativeOpenSlBridge.OutputBlock? PeekOutputBlock() { RequireOwner(); return _openSl.PeekUnsubmitted(); }
    internal void MarkOutputSubmitted(ulong token) { RequireOwner(); _openSl.MarkSubmitted(token); }
    internal void AcknowledgeOutput(ulong token) { RequireOwner(); _openSl.Acknowledge(token); }

    /// <summary>Advances the host clock, optionally consumes one block, then runs one native render.</summary>
    public byte[]? Step(uint elapsedMicroseconds, bool consumeOutput)
    {
        RequireOwner();
        _clock = _shared ? unchecked(_clock + elapsedMicroseconds) : checked(_clock + elapsedMicroseconds);
        byte[]? consumed = consumeOutput ? _openSl.ConsumeOne() : null;
        PumpIo();
        Run(0x99F130, new uint[] { 1 });
        PumpIo();
        DrainSharedCallbacks();
        return consumed;
    }

    private void DrainSharedCallbacks()
    {
        while (_completedShared.TryDequeue(out var callback))
            SharedEventEnded?.Invoke(callback.Cookie, callback.Playing, callback.Event);
    }

    /// <summary>Queues native StopAll for the speech game object; the caller must continue pumping.</summary>
    public void Stop() { RequireOwner(); Run(0x9A6064, new uint[] { 7 }); }

    private void PumpIo()
    {
        if (_archiveIo is null) return;
        for (int i = 0; i < 64; i++)
        {
            if (_m.R8(_device + 0x3C) == 0 || _m.R32(_device + 0x20) >= _m.R32(_device + 4) ||
                (_m.R32(_device + 0x14) == 0 && (_m.R32(_device + 0x18) == 0 || _m.R8(_device + 0x1C) != 0))) return;
            int before = _archiveIo.Operations;
            Run(0x966A7C, new[] { _device });
            if (_archiveIo.Operations == before) return;
        }
        throw new EmulationAbort("native streaming device exceeded its bounded service budget");
    }

    private static uint F(float value) => BitConverter.SingleToUInt32Bits(value);
    private static float V(uint value) => BitConverter.UInt32BitsToSingle(value);
    private uint A(uint relative) => checked(_base + relative);
    // No instruction budget: a non-zero uc_emu_start count makes Unicorn count every instruction, which halved the voice
    // render speed (8.2 s for 3.95 s of audio, 4.3 s without). The call keeps the machine's time deadline (M1-034).
    private uint Run(uint relative, uint[]? args = null, uint[]? stack = null) =>
        _m.Call(A(relative), args, stack);
    private void Ok(uint result, string operation)
    {
        if (result != 1) throw new EmulationAbort($"native Wwise {operation} returned {result}");
    }

    public NativeWwiseVoiceHost(string libraryDirectory, byte[] initBank, byte[] englishBank, uint platformBlockFrames,
        string? archivePath = null, uint? fixedSeed = null, byte[]? musicBank = null, bool inspectOutputBuffers = false,
        IReadOnlyList<byte[]>? startupBeforeCozmo = null, byte[]? debugBank = null)
    {
        if (musicBank is not null && archivePath is null)
            throw new ArgumentException("Music requires the shared archived-stream owner", nameof(musicBank));
        _fixedSeed = fixedSeed;
        _shared = archivePath is not null;
        _musicEnabled = musicBank is not null;
        _m = new ArmMachine(libraryDirectory, new[] { "libc++_shared.so", "libcozmoEngine.so" });
        try
        {
            _base = _m.Library("libcozmoEngine.so").Base;
            InstallHost();
            _openSl = new NativeOpenSlBridge(_m, inspectOutputBuffers);
            _m.Relocate();
            for (uint p = 0x103E4D8; p < 0x103E59C; p += 4)
                _m.Call(_m.R32(A(p)));
            uint mem = _m.Malloc(0x100), stream = _m.Malloc(0x100), settings = _m.Malloc(0x100), platform = _m.Malloc(0x100);
            _m.W32(mem, 32);
            Ok(Run(0xA7AC68, new[] { mem }), "memory init");
            if (Run(0xA7AC98, new uint[] { 0, 0x1000000, 0x10, 1 }, new uint[] { 0 }) != 0)
                throw new EmulationAbort("native Wwise default pool was not pool 0");
            Run(0x960600, new[] { stream });
            if (Run(0x9604FC, new[] { stream }) == 0) throw new EmulationAbort("native Wwise stream create failed");
            if (archivePath is not null)
            {
                _archiveIo = new NativeWwiseArchiveIo(_m, archivePath);
                uint deviceSettings = _m.Malloc(0x100);
                Run(0x96060C, new[] { deviceSettings });
                _m.W32(deviceSettings + 4, 0x180000); _m.W8(deviceSettings + 0x30, 1);
                Run(0x9606C4, new[] { _archiveIo.Resolver });
                _deviceId = Run(0x961168, new[] { deviceSettings, _archiveIo.Hook });
                if (_deviceId == uint.MaxValue) throw new EmulationAbort("native Wwise stream device creation failed");
                _archiveIo.Bind(checked((int)_deviceId));
                _device = _workers.Values.Single(w => w.Entry == A(0x97CA90)).Owner;
                _m.Call(_m.R32(_m.R32(_device) + 0x10), new[] { _device });
            }
            Run(0x99DC68, new[] { settings });
            Run(0x99DCE8, new[] { platform });
            _m.Span(settings + 0x3D, 1)[0] = 0;
            if (platformBlockFrames != 1024) throw new NotSupportedException("native OpenSL bridge currently supports the checked 1024-frame platform block");
            _m.W32(A(0x108DF94), platformBlockFrames);
            Ok(Run(0x99E3EC, new[] { settings, platform }), "engine init");
            Run(0x99F130, new uint[] { 1 });
            if (_musicEnabled) Ok(Run(0x97D72C, new uint[] { 0 }), "music engine init");
            // SetupPlugins at 0x00593478 precedes the InitScene load.
            _interface = _m.Malloc(0x80);
            Run(0x8DC119, new[] { _interface });
            Run(0x8DC17B, new[] { _interface });
            Run(0x8DC3ED, new uint[] { _interface, 22320, 744 });
            Load("Init.bnk", initBank);
            if (musicBank is not null) Load("Music.bnk", musicBank);
            // InitScene order at 0x00593484..0x00593500, iterated at 0x008D2F08..0x008D2F18.
            if (startupBeforeCozmo is not null)
                for (int i = 0; i < startupBeforeCozmo.Count; i++)
                    Load(i == 0 ? "UI.bnk" : i == 1 ? "SFX.bnk" : $"startup bank {i}", startupBeforeCozmo[i]);
            Load("Cozmo.bnk", englishBank);
            if (debugBank is not null) Load("Dev_Debug.bnk", debugBank);
            Ok(Run(0x9A3100, new uint[] { 7, 0, 1 }), "register game object");
            uint sends = _m.Malloc(8);
            _m.W32(sends, 0x9FA5953C); _m.W32(sends + 4, F(1));
            Ok(Run(0x9A0354, new uint[] { 7, sends, 1 }), "aux send");
            Ok(Run(0x9A044C, new uint[] { 7, 0, 0 }), "dry level");
            if (_musicEnabled) InitMusicConductor();
            _m.HookAddress(A(0x8DC041), Capture);
            if (_shared) _m.ObserveAddress(A(0x8DD636), _ => _offered = false);
            _m.ObserveAddress(A(0x8DBD98), m => ObserveHijack(m, m.Reg(4), starting: true));
            _m.ObserveAddress(A(0x8DBDF8), m => ObserveHijack(m, m.Reg(0), starting: false));
        }
        catch { try { _archiveIo?.Dispose(); } finally { _m.Dispose(); } throw; }
    }

    private void InitMusicConductor()
    {
        // The original controller/mux recipient's checked fields (8D74BC,
        // 8DF3CC); all Wwise state and playback remain in this native owner.
        uint controller = _m.Malloc(0x80), helper = _m.Malloc(0x80), config = _m.Malloc(16);
        _musicConductor = _m.Malloc(0x40);
        _m.Span(controller, 0x80).Clear(); _m.Span(helper, 0x80).Clear();
        _m.Span(_musicConductor, 0x40).Clear();
        _m.W32(controller + 8, helper); _m.W8(controller + 4, 1); _m.W8(helper, 1);
        _m.W32(controller + 12, _musicConductor);
        _m.W32(config, 1); _m.W32(config + 4, 0xEDF036D6);
        _m.W32(config + 8, 0xA3D32782); _m.W32(config + 12, 0x08DDB0F6);
        Run(0x8D74BD, new[] { _musicConductor, controller, config });
        Ok(Run(0x9A3100, new uint[] { 1, 0, 1 }), "register music game object");
    }

    internal uint ApplyBehaviorAudio(BehaviorAudioRequest request)
    {
        RequireOwner();
        return request.Slot switch
        {
            // Empty-callback PostAudioEvent helper at 0x008D8D20..0x008D8D38.
            8 => Run(0x9A6704, new uint[] { request.Id, request.Value, 0, 0 }, new uint[] { 0, 0, 0, 0 }),
            // SetSwitch helper at 0x008D9108. Keep the numeric value, including zero.
            0x14 => Run(0x99FE1C, new[] { request.Id, request.Value, request.Arg3 }),
            // The mux maps global object 0 to -1 (0x008DF014..0x008DF01E).
            // For the client's curve 0 the helper supplies Wwise linear curve 4 (0x008D9078..0x008D90AA).
            0x18 => Run(0x99FA24, new[] { request.Id, request.Value,
                request.Arg3 == 0 ? uint.MaxValue : request.Arg3, request.Extra0 }, new uint[] { 4, 0 }),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Slot, "Unexpected behavior audio slot")
        };
    }

    internal void RequestMusicState(uint state, bool interrupt, uint minimumMilliseconds)
    {
        RequireOwner();
        if (_musicConductor == 0) throw new InvalidOperationException("Music.bnk is unavailable");
        Run(0x8D74E1, new[] { _musicConductor, state, interrupt ? 1u : 0u, minimumMilliseconds });
    }

    internal void UpdateMusic(long monotonicMilliseconds)
    {
        RequireOwner();
        if (_musicConductor == 0) return;
        if (monotonicMilliseconds < 0) throw new ArgumentOutOfRangeException(nameof(monotonicMilliseconds));
        _musicNowMilliseconds = monotonicMilliseconds;
        Run(0x8D7511, new[] { _musicConductor });
    }

    internal bool CancelMusicState(uint state)
    {
        RequireOwner();
        if (_musicConductor == 0) return false;
        // Native Request stores pending at +0x18 (0x008D7500). Promotion stores
        // current at +8, and the post at 0x008D75B4 sets the playing byte at +4.
        if (_m.R32(_musicConductor + 8) == state && _m.R8(_musicConductor + 4) != 0)
        {
            StopMusic();
            return true;
        }
        if (_m.R32(_musicConductor + 0x18) == state)
            RequestMusicState(0, false, 0); // discard a staged cue before it replaces current music
        return false;
    }

    internal void StopMusic()
    {
        RequireOwner();
        if (_musicConductor == 0) throw new InvalidOperationException("Music.bnk is unavailable");
        Run(0x8D7759, new[] { _musicConductor });
    }

    private void ObserveHijack(ArmMachine machine, uint fx, bool starting)
    {
        uint parameters = machine.R32(checked(fx + 0xA0));
        if (machine.R32(checked(parameters + 4)) != 1) return;
        if (starting)
        {
            if ((_archiveIo is null && _hijackStarted) || _activeHijack != 0) throw new EmulationAbort("unexpected repeated voice Hijack initialization");
            _hijackStarted = true;
            _hijackEnded = false;
            _activeHijack = fx;
            HijackOpened?.Invoke();
        }
        else
        {
            if (!_hijackStarted || _hijackEnded || _activeHijack != fx)
                throw new EmulationAbort("voice Hijack termination did not match its owner");
            _activeHijack = 0;
            _hijackEnded = true;
            HijackClosed?.Invoke();
        }
    }

    // Host diagnostic metadata only: preserve the original native failure exception.
    internal const string BankFailureName = "cozmo.wwise.bank";

    private void Load(string bankName, byte[] bank)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(bank);
            if (bank.Length == 0) throw new ArgumentException("Bank is empty", nameof(bank));
            uint bytes = _m.Malloc((uint)bank.Length), id = _m.Malloc(4);
            if (bytes == 0 || id == 0) throw new EmulationAbort("native bank allocation failed");
            _m.Write(bytes, bank); // memory-view bank must remain owned until native teardown
            Ok(Run(0x9A35F8, new[] { bytes, (uint)bank.Length, id }), "bank load");
        }
        catch (Exception error) { error.Data[BankFailureName] = bankName; throw; }
    }

    private StubResult Capture(ArmMachine m)
    {
        uint n = m.Reg(3), ptr = m.Reg(2), fx = m.Reg(1);
        if (n > 744) throw new EmulationAbort("Hijack frame exceeds 744 samples");
        uint parameters = m.R32(checked(fx + 0xA0));
        if (m.R32(checked(parameters + 4)) != 1) throw new EmulationAbort("unexpected Hijack plugin ID");
        if (!_hijackStarted || _hijackEnded || _activeHijack != fx)
            throw new EmulationAbort("Hijack frame came from an inactive voice owner");
        if (_frames.Count >= 512) throw new EmulationAbort("native oracle frame limit reached");
        byte[] bytes = m.Read(ptr, checked(n * 4));
        var frame = new float[n];
        for (int i = 0; i < frame.Length; i++) frame[i] = V(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4)));
        SpeechTiming.Mark("hijack-frame");
        if (HijackFrame is null) _frames.Add(frame);
        else HijackFrame(frame);
        return 0;
    }

    private void InstallHost()
    {
        var l = _m.Libc;
        l["sched_get_priority_max"] = _ => 99; l["sched_get_priority_min"] = _ => 1;
        l["sem_init"] = m => { _semaphores.Add(m.Reg(0), checked((int)m.Reg(2))); return 0; };
        l["sem_post"] = m => { uint a = m.Reg(0); _semaphores[a] = checked(_semaphores[a] + 1); return 0; };
        l["sem_wait"] = m =>
        {
            uint a = m.Reg(0);
            if (!_semaphores.TryGetValue(a, out int count)) throw new EmulationAbort("unknown semaphore");
            if (count == 0)
            {
                var ready = _workers.Values.Where(w => w.Entry == A(0xA35324) && _semaphores.GetValueOrDefault(w.Owner + 0x98) > 0).ToArray();
                if (ready.Length != 1) throw new EmulationAbort("bank worker would block or is ambiguous");
                uint owner = ready[0].Owner;
                if (m.R8(owner + 0x9C) != 0) throw new EmulationAbort("bank worker is stopping");
                _semaphores[owner + 0x98]--;
                m.NestedWorkerCall(A(0xA35234), owner, 10_000_000);
                if (_semaphores[a] <= 0) throw new EmulationAbort("bank worker did not signal its waiter");
            }
            _semaphores[a]--; return 0;
        };
        l["sem_destroy"] = m => { if (!_semaphores.Remove(m.Reg(0))) throw new EmulationAbort("unknown semaphore destroy"); return 0; };
        foreach (string n in new[] { "pthread_attr_init", "pthread_attr_destroy", "pthread_attr_setstacksize", "pthread_attr_setdetachstate", "pthread_setschedparam" }) l[n] = _ => 0;
        if (_shared)
            foreach (string n in new[] { "pthread_condattr_init", "pthread_condattr_setclock", "pthread_cond_init", "pthread_condattr_destroy", "pthread_cond_signal", "pthread_cond_broadcast", "pthread_cond_destroy" }) l[n] = _ => 0;
        l["pthread_create"] = m =>
        {
            uint entry = m.Reg(2), owner = m.Reg(3);
            if (entry != A(0xA35324) && entry != A(0x9E9378) && !(entry == A(0x97CA90) && _shared)) throw new EmulationAbort($"unexpected native worker 0x{entry:X}");
            uint token = ++_nextWorker; _workers.Add(token, (entry, owner)); m.W32(m.Reg(0), token); return 0;
        };
        l["clock"] = _ => _clock;
        if (_musicEnabled) l["clock_gettime"] = m =>
        {
            if (m.Reg(0) != 1) throw new EmulationAbort("music requested an unsupported clock");
            uint result = m.Reg(1);
            m.W32(result, checked((uint)(_musicNowMilliseconds / 1000)));
            m.W32(result + 4, checked((uint)(_musicNowMilliseconds % 1000) * 1_000_000));
            return 0;
        };
        l["time"] = m => { uint t = _fixedSeed ?? unchecked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()); if (m.Reg(0) != 0) m.W32(m.Reg(0), t); return t; };
        l["pthread_join"] = m =>
        {
            uint token = m.Reg(0);
            if (!_workers.TryGetValue(token, out var worker)) throw new EmulationAbort("unknown Wwise worker join");
            if (worker.Entry == A(0xA35324))
            {
                if (m.R8(worker.Owner + 0x9C) != 1 || _semaphores.GetValueOrDefault(worker.Owner + 0x98) <= 0)
                    throw new EmulationAbort("bank worker join before its stop signal");
            }
            else if (worker.Entry == A(0x9E9378))
            {
                if (m.R8(A(0x108DAE8)) != 1 || _semaphores.GetValueOrDefault(A(0x108DAEC)) <= 0)
                    throw new EmulationAbort("output worker join before its stop signal");
            }
            else if (worker.Entry == A(0x97CA90) && _shared)
            {
                if (m.R8(worker.Owner + 0x3C) != 0) throw new EmulationAbort("stream worker join before stop");
                uint done = m.R32(m.R32(worker.Owner) + 0x0C);
                if (m.NestedWorkerCall(done, worker.Owner, 10_000_000) != 1) throw new EmulationAbort("stream worker did not finish");
            }
            else throw new EmulationAbort("unknown Wwise worker entry");
            _workers.Remove(token);
            return 0;
        };
        l["__aeabi_l2f"] = m => F((float)unchecked((long)(((ulong)m.Reg(1) << 32) | m.Reg(0))));
        foreach (var (name, fn) in new (string, Func<double, double>)[] { ("expf", Math.Exp), ("floorf", Math.Floor), ("ceilf", Math.Ceiling), ("logf", Math.Log), ("log10f", Math.Log10), ("tanf", Math.Tan), ("sinf", Math.Sin), ("cosf", Math.Cos), ("sqrtf", Math.Sqrt) })
            l[name] = m => F((float)fn(V(m.Reg(0))));
        l["powf"] = m => F((float)Math.Pow(V(m.Reg(0)), V(m.Reg(1))));
        l["fmodf"] = m => F(V(m.Reg(0)) % V(m.Reg(1)));
        l["atan2f"] = m => F((float)Math.Atan2(V(m.Reg(0)), V(m.Reg(1))));
    }
}
