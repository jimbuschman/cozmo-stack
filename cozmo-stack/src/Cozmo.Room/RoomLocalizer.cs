using Cozmo.Room.Graph;
using Cozmo.Room.Vision;

namespace Cozmo.Room;

/// <summary>
/// One robot-state tick, in the engine's current origin. <see cref="Epoch"/> changes with every new connection to the robot:
/// origin ids start again at 1 then, so the same id in another epoch is another frame.
/// </summary>
public readonly record struct RobotTick(DateTimeOffset At, uint OriginId, Pose2 EnginePose, bool OnTreads, bool OnCharger, bool WheelsMoving, long Epoch = 0);

/// <summary>One charger sighting. Both poses are in <see cref="OriginId"/>; <see cref="Still"/> means robot and head were not moving.</summary>
public readonly record struct ChargerSighting(DateTimeOffset At, uint OriginId, Pose2 ChargerInOrigin, Pose2 RobotInOrigin, bool Still);

/// <summary>Every accepted or rejected piece of localization evidence, kept so rejoins can be replayed and checked.</summary>
public sealed record RoomEvidence(DateTimeOffset At, string Kind, bool Accepted, string Detail);

public enum RoomLocalization { Lost, Uncertain, Localized }

public sealed record RoomSnapshot(
    bool HasRoom, RoomLocalization State, uint OriginId,
    Pose2? RoomPose, double? SigmaPosMm, double? SigmaYawDeg,
    Pose2? Hint, string? HintReason,
    string? LastFix, DateTimeOffset? LastFixAt,
    Pose2? ChargerRoom, IReadOnlyList<RoomEvidence> RecentEvidence, int IgnoredChargerSightings);

/// <summary>
/// The room frame. The engine keeps its own origins; this holds, per engine origin, the transform into one
/// persistent room frame anchored where the charger sat when the room was first made, plus how sure we are
/// of Cozmo's room pose. Losing an engine origin loses only that transform, never the room.
/// Thread-safe: every public member takes the same lock.
/// </summary>
public sealed class RoomLocalizer
{
    /// <summary>
    /// Real turn per turn his gyro reports. Recorded sessions 2026-12-16..23, 96 trips from charger seat to charger seat (so
    /// the true net turn is a whole number of circles): unscaled his heading came back 5.0 deg off (median; 27 deg after four
    /// circles one way), at 1.025 1.0 deg. calibrate-heading measured 1.0278 on the same robot. 1 = trust the gyro.
    /// </summary>
    public double TurnScale { get; init; } = 1;
    public const double MeasuredTurnScale = 1.025;

    // --- uncertainty model (host policy; tune from floor runs) ---
    // Robot session 2026-12-15 (run 23): at 3% a look-around added 11 deg and a relocalize 22, so with no evidence at all he
    // went from seated on the charger to "lost" (1.9 m / 103 deg) by looking around. Measured keyframe corrections
    // (12-13..12-15, ~1900 fixes): median 0.6 deg, p90 6 deg. His heading is gyro-based.
    // Recalibrated 2026-12-19 from charger fixes with no other fix between (12-17..12-19, 19 pairs): after 400-716 deg
    // of turning his heading was off 0.1-2.2 deg, where 1.2% per turn claimed 13-19 deg. Keyframe corrections are noisier
    // than charger fixes. Position stays: the worst real errors ran 14-20% of distance driven, which the model matches
    // (0.8-1.6x); the excess came from the heading term growing with every turn. 0.6% of every turn.
    internal const double YawPerRad = 0.006;
    internal const double YawPerMm = 0.00002;          // heading creep while driving straight, rad per mm
    internal const double PosPerMm = 0.02;             // wheel slip: 2% of distance driven
    internal const double DelocPosMm = 80, DelocYawRad = 15 * Math.PI / 180;   // delocalized on the treads (tip, frame mismatch)
    internal const double LiftedPosMm = 300, LiftedYawRad = 30 * Math.PI / 180; // lifted and put back without a new origin
    // Picked up and carried (seconds in the air): set down anywhere in the room, facing anywhere. docs/docking-design.md
    // rule 7: his room pose is never discarded, only widened; where he was picked up stays the best guess and a look
    // (charger, a known view) corrects it.
    internal const double CarriedPosMm = 1000, CarriedYawRad = Math.PI;

    // --- state thresholds ---
    internal const double LocalizedPosMm = 60, LocalizedYawRad = 6 * Math.PI / 180;
    internal const double UncertainPosMm = 250, UncertainYawRad = 25 * Math.PI / 180;

    // --- charger evidence ---
    internal static readonly Pose2 Docked = new(30, 0, Math.PI); // robot in charger frame when seated (GetRobotDockedPose 0x004EA1A0)
    internal const double OnChargerPosMm = 15, OnChargerYawRad = 3 * Math.PI / 180;
    internal static readonly TimeSpan OnChargerSettle = TimeSpan.FromSeconds(1);
    internal const double MaxChargerRangeMm = 700;
    internal const double ChargerYawRad = 8 * Math.PI / 180; // weak: IPPE yaw ambiguity on the charger marker
    internal static double ChargerPosSigma(double rangeMm) => 10 + 0.04 * rangeMm;
    internal const double RejoinMoveMm = 30, RejoinTurnRad = 10 * Math.PI / 180;
    internal const double RejoinAgreeMm = 30, RejoinAgreeRad = 8 * Math.PI / 180;
    internal const double TightGateFloorMm = 40;

    private readonly object _gate = new();

    /// <summary>
    /// Runs <paramref name="work"/> holding the localizer's lock, only if no other thread holds it now: false, and nothing run,
    /// when it is busy. For a thread that must never wait (the engine's): the lock is held for seconds while the map is
    /// re-optimized after a fix (<see cref="Settle"/>). <paramref name="work"/> may call the localizer (the lock is re-entrant).
    /// </summary>
    public bool TryRun(Action work)
    {
        if (!Monitor.TryEnter(_gate)) return false;
        try { work(); return true; }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>Runs <paramref name="work"/> holding the localizer's lock, waiting for it as long as it takes.</summary>
    public void Run(Action work) { lock (_gate) work(); }
    private readonly Dictionary<uint, Pose2> _links = new(); // engine origin -> room
    private readonly Queue<RoomEvidence> _recent = new();
    private readonly Dictionary<string, DateTimeOffset> _lastLogged = new();
    private RoomFile? _room;
    private uint _origin;
    private bool _haveOrigin;
    private Pose2? _engine;
    private double _sp = double.PositiveInfinity, _sy = double.PositiveInfinity;
    private bool _lifted, _wasOnTreads = true;
    private DateTimeOffset _offTreadsAt = DateTimeOffset.MinValue;
    /// <summary>Off his treads this briefly he tipped where he stood rather than being carried: robot trials 2026-12-19 tipped
    /// forward on the charger ramp, 0.33 s off the treads, and lost his room pose as if picked up. Lifting and setting him
    /// down by hand takes seconds.</summary>
    internal static readonly TimeSpan TipMaxOffTreads = TimeSpan.FromSeconds(1.5);
    private bool TippedLocked(DateTimeOffset at) => at - _offTreadsAt <= TipMaxOffTreads;
    /// <summary>Where he was in the room, and how sure, as he left his treads: a short time in the air (a tread off a rug
    /// edge, a tip) puts him back there, widened, whatever engine origins came and went meanwhile.</summary>
    private (Pose2 Room, double Sp, double Sy)? _beforeLift;
    private Pose2? _hint; private string? _hintReason;
    private DateTimeOffset? _onChargerSince; private bool _onChargerApplied;
    private readonly List<Candidate> _candidates = new();
    private string? _lastFix; private DateTimeOffset? _lastFixAt;
    private int _ignored;
    private Pose2? _lastChargerPose; private uint _lastChargerOrigin;
    private ChargerSighting? _lastStillSighting;

    /// <summary>The last still, usable charger sighting (any state): lets a lost robot step to a second spot and look again.</summary>
    public ChargerSighting? LastChargerSighting { get { lock (_gate) return _lastStillSighting; } }
    internal const double SameChargerPoseMm = 0.5;
    internal static readonly double SameChargerPoseRad = 0.05 * Math.PI / 180;

    /// <summary>Raised under the localizer's lock for every evidence record; keep handlers short and do not call back in.</summary>
    public event Action<RoomEvidence>? Evidence;
    /// <summary>Raised when the persistent room (anchor) changes and should be saved.</summary>
    public event Action<RoomFile>? RoomChanged;

    public RoomFile? Room { get { lock (_gate) return _room; } }

    /// <summary>Restore a saved room. Cozmo starts lost in it until evidence places him.</summary>
    public void Restore(RoomFile room)
    {
        lock (_gate)
        {
            _room = room; _links.Clear(); _sp = _sy = double.PositiveInfinity; _hint = null; _candidates.Clear();
            Log(new(DateTimeOffset.UtcNow, "room-restored", true, $"room from {room.CreatedUtc:O}; lost until placed"));
        }
    }

    // Robot session 2026-12-15: each bridge restart (to load a fix) left him "lost" off the charger on the living-room
    // floor, where his whole-turn charger search could not find it. The bridge saves his last room pose; on start it
    // resumes from it as a guess: uncertain, never localized, until the charger or a keyframe confirms it.
    internal const double ResumePosMm = 100, ResumeYawRad = 10 * Math.PI / 180;

    /// <summary>
    /// Resume from a room pose saved by the last bridge session: links the current engine origin to it with wide
    /// uncertainty (Uncertain at best). Only before any link exists, on the treads, with a pose from the engine.
    /// </summary>
    public bool Resume(Pose2 roomPose, double sigmaPosMm, double sigmaYawRad, DateTimeOffset savedAt, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_room is null || !_haveOrigin || _engine is not { } e || (_links.ContainsKey(_origin) && !_floating) || !_wasOnTreads || _lifted)
                return false;
            _links[_origin] = roomPose.Compose(e.Inverse());
            _sp = Math.Min(sigmaPosMm + ResumePosMm, UncertainPosMm - 10);
            _sy = Math.Min(sigmaYawRad + ResumeYawRad, UncertainYawRad - 0.01);
            // The saved pose is a wide prior: views from here are in the room, as unsure as it is, until a match tightens them.
            if (_floatIds.Count > 0) { foreach (var id in _floatIds) _graph.RemoveNode(id); var gone = _floatIds.ToHashSet(); _store?.RemoveAll(k => gone.Contains(k.Id)); }
            _floating = false; _floatIds.Clear(); _node = null; _chainBroken = true;
            int here = NodeAt(now, _origin, e);
            _graph.AddEdge(new GraphEdge(PoseGraph.Anchor, here, roomPose, _sp, _sy, "resume"));
            _hint = roomPose; _hintReason = "where he was when the bridge last stopped";
            SetFix("resumed", now);
            Log(new(now, "resumed", true, $"from {Fmt(roomPose)} saved {(now - savedAt).TotalMinutes:F0} min ago; a guess until he sees the charger or a known view ({_sp:F0} mm / {Deg(_sy):F0} deg)"));
            return true;
        }
    }

    public void Tick(RobotTick t)
    {
        RoomFile? changed = null;
        lock (_gate)
        {
            var before = _lastTickAt; _lastTickAt = t.At;
            if (!t.OnTreads)
            {
                if (_wasOnTreads && !_lifted)
                {
                    _offTreadsAt = t.At;
                    _beforeLift = _haveOrigin && _links.TryGetValue(_origin, out var liftLink) && _engine is { } liftEngine && double.IsFinite(_sp)
                        ? (liftLink.Compose(liftEngine), _sp, _sy) : null;
                }
                _lifted = true; _chainBroken = true; _trackAt = DateTimeOffset.MinValue;
            }
            if (_haveOrigin && t.Epoch != _epoch) Reconnected(t.At, t.At - before);
            _epoch = t.Epoch; _wasMoving = t.WheelsMoving;
            if (!_haveOrigin) { _origin = t.OriginId; _haveOrigin = true; _engine = t.EnginePose; if (_room is not null && t.OnTreads) StartFloating(t.EnginePose, t.At); }
            else if (t.OriginId != _origin) OriginChanged(t);
            else if (t.OnTreads && !_wasOnTreads && _lifted && Landed(t)) { }
            else if (_engine is { } last && _links.ContainsKey(_origin))
            {
                if (t.OnTreads && _wasOnTreads)
                {
                    double d = last.DistanceTo(t.EnginePose), turn = last.HeadingTo(t.EnginePose);
                    _distSinceNode += d; _turnSinceNode += turn;
                    _distSinceCharger += d; _turnSinceCharger += turn;
                    _loggedDist += d; _loggedTurn += turn;
                    _sy += YawPerRad * turn + YawPerMm * d;
                    _sp += PosPerMm * d + d * Math.Sin(Math.Min(_sy, Math.PI / 2));
                    var step = last.Inverse().Compose(t.EnginePose);
                    double missed = (TurnScale - 1) * Pose2.Wrap(step.Theta);
                    _sinceNode = _sinceNode.Compose(new Pose2(step.X, step.Y, Pose2.Wrap(step.Theta + missed)));
                    if (missed != 0)
                    {
                        var now = _links[_origin].Compose(t.EnginePose);
                        _links[_origin] = new Pose2(now.X, now.Y, Pose2.Wrap(now.Theta + missed)).Compose(t.EnginePose.Inverse());
                    }
                }
                else if (t.OnTreads && !_wasOnTreads)
                {
                    // Back on the treads in the same origin: where he was set down is a guess; after a tip, a near one.
                    bool tipped = TippedLocked(t.At);
                    _sp += tipped ? DelocPosMm : LiftedPosMm; _sy += tipped ? DelocYawRad : LiftedYawRad;
                    Log(new(t.At, tipped ? "tipped" : "put-down-same-origin", true, $"{(tipped ? "tipped where he stood; " : "")}widened to {_sp:F0} mm / {Deg(_sy):F0} deg"));
                }
            }
            _engine = t.EnginePose;
            _wasOnTreads = t.OnTreads;

            if (t.OnCharger && t.OnTreads && !t.WheelsMoving)
            {
                _onChargerSince ??= t.At;
                if (!_onChargerApplied && t.At - _onChargerSince >= OnChargerSettle)
                {
                    changed = OnChargerFix(t);
                    _onChargerApplied = true;
                }
            }
            else { _onChargerSince = null; _onChargerApplied = false; }
        }
        if (changed is not null) RoomChanged?.Invoke(changed);
    }

    /// <summary>
    /// His wheels turned for <paramref name="wheelMm"/> while his body did not follow (a bump, a stall at the charger's
    /// ramp lip). Odometry counted ground he never covered, so his certainty drops by that much. Robot trial 2026-12-17:
    /// treads slipping at the ramp lip walked his estimate 54 mm past the seat while he stayed 15 mm sure, so three correct
    /// charger sightings (73-124 mm off) were thrown away as disagreeing and he seated 103 mm from where he believed.
    /// <para>Calibrated on the robot (sessions 2026-12-18/19, 9 stretches between charger fixes with 40-368 mm of slip):
    /// when the engine's unexpected-movement response rewinds his pose to before the stall (<paramref name="rewound"/>:
    /// the reaction is on and the side is known), the slip left no error worth the name (100 mm of slip: 3 mm off at the
    /// next charger fix; 368 mm: 27 mm; 40 mm: 26 mm over a 1.5 m drive). Not rewound (a stall backing up the ramp, the
    /// reaction held off while docking), the error was most of the slip (44 to 42 mm, 80 to 47, 88 to 42, 173 to 193,
    /// 193 to 169). Seed 291 (2026-12-19): a rewound 194 mm bump on an away drive took him from 64 mm to 258 mm, "lost"
    /// before go-home, and the next charger fix moved him 0.4 mm.</para>
    /// </summary>
    internal const double RewoundSlipFraction = 0.1;

    public void Slipped(DateTimeOffset at, double wheelMm, bool rewound = false)
    {
        if (!(wheelMm > 0)) return;
        lock (_gate)
        {
            if (!double.IsFinite(_sp)) return;
            double add = rewound ? RewoundSlipFraction * wheelMm : wheelMm;
            string since = SinceLoggedLocked();
            _sp += add; _sy += YawPerMm * add; _slipSinceNode += add;
            Log(new(at, "slipped", true, rewound
                ? FormattableString.Invariant($"wheels turned {wheelMm:F0} mm without him moving; the engine put his pose back to before the stall, so +{add:F0} mm{since}; now {_sp:F0} mm / {Deg(_sy):F1} deg")
                : FormattableString.Invariant($"wheels turned {wheelMm:F0} mm without him moving (pose not rewound): +{add:F0} mm{since}; now {_sp:F0} mm / {Deg(_sy):F1} deg")));
        }
    }


    /// <summary>
    /// Back on his treads after leaving them with a room pose: put him back where he left them, widened, whatever engine
    /// origins came and went meanwhile (docs/docking-design.md rule 7: never discarded, only widened and corrected).
    /// Robot trial 2026-12-19 (seed 281): 0.2 s in the air as a tread dropped off a rug edge; the engine made a new origin
    /// as he left the treads and another as he landed, his room pose was wiped and every later trip was lost. Back within
    /// <see cref="TipMaxOffTreads"/> he tipped or bounced where he stood (widened as for any delocalization); longer, he
    /// may have been carried anywhere (widened to <see cref="CarriedPosMm"/>, heading unknown), and the pose where he left
    /// the treads stays his best guess until a look places him.
    /// </summary>
    private bool Landed(RobotTick t)
    {
        if (_beforeLift is not { } b) return false;
        _beforeLift = null; _lifted = false;
        bool brief = TippedLocked(t.At);
        if (brief)
        {
            _links[_origin] = b.Room.Compose(t.EnginePose.Inverse());
            if (!_floating) { _hint = null; _hintReason = null; }
        }
        else
        {
            // Carried: what he sees next is mapped in a segment of its own around the guess (joined to the room when he
            // recognises a place), and the guess itself stays his best estimate, widened.
            _hint = b.Room; _hintReason = "where he was picked up";
            StartFloating(t.EnginePose, t.At);
        }
        _sp = b.Sp + (brief ? DelocPosMm : CarriedPosMm); _sy = b.Sy + (brief ? DelocYawRad : CarriedYawRad); _delocSinceNode = true;
        double seconds = (t.At - _offTreadsAt).TotalSeconds;
        Log(new(t.At, brief ? "tipped" : "put-down", true, brief
            ? FormattableString.Invariant($"back on his treads after {seconds:F1} s in the air (origin {_origin}): put back at {Fmt(b.Room)}; now {_sp:F0} mm / {Deg(_sy):F0} deg")
            : FormattableString.Invariant($"set down after {seconds:F1} s off his treads (origin {_origin}): best guess is where he was picked up, {Fmt(b.Room)}, widened to {_sp:F0} mm / {Deg(_sy):F0} deg until a look places him")));
        return true;
    }

    /// <summary>
    /// The link to the robot dropped and came back: the engine starts a new odometry frame at (0, 0) under the old origin id.
    /// Robot session 2026-12-23 11:21: a 10 s wifi dropout, 578 mm and 116 deg into origin 1; the restart was read as driving
    /// in origin 1, he was put back where that origin began, and he docked 1.5 m and 49 deg from where he believed he was.
    /// The old frame is set aside under an id no engine origin has, so this is an origin change like any other: his place in
    /// the room is carried across, widened. A path he was following is on the robot itself, so he drives on while nobody
    /// hears from him: then where he stopped, and facing where, is open, and he should look before he trusts it.
    /// </summary>
    private void Reconnected(DateTimeOffset at, TimeSpan silent)
    {
        bool linked = _links.TryGetValue(_origin, out var old);
        _links.Clear();
        if (linked) _links[RetiredOrigin] = old;
        if (_nodeOrigin == _origin) _nodeOrigin = RetiredOrigin;
        _origin = RetiredOrigin;
        _lastChargerPose = null; _lastStillSighting = null;
        if (!linked || !double.IsFinite(_sp)) return;
        double seconds = Math.Max(0, silent.TotalSeconds);
        if (_wasMoving)
        {
            double mm = Math.Min(UnheardMmPerSecond * seconds, CarriedPosMm);
            _sp += mm; _sy = Math.Min(_sy + UnheardRadPerSecond * seconds, Math.PI); _trackAt = DateTimeOffset.MinValue;
        }
        Log(new(at, "reconnected", true, FormattableString.Invariant($"no word from him for {seconds:F0} s{(_wasMoving ? ", driving when it began" : ", standing when it began")}; place in the room kept, now {_sp:F0} mm / {Deg(_sy):F0} deg")));
    }

    internal const double UnheardMmPerSecond = 40, UnheardRadPerSecond = 12 * Math.PI / 180;
    private bool _wasMoving;

    private const uint RetiredOrigin = uint.MaxValue;
    private long _epoch;

    private void OriginChanged(RobotTick t)
    {
        uint old = _origin;
        _origin = t.OriginId;
        _candidates.Clear(); _onChargerSince = null; _onChargerApplied = false;
        if (t.OnTreads && _lifted && Landed(t)) return;
        // In the air the engine may change origins more than once; where he lands decides (Landed).
        if (!t.OnTreads && _lifted && _beforeLift is not null) return;
        if (_links.ContainsKey(_origin))
        {
            _sp += DelocPosMm; _sy += DelocYawRad;
            Log(new(t.At, "origin-returned", true, $"engine back in origin {_origin}; link kept, widened"));
        }
        else if (_links.TryGetValue(old, out var oldLink) && _engine is { } lastEngine)
        {
            var lastRoom = oldLink.Compose(lastEngine);
            if (_lifted)
            {
                // A tip in place (back on the treads within TipMaxOffTreads) did not move him (docs/docking-design.md rule 1:
                // keep the best info): carry the pose across, widened as for any delocalization. Picked up and set down is a
                // guess only, as before.
                bool tipped = t.OnTreads && TippedLocked(t.At);
                if (!tipped) { _hint = lastRoom; _hintReason = "last room pose before he was picked up"; }
                if (tipped) { _links[_origin] = lastRoom.Compose(t.EnginePose.Inverse()); _sp += DelocPosMm; _sy += DelocYawRad; _delocSinceNode = true; }
                else _sp = _sy = double.PositiveInfinity;
                Log(new(t.At, tipped ? "tipped" : "lost-after-pickup", true, tipped
                    ? $"origin {old}->{_origin}; tipped where he stood at {Fmt(lastRoom)}; now {_sp:F0} mm / {Deg(_sy):F0} deg"
                    : $"origin {old}->{_origin}; hint {Fmt(lastRoom)}"));
            }
            else
            {
                // Same physical spot, new engine origin: carry the link across, widened.
                _links[_origin] = lastRoom.Compose(t.EnginePose.Inverse());
                _sp += DelocPosMm; _sy += DelocYawRad;
                _delocSinceNode = true;
                Log(new(t.At, "carried-over", true, $"origin {old}->{_origin} on the treads; now {_sp:F0} mm / {Deg(_sy):F0} deg"));
            }
        }
        else
        {
            _sp = _sy = double.PositiveInfinity;
            Log(new(t.At, "new-origin", true, $"origin {_origin}; no room pose yet"));
        }
        _lifted = !t.OnTreads;
        if (!_links.ContainsKey(_origin) && t.OnTreads) StartFloating(t.EnginePose, t.At);
    }

    private RoomFile? OnChargerFix(RobotTick t)
    {
        RoomFile? created = null;
        if (_room is null) { _room = created = new RoomFile(RoomFile.CurrentVersion, 0, t.At, Pose2.Identity); Log(new(t.At, "room-created", true, "first time seated on the charger; room origin is the charger")); }
        var robotRoom = _room.ChargerRoom.Compose(Docked);
        string before = _links.TryGetValue(_origin, out var oldLink) && double.IsFinite(_sp)
            ? $"; was {Fmt(oldLink.Compose(t.EnginePose))} ({robotRoom.DistanceTo(oldLink.Compose(t.EnginePose)):F0} mm, {Deg(robotRoom.HeadingTo(oldLink.Compose(t.EnginePose))):F0} deg off)"
            : "";
        if (!_links.ContainsKey(_origin)) _links[_origin] = robotRoom.Compose(t.EnginePose.Inverse());
        int seat = NodeAt(t.At, _origin, t.EnginePose);
        _graph.AddOrReplaceEdge(new GraphEdge(PoseGraph.Anchor, seat, robotRoom, OnChargerPosMm, OnChargerYawRad, "charger-seat"));
        Settle(t.At);
        _links[_origin] = robotRoom.Compose(t.EnginePose.Inverse());
        _sp = OnChargerPosMm; _sy = OnChargerYawRad;
        _hint = null; _candidates.Clear();
        SetFix("on-charger", t.At);
        Log(new(t.At, "on-charger", true, $"seated: {Fmt(robotRoom)}{before}{SinceCharger()}"));
        return created;
    }

    public void ChargerSeen(ChargerSighting s)
    {
        RoomFile? created = null;
        lock (_gate)
        {
            if (!_haveOrigin || s.OriginId != _origin) return;
            double range = s.RobotInOrigin.DistanceTo(s.ChargerInOrigin);
            if (!s.Still || range > MaxChargerRangeMm)
            {
                _ignored++;
                LogLimited(new(s.At, "charger-ignored", false, !s.Still ? $"sighting at {range:F0} mm while moving; not used" : $"sighting at {range:F0} mm is past {MaxChargerRangeMm:F0} mm; not used"));
                return;
            }
            // The engine can report a charger it already knows at the very same stored pose: that is the old estimate
            // again, not a new measurement (hardware 2026-12-14: two such "sightings" agreed within 0 mm and rejoined him
            // 18 cm off). Only a changed pose counts as evidence.
            if (_lastChargerPose is { } last && _lastChargerOrigin == s.OriginId &&
                last.DistanceTo(s.ChargerInOrigin) < SameChargerPoseMm && last.HeadingTo(s.ChargerInOrigin) < SameChargerPoseRad)
            {
                _ignored++;
                LogLimited(new(s.At, "charger-ignored", false, $"sighting at {range:F0} mm repeats the last charger pose; not used"));
                return;
            }
            _lastChargerPose = s.ChargerInOrigin; _lastChargerOrigin = s.OriginId;
            _lastStillSighting = s;
            var chargerRoom = _room?.ChargerRoom ?? Pose2.Identity;
            var measured = chargerRoom.Compose(s.ChargerInOrigin.Inverse());

            // Robot session 2026-12-16 run 30: charger sightings corrected him only while he was already sure of himself
            // (within 60 mm); unsure, each became a "hint" that never found an independent partner from the same spot, so
            // 40 sightings were ignored, his map stayed a metre off, and going home drove him away from the charger he
            // was looking at. The charger is the one fixed landmark: while he is placed, any sighting within 3 sigma of
            // where he thinks he is closes the loop. It goes into the map graph and the whole map re-settles around it, so
            // the views he saved on the way are corrected too.
            if (_room is not null && _links.TryGetValue(_origin, out var link) && PlacedLocked())
            {
                var have = link.Compose(s.RobotInOrigin);
                var meas = measured.Compose(s.RobotInOrigin);
                double off = have.DistanceTo(meas), gate = Math.Max(3 * _sp, TightGateFloorMm);
                if (off > gate)
                {
                    LogLimited(new(s.At, "charger-disagrees", false, $"sighting puts him at {Fmt(meas)}, {off:F0} mm from {Fmt(have)} (gate {gate:F0} mm); kept current"));
                    return;
                }
                int at = NodeAt(s.At, _origin, s.RobotInOrigin);
                var z = s.RobotInOrigin.Inverse().Compose(s.ChargerInOrigin).Compose(chargerRoom.Inverse());
                var edge = new GraphEdge(at, PoseGraph.Anchor, z, ChargerPosSigma(range), ChargerYawRad, "charger");
                _graph.AddOrReplaceEdge(edge);
                if (!Settle(s.At, edge))
                {
                    LogLimited(new(s.At, "charger-disagrees", false, $"sighting at {range:F0} mm did not fit the rest of his map; dropped"));
                    return;
                }
                double moved = have.DistanceTo(_links[_origin].Compose(s.RobotInOrigin)), turned = Deg(have.HeadingTo(_links[_origin].Compose(s.RobotInOrigin)));
                SetFix("charger", s.At);
                LogLimited(new(s.At, "charger-fix", true, $"range {range:F0} mm; moved {moved:F1} mm, {turned:F1} deg; now {_sp:F0} mm / {Deg(_sy):F1} deg{SinceCharger()}"));
                return;
            }

            // Rejoin (or first room): two independent pieces of evidence must agree.
            created = Offer(new Candidate(s.At, _origin, measured, s.RobotInOrigin, "charger", "charger",
                ChargerPosSigma(range), ChargerYawRad, FormattableString.Invariant($"charger at {range:F0} mm"),
                PoseGraph.Anchor, measured.Compose(s.RobotInOrigin), ChargerPosSigma(range), ChargerYawRad));
        }
        if (created is not null) RoomChanged?.Invoke(created);
    }

    private sealed record Candidate(DateTimeOffset At, uint Origin, Pose2 Transform, Pose2 Robot, string Family, string Source,
        double SigmaPos, double SigmaYaw, string Detail, int FromNode = -1, Pose2 Z = default, double EdgePos = 0, double EdgeYaw = 0);

    internal static readonly TimeSpan CandidateLife = TimeSpan.FromSeconds(90);
    internal const int MaxCandidates = 48;
    internal const double VisualRejoinMoveMm = 50, VisualRejoinTurnRad = 20 * Math.PI / 180;

    /// <summary>
    /// Rejoin rule (strict: rejoins were the source of the old map bugs). A single piece of evidence is a hint.
    /// Two are accepted together only when they come from independent views (a different keyframe and a
    /// different robot heading or spot; for the charger, a different robot spot), agree on where he is, and,
    /// when he still has a usable carried estimate, agree with that too.
    /// </summary>
    private RoomFile? Offer(Candidate c)
    {
        _candidates.RemoveAll(x => x.Origin != _origin || c.At - x.At > CandidateLife);
        var meas = c.Transform.Compose(c.Robot);
        for (int i = _candidates.Count - 1; i >= 0; i--)
        {
            var x = _candidates[i];
            bool independent = c.Family == "charger" && x.Family == "charger"
                ? x.Robot.DistanceTo(c.Robot) >= RejoinMoveMm || x.Robot.HeadingTo(c.Robot) >= RejoinTurnRad
                : x.Source != c.Source && (x.Robot.DistanceTo(c.Robot) >= VisualRejoinMoveMm || x.Robot.HeadingTo(c.Robot) >= VisualRejoinTurnRad);
            if (!independent) continue;
            var a = x.Transform.Compose(c.Robot);
            double dPos = a.DistanceTo(meas), dYaw = a.HeadingTo(meas);
            string family = c.Family == x.Family ? c.Family : "mixed";
            if (dPos > RejoinAgreeMm || dYaw > RejoinAgreeRad)
            {
                LogLimited(new(c.At, family + "-rejoin", false, $"{c.Detail} and {x.Detail} disagree by {dPos:F0} mm / {Deg(dYaw):F1} deg"));
                continue;
            }
            if (_links.TryGetValue(_origin, out var prior) && double.IsFinite(_sp) && _sp <= UncertainPosMm)
            {
                var have = prior.Compose(c.Robot);
                double off = have.DistanceTo(meas), gate = Math.Max(3 * _sp, 60);
                if (off > gate)
                {
                    Log(new(c.At, family + "-rejoin", false, $"{c.Detail} and {x.Detail} agree, but put him {off:F0} mm from his carried estimate (gate {gate:F0} mm); not joined"));
                    _candidates.Clear();
                    return null;
                }
            }
            RoomFile? created = null;
            if (_room is null)
            {
                if (c.Family != "charger" || x.Family != "charger") { _candidates.Add(c); return null; }
                _room = created = new RoomFile(RoomFile.CurrentVersion, 0, c.At, Pose2.Identity);
            }
            string hint = _hint is { } h ? $"; {meas.DistanceTo(h):F0} mm from where he was before ({_hintReason})" : "";
            double avgTheta = Pose2.Wrap(x.Transform.Theta + 0.5 * Pose2.Wrap(c.Transform.Theta - x.Transform.Theta));
            var avg = new Pose2((x.Transform.X + c.Transform.X) / 2, (x.Transform.Y + c.Transform.Y) / 2, avgTheta);
            _links[_origin] = avg;
            _sp = Math.Max(c.SigmaPos, x.SigmaPos); _sy = Math.Max(c.SigmaYaw, x.SigmaYaw);
            _hint = null; _candidates.Clear();
            // Join the graph: both agreeing pieces of evidence become edges, so the segment he mapped while lost joins the room.
            foreach (var ev in new[] { x, c })
            {
                if (ev.FromNode < 0 || !_graph.Contains(ev.FromNode)) continue;
                int node = NodeAt(ev.At, ev.Origin, ev.Robot);
                if (_graph.Contains(node)) _graph.AddEdge(new GraphEdge(ev.FromNode, node, ev.Z, ev.EdgePos, ev.EdgeYaw, "rejoin"));
            }
            _floating = false; _floatIds.Clear();
            Settle(c.At);
            string kind = created is null ? family + "-rejoin" : "room-created";
            SetFix(kind, c.At);
            Log(new(c.At, kind, true, $"{x.Detail} and {c.Detail} agree within {dPos:F0} mm / {Deg(dYaw):F1} deg; at {Fmt(avg.Compose(c.Robot))}{hint}"));
            return created;
        }
        _candidates.Add(c);
        // A full relocalize look is 16 views of up to 3 matches each; with room for only 24, thin wrong matches pushed out
        // good ones before their independent partner arrived (replay of robot sessions 2026-12-14).
        if (_candidates.Count > MaxCandidates) _candidates.RemoveAt(0);
        LogLimited(new(c.At, c.Family + "-hint", false, $"{c.Detail} puts him at {Fmt(meas)}; needs a second, independent view"));
        return null;
    }

    /// <summary>True when what he sees now may be written into the room (keyframes, map): localized and on his treads.</summary>
    /// <summary>Sure enough to write the room map: the same bound as saving views (hardware 2026-12-14: with the map written only
    /// while localized, his turning kept him uncertain and the map stopped growing). How far out he may write is
    /// <see cref="MapRadiusMm"/>.</summary>
    public bool CanMap => CanAddViews;

    /// <summary>How far from himself he may write what his engine sees: a heading error matters little close by and a lot
    /// far away, so the radius shrinks as his heading uncertainty grows (40 mm of sideways error at the edge, at most 700 mm).
    /// Null when he may not map at all.</summary>
    public double? MapRadiusMm { get { lock (_gate) return !_lifted && _wasOnTreads && StateLocked() != RoomLocalization.Lost && _sp <= ViewMaxSigmaMm && _sy <= ViewMaxSigmaYaw ? Math.Min(700, MapEdgeErrorMm / Math.Max(_sy, 1e-3)) : null; } }

    public const double MapEdgeErrorMm = 40;

    /// <summary>Sure enough to save a new view (hardware 2026-12-14: one 90 degree turn tipped him to uncertain, and with views
    /// saved only while localized he could never fix himself facing a new way). The view keeps the uncertainty it was saved
    /// with, and a match can never make him surer than that.</summary>
    public bool CanAddViews { get { lock (_gate) return !_lifted && _wasOnTreads && StateLocked() != RoomLocalization.Lost && _sp <= ViewMaxSigmaMm && _sy <= ViewMaxSigmaYaw; } }

    public const double ViewMaxSigmaMm = 60;
    public static readonly double ViewMaxSigmaYaw = 10 * Math.PI / 180;

    /// <summary>His current room pose and uncertainty, if he has a usable one.</summary>
    public (Pose2 Pose, double SigmaPos, double SigmaYaw)? Current
    {
        get
        {
            lock (_gate)
                return _haveOrigin && _engine is { } e && _links.TryGetValue(_origin, out var l) && double.IsFinite(_sp) ? (l.Compose(e), _sp, _sy) : null;
        }
    }

    /// <summary>The room pose for an engine pose in the current origin (null without a link).</summary>
    public Pose2? ToRoom(uint origin, Pose2 engine) { lock (_gate) return origin == _origin && !_floating && _links.TryGetValue(origin, out var l) ? l.Compose(engine) : null; }

    /// <summary>The engine pose in the current origin for a room pose (null without a link).</summary>
    public Pose2? ToEngine(Pose2 room) { lock (_gate) return _haveOrigin && (!_floating || double.IsFinite(_sp)) && _links.TryGetValue(_origin, out var l) ? l.Inverse().Compose(room) : null; }

    /// <summary>
    /// A visual measurement of his room pose at a frame. <paramref name="sigmaPos"/> = infinity for a heading-only
    /// (compass) fix. Sigmas must already include the keyframe's own uncertainty: a fix never makes him surer than
    /// the keyframe he matched, so a keyframe cannot confirm itself into false confidence.
    /// With a usable estimate it is gated and fused; while lost a full pose is a rejoin candidate.
    /// </summary>
    public bool VisualFix(DateTimeOffset at, uint origin, Pose2 engineAtFrame, Pose2 measuredRoom, double sigmaPos, double sigmaYaw, string source, string detail,
        int keyframe = -1, Pose2 relative = default, double edgeSigmaPos = 0, double edgeSigmaYaw = 0)
    {
        RoomFile? created = null; bool fused = false;
        lock (_gate)
        {
            if (!_haveOrigin || origin != _origin) return false;
            if (_links.TryGetValue(_origin, out var link) && PlacedLocked())
            {
                var have = link.Compose(engineAtFrame);
                bool hasPos = double.IsFinite(sigmaPos);
                double off = hasPos ? have.DistanceTo(measuredRoom) : 0, dyaw = Pose2.Wrap(measuredRoom.Theta - have.Theta);
                double posGate = hasPos ? Math.Max(3 * Math.Sqrt(_sp * _sp + sigmaPos * sigmaPos), TightGateFloorMm) : double.PositiveInfinity;
                double yawGate = Math.Max(3 * Math.Sqrt(_sy * _sy + sigmaYaw * sigmaYaw), 4 * Math.PI / 180);
                if (off > posGate || Math.Abs(dyaw) > yawGate)
                {
                    LogLimited(new(at, "visual-disagrees", false, $"{detail}: {off:F0} mm / {Deg(dyaw):F1} deg from his estimate (gates {posGate:F0} mm / {Deg(yawGate):F1} deg); kept current"));
                    return false;
                }
                // Mapping: the match is a graph edge; one that does not fit the rest of his map is dropped and not used.
                if (keyframe >= 0 && _graph.Contains(keyframe))
                {
                    int node = NodeAt(at, origin, engineAtFrame);
                    if (node != keyframe)
                    {
                        var edge = _graph.AddOrReplaceEdge(new GraphEdge(keyframe, node, relative, hasPos ? edgeSigmaPos : HeadingOnlyPosMm, edgeSigmaYaw, hasPos ? "match" : "heading"));
                        if (!Settle(at, edge, relink: false))
                        {
                            LogLimited(new(at, "map-rejects", false, $"{detail}: does not fit the rest of his map; dropped"));
                            return false;
                        }
                        have = link.Compose(engineAtFrame);
                    }
                }
                // Tracking: correct where he is now.
                double wp = hasPos ? _sp * _sp / (_sp * _sp + sigmaPos * sigmaPos) : 0;
                double wy = _sy * _sy / (_sy * _sy + sigmaYaw * sigmaYaw);
                var next = new Pose2(have.X + wp * (measuredRoom.X - have.X), have.Y + wp * (measuredRoom.Y - have.Y), Pose2.Wrap(have.Theta + wy * dyaw));
                _links[_origin] = next.Compose(engineAtFrame.Inverse());
                if (hasPos) _sp = Math.Min(_sp, sigmaPos);
                _sy = Math.Min(_sy, sigmaYaw);
                SetFix(source, at);
                LogLimited(new(at, source, true, FormattableString.Invariant($"{detail}: moved {have.DistanceTo(next):F1} mm, turned {Deg(Pose2.Wrap(next.Theta - have.Theta)):F2} deg; now {_sp:F0} mm / {Deg(_sy):F1} deg")));
                fused = true;
            }
            else if (double.IsFinite(sigmaPos) && _room is not null)
            {
                created = Offer(new Candidate(at, _origin, measuredRoom.Compose(engineAtFrame.Inverse()), engineAtFrame, "keyframe", source,
                    sigmaPos, sigmaYaw, detail, keyframe, relative, edgeSigmaPos, edgeSigmaYaw));
            }
        }
        if (created is not null) RoomChanged?.Invoke(created);
        return fused;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Map back end: a pose graph of his views (graph SLAM, as RTAB-Map). Robot sessions 2026-12-15: views were saved
    // only while he was within 6 cm, so the map never grew past the charger; out of it nothing matched, he went "lost",
    // and every answer to "lost" was to spin, which made him more lost. Now every view is a node chained by odometry,
    // every match an edge, and recognising a place corrects the whole path behind him. While lost he keeps mapping in a
    // floating segment that joins the room when two independent matches agree.
    // ---------------------------------------------------------------------------------------------------------------
    public const int FrameNodeBase = 1_000_000;          // nodes without a saved view (a match or seat between views)
    internal const double HeadingOnlyPosMm = 1e5;        // a compass match says nothing about position
    internal const double NodeReuseMm = 40, NodeReuseRad = 8 * Math.PI / 180;
    internal const double OdoFloorMm = 3, OdoFloorRad = 0.3 * Math.PI / 180;

    private readonly PoseGraph _graph = new();
    private KeyframeStore? _store;
    private int _nextFrameNode = FrameNodeBase;
    private int? _node; private Pose2 _engineAtNode; private uint _nodeOrigin;
    private double _distSinceNode, _turnSinceNode, _slipSinceNode;
    // Robot trials 2026-12-16: the uncertainty model said 21 deg after a search where charger sightings then corrected
    // 0-3 deg. To set YawPerRad / PosPerMm from data, every charger fix reports the motion since the previous one.
    private double _distSinceCharger, _turnSinceCharger;
    private string SinceCharger() { var t = FormattableString.Invariant($"; since last charger fix: drove {_distSinceCharger:F0} mm, turned {Deg(_turnSinceCharger):F0} deg"); _distSinceCharger = _turnSinceCharger = 0; return t; }
    private bool _chainBroken, _delocSinceNode;
    private bool _floating;
    private readonly HashSet<int> _floatIds = new();

    /// <summary>The keyframe store whose views are graph nodes: thinned views leave the graph, and views move with it.</summary>
    public void Attach(KeyframeStore store)
    {
        lock (_gate) _store = store;
        store.Removed += id => { lock (_gate) RemoveNodeBridged(id); };
    }

    /// <summary>
    /// Where a new view taken now should be filed, and how sure that is: his room pose while placed, or his guessed
    /// pose in the floating segment while lost. Null while lifted, off his treads or with no engine pose.
    /// </summary>
    public (Pose2 Pose, double SigmaPos, double SigmaYaw, bool Floating)? ViewPose(uint origin, Pose2 engineAtFrame)
    {
        lock (_gate)
            return _haveOrigin && origin == _origin && !_lifted && _wasOnTreads && _links.TryGetValue(origin, out var l)
                ? (l.Compose(engineAtFrame), _floating ? double.PositiveInfinity : _sp, _floating ? double.PositiveInfinity : _sy, _floating)
                : null;
    }

    /// <summary>True for a view in the floating segment (filed while lost).</summary>
    public bool IsFloating(int id) { lock (_gate) return _floatIds.Contains(id); }

    /// <summary>A copy of the floating segment's view ids (safe to use under another lock).</summary>
    public HashSet<int> FloatingIds() { lock (_gate) return _floatIds.ToHashSet(); }

    /// <summary>A view was saved at this frame: make it a graph node chained to the last one.</summary>
    public void ViewAdded(int keyframeId, DateTimeOffset at, uint origin, Pose2 engineAtFrame)
    {
        lock (_gate) if (origin == _origin && _links.ContainsKey(origin)) AddNode(keyframeId, origin, engineAtFrame);
    }

    public int GraphNodes { get { lock (_gate) return _graph.Nodes.Count - 1; } }
    public int GraphEdges { get { lock (_gate) return _graph.Edges.Count; } }

    /// <summary>A node for his pose at this frame: the last node when he has hardly moved since, else a new frame node.</summary>
    private int NodeAt(DateTimeOffset at, uint origin, Pose2 engineAtFrame)
    {
        if (_node is { } n && _graph.Contains(n) && !_chainBroken && !_delocSinceNode && _nodeOrigin == origin &&
            _engineAtNode.DistanceTo(engineAtFrame) <= NodeReuseMm && _engineAtNode.HeadingTo(engineAtFrame) <= NodeReuseRad &&
            _turnSinceNode <= 2 * NodeReuseRad)
            return n;
        int id = _nextFrameNode++;
        AddNode(id, origin, engineAtFrame);
        // Frame nodes only carry matches between views; keep the newest few hundred so optimizing stays quick.
        var frames = _graph.Nodes.Keys.Where(k => k >= FrameNodeBase && k != id).OrderBy(k => k).ToList();
        for (int i = 0; i < frames.Count - MaxFrameNodes; i++) RemoveNodeBridged(frames[i]);
        return id;
    }

    internal const int MaxFrameNodes = 300;

    // His motion since the last node, with the turns his gyro missed put back (TurnScale), up to the last tick.
    private Pose2 _sinceNode = Pose2.Identity;
    private Pose2 SinceTick(Pose2 engineAtFrame) => _engine is { } e ? e.Inverse().Compose(engineAtFrame) : Pose2.Identity;

    private void AddNode(int id, uint origin, Pose2 engineAtFrame)
    {
        if (!_links.TryGetValue(origin, out var link)) return;
        var guess = link.Compose(engineAtFrame);
        if (_graph.Contains(id)) _graph.SetNode(id, guess); else _graph.AddNode(id, guess);
        if (_node is { } prev && _graph.Contains(prev) && prev != id && !_chainBroken)
        {
            var z = _nodeOrigin == origin ? _sinceNode.Compose(SinceTick(engineAtFrame)) : _graph[prev].Inverse().Compose(guess);
            double sp = OdoFloorMm + PosPerMm * _distSinceNode + _slipSinceNode + (_delocSinceNode ? DelocPosMm : 0);
            double sy = OdoFloorRad + YawPerRad * _turnSinceNode + YawPerMm * _distSinceNode + (_delocSinceNode ? DelocYawRad : 0);
            _graph.AddEdge(new GraphEdge(prev, id, z, sp, sy, "odometry"));
        }
        if (_floating) _floatIds.Add(id);
        _node = id; _sinceNode = SinceTick(engineAtFrame).Inverse(); _engineAtNode = engineAtFrame; _nodeOrigin = origin;
        _distSinceNode = _turnSinceNode = _slipSinceNode = 0; _chainBroken = _delocSinceNode = false;
    }

    /// <summary>
    /// Re-optimize the graph after new evidence, drop matches that do not fit, move the saved views, and re-place him
    /// from his last node. Returns false when <paramref name="added"/> itself was dropped.
    /// </summary>
    private bool Settle(DateTimeOffset at, GraphEdge? added = null, bool relink = true)
    {
        var dropped = _graph.OptimizeRejecting();
        foreach (var d in dropped) Log(new(at, "map-dropped", false, $"{d.Kind} {d.From}->{d.To} did not fit ({d.SigmaPosMm:F0} mm / {Deg(d.SigmaYawRad):F1} deg)"));
        var u = _graph.Uncertainty();
        _store?.Update(_graph.Nodes, u);
        if (relink && _node is { } n && _nodeOrigin == _origin && u.TryGetValue(n, out var nu) && _engine is { } e)
        {
            _links[_origin] = _graph[n].Compose(_sinceNode).Compose(e.Inverse());
            _sp = nu.SigmaPosMm + PosPerMm * _distSinceNode + _slipSinceNode;
            _sy = nu.SigmaYawRad + YawPerRad * _turnSinceNode;
            if (_floating) { _floating = false; _floatIds.Clear(); Log(new(at, "segment-joined", true, "what he mapped while lost joined the room")); }
        }
        if (!_floating) DropUnplacedViews(at, u);
        return added is null || !dropped.Contains(added);
    }

    /// <summary>No link for this origin: keep mapping in a floating segment, filed around his best guess (or the engine's frame).</summary>
    private void StartFloating(Pose2 engine, DateTimeOffset at)
    {
        var guess = _hint ?? Pose2.Identity;
        _links[_origin] = guess.Compose(engine.Inverse());
        // A previous floating segment that never joined is in a frame of its own: its views can't be placed, so they go.
        if (_floatIds.Count > 0)
        {
            var gone = _floatIds.ToHashSet();
            foreach (var id in gone) _graph.RemoveNode(id);
            _store?.RemoveAll(k => gone.Contains(k.Id));
        }
        _floating = true; _floatIds.Clear();
        _node = null; _chainBroken = true;
        _sp = _sy = double.PositiveInfinity;
        Log(new(at, "floating", true, _hint is null ? "no room pose: mapping in a new segment until he recognises a place" : $"mapping around his last known pose {Fmt(guess)} until he recognises a place"));
    }

    /// <summary>A thinned view leaves the graph; its odometry neighbours are joined directly so the chain holds.</summary>
    private void RemoveNodeBridged(int id)
    {
        if (!_graph.Contains(id)) return;
        var odo = _graph.Edges.Where(e => (e.From == id || e.To == id) && e.Kind is "odometry" or "prior").ToList();
        var before = odo.FirstOrDefault(e => e.To == id); var after = odo.FirstOrDefault(e => e.From == id);
        if (before is not null && after is not null)
            _graph.AddEdge(new GraphEdge(before.From, after.To, before.Z.Compose(after.Z),
                Math.Sqrt(before.SigmaPosMm * before.SigmaPosMm + after.SigmaPosMm * after.SigmaPosMm),
                Math.Sqrt(before.SigmaYawRad * before.SigmaYawRad + after.SigmaYawRad * after.SigmaYawRad), "odometry"));
        _graph.RemoveNode(id);
        if (_node == id) { _node = null; _chainBroken = true; }
    }

    /// <summary>Save the graph (nodes and edges) next to the keyframes. Floating segments that never joined are left out.</summary>
    public void SaveGraph(string path)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var keep = _graph.Component(PoseGraph.Anchor);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var w = new BinaryWriter(File.Create(temp)))
                {
                    w.Write(GraphMagic); w.Write(_nextFrameNode);
                    var nodes = _graph.Nodes.Where(kv => kv.Key != PoseGraph.Anchor && keep.Contains(kv.Key)).ToList();
                    w.Write(nodes.Count);
                    foreach (var (id, p) in nodes) { w.Write(id); w.Write(p.X); w.Write(p.Y); w.Write(p.Theta); }
                    var edges = _graph.Edges.Where(e => keep.Contains(e.From) && keep.Contains(e.To)).ToList();
                    w.Write(edges.Count);
                    foreach (var e in edges) { w.Write(e.From); w.Write(e.To); w.Write(e.Z.X); w.Write(e.Z.Y); w.Write(e.Z.Theta); w.Write(e.SigmaPosMm); w.Write(e.SigmaYawRad); w.Write(e.Kind); }
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    /// <summary>
    /// Load the graph; without a graph file (maps saved before 2026-12-15) every saved view is tied to the anchor
    /// by a prior edge carrying the uncertainty it was saved with. Views not in the graph are tied the same way.
    /// </summary>
    public void LoadGraph(string? path)
    {
        lock (_gate)
        {
            _graph.Clear(); _node = null; _chainBroken = true; _floatIds.Clear();
            if (path is not null && File.Exists(path))
            {
                using var r = new BinaryReader(File.OpenRead(path));
                if (r.ReadInt32() != GraphMagic) throw new InvalidDataException($"{path} is not a room graph");
                _nextFrameNode = Math.Max(FrameNodeBase, r.ReadInt32());
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) { int id = r.ReadInt32(); _graph.AddNode(id, new Pose2(r.ReadDouble(), r.ReadDouble(), r.ReadDouble())); }
                int m = r.ReadInt32();
                for (int i = 0; i < m; i++)
                {
                    int a = r.ReadInt32(), b = r.ReadInt32();
                    var z = new Pose2(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
                    double sp = r.ReadDouble(), sy = r.ReadDouble(); string kind = r.ReadString();
                    if (_graph.Contains(a) && _graph.Contains(b)) _graph.AddEdge(new GraphEdge(a, b, z, sp, sy, kind));
                }
            }
            // Views filed while lost whose segment never joined the room have no room pose: drop them.
            _store?.RemoveAll(k => !_graph.Contains(k.Id) && !(double.IsFinite(k.SigmaPosMm) && double.IsFinite(k.SigmaYawRad)));
            foreach (var k in _store?.All() ?? [])
            {
                if (_graph.Contains(k.Id)) continue;
                _graph.AddNode(k.Id, k.RoomPose);
                if (double.IsFinite(k.SigmaPosMm) && double.IsFinite(k.SigmaYawRad))
                    _graph.AddEdge(new GraphEdge(PoseGraph.Anchor, k.Id, k.RoomPose, Math.Max(k.SigmaPosMm, 5), Math.Max(k.SigmaYawRad, 0.5 * Math.PI / 180), "prior"));
            }
            // Views the graph lost (thinned while the bridge was down) are not kept as nodes.
            var views = (_store?.All() ?? []).Select(k => k.Id).ToHashSet();
            foreach (var id in _graph.Nodes.Keys.Where(id => id != PoseGraph.Anchor && id < FrameNodeBase && !views.Contains(id)).ToList()) _graph.RemoveNode(id);
            var u = _graph.Uncertainty();
            DropUnplacedViews(DateTimeOffset.UtcNow, u);
            _store?.Update(_graph.Nodes, u);
        }
    }

    /// <summary>
    /// Robot session 2026-12-17: lost across the room, he saved 12 views; carried to the charger (a pickup breaks the
    /// odometry chain), his segment was declared joined though nothing tied those views to the room. They stayed in his
    /// map beside the charger with no room pose. A view with no chain to the room (and not in a live floating segment)
    /// can never be placed: drop it.
    /// </summary>
    private void DropUnplacedViews(DateTimeOffset at, IReadOnlyDictionary<int, (double SigmaPosMm, double SigmaYawRad)> u)
    {
        if (_store is null) return;
        var gone = _store.All().Select(k => k.Id).Where(id => !u.ContainsKey(id) && !(_floating && _floatIds.Contains(id))).ToHashSet();
        if (gone.Count == 0) return;
        foreach (var id in gone) { _graph.RemoveNode(id); if (_node == id) { _node = null; _chainBroken = true; } }
        _store.RemoveAll(k => gone.Contains(k.Id));
        Log(new(at, "views-dropped", true, $"{gone.Count} view(s) saved while lost had nothing tying them to the room; removed"));
    }

    public static string GraphPathFor(string filesPath, uint serial) => Path.Combine(filesPath, "room", $"{serial:X8}.graph.bin");
    private const int GraphMagic = 0x47524631; // "GRF1"

/// <summary>Replace the persistent room's places (labels). Raises <see cref="RoomChanged"/> so it is saved.</summary>
    public bool SetPlaces(Func<RoomPlace[], RoomPlace[]> change)
    {
        RoomFile? next;
        lock (_gate)
        {
            if (_room is null) return false;
            _room = next = _room with { Places = change(_room.Places ?? []) };
        }
        RoomChanged?.Invoke(next);
        return true;
    }

    public RoomSnapshot Snapshot()
    {
        lock (_gate)
        {
            Pose2? pose = _haveOrigin && _engine is { } e && _links.TryGetValue(_origin, out var link) && double.IsFinite(_sp) ? link.Compose(e) : null;
            return new(_room is not null, StateLocked(), _origin, pose,
                pose is null ? null : _sp, pose is null ? null : Deg(_sy),
                _hint, _hintReason, _lastFix, _lastFixAt, _room?.ChargerRoom, _recent.ToArray(), _ignored);
        }
    }

    private RoomLocalization StateLocked()
    {
        if (!_haveOrigin || !_links.ContainsKey(_origin) || !double.IsFinite(_sp)) return RoomLocalization.Lost;
        if (_sp <= LocalizedPosMm && _sy <= LocalizedYawRad) return RoomLocalization.Localized;
        return PlacedLocked() ? RoomLocalization.Uncertain : RoomLocalization.Lost;
    }

    private void SetFix(string kind, DateTimeOffset at) { _lastFix = kind; _lastFixAt = at; _trackAt = at; _trackSp = _sp; _trackSy = _sy; }

    // Tracking vs. global uncertainty (robot session 2026-12-16, run 28 replay): views saved far from the charger carry
    // the uncertainty he had when he saved them, and a fix against a view can't make him surer than the view. So his
    // global sigma climbed past 250 mm while every frame still matched (96 of 97 floor points, 2 s earlier), he was
    // called lost, and the fixes that would have kept him going were refused. As in SLAM systems, lost now means
    // tracking failed: his dead-reckoning error has grown by a real amount since the last accepted fix (a turn on the
    // spot adds about 4 deg a circle, so look-arounds in new ground keep him; a long blind drive does not). A large
    // sigma while tracking is "uncertain"; it shrinks when he closes a loop (charger, or views saved near it).
    internal const double TrackLoseGrowMm = 200, TrackLoseGrowRad = 20 * Math.PI / 180;
    internal static readonly TimeSpan TrackLoseAfter = TimeSpan.FromSeconds(120);
    private DateTimeOffset _trackAt = DateTimeOffset.MinValue, _lastTickAt;
    private double _trackSp, _trackSy;

    private bool TrackingLocked() =>
        _trackAt != DateTimeOffset.MinValue && _sp - _trackSp <= TrackLoseGrowMm && _sy - _trackSy <= TrackLoseGrowRad &&
        _lastTickAt - _trackAt <= TrackLoseAfter;

    /// <summary>Placed well enough to use fixes and plans: inside the uncertain bound, or still tracking.</summary>
    private bool PlacedLocked() => double.IsFinite(_sp) && ((_sp <= UncertainPosMm && _sy <= UncertainYawRad) || TrackingLocked());

    private void LogLimited(RoomEvidence e)
    {
        if (_lastLogged.TryGetValue(e.Kind, out var last) && e.At - last < TimeSpan.FromSeconds(5)) return;
        _lastLogged[e.Kind] = e.At;
        Log(e);
    }

    // What his doubt grew by from driving and turning since the last piece of evidence was logged: the growth itself is
    // never logged (every tick), so a slip line used to look as if a 9 mm slip had doubled him (seed 291: 204 -> 409 mm).
    private double _loggedSp = double.NaN, _loggedDist, _loggedTurn;
    private string SinceLoggedLocked()
    {
        if (!double.IsFinite(_loggedSp) || !double.IsFinite(_sp) || _sp - _loggedSp < 1) return "";
        return FormattableString.Invariant($" (and +{_sp - _loggedSp:F0} mm from {_loggedDist:F0} mm driven, {Deg(_loggedTurn):F0} deg turned since {_loggedSp:F0} mm)");
    }

    private void Log(RoomEvidence e)
    {
        _loggedSp = _sp; _loggedDist = 0; _loggedTurn = 0;
        _recent.Enqueue(e);
        while (_recent.Count > 16) _recent.Dequeue();
        Evidence?.Invoke(e);
    }

    private static double Deg(double rad) => rad * 180 / Math.PI;
    private static string Fmt(Pose2 p) => FormattableString.Invariant($"({p.X:F0}, {p.Y:F0}) mm {Deg(p.Theta):F0} deg");
}
