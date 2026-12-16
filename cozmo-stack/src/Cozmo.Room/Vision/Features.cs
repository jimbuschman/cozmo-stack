using System.Numerics;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace Cozmo.Room.Vision;

/// <summary>One feature: pixel position, its normalized (undistorted) image coordinates and a 256-bit ORB descriptor.</summary>
public readonly record struct Feature(float Px, float Py, double Xn, double Yn, ulong D0, ulong D1, ulong D2, ulong D3)
{
    public int Distance(in Feature o) =>
        BitOperations.PopCount(D0 ^ o.D0) + BitOperations.PopCount(D1 ^ o.D1) +
        BitOperations.PopCount(D2 ^ o.D2) + BitOperations.PopCount(D3 ^ o.D3);
}

public readonly record struct FeatureMatch(int A, int B, int Distance);

/// <summary>ORB features tuned for Cozmo's 320x240 camera, and brute-force Hamming matching with a ratio test.</summary>
public static class Features
{
    // Host tuning for low resolution: small patch and edge so features reach the image border,
    // a low FAST threshold because his frames are soft and dim indoors.
    public const int MaxFeatures = 400, Levels = 4, Patch = 19, Edge = 19, FastThreshold = 10;
    public const float Scale = 1.2f;
    public const double Ratio = 0.8;
    public const int MaxDistance = 64;

    public static Feature[] Extract(GrayFrame frame, CameraIntrinsics k)
    {
        using var mat = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC1, frame.Pixels);
        return Extract(mat, k);
    }

    public static Feature[] Extract(Mat gray, CameraIntrinsics k)
    {
        using var orb = ORB.Create(MaxFeatures, Scale, Levels, Edge, 0, 2, ORBScoreType.Harris, Patch, FastThreshold);
        using var desc = new Mat();
        orb.DetectAndCompute(gray, null, out KeyPoint[] kps, desc);
        if (kps.Length == 0 || desc.Empty()) return [];
        var bytes = new byte[desc.Rows * desc.Cols];
        using (var cont = desc.IsContinuous() ? desc : desc.Clone()) Marshal.Copy(cont.Data, bytes, 0, bytes.Length);
        var norm = Normalize(kps.Select(p => p.Pt).ToArray(), k);
        var result = new Feature[kps.Length];
        for (int i = 0; i < kps.Length; i++)
        {
            var span = bytes.AsSpan(i * 32, 32);
            result[i] = new(kps[i].Pt.X, kps[i].Pt.Y, norm[i].X, norm[i].Y,
                BitConverter.ToUInt64(span[..8]), BitConverter.ToUInt64(span[8..16]),
                BitConverter.ToUInt64(span[16..24]), BitConverter.ToUInt64(span[24..32]));
        }
        return result;
    }

    /// <summary>Pixel points to normalized, undistorted camera coordinates.</summary>
    public static (double X, double Y)[] Normalize(Point2f[] px, CameraIntrinsics k)
    {
        if (k.Distortion is not { Length: > 0 } dist || dist.All(d => d == 0))
            return px.Select(p => ((p.X - k.Cx) / k.Fx, (p.Y - k.Cy) / k.Fy)).ToArray();
        using var src = Mat.FromArray(px);
        using var dst = new Mat();
        using var cam = Mat.FromArray(new double[,] { { k.Fx, 0, k.Cx }, { 0, k.Fy, k.Cy }, { 0, 0, 1 } });
        using var dc = Mat.FromArray(dist);
        Cv2.UndistortPoints(src, dst, cam, dc);
        dst.GetArray(out Point2f[] outPts);
        return outPts.Select(p => ((double)p.X, (double)p.Y)).ToArray();
    }

    /// <summary>Mutual best matches passing Lowe's ratio test and an absolute distance cap.</summary>
    public static List<FeatureMatch> Match(IReadOnlyList<Feature> a, IReadOnlyList<Feature> b)
    {
        var bestB = Best(a, b);
        var bestA = Best(b, a);
        var matches = new List<FeatureMatch>();
        for (int i = 0; i < a.Count; i++)
        {
            var (j, d, ok) = bestB[i];
            if (!ok || j < 0 || bestA[j].Index != i) continue;
            matches.Add(new(i, j, d));
        }
        return matches;
    }

    private static (int Index, int Distance, bool Ok)[] Best(IReadOnlyList<Feature> a, IReadOnlyList<Feature> b)
    {
        var r = new (int, int, bool)[a.Count];
        for (int i = 0; i < a.Count; i++)
        {
            int best = int.MaxValue, second = int.MaxValue, bi = -1;
            for (int j = 0; j < b.Count; j++)
            {
                int d = a[i].Distance(b[j]);
                if (d < best) { second = best; best = d; bi = j; }
                else if (d < second) second = d;
            }
            r[i] = (bi, best, best <= MaxDistance && (second == int.MaxValue || best < Ratio * second));
        }
        return r;
    }
}
