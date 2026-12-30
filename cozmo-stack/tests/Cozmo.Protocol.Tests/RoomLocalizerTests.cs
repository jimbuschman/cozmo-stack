using Cozmo.Room;
using Cozmo.Room.Map;
using Xunit;

namespace Cozmo.Protocol.Tests;

public class RoomLocalizerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double s) => T0.AddSeconds(s);
    private static RobotTick Tick(double s, uint origin, Pose2 p, bool onTreads = true, bool onCharger = false, bool moving = false) =>
        new(At(s), origin, p, onTreads, onCharger, moving);

    // Engine origin 1 with the charger at (200, 0) facing +X; seated robot is 30 mm in front, facing back toward -X... per Docked.
    private static readonly Pose2 ChargerInOrigin1 = new(200, 0, 0);
    private static Pose2 SeatedInOrigin1 => ChargerInOrigin1.Compose(RoomLocalizer.Docked);

    [Fact]
    public void Both_robots_use_the_shared_map_when_one_is_named()
    {
        var dir = Directory.CreateTempSubdirectory("shared-map").FullName;
        try
        {
            Assert.Equal(0x45A132ADu, RoomFile.MapSerial(dir, 0x45A132AD)); // none named: his own
            Directory.CreateDirectory(Path.Combine(dir, "room"));
            var file = Path.Combine(dir, "room", "shared-map.txt");
            File.WriteAllText(file, "0240E889\n");
            Assert.Equal(0x0240E889u, RoomFile.MapSerial(dir, 0x45A132AD));
            Assert.Equal(0x0240E889u, RoomFile.MapSerial(dir, 0x0240E889));
            File.WriteAllText(file, "the big one");
            Assert.Throws<InvalidDataException>(() => RoomFile.MapSerial(dir, 0x45A132AD));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Pose2_compose_and_inverse_round_trip()
    {
        var a = new Pose2(100, -40, 0.7);
        var b = new Pose2(-20, 55, -2.1);
        var r = a.Compose(b).Compose(b.Inverse());
        Assert.Equal(a.X, r.X, 6); Assert.Equal(a.Y, r.Y, 6); Assert.Equal(a.Theta, r.Theta, 6);
        var id = a.Compose(a.Inverse());
        Assert.Equal(0, id.X, 6); Assert.Equal(0, id.Y, 6); Assert.Equal(0, id.Theta, 6);
    }

    [Fact]
    public void Starts_lost_with_no_room()
    {
        var room = new RoomLocalizer();
        room.Tick(Tick(0, 1, Pose2.Identity));
        var s = room.Snapshot();
        Assert.False(s.HasRoom);
        Assert.Equal(RoomLocalization.Lost, s.State);
        Assert.Null(s.RoomPose);
    }

    [Fact]
    public void Sitting_on_the_charger_creates_the_room_and_localizes()
    {
        var room = new RoomLocalizer();
        RoomFile? saved = null;
        room.RoomChanged += f => saved = f;
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State); // must settle first
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        var s = room.Snapshot();
        Assert.True(s.HasRoom);
        Assert.NotNull(saved);
        Assert.Equal(RoomLocalization.Localized, s.State);
        Assert.Equal(30, s.RoomPose!.Value.X, 3);
        Assert.Equal(0, s.RoomPose!.Value.Y, 3);
        Assert.Equal(Math.PI, Math.Abs(s.RoomPose!.Value.Theta), 3);
    }

    [Fact]
    public void Driving_grows_uncertainty_until_uncertain_then_lost()
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1;
        double t = 2;
        // Drive off and wander: a lot of turning and driving.
        var states = new List<RoomLocalization>();
        for (int i = 0; i < 400; i++)
        {
            p = p.Compose(new Pose2(10, 0, 0.15));
            room.Tick(Tick(t += 0.05, 1, p, moving: true));
            states.Add(room.Snapshot().State);
        }
        Assert.Contains(RoomLocalization.Uncertain, states);
        Assert.Equal(RoomLocalization.Lost, states[^1]);
        Assert.NotNull(room.Snapshot().RoomPose); // estimate stays visible even when lost
    }

    [Fact]
    public void Pickup_and_new_origin_keeps_where_he_was_picked_up_as_a_wide_best_guess()
    {
        // docs/docking-design.md rule 7: his room pose is never discarded, only widened and corrected.
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(100, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(4, 1, p, onTreads: false));
        room.Tick(Tick(6, 2, Pose2.Identity)); // engine delocalizes on put-down (carried: longer than a tip)
        var s = room.Snapshot();
        Assert.Equal(RoomLocalization.Lost, s.State);
        Assert.NotNull(s.Hint);
        Assert.Equal(-70, s.Hint!.Value.X, 1); // 30 mm seat, then 100 mm forward facing -X
        Assert.True(room.Current is { } c && c.SigmaPos >= RoomLocalizer.CarriedPosMm && c.SigmaYaw >= Math.PI, "a wide best guess");
        Assert.Equal(-70, room.Current!.Value.Pose.X, 1);
        Assert.NotNull(room.ToEngine(new Pose2(-170, 0, 0))); // he can drive on it
        Assert.Contains(s.RecentEvidence, e => e.Kind == "put-down");
    }

    [Fact]
    public void Delocalizing_on_the_treads_carries_the_room_pose_over()
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(100, 0, 0));
        room.Tick(Tick(3, 1, p));
        var before = room.Snapshot().RoomPose!.Value;
        room.Tick(Tick(4, 7, new Pose2(0, 0, 0))); // e.g. frame-ID mismatch: new origin, never lifted
        var s = room.Snapshot();
        Assert.Equal(RoomLocalization.Uncertain, s.State);
        Assert.Equal(before.X, s.RoomPose!.Value.X, 3);
        Assert.Equal(before.Y, s.RoomPose!.Value.Y, 3);
    }

    [Fact]
    public void Rejoin_needs_two_agreeing_charger_sightings_from_different_spots()
    {
        var room = Seated(out _);
        Lose(room, origin: 2);
        // In origin 2 the charger sits at (-300, 100) rotated 90 degrees.
        var charger2 = new Pose2(-300, 100, Math.PI / 2);
        var r1 = new Pose2(0, 0, 0);
        room.ChargerSeen(new(At(10), 2, charger2, r1, Still: true));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State); // one sighting is a hint
        room.ChargerSeen(new(At(10.2), 2, charger2, r1, Still: true));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State); // same spot again does not count
        var r2 = new Pose2(60, 0, 0.3);
        room.Tick(Tick(11, 2, r2));
        // A real second measurement differs a little (an exact repeat is the engine's stored pose echoed).
        var charger2b = new Pose2(-302, 101, Math.PI / 2 + 0.004);
        room.ChargerSeen(new(At(11), 2, charger2b, r2, Still: true));
        var s = room.Snapshot();
        Assert.NotEqual(RoomLocalization.Lost, s.State);
        // Robot room pose = inverse(charger in origin) composed with robot in origin.
        var expect = charger2.Inverse().Compose(r2);
        Assert.Equal(expect.X, s.RoomPose!.Value.X, 3.0);
        Assert.Equal(expect.Y, s.RoomPose!.Value.Y, 3.0);
        Assert.Contains(s.RecentEvidence, e => e.Kind == "charger-rejoin" && e.Accepted);
    }

    [Fact]
    public void Disagreeing_sightings_do_not_rejoin()
    {
        var room = Seated(out _);
        Lose(room, origin: 2);
        var r1 = new Pose2(0, 0, 0);
        room.ChargerSeen(new(At(10), 2, new Pose2(-300, 100, 0), r1, Still: true));
        var r2 = new Pose2(80, 0, 0);
        room.Tick(Tick(11, 2, r2));
        room.ChargerSeen(new(At(11), 2, new Pose2(-300, 260, 0), r2, Still: true)); // 160 mm apart
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
        Assert.Contains(room.Snapshot().RecentEvidence, e => e.Kind == "charger-rejoin" && !e.Accepted);
    }

    [Fact]
    public void Moving_or_far_sightings_are_ignored()
    {
        var room = Seated(out _);
        Lose(room, origin: 2);
        room.ChargerSeen(new(At(10), 2, new Pose2(-300, 100, 0), Pose2.Identity, Still: false));
        room.ChargerSeen(new(At(10), 2, new Pose2(-900, 100, 0), Pose2.Identity, Still: true));
        Assert.Equal(2, room.Snapshot().IgnoredChargerSightings);
    }

    [Fact]
    public void A_localized_estimate_rejects_a_stray_charger_sighting()
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(150, 0, 0));
        room.Tick(Tick(3, 1, p));
        Assert.Equal(RoomLocalization.Localized, room.Snapshot().State);
        var before = room.Snapshot().RoomPose!.Value;
        room.ChargerSeen(new(At(4), 1, new Pose2(600, 300, 0), p, Still: true)); // 500 mm away from where it should be
        var s = room.Snapshot();
        Assert.Equal(before, s.RoomPose!.Value);
        Assert.Contains(s.RecentEvidence, e => e.Kind == "charger-disagrees" && !e.Accepted);
    }

    [Fact]
    public void The_engine_echoing_its_stored_charger_pose_is_not_a_second_sighting()
    {
        // Hardware 2026-12-14: the engine re-reported a known charger at the identical stored pose after he turned;
        // the two "sightings" agreed within 0 mm and put him 18 cm off.
        var room = Seated(out _);
        Lose(room, origin: 2);
        var charger2 = new Pose2(-300, 100, Math.PI / 2);
        room.ChargerSeen(new(At(10), 2, charger2, Pose2.Identity, Still: true));
        var r2 = new Pose2(0, 0, 2.6);
        room.Tick(Tick(11, 2, r2));
        room.ChargerSeen(new(At(11), 2, charger2, r2, Still: true));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
        Assert.True(room.Snapshot().IgnoredChargerSightings >= 1);
    }

    [Fact]
    public void A_good_sighting_tightens_a_drifted_estimate()
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1;
        double t = 2;
        for (int i = 0; i < 20; i++) { p = p.Compose(new Pose2(5, 0, 0)); room.Tick(Tick(t += 0.05, 1, p, moving: true)); }
        double before = room.Snapshot().SigmaPosMm!.Value;
        room.ChargerSeen(new(At(t + 1), 1, ChargerInOrigin1, p, Still: true));
        Assert.True(room.Snapshot().SigmaPosMm!.Value < before);
    }

    [Fact]
    public void Restored_room_starts_lost_and_seating_localizes()
    {
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, Pose2.Identity));
        Assert.True(room.Snapshot().HasRoom);
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
        room.Tick(Tick(1, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(2.5, 1, SeatedInOrigin1, onCharger: true));
        Assert.Equal(RoomLocalization.Localized, room.Snapshot().State);
    }

    [Fact]
    public void Resume_after_a_bridge_restart_is_an_uncertain_guess_at_the_saved_pose()
    {
        // Robot session 2026-12-15: each bridge restart left him lost on the floor, out of sight of the charger.
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        var engine = new Pose2(5, -3, 0.2);
        Assert.False(room.Resume(new Pose2(-400, 250, 1.0), 20, 0.05, T0, At(0))); // no engine pose yet
        room.Tick(Tick(0, 1, engine));
        Assert.True(room.Resume(new Pose2(-400, 250, 1.0), 20, 0.05, T0.AddMinutes(-3), At(0)));
        var snap = room.Snapshot();
        Assert.Equal(RoomLocalization.Uncertain, snap.State);
        Assert.Equal(-400, snap.RoomPose!.Value.X, 3); Assert.Equal(250, snap.RoomPose!.Value.Y, 3);
        Assert.Equal(1.0, snap.RoomPose!.Value.Theta, 3);
        // Driving moves him in the room from there.
        room.Tick(Tick(1, 1, engine.Compose(new Pose2(100, 0, 0))));
        var cur = room.Current!.Value.Pose;
        Assert.Equal(-400 + 100 * Math.Cos(1.0), cur.X, 1); Assert.Equal(250 + 100 * Math.Sin(1.0), cur.Y, 1);
        // Only once: a link already exists.
        Assert.False(room.Resume(new Pose2(0, 0, 0), 0, 0, T0, At(2)));
        // Seating still localizes him exactly.
        room.Tick(Tick(3, 2, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(4.5, 2, SeatedInOrigin1, onCharger: true));
        Assert.Equal(RoomLocalization.Localized, room.Snapshot().State);
    }

    [Fact]
    public void Looking_around_after_leaving_the_charger_does_not_make_him_lost()
    {
        // Robot session 2026-12-15 run 23: seated, drove off, looked around and relocalized: "lost" from turning alone.
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        var off = SeatedInOrigin1.Compose(new Pose2(-150, 0, 0)); // drove off backwards... any 15 cm
        double t = 2;
        room.Tick(Tick(t, 1, off));
        // Three full look-arounds (one of them a relocalize's two turns): 4 full circles in 30-degree steps.
        for (int k = 1; k <= 4 * 12; k++) room.Tick(Tick(t += 0.5, 1, off.Compose(new Pose2(0, 0, k * Math.PI / 6))));
        Assert.NotEqual(RoomLocalization.Lost, room.Snapshot().State);
        Assert.True(room.Snapshot().SigmaYawDeg < 25, $"{room.Snapshot().SigmaYawDeg} deg");
    }

    [Fact]
    public void Far_from_the_charger_he_stays_placed_while_recognition_keeps_working_and_is_lost_after_a_blind_drive()
    {
        // Robot session 2026-12-16 run 28 (replay): views far out carry the uncertainty they were saved with, so his
        // global sigma passed 250 mm while every frame matched, and he was called lost. Lost now means tracking failed.
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        double t = 2; var pose = SeatedInOrigin1;
        // Drive 4 m in 10 cm hops; after each hop a fix against a view as uncertain as he is (it adds nothing globally).
        for (int k = 1; k <= 40; k++)
        {
            pose = pose.Compose(new Pose2(-100, 0, 0));
            room.Tick(Tick(t += 1, 1, pose));
            var snap = room.Snapshot();
            if (snap.RoomPose is { } p && snap.SigmaPosMm is { } sp)
                room.VisualFix(At(t), 1, pose, p, sp, (snap.SigmaYawDeg ?? 10) * Math.PI / 180, "keyframe-pose", "test view");
        }
        Assert.True(room.Snapshot().SigmaPosMm > RoomLocalizer.UncertainPosMm, $"sigma {room.Snapshot().SigmaPosMm} mm");
        Assert.Equal(RoomLocalization.Uncertain, room.Snapshot().State);
        // Then a long drive with nothing recognised: dead reckoning alone, and he is lost.
        for (int k = 1; k <= 20; k++) room.Tick(Tick(t += 1, 1, pose = pose.Compose(new Pose2(-100, 0, 0.05))));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
    }

    [Fact]
    public void Lost_by_drift_keeps_his_best_guess()
    {
        // Robot trials 2026-12-16/17: "lost" by dead-reckoning growth still has an estimate (one night 17 mm from the truth);
        // go-home threw it away. The estimate stays (docs/docking-design.md rule 7).
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        var pose = SeatedInOrigin1; double t = 2;
        for (int k = 0; k < 400 && room.Snapshot().State != RoomLocalization.Lost; k++)
        {
            pose = pose.Compose(new Pose2(k % 20 < 10 ? -50 : 0, 0, k % 20 < 10 ? 0 : Math.PI / 4));
            room.Tick(Tick(t += 0.2, 1, pose));
        }
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
        Assert.NotNull(room.Current);
    }

    [Fact]
    public void A_charger_fix_reports_how_far_he_drove_and_turned_since_the_last_one()
    {
        // Robot trials 2026-12-16: to set the dead-reckoning error rates from data, each charger fix reports the
        // motion since the previous charger fix (here the seat).
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        var seatedRoom = room.Snapshot().RoomPose!.Value;
        var chargerInEngine = seatedRoom.Compose(SeatedInOrigin1.Inverse()).Inverse();
        var pose = SeatedInOrigin1.Compose(new Pose2(-200, 0, 0));
        room.Tick(Tick(3, 1, pose));
        pose = pose.Compose(new Pose2(0, 0, Math.PI / 2));
        room.Tick(Tick(4, 1, pose));
        pose = pose.Compose(new Pose2(0, 0, -Math.PI / 2));
        room.Tick(Tick(5, 1, pose));
        room.ChargerSeen(new ChargerSighting(At(5), 1, chargerInEngine, pose, true));
        var fix = Assert.Single(room.Snapshot().RecentEvidence, e => e.Kind == "charger-fix" && e.Accepted);
        Assert.Contains("since last charger fix: drove 200 mm, turned 180 deg", fix.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wheels_slipping_at_a_stall_loosen_his_certainty_so_the_next_charger_sighting_corrects_him(bool slipReported)
    {
        // Robot trial 2026-12-17: treads slipped at the ramp lip and odometry walked him ~100 mm he never moved while he
        // stayed 15 mm sure; three correct charger sightings were rejected as "disagreeing" and he seated 103 mm off.
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        var seatedRoom = room.Snapshot().RoomPose!.Value;
        var chargerInEngine = seatedRoom.Compose(SeatedInOrigin1.Inverse()).Inverse();
        var truePose = SeatedInOrigin1.Compose(new Pose2(-150, 0, 0));
        room.Tick(Tick(3, 1, truePose));
        // A stall: the wheels turn 150 mm, the body stays put, odometry believes he moved.
        var believed = truePose.Compose(new Pose2(-150, 0, 0));
        room.Tick(Tick(4, 1, believed));
        if (slipReported) room.Slipped(At(4), 150);
        // He sees the charger from where he really is; in the engine frame that puts it 150 mm from where it was.
        var seen = believed.Compose(truePose.Inverse().Compose(chargerInEngine));
        room.ChargerSeen(new ChargerSighting(At(5), 1, seen, believed, true));
        var ev = room.Snapshot().RecentEvidence;
        if (slipReported)
        {
            Assert.Contains(ev, e => e.Kind == "slipped");
            Assert.Contains(ev, e => e.Kind == "charger-fix" && e.Accepted);
            var now = room.Snapshot().RoomPose!.Value;
            var truth = seatedRoom.Compose(SeatedInOrigin1.Inverse()).Compose(truePose);
            Assert.True(now.DistanceTo(truth) < 30, $"corrected to {now}, truth {truth}");
        }
        else Assert.Contains(ev, e => e.Kind == "charger-disagrees");
    }

    [Theory]
    // Seed 291 (2026-12-19): a rewound 194 mm bump took him from 64 to 258 mm ("lost"); the next charger fix moved him 0.4 mm.
    [InlineData(true, 19.4)]
    // Backing up the ramp with the reaction held off, the error was most of the slip (173 mm of slip, 193 mm off when seated).
    [InlineData(false, 194.0)]
    public void A_slip_the_engine_rewound_costs_little_and_one_it_did_not_costs_the_slip(bool rewound, double added)
    {
        var room = Seated(out _);
        room.Tick(Tick(3, 1, SeatedInOrigin1.Compose(new Pose2(-200, 0, 0))));
        double before = room.Current!.Value.SigmaPos;
        room.Slipped(At(4), 194, rewound);
        Assert.Equal(before + added, room.Current!.Value.SigmaPos, 1);
        var slip = room.Snapshot().RecentEvidence.Last(e => e.Kind == "slipped");
        Assert.Contains(rewound ? "put his pose back" : "not rewound", slip.Detail);
        // The line says how much of "now" came from driving since the last report, not just the slip.
        Assert.Contains("mm driven", slip.Detail);
    }

    [Fact]
    public void Mapped_span_is_the_diagonal_of_known_cells()
    {
        var g = new OccupancyGrid();
        Assert.Null(Cozmo.Bridge.CozmoBridge.MappedSpanMm(g.Snapshot(T0)));
        for (int k = 0; k < 10; k++) { g.Observe(0, 0, Evidence.SeenFree, T0); g.Observe(2990, 3990, Evidence.SeenFree, T0); }
        Assert.InRange(Cozmo.Bridge.CozmoBridge.MappedSpanMm(g.Snapshot(T0))!.Value, 4980, 5060);
    }

    [Theory]
    [InlineData(RoomLocalization.Lost, false, true)]
    [InlineData(RoomLocalization.Lost, true, false)]
    [InlineData(RoomLocalization.Uncertain, false, false)]
    [InlineData(RoomLocalization.Localized, true, false)]
    public void Driving_on_his_best_guess_does_not_stop_each_leg_for_being_lost(RoomLocalization state, bool onBestGuess, bool stops)
    {
        // Robot trials 2026-12-18: go-home on his best guess replanned seven times and drove 0 mm, because each leg
        // stopped for "lost", which on a best guess he always is.
        Assert.Equal(stops, Cozmo.Bridge.CozmoBridge.StopLegWhenLost(state, onBestGuess));
    }

    [Fact]
    public void Seeing_the_charger_while_unsure_corrects_him_and_his_map()
    {
        // Robot session 2026-12-16 run 30: 424 mm unsure and a metre off, he saw the charger 40 times and every sighting
        // was ignored ("needs a second, independent view"), so going home drove him away from the charger he could see.
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        var seatedRoom = room.Snapshot().RoomPose!.Value;
        var chargerInEngine = seatedRoom.Compose(SeatedInOrigin1.Inverse()).Inverse(); // charger at room (0,0,0)
        double t = 2; var pose = SeatedInOrigin1;
        // Out 1.5 m and most of the way back (a loop), recognising views as unsure as he is all the way.
        for (int k = 1; k <= 30; k++)
        {
            pose = pose.Compose(new Pose2(k <= 15 ? -100 : 100, 0, 0));
            room.Tick(Tick(t += 1, 1, pose));
            var snap = room.Snapshot();
            if (snap.RoomPose is { } p && snap.SigmaPosMm is { } sp)
                room.VisualFix(At(t), 1, pose, p, sp, (snap.SigmaYawDeg ?? 10) * Math.PI / 180, "keyframe-pose", "test view");
        }
        var before = room.Snapshot();
        Assert.True(before.SigmaPosMm > 150, $"sigma {before.SigmaPosMm} mm");
        Assert.NotEqual(RoomLocalization.Lost, before.State);
        // Close to home again, he sees the charger 100 mm from where his odometry thinks it is (his drift).
        var seenCharger = chargerInEngine.Compose(new Pose2(0, 100, 0));
        room.ChargerSeen(new ChargerSighting(At(t), 1, seenCharger, pose, true));
        var after = room.Snapshot();
        Assert.True(after.SigmaPosMm < before.SigmaPosMm / 2, $"sigma {before.SigmaPosMm} -> {after.SigmaPosMm} mm");
        var fromCharger = seenCharger.Inverse().Compose(pose); // where the sighting puts him in the room (charger at 0,0,0)
        double was = before.RoomPose!.Value.DistanceTo(fromCharger), now = after.RoomPose!.Value.DistanceTo(fromCharger);
        Assert.True(now < was - 30, $"toward the charger's answer: {was:F0} -> {now:F0} mm");
        Assert.Contains(after.RecentEvidence, e => e.Kind == "charger-fix" && e.Accepted);
    }

    [Fact]
    public void Resume_is_refused_while_he_is_off_his_treads()
    {
        var room = new RoomLocalizer();
        room.Restore(new RoomFile(RoomFile.CurrentVersion, 0xABCD, T0, Pose2.Identity));
        room.Tick(Tick(0, 1, Pose2.Identity, onTreads: false));
        Assert.False(room.Resume(new Pose2(-400, 250, 1.0), 20, 0.05, T0, At(0)));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
    }

    [Fact]
    public void Room_file_round_trips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "room-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = RoomFile.PathFor(dir, 0x1234);
            var f = new RoomFile(RoomFile.CurrentVersion, 0x1234, T0, new Pose2(1, 2, 0.5));
            f.Save(path);
            Assert.Equal(f, RoomFile.Load(path, 0x1234));
            Assert.Throws<InvalidDataException>(() => RoomFile.Load(path, 0x9999));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_tip_in_place_keeps_his_room_pose()
    {
        // Session 20261219-093151: tipped forward on the ramp, 0.33 s off the treads, new engine origin on landing.
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(-60, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(3.2, 1, p, onTreads: false));
        room.Tick(Tick(3.53, 2, new Pose2(1, 0, 0)));
        var s = room.Snapshot();
        Assert.NotEqual(RoomLocalization.Lost, s.State);
        Assert.Contains(s.RecentEvidence, e => e.Kind == "tipped");
        Assert.True(room.Current is { } c && c.SigmaPos < RoomLocalizer.UncertainPosMm);
        Assert.Equal(new Pose2(30, 0, Math.PI).Compose(new Pose2(-60, 0, 0)).X, s.RoomPose!.Value.X, 2.0);
    }

    [Fact]
    public void A_short_time_in_the_air_across_two_new_origins_keeps_his_room_pose()
    {
        // Session 20261219-225129 (seed 281): a tread off a rug edge, 0.2 s in the air. The engine made origin 2 as he left
        // the treads and origin 3 as he landed; he was treated as carried and every later trip was lost.
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(-300, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(3.1, 2, new Pose2(0, 0, 0), onTreads: false));
        room.Tick(Tick(3.3, 3, new Pose2(2, 0, 0)));
        var s = room.Snapshot();
        Assert.NotEqual(RoomLocalization.Lost, s.State);
        Assert.Contains(s.RecentEvidence, e => e.Kind == "tipped");
        Assert.True(room.Current is { } c && c.SigmaPos < RoomLocalizer.UncertainPosMm);
        Assert.Equal(new Pose2(30, 0, Math.PI).Compose(new Pose2(-300, 0, 0)).X, s.RoomPose!.Value.X, 3.0);
    }

    [Fact]
    public void A_short_time_in_the_air_landing_in_the_new_origin_keeps_his_room_pose()
    {
        // The same, when the engine's one new origin (made in the air) is still current when he lands.
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(-300, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(3.1, 2, new Pose2(0, 0, 0), onTreads: false));
        room.Tick(Tick(3.3, 2, new Pose2(0, 0, 0)));
        Assert.NotEqual(RoomLocalization.Lost, room.Snapshot().State);
        Assert.Contains(room.Snapshot().RecentEvidence, e => e.Kind == "tipped");
    }

    [Fact]
    public void Carried_twice_he_still_has_his_best_guess()
    {
        // docs/docking-design.md rule 7: no pick-up discards his room pose, not even one while he is already unsure.
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(-300, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(3.1, 2, new Pose2(0, 0, 0), onTreads: false));
        room.Tick(Tick(6, 3, new Pose2(0, 0, 0)));
        room.Tick(Tick(7, 3, new Pose2(0, 0, 0), onTreads: false));
        room.Tick(Tick(10, 4, new Pose2(0, 0, 0)));
        Assert.True(room.Current is { } c && double.IsFinite(c.SigmaPos) && c.SigmaPos >= 2 * RoomLocalizer.CarriedPosMm);
        Assert.Equal(new Pose2(30, 0, Math.PI).Compose(new Pose2(-300, 0, 0)).X, room.Current!.Value.Pose.X, 3.0);
    }

    [Fact]
    public void Carried_for_seconds_across_new_origins_is_still_lost()
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(-300, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(3.1, 2, new Pose2(0, 0, 0), onTreads: false));
        room.Tick(Tick(6, 3, new Pose2(0, 0, 0)));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
    }

    private static RoomLocalizer Seated(out RoomFile? saved)
    {
        var room = new RoomLocalizer();
        RoomFile? s = null;
        room.RoomChanged += f => s = f;
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        saved = s;
        return room;
    }

    private static void Lose(RoomLocalizer room, uint origin)
    {
        var p = SeatedInOrigin1.Compose(new Pose2(100, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(4, 1, p, onTreads: false));
        room.Tick(Tick(6, origin, Pose2.Identity)); // carried: off the treads longer than a tip
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
    }

    // Robot session 2026-12-23 11:21: the wifi dropped for 10 s and the engine began again at (0, 0) in "origin 1".
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void A_reconnect_keeps_his_place_though_the_engine_starts_counting_again(uint originAfter)
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(250, 520, 2.0));
        for (int i = 1; i <= 20; i++) room.Tick(Tick(2 + i * 0.1, 1, SeatedInOrigin1.Compose(new Pose2(12.5 * i, 26 * i, 0.1 * i)), moving: true));
        var before = room.Snapshot();
        Assert.Equal(0, before.RoomPose!.Value.DistanceTo(ChargerInOrigin1.Inverse().Compose(p)), 3);

        room.Tick(Tick(14, originAfter, Pose2.Identity) with { Epoch = 1 });
        var after = room.Snapshot();
        Assert.Equal(0, after.RoomPose!.Value.DistanceTo(before.RoomPose.Value), 3);
        Assert.Equal(0, after.RoomPose!.Value.HeadingTo(before.RoomPose.Value), 6);
        Assert.True(after.SigmaPosMm > before.SigmaPosMm);

        // Driving on from there is measured in the new frame.
        room.Tick(Tick(14.1, originAfter, new Pose2(20, 0, 0)) with { Epoch = 1 });
        Assert.Equal(20, room.Snapshot().RoomPose!.Value.DistanceTo(before.RoomPose.Value), 3);
    }

    [Theory]
    [InlineData(true)]   // a path runs on in the robot: he may be anywhere along it, facing any way
    [InlineData(false)]  // standing still: he is where he was
    public void A_dropout_while_driving_leaves_him_unsure(bool driving)
    {
        var room = Seated(out _);
        for (int i = 1; i <= 10; i++) room.Tick(Tick(2 + i * 0.1, 1, SeatedInOrigin1.Compose(new Pose2(20 * i, 0, 0)), moving: driving));
        room.Tick(Tick(13, 1, Pose2.Identity) with { Epoch = 1 });
        Assert.Equal(driving ? RoomLocalization.Lost : RoomLocalization.Uncertain, room.Snapshot().State);
        Assert.NotNull(room.Snapshot().RoomPose);
    }

    // 2026-12-16..23: his gyro reports about 351 deg for a full circle.
    [Fact]
    public void Turns_the_gyro_under_reads_are_put_back()
    {
        var room = new RoomLocalizer { TurnScale = 1.025 };
        room.Tick(Tick(0, 1, SeatedInOrigin1, onCharger: true));
        room.Tick(Tick(1.5, 1, SeatedInOrigin1, onCharger: true));
        double reported = 2 * Math.PI / 1.025;
        for (int i = 1; i <= 100; i++) room.Tick(Tick(2 + i * 0.05, 1, SeatedInOrigin1.Compose(new Pose2(0, 0, reported * i / 100)), moving: true));
        var p = room.Snapshot().RoomPose!.Value;
        Assert.Equal(0, p.HeadingTo(RoomLocalizer.Docked), 6);
        Assert.Equal(0, p.DistanceTo(RoomLocalizer.Docked), 3);
    }
}
