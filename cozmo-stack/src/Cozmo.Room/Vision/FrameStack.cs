namespace Cozmo.Room.Vision;

/// <summary>
/// Low-light help for room vision (robot session 2026-12-15): on the living-room floor at night his camera sits at its
/// maximum exposure and gain and still averages 11-18 of 255, so the detail that recognition needs is buried in noise.
/// While he holds still, consecutive frames are averaged (noise falls with the square root of the count) and the
/// average is lifted: through the robot's own gamma curve (DefaultCameraParams, 17 knots; the robot sends raw,
/// linear pixels and Anki's engine used the curve only to meter exposure, the app to show pictures), then stretched
/// linearly toward a normal brightness if still dark. Both are monotonic, so ORB's pixel comparisons hold and views
/// stored in good light still match; they lift faint corners above the detector's threshold.
/// </summary>
public sealed class FrameStack
{
    /// <summary>Frames at or above this mean are used as they come.</summary>
    public const double DarkMean = 60;
    public const double TargetMean = 100, MaxGain = 8;
    public const int MaxFrames = 4;

    private float[]? _sum;
    private int _w, _h, _n;
    private double _firstMean;

    public int Count => _n;

    /// <summary>The robot's 17-knot gamma curve (inputs 0, 16, ... 256), or null to skip it.</summary>
    public byte[]? Gamma { get; set; }

    /// <summary>A 256-entry lookup from the 17-knot curve, interpolated linearly between knots.</summary>
    public static byte[] GammaLut(byte[] knots)
    {
        var lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            int i = Math.Min(v / 16, 15);
            double t = (v - i * 16) / 16.0;
            lut[v] = (byte)Math.Round(knots[i] + (knots[i + 1] - knots[i]) * t);
        }
        return lut;
    }

    public void Reset() { _n = 0; _sum = null; }

    /// <summary>How many frames a view at this brightness wants: 1 in normal light, up to <see cref="MaxFrames"/> in the dark.</summary>
    public static int FramesFor(double mean) => mean >= DarkMean ? 1 : mean >= 35 ? 2 : mean >= 20 ? 3 : MaxFrames;

    public static double Mean(GrayFrame f)
    {
        long s = 0;
        foreach (var p in f.Pixels) s += p;
        return f.Pixels.Length == 0 ? 0 : (double)s / f.Pixels.Length;
    }

    /// <summary>Adds a still frame. Returns the finished view once enough frames are in, else null.</summary>
    public GrayFrame? Add(GrayFrame f)
    {
        if (_sum is null || _w != f.Width || _h != f.Height || _sum.Length != f.Pixels.Length)
        {
            _sum = new float[f.Pixels.Length]; _w = f.Width; _h = f.Height; _n = 0;
        }
        if (_n == 0) _firstMean = Mean(f);
        var px = f.Pixels;
        for (int i = 0; i < px.Length; i++) _sum[i] += px[i];
        _n++;
        if (_n < FramesFor(_firstMean)) return null;
        if (_n == 1 && _firstMean >= DarkMean) { Reset(); return f; } // normal light: the frame as it came
        var view = Finish();
        Reset();
        return view;
    }

    private GrayFrame Finish()
    {
        var sum = _sum!;
        int len = sum.Length;
        // Average, then the gamma curve on the averaged value (interpolated, so the extra precision of the average
        // survives), then a linear stretch if the result is still dark.
        var knots = Gamma is { Length: 17 } g ? g : null;
        var lifted = new float[len];
        double mean = 0;
        for (int i = 0; i < len; i++)
        {
            double v = sum[i] / _n;
            if (knots is not null)
            {
                int k = Math.Min((int)(v / 16), 15);
                double t = (v - k * 16) / 16.0;
                v = knots[k] + (knots[k + 1] - knots[k]) * t;
            }
            lifted[i] = (float)v;
            mean += v;
        }
        mean /= len;
        double gain = mean >= DarkMean || mean <= 0 ? 1 : Math.Min(MaxGain, TargetMean / mean);
        var outPx = new byte[len];
        for (int i = 0; i < len; i++)
        {
            double v = lifted[i] * gain;
            outPx[i] = v >= 255 ? (byte)255 : (byte)(v + 0.5);
        }
        return new GrayFrame(_w, _h, outPx);
    }
}
