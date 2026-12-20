using Cozmo.Room;
using Cozmo.Room.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

/// <summary>A synthetic room: textured floor and walls as 3D points with ORB-like descriptors, seen through his real camera geometry.</summary>
internal sealed class SyntheticRoom
{
    private readonly (V3 P, ulong D0, ulong D1, ulong D2, ulong D3)[] _points;
    private readonly Random _rng;
    public static readonly CameraIntrinsics K = CameraIntrinsics.CozmoDefault();

    public SyntheticRoom(int seed = 7, double halfX = 1400, double halfY = 1100)
    {
        _rng = new Random(seed);
        var pts = new List<(V3, ulong, ulong, ulong, ulong)>();
        ulong R() => (ulong)_rng.NextInt64();
        for (int i = 0; i < 2500; i++) pts.Add((new V3(_rng.NextDouble() * 2 * halfX - halfX, _rng.NextDouble() * 2 * halfY - halfY, 0), R(), R(), R(), R()));
        for (int i = 0; i < 2500; i++)
        {
            double z = _rng.NextDouble() * 500, t = _rng.NextDouble();
            V3 p = (i % 4) switch
            {
                0 => new(halfX, -halfY + t * 2 * halfY, z),
                1 => new(-halfX, -halfY + t * 2 * halfY, z),
                2 => new(-halfX + t * 2 * halfX, halfY, z),
                _ => new(-halfX + t * 2 * halfX, -halfY, z),
            };
            pts.Add((p, R(), R(), R(), R()));
        }
        _points = pts.ToArray();
    }

    public Feature[] See(Pose2 robotInRoom, double head, double noisePx = 0.4, int bitFlips = 6, int max = 400)
    {
        var inv = robotInRoom.Inverse();
        var seen = new List<Feature>();
        foreach (var (p, d0, d1, d2, d3) in _points)
        {
            var r = inv.Compose(new Pose2(p.X, p.Y, 0));
            if (Math.Sqrt(r.X * r.X + r.Y * r.Y) > 3000) continue;
            if (CameraMount.Project(new V3(r.X, r.Y, p.Z), head) is not { } n) continue;
            double px = K.Fx * n.Xn + K.Cx + Gauss() * noisePx, py = K.Fy * n.Yn + K.Cy + Gauss() * noisePx;
            if (px < 0 || px >= 320 || py < 0 || py >= 240) continue;
            seen.Add(new((float)px, (float)py, (px - K.Cx) / K.Fx, (py - K.Cy) / K.Fy, Flip(d0, bitFlips), d1, d2, d3));
        }
        return seen.OrderBy(_ => _rng.Next()).Take(max).ToArray();
    }

    private ulong Flip(ulong d, int n) { for (int i = 0; i < n; i++) d ^= 1UL << _rng.Next(64); return d; }
    private double Gauss() => Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());
}

public class RoomPipelineTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private double _t;
    private DateTimeOffset Now => T0.AddSeconds(_t);

    // The charger sits at the room origin; engine origin 1 coincides with the room (seated pose = Docked).
    private (RoomLocalizer L, KeyframeStore S, RoomVision V) Seated()
    {
        var l = new RoomLocalizer(); var s = new KeyframeStore(); var v = new RoomVision(l, s);
        l.Tick(new(Now, 1, RoomLocalizer.Docked, true, true, false)); _t += 1.5;
        l.Tick(new(Now, 1, RoomLocalizer.Docked, true, true, false)); _t += 0.5;
        Assert.Equal(RoomLocalization.Localized, l.Snapshot().State);
        return (l, s, v);
    }

    private void Tick(RoomLocalizer l, uint origin, Pose2 engine, bool onTreads = true) { _t += 0.1; l.Tick(new(Now, origin, engine, onTreads, false, false)); }

    /// <summary>Drive off the charger and turn in place, building keyframes. Engine odometry is exact here.</summary>
    private Pose2 BuildRing(SyntheticRoom room, RoomLocalizer l, RoomVision v, Pose2 start, int steps = 12)
    {
        var p = start;
        for (int i = 0; i < steps; i++)
        {
            for (int j = 0; j < 6; j++) { p = p.Compose(new Pose2(0, 0, Math.PI / 36)); Tick(l, 1, p); } // 30 deg in 5 deg ticks
            var step = v.Process(Now, 1, p, 0, room.See(p, 0));
            output.WriteLine($"build {i}: {step.Outcome} (sigma {l.Snapshot().SigmaPosMm:F0} mm / {l.Snapshot().SigmaYawDeg:F1} deg)");
        }
        return p;
    }

    [Fact]
    public void Builds_keyframes_and_stays_localized_through_a_full_turn()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0)); // drive off the charger 200 mm
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        Assert.True(v.Process(Now, 1, p, 0, room.See(p, 0)).KeyframeAdded is not null);
        BuildRing(room, l, v, p);
        output.WriteLine($"keyframes {s.Count}, state {l.Snapshot().State}");
        Assert.True(s.Count >= 10);
        Assert.Equal(RoomLocalization.Localized, l.Snapshot().State); // visual fixes held the turn error down
    }

    [Fact]
    public void Visual_fixes_remove_injected_heading_and_position_drift()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0));
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        v.Process(Now, 1, p, 0, room.See(p, 0));
        var truth = BuildRing(room, l, v, p); // back to the start heading after 360 deg
        // Now the engine drifts: it believes he is 4 deg and 25 mm off from where he truly is.
        var engine = truth.Compose(new Pose2(25, 0, 4 * Math.PI / 180));
        for (int i = 0; i < 5; i++) Tick(l, 1, truth.Compose(new Pose2(5 * i, 0, 0.8 * i * Math.PI / 180)));
        Tick(l, 1, engine);
        var before = l.Snapshot().RoomPose!.Value;
        for (int i = 0; i < 4; i++) { var st = v.Process(Now, 1, engine, 0, room.See(truth, 0)); output.WriteLine(st.Outcome); _t += 0.5; }
        var after = l.Snapshot().RoomPose!.Value;
        output.WriteLine($"before {before.DistanceTo(truth):F1} mm / {before.HeadingTo(truth) * 180 / Math.PI:F2} deg; after {after.DistanceTo(truth):F1} mm / {after.HeadingTo(truth) * 180 / Math.PI:F2} deg");
        Assert.True(after.HeadingTo(truth) * 180 / Math.PI < 1.0);
        Assert.True(after.DistanceTo(truth) < 15);
    }

    [Fact]
    public void Relocalizes_after_a_pickup_from_two_independent_views()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0));
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        v.Process(Now, 1, p, 0, room.See(p, 0));
        var ringCentre = BuildRing(room, l, v, p);

        // Picked up, put down 60 mm away, turned; the engine starts a new origin at identity.
        Tick(l, 1, ringCentre, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        var truth = ringCentre.Compose(new Pose2(40, 45, 0.5));
        Tick(l, 2, Pose2.Identity);
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);

        // Look-around: one view, then turn 40 deg and look again.
        var e1 = Pose2.Identity;
        var s1 = v.Process(Now, 2, e1, 0, room.See(truth, 0));
        output.WriteLine(s1.Outcome);
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State); // one view is only a hint
        var turn = new Pose2(0, 0, 40 * Math.PI / 180);
        var e2 = e1.Compose(turn);
        Tick(l, 2, e2);
        var s2 = v.Process(Now, 2, e2, 0, room.See(truth.Compose(turn), 0));
        output.WriteLine(s2.Outcome);
        foreach (var e in l.Snapshot().RecentEvidence) output.WriteLine($"  {e.Kind} {e.Accepted}: {e.Detail}");
        var snap = l.Snapshot();
        Assert.NotEqual(RoomLocalization.Lost, snap.State);
        var want = truth.Compose(turn);
        output.WriteLine($"rejoined {snap.RoomPose!.Value.DistanceTo(want):F1} mm / {snap.RoomPose!.Value.HeadingTo(want) * 180 / Math.PI:F2} deg off");
        Assert.True(snap.RoomPose!.Value.DistanceTo(want) < 30);
        Assert.True(snap.RoomPose!.Value.HeadingTo(want) * 180 / Math.PI < 3);
    }

    [Fact]
    public void A_lost_view_sharing_only_a_few_points_is_not_a_rejoin_candidate()
    {
        var room = new SyntheticRoom();
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0));
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        v.Process(Now, 1, p, 0, room.See(p, 0));
        var centre = BuildRing(room, l, v, p);
        Tick(l, 1, centre, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        Tick(l, 2, Pose2.Identity);
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);

        // Clutter: a few floor points of a remembered view, the rest unlike anything he has seen.
        var rng = new Random(3);
        var real = room.See(centre, 0).Where(f => VisualCompass.FloorPoint(f.Xn, f.Yn, 0) is not null).Take(20);
        var strange = Enumerable.Range(0, 120).Select(_ => new Feature((float)(rng.NextDouble() * 320), (float)(rng.NextDouble() * 240),
            0, 0, (ulong)rng.NextInt64(), (ulong)rng.NextInt64(), (ulong)rng.NextInt64(), (ulong)rng.NextInt64()))
            .Select(f => f with { Xn = (f.Px - SyntheticRoom.K.Cx) / SyntheticRoom.K.Fx, Yn = (f.Py - SyntheticRoom.K.Cy) / SyntheticRoom.K.Fy });
        var thin = real.Concat(strange).ToArray();
        var best = s.All().Select(k => VisualCompass.Floor(k.Features, k.HeadAngle, thin, 0)?.Inliers ?? 0).Max();
        Assert.InRange(best, VisualCompass.MinFloorInliers, RoomVision.RelocMinFloorInliers - 1); // a thin match exists
        var step = v.Process(Now, 2, Pose2.Identity, 0, thin);
        output.WriteLine(step.Outcome);
        Assert.Equal(0, step.Candidates);

        // The whole view still is one.
        Tick(l, 2, new Pose2(0, 0, 0.01));
        Assert.True(v.Process(Now, 2, new Pose2(0, 0, 0.01), 0, room.See(centre, 0)).Candidates > 0);
    }

    [Fact]
    public void A_different_room_never_rejoins()
    {
        var room = new SyntheticRoom(seed: 7);
        var other = new SyntheticRoom(seed: 99);
        var (l, s, v) = Seated();
        var p = RoomLocalizer.Docked.Compose(new Pose2(200, 0, 0));
        for (int i = 0; i < 20; i++) Tick(l, 1, RoomLocalizer.Docked.Compose(new Pose2(10 * (i + 1), 0, 0)));
        v.Process(Now, 1, p, 0, room.See(p, 0));
        var c = BuildRing(room, l, v, p);
        Tick(l, 1, c, onTreads: false);
        _t += 2; // carried: off the treads longer than a tip (RoomLocalizer.TipMaxOffTreads)
        Tick(l, 2, Pose2.Identity);
        var e = Pose2.Identity;
        for (int i = 0; i < 12; i++)
        {
            v.Process(Now, 2, e, 0, other.See(c.Compose(new Pose2(0, 0, i * Math.PI / 6)), 0));
            e = e.Compose(new Pose2(0, 0, Math.PI / 6)); Tick(l, 2, e);
        }
        Assert.Equal(RoomLocalization.Lost, l.Snapshot().State);
    }

    [Fact]
    public void Keyframes_round_trip_to_disk()
    {
        var room = new SyntheticRoom();
        var s = new KeyframeStore();
        s.TryAdd(new Pose2(1, 2, 3), 10, 0.05, -0.1, T0, room.See(new Pose2(0, 0, 0), 0));
        string dir = Path.Combine(Path.GetTempPath(), "kf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = KeyframeStore.PathFor(dir, 0x42);
            s.Save(path);
            var t = new KeyframeStore(); t.Load(path);
            Assert.Equal(1, t.Count);
            var a = s.All()[0]; var b = t.All()[0];
            Assert.Equal(a.RoomPose, b.RoomPose); Assert.Equal(a.Features.Length, b.Features.Length);
            Assert.Equal(a.Features[5], b.Features[5]);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
