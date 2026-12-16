using Cozmo.Room;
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
    public void Pickup_and_new_origin_makes_him_lost_with_a_hint()
    {
        var room = Seated(out _);
        var p = SeatedInOrigin1.Compose(new Pose2(100, 0, 0));
        room.Tick(Tick(3, 1, p));
        room.Tick(Tick(4, 1, p, onTreads: false));
        room.Tick(Tick(5, 2, Pose2.Identity)); // engine delocalizes on put-down
        var s = room.Snapshot();
        Assert.Equal(RoomLocalization.Lost, s.State);
        Assert.Null(s.RoomPose);
        Assert.NotNull(s.Hint);
        Assert.Equal(-70, s.Hint!.Value.X, 1); // 30 mm seat, then 100 mm forward facing -X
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
        room.Tick(Tick(5, origin, Pose2.Identity));
        Assert.Equal(RoomLocalization.Lost, room.Snapshot().State);
    }
}
