using Cozmo.Room;
using Cozmo.Room.Vision;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

public class RoomVisionTests(ITestOutputHelper output)
{
    // Real frames from his camera (git-ignored .scratch; see .scratch/20261120-mcp-live-session/NOTES.md section 4).
    // Not committed: they show the operator's room. Tests that need them pass trivially when absent.
    private static string? Scratch(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, ".scratch", "20261120-mcp-live-session", name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static Feature[] Load(string path)
    {
        using var m = Cv2.ImRead(path, ImreadModes.Grayscale);
        return Features.Extract(m, CameraIntrinsics.CozmoDefault());
    }

    [Fact]
    public void Camera_mount_matches_engine_geometry()
    {
        var c = CameraMount.CameraPosition(0);
        Assert.Equal(-13 + 17.52, c.X, 1);
        Assert.Equal(41, c.Z, 1);
        var ahead = CameraMount.Ray(0, 0, 0);
        Assert.True(ahead.X > 0.99 && ahead.Z < 0); // optical axis 4 deg below the head's X
        Assert.Equal(-4, Math.Asin(ahead.Z) * 180 / Math.PI, 0);
        var up = CameraMount.Ray(0, 0, 0.3);
        Assert.True(up.Z > 0); // positive head angle looks up
        var left = CameraMount.Ray(-0.5, 0, 0);
        Assert.True(left.Y > 0); // image left is robot left
    }

    [Fact]
    public void Floor_point_straight_down_the_optical_axis()
    {
        // Head fully down (-25 deg): optical axis about 29 deg below horizontal from ~40 mm up.
        var p = VisualCompass.FloorPoint(0, 0, -0.436332);
        Assert.NotNull(p);
        Assert.InRange(p!.Value.X, 60, 110);
        Assert.Equal(0, p.Value.Y, 1);
        Assert.Null(VisualCompass.FloorPoint(0, -0.3, 0.3)); // above the horizon
    }

    [Fact]
    public void Rigid_recovers_a_known_transform()
    {
        var T = new Pose2(120, -40, 0.4);
        var rng = new Random(3);
        var pairs = Enumerable.Range(0, 20).Select(_ =>
        {
            var b = (X: rng.NextDouble() * 800 + 100, Y: rng.NextDouble() * 600 - 300);
            var a = T.Compose(new Pose2(b.X, b.Y, 0));
            return ((a.X, a.Y), b);
        }).ToList();
        var r = VisualCompass.Rigid(pairs)!.Value;
        Assert.Equal(T.X, r.X, 3); Assert.Equal(T.Y, r.Y, 3); Assert.Equal(T.Theta, r.Theta, 5);
    }

    [Fact]
    public void Compass_on_a_frame_against_itself_shifted_reads_the_shift()
    {
        var path = Scratch("img5222-turn-before.png");
        if (path is null) { output.WriteLine("frames absent; skipped"); return; }
        using var src = Cv2.ImRead(path, ImreadModes.Grayscale);
        // Shift the image 30 px right: the scene moved right, so he is turned left by atan(30/290).
        using var shifted = new Mat();
        using var M = Mat.FromArray(new double[,] { { 1, 0, 30 }, { 0, 1, 0 } });
        Cv2.WarpAffine(src, shifted, M, src.Size());
        var k = CameraIntrinsics.CozmoDefault();
        var a = Features.Extract(src, k);
        var b = Features.Extract(shifted, k);
        var h = VisualCompass.Heading(a, 0, b, 0);
        Assert.NotNull(h);
        output.WriteLine($"features {a.Length}/{b.Length}, matches {h!.Matches}, inliers {h.Inliers}, yaw {h.YawRad * 180 / Math.PI:F2} deg, rms {h.RmsDeg:F2}");
        Assert.InRange(h.YawRad * 180 / Math.PI, 5.0, 6.8); // ~5.9 deg near the centre, a little more off-axis
    }

    [Fact]
    public void Compass_reads_the_full_turn_over_rotation_from_real_frames()
    {
        var before = Scratch("img5222-turn-before.png");
        var after = Scratch("img5299-turn-after-2pi.png");
        if (before is null || after is null) { output.WriteLine("frames absent; skipped"); return; }
        var a = Load(before); var b = Load(after);
        var h = VisualCompass.Heading(a, 0, b, 0);
        Assert.NotNull(h);
        double deg = h!.YawRad * 180 / Math.PI;
        output.WriteLine($"features {a.Length}/{b.Length}, matches {h.Matches}, inliers {h.Inliers}, yaw {deg:F2} deg, rms {h.RmsDeg:F2}");
        // NOTES.md: the scene shifted right by ~45-54 px after a commanded 2 pi left turn: he over-rotated ~9-10 deg left.
        Assert.InRange(deg, 7.0, 12.0);
    }

    [Fact]
    public void Compass_refuses_views_with_no_overlap()
    {
        var p1 = Scratch("img1736-color-pan1.png");
        var p2 = Scratch("img1802-color-pan2.png");
        if (p1 is null || p2 is null) { output.WriteLine("frames absent; skipped"); return; }
        // 1.2 rad apart with a 58 deg field of view: nothing in common.
        Assert.Null(VisualCompass.Heading(Load(p1), 0, Load(p2), 0));
    }
}
