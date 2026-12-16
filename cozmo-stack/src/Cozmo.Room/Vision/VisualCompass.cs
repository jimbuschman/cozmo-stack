namespace Cozmo.Room.Vision;

/// <summary>A heading measurement: how far the robot is turned (left positive) relative to a reference view.</summary>
public sealed record HeadingMatch(double YawRad, int Inliers, int Matches, double RmsDeg);

/// <summary>A planar pose measurement: the current robot pose expressed in the reference robot's frame.</summary>
public sealed record PoseMatch(Pose2 Relative, int Inliers, int Candidates, double RmsMm);

/// <summary>
/// Our own design (no Cozmo or Vector equivalent). Two cheap geometric checks on matched ORB features:
/// <list type="bullet">
/// <item>Compass: from nearly the same spot, a turn shifts every feature's azimuth by the same angle. One-point
/// RANSAC on per-match azimuth differences gives the turn and rejects wrong matches. Parallax from nearby
/// objects limits this to views taken within about 10 cm of each other.</item>
/// <item>Floor alignment: features whose rays hit the floor within range have a known 3D position (camera height
/// and head angle are known). Two-point RANSAC for a 2D rigid transform between the two floor-point sets gives
/// position and heading.</item>
/// </list>
/// </summary>
public static class VisualCompass
{
    public const double InlierDeg = 1.5, ElevationDeg = 3.0;
    public const int MinInliers = 15;
    public const double MinInlierRatio = 0.35;

    public static HeadingMatch? Heading(IReadOnlyList<Feature> reference, double referenceHead,
        IReadOnlyList<Feature> current, double currentHead, IReadOnlyList<FeatureMatch>? matches = null)
    {
        matches ??= Features.Match(reference, current);
        if (matches.Count < MinInliers) return null;
        var yaw = new double[matches.Count];
        var ok = new bool[matches.Count];
        for (int i = 0; i < matches.Count; i++)
        {
            var a = Angles(CameraMount.Ray(reference[matches[i].A].Xn, reference[matches[i].A].Yn, referenceHead));
            var b = Angles(CameraMount.Ray(current[matches[i].B].Xn, current[matches[i].B].Yn, currentHead));
            yaw[i] = Pose2.Wrap(a.Az - b.Az);
            ok[i] = Math.Abs(a.El - b.El) <= ElevationDeg * Math.PI / 180;
        }
        double tol = InlierDeg * Math.PI / 180;
        int best = -1, bestCount = 0;
        for (int i = 0; i < yaw.Length; i++)
        {
            if (!ok[i]) continue;
            int n = 0;
            for (int j = 0; j < yaw.Length; j++) if (ok[j] && Math.Abs(Pose2.Wrap(yaw[j] - yaw[i])) <= tol) n++;
            if (n > bestCount) { bestCount = n; best = i; }
        }
        if (best < 0 || bestCount < MinInliers || bestCount < MinInlierRatio * matches.Count) return null;
        double s = 0, c = 0; var inl = new List<double>();
        for (int j = 0; j < yaw.Length; j++)
            if (ok[j] && Math.Abs(Pose2.Wrap(yaw[j] - yaw[best])) <= tol) { s += Math.Sin(yaw[j]); c += Math.Cos(yaw[j]); inl.Add(yaw[j]); }
        double mean = Math.Atan2(s, c);
        double rms = Math.Sqrt(inl.Average(y => Math.Pow(Pose2.Wrap(y - mean), 2))) * 180 / Math.PI;
        return new(mean, inl.Count, matches.Count, rms);
    }

    // --- floor alignment ---
    public const double MaxFloorRangeMm = 1200, MinFloorRangeMm = 60;
    public const int MinFloorInliers = 8;

    /// <summary>The floor point (robot frame, mm) a normalized image point sees, or null above the horizon / out of range.</summary>
    public static (double X, double Y)? FloorPoint(double xn, double yn, double head)
    {
        var cam = CameraMount.CameraPosition(head);
        var ray = CameraMount.Ray(xn, yn, head);
        if (ray.Z > -0.02) return null;
        double t = -cam.Z / ray.Z;
        double x = cam.X + t * ray.X, y = cam.Y + t * ray.Y;
        double r = Math.Sqrt(x * x + y * y);
        return r < MinFloorRangeMm || r > MaxFloorRangeMm ? null : (x, y);
    }

    public static PoseMatch? Floor(IReadOnlyList<Feature> reference, double referenceHead,
        IReadOnlyList<Feature> current, double currentHead, IReadOnlyList<FeatureMatch>? matches = null, int seed = 1)
    {
        matches ??= Features.Match(reference, current);
        var pairs = new List<((double X, double Y) A, (double X, double Y) B)>();
        foreach (var m in matches)
            if (FloorPoint(reference[m.A].Xn, reference[m.A].Yn, referenceHead) is { } a &&
                FloorPoint(current[m.B].Xn, current[m.B].Yn, currentHead) is { } b)
                pairs.Add((a, b));
        if (pairs.Count < MinFloorInliers) return null;
        var rng = new Random(seed);
        Pose2 best = default; int bestN = 0;
        int iters = Math.Min(300, pairs.Count * (pairs.Count - 1) / 2);
        for (int it = 0; it < iters; it++)
        {
            int i = rng.Next(pairs.Count), j = rng.Next(pairs.Count);
            if (i == j) continue;
            if (Rigid([pairs[i], pairs[j]]) is not { } T) continue;
            int n = pairs.Count(p => Residual(T, p) <= Tol(p.A));
            if (n > bestN) { bestN = n; best = T; }
        }
        if (bestN < MinFloorInliers) return null;
        var inliers = pairs.Where(p => Residual(best, p) <= Tol(p.A)).ToList();
        var refined = Rigid(inliers) ?? best;
        double rms = Math.Sqrt(inliers.Average(p => Math.Pow(Residual(refined, p), 2)));
        return new(refined, inliers.Count, pairs.Count, rms);
    }

    private static double Tol((double X, double Y) a) => 20 + 0.03 * Math.Sqrt(a.X * a.X + a.Y * a.Y);

    private static double Residual(Pose2 T, ((double X, double Y) A, (double X, double Y) B) p)
    {
        var q = T.Compose(new Pose2(p.B.X, p.B.Y, 0));
        return Math.Sqrt((q.X - p.A.X) * (q.X - p.A.X) + (q.Y - p.A.Y) * (q.Y - p.A.Y));
    }

    /// <summary>Least-squares 2D rigid transform mapping each B onto its A (current robot frame into reference robot frame).</summary>
    internal static Pose2? Rigid(IReadOnlyList<((double X, double Y) A, (double X, double Y) B)> p)
    {
        if (p.Count < 2) return null;
        double ax = p.Average(q => q.A.X), ay = p.Average(q => q.A.Y), bx = p.Average(q => q.B.X), by = p.Average(q => q.B.Y);
        double sxx = 0, sxy = 0;
        foreach (var q in p)
        {
            double ux = q.B.X - bx, uy = q.B.Y - by, vx = q.A.X - ax, vy = q.A.Y - ay;
            sxx += ux * vx + uy * vy; sxy += ux * vy - uy * vx;
        }
        if (Math.Abs(sxx) + Math.Abs(sxy) < 1e-9) return null;
        double th = Math.Atan2(sxy, sxx), c = Math.Cos(th), s = Math.Sin(th);
        return new(ax - (c * bx - s * by), ay - (s * bx + c * by), th);
    }

    private static (double Az, double El) Angles(V3 r) => (Math.Atan2(r.Y, r.X), Math.Atan2(r.Z, Math.Sqrt(r.X * r.X + r.Y * r.Y)));
}
