using Cozmo.Protocol;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Animation.Wwise;

namespace Cozmo.Robot.Animation;

/// <summary>What the stream sends, one call per robot message. Kept separate from the transport so the timeline can be
/// tested without a robot.</summary>
public interface IAnimationSink
{
    /// <summary>A face, as this stack's 128 x 32 picture. The stream calls <see cref="FaceImage"/>, whose default lands here.</summary>
    void Face(FaceBitmap bitmap);
    /// <summary>One audio frame's worth of samples (AudioSample 0x8E), or AudioSilence 0x8F when the argument is null.</summary>
    void Audio(byte[]? mulawFrame);
    /// <summary>
    /// How many audio frames the robot reports having played: the Robot's +0x240, which only the AnimationState
    /// handler writes (numAudioFramesPlayed, C10). The engine's audio budget is
    /// <c>max(14 - (framesStreamed - framesPlayed), 0)</c> (C9, <see cref="StreamSendBuffer"/>).
    ///
    /// Null is the test seam: a sink that models no robot. The scheduler then applies no budget and streams by the
    /// caller's clock (see <see cref="AnimationScheduler.Advance"/>). A sink that talks to a robot reports a number,
    /// 0 until the robot says otherwise, as the Robot constructor zeroes it (C13).
    /// </summary>
    int? AudioFramesPlayed => null;
    /// <summary>
    /// How many animation bytes the robot reports having played: the Robot's +0x238, written only by the
    /// AnimationState handler (numAnimBytesPlayed, C10). The byte budget is <c>min(8192 - (bytesStreamed -
    /// bytesPlayed), 30000)</c> (C9). Null counts as 0, the constructor's value (C13).
    /// </summary>
    int? AnimBytesPlayed => null;
    /// <summary>
    /// Whether the robot message the last call sent went out (MessageHandler::SendMessage's result). The drain stops at
    /// a failed send and does not count it (C14, 0x0057BFAE). A sink that sends nothing, or cannot fail, reports true.
    /// </summary>
    bool LastSendSucceeded => true;
    // C2 host-only overlay; baseline sinks and tests never suppress motion.
    bool SuppressAnimationBodyMotion => false;
    bool SuppressAnimationLiftMotion => false;
    /// <summary>0x93 animHeadAngle {u16 duration, s8 angle} (C2), the variability already drawn.</summary>
    void Head(sbyte angleDeg, uint durationMs);
    /// <summary>0x94 animLiftHeight {u16 duration, u8 height} (C3), the variability already drawn.</summary>
    void Lift(byte heightMm, uint durationMs);
    /// <summary>0x9B StartOfAnimation {tag} (A21), buffered after a frame's audio message.</summary>
    void AnimationStarted(byte tag);
    /// <summary>0x9A EndOfAnimation (A20), sent directly.</summary>
    void AnimationEnded();
    /// <summary>0x99 BodyMotion {speed, radius}: a body keyframe's first message (C5).</summary>
    void Body(BodyKeyframe keyframe);
    /// <summary>0x99 BodyMotion {0, 0x7FFF}: a body keyframe's stop, on its first frame with counter ≥ duration (C5).</summary>
    void BodyStop();
    /// <summary>Not called by the stream: the backpack track goes out as <see cref="BackpackLights"/>.</summary>
    void Lights(LightsKeyframe keyframe);
    /// <summary>An event keyframe, for this stack's callers (the wire message is <see cref="AnimEvent"/>).</summary>
    void Event(string eventId);
    /// <summary>Called once when an animation ends, whether it finished or was cancelled.</summary>
    void Finished(string clipName, bool completed);

    /// <summary>
    /// 0x97 FaceImage with its payload: <c>CompressRLE</c> of the 64 x 128 canvas (M3 B5..B15). The default decodes it to
    /// this stack's picture and calls <see cref="Face"/>.
    /// </summary>
    void FaceImage(byte[] payload) => Face(FaceBitmapCodec.Decode(payload));
    /// <summary>0x98 BackpackLights: five LED words, Left, Front, Middle, Back, Right (C18).</summary>
    void BackpackLights(ushort[] leds) { }
    /// <summary>0x95 Event {u8 AnimEvent} (C15).</summary>
    void AnimEvent(byte animEvent) { }
    /// <summary>0x91 RecordHeading, empty (C19).</summary>
    void RecordHeading() { }
    /// <summary>
    /// 0x92 TurnToRecordedHeading (gap4 T2): 13 bytes, s16 offset_deg, s16 speed, s16 accel, s16 decel, u16 tolerance,
    /// u16 numHalfRevs, u8 useShortestDir.
    /// </summary>
    void TurnToRecordedHeading(TurnToRecordedHeadingKeyframe keyframe) { }
}

// fidelity: M3-012, M3-013, M3-014
/// <summary>
/// The engine's stream send path: <c>AnimationStreamer</c>'s send buffer and its drain
/// (<c>SendBufferedMessages</c> 0x0057BF60..0x0057C010, C14), the per-Update budgets (<c>UpdateAmountToSend</c>
/// 0x0057C6F6..0x0057C7AC, C9) and the Robot's stream counters (+0x238 bytes played, +0x23C bytes streamed,
/// +0x240 frames played, +0x244 frames streamed; C10..C13).
///
/// <list type="bullet">
/// <item><b>Budgets (C9).</b> Bytes: <c>min(8192 - (bytesStreamed - bytesPlayed), 30000)</c>, a negative value
/// warning and becoming 0. Audio: <c>max(14 - (framesStreamed - framesPlayed), 0)</c>. The played counters come
/// only from AnimationState (C10). 14 is the engine's figure; the robot's real buffer is firmware (C18).</item>
/// <item><b>Drain (C14).</b> FIFO. It stops at the first message larger than the byte budget left, or at an audio
/// message (0x8E/0x8F) when the audio budget left is 0, and reports whether the buffer emptied. Each send spends
/// its size from the byte budget and, for an audio message, one frame from the audio budget. A send that fails
/// stops the drain and stays at the front.</item>
/// <item><b>Counters (C11, C12).</b> Every send adds its <c>EngineToRobot::Size()</c> (1 for the tag plus the
/// member's packed size, which is this stack's serialised length) to bytes streamed, and 1 to frames streamed
/// for AudioSample, AudioSilence and EndOfAnimation. EndOfAnimation goes directly, not budget-gated
/// (<see cref="SendDirect(RobotMessage, Func{RobotMessage, bool})"/>).</item>
/// </list>
/// Every stream message is sent reliable and not hot (C14): this stack's single send path already sends every
/// message reliably (M1-026).
/// </summary>
public sealed class StreamSendBuffer
{
    /// <summary>The engine's audio budget: 14 unplayed frames (C9, <c>add.w r1,r1,#0xe</c> at 0x0057C79E; C18).</summary>
    public const int AudioFramesAhead = 14;
    /// <summary>The byte budget's base: 8192 unplayed bytes (C9).</summary>
    public const int BytesAhead = 8192;
    /// <summary>The byte budget's cap per Update: 30000 (C9).</summary>
    public const int MaxBytesPerUpdate = 30000;

    private readonly int _byteBudget;
    /// <summary>Native 8192 by default for standalone/native conformance callers.
    /// Live robot construction supplies the operator's host setting (M1-063).</summary>
    public StreamSendBuffer() : this(BytesAhead) { }
    public StreamSendBuffer(int byteBudget)
    {
        if (byteBudget < 1 || byteBudget > MaxBytesPerUpdate)
            throw new ArgumentOutOfRangeException(nameof(byteBudget), "Animation byte budget must be 1..30000.");
        _byteBudget = byteBudget;
    }
    public int ByteBudget => _byteBudget;

    private sealed class Entry
    {
        public object? Owner;
        public int Size;
        public bool IsAudio;
        public Func<bool> Send = () => true;
        public string? TagName;
        public long Sequence;      // B-M5-32 diagnostic buffering order; 0 when buffered with no observer
    }

    private readonly object _gate = new();
    private readonly LinkedList<Entry> _fifo = new();
    private int _bytesStreamed, _framesStreamed, _bytesToSend, _framesToSend;
    private bool _draining;

    // fidelity: M3-012
    // B-M5-32 read-only diagnostics (operator 2026-10-20). Set only by AnimationScheduler.Diagnostic's add/remove; null
    // when nothing subscribes, so the engine path then costs one null check per point. The observer is the scheduler's
    // guarded raiser (a throwing handler is caught there), and is invoked outside this buffer's _gate.
    internal volatile Action<AnimationDiagnostic>? Observer;
    private long _bufferSequence, _budgetEpochCounter, _budgetEpoch;

    /// <summary>The engine log for the budget warning (C9).</summary>
    public Action<string>? Log { get; set; }
    public SourceLogSink? SourceLog { get; set; }

    /// <summary>Robot+0x23C: bytes streamed since the Robot was built (C11..C13).</summary>
    public int BytesStreamed { get { lock (_gate) return _bytesStreamed; } }
    /// <summary>Robot+0x244: audio frames streamed (AudioSample, AudioSilence, EndOfAnimation) since the Robot was built.</summary>
    public int FramesStreamed { get { lock (_gate) return _framesStreamed; } }
    /// <summary>The byte budget left in this Update.</summary>
    public int NumBytesToSend { get { lock (_gate) return _bytesToSend; } }
    /// <summary>The audio budget left in this Update.</summary>
    public int NumAudioFramesToSend { get { lock (_gate) return _framesToSend; } }
    /// <summary>Messages waiting in the buffer.</summary>
    public int Count { get { lock (_gate) return _fifo.Count; } }
    // +0x94 counts only EngineToRobot entries; zero-size callbacks are stack bookkeeping.
    internal int RobotMessageCount { get { lock (_gate) return _fifo.Count(e => e.Size > 0); } }
    public bool IsEmpty { get { lock (_gate) return _fifo.Count == 0; } }

    /// <summary>EngineToRobot::Size(): 1 for the tag plus the member's packed size (C11).</summary>
    public static int SizeOf(RobotMessage m) => m.ToBytes().Length;

    /// <summary>The audio messages the budget counts: tags 0x8E (AudioSample) and 0x8F (AudioSilence) (C11, C14).</summary>
    public static bool IsAudioMessage(RobotMessageId id) => ((byte)id & 0xFE) == 0x8E;

    /// <summary>UpdateAmountToSend (C9), from the played counters AnimationState last reported (C10).</summary>
    public void UpdateAmountToSend(int bytesPlayed, int framesPlayed)
    {
        var logs = new List<(EngineLogLevel Level, string? Channel, string Key, string Text)>();
        var observer = Observer;
        BudgetRefreshObservation? refresh = null;
        lock (_gate)
        {
            int bytes = unchecked(bytesPlayed - _bytesStreamed + _byteBudget);
            if (_bytesStreamed < 0 && bytesPlayed >= 1)
                logs.Add((EngineLogLevel.Info, "Unnamed", "AnimationStreamer.UpdateAmountToSend.BytesStreamedOverflow", $"free {bytes} (streamed = {_bytesStreamed}, played {bytesPlayed})"));
            if (bytes < 0)
            {
                logs.Add((EngineLogLevel.Warning, null, "AnimationStreamer.UpdateAmountToSend.NegativeMinBytesFreeInRobot", $"minBytesFree:{bytes} numBytesStreamed:{_bytesStreamed} numBytesPlayed:{bytesPlayed}"));
                bytes = 0;
            }
            _bytesToSend = Math.Min(bytes, MaxBytesPerUpdate);
            _framesToSend = Math.Max(unchecked(framesPlayed - _framesStreamed + AudioFramesAhead), 0);
            // fidelity: M3-012 (B-M5-32 hook: the allowances C9 just stored, 0x0057C6F6..0x0057C7AC; read only)
            if (observer is null) _budgetEpoch = 0;
            else
            {
                _budgetEpoch = ++_budgetEpochCounter;
                refresh = new BudgetRefreshObservation(System.Diagnostics.Stopwatch.GetTimestamp(), _budgetEpoch,
                    bytesPlayed, framesPlayed, _bytesStreamed, _framesStreamed, _bytesToSend, _framesToSend);
            }
        }
        foreach (var line in logs) SourceLogDispatch.Write(SourceLog, Log, line.Level, line.Channel, line.Key, line.Text);
        if (refresh is not null) observer!(refresh);
    }

    /// <summary>The test seam's budget (a sink that models no robot): nothing is held back.</summary>
    internal void Unlimited()
    {
        lock (_gate) { _bytesToSend = int.MaxValue; _framesToSend = int.MaxValue; _budgetEpoch = 0; }
    }

    /// <summary>
    /// BufferMessageToSend: appends a message whose size and kind are given, to be sent by <paramref name="send"/>.
    /// Returns the entry's diagnostic buffering sequence (B-M5-32; 0 when no diagnostic observer is attached).
    /// </summary>
    public long Buffer(object? owner, int size, bool isAudio, Func<bool> send, string? tagName = null)
    {
        lock (_gate)
        {
            long sequence = Observer is null ? 0 : ++_bufferSequence;
            _fifo.AddLast(new Entry { Owner = owner, Size = size, IsAudio = isAudio, Send = send, TagName = tagName, Sequence = sequence });
            return sequence;
        }
    }

    /// <summary>BufferMessageToSend for a message: its size and kind are its own (C11).</summary>
    public long Buffer(object? owner, RobotMessage m, Func<RobotMessage, bool> send)
        => Buffer(owner, SizeOf(m), IsAudioMessage(m.Id), () => send(m), MessageCatalog.ById[m.Id].Member);

    /// <summary>How a drain ended (C14, A18): the buffer emptied, a budget stopped it, or a send failed.</summary>
    public enum DrainResult { Empty, BudgetStop, SendError }

    /// <summary>
    /// SendBufferedMessages (C14; 0x0057BF72..0x0057C00A): FIFO; it stops at the first message larger than the byte
    /// budget left (0x0057BF98) or at an audio message with the audio budget 0 (0x0057BFA0), which the engine reports as
    /// its 0 result like an emptied buffer, and at a send that fails, which it returns as the error. A failed message
    /// stays at the front and is not counted (only a successful send counts, 0x0057BFAE).
    /// </summary>
    public DrainResult Drain()
    {
        lock (_gate)
        {
            // One drain owns the FIFO across unlocked sends. Observers may inspect or clear it.
            if (_draining) return DrainResult.BudgetStop;
            _draining = true;
        }
        try
        {
            while (true)
            {
                LinkedListNode<Entry> node;
                Entry e;
                bool admitted;
                int gateBytes, gateFrames;
                long gateEpoch;
                lock (_gate)
                {
                    if (_fifo.First is not { } first) return DrainResult.Empty;
                    node = first;
                    e = node.Value;
                    gateBytes = _bytesToSend;
                    gateFrames = _framesToSend;
                    gateEpoch = _budgetEpoch;
                    // the byte gate (0x0057BF96/0x0057BF98), then the audio-frame gate (0x0057BF9A/0x0057BFA0)
                    admitted = !(e.Size > _bytesToSend) && !(e.IsAudio && _framesToSend <= 0);
                }
                // fidelity: M3-012 (B-M5-32 hook at the C14 gate, 0x0057BF96..0x0057BFCC; read only)
                var observer = e.Size != 0 ? Observer : null;
                long at = observer is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
                if (!admitted)
                {
                    observer?.Invoke(GateObservation(e, at, gateEpoch, gateBytes, gateFrames, admitted: false, sent: false));
                    return DrainResult.BudgetStop;
                }
                bool sent = e.Send();
                observer?.Invoke(GateObservation(e, at, gateEpoch, gateBytes, gateFrames, admitted: true, sent: sent));
                if (!sent) return DrainResult.SendError;
                lock (_gate)
                {
                    if (node.List == _fifo) _fifo.Remove(node);
                    _bytesToSend -= e.Size;
                    if (e.IsAudio) _framesToSend--;
                    CountLocked(e.Size, e.IsAudio);
                }
            }
        }
        finally { lock (_gate) _draining = false; }
    }

    /// <summary><see cref="Drain"/>, true when the buffer emptied.</summary>
    public bool SendBufferedMessages() => Drain() == DrainResult.Empty;

    private static SendGateObservation GateObservation(Entry e, long at, long epoch, int bytes, int frames, bool admitted, bool sent)
        => new(at, e.Sequence, epoch, MessageIdOf(e.TagName), e.Size, e.IsAudio, bytes, frames, admitted, sent, DirectBypass: false);

    /// <summary>B-M5-32: the allowances left and their budget epoch, read for the direct End observation only.</summary>
    internal (int Bytes, int Frames, long Epoch) GateSnapshot()
    {
        lock (_gate) return (_bytesToSend, _framesToSend, _budgetEpoch);
    }

    private static Dictionary<string, byte>? s_idByMember;

    /// <summary>B-M5-32: the EngineToRobot tag for a buffered entry's catalogue member name; null when unknown or not unique.</summary>
    internal static byte? MessageIdOf(string? member)
    {
        if (member is null) return null;
        var map = s_idByMember ??= MessageCatalog.ById.Values.GroupBy(i => i.Member).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => (byte)g.Single().Id);
        return map.TryGetValue(member, out var id) ? id : null;
    }

    /// <summary>
    /// A message sent directly, not through the buffer and not budget-gated, but counted: EndOfAnimation's path
    /// (SendEndOfAnimation 0x0057C464..0x0057C496, C12). <paramref name="countsAsFrame"/> adds one to frames streamed.
    /// </summary>
    public bool SendDirect(int size, bool countsAsFrame, Func<bool> send)
    {
        if (!send()) return false;
        lock (_gate) CountLocked(size, countsAsFrame);
        return true;
    }

    /// <summary>A direct, counted send of a message: frames streamed rises for 0x8E, 0x8F and EndOfAnimation (C11, C12).</summary>
    public bool SendDirect(RobotMessage m, Func<RobotMessage, bool> send)
        => SendDirect(SizeOf(m), IsAudioMessage(m.Id) || m.Id == RobotMessageId.AnimEndOfAnimation, () => send(m));

    private void CountLocked(int size, bool frame)
    {
        _bytesStreamed = unchecked(_bytesStreamed + size);
        if (frame) _framesStreamed = unchecked(_framesStreamed + 1);
    }

    // C2: discard unsent motion on the cliff latch's rising edge. No fake successful send:
    // 0x0057BF60..0x0057C010 counts only transmitted bytes.
    internal int DiscardAnimationBodyMotion()
    {
        lock (_gate)
        {
            int discarded = 0;
            for (var node = _fifo.First; node is not null;)
            {
                var next = node.Next;
                if (IsAnimationBodyMotion(node.Value.TagName)) { _fifo.Remove(node); discarded++; }
                node = next;
            }
            return discarded;
        }
    }

    internal static bool IsAnimationBodyMotion(string? tagName) =>
        tagName is "animBodyMotion" or "animTurnToRecordedHeading";

    internal static bool IsAnimationLiftMotion(string? tagName) => tagName == "animLiftHeight";

    internal int DiscardAnimationLiftMotion()
    {
        lock (_gate)
        {
            int discarded = 0;
            for (var node = _fifo.First; node is not null;)
            {
                var next = node.Next;
                if (IsAnimationLiftMotion(node.Value.TagName)) { _fifo.Remove(node); discarded++; }
                node = next;
            }
            return discarded;
        }
    }


    /// <summary>Messages still buffered for <paramref name="owner"/>.</summary>
    public int PendingFor(object owner)
    {
        lock (_gate)
        {
            int n = 0;
            foreach (var e in _fifo) if (ReferenceEquals(e.Owner, owner)) n++;
            return n;
        }
    }

    /// <summary>Drops every buffered message whose owner matches; returns how many.</summary>
    public int Remove(Func<object?, bool> ownerMatches)
    {
        lock (_gate)
        {
            int n = 0;
            for (var node = _fifo.First; node is not null; )
            {
                var next = node.Next;
                if (ownerMatches(node.Value.Owner)) { _fifo.Remove(node); n++; }
                node = next;
            }
            return n;
        }
    }

    internal string TagNames { get { lock (_gate) return string.Join(",", _fifo.Where(e => e.Size != 0).Select(e => e.TagName ?? "UNKNOWN")); } }
    // fidelity: M5-024, M5-037
    internal void ClearSendBuffer()
    {
        string?[] names;
        lock (_gate)
        {
            names = _fifo.Where(entry => entry.Size != 0).Select(entry => entry.TagName).ToArray();
            _fifo.Clear();
        }
        foreach (var name in names)
            if (name is not null) SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Debug, "Unnamed", "AnimationStreamer.ClearSendBuffer", $"Clearing unsent {name}");
            else Log?.Invoke("AnimationStreamer.ClearSendBuffer: clearing caller-supplied untyped buffer entry (no robot message tag)"); // 0x0057B070..82: production sends have typed tags.
    }

    // fidelity: M1-025, M1-015
    /// <summary>The Robot constructor's state (C13: the counters zeroed), for a removed robot: nothing buffered, no budget.</summary>
    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            _fifo.Clear();
            _bytesStreamed = _framesStreamed = 0;
            _bytesToSend = _framesToSend = 0;
            _budgetEpoch = 0;          // B-M5-32 diagnostic: no observed refresh describes these allowances
        }
    }
}

/// <summary>Why an animation stopped.</summary>
public enum AnimationEndReason { Completed, Cancelled, Replaced, Error }

/// <summary>What happened to a request to play something.</summary>
public sealed record AnimationHandle(string ClipName, AnimationTrack Tracks)
{
    /// <summary>
    /// The ownership token of this playback, fixed when it started. Reading
    /// <see cref="AnimationScheduler.Generation"/> afterwards is not the same thing: between starting an
    /// animation and asking which one is running, another caller can have replaced it, and the token
    /// that comes back then belongs to their playback rather than this one.
    /// </summary>
    public long Generation { get; init; }

    /// <summary>The tag SetStreamingAnimation returned for it (A9): 1..0xFE.</summary>
    public byte Tag { get; init; }

    private readonly TaskCompletionSource<AnimationEndReason> _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Synchronous end callbacks, run by Complete inside the scheduler's own end path (EndHandleLocked),
    // so a lock taken for the action is released as the action ends rather than on a thread-pool
    // continuation of _done.
    private readonly List<Action<AnimationEndReason>> _onEnd = new();
    // The completion flag is the authority, set under the _onEnd lock together with the callback clear, so
    // a callback registered after Complete has cleared the list still runs (immediately) rather than being
    // orphaned in the window before _done is set.
    private bool _completed;
    private AnimationEndReason _endReason;

    /// <summary>Completes when the animation stops, with the reason.</summary>
    public Task<AnimationEndReason> Completion => _done.Task;
    public bool IsRunning => !_done.Task.IsCompleted;

    /// <summary>
    /// Registers a callback run synchronously by <see cref="Complete"/>. If the handle has already ended,
    /// the callback runs immediately with the end reason; it is never lost and never run twice.
    /// </summary>
    internal void OnEnd(Action<AnimationEndReason> callback)
    {
        AnimationEndReason? immediate = null;
        lock (_onEnd)
        {
            if (_completed) immediate = _endReason;
            else _onEnd.Add(callback);
        }
        if (immediate is { } reason)
        {
            try { callback(reason); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        }
    }

    // fidelity: M5-049
    internal void ReleaseHostWaiters()
    {
        // Stack host-API completion, not an engine step: waiters observe that their owned native object was destroyed. This has no native broadcast,
        // no sink call and no action/end callbacks; AbortAll owns the wire teardown.
        lock (_onEnd) { _completed = true; _endReason = AnimationEndReason.Cancelled; _onEnd.Clear(); }
        _done.TrySetResult(AnimationEndReason.Cancelled);
    }

    internal void Complete(AnimationEndReason reason)
    {
        Action<AnimationEndReason>[] callbacks;
        lock (_onEnd)
        {
            if (_completed) return;                 // never complete (or run callbacks) twice
            _completed = true;
            _endReason = reason;
            callbacks = _onEnd.ToArray();
            _onEnd.Clear();
        }
        foreach (var callback in callbacks)
        {
            try { callback(reason); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        }
        _done.TrySetResult(reason);
    }
}

// fidelity: M5-027
/// <summary>
/// Where the streamer's idle and neutral-face animations come from (A2, A29): the trigger map (RobotManager's
/// GetAnimationForTrigger, D8, gap1 C7), the groups (GetAnimationNameFromGroup, D5..D7) and the clips.
/// </summary>
public interface IAnimationCatalog
{
    /// <summary>HasAnimationForTrigger.</summary>
    bool HasAnimationForTrigger(AnimationTrigger trigger);
    /// <summary>GetAnimationForTrigger: the group name, "" when the trigger is not mapped.</summary>
    string GetAnimationForTrigger(AnimationTrigger trigger);
    /// <summary>GetAnimationNameFromGroup(group, strict): a clip name, "" when none.</summary>
    string GetAnimationNameFromGroup(string group, bool strict);
    /// <summary>GetFirstAnimationName (A2): the group's first entry, "" when the group is missing or empty; with its size.</summary>
    (string Name, int Count) GetFirstAnimationName(string group);
    /// <summary>The container's clip by name, or null.</summary>
    AnimationClip? GetAnimation(string name);
}

// fidelity: M5-007, M5-008, M5-018, M5-019, M5-022, M5-023, M5-024, M5-025, M5-026, M5-027, M5-028, M5-035, M3-013
/// <summary>
/// The engine's <c>AnimationStreamer</c> (robot+0x60), reproduced from the M5 inventory (Appendix A, A1..A37, and the
/// gap passes). One Update (<see cref="Advance"/>) runs, in the engine's order:
/// <list type="number">
/// <item><b>The keep-alive block (A31)</b>, once something has streamed (+0x88 &gt; 0): TrackLayerComponent::Update (the
/// glitch, G1), then, when nothing streams and the idle is the live animation or there is no idle and more than +0x1C0
/// (0.5 s, A32) has passed since the last stream: the neutral-face replay after an abort to nothing (+0x73), the default
/// parameters once, and FaceLayerManager::KeepFaceAlive.</item>
/// <item><b>The streaming branch (A13)</b>: a finished loop re-inits with the same tag or ends the animation; otherwise
/// UpdateStream(storeFace = 1) and +0x88 = now.</item>
/// <item><b>The no-animation path (A28..A30, A36)</b>: StreamLayers when the idle stack's top is Count and layers exist;
/// otherwise the ProceduralLive idle, the leftovers flushed and a pending EndOfAnimation sent, then the idle animation
/// (InitStream(idle, 0xFF) or UpdateStream(storeFace = 0)).</item>
/// </list>
/// UpdateStream (A14..A21) refreshes the budgets, flushes leftovers, and builds one 33 ms frame at a time while
/// ShouldProcessAnimationFrame holds (A15), in the A16 order, pulling at most one keyframe per track per frame (A19);
/// the stream time takes its 33 ms after every drain that returned without a send error (A18); with no frames left the
/// end is sent (A20). SetStreamingAnimation (A4..A9), InitStream (A10..A12) and Abort (A22..A24, with the
/// <see cref="AnimationAborted"/> broadcast that makes the robot layer send AbortAnimation 0x8D, A23) are as the engine
/// does them. The streamer never reads enabledAnimTracks and never skips a locked track (B1..B3).
///
/// Budgets and the drain are <see cref="StreamSendBuffer"/> (M3). A sink that reports no robot (null
/// <see cref="IAnimationSink.AudioFramesPlayed"/>) is the test seam: no budget applies, and each frame loop builds only
/// the frames the caller's clock owes, one per <see cref="FrameInterval"/>, at most 14 per call.
/// </summary>
public sealed class AnimationScheduler
{
    internal bool MutationLockHeldByCurrentThread=>Monitor.IsEntered(_gate);
    internal void WaitForMutationBoundary(){lock(_gate){}}
    /// <summary>The engine's animation tick: 30 frames per second.</summary>
    public const int FrameRateHz = 30;
    /// <summary>The wall-clock spacing of frames on the test seam's clock: one robot audio frame, 744 samples at 22320 Hz.</summary>
    public static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1.0 / FrameRateHz);
    /// <summary>The stream-time step: +0x84 += 33 per built frame (A18).</summary>
    public const int FrameStepMs = 33;
    /// <summary>The tag idle animations (the live one included) are initialised with: InitStream(idle, 0xFF) (A29).</summary>
    public const byte LiveAnimationTag = 0xFF;
    /// <summary>AnimationTrigger::Count (0x23F): the idle stack's "no idle" entry (A1).</summary>
    public const AnimationTrigger IdleCount = (AnimationTrigger)0x23F;
    /// <summary>The idle stack's initial lock name (A1, string 0x00BEF4CF).</summary>
    public const string DefaultAnimLock = "default_anim_lock";

    private readonly IAnimationSink _sink;
    private readonly object _gate = new();
    private readonly EngineRandom _keyframeRng;          // IKeyFrame::sRNG (C2, C3, C14; gap4 R2)
    private readonly EngineRandom _contextRng;           // the context RNG (streamer+0xA4, the layer managers, the groups; R3)
    private readonly ScanLineState _scanLines = ScanLineState.Process;   // process statics (M3 B3; fix B8)
    private readonly TrackLayerComponent _tlc;

    private sealed class StreamOwner { }                 // marks the streamer's own buffered messages
    private readonly StreamOwner _owner = new();

    // AnimationStreamer fields (A1 map)
    private StreamAnimation? _idleAnim;                  // +0x34
    private StreamAnimation? _streaming;                 // +0x38
    private AnimationClip? _streamingClip;
    private AnimationHandle? _handle;
    private AnimationClip? _neutral;                     // +0x40
    private bool _nullIdleSkipReported;                 // stack only: one M1-034 line per entry into the null-idle state
    private int _idleMs;                                 // +0x44
    internal int IdleMsForTest { get { lock (_gate) return _idleMs; } }
    private readonly List<(AnimationTrigger Trigger, string Lock)> _idleStack = new();   // +0x48
    private readonly List<object?> _idleOwners = new(); // host-only acquisition identity, parallel to _idleStack
    private long _idleMutationVersion;
    private string _lastStreamedName = "";               // +0x54
    private bool _idleInitialised;                       // +0x64
    private int _numLoops = 1;                           // +0x68
    private int _loopCounter;                            // +0x6C
    private byte _tagCounter;                            // +0x70
    private bool _startSent;                             // +0x71
    private bool _endSent;                               // +0x72
    private bool _abortedToNothing;                      // +0x73
    private long _startMs;                               // +0x80
    private long _streamMs;                              // +0x84
    private float _lastStreamSec = -float.MaxValue;      // +0x88: float32 (str.w r0,[r4,#0x88] at 0x0057D02E, 0x0057D43E; ctor 0xFF7FFFFF)
    private byte _tag;                                   // +0xA0 (not set by the ctors, A open question 2: 0 here)
    private StreamAnimation _live;                       // +0xA8
    private bool _liveFlag;                              // +0x194
    private IAudioAnimation? _audio;                      // +0x1B0 RobotAudioClient's current animation
    private float _keepAliveTimeoutSec = 0.5f;           // +0x1C0: float32 (vldr s4,[r4,#0x1c0] at 0x0057CF94; 0x3F000000 at 0x0057A040)
    private string _lastInitName = "";                   // +0x1C8
    private long _lastToggleMs;                          // +0x1D4

    private double _seamDueMs;                           // the test seam's clock
    private double _nowMs;
    private long _generation;

    /// <param name="random">
    /// Null: IKeyFrame::sRNG and the context RNG are mt19937s seeded from OS entropy, as the engine seeds both from
    /// /dev/urandom (gap4 R1..R3, C3). A test seam: a given instance seeds both, so a timeline can be reproduced.
    /// </param>
    public AnimationScheduler(IAnimationSink sink, Random? random = null, EngineRandom? contextRandom = null)
        : this(sink, StreamSendBuffer.BytesAhead, random, contextRandom) { }

    public AnimationScheduler(IAnimationSink sink, int animationStreamBudgetBytes, Random? random = null, EngineRandom? contextRandom = null)
    {
        Stream = new StreamSendBuffer(animationStreamBudgetBytes);
        _sink = sink;
        _keyframeRng = random is null ? new EngineRandom() : new EngineRandom(random);
        // fidelity: M5-045
        _contextRng = contextRandom ?? (random is null ? new EngineRandom() : new EngineRandom(random));
        _tlc = new TrackLayerComponent(_contextRng, _scanLines) { Log = l => Log?.Invoke(l), SourceLog = (level, channel, key, text) => SourceLogDispatch.Write(SourceLog, Log, level, channel, key, text) };
        _live = StreamAnimation.Live();
        _idleStack.Add((IdleCount, DefaultAnimLock));
        _idleOwners.Add(null);
    }

    /// <summary>The engine log.</summary>
    public Action<string>? Log { get; set; }
    public SourceLogSink? SourceLog { get; set; }
    internal Action? FlushSourceLogger { get; set; }
    internal Action? ReleaseSetupHandlers;
    internal Action? ReleaseParameterSubscription;

    /// <summary>The context RNG (context+0x14, R3): the live idle, the layer managers and the group draw share it.</summary>
    public EngineRandom ContextRandom => _contextRng;

    /// <summary>The robot inputs UpdateLiveAnimation reads (L2..L6; R2..R4 of gap1).</summary>
    public LiveIdleRobotInputs LiveIdleInputs { get; } = new();

    /// <summary>
    /// The engine's send buffer, budgets and stream counters (M3-012..M3-014). The policy APIs that stream audio
    /// outside an animation (<see cref="CozmoAudio.Play"/>, M3-017) go through the same buffer and budget.
    /// </summary>
    public StreamSendBuffer Stream { get; }

    /// <summary>Where the sound for an audio keyframe comes from (M6); null leaves audio keyframes silent.</summary>
    public IAnimationAudioSource? AudioSource { get; set; }
    internal Func<(CannedSpeechOwner Audio, Func<bool> Current)?>? RuntimeAudioSource;

    // fidelity: M6-028
    /// <summary>
    /// <c>RobotAudioClient</c>'s output source byte (<c>[client+0x3c]</c>), which <c>CreateAudioAnimation</c> 0x00599FF0 switches on (0x0059A070..0x0059A0B6) when
    /// InitStream asks for the animation's audio (A12). The client constructor leaves it 0 (None, 0x005994BC/0x005994E6) until HandleFirmwareVersion sets it
    /// (<see cref="CozmoEngine"/> robot: sim null gives 2 = PlayOnRobot, else 1 = PlayOnDevice). The live robot's <c>CozmoAnimations</c> wires this to that value
    /// (a null value is the constructor's 0). Null here means a scheduler with no <c>RobotAudioClient</c> at all (a standalone scheduler driven by a tool or a
    /// test): it keeps the on-robot stand-in and does not branch.
    /// </summary>
    public Func<RobotAudioOutputSource?>? OutputSource { get; set; }

    private bool _reportedDeviceAudio;

    /// <summary>The idle and neutral animations' source (A2, A29). Null: no idle animation can be picked.</summary>
    private IAnimationCatalog? _catalog;
    internal Func<IAnimationCatalog?>? CatalogProvider { get; set; }
    /// <summary>C2:keep-lift: lift keyframes are played out but never sent.</summary>
    internal bool KeepLift { get; set; }
    public IAnimationCatalog? Catalog { get => _catalog ?? CatalogProvider?.Invoke(); set => _catalog = value; }

    /// <summary>The live-idle and keep-alive parameters (A34; set to the defaults by the first keep-alive, A31).</summary>
    public LiveIdleParams LiveIdleParameters { get; } = new();

    // fidelity: M5-031
    /// <summary>
    /// The DesiredFaceDistortion degree the glitch reads (G1, G2: an M7 interface, DesiredFaceDistortionComponent).
    /// </summary>
    public Func<float>? DesiredFaceDistortion
    {
        get => _tlc.DesiredFaceDistortion;
        set => _tlc.DesiredFaceDistortion = value;
    }

    // fidelity: M5-028, M5-029, M3-012
    private Action<AnimationDiagnostic>? _diagnostic;
    private Action<AnimationDiagnostic>? _diagnosticObserver;    // RaiseDiagnostic while anything subscribes, else null
    private long _layerFrameNumber;

    /// <summary>
    /// Read-only engine observations for the M5 hardware harness (B-M5-32; operator 2026-10-20): every
    /// <c>KeepFaceAlive</c> call (<see cref="KeepFaceAliveObservation"/>, M5-028), every <c>StreamLayers</c> frame
    /// (<see cref="LayerFrameObservation"/>, M5-029), every message offered at the send gate and the direct End
    /// (<see cref="SendGateObservation"/>, M3-012) and every budget refresh (<see cref="BudgetRefreshObservation"/>).
    /// Nothing here changes what is sent, when, or in what order, and no random number is drawn; with no subscriber
    /// each point costs one null check.
    /// <para>
    /// Raised synchronously on the engine thread while the scheduler's lock is held. A handler must not call back into
    /// the scheduler or the robot and should only enqueue the observation. A handler that throws is caught and logged,
    /// and the engine path carries on unchanged (M1-034 style); later handlers of that one observation are skipped.
    /// </para>
    /// </summary>
    public event Action<AnimationDiagnostic>? Diagnostic
    {
        add { lock (_gate) { _diagnostic += value; WireDiagnosticLocked(); } }
        remove { lock (_gate) { _diagnostic -= value; WireDiagnosticLocked(); } }
    }

    private void WireDiagnosticLocked()
    {
        Action<AnimationDiagnostic>? observer = _diagnostic is null ? null : RaiseDiagnostic;
        _diagnosticObserver = observer;
        Stream.Observer = observer;
        _tlc.Face.Observer = observer;
    }

    private void RaiseDiagnostic(AnimationDiagnostic observation)
    {
        var handlers = _diagnostic;
        if (handlers is null) return;
        try { handlers(observation); }
        catch (Exception ex)
        {
            try { Log?.Invoke($"Animation diagnostic handler threw; observation dropped, engine path unchanged (M1-034 style, B-M5-32): {ex.GetType().Name}: {ex.Message}"); }
            catch (Exception) { /* a failing log must not reach the engine path either */ }
        }
    }

    /// <summary>
    /// Synchronous local E2G seam, not a host subscription: AnimationAborted{tag} from Abort when its tag is non-zero (A22).
    /// the robot layer's RobotEventHandler subscribes and sends AbortAnimation 0x8D, reliable, directly (A23).
    /// </summary>
    internal event Action<byte>? AnimationAborted;

    /// <summary>Audio frames streamed since the current animation started (successful sends only).</summary>
    public int AudioFramesSent { get; private set; }

    /// <summary>The animation currently streaming (+0x38), or null.</summary>
    public string? Playing { get { lock (_gate) return _streamingClip?.Name; } }

    // Read-only identity for the native abort broadcast under the scheduler owner.
    internal string? ClipNameForActiveTag(byte tag)
    {
        lock (_gate)
            return tag != _tag ? null : _streamingClip?.Name ?? (tag == LiveAnimationTag ? _idleAnim?.Name : null);
    }
    public bool IsPlaying { get { lock (_gate) return _streaming is not null; } }

    /// <summary>
    /// Whether <see cref="Advance"/> still has something to do: an animation streams, an idle animation is on the idle
    /// stack, messages wait in the buffer, layers remain to stream, or a neutral-face replay is pending. (The engine's
    /// Update runs every tick regardless; this is only for the offline tick loop.)
    /// </summary>
    public bool HasPendingWork
    {
        get
        {
            lock (_gate)
                return _streaming is not null || TopTrigger != IdleCount || !Stream.IsEmpty || _tlc.HaveLayersToSend
                       || (_abortedToNothing && _lastStreamSec > 0);
        }
    }

    /// <summary>Whether the live animation is the idle animation (+0x34 == +0xA8).</summary>
    public bool LiveStreamActive { get { lock (_gate) return ReferenceEquals(_idleAnim, _live); } }

    // fidelity: M5-027
    /// <summary>
    /// <c>AnimationStreamer::IsIdleAnimating</c> (0x0057DFC8, R-ANIM 9a6): the +0x64 byte, set to 1 by the shared idle
    /// tail right after an idle's InitStream and cleared by the constructor, by a Count PushIdleAnimation, by the streaming
    /// Update, and by RemoveIdleAnimation only when its new top is Count.
    /// </summary>
    public bool IsIdleAnimating { get { lock (_gate) return _idleInitialised; } }

    /// <summary>The idle animation (+0x34) as it stands, for the M5-019/M5-023 choice tests.</summary>
    internal StreamAnimation? IdleAnimation { get { lock (_gate) return _idleAnim; } }

    /// <summary>Whether a body keyframe of the live animation is still current.</summary>
    public bool LiveBodyRunning { get { lock (_gate) return _live.Body.Current is not null; } }

    /// <summary>Tracks the streaming clip touches.</summary>
    public AnimationTrack OwnedTracks { get { lock (_gate) return _streamingClip?.Tracks ?? AnimationTrack.None; } }

    /// <summary>The stream time of the last frame built for the streaming animation, relative to its start.</summary>
    public double PositionMs { get; private set; }

    /// <summary>The stream time +0x84 less the start +0x80 (A12, A18): 33 ms per built frame.</summary>
    public double StreamTimeMs { get { lock (_gate) return _streamMs - _startMs; } }

    /// <summary>Keyframes fired since the current animation started.</summary>
    public int KeyframesFired { get; private set; }

    /// <summary>The streaming animation's tag (+0xA0) while one streams; 0 otherwise.</summary>
    public byte CurrentTag { get { lock (_gate) return _streaming is null ? (byte)0 : _tag; } }

    /// <summary>The streamer's +0xA0 as it stands (not cleared by Abort, A24).</summary>
    public byte StreamTag { get { lock (_gate) return _tag; } }

    /// <summary>startSent (+0x71) and endSent (+0x72).</summary>
    public (bool StartSent, bool EndSent) StartEndFlags { get { lock (_gate) return (_startSent, _endSent); } }

    /// <summary>The idle stack, bottom first (A1, A30).</summary>
    public IReadOnlyList<(AnimationTrigger Trigger, string Lock)> IdleStack { get { lock (_gate) return _idleStack.ToArray(); } }

    /// <summary>The two _firstScanLine values (the drawer's and the FaceAnimationManager's).</summary>
    public (int Drawer, int FaceAnimation) FirstScanLines => (_scanLines.Drawer, _scanLines.FaceAnimation);

    /// <summary>+0x1C0, the keep-alive timeout in seconds (0.5 from the ctor; Hiccup, M7, writes 5.0; A32).</summary>
    public float KeepAliveTimeoutSec { get { lock (_gate) return _keepAliveTimeoutSec; } set { lock (_gate) _keepAliveTimeoutSec = value; } }

    /// <summary>+0x88 as it stands (float32 seconds; -FLT_MAX from the constructor, 0xFF7FFFFF at 0x00579FDE), for tests.</summary>
    internal float LastStreamSec { get { lock (_gate) return _lastStreamSec; } }

    /// <summary>ResetKeepFaceAliveLastStreamTimeout (A32, 0x0057E010): +0x1C0 = 0.5 s.</summary>
    public void ResetKeepFaceAliveLastStreamTimeout() { lock (_gate) _keepAliveTimeoutSec = 0.5f; }

    /// <summary>The layer-base face (TLC+0x10).</summary>
    public ProceduralFacePose LayerBaseFace { get { lock (_gate) return _tlc.LastFace.Clone(); } }

    /// <summary>Whether the track layer component holds any layer (Q1.1).</summary>
    public bool HaveLayersToSend { get { lock (_gate) return _tlc.HaveLayersToSend; } }

    /// <summary>The face layers by name, lowest tag first (diagnostics and tests).</summary>
    public IReadOnlyList<string> FaceLayerNames { get { lock (_gate) return _tlc.Face.AllLayers.Select(l => l.Name).ToArray(); } }

    internal TrackLayerComponent Layers => _tlc;
    internal object NativeLayerGate => _gate;
    internal void WithTrackLayers(Action<TrackLayerComponent> body) => LogCallbackDeferral.RunGated(_gate, () => body(_tlc));

    /// <summary>Identifies the animation currently streaming; changes whenever one starts or ends.</summary>
    public long Generation { get { lock (_gate) return _generation; } }

    /// <summary>Raised for every keyframe as it fires (when its first message goes out, or when it is consumed).</summary>
    public event Action<Keyframe>? KeyframeFired;

    /// <summary>Raised for a keyframe whose effect is not built (the MISSING items), for a caller to see.</summary>
    public event Action<string>? NotImplemented;

    private AnimationTrigger TopTrigger => _idleStack.Count == 0 ? IdleCount : _idleStack[^1].Trigger;

    // fidelity: M5-062
    internal void HandleSetParameters(IReadOnlyList<byte> names, IReadOnlyList<float> values, bool setUnspecifiedToDefault)
    {
        lock (_gate)
        {
            if (names.Count != values.Count)
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null,
                    "AnimationStreamer.HandleSetLiveAnimationParameter.MismatchedLengths",
                    FormattableString.Invariant($"ParamNames and ParamValues not the same length ({names.Count} & {values.Count})"));
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                return;
            }
            if (setUnspecifiedToDefault) LiveIdleParameters.SetDefaultParams();
            for (int i = 0; i < names.Count; ++i) LiveIdleParameters.SetBaseParam((LiveIdleParam)names[i], values[i]);
        }
    }

    // ================================================================== neutral face (A2)

    // fidelity: M5-010
    /// <summary>
    /// A2, P1..P5: the neutral-face animation, GetAnimationForTrigger(NeutralFace) → ag_neutral_face →
    /// GetFirstAnimationName (a group with more than one warns and uses the first; a null or empty group is an error). It
    /// is stored (+0x40), the face of its first ProceduralFace keyframe becomes ProceduralFace's reset data
    /// (SetResetData), and TLC::Init Resets the layer-base face from it. The read runs once, in the streamer constructor,
    /// before TLC::Init; a missing neutral group leaves the reset data null and Reset a no-op, so the default face stays.
    /// </summary>
    public void LoadNeutralFace()
    {
        lock (_gate)
        {
            _neutral = null;
            var catalog = Catalog;
            string group = catalog?.GetAnimationForTrigger(AnimationTrigger.NeutralFace) ?? "";
            var (name, count) = catalog is null ? ("", 0) : catalog.GetFirstAnimationName(group);
            if (count == 0 || name.Length == 0)
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.Constructor.BadNeutralAnimGroup", $"Neutral animation group {group} for trigger NeutralFace is empty or null");
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                _tlc.Init();
                return;
            }
            if (count > 1)
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "AnimationStreamer.Constructor.MultipleNeutralFaceAnimations", $"Neutral face animation group {group} has {count} animations instead of one. Using first.");
            // fidelity: M5-054 — native 0x0057A1F2; the library lookup owns the miss/error tail.
            _neutral = catalog!.GetAnimation(name);
            if (_neutral is null) { SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.Constructor.NeutralFaceDataNotFound", $"Could not find expected neutral face animation file called {name}"); Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak(); }
            var face = _neutral?.Keyframes.OfType<FaceKeyframe>().FirstOrDefault()?.Pose;
            SetNeutralResetData(face); // 0x0057A1FA skips 0x0057A20E on miss.
            _tlc.Init();
        }
    }

    // fidelity: M1-034, M5-010
    private void SetNeutralResetData(ProceduralFacePose? face, bool reportConstructionFatal = true)
    {
        if (_neutral is null) return;
        if (face is null)
        {
            if (reportConstructionFatal) Log?.Invoke("M1-034 / M5-010: neutral animation has no ProceduralFace keyframe; skipping SetResetData and retaining previous reset data");
            return;
        }
        _tlc.SetResetData(face);
    }

    /// <summary>The neutral-face clip (+0x40), or null.</summary>
    public AnimationClip? NeutralFaceAnimation { get { lock (_gate) return _neutral; } }

    // ================================================================== SetStreamingAnimation (A4..A9)

    /// <summary>
    /// Starts a clip: <c>SetStreamingAnimation(anim, numLoops, interrupt = <paramref name="replaceRunning"/>)</c>. Returns
    /// null when refused (a streaming animation and no interrupt, A4). numLoops: each loop re-inits with the same tag; 0
    /// loops forever (A13).
    /// </summary>
    public AnimationHandle? Play(AnimationClip clip, double nowMs, bool replaceRunning = true, int numLoops = 1)
    {
        lock (_gate)
        {
            _nowMs = nowMs;
            byte tag = SetStreamingAnimationLocked(clip, numLoops, replaceRunning);
            return tag == 0 ? null : _handle;
        }
    }

    internal AnimationHandle? PlayScoped(AnimationClip clip, double nowMs, bool replaceRunning, int numLoops, Func<bool> current)
    {
        lock (_gate)
        {
            if (!current()) return null;
            _nowMs=nowMs;
            byte tag=SetStreamingAnimationLocked(clip,numLoops,replaceRunning,current);
            return tag==0 ? null : _handle;
        }
    }

    // A speech recipient belongs to this exact clip and owner transaction, never the global audio source.
    internal AnimationHandle? PlaySpeech(AnimationClip clip, double nowMs, WwiseRobotAudioPath path, Func<bool> ownerCurrent)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(ownerCurrent);
        var audioKeys = clip.Keyframes.OfType<AudioKeyframe>().ToArray();
        if (audioKeys.Length != 1 || audioKeys[0] is not { TriggerTimeMs: 0, Volume: 1f } key ||
            key.EventIds.Length != 1 || unchecked((uint)key.EventIds[0]) != 0xBF0BACE1 ||
            (clip.IsLive ? clip.Keyframes.Count != 1 : clip.Keyframes.Any(k => k is not AudioKeyframe && k is not FaceKeyframe && k is not FaceAnimationKeyframe)))
            throw new ArgumentException("speech requires the checked direct or face-only fitted processing clip", nameof(clip));
        lock (_gate)
        {
            _nowMs = nowMs;
            byte tag = SetStreamingAnimationLocked(clip, 1, true, ownerCurrent, path);
            return tag == 0 ? null : _handle;
        }
    }

    // The checked canned SayText caller supplies the unmodified authored clip
    // and its complete RobotAudio track (0x5616D6..0x5616FC).
    internal AnimationHandle? PlayAuthoredSpeech(AnimationClip clip, double nowMs, WwiseRobotAudioPath path, Func<bool> ownerCurrent,
        int numLoops = 1, Func<WwiseRobotAudioPath>? nextPath = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(ownerCurrent);
        lock (_gate)
        {
            _nowMs = nowMs;
            _authoredAudioPath = path;
            byte tag = SetStreamingAnimationLocked(clip, numLoops, true, ownerCurrent, path);
            if (tag != 0) { _authoredNextPath=nextPath; _authoredOwnerCurrent=ownerCurrent; }
            if (tag == 0 && ReferenceEquals(_authoredAudioPath, path)) _authoredAudioPath = null;
            return tag == 0 ? null : _handle;
        }
    }

    private WwiseRobotAudioPath? _authoredAudioPath;
    private Func<WwiseRobotAudioPath>? _authoredNextPath;
    private Func<bool>? _authoredOwnerCurrent;
    internal void DrainAuthoredAudioCallbacks()
    {
        WwiseRobotAudioPath? path, runtime;
        lock (_gate)
        {
            path = _authoredAudioPath;
            runtime = (_audio as RuntimeAudioAnimation)?.Path;
        }
        path?.DrainCallbacks();
        runtime?.DrainCallbacks();
    }
    // Explicit composed audio acquires the shared worker before admitting its new stream.
    internal void ReleaseRuntimeAudioForReplacement()
    {
        lock (_gate)
        {
            if (_audio is not RuntimeAudioAnimation current) return;
            current.Abort();
            _audio = null;
        }
    }
    private void ForgetAuthoredAudioPath(WwiseRobotAudioPath path)
    {
        lock (_gate) if (ReferenceEquals(_authoredAudioPath, path)) _authoredAudioPath = null;
    }

    /// <summary>
    /// ReplayLastAnimation (A27, G2E 0xAD): SetStreamingAnimation(the last streamed name +0x54, numLoops, interrupt = 1).
    /// </summary>
    public AnimationHandle? ReplayLastAnimation(double nowMs, int numLoops = 1)
    {
        lock (_gate)
        {
            _nowMs = nowMs;
            // fidelity: M5-054 — string overload 0x0057B14E, with the native empty-name gate at 0x0057B14A.
            var clip = _lastStreamedName.Length == 0 ? null : Catalog?.GetAnimation(_lastStreamedName);
            byte tag = SetStreamingAnimationLocked(clip, numLoops, interrupt: true);
            return tag == 0 ? null : _handle;
        }
    }

    // fidelity: M5-008
    internal int VerifyFailedReturnFalse(string key, string text)
    {
        SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, key, text);
        Cozmo.Transport.EngineErrorState.ErrorFlagSet = true;
        // sDumpCallstack is BX LR, 0x0080B0A6; no debug-break call.
        FlushSourceLogger?.Invoke();
        return 0;
    }

    /// <summary>
    /// A4..A9 SetStreamingAnimation. A4: streaming and a non-null newcomer without interrupt → NotInterrupting, 0.
    /// A5: streaming (and null or interrupt) → Aborting and Abort; nothing streaming: a null newcomer → Abort, a
    /// non-null one → Abort only with an idle animation set; then +0x38 = the newcomer. A6: a null newcomer sets +0x73
    /// when there was an old animation and returns 0. A8: a live animation with numLoops ≠ 1 is forced to 1. A9: the name
    /// to +0x54, a new tag (IncrementTagCtr, 1..0xFE), InitStream(anim, tag), +0x68 = numLoops, +0x6C = 0; the tag is
    /// returned.
    /// </summary>
    // fidelity: M9-029
    internal bool RejectCustomSong(string name)
    {
        if (name != "cozmo_sings_custom") return false;
        Log?.Invoke("MISSING: M9-029 cozmo_sings_custom is CodeLab/internal SDK only; custom-song play is unsupported");
        return true;
    }

    private long _streamMutationEpoch;
    private byte SetStreamingAnimationLocked(AnimationClip? clip, int numLoops, bool interrupt, Func<bool>? scopedCurrent=null, WwiseRobotAudioPath? speechPath=null)
    {
        if (clip is not null && RejectCustomSong(clip.Name)) return 0;
        if(scopedCurrent is not null && !scopedCurrent())return 0;
        var old = _streaming;
        if (old is not null && clip is not null && !interrupt)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, "Unnamed", "AnimationStreamer.SetStreamingAnimation.NotInterrupting", $"Already streaming {_streamingClip?.Name}, will not interrupt with {clip.Name}");
            return 0;
        }
        long operation=++_streamMutationEpoch;
        bool Current()=>scopedCurrent is null || (scopedCurrent() && _streamMutationEpoch==operation);
        if (old is not null)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, "Unnamed", "AnimationStreamer.SetStreamingAnimation.Aborting", $"Animation {clip?.Name ?? "NULL"} is interrupting animation {old.Name}");
            if(!Current() || !AbortLocked(Current))return 0;
        }
        else if (clip is null || _idleAnim is not null)
        {
            if(!AbortLocked(Current))return 0;
        }

        // the old animation's handle ends here
        if (old is not null)
            EndHandleLocked(clip is null ? AnimationEndReason.Cancelled : AnimationEndReason.Replaced);
        if(!Current())return 0;

        _authoredNextPath=null;
        _authoredOwnerCurrent=null;
        _streaming = clip is null ? null : StreamAnimation.Of(clip);
        _streamingClip = clip;
        if (clip is null)
        {
            if (old is not null) _abortedToNothing = true;       // A6
            return 0;
        }
        if (_streaming!.IsLive && numLoops != 1)
        {
            _ = VerifyFailedReturnFalse("AnimationStreamer.SetStreamingAnimation.LoopingLiveAnimation",
                $"VERIFY(numLoops == 1): Animation {clip.Name} is marked 'live' but numLoops={numLoops}. Clamping to 1.");
            numLoops = 1;                                          // A8
            if(!Current())return 0;
        }
        _lastStreamedName = clip.Name;
        byte tag = IncrementTagCtr();
        if(!InitStreamLocked(_streaming, tag,Current,speechPath))
        {
            if (speechPath is not null && Current()) { _streaming = null; _streamingClip = null; _tag = 0; }
            return 0;
        }
        _numLoops = numLoops;
        _loopCounter = 0;

        _generation++;
        _handle = new AnimationHandle(clip.Name, clip.Tracks) { Generation = _generation, Tag = tag };
        AudioFramesSent = 0;
        AudioStops = 0;
        KeyframesFired = 0;
        PositionMs = 0;
        return tag;
    }

    /// <summary>
    /// IncrementTagCtr (A9, 0x0057B660..0x0057B672): +0x70 incremented, again while the value it came from was above
    /// 0xFD, so the tags cycle 1..0xFE (0 and 0xFF are never produced).
    /// </summary>
    private byte IncrementTagCtr()
    {
        byte from;
        do
        {
            from = _tagCounter;
            _tagCounter = unchecked((byte)(_tagCounter + 1));
        }
        while (from > 0xFD);
        return _tagCounter;
    }

    private void EndHandleLocked(AnimationEndReason reason)
    {
        var name = _streamingClip?.Name ?? "";
        var h = _handle;
        _handle = null;
        _generation++;
        try { _sink.Finished(name, reason == AnimationEndReason.Completed); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        h?.Complete(reason);
    }

    /// <summary>Stops the streaming animation: SetStreamingAnimation(null, 0, true). Returns false when nothing streamed.</summary>
    public bool Stop()
    {
        lock (_gate)
        {
            if (_streaming is null) return false;
            SetStreamingAnimationLocked(null, 0, interrupt: true);
            return true;
        }
    }

    /// <summary>Stops the streaming animation only if it is still the one <paramref name="generation"/> names.</summary>
    public bool StopIfCurrent(long generation)
    {
        lock (_gate)
        {
            if (_streaming is null || _handle?.Generation != generation) return false;
            SetStreamingAnimationLocked(null, 0, interrupt: true);
            return true;
        }
    }
    internal bool ClearStreamIfClipMatches(AnimationClip? clip, Func<bool>? current = null)
    {
        lock(_gate)
        {
            // PlayAnimation dtor 0x00543DB2..C8 compares semantic clip identity,
            // including null==null, independently of a ticket's generation/completion.
            if(current?.Invoke()==false || !ReferenceEquals(_streamingClip,clip))return false;
            SetStreamingAnimationLocked(null,1,interrupt:true,current);
            return current?.Invoke()!=false;
        }
    }

    internal void SubmitMissingClip(int numLoops, bool interrupt, Func<bool> current)
    {
        // 0x00543F7C..0x00543F9A forwards a failed container lookup to SetStreamingAnimation.
        lock (_gate) SetStreamingAnimationLocked(null, numLoops, interrupt, current);
    }

    // ================================================================== Abort (A22..A24)

    // fidelity: M5-036 — what the robot does with AbortAnimation, Start without End, locked tracks and its start/end
    // echoes is robot-side (HARDWARE_ONLY), observed in acceptance/hardware/20261020-211745-M5-HW-87b83f.

    /// <summary>
    /// A22..A24 Abort: with +0xA0 ≠ 0 the AnimationAborted{tag} broadcast (→ AbortAnimation 0x8D, A23); nothing more
    /// when neither +0x38 nor +0x34 is set; otherwise the current FaceAnimation keyframe's frame index reset to 0,
    /// startSent = endSent = 0, and the audio animation aborted and cleared. +0x38, +0xA0 and the send buffer are not
    /// cleared, and the streamer sends nothing itself.
    /// </summary>
    private bool AbortLocked(Func<bool>? current=null)
    {
        if (_tag != 0)
        {
            try { AnimationAborted?.Invoke(_tag); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
            if(current is not null && !current())return false;
        }
        if (_streaming is null && _idleAnim is null) return true;
        var anim = _streaming ?? _idleAnim!;
        SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, "Unnamed", "AnimationStreamer.Abort", $"Tag={_tag} {(_streaming != null ? "Streaming" : "Idle")}:{anim.Name} hasFramesLeft={(anim.HasFramesLeft ? 1 : 0)} audioComplete={(_audio is null || _audio.IsComplete ? 1 : 0)} startSent={(_startSent ? 1 : 0)} endSent={(_endSent ? 1 : 0)} sendBuffer={Stream.TagNames}");
        if(current is not null && !current())return false;
        if (anim.FaceAnim.Current is { } fa) fa.FaceAnimIndex = 0;
        _startSent = false;
        _endSent = false;
        _audio?.Abort();
        _audio = null;
        return true;
    }

    // ================================================================== InitStream (A10..A12)

    /// <summary>
    /// A10..A12 InitStream(anim, tag): Animation::Init; +0xA0 = tag; +0x80 = now; both _firstScanLine values toggled when
    /// the name differs from +0x1C8 or now + GetLastKeyFrameEndTime − +0x1D4 &gt; 30000 (unsigned), then +0x1D4 = now;
    /// +0x1C8 = the name; +0x84 = +0x80; a non-empty send buffer dropped with SendBufferNotEmpty; endSent = IsEmpty,
    /// startSent = 0; the audio animation created; for a non-live animation RemoveKeepFaceAlive(99). Nothing is sent.
    /// </summary>
    private bool InitStreamLocked(StreamAnimation anim, byte tag,Func<bool>? current=null, WwiseRobotAudioPath? speechPath=null)
    {
        anim.Init();
        _tag = tag;
        _startMs = (long)_nowMs;
        if (anim.Name != _lastInitName || unchecked((uint)(_startMs + anim.LastKeyFrameEndTime - _lastToggleMs)) > 30000u)
        {
            _scanLines.Drawer = 1 - _scanLines.Drawer;
            _scanLines.FaceAnimation = 1 - _scanLines.FaceAnimation;
            _lastToggleMs = _startMs;
        }
        _lastInitName = anim.Name;
        _streamMs = _startMs;
        if (!Stream.IsEmpty)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, "Unnamed", "Animation.Init.SendBufferNotEmpty", "Expecting SendBuffer to be empty. Will clear.");
            if(current is not null && !current())return false;
            Stream.ClearSendBuffer();      // ClearSendBuffer: dropped, not sent (A12)
            if(current is not null && !current())return false;
        }
        _endSent = anim.IsEmpty;
        _startSent = false;
        var audio = CreateAudioAnimationLocked(anim,current,speechPath);
        if(current is not null && !current()) { audio?.Abort(); return false; }
        if (speechPath is not null && audio is not SpeechAudioAnimation) return false;
        _audio = audio;
        // M9 owns CreateCustomSong and its "About to play the custom song" info; no M5 custom-song path.
        if (!anim.IsLive) _tlc.RemoveKeepFaceAliveGuarded(99,current);
        if(current is not null && !current())return false;
        _seamDueMs = _nowMs;
        if (_diagnosticObserver is { } observe)
        {
            AnimationTrack tracks = AnimationTrack.None;
            if (!anim.Head.IsEmpty) tracks |= AnimationTrack.Head;
            if (!anim.Lift.IsEmpty) tracks |= AnimationTrack.Lift;
            if (!anim.Body.IsEmpty || !anim.TurnTo.IsEmpty) tracks |= AnimationTrack.Body;
            if (!anim.FaceAnim.IsEmpty || !anim.ProcFace.IsEmpty) tracks |= AnimationTrack.Face;
            if (!anim.RobotAudio.IsEmpty || !anim.DeviceAudio.IsEmpty || speechPath is not null) tracks |= AnimationTrack.Audio;
            if (!anim.Backpack.IsEmpty) tracks |= AnimationTrack.Lights;
            if (!anim.Event.IsEmpty) tracks |= AnimationTrack.Event;
            // Instrumentation only. A subscriber enqueues this immutable identity;
            // CA/CB remain the source of robot-start/end narration.
            observe(new AnimationClipInitializedObservation(System.Diagnostics.Stopwatch.GetTimestamp(),
                tag, anim.Name, anim.LastKeyFrameEndTime, tracks));
        }
        return true;
    }

    // fidelity: M6-028
    /// <summary>
    /// <c>RobotAudioClient::CreateAudioAnimation(anim)</c> 0x00599FF0, the call InitStream makes (A12). An audio animation that is still current is aborted and cleared first
    /// (0x00599FF8..0x0059A06C; the engine also logs "CurrentAnimation '%s' state: %s is NOT Null when creating a new animation", which needs the engine's
    /// state names and is not built for this stand-in). Then the output source byte decides (0x0059A070..0x0059A0B6):
    /// <list type="bullet">
    /// <item>2 (PlayOnRobot) constructs <c>RobotAudioAnimationOnRobot</c> (game object 7): the stand-in <see cref="AudioAnimation"/> streams its frames to the robot.</item>
    /// <item>1 (PlayOnDevice) constructs <c>RobotAudioAnimationOnDevice</c> (game object 6), whose <c>PopRobotAudioMessage</c> 0x00597514 stores a null result first (0x00597530),
    /// so no audio message ever goes to the robot (silence in every frame); its base <c>InitAnimation</c> 0x00596814 runs the RobotAudio track to its end
    /// (<c>MoveToNextKeyFrame</c> until the iterator is the end, 0x00596898..0x00596914). The device-side playback it schedules (the keyframe events posted through
    /// <c>Dispatch::After</c>, 0x00597562..0x005975A2) has no device audio output in this stack and is reported MISSING once per process (ReportMissing dedupes by message); the audio-reference draws InitAnimation
    /// makes per keyframe are made here before the M6 playback handoff.</item>
    /// <item>0 (None) clears the animation's RobotAudio track and creates nothing (0x0059A11C..0x0059A12E).</item>
    /// <item>any other value creates nothing and leaves the track (0x0059A07E, 0x0059A130).</item>
    /// </list>
    /// A scheduler with no client (<see cref="OutputSource"/> null) keeps the on-robot stand-in.
    /// </summary>
    private IAudioAnimation? CreateAudioAnimationLocked(StreamAnimation anim,Func<bool>? current=null,WwiseRobotAudioPath? speechPath=null)
    {
        if (_audio is not null) { _audio.Abort(); if(current is not null && !current())return null; _audio = null; }
        if (OutputSource is not { } provider)
        {
            return (current is not null && !current()) || speechPath is not null
                ? null : CreateFixtureAudioAnimation(anim);
        }
        var source = provider();
        var runtime = source == RobotAudioOutputSource.PlayOnRobot && speechPath is null && AudioSource is null
            ? RuntimeAudioSource?.Invoke() : null;
        if (current is not null && !current()) return null;
        switch ((byte)(source ?? RobotAudioOutputSource.None))
        {
            case 2:
                if (speechPath is not null)
                    return anim.RobotAudio.IsEmpty ? null : new SpeechAudioAnimation(this, anim.RobotAudio, speechPath);
                if (runtime is { } native)
                {
                    var events = ReadAuthoredAudio(this, anim.RobotAudio);
                    if (events.Count != 0) return new RuntimeAudioAnimation(this, anim.Name, native.Audio, native.Current, events);
                    LogAudioNotNeeded(anim.Name);
                    return null;
                }
                return CreateFixtureAudioAnimation(anim);
            case 1:
                if (speechPath is not null) return null;
                if (CreateFixtureAudioAnimation(anim) is null) return null;
                if (!_reportedDeviceAudio)
                {
                    _reportedDeviceAudio = true;
                    Log?.Invoke("warning: MISSING: RobotAudioClient::CreateAudioAnimation: the output source is 1 (PlayOnDevice): RobotAudioAnimationOnDevice (0x005974B0..0x00597687) posts the keyframe events on the device through Dispatch::After (0x00597562..0x005975A2); this stack has no device audio output, so no sound plays, and no audio is streamed to the robot (M6-028); the M5-017 draws were made at InitStream");
                }
                return null;
            case 0:
                if (speechPath is not null) return null;
                anim.RobotAudio.Clear();
                return null;
            default:
                return null;
        }
    }

    private AudioAnimation? CreateFixtureAudioAnimation(StreamAnimation anim)
    {
        var audio = new AudioAnimation(this, anim.RobotAudio);
        if (!audio.IsComplete) return audio;
        LogAudioNotNeeded(anim.Name);
        return null;
    }

    // InitAnimation sets state 4 for an empty selected event vector (0x00596916..0x0059694E).
    // CreateAudioAnimation drops the resulting owner and logs this before returning (0x0059A0BA..0x0059A118).
    private void LogAudioNotNeeded(string name) =>
        SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, "Audio",
            "RobotAudioClient.CreateAudioAnimation", $"Audio is not needed right now for animation: {name}");

    // ================================================================== idle stack (A30)

    // fidelity: M5-027, M5-057 — the host API supplies PushIdleAnimation(ProceduralLive) (app input).
    /// <summary>PushIdleAnimation(T, lock) (A30): pushed; T = Count clears +0x34 and +0x64.</summary>
    public void PushIdleAnimation(AnimationTrigger trigger, string lockName)
    {
        lock (_gate)
        {
            if (trigger == IdleCount) { _idleAnim = null; _idleInitialised = false; }
            _idleStack.Add((trigger, lockName));
            _idleOwners.Add(null);
            _idleMutationVersion++;
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, "Animations", "AnimationStreamer.PushIdleAnimation", $"Setting idle animation to '{trigger}'.");
        }
    }

    internal void PushScopedIdle(AnimationTrigger trigger,string name,ScopedAcquisition lease)
    {
        lock(_gate)
        {
            if(!lease.Active)return;
            if(trigger==IdleCount){_idleAnim=null;_idleInitialised=false;}
            _idleStack.Add((trigger,name));_idleOwners.Add(lease);_idleMutationVersion++;
        }
        SourceLogDispatch.GetSink(SourceLog,Log)?.Invoke(EngineLogLevel.Info,"Animations","AnimationStreamer.PushIdleAnimation",$"Setting idle animation to '{trigger}'.");
    }

    internal void RemoveScopedIdle(string name,ScopedAcquisition lease,double nowMs)
    {
        object selected=new(); string? warning=null; long selectionVersion;
        lock(_gate)
        {
            _nowMs=nowMs;
            if(_idleStack.Count<=1)return;
            int index=-1;
            for(int i=0;i<Math.Min(_idleStack.Count,1000);i++)
                if(lease.Completed ? _idleStack[i].Lock==name : ReferenceEquals(_idleOwners[i],lease))index=i;
            if(index<0)return;
            // Mark the exact entry before a warning callout can stop/restart and change the stack.
            _idleOwners[index]=selected;
            selectionVersion=_idleMutationVersion;
            if(index!=_idleStack.Count-1)
                warning=$"The animation {_idleStack[index].Lock} was removed with lock name {name}, but other idles were above it";
        }
        if(warning is not null)SourceLogDispatch.GetSink(SourceLog,Log)?.Invoke(EngineLogLevel.Warning,null,"AnimationStreamer.RemoveIdleAnimation.AnimationRemovedFromMiddleOfStack",warning);
        lock(_gate)
        {
            int index=_idleOwners.FindIndex(item=>ReferenceEquals(item,selected));
            if(index<0 || _idleStack.Count<=1)return;
            _idleStack.RemoveAt(index);_idleOwners.RemoveAt(index);_idleMutationVersion++;
            if(_idleMutationVersion!=selectionVersion+1)return;
            if(TopTrigger==IdleCount)
            {
                long version=_idleMutationVersion;
                if(_idleAnim is not null && _streaming is null)SetStreamingAnimationLocked(_neutral,1,interrupt:true,()=>_idleMutationVersion==version);
                if(version!=_idleMutationVersion)return;
                _idleAnim=null;_idleInitialised=false;
            }
        }
    }

    /// <summary>
    /// RemoveIdleAnimation(lock) (A30, R-ANIM 9a3): refuses to pop the last entry (1); a lock not found warns and returns
    /// 1; removing from the middle warns. Only when the new top is Count (0x0057BD42..0x0057BD44; a non-Count new top
    /// branches to the epilogue at 0x0057BD70) does it, when an idle plays and nothing streams,
    /// SetStreamingAnimation(neutral, 1, true, false), and then unconditionally clear +0x34 and +0x64
    /// (0x0057BD64..0x0057BD6A). A non-Count new top leaves both untouched. Returns 0 on success.
    /// </summary>
    public int RemoveIdleAnimation(string lockName, double nowMs)
    {
        lock (_gate)
        {
            _nowMs = nowMs;
            if (_idleStack.Count == 1) { SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "AnimationStreamer.RemoveIdleAnimation.WillNotPopLast", $"Refusing to pop default idle animation '{_idleStack[0].Trigger}' for lockName {lockName}"); return 1; }
            if (_idleStack.Count == 0) { SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.RemoveIdleAnimation.NoStack", "Trying to pop an idle animation, but the stack is empty"); Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak(); return 1; }
            int i = -1;
            for (int at = 0; at < Math.Min(_idleStack.Count, 1000); at++) if (_idleStack[at].Lock == lockName) i = at;
            if (_idleStack.Count >= 1000)
            { SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "LoopBoundOverflow", "../../../../engine/animations/animationStreamer.cpp:528"); Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak(); }
            if (i < 0)
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "AnimationStreamer.RemoveIdleAnimation.NoLockNameFoundInStack", $"Attempted to remove idle with lock name {lockName}, but not found");
                return 1;
            }
            if (i != _idleStack.Count - 1)
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "AnimationStreamer.RemoveIdleAnimation.AnimationRemovedFromMiddleOfStack", $"The animation {_idleStack[i].Lock} was removed with lock name {lockName}, but other idles were above it");
            _idleStack.RemoveAt(i);
            _idleOwners.RemoveAt(i);
            _idleMutationVersion++;
            if (TopTrigger == IdleCount)
            {
                if (_idleAnim is not null && _streaming is null)
                    SetStreamingAnimationLocked(_neutral, 1, interrupt: true);
                _idleAnim = null;                                // 9a3: +0x34 = 0, inside the Count branch
                _idleInitialised = false;                        // 9a3: +0x64 = 0, inside the Count branch
            }
            return 0;
        }
    }

    // ================================================================== the live animation seam (M7-017)

    /// <summary>
    /// A test and tool seam: appends a keyframe to the live animation (+0xA8) as UpdateLiveAnimation's AddKeyFrameToBack
    /// does. It does not push ProceduralLive and does not stand in for the streamer's own generator: the engine has no
    /// pusher of ProceduralLive (0x198; check 2 section 1.8, a RECOVERABLE_GAP), the app-to-engine PushIdleAnimation message is supplied by the stack API; a caller that wants the live path
    /// pushes it through <see cref="PushIdleAnimation"/>, and the keyframe then goes out in the Updates that follow
    /// (A29). Refused (false) while an animation streams. Nothing is sent here.
    /// </summary>
    // fidelity: M7-017
    public bool StreamLive(Keyframe k, double nowMs)
    {
        lock (_gate)
        {
            _ = nowMs;
            if (_streaming is not null) return false;
            _streamMutationEpoch++;
            _live.Log = Log;
            _live.SourceLog = SourceLog;
            return _live.AddLive(k);
        }
    }

    // ================================================================== Update

    /// <summary>One engine Update of the streamer (see the class summary).</summary>
    public int Advance(double nowMs) => Advance(nowMs, (long)(nowMs * 1_000_000.0));

    // fidelity: M5-042 — Update's VizManager::SetText and CozmoContext::SetSdkStatus calls are not reproduced.
    internal int Advance(double nowMs, long nowNs)
    {
        using var clipLog = Eye.UseWarningLog(Log, SourceLog);
        lock (_gate)
        {
            _streamMutationEpoch++;
            _nowMs = nowMs;
            _live.Log = Log;
            _live.SourceLog = SourceLog;
            // fidelity: M7-016, M7-017
            // The engine's clock is a float32 (GetCurrentTimeInSeconds returns it in r0, 0x0057D02A..0x0057D02E).
            float nowSec = _nowSec = (float)(nowNs / 1e9);

            // A31: the keep-alive block (0x0057CF6A..0x0057CFF4): gate A +0x88 > 0, TrackLayerComponent::Update, gate B +0x38
            // == 0, gate C: now - +0x88 (vsub.f32) is not <= +0x1C0 (vcmpe.f32, it le) unless the idle is the live animation
            if (_lastStreamSec > 0)
            {
                _tlc.Update();
                if (_streaming is null
                    && (ReferenceEquals(_idleAnim, _live) || (_idleAnim is null && !((nowSec - _lastStreamSec) <= _keepAliveTimeoutSec))))
                {
                    if (_abortedToNothing)
                    {
                        SetStreamingAnimationLocked(_neutral, 1, interrupt: true);
                        _abortedToNothing = false;
                    }
                    EnsureDefaultParamsLocked();
                    _tlc.KeepFaceAlive(LiveIdleParameters);
                }
            }

            // A13: the streaming branch
            if (_streaming is not null)
            {
                _idleMs = 0;
                if (_endSent && !_streaming.HasFramesLeft && Stream.IsEmpty)
                {
                    _loopCounter=unchecked(_loopCounter+1);
                    if (unchecked((uint)(_numLoops - 1)) >= unchecked((uint)_loopCounter))
                    {
                        if (_authoredNextPath is { } next)
                        {
                            var originalStream=_streaming;
                            long originalEpoch=_streamMutationEpoch;
                            bool SameStream() => _streamMutationEpoch==originalEpoch && ReferenceEquals(_streaming,originalStream);
                            bool CurrentLoop() => _authoredOwnerCurrent?.Invoke() == true && SameStream();
                            void DropStale()
                            {
                                if (!SameStream()) return;
                                EndHandleLocked(AnimationEndReason.Cancelled);
                                if (!SameStream()) return;
                                _streaming=null; _streamingClip=null; _authoredNextPath=null; _authoredOwnerCurrent=null;
                            }
                            if (!CurrentLoop()) { DropStale(); return 0; }
                            void FailLoop()
                            {
                                if (!CurrentLoop()) return;
                                Log?.Invoke("M1-034 authored audio loop initialization failed; stream retired");
                                if (!CurrentLoop()) return;
                                EndHandleLocked(AnimationEndReason.Error);
                                if (!CurrentLoop()) return;
                                _streaming=null; _streamingClip=null; _authoredNextPath=null; _authoredOwnerCurrent=null;
                            }
                            WwiseRobotAudioPath path;
                            try { path=next(); }
                            catch (ObjectDisposedException) { FailLoop(); return 0; }
                            if (!CurrentLoop()) { path.RetireWithoutAbort(); DropStale(); return 0; }
                            _authoredAudioPath=path;
                            if (!InitStreamLocked(originalStream,_tagCounter,CurrentLoop,path))
                            {
                                path.RetireWithoutAbort();
                                if (ReferenceEquals(_authoredAudioPath,path)) _authoredAudioPath=null;
                                if (CurrentLoop()) FailLoop(); else DropStale();
                            }
                        }
                        else InitStreamLocked(_streaming, _tagCounter);
                        return 0;
                    }
                    else
                    {
                        _streaming = null;
                        _authoredNextPath=null; _authoredOwnerCurrent=null;
                        EndHandleLocked(AnimationEndReason.Completed);
                        _streamingClip = null;
                        return LayersOrFlushLocked(); // X3–X5: no idle test in the exhaustion tick.
                    }
                }
                else
                {
                    int result = UpdateStreamLocked(_streaming, storeFace: true);
                    _idleInitialised = false;
                    _lastStreamSec = nowSec;
                    return result;
                }
            }

            return NoAnimationPathLocked();
        }
    }

    /// <summary>
    /// The lazy default-set the engine runs in the keep-alive block (0x0057CFDA..0x0057CFEA) and at the start of every
    /// GetParam&lt;T&gt; (0x0057DCE6..0x0057DCF4, 0x0057DD32..0x0057DD40): when +0x04 is clear, set it and call vtable slot 0,
    /// SetDefaultParams.
    /// </summary>
    private void EnsureDefaultParamsLocked()
    {
        LiveIdleParameters.EnsureDefaults();
    }

    /// <summary>
    /// A28, A29, A36, gap4 L8: the no-animation path. With the idle stack empty or its top Count: StreamLayers when layers
    /// exist, otherwise a non-empty buffer is flushed and, started, emptied and not ended, EndOfAnimation (Q1.9); nothing
    /// more. Any other top goes straight to the idle (0x0057D03A..0x0057D04C branch to 0x0057D064; the flush at 0x0057D122
    /// is reached only from 0x0057D056), which neither flushes nor sends an End: an InitStream drops the leftovers (A12).
    /// </summary>
    private float _nowSec;

    private int NoAnimationPathLocked()
    {
        var top = TopTrigger;
        if (top == IdleCount) return LayersOrFlushLocked();
        int result = 0;
        bool skipNullIdleTail = false;

        var old = _idleAnim;
        if (top == AnimationTrigger.ProceduralLive)
        {
            // L8: +0x194 = 1, +0x34 = the live animation, UpdateLiveAnimation first; then the tail below
            _liveFlag = true;
            _idleAnim = _live;
            // fidelity: M7-017
            // 0x0057D086..0x0057D0E6: a nonzero result is an sErrorF and the error flag, then straight to the function's
            // return (0x0057D032) with that result: no tail (no InitStream, no UpdateStream, no +0x44 change).
            // P05 (0x0057D084..0x0057D0E6): a nonzero generator result is an sErrorF
            // ("AnimationStreamer.Update.LiveUpdateFailed", "Failed updating live animation from current robot
            // state."), it sets the process-global error flag _errG (GOT 0x0103E790 = 0x0105DD34), then returns
            // straight to the function's epilogue (0x0057D032) with that result: no idle tail (no InitStream, no
            // UpdateStream, no +0x44 change).
            int liveResult = UpdateLiveAnimationLocked();
            if (liveResult != 0)
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.Update.LiveUpdateFailed", "Failed updating live animation from current robot state.");
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                return liveResult;
            }
        }
        else
        {
            // A29: a new idle is picked when there is none, the current one ended, or +0x64 = 0
            bool ended = _idleAnim is not null && _endSent && !_idleAnim.HasFramesLeft && Stream.IsEmpty;
            if (_idleAnim is null || ended || !_idleInitialised)
            {
                var catalog = Catalog;
                if (catalog is not null && catalog.HasAnimationForTrigger(top))
                {
                    var picked = PickIdleLocked(catalog, top);
                    if (picked is null)
                    {
                        _idleAnim = null;                // Q1: 0x0057D29A, 0x0057D356
                        return 1;
                    }
                    _idleAnim = picked;
                }
                else if (old is null && catalog is not null)
                {
                    // fidelity: M5-027 — M1-034 null-idle departure (operator, 2026-10-12), D4.
                    // 0x0057D218 -> 0x0057D3EE -> InitStream(null, 0xFF); Animation::Init dereferences null. The whole
                    // tail 0x0057D3EE..0x0057D446 is skipped, including the +0x44 += 60 at 0x0057D442..0x0057D446.
                    skipNullIdleTail = true;
                    if (!_nullIdleSkipReported)
                    {
                        _nullIdleSkipReported = true;    // one visible line per entry into this state, not per tick
                        Log?.Invoke($"Idle tail skipped (M1-034): original dereferences null for unmapped idle trigger {top} (M5-027, 0x0057D3FE -> 0x00577BC6)");
                    }
                }
                // Q1: the native no-animation branch reaches the tail; the approved null-idle skip below survives it.
            }
        }

        if (_idleAnim is not null)
        {
            // C4 (0x0057D3F0..0x0057D412): InitStream(idle, 0xFF) when the previous idle is not this one, or +0x64 == 0
            // (every streaming Update clears it, A13), or the idle has ended; otherwise UpdateStream
            bool init = !ReferenceEquals(old, _idleAnim) || !_idleInitialised
                        || (_endSent && !_idleAnim.HasFramesLeft && Stream.IsEmpty);
            if (init)
            {
                InitStreamLocked(_idleAnim, LiveAnimationTag);
                _idleInitialised = true;
            }
            else
            {
                result = UpdateStreamLocked(_idleAnim, storeFace: false);
                _lastStreamSec = _nowSec;         // B3: +0x88 = now after the idle's UpdateStream (0x0057D428..0x0057D43E)
            }
        }
        if (skipNullIdleTail) return result;      // M1-034 null-idle departure: the native tail never completes
        _nullIdleSkipReported = false;
        _idleMs += 60;                            // 0x0057D442..0x0057D446
        return result;
    }

    private int LayersOrFlushLocked()
    {
        if (_tlc.HaveLayersToSend) return StreamLayersLocked();
        if (Stream.RobotMessageCount == 0) return 0;
        SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "AnimationStreamer.Update.SendBufferNotEmpty", $"Expect send buffer to be emptied by UpdateStream or StreamFaceLayers by now, has {Stream.RobotMessageCount} messages");
        RefreshBudget();
        int result = DrainResultCode();
        if (result != 0) SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "AnimationStreamer.Update.SendBufferedMessagesFailed", $"Could not send {Stream.RobotMessageCount} remaining messages in send buffer");
        if (_startSent && Stream.IsEmpty && !_endSent) return SendEndOfAnimationLocked();
        return result;
    }
    private int DrainResultCode() => Stream.Drain() == StreamSendBuffer.DrainResult.SendError ? 1 : 0; // U5, M3 result interface.

    /// <summary>
    /// A29 picking: GetAnimationForTrigger → GetAnimationNameFromGroup(strict = false) → GetAnimation. An empty name or a
    /// null animation is an error; the stack is not popped.
    /// </summary>
    private StreamAnimation? PickIdleLocked(IAnimationCatalog catalog, AnimationTrigger trigger)
    {
        string group = catalog.GetAnimationForTrigger(trigger);
        string name = catalog.GetAnimationNameFromGroup(group, strict: false);
        // fidelity: M5-054 — idle lookup 0x0057D292; retains the separate empty-name gate.
        var clip = name.Length == 0 ? null : catalog.GetAnimation(name);
        if (clip is null)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null,
                name.Length == 0 ? "AnimationStreamer.Update.EmptyIdleAnimationFromGroup" : "AnimationStreamer.Update.InvalidIdleAnimationFromGroup",
                name.Length == 0 ? $"Returned empty animation name for group {trigger}. Popping the group."
                : $"Returned null animation for name '{name}' from group '{group}'. Popping the group.");
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            return null;
        }
        SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Debug, "Unnamed", "AnimationStreamer.Update.SelectedNewIdle", $"Selected idle animation '{name}' from group '{group}'");
        return StreamAnimation.Of(clip);
    }

    // live-idle timers (gap4 L1): +0x198/+0x19C/+0x1A0 durations, +0x1A4/+0x1A8/+0x1AC spacings, +0x1C4 the eye-shift tag
    /// <summary>C4: the engine's rad-to-deg float 0x42652EE1 (180/π), [0x0057DB2C].</summary>
    internal static readonly float RadToDeg = BitConverter.Int32BitsToSingle(0x42652EE1);

    /// <summary>vcvt.s32.f32: truncation toward zero, saturating, NaN to 0 (0x0057D838..0x0057D84E).</summary>
    internal static int VcvtS32(float f) => float.IsNaN(f) ? 0 : f >= 2147483648f ? int.MaxValue : f <= -2147483648f ? int.MinValue : (int)f;

    private int _bodyDurMs, _liftDurMs, _headDurMs, _bodySpacingMs, _liftSpacingMs, _headSpacingMs;
    private byte _liveEyeShiftTag;

    // fidelity: M5-030, M7-008, M7-009, M7-010
    /// <summary>
    /// UpdateLiveAnimation (gap4 L1..L7). Gates, with no decrement when one fails: +0x194; +0x44 ≥ GetParam&lt;int&gt;(2)
    /// (unsigned); DockingComponent+4 (picking or placing) clear. Then per track, body → lift → head: while the
    /// MovementComponent flag (moving / lift not in position / head not in position) is set, the track is locked, the lift
    /// is carrying, or duration + spacing &gt; 0, the duration loses 60; otherwise a keyframe is generated with the draws in
    /// the L4..L6 order on the context RNG, appended to the live animation with trigger 0 and no order check
    /// (AddKeyFrameToBack, L7), and the spacing drawn on success. Returns 1 when an append fails.
    /// </summary>
    private int UpdateLiveAnimationLocked()
    {
        // G1 (0x0057D606): the live flag +0x194, set by the ProceduralLive branch of Update before this call
        if (!_liveFlag) return 0;
        // GetParam<int>(2) runs the lazy default-set first (0x0057DCE6..0x0057DCF4)
        EnsureDefaultParamsLocked();
        var p = LiveIdleParameters;
        var inputs = LiveIdleInputs;
        int Pi(LiveIdleParam i) => VcvtS32(p[i]);                             // GetParam<int>: vcvt.s32.f32
        byte Pu8(LiveIdleParam i) => unchecked((byte)(uint)Math.Max(0f, p[i]));   // GetParam<u8>: vcvt.u32.f32
        if ((uint)_idleMs < (uint)Pi(LiveIdleParam.TimeBeforeWiggleMotions_ms)) return 0;
        if (inputs.PickingOrPlacing()) return 0;
        byte locked = inputs.LockedTracks();
        var rng = _contextRng;

        // body (L3, L4)
        if (inputs.Moving() || (locked & 4) != 0 || _bodyDurMs + _bodySpacingMs > 0) _bodyDurMs -= 60;
        else
        {
            _bodyDurMs = rng.RandIntInRange(Pi(LiveIdleParam.BodyMovementDurationMin_ms), Pi(LiveIdleParam.BodyMovementDurationMax_ms));
            int speedMax = Pi(LiveIdleParam.BodyMovementSpeedMinMax_mmps);
            short speed = unchecked((short)rng.RandIntInRange(-speedMax, speedMax));
            double r = rng.RandDblInRange(0.0, 1.0);
            string radius;
            if (r > (double)p[LiveIdleParam.BodyMovementStraightFraction])
            {
                int x = rng.RandIntInRange(0, 21);
                int y = rng.RandIntInRange(-10, 10);
                float xs = (float)(int)((speed < 0 ? -1 : 1) * x);
                _tlc.Face.AddOrUpdateEyeShift(ref _liveEyeShiftTag, "LiveIdleTurn", xs, y, 33, 64f, 32f, 1.1f, 0.85f, 0.1f);
                radius = "TURN_IN_PLACE";
            }
            else
            {
                if (_liveEyeShiftTag != 0) _tlc.Face.RemoveEyeShift(ref _liveEyeShiftTag, 0);
                radius = "STRAIGHT";
            }
            if (!_live.AddLive(new BodyKeyframe(0, unchecked((uint)_bodyDurMs), radius, speed)))
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.UpdateLiveAnimation.AddBodyMotionKeyFrameFailed", "");
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                return 1;
            }
            _bodySpacingMs = rng.RandIntInRange(Pi(LiveIdleParam.BodyMovementSpacingMin_ms), Pi(LiveIdleParam.BodyMovementSpacingMax_ms));
        }

        // lift (L3, L5)
        if (inputs.LiftNotInPosition() || (locked & 2) != 0 || _liftDurMs + _liftSpacingMs > 0 || inputs.Carrying()) _liftDurMs -= 60;
        else
        {
            _liftDurMs = rng.RandIntInRange(Pi(LiveIdleParam.LiftMovementDurationMin_ms), Pi(LiveIdleParam.LiftMovementDurationMax_ms));
            if (!_live.AddLive(new LiftKeyframe(0, unchecked((uint)_liftDurMs), Pu8(LiveIdleParam.LiftHeightMean_mm), Pu8(LiveIdleParam.LiftHeightVariability_mm))))
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.UpdateLiveAnimation.AddLiftHeightKeyFrameFailed", "");
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                return 1;
            }
            _liftSpacingMs = rng.RandIntInRange(Pi(LiveIdleParam.LiftMovementSpacingMin_ms), Pi(LiveIdleParam.LiftMovementSpacingMax_ms));
        }

        // head (L3, L6): the angle truncated, (s8)vcvt.s32.f32(robot+0x2FC · 0x42652EE1) (C4: [0x0057DB2C], 0x0057D838)
        if (inputs.HeadNotInPosition() || (locked & 1) != 0 || _headDurMs + _headSpacingMs > 0) _headDurMs -= 60;
        else
        {
            _headDurMs = rng.RandIntInRange(Pi(LiveIdleParam.HeadMovementDurationMin_ms), Pi(LiveIdleParam.HeadMovementDurationMax_ms));
            sbyte angle = unchecked((sbyte)VcvtS32(inputs.HeadAngleRad() * RadToDeg));
            if (!_live.AddLive(new HeadKeyframe(0, unchecked((uint)_headDurMs), angle, Pu8(LiveIdleParam.HeadAngleVariability_deg))))
            {
                SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.UpdateLiveAnimation.AddHeadAngleKeyFrameFailed", "");
                Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                return 1;
            }
            _headSpacingMs = rng.RandIntInRange(Pi(LiveIdleParam.HeadMovementSpacingMin_ms), Pi(LiveIdleParam.HeadMovementSpacingMax_ms));
        }
        return 0;
    }

    // ================================================================== UpdateStream (A14..A21)

    private void RefreshBudget()
    {
        int? framesPlayed = _sink.AudioFramesPlayed;
        if (framesPlayed is not null) Stream.UpdateAmountToSend(_sink.AnimBytesPlayed ?? 0, framesPlayed.Value);
        else Stream.Unlimited();
    }

    private bool Paced => _sink.AudioFramesPlayed is not null;

    /// <summary>The test seam's frame allowance for this call: 1 + floor(late / interval), at most 14.</summary>
    private int SeamFramesOwed()
    {
        if (Paced) return int.MaxValue;
        double interval = FrameInterval.TotalMilliseconds;
        double late = _nowMs - _seamDueMs;
        if (late < 0) { _seamDueMs = _nowMs; late = 0; }
        double maxDebt = StreamSendBuffer.AudioFramesAhead * interval;
        if (late > maxDebt) { _seamDueMs = _nowMs - maxDebt; late = maxDebt; }
        return Math.Min(1 + (int)Math.Floor(late / interval), StreamSendBuffer.AudioFramesAhead);
    }

    /// <summary>
    /// A15 ShouldProcessAnimationFrame: false with a non-empty buffer; with no audio animation, HasFramesLeft; with one,
    /// its Update(start, streamTime) and then its readiness (C16: ready, and a completed one is cleared).
    /// </summary>
    private bool ShouldProcessAnimationFrame(StreamAnimation anim)
    {
        if (Stream.RobotMessageCount != 0) return false;
        if (_audio is not { } audio) return anim.HasFramesLeft;
        audio.Update(_startMs, _streamMs);
        if (!ReferenceEquals(_audio, audio)) return false;
        if (audio.IsComplete)
        {
            audio.Completed();
            _audio = null;
            return true;
        }
        return audio.IsReady;
    }

    /// <summary>
    /// A14..A20 UpdateStream(anim, storeFace): an uninitialised animation is an error; the budgets refreshed and the
    /// leftovers flushed (a send error returns at once); frames built while ShouldProcessAnimationFrame holds, each drained,
    /// the stream time +33 after every drain that returned without a send error (A18); then, not processing and no
    /// frames left: with the audio complete, the buffer empty and the end not sent, EndOfAnimation directly when Start was
    /// sent, otherwise AudioSilence and StartOfAnimation buffered and drained (the End follows on a later Update).
    /// </summary>
    private int UpdateStreamLocked(StreamAnimation anim, bool storeFace)
    {
        if (!anim.Initialised)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "Animation.Update", $"{anim.Name}: Animation must be initialized before it can be played/updated.");
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            return 1;
        }
        // fidelity: M5-041
        // M5-041 DA1–DA4: one device keyframe on the wall timestamp, before budgets; PlayOnDevice is BX LR (M6 handoff).
        uint wall = unchecked((uint)_nowMs);
        if (anim.DeviceAudio.Current is { } device && unchecked((uint)_startMs + device.Trigger) <= wall)
            anim.DeviceAudio.MoveToNext();
        RefreshBudget();
        if (Stream.Drain() == StreamSendBuffer.DrainResult.SendError) return 1;       // A14

        int owed = SeamFramesOwed();
        int built = 0;
        bool processing = true;
        while (built < owed && (processing = ShouldProcessAnimationFrame(anim)))
        {
            BuildFrameLocked(anim, storeFace);
            built++;
            if (Stream.Drain() == StreamSendBuffer.DrainResult.SendError) return 1;   // A18: no step on a send error
            _streamMs += FrameStepMs;
            _seamDueMs += FrameInterval.TotalMilliseconds;
        }
        // The seam's allowance ran out while frames remain: the engine's next check would have built another.
        if (processing && Stream.IsEmpty && (_audio is not null || anim.HasFramesLeft)) return 0;

        // A20
        if (anim.HasFramesLeft) return 0;
        bool audioComplete = _audio is null || _audio.IsComplete;
        if (audioComplete && Stream.IsEmpty && !_endSent)
        {
            if (_startSent)
            {
                _audio?.Completed();
                _audio = null;                           // RobotAudioClient::ClearCurrentAnimation
                return SendEndOfAnimationLocked();
            }
            else
            {
                BufferAudioLocked(null);
                SendStartOfAnimationLocked();
                return DrainResultCode();
            }
        }
        return 0;
    }

    /// <summary>A21 SendStartOfAnimation: StartOfAnimation{+0xA0} buffered; startSent = 1, endSent = 0.</summary>
    // Observation only: immutable identity captured with this buffered start; byte Tag is not an action tag.
    internal readonly record struct StartWireObservation(long QueueId,long Generation,byte Tag,string? Clip);
    [ThreadStatic] private static StartWireObservation? _currentStartWireForTest;
    internal static StartWireObservation? CurrentStartWireForTest => _currentStartWireForTest;
    internal bool CaptureStartWireForTest;
    private long _startWireSequenceForTest;
    private readonly System.Collections.Concurrent.ConcurrentQueue<StartWireObservation> _sentStartWireForTest=new();
    internal StartWireObservation[] DrainSentStartWireForTest(){var result=new List<StartWireObservation>();while(_sentStartWireForTest.TryDequeue(out var item))result.Add(item);return result.ToArray();}
    private void SendStartOfAnimationLocked()
    {
        byte tag = _tag;
        string? name = _streamingClip?.Name ?? (tag == LiveAnimationTag ? _idleAnim?.Name : null);
        StartWireObservation? identity=CaptureStartWireForTest
            ? new(++_startWireSequenceForTest,_generation,tag,_streamingClip?.Name) : null;
        Buffer(StreamSizes.StartOfAnimation, false, () =>
        {
            var prior=_currentStartWireForTest;
            try { _currentStartWireForTest=identity; _sink.AnimationStarted(tag); }
            finally { _currentStartWireForTest=prior; }
        }, onSent: () =>
        {
            if (identity is { } sent) _sentStartWireForTest.Enqueue(sent);
            _diagnosticObserver?.Invoke(new AnimationStartSentObservation(
                System.Diagnostics.Stopwatch.GetTimestamp(), tag, name));
        }, tagName: "animStartOfAnimation");
        _startSent = true;
        _endSent = false;
    }

    /// <summary>
    /// SendEndOfAnimation (A20, 0x0057C448..0x0057C496; C12): directly, not budget-gated, counted as a frame plus its
    /// bytes; on success startSent = 0 and endSent = 1.
    /// </summary>
    private int SendEndOfAnimationLocked()
    {
        // fidelity: M3-012 (B-M5-32 hook: the direct End bypasses the C14 gate, 0x0057C464..0x0057C496; read only)
        var observer = _diagnosticObserver;
        long at = 0;
        (int Bytes, int Frames, long Epoch) gate = default;
        if (observer is not null) { at = System.Diagnostics.Stopwatch.GetTimestamp(); gate = Stream.GateSnapshot(); }
        bool sent = Stream.SendDirect(StreamSizes.EndOfAnimation, true, () => SafeSend(_sink.AnimationEnded));
        observer?.Invoke(new SendGateObservation(at, 0, gate.Epoch, (byte)RobotMessageId.AnimEndOfAnimation,
            StreamSizes.EndOfAnimation, true, gate.Bytes, gate.Frames, Admitted: false, Sent: sent, DirectBypass: true));
        if (!sent) return 1;
        _startSent = false;
        _endSent = true;
        return 0;
    }

    // ================================================================== one frame (A16, A17, A19)

    // fidelity: M3-015, M5-004, M5-005, M5-006, M5-013, M5-016, M5-025, M5-033
    /// <summary>
    /// One frame in the A16 order (0x0057C94E..0x0057CA7A): (1) the audio animation's frame; (2) ApplyLayersToAnim;
    /// (3) AudioSample or AudioSilence; (4) StartOfAnimation once; (5) Head, (6) Lift, (7) Event, (8) FaceAnimation;
    /// (9) the procedural face, only if (8) buffered nothing, the FaceAnimation track is at its end (A17) and the layered
    /// face flag is set; (10) BackpackLights (layered); (11) Body, (12) RecordHeading, (13) TurnToRecordedHeading.
    /// </summary>
    private void BuildFrameLocked(StreamAnimation anim, bool storeFace)
    {
        int start = (int)_startMs, t = (int)_streamMs;
        if (ReferenceEquals(anim, _streaming)) PositionMs = t - start;

        byte[]? sample = _audio?.PopFrame();                                        // (1)
        var consumed = new List<StreamKeyframe>();
        var consumedFaces = new List<FaceFrame>();
        var layered = _tlc.ApplyLayersToAnim(anim, start, t, sample, storeFace,
                                             consumed.Add, consumedFaces.Add);      // (2)
        BufferAudioLocked(layered.Audio ? layered.AudioSample : null);               // (3)
        if (!_startSent) SendStartOfAnimationLocked();                               // (4)

        Pull(anim.Head, start, t, k =>                                              // (5)
        {
            var h = (HeadKeyframe)k.Source;
            var deg = unchecked((sbyte)WithVariability(h.AngleDeg, h.VariabilityDeg));
            Buffer(StreamSizes.HeadAngle, false, () => _sink.Head(deg, h.DurationTimeMs), k, tagName: "animHeadAngle");
            return true;
        });
        Pull(anim.Lift, start, t, k =>                                              // (6)
        {
            if (KeepLift) { BufferLocal(null, k); return true; }                    // C2:keep-lift: consumed, not sent
            var l = (LiftKeyframe)k.Source;
            var mm = unchecked((byte)WithVariability(l.HeightMm, l.VariabilityMm));
            Buffer(StreamSizes.LiftHeight, false, () => _sink.Lift(mm, l.DurationTimeMs), k, tagName: "animLiftHeight");
            return true;
        });
        Pull(anim.Event, start, t, k =>                                             // (7)
        {
            var e = (EventKeyframe)k.Source;
            if (e.Parsed is { } ev)
                Buffer(StreamSizes.Event, false, () => { _sink.AnimEvent((byte)ev); _sink.Event(e.EventId); }, k, tagName: "animEvent");
            else
                BufferLocal(() => _sink.Event(e.EventId), k);    // a name the engine rejects at load: no wire message
            return true;
        });
        bool faceAnimBuffered = false;                                              // (8)
        Pull(anim.FaceAnim, start, t, k =>
        {
            faceAnimBuffered = FaceAnimationFrameLocked(k);
            return FaceAnimationIsDone((FaceAnimationKeyframe)k.Source, k);
        });

        foreach (var k in consumed) BufferLocal(null, k);                           // backpack keyframes, for KeyframeFired
        foreach (var f in consumedFaces) BufferFaceFired(f);

        if (!faceAnimBuffered && anim.FaceAnim.AtEnd && layered.Face && layered.FaceOut is { } face)   // (9)
            BufferFaceToSendLocked(face);
        if (layered.Backpack && layered.BackpackLeds is { } leds)                   // (10)
            Buffer(StreamSizes.BackpackLights, false, () => _sink.BackpackLights(leds), tagName: "animBackpackLights");

        Pull(anim.Body, start, t, k =>                                              // (11)
        {
            var b = (BodyKeyframe)k.Source;
            if (k.Counter == 0)
                Buffer(StreamSizes.Body(b), false, () => _sink.Body(b), k, tagName: "animBodyMotion");
            else if (k.Counter >= b.DurationTimeMs && b.EncodedRadius is not null)
                Buffer(StreamSizes.BodyStop, false, _sink.BodyStop, tagName: "animBodyMotion");    // a radius the load would have rejected sends nothing
            return k.IsDoneHelper(b.DurationTimeMs);
        });
        Pull(anim.RecHeading, start, t, k =>                                        // (12)
        {
            Buffer(StreamSizes.RecordHeading, false, _sink.RecordHeading, k, tagName: "animRecordHeading");
            return true;
        });
        Pull(anim.TurnTo, start, t, k =>                                            // (13)
        {
            var tt = (TurnToRecordedHeadingKeyframe)k.Source;
            if (k.Counter == 0)                                                     // gap4 T2: only at counter 0
                Buffer(StreamSizes.TurnToRecordedHeading, false, () => _sink.TurnToRecordedHeading(tt), k, tagName: "animTurnToRecordedHeading");
            return k.IsDoneHelper(tt.DurationTimeMs);
        });
    }

    /// <summary>
    /// A19: only the current keyframe of a track is considered; when start + trigger ≤ streamTime its message is built
    /// (<paramref name="streamMessage"/>, which returns IsDone) and the track moves on when it is done. At most one
    /// keyframe per track per frame.
    /// </summary>
    private static void Pull(StreamTrack<StreamKeyframe> track, int start, int t, Func<StreamKeyframe, bool> streamMessage)
    {
        var k = track.Current;
        if (k is null || start + (long)k.Trigger > t) return;
        if (streamMessage(k)) track.MoveToNext();
    }

    private IReadOnlyList<FaceAnimationFrame>? FramesOf(FaceAnimationKeyframe k)
    {
        var variants = FaceAnimationVariants?.Invoke(k.AnimName);
        if (variants is not null) return variants;
        var pictures = FaceAnimations?.Invoke(k.AnimName);
        return pictures?.Select(FromPicture).ToArray();
    }

    private int FrameCount(FaceAnimationKeyframe k) => FramesOf(k)?.Count ?? 0;

    // fidelity: M5-013
    /// <summary>
    /// C5 item 5.5/5.6: <c>FaceAnimationKeyFrame::IsDone</c> (0x004F9770). The +0x28 override is always zero on the checked FlatBuffer/JSON add path (M5-043); without it the keyframe is done once the index reaches the frame count.
    /// <c>FaceAnimationManager::GetNumFrames</c> (0x005816D8) returns 0 on a map miss (0x0058173A), so an unknown
    /// animation is done at once: the lazy reset consumes the keyframe in one frame and the track does not stall.
    /// </summary>
    private bool FaceAnimationIsDone(FaceAnimationKeyframe fa, StreamKeyframe k)
    {
        if (k.FaceAnimationOverride != 0) return false;
        var frames = FramesOf(fa);
        if (frames is null)
        {
            var sink = SourceLogDispatch.GetSink(SourceLog, Log);
            sink?.Invoke(EngineLogLevel.Warning, null, "FaceAnimationManager.GetAnimationByName.UnknownName", $"Unknown animation requested: {fa.AnimName}");
            sink?.Invoke(EngineLogLevel.Warning, null, "FaceAnimationManager.GetNumFrames", $"Unknown animation requested: {fa.AnimName}");
        }
        return frames is null || k.FaceAnimIndex >= frames.Count;
    }

    /// <summary>
    /// C5 item 5.4/5.5: <c>FaceAnimationKeyFrame::GetStreamMessage</c> (0x004F97C8). The index is reset <b>lazily</b>:
    /// when IsDone is already true (the index reached the frame count, or the name is unknown, whose frame count is 0)
    /// this call stores 0 and returns no message (the keyframe then stays on the track, so a replay pauses one frame);
    /// an empty vector advances the index and returns no message; otherwise the variant for the FaceAnimationManager's
    /// <c>_firstScanLine</c> is sent and the index advances. Returns whether a message was buffered.
    /// </summary>
    private bool FaceAnimationFrameLocked(StreamKeyframe k)
    {
        var fa = (FaceAnimationKeyframe)k.Source;
        if (FaceAnimationIsDone(fa, k))
        {
            k.FaceAnimIndex = 0;                          // the lazy reset; no message this call
            return false;
        }
        var frames = FramesOf(fa);
        if (frames is null || k.FaceAnimIndex >= frames.Count) return false;
        var payload = frames[k.FaceAnimIndex].ForScanLine(_scanLines.FaceAnimation);
        k.FaceAnimIndex++;
        if (payload.Length == 0) return false;            // an empty vector advances and sends nothing
        var shown = payload;
        Buffer(StreamSizes.Face(shown), false, () => _sink.FaceImage(shown), k, tagName: "animFaceImage");
        return true;
    }

    /// <summary>A test picture as a stored frame: bitmap row y on canvas rows 2y and 2y + 1.</summary>
    private static FaceAnimationFrame FromPicture(FaceBitmap b)
    {
        var canvas = new byte[FaceBitmapCodec.CanvasRows * FaceBitmapCodec.CanvasColumns];
        for (int y = 0; y < FaceBitmap.Height; y++)
            for (int x = 0; x < FaceBitmap.Width; x++)
                if (b[x, y] != 0)
                {
                    canvas[2 * y * FaceBitmapCodec.CanvasColumns + x] = 255;
                    canvas[(2 * y + 1) * FaceBitmapCodec.CanvasColumns + x] = 255;
                }
        return FaceAnimationFrame.FromCanvas(canvas);
    }

    /// <summary>
    /// BufferFaceToSend (M3 B5, 0x0057C1FC..0x0057C2DA): DrawFace with the drawer's _firstScanLine, then CompressRLE,
    /// buffered as FaceImage every time, with no de-duplication (Q1.8).
    /// </summary>
    /// <returns>The face message's diagnostic buffering sequence (B-M5-32), or null when no face was buffered.</returns>
    private long? BufferFaceToSendLocked(ProceduralFacePose face)
    {
        var canvas = ProceduralFaceRenderer.DrawFace(face, _scanLines.Drawer);
        var payload = FaceBitmapCodec.EncodeCanvas(canvas, FaceBitmapCodec.CanvasRows, FaceBitmapCodec.CanvasColumns);
        if (payload is null)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "AnimationStreamer.BufferFaceToSend", "Failed to get RLE frame from procedural face");
            return null;
        }
        return Buffer(StreamSizes.Face(payload), false, () => _sink.FaceImage(payload), tagName: "animFaceImage");
    }

    private void BufferFaceFired(FaceFrame f)
    {
        if (f.Fired || f.Source is null) return;
        f.Fired = true;
        var src = f.Source;
        Stream.Buffer(_owner, 0, false, () => { KeyframesFired++; KeyframeFired?.Invoke(src); return true; });
    }

    /// <summary>(3): one audio message, AudioSample with the frame's 744 bytes or AudioSilence.</summary>
    private long BufferAudioLocked(byte[]? sample)
    {
        return Buffer(sample is null ? StreamSizes.AudioSilence : StreamSizes.AudioSample, true,
               () => _sink.Audio(sample), onSent: () => AudioFramesSent++, tagName: sample is null ? "animAudioSilence" : "animAudioSample");
    }

    // ================================================================== StreamLayers (A36, Q1.8, Q1.9)

    /// <summary>
    /// A36 / Q1.8 StreamLayers: the budgets and a flush first (a send error returns); with an empty buffer, while layers
    /// remain: ApplyLayersToAnim(null), AudioSample or AudioSilence, a new tag and StartOfAnimation when not started,
    /// BackpackLights, the face (every frame, no de-duplication), a drain, +0x84 += 33, and again only while the buffer
    /// empties. Then the end check: EndOfAnimation when started, no layers, the buffer empty and not ended (Q1.9).
    /// </summary>
    private int StreamLayersLocked()
    {
        int result = 0;
        RefreshBudget();
        if (Stream.Drain() == StreamSendBuffer.DrainResult.SendError) return 1;
        if (Stream.IsEmpty)
        {
            if (!_startSent) _seamDueMs = _nowMs;         // the seam's clock starts with a new layer stream
            int owed = SeamFramesOwed();
            int built = 0;
            while (_tlc.HaveLayersToSend && built < owed)
            {
                var frame = _tlc.ApplyLayersToAnim(null, (int)_startMs, (int)_streamMs, null, storeFace: false);
                long audioSequence = BufferAudioLocked(frame.Audio ? frame.AudioSample : null);
                if (!_startSent)
                {
                    _tag = IncrementTagCtr();
                    SendStartOfAnimationLocked();
                }
                if (frame.Backpack && frame.BackpackLeds is { } leds)
                    Buffer(StreamSizes.BackpackLights, false, () => _sink.BackpackLights(leds), tagName: "animBackpackLights");
                long? faceSequence = null;
                if (frame.Face && frame.FaceOut is { } face) faceSequence = BufferFaceToSendLocked(face);
                // fidelity: M5-029 (B-M5-32 hook: the layered face flag, 0x0064F204..0x0064F22C, as tested at
                // 0x0057C63C..0x0057C646; read only, raised after the frame is buffered and before its drain)
                _diagnosticObserver?.Invoke(new LayerFrameObservation(System.Diagnostics.Stopwatch.GetTimestamp(),
                    ++_layerFrameNumber, _streamMs, frame.Face, frame.Backpack && frame.BackpackLeds is not null,
                    audioSequence, faceSequence));
                built++;
                if (Stream.Drain() == StreamSendBuffer.DrainResult.SendError) { result = 1; break; }
                _streamMs += FrameStepMs;
                _seamDueMs += FrameInterval.TotalMilliseconds;
                if (!Stream.IsEmpty) break;
            }
        }
        if (_startSent && !_tlc.HaveLayersToSend && Stream.IsEmpty && !_endSent) return SendEndOfAnimationLocked();
        return result;
    }

    // ================================================================== buffering

    /// <summary>
    /// Buffers one sink call that sends a robot message; the drain sees whether it went out. A send that throws (the
    /// robot gone) is a failed send: it stays at the front and is not counted (C14), as MessageHandler's result would be.
    /// A keyframe's KeyframeFired goes when its first message is sent.
    /// </summary>
    private long Buffer(int size, bool isAudio, Action send, StreamKeyframe? fires = null, Action? onSent = null, string? tagName = null)
    {
        // C2:cliff-hold-still. Native 0x0057CA48..7A always buffers these
        // two motion tracks; our selectable overlay skips them, not the timeline.
        if (StreamSendBuffer.IsAnimationBodyMotion(tagName) && _sink.SuppressAnimationBodyMotion)
            return 0;
        // C2:carry-guard skips only the native animLiftHeight stream message
        // from 0x0057C9E6..0x0057C9F4, not the keyframe timeline.
        if (StreamSendBuffer.IsAnimationLiftMotion(tagName) && _sink.SuppressAnimationLiftMotion)
            return 0;
        return Stream.Buffer(_owner, size, isAudio, () =>
        {
            if (!SafeSend(send)) return false;
            onSent?.Invoke();
            if (fires is not null && !fires.Fired)
            {
                fires.Fired = true;
                KeyframesFired++;
                KeyframeFired?.Invoke(fires.Source);
            }
            return true;
        }, tagName);
    }

    private bool SafeSend(Action send)
    {
        try
        {
            send();
            return _sink.LastSendSucceeded;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>A zero-size step that sends no robot message (a local event, a keyframe notification).</summary>
    private void BufferLocal(Action? act, StreamKeyframe? fires = null)
    {
        Stream.Buffer(_owner, 0, false, () =>
        {
            try { act?.Invoke(); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return false; }
            if (fires is not null && !fires.Fired)
            {
                fires.Fired = true;
                KeyframesFired++;
                KeyframeFired?.Invoke(fires.Source);
            }
            return true;
        });
    }

    /// <summary>
    /// C2/C3: RandIntInRange(v − var, v + var) on IKeyFrame::sRNG, drawn on every GetStreamMessage when var &gt; 0, no
    /// clamp (the caller's cast truncates or wraps).
    /// </summary>
    private int WithVariability(int value, int variability) =>
        variability > 0 ? _keyframeRng.RandIntInRange(value - variability, value + variability) : value;

    // ================================================================== audio (M6 interface)

    /// <summary>Whether a sound is streaming right now (audio frames carry samples rather than silence).</summary>
    public bool AudioStreaming { get { lock (_gate) return _audio?.Streaming ?? false; } }

    /// <summary>How many times a Stop event ended a streaming sound in the current or last animation.</summary>
    public int AudioStops { get; private set; }

    // fidelity: M5-017, M5-012
    /// <summary>
    /// The stand-in for RobotAudioClient's RobotAudioAnimation (an M6 interface): InitStream creates one for an animation
    /// with RobotAudio keyframes. Its Update (A15) starts each audio keyframe when start + trigger ≤ the stream time and
    /// moves the RobotAudio track on; its frames are the sound's 744-sample mu-law frames, or none (silence) while the
    /// source has not rendered them; it is ready always and complete once the track is at its end and nothing plays. The
    /// engine's readiness states (C16, Q5) are M6's and not built.
    /// </summary>
    private interface IAudioAnimation
    {
        bool IsReady { get; }
        bool IsComplete { get; }
        bool Streaming { get; }
        void Update(long start, long streamTime);
        byte[]? PopFrame();
        void Completed() { }
        void Abort();
    }

    private static List<(StreamKeyframe Frame, WwiseRobotAudioKeyframe Key)> ReadAuthoredAudio(
        AnimationScheduler scheduler, StreamTrack<StreamKeyframe> track)
    {
        var events = new List<(StreamKeyframe, WwiseRobotAudioKeyframe)>();
        while (track.Current is { } frame)
        {
            var key = (AudioKeyframe)frame.Source;
            int index = scheduler.GetAudioRefIndex(key, true);
            if (index >= 0 && index < key.EventIds.Length && key.EventIds[index] != 0)
                events.Add((frame, new(key.TriggerTimeMs,
                    new[] { new WwiseRobotAudioRef(unchecked((uint)key.EventIds[index]), key.Volume, false) }, new[] { 1f })));
            track.MoveToNext();
        }
        return events;
    }

    // RobotAudioClient selects object 7 for ordinary robot output (0x0059A076..0x0059A0B6).
    private sealed class RuntimeAudioAnimation : IAudioAnimation
    {
        private readonly AnimationScheduler _scheduler;
        private readonly string _name;
        private readonly Func<bool> _current;
        private readonly Task<CannedSpeechLease> _opening;
        private readonly List<(StreamKeyframe Frame, WwiseRobotAudioKeyframe Key)> _events;
        private CannedSpeechLease? _lease;
        private int _eventIndex, _retired;
        private bool _failed;
        internal WwiseRobotAudioPath? Path => _lease?.Path;
        public bool IsReady => Path?.State is WwiseRobotAudioState.LoadingStream or WwiseRobotAudioState.AudioFramesReady;
        public bool IsComplete => _failed || Path?.State is WwiseRobotAudioState.AnimationCompleted or WwiseRobotAudioState.AnimationError;
        public bool Streaming => !IsComplete;

        internal RuntimeAudioAnimation(AnimationScheduler scheduler, string name, CannedSpeechOwner owner, Func<bool> current,
            List<(StreamKeyframe Frame, WwiseRobotAudioKeyframe Key)> events)
        {
            _scheduler = scheduler;
            _name = name;
            _current = current;
            _events = events;
            _opening = owner.AcquireOrdinary(() => Volatile.Read(ref _retired) == 0 && current());
        }

        public void Update(long start, long streamTime)
        {
            if (!_current()) { _failed = true; return; }
            if (_lease is null)
            {
                if (!_opening.IsCompleted) return;
                if (!_opening.IsCompletedSuccessfully)
                {
                    _failed = true;
                    // Host admission/startup can fail independently of the native constructor. Do not report
                    // a recovered engine pointer failure for a worker exception. The native state-5
                    // constructor result discards audio without aborting the body (0x00596972, 0x0059A0BA..118).
                    _scheduler.Log?.Invoke("M6-028 authored animation audio admission failed: " +
                        (_opening.Exception?.GetBaseException().Message ?? "shared worker admission retired"));
                    return;
                }
                _lease = _opening.Result;
                _lease.Path.InitAnimation(_events.Select(entry => entry.Key).ToArray(), 7);
                if (_lease.Path.State is WwiseRobotAudioState.AnimationCompleted or WwiseRobotAudioState.AnimationError)
                {
                    _failed = true;
                    if (_lease.Path.State == WwiseRobotAudioState.AnimationError)
                    {
                        SourceLogDispatch.GetSink(_scheduler.SourceLog, _scheduler.Log)?.Invoke(EngineLogLevel.Error, null,
                            "RobotAudioAnimation.InitAnimation", "Must set _audioClient and _audioBuffer pointers");
                        Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
                    }
                    if (_current()) _scheduler.LogAudioNotNeeded(_name);
                    return;
                }
            }
            if (_lease.Failure is { } failure)
            {
                _failed = true;
                // Host worker failure: preserve the body stream and report the actual operational error.
                // Native rejected events use the Wwise path callback, not this host exception.
                _scheduler.Log?.Invoke("M6-028 authored animation audio worker failed: " + failure.Message);
                return;
            }
            var path = _lease.Path;
            path.StartTimeMs = start;
            path.Update(streamTime);
            while (_eventIndex < _events.Count && start + _events[_eventIndex].Frame.Trigger <= streamTime)
            {
                _scheduler.BufferLocal(null, _events[_eventIndex].Frame);
                _eventIndex++;
            }
        }

        public byte[]? PopFrame() => Path?.PopRobotAudioMessage();
        public void Completed() => Retire(false);
        public void Abort() => Retire(true);

        private void Retire(bool abort)
        {
            if (Interlocked.Exchange(ref _retired, 1) != 0) return;
            if (_lease is { } lease)
            {
                if (abort) lease.Path.Abort();
                lease.Retire();
            }
            else
                _ = _opening.ContinueWith(open =>
                {
                    if (open.IsCompletedSuccessfully) open.Result.Retire();
                    else _ = open.Exception;
                }, TaskScheduler.Default);
        }
    }

    private sealed class SpeechAudioAnimation : IAudioAnimation
    {
        private readonly AnimationScheduler _scheduler;
        private readonly WwiseRobotAudioPath _path;
        private readonly bool _authored;
        internal SpeechAudioAnimation(AnimationScheduler scheduler, StreamTrack<StreamKeyframe> track, WwiseRobotAudioPath path)
        {
            _path = path;
            _scheduler = scheduler;
            _authored = ReferenceEquals(scheduler._authoredAudioPath, path);
            var events = ReadAuthoredAudio(scheduler, track);
            _path.InitAnimation(events.Select(entry => entry.Key).ToArray(), 7);
        }
        public bool IsReady => _path.State is WwiseRobotAudioState.LoadingStream or WwiseRobotAudioState.AudioFramesReady;
        public bool IsComplete => _path.State is WwiseRobotAudioState.AnimationCompleted or WwiseRobotAudioState.AnimationError;
        public bool Streaming => !IsComplete;
        public void Update(long start, long streamTime) { _path.StartTimeMs = start; if (!_authored) _path.DrainCallbacks(); _path.Update(streamTime); }
        public byte[]? PopFrame() => _path.PopRobotAudioMessage();
        public void Completed() { if (_authored) { _path.RetireWithoutAbort(); _scheduler.ForgetAuthoredAudioPath(_path); } }
        public void Abort() { _path.Abort(); Completed(); }
    }

    private sealed class AudioAnimation : IAudioAnimation
    {
        private readonly AnimationScheduler _s;
        private readonly Queue<(StreamKeyframe Frame, int Index)> _events = new();
        private short[]? _pcm;
        private float[]? _floatPcm;
        private IAnimationFloatAudioSource? _floatSource;
        private long? _eventId;
        private int _pos;

        public AudioAnimation(AnimationScheduler s, StreamTrack<StreamKeyframe> track)
        {
            _s = s;
            // M5-017 D0–D4; M6-028 owns consumption of the initialized events on the robot.
            ushort counter = 0;
            while (track.Current is { } frame)
            {
                var k = (AudioKeyframe)frame.Source;
                int index = s.GetAudioRefIndex(k, true);
                if (index >= 0 && index < k.EventIds.Length && k.EventIds[index] != 0)
                {
                    counter = unchecked((ushort)(counter + 1));
                    _events.Enqueue((frame, index));
                    InitializedEvents.Add(new(counter, unchecked((uint)k.EventIds[index]), k.TriggerTimeMs, k.Volume, 0));
                    HasAlternatives |= k.HasAlts;
                }
                track.MoveToNext();
            }
        }

        internal sealed record AnimationEvent(ushort Counter, uint EventId, uint TriggerTime, float Volume, uint Unused);
        internal List<AnimationEvent> InitializedEvents { get; } = new();
        internal bool HasAlternatives { get; private set; }
        // M5-018: readiness and completion are the M6-027 handoff.
        public bool IsReady => true;
        public bool IsComplete => _events.Count == 0 && !Streaming;
        public bool Streaming => _pcm is not null || _floatPcm is not null;

        public void Abort() { _pcm = null; _floatPcm = null; _floatSource = null; _eventId = null; _pos = 0; }

        public void Update(long start, long streamTime)
        {
            if (!_events.TryPeek(out var e) || start + e.Frame.Trigger > streamTime) return;
            Start((AudioKeyframe)e.Frame.Source, e.Index);
            _s.BufferLocal(null, e.Frame);
            _events.Dequeue();
        }

        /// <summary>
        /// C14 GetAudioRef → GetAudioRefIndex(true): r = (float)RandDbl(1); the first alternative with lower ≤ r ≤ upper,
        /// skipping |p| &lt; 1e-5; none → the default {event 0, volume 1.0}, which plays nothing. A Stop action ends the
        /// playing sound whose target it covers.
        /// </summary>
        private void Start(AudioKeyframe k, int chosen)
        {
            var source = _s.AudioSource;
            if (source is null || k.EventIds.Length == 0) return;
            if (chosen < 0) return;
            long id = k.EventIds[chosen];
            if (source.IsStopEvent(id))
            {
                if (Streaming && (_eventId is not { } playing || source.StopAffects(id, playing)))
                {
                    Abort();
                    _s.AudioStops++;
                }
                return;
            }
            // fidelity: M3-010, M6-016
            // C5–C7: retain the actual f32 vector. The host-injected short-PCM seam is not the default
            // authored path; the production runtime uses WwiseRobotAudioPath (0x00597DB4..0x00597E52).
            // Keep the short-source gap visible: its event rendering is not established as ADP-1 arithmetic only.
            if (source is IAnimationFloatAudioSource floats)
            {
                var rendered = floats.GetFloatPcm(id, k.Volume);
                if (rendered is null || rendered.Length == 0) return;
                _floatPcm = rendered; _floatSource = floats; _pcm = null; _pos = 0; _eventId = id;
                return;
            }
            var pcm = source.GetPcm(id, k.Volume);
            if (pcm is null || pcm.Length == 0) return;
            Behavior.SteppedBehavior.ReportMissing("M6-016 / M6-015 | PopRobotAudioMessage's f32 buffer (0x00597DB4): this audio source hands 16-bit PCM (IAnimationAudioSource.GetPcm), so the frame is encoded through the short overload of the mu-law encoder, a stand-in for the engine's vector<float> and encodeMuLaw(float)");
            _pcm = pcm; _floatPcm = null; _floatSource = null; _pos = 0; _eventId = id;
        }

        /// <summary>
        /// PopRobotAudioMessage: 744 mu-law bytes (a short frame zero-padded, M3 C5), or null when there is no sound or the
        /// source has not rendered the next frame yet.
        /// </summary>
        public byte[]? PopFrame()
        {
            // fidelity: M3-010
            // 00597DFC..00597E34: f32 encoder, no volume multiply, 744 bytes including zero-filled tail.
            if (_floatPcm is { } floats)
            {
                int count = Math.Min(CozmoAudio.SamplesPerFrame, floats.Length - _pos);
                int readyCount = _floatSource!.ReadySamples(floats, _pos);
                if (Math.Max(0, readyCount - _pos) < count) return null;
                var frame = new byte[CozmoAudio.SamplesPerFrame];
                for (int i = 0; i < count; i++) frame[i] = AnkiMuLaw.Encode(floats[_pos + i], _s.Log);
                _pos += count;
                if (_pos >= floats.Length) Abort();
                return frame;
            }
            if (_pcm is not { } pcm || _pos >= pcm.Length) return null;
            int want = Math.Min(CozmoAudio.SamplesPerFrame, pcm.Length - _pos);
            int ready = _s.AudioSource is { } src ? src.ReadySamples(pcm, _pos) : pcm.Length;
            if (Math.Max(0, ready - _pos) < want) return null;
            var samples = new byte[CozmoAudio.SamplesPerFrame];
            // fidelity: M3-010, M6-016
            // MISSING: M6-016 / M6-015 (reported when the PCM is taken, above). The source hands 16-bit PCM, so this is AnkiMuLaw.Encode(short). The engine's buffer is a
            // vector<float> (PopRobotAudioMessage 0x00597DB4) and it calls encodeMuLaw(float); the float
            // overload's NaN warning is therefore not reachable from this short PCM seam. The 744-byte
            // frame is zero-padded below the samples (C5).
            for (int i = 0; i < want; i++) samples[i] = AnkiMuLaw.Encode(pcm[_pos + i]);
            _pos += want;
            if (_pos >= pcm.Length) { _pcm = null; _pos = 0; _eventId = null; }
            return samples;
        }
    }

    /// <summary>
    /// C14 GetAudioRefIndex(true) over the loaded probabilities (C13: absent probabilities are 1/N; a count mismatch or a
    /// sum above 1 rejects the keyframe at load): the first alternative whose range [acc, acc + p] holds <paramref name="draw"/>, skipping |p| &lt; 1e-5;
    /// −1 when none does.
    /// </summary>
    internal int GetAudioRefIndex(AudioKeyframe k, bool probabilityMode)
    {
        if (k.EventIds.Length == 0)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Error, null, "RobotAudioKeyFrame.GetAudioRefIndex.EmptyAudioReferences", "Check to make sure animation loaded successfully - sound file(s) probably not found.");
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            return -1;
        }
        int index = probabilityMode
            ? ChooseAlternative(k.EventIds.Length, k.Probabilities, _keyframeRng.RandDbl(1), Log, SourceLog)
            : (k.EventIds.Length == 1 ? 0 : _keyframeRng.RandIntInRange(0, k.EventIds.Length - 1));
        index = unchecked((sbyte)index);
        SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Debug, "Audio", "RobotAudioKeyFrame.GetAudioRef.RandomAudioSelection", $"{(probabilityMode ? "Probability selected" : "Randomly selected")} audio index = {index}");
        return index;
    }
    internal static int ChooseAlternative(int count, float[] probabilities, double draw, Action<string>? log = null, SourceLogSink? sourceLog = null)
    {
        if (count <= 0) return -1;
        float[] p = probabilities;
        if (p.Length == 0) { p = new float[count]; Array.Fill(p, 1f / count); }
        float acc = 0f, r = (float)draw;
        for (int i = 0; i < count; i++)
        {
            if (MathF.Abs(p[i]) < BitConverter.Int32BitsToSingle(0x3727C5AC)) continue;
            float next = acc + p[i];
            SourceLogDispatch.GetSink(sourceLog, log)?.Invoke(EngineLogLevel.Debug, "Audio", "RobotAudioKeyFrame.GetAudioRefIndex.ShowInfo", FormattableString.Invariant($"random value = {r:F6}, idx = {i} and range = {acc:F6} to {next:F6}"));
            if (!(acc > r) && next >= r) return i;
            acc = next;
        }
        return -1;
    }

    // ================================================================== face animations

    /// <summary>The stored face-animation frames by name, two variants each (C12); <see cref="FaceAnimationLibrary.Variants"/>.</summary>
    public Func<string, IReadOnlyList<FaceAnimationFrame>?>? FaceAnimationVariants { get; set; }

    /// <summary>
    /// A test seam: face-animation frames given as this stack's pictures (each bitmap row on both canvas rows of its
    /// pair). <see cref="FaceAnimationVariants"/> takes precedence.
    /// </summary>
    public Func<string, IReadOnlyList<FaceBitmap>?>? FaceAnimations { get; set; }

    /// <summary>The face animation keyframe current on the streaming animation, and how far into it the stream is.</summary>
    public (string Name, int Frame, int Count)? FaceAnimation
    {
        get
        {
            lock (_gate)
            {
                if (_streaming?.FaceAnim.Current is not { } k || k.FaceAnimIndex == 0) return null;
                var fa = (FaceAnimationKeyframe)k.Source;
                return (fa.AnimName, k.FaceAnimIndex, FrameCount(fa));
            }
        }
    }

    // ================================================================== reset

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the constructed state, for a removed robot (CB33, CC26: the Robot and its AnimationStreamer are deleted;
    /// CC27: the next connect builds them afresh). A streaming clip's handle ends as cancelled; then every A1 field is as
    /// the constructor leaves it, the send buffer and its counters are zeroed (C13), and the layer-base face is Reset to the
    /// neutral again (A2). <see cref="Generation"/> is not reset (callers hold it), and the catalog, sources and
    /// subscribers are kept.
    /// </summary>
    // fidelity: M5-037, M5-044
    internal void Destroy()
    {
        lock (_gate)
        {
            _streamMutationEpoch++;
            _handle?.ReleaseHostWaiters(); _handle = null;
            Stream.ClearSendBuffer(); // TD8: helper-owned debug entries; destructor adds no log or send.
            var setupRelease = ReleaseSetupHandlers; ReleaseSetupHandlers = null;
            setupRelease?.Invoke(); // +0x1B4 handles, before owned live animation.
            _live.Clear();
            _audio?.Abort();
            _audio = null;
            _tlc.Destroy();
            _idleStack.Clear();
            _idleOwners.Clear();
            _idleMutationVersion++;
            _streaming = null; _streamingClip = null; _idleAnim = null;
            _authoredNextPath=null; _authoredOwnerCurrent=null;
            LiveIdleParameters.ResetToConstructed();
            var parameterRelease = ReleaseParameterSubscription; ReleaseParameterSubscription = null;
            parameterRelease?.Invoke(); // last owner, after parameter maps; weak-lock outcome belongs to engine shutdown order.
        }
    }

    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            _streamMutationEpoch++;
            if (_streaming is not null) EndHandleLocked(AnimationEndReason.Cancelled);
            Stream.ResetToConstructed();
            _streaming = null;
            _authoredNextPath=null; _authoredOwnerCurrent=null;
            _streamingClip = null;
            _idleAnim = null;
            _idleMs = 0;
            _nullIdleSkipReported = false;
            _idleStack.Clear();
            _idleOwners.Clear();
            _idleMutationVersion++;
            _idleStack.Add((IdleCount, DefaultAnimLock));
            _idleOwners.Add(null);
            _lastStreamedName = "";
            _idleInitialised = false;
            _numLoops = 1;
            _loopCounter = 0;
            _tagCounter = 0;
            _startSent = false;
            _endSent = false;
            _abortedToNothing = false;
            _startMs = _streamMs = 0;
            _nowSec = 0;
            _lastStreamSec = -float.MaxValue;
            _tag = 0;
            _live = StreamAnimation.Live();
            _liveFlag = false;
            _bodyDurMs = _liftDurMs = _headDurMs = _bodySpacingMs = _liftSpacingMs = _headSpacingMs = 0;
            _liveEyeShiftTag = 0;
            _audio?.Abort();
            _audio = null;
            _keepAliveTimeoutSec = 0.5f;
            _lastInitName = "";
            _lastToggleMs = 0;
            LiveIdleParameters.ResetToConstructed();
            _seamDueMs = 0;
            _nowMs = 0;
            var neutralFace = _neutral?.Keyframes.OfType<FaceKeyframe>().FirstOrDefault()?.Pose;
            _tlc.Reset();
            SetNeutralResetData(neutralFace, reportConstructionFatal: false);
            _tlc.Init();
            AudioFramesSent = 0;
            PositionMs = 0;
            KeyframesFired = 0;
            AudioStops = 0;
        }
    }
}

// fidelity: M5-030
/// <summary>
/// What UpdateLiveAnimation reads from the robot (gap4 L2..L6; gap1 R2..R4): DockingComponent+4 (picking or placing,
/// status bit 2), the MovementComponent flags +9 (IS_MOVING), +0xB (not LIFT_IN_POS) and +0xA (not HEAD_IN_POS), the track
/// locks (AreAnyTracksLocked: body 4, lift 2, head 1), CarryingComponent+8 ≠ −1 (carrying, M12's), and robot+0x2FC (the
/// calibrated/clamped head angle, radians, constructor -25 degrees). Production binds it to Motion.HeadAngleRad;
/// standalone input fixtures retain their explicit clear/0 defaults.
/// </summary>
public sealed class LiveIdleRobotInputs
{
    public Func<bool> PickingOrPlacing { get; set; } = () => false;
    public Func<bool> Moving { get; set; } = () => false;
    public Func<bool> LiftNotInPosition { get; set; } = () => false;
    public Func<bool> HeadNotInPosition { get; set; } = () => false;
    public Func<byte> LockedTracks { get; set; } = () => 0;
    public Func<bool> Carrying { get; set; } = () => false;
    public Func<float> HeadAngleRad { get; set; } = () => 0f;
}

/// <summary>
/// <c>EngineToRobot::Size()</c> of each stream message (C11): the serialised length of the message
/// <see cref="RobotAnimationSink"/> sends for that call. Calls that send no robot message count 0.
/// </summary>
internal static class StreamSizes
{
    public static readonly int AudioSample = StreamSendBuffer.SizeOf(new AudioSample());
    public static readonly int AudioSilence = StreamSendBuffer.SizeOf(new AudioSilence());
    public static readonly int StartOfAnimation = StreamSendBuffer.SizeOf(new StartOfAnimation());
    public static readonly int EndOfAnimation = StreamSendBuffer.SizeOf(new EndOfAnimation());
    public static readonly int HeadAngle = StreamSendBuffer.SizeOf(new Protocol.HeadAngle());
    public static readonly int LiftHeight = StreamSendBuffer.SizeOf(new Protocol.LiftHeight());
    public static readonly int BodyStop = StreamSendBuffer.SizeOf(new BodyMotion());
    public static readonly int BackpackLights = StreamSendBuffer.SizeOf(new Protocol.BackpackLights());
    public static readonly int Event = StreamSendBuffer.SizeOf(new Protocol.Event());
    public static readonly int RecordHeading = StreamSendBuffer.SizeOf(new Protocol.RecordHeading());
    public static readonly int TurnToRecordedHeading = StreamSendBuffer.SizeOf(new Protocol.TurnToRecordedHeading());

    /// <summary>A body keyframe whose radius the engine does not understand sends nothing.</summary>
    public static int Body(BodyKeyframe b) => b.EncodedRadius is null ? 0 : BodyStop;

    public static int Face(byte[] payload) => StreamSendBuffer.SizeOf(new Protocol.FaceImage { Image = payload });
}
