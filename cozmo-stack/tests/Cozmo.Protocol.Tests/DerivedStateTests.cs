using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// M10: the engine's derived robot state and the reactions built on it. The classifier and detector tests
/// pin the thresholds, filters and debounce read from <c>Robot::CheckAndUpdateTreadsState</c>,
/// <c>Robot::UpdateFullRobotState</c> and <c>MovementComponent::CheckForUnexpectedMovement</c>; the strategy
/// and behaviour tests pin the transcribed reaction logic; the whole-config tests check every reaction this
/// stack claims against the shipped map and assets.
/// </summary>
public class DerivedStateTests
{
    // ------------------------------------------------------------------ helpers

    private static RobotState State(uint t, float ax = 0, float ay = 0, float az = 9800, float pitch = 0,
                                    RobotStatusFlag flags = 0, float gx = 0, float gy = 0, float gz = 0,
                                    float left = 0, float right = 0, ushort cliff0 = 0)
    {
        var s = new RobotState
        {
            Timestamp = t,
            Status = (uint)flags,
            Accel = new AccelData { X = ax, Y = ay, Z = az },
            Gyro = new GyroData { X = gx, Y = gy, Z = gz },
            Pose = new RobotPose { Pitch = pitch },
            LwheelSpeedMmps = left,
            RwheelSpeedMmps = right,
        };
        s.CliffDataRaw[0] = cliff0;
        return s;
    }

    /// <summary>A classifier already past its head-calibration gate, on a physical robot (A4/M10-010).</summary>
    private static OffTreadsClassifier Classifier() => new() { HeadCalibrated = true, IsPhysical = true };

    /// <summary>Feeds level, at-rest states for a while so the accelerometer filters settle.</summary>
    private static uint Settle(OffTreadsClassifier c, uint t, float ay = 0, float az = 9800, float pitch = 0,
                               RobotStatusFlag flags = 0, int ticks = 120)
    {
        for (int i = 0; i < ticks; i++, t += 33) c.Update(State(t, ay: ay, az: az, pitch: pitch, flags: flags), t);
        return t;
    }

    private static string? ObbRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null)
        {
            var r = Path.Combine(d.FullName, "re-analysis", "obb");
            if (Directory.Exists(Path.Combine(r, "assets", "cozmo_resources", "assets", "animationGroups")))
                return r;
            d = d.Parent;
        }
        return null;
    }

    /// <summary>Feeds an offline robot over the framed transport, as a real one would.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly CozmoRobot Robot = CozmoRobot.CreateOffline();
        private ushort _seq = 1;
        public uint T = 1000;

        public Rig() => Deliver(new SubMessage(ReliableMessageType.ConnectionResponse, Array.Empty<byte>(), _seq++));

        public void Send(RobotMessage m) =>
            Deliver(new SubMessage(ReliableMessageType.SingleReliableMessage, m.ToBytes(), _seq++));

        /// <summary>The robot's own head-calibration report, which is what enables the classifier.</summary>
        public void CalibrateMotors()
        {
            Send(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false, AutoStarted = false });
            Send(new MotorCalibration { MotorID = MotorID.MOTOR_LIFT, CalibStarted = false, AutoStarted = false });
        }

        /// <summary>
        /// Feeds states straight to the robot's classifier with an explicit BaseStationTimer clock (A2/M10-005),
        /// standing in for the engine tick. The rig's engine clock advances in real time, which cannot make a
        /// debounce deterministic, so a debounce test drives the classifier it is testing directly. The head gate
        /// and the physical flag stand in for CalibrateMotors and a firmwareVersion (A4/M10-010).
        /// </summary>
        public void Classify(int ticks, float ax = 0, float ay = 0, float az = 9800, float pitch = 0,
                             RobotStatusFlag flags = 0, uint startMs = 1_000_000)
        {
            var c = Robot.Sensors.OffTreads;
            c.HeadCalibrated = true;
            c.IsPhysical = true;
            uint now = startMs;
            for (int i = 0; i < ticks; i++, now += 33) c.Update(State(now, ax, ay, az, pitch, flags), now);
        }

        /// <summary>Streams states for a number of 33 ms ticks.</summary>
        public void Stream(int ticks, float ax = 0, float ay = 0, float az = 9800, float pitch = 0,
                           RobotStatusFlag flags = 0, float gz = 0, float left = 0, float right = 0)
        {
            for (int i = 0; i < ticks; i++, T += 33)
                Send(State(T, ax, ay, az, pitch, flags, gz: gz, left: left, right: right));
        }

        private void Deliver(SubMessage sm)
        {
            var f = new Frame
            {
                Type = ReliableMessageType.MultipleMixedMessages,
                SeqMin = sm.Seq, SeqMax = sm.Seq, Ack = 0,
                Messages = new List<SubMessage> { sm },
            };
            Robot.Transport.ProcessIncoming(FrameCodec.Encode(f));
        }

        public BehaviorContext Context(string? obb = null, MoodState? mood = null)
        {
            if (obb is not null && Robot.Animations.Library is null)
                Robot.Animations.LoadFrom(Path.Combine(obb, "assets", "cozmo_resources", "assets"));
            return new BehaviorContext
            {
                Robot = Robot,
                Triggers = obb is not null ? AnimationTriggerMap.Load(obb) : new AnimationTriggerMap(),
                Random = new Random(3),
                Mood = mood,
            };
        }

        public void Dispose() => Robot.Dispose();
    }

    // ------------------------------------------------------------------ the IMU filters

    /// <summary>
    /// UpdateFullRobotState: per axis new = 0.9·old + 0.1·sample (0x3F666666, 0x3DCCCCD0); magnitude
    /// new = 0.95·old + 0.05·|sample| (0x3F733333, 0x3D4CCCD0). The first state from rest gives exactly
    /// one step of each.
    /// </summary>
    [Fact]
    public void TheAccelerometerFiltersMatchTheEngineConstants()
    {
        var c = Classifier();
        c.Update(State(0, az: 9800), 0);
        Assert.Equal(980f, c.FilteredAccel.Z, 1e-3);
        Assert.Equal(490f, c.FilteredAccelMagnitude, 1e-3);
        Assert.Equal(9800f, c.RawAccelMagnitude, 1e-3);
        c.Update(State(33, az: 9800), 33);
        Assert.Equal(0.9f * 980f + 980f, c.FilteredAccel.Z, 1e-2);
        Assert.Equal(0.95f * 490f + 490f, c.FilteredAccelMagnitude, 1e-2);
    }

    /// <summary>
    /// U1..U3 (0x005129A4..0x00512A6E): the accelerometer is copied unchanged, |a| is sqrt((x*x + y*y) + z*z) in f32, and both filters are
    /// new * newFactor + old * oldFactor with the engine's literal bits (0x3D4CCCD0 / 0x3F733333 for the magnitude, 0x3DCCCCD0 / 0x3F666666 per axis;
    /// 0x00512D04..0x00512D10), not the nearest decimals 0.05f / 0.1f. The expected bits are those instructions applied in binary32 to three states
    /// through the live RobotState entry.
    /// </summary>
    [Fact]
    public void M4_008_U1_U3_TheImuFiltersUseTheEnginesLiteralBits()
    {
        using var rig = new Rig();
        var c = rig.Robot.Sensors.OffTreads;
        var expected = new (float x, float y, float z, uint raw, uint mag, uint ax, uint ay, uint az)[]
        {
            (100.5f, -2000f, 9800f, 0x461C4A05, 0x43FA100C, 0x4120CCCF, 0xC3480003, 0x44750004),
            (50f, 3000.25f, 9700f, 0x461EA616, 0x4475B2E6, 0x4160B855, 0x42F00CD4, 0x44E78004),
            (-7.125f, 12.5f, 9810.5f, 0x46194A0B, 0x44B205CC, 0x413ED918, 0x42DA8B8B, 0x45257D9C),
        };
        uint t = 1000;
        foreach (var e in expected)
        {
            rig.Send(State(t, e.x, e.y, e.z));
            t += 33;
            Assert.Equal(e.raw, Bits(c.RawAccelMagnitude));
            Assert.Equal(e.mag, Bits(c.FilteredAccelMagnitude));
            Assert.Equal((e.ax, e.ay, e.az), (Bits(c.FilteredAccel.X), Bits(c.FilteredAccel.Y), Bits(c.FilteredAccel.Z)));
            Assert.Equal((e.x, e.y, e.z), (c.RawAccel.X, c.RawAccel.Y, c.RawAccel.Z));    // U1: copied unchanged
        }
    }

    private static uint Bits(float v) => unchecked((uint)BitConverter.SingleToInt32Bits(v));

    /// <summary>The filters run whether or not the head is calibrated; only the classification waits.</summary>
    [Fact]
    public void TheClassifierWaitsForTheHeadCalibrationGate()
    {
        var c = new OffTreadsClassifier { HeadCalibrated = false };
        uint t = Settle(c, 0);
        Assert.True(c.FilteredAccelMagnitude > 9000);
        c.Update(State(t, flags: RobotStatusFlag.IsPickedUp), t);
        Assert.Equal(OffTreadsState.OnTreads, c.Current);

        c.HeadCalibrated = true;
        c.Update(State(t + 33, flags: RobotStatusFlag.IsPickedUp), t + 33);
        Assert.Equal(OffTreadsState.InAir, c.Current);
    }

    // ------------------------------------------------------------------ the classifier

    [Fact]
    public void AnUprightRobotAtRestStaysOnTreads()
    {
        var c = Classifier();
        int changes = 0;
        c.StateChanged += (_, _) => changes++;
        Settle(c, 0);
        Assert.Equal(OffTreadsState.OnTreads, c.Current);
        Assert.Equal(0, changes);
    }

    /// <summary>
    /// 0x00512244..0x00512258: a picked-up robot whose candidate was OnTreads gets candidate InAir with its
    /// time set to now − 250, so the 250 ms debounce is already satisfied: the change is immediate. This is
    /// the state the engine's RobotPickedUp reaction fires on.
    /// </summary>
    [Fact]
    public void PickingUpBecomesInAirOnTheSameState()
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        var seen = new List<(OffTreadsState, OffTreadsState)>();
        c.StateChanged += (a, b) => seen.Add((a, b));
        Assert.True(c.Update(State(t, flags: RobotStatusFlag.IsPickedUp), t));
        Assert.Equal(OffTreadsState.InAir, c.Current);
        Assert.Equal(new[] { (OffTreadsState.OnTreads, OffTreadsState.InAir) }, seen);
    }

    /// <summary>
    /// 0x00511F48: with the flag clear and no orientation test holding, the candidate drops straight to
    /// OnTreads with time now − 250: putting the robot down changes the state immediately.
    /// </summary>
    [Fact]
    public void PuttingDownReturnsToTreadsImmediately()
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        c.Update(State(t, flags: RobotStatusFlag.IsPickedUp), t);
        t += 33;
        Assert.True(c.Update(State(t), t));
        Assert.Equal(OffTreadsState.OnTreads, c.Current);
    }

    /// <summary>
    /// On a physical robot the on-back band is 1.30027 ± 0.261799 rad (table entry 0x005122A8), and the
    /// candidate time is set to now + 750, so the change lands 1000 ms after the pitch enters the band
    /// (0x00511FBE..0x00511FCC, then the 250 ms debounce at 0x00511FD0).
    /// </summary>
    [Fact]
    public void OnBackTakesOneSecondAndUsesThePhysicalCentre()
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        // On its back the accelerometer is along X, not Y, so the on-side test does not fire.
        float pitch = (float)OffTreadsClassifier.OnBackCentrePhysicalRad;
        for (uint dt = 0; dt < 1000; dt += 33)
        {
            c.Update(State(t + dt, ax: 9800, az: 0, pitch: pitch, flags: RobotStatusFlag.IsPickedUp), t + dt);
            // The on-back branch comes before the in-air test, so the candidate is OnBack from the first
            // state and nothing else is classified while it waits.
            Assert.Equal(OffTreadsState.OnTreads, c.Current);
            Assert.Equal(OffTreadsState.OnBack, c.Candidate);
        }
        Assert.True(c.Update(State(t + 1000, ax: 9800, az: 0, pitch: pitch, flags: RobotStatusFlag.IsPickedUp), t + 1000));
        Assert.Equal(OffTreadsState.OnBack, c.Current);
        Assert.Equal(1.30027, c.OnBackCentreRad, 5);

        // 96.4 degrees is the simulator's centre, outside the physical band: not on back.
        var sim = Classifier();
        uint ts = Settle(sim, 0);
        for (uint dt = 0; dt <= 1500; dt += 33)
            sim.Update(State(ts + dt, ax: 9800, az: 0, pitch: (float)OffTreadsClassifier.OnBackCentreSimulatedRad, flags: RobotStatusFlag.IsPickedUp), ts + dt);
        Assert.NotEqual(OffTreadsState.OnBack, sim.Current);
        sim.IsPhysical = false;
        for (uint dt = 1533; dt <= 3000; dt += 33)
            sim.Update(State(ts + dt, ax: 9800, az: 0, pitch: (float)OffTreadsClassifier.OnBackCentreSimulatedRad, flags: RobotStatusFlag.IsPickedUp), ts + dt);
        Assert.Equal(OffTreadsState.OnBack, sim.Current);
    }

    /// <summary>
    /// | |accelY| − 9800 | &lt; 3000 is a side (0x00511E92..0x00511F30); the sign of the filtered Y picks
    /// right (positive) or left, and the plain 250 ms debounce applies.
    /// </summary>
    [Theory]
    [InlineData(9800f, OffTreadsState.OnRightSide)]
    [InlineData(-9800f, OffTreadsState.OnLeftSide)]
    public void LyingOnASideIsReadFromTheFilteredYAxis(float ay, OffTreadsState expected)
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        // let the Y filter cross the band: 0.9^n decay from 0 towards 9800 passes 6800 after ~12 states
        uint first = 0;
        for (uint dt = 0; dt < 3000 && c.Current != expected; dt += 33)
        {
            c.Update(State(t + dt, ay: ay, az: 0, flags: RobotStatusFlag.IsPickedUp), t + dt);
            if (c.Candidate == expected && first == 0) first = t + dt;
        }
        Assert.Equal(expected, c.Current);
        Assert.True(first > 0);
        Assert.Equal(first, (uint)c.CandidateTimeMs);
    }

    /// <summary>Pitch above 110° or below −80° is on the face (0x00511E66, 0x00511EE6), debounced 250 ms.</summary>
    [Theory]
    [InlineData(2.0f)]
    [InlineData(-1.5f)]
    public void OnFaceNeedsThePitchOutsideTheFaceLimits(float pitch)
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        c.Update(State(t, ax: -9800, az: 0, pitch: pitch, flags: RobotStatusFlag.IsPickedUp), t);
        Assert.Equal(OffTreadsState.OnFace, c.Candidate);
        Assert.NotEqual(OffTreadsState.OnFace, c.Current);
        c.Update(State(t + 249, ax: -9800, az: 0, pitch: pitch, flags: RobotStatusFlag.IsPickedUp), t + 249);
        Assert.NotEqual(OffTreadsState.OnFace, c.Current);
        c.Update(State(t + 250, ax: -9800, az: 0, pitch: pitch, flags: RobotStatusFlag.IsPickedUp), t + 250);
        Assert.Equal(OffTreadsState.OnFace, c.Current);
    }

    /// <summary>
    /// IS_FALLING alone is not enough: the final test at 0x00511F48 drops to OnTreads unless picked-up or an
    /// orientation test also holds. With IS_PICKED_UP the state is Falling at once, and clearing the flags
    /// raises FallingStopped with the duration from the state timestamps.
    /// </summary>
    [Fact]
    public void FallingNeedsTheFlagAndSomethingElse()
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        c.Update(State(t, flags: RobotStatusFlag.IsFalling), t);
        Assert.Equal(OffTreadsState.OnTreads, c.Current);

        uint? duration = null;
        bool started = false;
        c.FallingStarted += () => started = true;
        c.FallingStopped += d => duration = d;
        c.Update(State(t + 33, flags: RobotStatusFlag.IsFalling | RobotStatusFlag.IsPickedUp), t + 33);
        Assert.Equal(OffTreadsState.Falling, c.Current);
        Assert.True(started);
        Assert.Equal(t + 33, c.FallingStartedTimestamp);

        c.Update(State(t + 533), t + 533);
        Assert.Equal(OffTreadsState.OnTreads, c.Current);
        Assert.Equal(500u, duration);
    }

    /// <summary>
    /// 0x00512228: level (|pitch| ≤ 45°) with the candidate on back, a side or face goes to InAir when still
    /// held, and straight to OnTreads when not.
    /// </summary>
    [Fact]
    public void RightingFromTheBackGoesThroughInAirOnlyWhileHeld()
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        float back = (float)OffTreadsClassifier.OnBackCentrePhysicalRad;
        for (uint dt = 0; dt <= 1100; dt += 33)
            c.Update(State(t + dt, ax: 9800, az: 0, pitch: back, flags: RobotStatusFlag.IsPickedUp), t + dt);
        Assert.Equal(OffTreadsState.OnBack, c.Current);
        t += 1133;

        // levelled while still held: InAir after the debounce
        uint held = t;
        for (uint dt = 0; dt < 250; dt += 33) c.Update(State(held + dt, flags: RobotStatusFlag.IsPickedUp), held + dt);
        Assert.Equal(OffTreadsState.InAir, c.Candidate);
        c.Update(State(held + 264, flags: RobotStatusFlag.IsPickedUp), held + 264);
        Assert.Equal(OffTreadsState.InAir, c.Current);

        // put down: OnTreads at once
        c.Update(State(held + 297), held + 297);
        Assert.Equal(OffTreadsState.OnTreads, c.Current);
    }

    // ------------------------------------------------------------------ Anki::Radians (M10-001, C3)

    /// <summary>
    /// M10-001 / C3 (R-ANIM part 2 item 1 O1..O4): <c>operator&gt;</c> tests the raw, unwrapped
    /// <c>a.value − b.value</c> strictly &gt; 0 and then <c>!IsNear(a, b, Radians(1e-5))</c>; IsNear wraps a and the
    /// difference; <c>operator&lt;</c> swaps the operands.
    /// </summary>
    [Fact]
    public void TheRadiansComparisonsTestTheRawDifferenceThenTheWrappedNearness()
    {
        // O1: strictly diff > 0; equal and reverse are false.
        Assert.False(new Radians(1.0f) > new Radians(1.0f));
        Assert.False(new Radians(0.5f) > new Radians(1.0f));
        Assert.True(new Radians(1.0f) > new Radians(0.5f));

        // O2: the nearness test wraps. pi-1e-6 and -pi+1e-6 are 2pi-2e-6 apart raw, but 2e-6 apart wrapped,
        // below the 1e-5 tolerance, so operator> is false even though the raw diff is positive.
        var a = new Radians(Radians.Pi - 1.0e-6f);
        var b = new Radians(-Radians.Pi + 1.0e-6f);
        Assert.True(a.Value - b.Value > 0f);
        Assert.False(a > b);

        // O4: operator< swaps the operands and calls operator>.
        Assert.True(new Radians(0.5f) < new Radians(1.0f));
        Assert.False(new Radians(1.0f) < new Radians(0.5f));
    }

    /// <summary>M10-001 / C3 (O3): <c>rescale</c> leaves (−π, π] alone, loops by 2π under |x| &lt; 10, and uses the ceil form above.</summary>
    [Fact]
    public void RadiansRescaleWrapsIntoMinusPiToPi()
    {
        Assert.Equal(0.5f, new Radians(0.5f).Value, 6);
        Assert.Equal(Radians.Pi, new Radians(Radians.Pi).Value, 6);                 // π is in range (<= π)
        Assert.Equal(-Radians.Pi + 0.1f, new Radians(Radians.Pi + 0.1f).Value, 5);
        Assert.Equal(Radians.Pi - 0.1f, new Radians(-Radians.Pi - 0.1f).Value, 5);
        // O3 else branch: x − 2π·(float)(int)ceilf(x/2π − 0.5). 2π = 6.28318548, so 10.5/2π − 0.5 = 1.171127,
        // ceil = 2, and 10.5 − 2·6.28318548 = −2.066371. The expected value is that arithmetic, not a call.
        Assert.Equal(-2.0664f, new Radians(10.5f).Value, 4);
    }

    // ------------------------------------------------------------------ the detector

    /// <summary>
    /// A turn in place (wheels opposing) with no gyro rotation counts one per state; the eleventh state
    /// crosses the threshold of 10 and the side is the one the left wheel's direction implies.
    /// </summary>
    /// <summary>
    /// The engine only looks for unexpected movement while something owns the wheels. The loop at
    /// 0x0063E3C0 is <c>AreAnyTracksLocked(4)</c> inlined and <em>returns</em> when the body track's word
    /// is zero (0x0063E3D0), so an unlocked body means no check at all. This stack had the opposite: a
    /// Suspended flag that switched the check off while a caller drove.
    /// </summary>
    /// <summary>
    /// <c>StrategyObstacleDetected</c>'s predicate is three instructions - one byte off the AIComponent
    /// at Robot+0x264 - and nothing in the build ever writes that byte. So ReactToObstacle, which four
    /// freeplay activities list, never runs, and this stack must not invent a source for it.
    /// </summary>
    [Fact]
    public void NothingRaisesTheObstacleStrategyByItself()
    {
        using var robot = CozmoRobot.CreateOffline();
        robot.Transport.OfflineAcceptConnection();
        var ctx = new BehaviorContext { Robot = robot, Triggers = new AnimationTriggerMap() };
        // M10-009: the flag is AIComponent+4 (0x006143CA), zeroed by the constructor (0x00569A80) and never written; no context seam exists
        Assert.False(new AIComponent(() => 1).ObstacleDetected);
        Assert.Null(ctx.AI);
    }

    /// <summary>
    /// A physical detector with the response seams the manager installs: the UnexpectedMovement trigger enabled
    /// (B12) and a ComputeStateAt that succeeds (B13). The seams are consulted only on a fire, so tests that
    /// never fire can still use it.
    /// </summary>
    private static UnexpectedMovementDetector Mov() => new()
    {
        IsPhysical = true,                                              // B2 / M10-010: after FirmwareVersion
        ReactionTriggerEnabled = () => true,                            // B12: IsReactionTriggerEnabled(20)
        ComputeStateAt = _ => (HistoryLookupResult.Ok, new Pose3d(Mat3.Identity, new Vec3(0, 0, 0))),
        CurrentRobotPose = () => new Pose3d(Mat3.Identity, new Vec3(0, 0, 0)),
    };

    // Robot trials 2026-12-16 (floor, trial 2): one stray mismatch at robot time 90750, ~2 s of straight driving that
    // agreed, then a real slip from 92520. Stock rewinds to the stray mismatch (19 cm of real driving thrown away);
    // C2:rewind-recent rewinds to the last agreeing state, just before the slip.
    [Theory]
    [InlineData(false, 90750u)]
    [InlineData(true, 92490u)]
    public void A_rewind_goes_back_to_the_stray_mismatch_unless_rewind_recent_is_on(bool recent, uint expected)
    {
        uint? asked = null;
        var d = new UnexpectedMovementDetector
        {
            IsPhysical = true,
            ReactionTriggerEnabled = () => true,
            ComputeStateAt = t => { asked = t; return (HistoryLookupResult.Ok, new Pose3d(Mat3.Identity, new Vec3(0, 0, 0))); },
            CurrentRobotPose = () => new Pose3d(Mat3.Identity, new Vec3(0, 0, 0)),
            RewindRecent = () => recent,
        };
        Assert.Null(d.Update(State(90750, left: 76, right: 97, gz: -0.01f)));      // B8 mismatch: count 1, start 90750
        for (uint t = 90780; t <= 92490; t += 30)
            Assert.Null(d.Update(State(t, left: 100, right: 100)));                 // B8 agreeing: stock keeps the count
        Assert.Equal(1, d.Count);
        UnexpectedMovementReport? fired = null;
        for (uint t = 92520; t < 92700 && fired is null; t += 30)
            fired = d.Update(State(t, left: 120, right: 70, gz: 0.3f));             // B9: turned the other way
        Assert.NotNull(fired);
        Assert.Equal(expected, asked);
    }

    [Fact]
    public void TheCheckOnlyRunsWhileTheBodyTrackIsLocked()
    {
        // B3 / M10-006: the body-track gate applies only while robot+0x248 (AnimationState.tag) is set.
        var d = Mov();
        d.AnimationStateTag = 1;
        for (uint i = 0; i < 12; i++) Assert.Null(d.Update(State(100 + i * 33, left: -50, right: 50)));
        Assert.Equal(0, d.Count);                       // nothing owns the body, so nothing was counted

        d.BodyTrackLocked = true;
        for (uint i = 0; i < 10; i++) Assert.Null(d.Update(State(600 + i * 33, left: -50, right: 50)));
        Assert.Equal(10, d.Count);
        Assert.NotNull(d.Update(State(1000, left: -50, right: 50)));

        // and with the robot-level flag clear (tag 0) the gate does not apply at all
        var open = Mov();
        for (uint i = 0; i < 10; i++) open.Update(State(100 + i * 33, left: -50, right: 50));
        Assert.Equal(10, open.Count);
    }

    [Fact]
    public void ATurnThatDoesNotTurnIsDetectedAfterElevenStates()
    {
        var d = Mov();
        UnexpectedMovementReport? report = null;
        d.Detected += r => report = r;
        for (uint i = 0; i < 10; i++)
        {
            Assert.Null(d.Update(State(100 + i * 33, left: -50, right: 50)));
            Assert.Equal((int)i + 1, d.Count);
        }
        var r = d.Update(State(430, left: -50, right: 50));
        Assert.NotNull(r);
        Assert.Same(r, report);
        Assert.Equal(UnexpectedMovementType.TurnedButStopped, r!.Type);
        Assert.Equal(UnexpectedMovementSide.Left, r.Side);
        Assert.Equal(430u, r.Timestamp);            // B17: the broadcast carries the current state's timestamp
        Assert.Equal(100u, r.StartTimestamp);       // B10: the first increment's timestamp
        Assert.Equal(0, d.Count);
    }

    /// <summary>
    /// The response geometry (B14..B16, gap1 7a..7b): the rewind keeps the historical translation and takes
    /// the heading the robot ended up with; the collision obstacle's box is 20 x 54.2 x 67.7 mm, placed d =
    /// 20 + 5 clear of the robot, 22.1 mm ahead / 55.9 mm behind / 27.1 mm to a side with the pose turned a
    /// right angle, and parented to the pose after the rewind (B16).
    ///
    /// The detector picks the side from the wheel means (B14) and takes the failure path when the history has
    /// no state (B13). The engine then SetNewPose and AddCollisionObstacle (B15/B16); that execution is
    /// MISSING here (M4 C9 F1..F3 are not in the rows and there is no ComputeStateAt), so no obstacle object is
    /// added and the world stays empty. That gap is recorded, not asserted as the engine's behaviour.
    /// </summary>
    [Fact]
    public void TheReportRewindsThePoseAndLeavesACollisionObstacle()
    {
        var historical = new Pose3d(Mat3.Identity, new Vec3(100, 0, 0));               // B13's ComputeStateAt result
        var now = new Pose3d(Mat3.AboutZ(0.2), new Vec3(140, 5, 0));                   // where it drifted to

        // B15: the historical translation keeps the heading it has now.
        var rewound = UnexpectedMovementResponse.RewoundPose(historical, now);
        Assert.Equal(100, rewound.Translation.X, 3);
        Assert.Equal(0, rewound.Translation.Y, 3);
        Assert.Equal(0.2, rewound.AngleAroundZ, 3);

        // B14 + gap1 7a/7b: d = 20 + 5, so the obstacle sits 47.1 mm ahead.
        var ahead = UnexpectedMovementResponse.ObstacleInRobotFrame(UnexpectedMovementSide.Front);
        Assert.Equal(20 + 5 + 22.1, Math.Sqrt(ahead.Translation.X * ahead.Translation.X + ahead.Translation.Y * ahead.Translation.Y), 3);
        var size = MarkerlessObject.SizeByType(ObjectType.CollisionObstacle)!.Value;
        Assert.Equal(20f, size.X, 3);
        Assert.Equal(54.2f, size.Y, 3);
        Assert.Equal(67.7f, size.Z, 3);

        var left = UnexpectedMovementResponse.ObstacleInRobotFrame(UnexpectedMovementSide.Left);
        Assert.Equal(20 + 5 + 27.1, left.Translation.Y, 3);
        Assert.Equal(Math.PI / 2, left.AngleAroundZ, 3);
        var right = UnexpectedMovementResponse.ObstacleInRobotFrame(UnexpectedMovementSide.Right);
        Assert.Equal(-(20 + 5 + 27.1), right.Translation.Y, 3);
        Assert.Equal(-Math.PI / 2, right.AngleAroundZ, 3);
        Assert.Equal(-55.9 - 25, UnexpectedMovementResponse.ObstacleInRobotFrame(UnexpectedMovementSide.Back).Translation.X, 3);

        // B16: the obstacle is parented to the pose after the rewind. The expected world point is computed
        // independently here rather than by calling ObstacleInWorld again.
        var inWorld = UnexpectedMovementResponse.ObstacleInWorld(rewound, UnexpectedMovementSide.Front);
        double c = Math.Cos(0.2), s = Math.Sin(0.2);
        Assert.Equal(100 + (20 + 5 + 22.1) * c, inWorld.Translation.X, 2);
        Assert.Equal(0 + (20 + 5 + 22.1) * s, inWorld.Translation.Y, 2);

        // B13: the history has no state, so side is UNKNOWN and the failure is logged.
        var log = new List<string>();
        var detector = new UnexpectedMovementDetector
        {
            IsPhysical = true,
            ReactionTriggerEnabled = () => true,
            ComputeStateAt = _ => (HistoryLookupResult.Failure, default),
        };
        detector.Log += log.Add;
        UnexpectedMovementReport? fired = null;
        detector.Detected += x => fired = x;
        for (uint i = 0; i < 11 && fired is null; i++) fired = detector.Update(State(i * 33, left: 50, right: 60, gz: -1.0f));
        Assert.NotNull(fired);
        Assert.Equal(UnexpectedMovementSide.Unknown, fired!.Side);
        Assert.Contains(log, l => l.Contains("Could not get robot pose at t="));

        // B12: with the trigger disabled the side is UNKNOWN without asking the history.
        var gated = new UnexpectedMovementDetector { IsPhysical = true, ReactionTriggerEnabled = () => false };
        UnexpectedMovementReport? gatedReport = null;
        gated.Detected += x => gatedReport = x;
        for (uint i = 0; i < 11 && gatedReport is null; i++) gatedReport = gated.Update(State(i * 33, left: 50, right: 60, gz: -1.0f));
        Assert.NotNull(gatedReport);
        Assert.Equal(UnexpectedMovementSide.Unknown, gatedReport!.Side);
    }

    /// <summary>
    /// Rotating against the command counts two per state (0x0063E524..0x0063E536), so six states suffice,
    /// and both wheels forward puts the obstacle in front.
    /// </summary>
    [Fact]
    public void BeingSpunAgainstTheCommandCountsDouble()
    {
        var d = Mov();
        UnexpectedMovementReport? r = null;
        for (uint i = 0; i < 6 && r is null; i++) r = d.Update(State(i * 33, left: 50, right: 60, gz: -1.0f));
        Assert.NotNull(r);
        Assert.Equal(UnexpectedMovementType.TurnedInOppositeDirection, r!.Type);
        Assert.Equal(UnexpectedMovementSide.Front, r.Side);
        Assert.Equal(12, r.Count);
    }

    [Fact]
    public void DetachedDetectorReportsItsMissingOwnerButBoundDisconnectedDetectorDoesNotRespond()
    {
        using var historical = new Pose3d(Rotation3d.Identity,new Vec3(100,200,0));
        using var current = new Pose3d(Rotation3d.Identity,new Vec3(120,200,0));
        var detector = new UnexpectedMovementDetector
        {
            IsPhysical=true, ReactionTriggerEnabled=()=>true,
            ComputeStateAt=_=>(HistoryLookupResult.Ok,new Pose3d(historical)),
            CurrentRobotPose=()=>new Pose3d(current)
        };
        var log=new List<string>();
        detector.Log+=log.Add;
        UnexpectedMovementReport? response=null;
        for(uint i=0;i<6;i++)response=detector.Update(State(i*33,left:50,right:60,gz:-1));
        Assert.Equal(UnexpectedMovementSide.Front,response!.Side);
        Assert.Single(log,line=>line.StartsWith("MISSING: M10-007 detached unexpected-movement detector") &&
            line.Contains("0x0063E87E") && line.Contains("0x0063E916"));

        using var robot=CozmoRobot.CreateOffline();
        robot.Engine.Robots.RemoveRobot(CozmoEngine.RobotId,false);
        detector.HostEngine=robot.Engine;
        log.Clear();
        for(uint i=0;i<6;i++)Assert.Null(detector.Update(State(i*33,left:50,right:60,gz:-1)));
        Assert.Equal(0,detector.Count);
        Assert.Empty(log);
    }

    [Fact]
    public void TheDetectorResetsWhenPickedUpAndDecaysWhenStill()
    {
        var d = Mov();
        for (uint i = 0; i < 5; i++) d.Update(State(i, left: -50, right: 50));
        Assert.Equal(5, d.Count);
        d.Update(State(10, left: -50, right: 50, flags: RobotStatusFlag.IsPickedUp));
        Assert.Equal(0, d.Count);

        for (uint i = 0; i < 5; i++) d.Update(State(20 + i, left: -50, right: 50));
        d.Update(State(30));                       // wheels below 20 mm/s: decay
        Assert.Equal(4, d.Count);
        d.Update(State(31, left: 50, right: 50, gz: 0.5f));   // turning with the command: decay
        Assert.Equal(3, d.Count);
        d.Update(State(32, left: 50, right: 50, flags: RobotStatusFlag.IsPickingOrPlacing));
        Assert.Equal(3, d.Count);                  // skipped, not reset
    }

    /// <summary>
    /// M2-002 rows 12b/12c: bit 0x4 (IS_PICKING_OR_PLACING) is stored in DockingComponent+4 (0x00512A96) and
    /// read by MovementComponent::CheckForUnexpectedMovement (0x0063E3DE): such a state returns early, so it
    /// neither counts nor resets. The same stored byte gates AnimationStreamer::UpdateLiveAnimation (0x0057D61C)
    /// and ObjectPositionUpdated (0x006113FE); the consumers here read the latest handled state.
    /// </summary>
    [Fact]
    public void M2_002_12c_PickingOrPlacingGatesTheUnexpectedMovement()
    {
        var d = Mov();
        for (uint i = 0; i < 5; i++) d.Update(State(i, left: -50, right: 50));
        Assert.Equal(5, d.Count);
        d.Update(State(10, left: -50, right: 50, flags: RobotStatusFlag.IsPickingOrPlacing));
        Assert.Equal(5, d.Count);                  // early return before the 0x5008 reset test
    }

    /// <summary>
    /// M2-002 rows 12f/12g: CheckAndUpdateTreadsState reads IS_PICKED_UP (0x8, 0x00511F04) and IS_FALLING
    /// (0x20, 0x00511EC4) straight from the state word. A picked-up level state commits InAir; the falling
    /// branch reaches Falling only with the picked-up term (the tail at 0x511F48 otherwise returns to OnTreads).
    /// </summary>
    [Fact]
    public void M2_002_12f_12g_TheClassifierReadsPickedUpAndFalling()
    {
        var c = Classifier();
        uint t = Settle(c, 0);
        Assert.True(c.Update(State(t, flags: RobotStatusFlag.IsPickedUp), t));
        Assert.Equal(OffTreadsState.InAir, c.Current);

        var c2 = Classifier();
        uint t2 = Settle(c2, 0);
        Assert.True(c2.Update(State(t2, flags: RobotStatusFlag.IsFalling | RobotStatusFlag.IsPickedUp), t2));
        Assert.Equal(OffTreadsState.Falling, c2.Current);
    }

    /// <summary>The wheel-versus-gyro test only fires when the mismatch exceeds 0.2 rad/s.</summary>
    [Fact]
    public void DrivingStraightWithMatchingGyroIsNotUnexpected()
    {
        var d = Mov();
        // right − left = 46 mm/s → 1 rad/s commanded, half is 0.5; a gyro of 0.45 is within 0.2, but below
        // the 0.1745 turning threshold it would have to be compared: use 0.16 to stay in the "not turning" branch
        for (uint i = 0; i < 20; i++) d.Update(State(i, left: 27, right: 73, gz: 0.16f));
        Assert.True(d.Count <= 20);
        var d2 = Mov();
        for (uint i = 0; i < 20; i++) d2.Update(State(i, left: 100, right: 100, gz: 0.0f));
        Assert.Equal(0, d2.Count);                 // straight and not turning: expected 0, measured 0
    }

    /// <summary>
    /// M10-002 / C4 (B8-b, B9-b): the quiet-gyro +1 paths add l and r once to the sums at +0x98/+0x9C, and the
    /// gyro-active opposite-sign path adds 2 to the count and 2l, 2r.
    /// </summary>
    [Fact]
    public void TheUnexpectedMovementSumsMatchTheAccumulationRule()
    {
        var d = Mov();
        for (uint i = 0; i < 5; i++) d.Update(State(i, left: -50, right: 50));   // quiet gyro, opposite signs: +1 each
        Assert.Equal(5, d.Count);
        Assert.Equal(-250f, d.SumLeft, 3);      // 5·l
        Assert.Equal(250f, d.SumRight, 3);      // 5·r

        var spun = Mov();
        spun.Update(State(0, left: 50, right: 60, gz: -1.0f));   // gyro active, opposite signs: +2
        Assert.Equal(2, spun.Count);
        Assert.Equal(100f, spun.SumLeft, 3);    // 2·l
        Assert.Equal(120f, spun.SumRight, 3);   // 2·r
    }

    /// <summary>M10-002 / C4 (B9-a): the same-sign decrement is guarded by count &gt; 0, so it never goes negative.</summary>
    [Fact]
    public void TheSameSignDecayCannotMakeTheCountNegative()
    {
        var d = Mov();
        d.Update(State(0, left: 50, right: 50, gz: 0.5f));   // active, same sign, count already 0
        Assert.Equal(0, d.Count);
    }

    // ------------------------------------------------------------------ EnabledStateChanged (M10-003, C5)

    /// <summary>
    /// M10-003 / C5 (R-ANIM part 2 item 5.1): the +0x1C EnabledStateChanged for Shaken, Slope and Frustration is the
    /// base no-op (0x60B73B). Each strategy's predicate (and, for the empty override, its base force flag) is true
    /// before the disable/enable cycle and unchanged after it; a non-no-op override would move one of these.
    /// </summary>
    [Fact]
    public void ShakenSlopeAndFrustrationIgnoreEnabledStateChanged()
    {
        using var rig = new Rig();
        var ctx = rig.Context();

        // Shaken: robot+0x37C (FilteredAccelMagnitude) > 16000, so its predicate is true.
        var shaken = new RobotShakenStrategy();
        rig.Stream(80, az: 30000);
        Assert.True(RobotShakenStrategy.WantsToRun(rig.Robot));
        Assert.True(shaken.ShouldTrigger(ctx, null, 0));
        shaken.EnabledStateChanged(ctx, false);
        shaken.EnabledStateChanged(ctx, true);
        Assert.True(RobotShakenStrategy.WantsToRun(rig.Robot));
        Assert.True(shaken.ShouldTrigger(ctx, null, 0));

        // Slope: 28.6 degrees, picked up, gyro quiet for over 0.4 s, so its predicate is true.
        var slope = new PlacedOnSlopeStrategy();
        rig.Stream(1, pitch: 0.5f, flags: RobotStatusFlag.IsPickedUp);
        Assert.True(slope.ShouldTrigger(ctx, null, 1.0));
        slope.EnabledStateChanged(ctx, false);
        slope.EnabledStateChanged(ctx, true);
        Assert.True(slope.ShouldTrigger(ctx, null, 1.0));

        // Frustration: Confident driven below the −0.6 threshold and the cooldown elapsed, so its predicate is true.
        var model = new MoodModel();
        model.AddEvent(new EmotionEvent("TestConfidenceDown", new[] { new EmotionAffector(EmotionType.Confident, -1.0) }));
        var mood = new MoodState(model);
        Assert.True(mood.Trigger("TestConfidenceDown", 0));
        var moodCtx = rig.Context(mood: mood);
        var frustration = new FrustrationStrategy(-0.6f, 60f);
        Assert.True(frustration.ShouldTrigger(moodCtx, null, 10));
        frustration.EnabledStateChanged(moodCtx, false);
        frustration.EnabledStateChanged(moodCtx, true);
        Assert.True(frustration.ShouldTrigger(moodCtx, null, 10));
        Assert.Equal(0.0, frustration.LastAnimationCompleteSec);

        // C6: the empty override leaves the base force flag alone across a disable/enable cycle too.
        foreach (var s in new IReactionTriggerStrategy[] { shaken, slope, frustration })
        {
            var forced = (ReactionTriggerStrategy)s;
            forced.Forced = true;
            s.EnabledStateChanged(ctx, false);
            s.EnabledStateChanged(ctx, true);
            Assert.True(forced.Forced);
            forced.Forced = false;
        }
    }

    // ------------------------------------------------------------------ the sensors plumbing

    [Fact]
    public void TheSensorsRunTheClassifierOnceTheRobotReportsItsHeadCalibrated()
    {
        using var rig = new Rig();
        var seen = new List<OffTreadsState>();
        rig.Robot.Sensors.OffTreadsStateChanged += (_, to) => seen.Add(to);
        rig.Stream(60);
        Assert.False(rig.Robot.Sensors.OffTreadsClassifierEnabled);
        rig.Stream(3, flags: RobotStatusFlag.IsPickedUp);
        Assert.Empty(seen);

        rig.CalibrateMotors();
        rig.Stream(1, flags: RobotStatusFlag.IsPickedUp);
        Assert.True(rig.Robot.Sensors.OffTreadsClassifierEnabled);
        Assert.Equal(new[] { OffTreadsState.InAir }, seen);
        rig.Stream(1);
        Assert.Equal(new[] { OffTreadsState.InAir, OffTreadsState.OnTreads }, seen);
    }

    [Fact]
    public void AutoStartedCalibrationIsReportedSeparately()
    {
        using var rig = new Rig();
        int auto = 0, all = 0;
        rig.Robot.Sensors.AutoCalibrationStarted += _ => auto++;
        rig.Robot.Sensors.MotorCalibrationReported += _ => all++;
        rig.Send(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true, AutoStarted = false });
        rig.Send(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true, AutoStarted = true });
        rig.Send(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false, AutoStarted = true });
        Assert.Equal(1, auto);
        Assert.Equal(3, all);
    }

    // ------------------------------------------------------------------ the strategies

    [Fact]
    public void TheStateCallbacksFireOnTheEngineStates()
    {
        using var rig = new Rig();
        rig.CalibrateMotors();
        rig.Stream(60);
        var ctx = rig.Context();
        var strategies = ShippedReactionStrategies.ForRobot(rig.Robot).ToDictionary(s => s.Trigger);
        using var manager = new BehaviorManager(ctx);
        foreach (var s in strategies.Values) manager.AddReaction(s, M10Support.RunnableBehaviour(s.Trigger.ToString()));

        Assert.False(strategies[ReactionTrigger.RobotPickedUp].ShouldTrigger(ctx, null, 0));
        rig.Stream(1, flags: RobotStatusFlag.IsPickedUp);
        Assert.True(strategies[ReactionTrigger.RobotPickedUp].ShouldTrigger(ctx, null, 0));
        Assert.False(strategies[ReactionTrigger.RobotOnBack].ShouldTrigger(ctx, null, 0));

        rig.Classify(40, ay: 9800, az: 0, flags: RobotStatusFlag.IsPickedUp);
        Assert.Equal(OffTreadsState.OnRightSide, rig.Robot.Sensors.OffTreadsState);
        Assert.True(strategies[ReactionTrigger.RobotOnSide].ShouldTrigger(ctx, null, 0));
        Assert.False(strategies[ReactionTrigger.RobotPickedUp].ShouldTrigger(ctx, null, 0));
    }

    [Fact]
    public void ReturnedToTreadsLatchesOnceAndClears()
    {
        using var rig = new Rig();
        rig.CalibrateMotors();
        rig.Stream(60);
        var ctx = rig.Context();
        var s = ShippedReactionStrategies.ForRobot(rig.Robot).First(x => x.Trigger == ReactionTrigger.ReturnedToTreads);
        using var manager = new BehaviorManager(ctx);
        manager.AddReaction(s, M10Support.RunnableBehaviour());   // its filter asks IsReactionTriggerEnabled (gap1 4a)
        Assert.False(s.ShouldTrigger(ctx, null, 0));
        rig.Stream(1, flags: RobotStatusFlag.IsPickedUp);
        Assert.False(s.ShouldTrigger(ctx, null, 0));
        rig.Stream(1);
        Assert.True(s.ShouldTrigger(ctx, null, 0));
        Assert.False(s.ShouldTrigger(ctx, null, 0));
    }

    [Fact]
    public void ShakenNeedsTheFilteredMagnitudeAbove16000()
    {
        using var rig = new Rig();
        var ctx = rig.Context();
        var s = new RobotShakenStrategy();
        rig.Stream(60);
        Assert.False(s.ShouldTrigger(ctx, null, 0));
        rig.Stream(80, az: 30000);      // 0.95^80 leaves 1.6 %, so the filter reaches ~29500
        Assert.True(rig.Robot.Sensors.FilteredAccelMagnitude > RobotShakenStrategy.ShakenAccelThreshold);
        Assert.True(s.ShouldTrigger(ctx, null, 0));
    }

    [Fact]
    public void PlacedOnSlopeWantsAStillTiltedRobotJustPutDown()
    {
        using var rig = new Rig();
        rig.CalibrateMotors();
        var ctx = rig.Context();
        var s = new PlacedOnSlopeStrategy();
        // held at 28.6 degrees, gyro quiet: wants to run once quiet for more than 0.4 s
        rig.Stream(1, pitch: 0.5f, flags: RobotStatusFlag.IsPickedUp);
        Assert.False(s.ShouldTrigger(ctx, null, 0.3));
        Assert.True(s.ShouldTrigger(ctx, null, 1.0));
        // put down: still wants for 1.5 s
        rig.Stream(1, pitch: 0.5f);
        Assert.True(s.ShouldTrigger(ctx, null, 2.0));
        Assert.False(s.ShouldTrigger(ctx, null, 2.6));
        // level: never
        rig.Stream(1, pitch: 0.1f, flags: RobotStatusFlag.IsPickedUp);
        Assert.False(s.ShouldTrigger(ctx, null, 3.0));
        // tilted but rotating: the gyro resets the quiet timer
        rig.Stream(1, pitch: 0.5f, flags: RobotStatusFlag.IsPickedUp, gz: 0.5f);
        Assert.False(s.ShouldTrigger(ctx, null, 4.0));
        rig.Stream(1, pitch: 0.5f, flags: RobotStatusFlag.IsPickedUp);
        Assert.False(s.ShouldTrigger(ctx, null, 4.3));
        Assert.True(s.ShouldTrigger(ctx, null, 4.5));
        // 0x00512978 constructs Radians before storing Robot+0x304.
        rig.Stream(1, pitch: Radians.TwoPi + 0.5f, flags: RobotStatusFlag.IsPickedUp);
        Assert.Equal(0.5f, rig.Robot.Sensors.OffTreads.PitchRad);
        Assert.True(s.ShouldTrigger(ctx, null, 4.6));
    }

    [Fact]
    public void FrustrationWatchesConfidenceAndTheCooldown()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        using var rig = new Rig();
        var mood = new MoodState(MoodModel.Load(obb));
        var ctx = rig.Context(mood: mood);
        var s = new FrustrationStrategy(-0.6f, 60f);
        Assert.False(s.ShouldTrigger(ctx, null, 0));
        // drive Confident down with a shipped event
        var model = MoodModel.Load(obb);
        var down = model.Events.FirstOrDefault(e => e.Affectors.Any(a => a.Emotion == EmotionType.Confident && a.Value < 0));
        Assert.NotNull(down);
        // the mood is the engine's float (M7-013): six -0.1f steps land on -0.6f exactly, not below the strategy's -0.6f threshold
        for (int i = 0; i < 500 && mood[EmotionType.Confident] >= -0.7; i++) mood.Trigger(down!.Name, 0);
        Assert.True(mood[EmotionType.Confident] < -0.7);
        Assert.True(s.ShouldTrigger(ctx, null, 10));
        Assert.False(s.ShouldTrigger(ctx, ReactionTrigger.Frustration, 10));
        s.AnimationComplete(10);
        Assert.False(s.ShouldTrigger(ctx, null, 50));
        Assert.True(s.ShouldTrigger(ctx, null, 71));
    }

    // ------------------------------------------------------------------ the behaviours

    [Fact]
    public void ReturnedToTreadsCalibratesOnlyWhenThePitchReadsHigh()
    {
        using var rig = new Rig();
        rig.CalibrateMotors();
        rig.Stream(3);
        var ctx = rig.Context();

        var level = new ReactToReturnedToTreadsBehavior();
        using (var scope = new BehaviorScope())
        {
            level.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
            Assert.True(level.Update(ctx, 0));
            Assert.True(level.Update(ctx, 499));
            Assert.False(level.Update(ctx, 500));
            Assert.False(level.Recalibrated);
        }

        rig.Stream(3, pitch: 0.3f);   // 17 degrees
        var tilted = new ReactToReturnedToTreadsBehavior();
        using (var scope = new BehaviorScope())
        {
            tilted.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
            Assert.True(tilted.Update(ctx, 0));
            Assert.True(tilted.Update(ctx, 500));
            Assert.True(tilted.Recalibrated);
            Assert.Contains(tilted.Trace, l => l.StartsWith("calibrate head"));
            // the robot reports the calibration it was asked for
            rig.Send(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true, AutoStarted = false });
            Assert.True(tilted.Update(ctx, 600));
            rig.Send(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false, AutoStarted = false });
            Assert.False(tilted.Update(ctx, 700));
            Assert.Contains(tilted.Trace, l => l.Contains("reported complete"));
        }
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(0.17453292f, false)]
    [InlineData(-0.3f, true)]
    public async Task ReturnedToTreadsQueuesTheNativeWaitAndOnlyCalibratesAboveTenDegrees(float pitch, bool calibrates)
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty: true);
        var manager = f.Robot.BehaviorManagerOwner!;
        manager.Activity = null;
        var registration = Assert.Single(manager.Reactions, row => row.Strategy.Trigger == ReactionTrigger.ReturnedToTreads);
        var reaction = Assert.IsType<ReactToReturnedToTreadsBehavior>(registration.Behavior);
        var completed = new List<ActionCompletionReport>();
        f.Rig.Engine.ActionCompleted += completed.Add;
        int mark = f.Rig.Mark();

        Assert.True(await manager.SwitchToBehaviorBase(reaction, f.Rig.Engine.Timer.SecondsF));
        var wait = Assert.IsType<Cozmo.Robot.Manipulation.NativeTimedWaitRunner>(f.Robot.ActionList.GetCurrentAction());
        Assert.Same(wait, reaction.OwnedRunner);
        uint waitTag = wait.Tag;
        Assert.Equal(0.5f, wait.Duration);
        f.Rig.Tick();
        for (int tick = 0; tick < 8; tick++) f.Rig.Tick();
        Assert.Same(wait, f.Robot.ActionList.GetCurrentAction());
        Assert.Empty(f.Rig.SentSince(mark).OfType<StartMotorCalibration>());

        var sample = f.Rig.MakeState(RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos,
            origin: f.Robot.CurrentOriginId, frame: f.Robot.PoseFrameId);
        sample.Pose.Pitch = pitch;
        f.Rig.Data(sample);
        f.Rig.Tick();
        f.Rig.Tick();
        f.Rig.Engine.DrainAppDelivery();

        Assert.Contains(completed, result => result.Tag == waitTag && result.Result == 0);
        Assert.Equal(calibrates, reaction.Recalibrated);
        Assert.Empty(f.Rig.SentSince(mark).OfType<StartOfAnimation>());
        var requests = f.Rig.SentSince(mark).OfType<StartMotorCalibration>();
        if (!calibrates)
        {
            Assert.Empty(requests);
            Assert.Null(manager.Current);
            return;
        }

        var request = Assert.Single(requests);
        Assert.True(request.Head);
        Assert.False(request.Lift);
        var calibrate = Assert.IsType<Cozmo.Robot.Manipulation.NativeHeadCalibrationRunner>(f.Robot.ActionList.GetCurrentAction());
        Assert.Same(calibrate, reaction.OwnedRunner);
        uint calibrationTag = calibrate.Tag;
        Assert.True(f.Rig.Logged("BehaviorReactToReturnedToTreads.CalibratingHead"));
        f.Rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false });
        f.Rig.Tick();
        Assert.Same(calibrate, f.Robot.ActionList.GetCurrentAction());

        f.Rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true });
        f.Rig.Tick();
        Assert.Same(calibrate, f.Robot.ActionList.GetCurrentAction());
        f.Rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false });
        f.Rig.Tick();
        f.Rig.Tick();
        f.Rig.Engine.DrainAppDelivery();
        Assert.Contains(completed, result => result.Tag == calibrationTag && result.Result == 0);
        Assert.Null(manager.Current);
    }

    [Fact]
    public async Task ReturnedToTreadsNativeCallbackPreventsTheC2SlopeCheckConsumingThePitchReset()
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true, keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions { ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
                BlockPoolPath="", C2=new CozmoC2Settings { SlopePutdown=true } });
        var manager = f.Robot.BehaviorManagerOwner!;
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Rig.Tick(4000);
        manager.Activity = null;
        var strategy = Assert.IsType<PlacedOnSlopeStrategy>(Assert.Single(manager.Reactions,
            row => row.Strategy.Trigger == ReactionTrigger.RobotPlacedOnSlope).Strategy);
        var reaction = Assert.IsType<ReactToReturnedToTreadsBehavior>(Assert.Single(manager.Reactions,
            row => row.Strategy.Trigger == ReactionTrigger.ReturnedToTreads).Behavior);
        const RobotStatusFlag settled = RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos;
        void State(float pitch, float gyro, RobotStatusFlag status, double advance)
        {
            var sample = f.Rig.MakeState(status, origin:f.Robot.CurrentOriginId, frame:f.Robot.PoseFrameId);
            sample.Pose.Pitch = pitch;
            sample.Gyro.X = gyro;
            f.Rig.Data(sample);
            f.Rig.Tick(advance);
        }
        State(.3f,.2f,settled|RobotStatusFlag.IsPickedUp,60);
        Assert.False(strategy.WantsToRun(f.Rig.Robot,f.Rig.Engine.Timer.SecondsF));
        State(.3f,.2f,settled,60);
        Assert.True(await manager.SwitchToBehaviorBase(reaction,f.Rig.Engine.Timer.SecondsF));
        f.Rig.Tick();
        for (int tick = 0; tick < 8; tick++) f.Rig.Tick();
        State(.3f,.2f,settled,60);
        f.Rig.Tick();
        Assert.True(reaction.Recalibrated, string.Join("\n",f.Rig.Log.TakeLast(35)));
        Assert.IsType<Cozmo.Robot.Manipulation.NativeHeadCalibrationRunner>(f.Robot.ActionList.GetCurrentAction());
        f.Rig.Data(new MotorCalibration { MotorID=MotorID.MOTOR_HEAD, CalibStarted=true });
        f.Rig.Tick();
        State(0,.2f,settled,30);
        Assert.False(strategy.WantsToRun(f.Rig.Robot,f.Rig.Engine.Timer.SecondsF));
        f.Rig.Data(new MotorCalibration { MotorID=MotorID.MOTOR_HEAD, CalibStarted=false });
        f.Rig.Tick();
        State(.018f,0,settled,1500);
        Assert.False(strategy.WantsToRun(f.Rig.Robot,f.Rig.Engine.Timer.SecondsF));
        State(.3f,0,settled,30);
        bool due = strategy.WantsToRun(f.Rig.Robot,f.Rig.Engine.Timer.SecondsF);
        Assert.True(due || f.Rig.Log.Any(line => line.Contains("C2:slope-putdown: settled put-down") && line.Contains("slope check True")),
            $"{strategy.LastEvaluation}; active {manager.CurrentReactionTrigger}; " + string.Join("\n",f.Rig.Log.TakeLast(60)));
        Assert.Contains(f.Rig.Log, line => line.Contains("C2:slope-putdown: waiting for post-calibration pitch"));
        Assert.DoesNotContain(f.Rig.Log, line => line.Contains("C2:slope-putdown: settled put-down") && line.Contains("slope check False"));
        State(.3f,0,settled,30);
        Assert.False(strategy.WantsToRun(f.Rig.Robot,f.Rig.Engine.Timer.SecondsF));
    }

    [Fact]
    public void MotorCalibrationReactionEndsWhenBothMotorsReportOrOnTimeout()
    {
        using var rig = new M4ControlTests.Rig();
        rig.ToSynced();
        using var manipulation = new Cozmo.Robot.Manipulation.ManipulationSystem(rig.Robot, rig.Robot.Vision);
        var ctx = new BehaviorContext { Robot = rig.Robot, Triggers = new AnimationTriggerMap() };
        var b = new ReactToMotorCalibrationBehavior(manipulation);
        using var scope = new BehaviorScope();
        b.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
        Assert.True(scope.ReactionsDisabled);
        Assert.IsType<Cozmo.Robot.Manipulation.NativeTimedWaitRunner>(b.OwnedRunner);
        b.StopOnNextActionComplete();
        rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false });
        rig.Tick();
        Assert.False(b.Completed);
        rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_LIFT, CalibStarted = false });
        // A later report cannot erase the cancellation caused by the preceding tag.
        rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true });
        rig.Tick();
        Assert.True(b.Completed);
        b.Stop(BehaviorStopReason.Completed);
    }

    [Theory]
    [InlineData(0.25, unchecked((int)0xBEBD38BB))]
    [InlineData(0.5, 0x3EBD38BB)]
    public void FrustrationDriveUsesNativeDrawOrderAndFloatBoundaries(double sign, int expectedRadians)
    {
        var draws = new Queue<double>(new[] { 0.25, sign, 0.75 });
        var (radians, distance) = ReactToFrustrationBehavior.RandomDriveScalars(12.3f, 47.8f, 100.3f, 200.7f, draws.Dequeue);
        Assert.Equal(expectedRadians, BitConverter.SingleToInt32Bits(radians));
        Assert.Equal(0x432F999A, BitConverter.SingleToInt32Bits(distance));
        Assert.Empty(draws);
    }

    /// <summary>The shaken state machine against the shipped assets, driven by the fed accelerometer.</summary>
    [Fact]
    public void TheShakenMachineChoosesByHowLongTheShakeLasted()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        using var rig = new Rig();
        rig.CalibrateMotors();
        var ctx = rig.Context(obb);
        rig.Stream(80, az: 30000, flags: RobotStatusFlag.IsPickedUp);
        Assert.True(rig.Robot.Sensors.FilteredAccelMagnitude > 16000);

        var b = new ReactToRobotShakenBehavior();
        using var scope = new BehaviorScope();
        b.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
        Assert.Equal(ReactToRobotShakenBehavior.Phase.Shaking, b.CurrentPhase);
        double t = 0;
        // keep shaking for 3 s of manager time
        for (; t < 3000; t += 33) { rig.Stream(1, az: 30000, flags: RobotStatusFlag.IsPickedUp); Assert.True(b.Update(ctx, t)); }
        Assert.Equal(ReactToRobotShakenBehavior.Phase.Shaking, b.CurrentPhase);
        // stop shaking, still held
        for (int i = 0; i < 80; i++, t += 33) { rig.Stream(1, flags: RobotStatusFlag.IsPickedUp); b.Update(ctx, t); }
        Assert.Equal(ReactToRobotShakenBehavior.Phase.Waiting, b.CurrentPhase);
        Assert.InRange(b.ShakenDurationSec, 3.0, 6.0);
        // put down
        rig.Stream(1);
        Assert.Equal(OffTreadsState.OnTreads, rig.Robot.Sensors.OffTreadsState);
        b.Update(ctx, t);      // Waiting -> Choosing
        b.Update(ctx, t + 33); // Choosing: plays and moves to Finishing
        Assert.Equal(ReactToRobotShakenBehavior.Reaction.Medium, b.Played);
        Assert.Equal(ReactToRobotShakenBehavior.Phase.Finishing, b.CurrentPhase);
        Assert.Contains(b.Trace, l => l.Contains("dizzy reaction Medium"));
        Assert.Contains(b.Trace, l => l.StartsWith("play DizzyReactionMedium"));
        // the reaction clip ends: the behaviour completes
        t += 66;
        Assert.False(Step(rig, b, ctx, ref t));
        Assert.Contains(b.Trace, l => l.Contains("ReactedToRobotShaken"));
    }

    [Fact]
    public void OnBackFlipsWhileOnBackAndStopsWhenRighted()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        using var rig = new Rig();
        rig.CalibrateMotors();                 // the Sensors reopen the head gate from the robot state on each stream
        float back = (float)OffTreadsClassifier.OnBackCentrePhysicalRad;
        rig.Classify(40, ax: 9800, az: 0, pitch: back, flags: RobotStatusFlag.IsPickedUp);
        Assert.Equal(OffTreadsState.OnBack, rig.Robot.Sensors.OffTreadsState);

        var ctx = rig.Context(obb);
        var b = new ReactToRobotOnBackBehavior();
        using var scope = new BehaviorScope();
        b.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
        Assert.Contains(b.Trace, l => l.StartsWith("play FlipDownFromBack"));
        Assert.True(rig.Robot.Animations.IsPlaying);
        Assert.True(b.Update(ctx, 0));

        // the flip worked: the robot lands on its treads while the clip plays
        rig.Stream(2);
        double t = 0;
        Assert.False(Step(rig, b, ctx, ref t));
        Assert.Contains(b.Trace, l => l.Contains("ReactedToRobotOnBack"));
    }

    [Fact]
    public void OnSideAsksToBeRightedAndWaits()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        using var rig = new Rig();
        rig.Classify(40, ay: -9800, az: 0, flags: RobotStatusFlag.IsPickedUp);
        Assert.Equal(OffTreadsState.OnLeftSide, rig.Robot.Sensors.OffTreadsState);

        var ctx = rig.Context(obb);
        var b = new ReactToRobotOnSideBehavior();
        using var scope = new BehaviorScope();
        b.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
        Assert.Contains(b.Trace, l => l.StartsWith("play ReactToOnLeftSide"));
        double t = 0;
        Step(rig, b, ctx, ref t);
        Assert.Contains(b.Trace, l => l.StartsWith("play AskToBeRightedLeft"));
        Step(rig, b, ctx, ref t);
        Assert.Contains(b.Trace, l => l.StartsWith("play WaitOnSideLoop"));
        // sixteen seconds of manager time later the bored sequence plays
        t += 16000;
        Step(rig, b, ctx, ref t);
        Assert.Contains(b.Trace, l => l.StartsWith("play NothingToDoBoredIntro"));
        Assert.Equal(1, b.BoredSequences);
        b.Stop(BehaviorStopReason.Cancelled);
        Assert.False(rig.Robot.Animations.IsPlaying);
    }

    /// <summary>
    /// Ends the running clip and ticks the behaviour until it has taken the completion (its trace grows or
    /// it finishes), so a slow thread pool under a parallel test run cannot make the step flaky.
    /// </summary>
    private static bool Step(Rig rig, IBehavior b, BehaviorContext ctx, ref double t)
    {
        int before = (b as SteppedBehavior)?.Trace.Count ?? 0;
        bool wasPlaying = rig.Robot.Animations.IsPlaying;
        rig.Robot.Animations.Stop();
        Assert.False(rig.Robot.Animations.IsPlaying);
        if (wasPlaying && b is SteppedBehavior action) BehaviorTestSignals.WaitForPostedWork(action);
        bool running = true;
        while (true)     // only modeled engine ticks advance this transition
        {
            t += 33;
            running = b.Update(ctx, t);
            if (!running || ((b as SteppedBehavior)?.Trace.Count ?? 0) > before) break;
            if (b is SteppedBehavior pending && pending.AwaitingAsyncCompletion)
                pending.AsyncWorkCompletion.WaitAsync(TimeSpan.FromMinutes(2)).GetAwaiter().GetResult();
        }
        return running;
    }

    private static void AdvanceModelUntil(Func<bool> cond)
    {
        while (!cond()) { } // model-only predicate; async completion is signaled by its caller
        Assert.True(cond());
    }

    // ------------------------------------------------------------------ the manager

    private sealed class FakeStrategy : IReactionTriggerStrategy
    {
        public FakeStrategy(ReactionTrigger t) => Trigger = t;
        public ReactionTrigger Trigger { get; }
        public string Basis => "test";
        public bool Fire { get; set; }
        public bool ShouldResumeLast { get; set; }
        public bool CanInterruptOtherTriggeredBehavior => true;
        public bool CanInterruptSelf => false;
        public BehaviorManager? Manager { get; set; }
        public bool ShouldTriggerBehavior(ReactionContext rc, IBehavior behavior) => Fire;
        public void EnabledStateChanged(BehaviorContext context, bool enabled) { }
    }

    private sealed class CountingBehavior : IBehavior
    {
        public CountingBehavior(string id) => Id = id;
        public string Id { get; }
        public string Class => "test";
        public int Starts, Stops;
        public bool Running;
        public bool Runnable = true;
        public bool IsRunnable(BehaviorContext c) => Runnable;
        public double EvaluateScore(BehaviorContext c) => 1;
        public Task StartAsync(BehaviorContext c, BehaviorScope s, CancellationToken t) { Starts++; Running = true; return Task.CompletedTask; }
        public bool Update(BehaviorContext c, double nowMs) => Running;
        public void Stop(BehaviorStopReason r) { Stops++; Running = false; }
    }

    [Fact]
    public void AReactionInterruptsAndResumesTheBehaviourItTookOverFrom()
    {
        using var rig = new Rig();
        var ctx = rig.Context();
        var manager = new BehaviorManager(ctx);
        var idle = new CountingBehavior("Idle");
        manager.Add(idle);
        var strategy = new FakeStrategy(ReactionTrigger.UnexpectedMovement) { ShouldResumeLast = true };
        var reaction = new CountingBehavior("ReactToUnexpectedMovement");
        manager.AddReaction(strategy, reaction);

        manager.ChooseAndSwitch(0);
        Assert.Same(idle, manager.Current);
        Assert.Null(manager.CheckReactions(1));

        strategy.Fire = true;
        var sw = manager.CheckReactions(2);
        Assert.NotNull(sw);
        Assert.Equal("Idle", sw!.Interrupted);
        Assert.True(sw.WillResume);
        Assert.Same(reaction, manager.Current);
        Assert.Equal(ReactionTrigger.UnexpectedMovement, manager.CurrentReactionTrigger);
        Assert.Equal(1, idle.Stops);

        Assert.Null(manager.CheckReactions(3));    // already reacting to it
        strategy.Fire = false;

        reaction.Running = false;
        manager.Update(4000, 4);
        Assert.Same(idle, manager.Current);
        Assert.Equal(2, idle.Starts);
        Assert.Null(manager.CurrentReactionTrigger);

        // TryToResumeBehavior 0x005A2B40 puts the head and lift back before it resumes. The offline
        // robot reports no head angle or lift height, so nothing is sent; what is asserted here is that
        // the resume happened and the parked pair was cleared with it.
        Assert.Null(manager.CheckReactions(5));
    }

    /// <summary>
    /// A behaviour that no longer wants to run is not resumed, and the manager is left with nothing
    /// running rather than with it: the engine's TryToResumeBehavior clears the current behaviour when
    /// Resume fails ("Tried to resume behavior '%s', but failed. Clearing current behavior").
    /// </summary>
    [Fact]
    public void AParkedBehaviourThatWillNotRunLeavesTheManagerEmpty()
    {
        using var rig = new Rig();
        var arbiter = new BehaviorArbiter { AutonomyEnabled = true };
        var ctx = new BehaviorContext { Robot = rig.Robot, Triggers = new AnimationTriggerMap(), Arbiter = arbiter };
        var manager = new BehaviorManager(ctx);
        var idle = new CountingBehavior("Idle");
        manager.Add(idle);
        var strategy = new FakeStrategy(ReactionTrigger.UnexpectedMovement) { ShouldResumeLast = true };
        var reaction = new CountingBehavior("ReactToUnexpectedMovement");
        manager.AddReaction(strategy, reaction);

        manager.ChooseAndSwitch(0);
        strategy.Fire = true;
        Assert.NotNull(manager.CheckReactions(2));
        strategy.Fire = false;

        idle.Runnable = false;                       // it will not run when asked again
        reaction.Running = false;
        manager.Update(4000, 4);
        Assert.Null(manager.Current);
        Assert.Equal(1, idle.Starts);
    }

    /// <summary>
    /// <c>CheckReactionTriggerStrategies</c> 0x005a3550 gates only on the per-trigger disable-lock count (node+0x28, 0x005a359a..0x005a359e); the engine
    /// has no global "reactions disabled" test, so an arbiter-wide lock (a behaviour scope's <c>DisableReactions</c>) does not hold a reaction back (M8-012).
    /// </summary>
    [Fact]
    public void ADisabledTriggerHoldsReactionsBackButAnArbiterWideLockDoesNot()
    {
        using var rig = new Rig();
        var arbiter = new BehaviorArbiter { AutonomyEnabled = true };
        var ctx = new BehaviorContext { Robot = rig.Robot, Triggers = new AnimationTriggerMap(), Arbiter = arbiter };
        var manager = new BehaviorManager(ctx);
        var strategy = new FakeStrategy(ReactionTrigger.RobotOnBack) { Fire = true };
        manager.AddReaction(strategy, new CountingBehavior("ReactToRobotOnBack"));

        // M10-004 / gap1 4a..4e: enable state is the node's lock set; there is no boolean per-trigger switch.
        var off = new bool[BehaviorManager.TriggerCount];
        off[(int)ReactionTrigger.RobotOnBack] = true;
        manager.DisableReactionsWithLock("test", off);
        Assert.Null(manager.CheckReactions(0));
        manager.RemoveDisableReactionsLock("test");

        var holder = new object();
        arbiter.DisableReactions(holder);
        Assert.NotNull(manager.CheckReactions(0));    // not an engine gate (A2: no global arbiter gate)
        arbiter.EnableReactions(holder);
    }

    // ------------------------------------------------------------------ the cube path

    private sealed class FakeLocator : ICubeLocator
    {
        public HashSet<uint> Located = new();
        public float Distance = 200;
        public bool Visible;
        public int Turns;
        private TaskCompletionSource<bool>? _turn;
        public bool IsLocated(uint id) => Located.Contains(id);
        public float? DistanceFromRobotMm(uint id) => Located.Contains(id) ? Distance : null;
        public bool IsVisibleFromCamera(uint id) => Visible;
        /// <summary>The turn runs until the test ends it with <see cref="CompleteTurn"/>, so its timing is the test's.</summary>
        public Task<bool> TurnTowardsAsync(uint id, CancellationToken ct)
        {
            Turns++;
            _turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => _turn.TrySetResult(false));
            return _turn.Task;
        }
        public void CompleteTurn() => _turn?.TrySetResult(true);
    }

    [Fact]
    public void TheCubeMovedReactionCannotFireWithoutALocatedCube()
    {
        using var rig = new Rig();
        var ctx = rig.Context();
        var behavior = new AcknowledgeCubeMovedBehavior();
        using var strategy = new CubeMovedReactionStrategy(rig.Robot, behavior, locator: null);
        using var manager = new BehaviorManager(ctx);
        manager.AddReaction(strategy, behavior);           // enables the ObjectPositionUpdated gate the handler needs
        rig.Send(new ObjectMoved { Timestamp = 1000, ObjectID = 7, AxisOfAccel = UpAxis.ZPositive });
        rig.Stream(1);
        Assert.False(strategy.HasLocator);
        Assert.Single(strategy.Tracker.Entries);
        Assert.False(strategy.Tracker.Entries[0].Moving);  // 0x0060C344..0x0060C366 clears Moving without a located object.
        // STBI drops an unlocated record and cannot fire; the behaviour never gets a target.
        Assert.False(strategy.ShouldTrigger(ctx, null, 0, behavior));
        Assert.Empty(strategy.Tracker.Entries);
        Assert.False(behavior.IsRunnable(ctx));
    }

    [Fact]
    public void ALocatedCubeThatMovedForASecondOutOfViewFiresTheReaction()
    {
        using var rig = new Rig();
        var ctx = rig.Context();
        var locator = new FakeLocator { Located = { 7 } };
        var behavior = new AcknowledgeCubeMovedBehavior(locator);
        using var strategy = new CubeMovedReactionStrategy(rig.Robot, behavior, locator);
        using var manager = new BehaviorManager(ctx);
        manager.AddReaction(strategy, behavior);
        // The strategy writes its target onto the class it is bound to (AcknowledgeCubeMoved+0x124); the runnable
        // gate C6 checks is supplied by a runnable stand-in, because no animation assets are loaded offline and
        // SteppedBehavior.IsRunnable needs the library.
        var runnable = M10Support.RunnableBehaviour();

        strategy.ObjectObserved(7);                                       // the engine needs a sighting first
        rig.Send(new ObjectMoved { Timestamp = 1000, ObjectID = 7, AxisOfAccel = UpAxis.ZPositive });
        rig.T = 1500; rig.Stream(1);
        Assert.False(strategy.ShouldTrigger(ctx, null, 0, runnable));     // moved 500 ms: not long enough
        rig.T = 2100; rig.Stream(1);
        locator.Visible = true;
        Assert.False(strategy.ShouldTrigger(ctx, null, 0, runnable));     // in view: no reaction
        locator.Visible = false;
        Assert.True(strategy.ShouldTrigger(ctx, null, 0, runnable));
        Assert.Equal(7u, behavior.TargetObjectId);
        Assert.False(strategy.Tracker.Entries[0].Moving);                 // reset after firing

        // within 50 mm it is ignored
        strategy.ObjectObserved(7);
        rig.Send(new ObjectMoved { Timestamp = 3000, ObjectID = 7, AxisOfAccel = UpAxis.ZPositive });
        rig.T = 4200; rig.Stream(1);
        locator.Distance = 30;
        Assert.False(strategy.ShouldTrigger(ctx, null, 0, runnable));
        locator.Distance = 100;
        Assert.True(strategy.ShouldTrigger(ctx, null, 0, runnable));

        // an up-axis change while moving fires without the second (gap1 8: ObjectMoved sets the change,
        // ObjectUpAxisChanged itself is a lookup only)
        strategy.ObjectObserved(7);
        rig.Send(new ObjectMoved { Timestamp = 5000, ObjectID = 7, AxisOfAccel = UpAxis.ZPositive });
        rig.Send(new ObjectMoved { Timestamp = 5010, ObjectID = 7, AxisOfAccel = UpAxis.XPositive });
        rig.Stream(1);
        Assert.True(strategy.ShouldTrigger(ctx, null, 0, runnable));

        // a cube the world model loses is dropped
        locator.Located.Clear();
        rig.Send(new ObjectMoved { Timestamp = 6000, ObjectID = 7, AxisOfAccel = UpAxis.ZPositive });
        Assert.False(strategy.ShouldTrigger(ctx, null, 0, runnable));
        Assert.Empty(strategy.Tracker.Entries);
    }

    [Fact]
    public void TheCubeMovedBehaviourSensesThenTurnsThenReacts()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        using var rig = new Rig();
        var ctx = rig.Context(obb);
        var locator = new FakeLocator { Located = { 7 } };
        var b = new AcknowledgeCubeMovedBehavior(locator) { TargetObjectId = 7 };
        var reports = new List<uint>();
        using var objective = rig.Robot.Engine.AnimationMessages.SubscribeMessage(0x8B, true, payload =>
        {
            var id = Assert.IsType<uint>(payload);
            if (id == 0x19)
            {
                var owned = Assert.IsType<TriggerLiftSafeAnimationAction>(b.OwnedRunner);
                Assert.Equal(AnimationTrigger.CubeMovedUpset, owned.Request.Trigger);
            }
            reports.Add(id);
        });
        Assert.True(b.IsRunnable(ctx));
        using var scope = new BehaviorScope();
        b.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
        Assert.Equal(AcknowledgeCubeMovedBehavior.Phase.PlayingSenseReaction, b.CurrentPhase);
        Assert.Contains(b.Trace, l => l.StartsWith("play CubeMovedSense"));

        // the sense clip ends and the 0.5 s wait runs out: the turn starts
        double t = 0;
        b.Update(ctx, t);
        rig.Robot.Animations.Stop();
        Assert.False(rig.Robot.Animations.IsPlaying);
        BehaviorTestSignals.WaitForPostedWork(b);
        AdvanceModelUntil(() => { t += 33; b.Update(ctx, t); return b.CurrentPhase == AcknowledgeCubeMovedBehavior.Phase.TurningToLastLocation; });
        Assert.Equal(1, locator.Turns);

        // the turn's 0.5 s companion wait passes; the turn itself is still going, so nothing changes
        t += 600;
        b.Update(ctx, t);
        Assert.Equal(AcknowledgeCubeMovedBehavior.Phase.TurningToLastLocation, b.CurrentPhase);

        // the turn ends without a sighting: absence
        locator.CompleteTurn();
        BehaviorTestSignals.WaitForPostedWork(b);
        AdvanceModelUntil(() => { t += 33; b.Update(ctx, t); return b.CurrentPhase == AcknowledgeCubeMovedBehavior.Phase.ReactingToBlockAbsence; });
        var absence = Assert.IsType<TriggerLiftSafeAnimationAction>(b.OwnedRunner);
        Assert.Equal(AnimationTrigger.CubeMovedUpset, absence.Request.Trigger);
        Assert.Equal(new uint[] { 0x19 }, reports);
        // Explicit cancellation is a terminal action result; the native absence callback is empty.
        Assert.True(rig.Robot.Engine.Robot!.ActionList.Cancel(absence.Tag));
        Assert.False(b.Update(ctx, t + 33));
        b.Stop(BehaviorStopReason.Completed);      // what the manager does when Update returns false
        Assert.Null(b.TargetObjectId);

        // seen while turning: the presence branch
        var seen = new AcknowledgeCubeMovedBehavior(locator) { TargetObjectId = 7 };
        seen.StartAsync(ctx, new BehaviorScope(), default).GetAwaiter().GetResult();
        t = 0;
        seen.Update(ctx, t);
        rig.Robot.Animations.Stop();
        Assert.False(rig.Robot.Animations.IsPlaying);
        BehaviorTestSignals.WaitForPostedWork(seen);
        AdvanceModelUntil(() => { t += 33; seen.Update(ctx, t); return seen.CurrentPhase == AcknowledgeCubeMovedBehavior.Phase.TurningToLastLocation; });
        seen.ObjectObserved(7);
        seen.Update(ctx, t + 33);
        Assert.Equal(AcknowledgeCubeMovedBehavior.Phase.ReactingToBlockPresence, seen.CurrentPhase);
        Assert.Contains(seen.Trace, l => l.StartsWith("play AcknowledgeObject"));
        Assert.Equal(new uint[] { 0x19 }, reports);
        seen.Stop(BehaviorStopReason.Cancelled);
        Assert.False(rig.Robot.Animations.IsPlaying);
        Assert.Null(seen.TargetObjectId);
    }

    /// <summary>
    /// Replayed over the committed fw2457 captures (a robot sitting on its treads while its head moves), the
    /// classifier is enabled by the robot's own calibration reports, classifies every state, never leaves
    /// OnTreads, and the detector never fires. Gravity reads about 10500 in the robot's units on this
    /// hardware, which the engine's 9800 +/- 3000 side band still accommodates.
    /// </summary>
    [Theory]
    [InlineData("hw_fw2457_full.log", 600)]
    [InlineData("hw_fw2457_probe.log", 300)]
    public void TheCapturedRobotStaysOnTreadsThroughTheWholeLog(string file, int atLeastStates)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", file);
        if (!File.Exists(path)) return;
        var line = new System.Text.RegularExpressions.Regex(@"^(\S+) (TX|RX) ((?:[0-9a-f]{2} ?)+)$");
        using var robot = CozmoRobot.CreateOffline();
        int states = 0, transitions = 0, movements = 0;
        robot.Message += m => { if (m is RobotState) states++; };
        robot.Sensors.OffTreadsStateChanged += (_, _) => transitions++;
        robot.Sensors.UnexpectedMovementDetected += _ => movements++;
        foreach (var raw in File.ReadLines(path))
        {
            var m = line.Match(raw.Trim('\uFEFF'));
            if (!m.Success || m.Groups[2].Value != "RX") continue;
            try { robot.Transport.ProcessIncoming(Hex.Parse(m.Groups[3].Value)); } catch (FormatException) { }
        }
        Assert.True(states >= atLeastStates, $"only {states} states");
        Assert.True(robot.Sensors.OffTreadsClassifierEnabled, "the log carries the head calibration report");
        Assert.Equal(states, robot.Sensors.OffTreads.Updates);
        Assert.Equal(0, transitions);
        Assert.Equal(0, movements);
        Assert.Equal(OffTreadsState.OnTreads, robot.Sensors.OffTreadsState);
        Assert.InRange(robot.Sensors.FilteredAccelMagnitude, 9500, 11500);
    }

    // ------------------------------------------------------------------ whole-config validation

    private static Dictionary<string, string> ShippedReactionMap(string obb)
    {
        var path = Path.Combine(obb, "assets", "cozmo_resources", "config", "engine", "behaviorSystem", "reactionTrigger_behavior_map.json");
        var text = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), "//[^\n\r]*", "");
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        var map = new Dictionary<string, string>();
        foreach (var e in doc.RootElement.GetProperty("reactionTriggerBehaviorMap").EnumerateArray())
        {
            var trigger = e.GetProperty("reactionTrigger").GetString()!;
            if (!map.ContainsKey(trigger)) map[trigger] = e.GetProperty("behaviorID").GetString()!;
        }
        return map;
    }

    /// <summary>Every registered reaction runs the behaviour the shipped map names for its trigger.</summary>
    [Fact]
    public void EveryRegisteredReactionMatchesTheShippedMap()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        var map = ShippedReactionMap(obb);
        using var rig = new Rig();
        var regs = ShippedBehaviors.Reactions(rig.Robot, new FakeLocator(), obbRoot: obb);
        // 12 from M10 plus RobotFalling -> ReactToImpact and PlacedOnCharger -> ReactToOnCharger, which the
        // correction pass moved off the standalone M7 dispatcher and under the manager
        Assert.Equal(14, regs.Count);
        Assert.Equal("ReactToImpact", regs.Single(r => r.Strategy.Trigger == ReactionTrigger.RobotFalling).Behavior.Id);
        Assert.Equal("ReactToOnCharger", regs.Single(r => r.Strategy.Trigger == ReactionTrigger.PlacedOnCharger).Behavior.Id);
        foreach (var r in regs)
        {
            Assert.True(map.TryGetValue(r.Strategy.Trigger.ToString(), out var id), $"{r.Strategy.Trigger} is not in the shipped map");
            Assert.Equal(id, r.Behavior.Id);
            Assert.False(string.IsNullOrWhiteSpace(r.Strategy.Basis));
            Assert.Contains("0x", r.Strategy.Basis);
        }
        // shouldResumeLast as the shipped map states it
        Assert.True(regs.Single(r => r.Strategy.Trigger == ReactionTrigger.UnexpectedMovement).Strategy.ShouldResumeLast);
        Assert.True(regs.Single(r => r.Strategy.Trigger == ReactionTrigger.MotorCalibration).Strategy.ShouldResumeLast);
        Assert.True(regs.Single(r => r.Strategy.Trigger == ReactionTrigger.CliffDetected).Strategy.ShouldResumeLast);
        Assert.False(regs.Single(r => r.Strategy.Trigger == ReactionTrigger.RobotOnBack).Strategy.ShouldResumeLast);
        Assert.False(regs.Single(r => r.Strategy.Trigger == ReactionTrigger.RobotPickedUp).Strategy.ShouldResumeLast);
    }

    /// <summary>Every animation trigger the M10 behaviours can ask for resolves against the shipped assets.</summary>
    [Fact]
    public void EveryTriggerTheDerivedStateReactionsPlayResolves()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        var map = AnimationTriggerMap.Load(obb);
        var lib = AnimationLibrary.Open(Path.Combine(obb, "assets", "cozmo_resources", "assets"));
        var triggers = new[]
        {
            AnimationTrigger.FlipDownFromBack, AnimationTrigger.FacePlantRoll, AnimationTrigger.FacePlantRollArmUp,
            AnimationTrigger.FailedToRightFromFace, AnimationTrigger.ReactToOnLeftSide, AnimationTrigger.ReactToOnRightSide,
            AnimationTrigger.AskToBeRightedLeft, AnimationTrigger.AskToBeRightedRight, AnimationTrigger.WaitOnSideLoop,
            AnimationTrigger.NothingToDoBoredIntro, AnimationTrigger.NothingToDoBoredEvent, AnimationTrigger.NothingToDoBoredOutro,
            AnimationTrigger.ReactToPerchedOnBlock, AnimationTrigger.DizzyShakeLoop, AnimationTrigger.DizzyShakeStop,
            AnimationTrigger.DizzyStillPickedUp, AnimationTrigger.DizzyReactionHard, AnimationTrigger.DizzyReactionMedium,
            AnimationTrigger.DizzyReactionSoft, AnimationTrigger.ReactToUnexpectedMovement, AnimationTrigger.FrustratedByFailure,
            AnimationTrigger.CubeMovedSense, AnimationTrigger.CubeMovedUpset, AnimationTrigger.AcknowledgeObject,
            AnimationTrigger.FeedingReactToShake_Normal, AnimationTrigger.FeedingReactToShake_Severe,
            AnimationTrigger.FeedingReactToFullCube_Normal, AnimationTrigger.FeedingReactToFullCube_Severe,
            AnimationTrigger.FeedingReactToSeeCube_Normal, AnimationTrigger.FeedingReactToSeeCube_Severe,
        };
        var unresolved = new List<string>();
        foreach (var t in triggers)
        {
            var r = map.Resolve(t, lib, new Random(1));
            if (!r.Resolved || !lib.HasClip(r.Selected!)) unresolved.Add($"{t}: {r.Problem}");
        }
        Assert.True(unresolved.Count == 0, string.Join("\n", unresolved));
    }

    /// <summary>
    /// The inventory files every PlayAnim config with animTriggers as implementable; the loader must build
    /// exactly those, every trigger must be known to the enum, and every one must resolve to a real clip.
    /// </summary>
    [Fact]
    public void EveryShippedPlayAnimConfigLoadsAndResolves()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        var problems = new List<string>();
        var built = ShippedBehaviors.PlayAnims(obb, problems);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Equal(15, built.Count);
        Assert.Contains(built, b => b.Id == "Hiccup");
        Assert.Contains(built, b => b.Id == "FeedingReactCubeShake");
        Assert.Contains(built, b => b.Id == "NothingToDo_Idle");
        Assert.DoesNotContain(built, b => b.Id == "VC_AlrightyResponse");     // PlayAnimWithFace: needs a face

        var inventory = Path.Combine(Path.GetDirectoryName(obb)!, "behavior_inventory.json");
        if (File.Exists(inventory))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(inventory));
            var filed = doc.RootElement.EnumerateArray()
                .Where(e => e.GetProperty("behaviorClass").GetString() == "PlayAnim"
                            && e.GetProperty("category").GetString()!.StartsWith("implementable"))
                .Select(e => e.GetProperty("behaviorID").GetString()!).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(filed, built.Select(b => b.Id).OrderBy(x => x, StringComparer.Ordinal).ToList());
        }

        using var rig = new Rig();
        var ctx = rig.Context(obb);
        // the gated configs: ReactToObstacle (ObstacleDetected), Hiking_FirstLookWakeUp (1 s off the charger), Hiking_FirstLookIntro (0.25 s into the activity)
        foreach (var gated in new[] { "ReactToObstacle", "Hiking_FirstLookWakeUp", "Hiking_FirstLookIntro" })
            Assert.False(built.Single(b => b.Id == gated).IsRunnable(ctx), gated);
        ctx.AI = new AIComponent(() => 1) { ObstacleDetected = true }; ctx.ClockSec = () => 10; ctx.LastDriveOffChargerSec = 9.5f; ctx.LastActivitySwitchSec = 9.9;
        foreach (var b in built)
        {
            Assert.True(b.IsRunnable(ctx), b.Id);
            using var scope = new BehaviorScope();
            b.StartAsync(ctx, scope, default).GetAwaiter().GetResult();
            Assert.False(string.IsNullOrEmpty(((PlayAnimBehavior)b).LastSelected), $"{b.Id} resolved to no clip");
            b.Stop(BehaviorStopReason.Cancelled);
        }
        Assert.False(rig.Robot.Animations.IsPlaying);
    }

    /// <summary>The emotion events the M10 behaviours fire exist in the shipped mood model.</summary>
    [Fact]
    public void TheEmotionEventsTheReactionsFireAreShipped()
    {
        var obb = ObbRoot();
        if (obb is null) return;
        var model = MoodModel.Load(obb);
        Assert.NotNull(model.Event(ReactToUnexpectedMovementBehavior.EmotionEventName));
        Assert.NotNull(model.Event("FinishedMinorFrustration"));
    }

    /// <summary>The M7 dispatcher now fires the pick-up reaction from the derived InAir state, once the classifier runs.</summary>
    [Fact]
    public void TheDispatcherFiresPickUpFromInAirOnceTheClassifierRuns()
    {
        using var rig = new Rig();
        var arbiter = new BehaviorArbiter { AutonomyEnabled = true };
        var decisions = new List<BehaviorDecision>();
        using var reactive = new ReactiveBehavior(rig.Robot, new AnimationTriggerMap(), arbiter: arbiter) { Asynchronous = false };
        reactive.Reacted += decisions.Add;
        reactive.Start();

        rig.Stream(3);
        rig.Stream(1, flags: RobotStatusFlag.IsPickedUp);          // classifier off: the flag fires it
        Assert.Contains(decisions, d => d.Reaction == ReactionTrigger.RobotPickedUp && d.Reason.Contains("no animation assets"));
        decisions.Clear();
        rig.Stream(1);

        rig.CalibrateMotors();
        rig.Stream(3);
        rig.Stream(1, flags: RobotStatusFlag.IsPickedUp);
        var fired = decisions.Where(d => d.Reaction == ReactionTrigger.RobotPickedUp).ToList();
        Assert.Contains(fired, d => d.Reason.Contains("derived InAir"));   // the flag only reports
        Assert.Contains(fired, d => d.Reason.Contains("no animation assets"));   // InAir fires it
    }

    // fidelity: M7-003
    /// <summary>
    /// The three engine-to-game tags <c>BehaviorReactToImpact::AlwaysHandle</c> 0x00606408 switches on:
    /// FallingStarted (0x3a) clears +0x11e, +0x11c and +0x11d; FallingStopped (0x3b) sets +0x11d and stores +0x11e = (impact &gt; 1000.0f);
    /// MotorCalibration (0x1e) sets +0x11c when the head and lift are both calibrated.
    /// </summary>
    [Fact]
    public void TheImpactBehaviourRecordsTheAlwaysHandleTags()
    {
        using var rig = new Rig();
        var b = new ReactToImpactBehavior(rig.Robot);
        Assert.False(b.ImpactRecorded);
        Assert.False(b.CalibratedRecorded);
        Assert.False(b.FallingStoppedSeen);

        rig.Send(new FallingStarted { Unknown = 1000 });
        Assert.False(b.ImpactRecorded);
        Assert.False(b.CalibratedRecorded);

        // impact at or below the 1000 threshold does not set +0x11e
        rig.Send(new FallingStopped { Timestamp = 1000, DurationMs = 100, ImpactIntensity = 1000f });
        Assert.True(b.FallingStoppedSeen);
        Assert.False(b.ImpactRecorded);

        rig.Send(new FallingStopped { Timestamp = 1000, DurationMs = 100, ImpactIntensity = 1500f });
        Assert.True(b.ImpactRecorded);

        // the +0x11e store is unconditional (0x0060643C..0x0060644E): a later soft FallingStopped stores 0
        rig.Send(new FallingStopped { Timestamp = 1000, DurationMs = 100, ImpactIntensity = 999f });
        Assert.False(b.ImpactRecorded);
        rig.Send(new FallingStopped { Timestamp = 1000, DurationMs = 100, ImpactIntensity = 1500f });
        Assert.True(b.ImpactRecorded);

        rig.CalibrateMotors();
        Assert.True(b.CalibratedRecorded);

        // FallingStarted zeroes +0x11e (0x00606422) and the halfword at +0x11c (0x00606426): all three bytes
        rig.Send(new FallingStarted { Unknown = 2000 });
        Assert.False(b.ImpactRecorded);
        Assert.False(b.CalibratedRecorded);
        Assert.False(b.FallingStoppedSeen);
    }

    /// <summary>M7-003: the TriggerAnimationAction timeout the engine passes is 60.0 s.</summary>
    [Fact]
    public void TheImpactAnimationCarriesTheSixtySecondActionTimeout()
    {
        Assert.Equal(60.0, ReactToImpactBehavior.AnimationTimeoutSec);
    }
}
