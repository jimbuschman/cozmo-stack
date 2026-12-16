namespace Cozmo.Room.Vision;

/// <summary>A grayscale camera frame (row-major, one byte per pixel).</summary>
public sealed record GrayFrame(int Width, int Height, byte[] Pixels);

/// <summary>Pinhole intrinsics plus OpenCV radial-tangential distortion (k1, k2, p1, p2, k3); zeros mean none.</summary>
public sealed record CameraIntrinsics(double Fx, double Fy, double Cx, double Cy, double[]? Distortion = null)
{
    /// <summary>The engine's fallback when the robot has not sent its calibration: 290 px focal length at 320x240.</summary>
    public static CameraIntrinsics CozmoDefault(int width = 320, int height = 240) =>
        new(290.0 * width / 320, 290.0 * height / 240, width / 2.0, height / 2.0);
}

/// <summary>A small 3-vector (mm or unit ray) in the robot frame: X forward, Y left, Z up.</summary>
public readonly record struct V3(double X, double Y, double Z)
{
    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator *(double s, V3 a) => new(s * a.X, s * a.Y, s * a.Z);
    public double Norm => Math.Sqrt(X * X + Y * Y + Z * Z);
    public V3 Unit => (1 / Norm) * this;
}

/// <summary>
/// Where Cozmo's camera sits, copied from the engine's own numbers (cozmo-stack HeadGeometry, M11-003): neck at
/// (-13, 0, 49) mm in the robot frame; camera (17.52, 0, -8) mm from the neck; optical frame (X right, Y down,
/// Z forward) mapped into the head by the engine's default head-cam rotation (optical axis 4 deg below the head's X);
/// the head pitches about the neck's Y axis by -headAngle (positive head angle looks up).
/// </summary>
public static class CameraMount
{
    private static readonly V3 Neck = new(-13.0, 0.0, 49.0);
    private static readonly V3 CamFromNeck = new(BitConverter.Int32BitsToSingle(0x418C28F6), 0.0, -8.0);
    private static readonly double[] R0 =
    [
        0.0, -0.0697999969124794, 0.9976000189781189,
        -1.0, 0.0, 0.0,
        0.0, -0.9976000189781189, -0.0697999969124794,
    ];

    private static V3 PitchY(V3 v, double headAngle)
    {
        double a = -headAngle, c = Math.Cos(a), s = Math.Sin(a);
        return new(c * v.X + s * v.Z, v.Y, -s * v.X + c * v.Z);
    }

    /// <summary>Camera centre in the robot frame for a head angle.</summary>
    public static V3 CameraPosition(double headAngle) => Neck + PitchY(CamFromNeck, headAngle);

    /// <summary>Project a robot-frame point (mm) to normalized image coordinates; null behind the camera.</summary>
    public static (double Xn, double Yn)? Project(V3 p, double headAngle)
    {
        var c = CameraPosition(headAngle);
        // Undo the head pitch, then the head-cam rotation (R0 is orthonormal: inverse = transpose).
        var h = PitchY(new V3(p.X - c.X, p.Y - c.Y, p.Z - c.Z), -headAngle);
        double ox = R0[0] * h.X + R0[3] * h.Y + R0[6] * h.Z;
        double oy = R0[1] * h.X + R0[4] * h.Y + R0[7] * h.Z;
        double oz = R0[2] * h.X + R0[5] * h.Y + R0[8] * h.Z;
        return oz <= 1e-6 ? null : (ox / oz, oy / oz);
    }

    /// <summary>A unit ray in the robot frame for a normalized (undistorted) image point (x right, y down).</summary>
    public static V3 Ray(double xn, double yn, double headAngle)
    {
        var head = new V3(R0[0] * xn + R0[1] * yn + R0[2], R0[3] * xn + R0[4] * yn + R0[5], R0[6] * xn + R0[7] * yn + R0[8]);
        return PitchY(head, headAngle).Unit;
    }
}
