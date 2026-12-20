using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// Diagnostic replay: runs the marker detector stage by stage on raw 320x240 grayscale frames (.raw, row-major bytes)
/// from COZMO_NIGHT_FRAMES. Skipped (passes) when the variable is unset.
/// </summary>
public class NightMarkerReplayTests(ITestOutputHelper output)
{
    [Fact]
    public void Night_frames_stage_by_stage()
    {
        var dir = Environment.GetEnvironmentVariable("COZMO_NIGHT_FRAMES");
        if (string.IsNullOrEmpty(dir)) return;
        foreach (var file in Directory.GetFiles(dir, "*.raw").OrderBy(f => f))
        {
            var sz = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"_(\d+)x(\d+)\.raw$");
            var gray = sz.Success ? new GrayImage(int.Parse(sz.Groups[1].Value), int.Parse(sz.Groups[2].Value), File.ReadAllBytes(file)) : new GrayImage(320, 240, File.ReadAllBytes(file));
            var markerImage = VisionSystem.SelectMarkerImage(gray);
            {
                var d0 = new MarkerDetector(); var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 5; i++) d0.Detect(markerImage, 0);
                long tClahe = sw.ElapsedMilliseconds; sw.Restart();
                for (int i = 0; i < 5; i++) VisionSystem.C2MarkerPlainRetry(d0, gray, markerImage, [], 0);
                output.WriteLine($"{Path.GetFileName(file)} timing: clahe pass {tClahe / 5.0:F1} ms, retry (plain + 2x) {sw.ElapsedMilliseconds / 5.0:F1} ms");
            }
            bool clahe = !ReferenceEquals(markerImage, gray);
            foreach (var (label, img) in new[] { ("pipeline" + (clahe ? "(clahe)" : "(plain)"), markerImage), ("plain", gray) })
            {
                if (label == "plain" && !clahe) continue;
                var det = new MarkerDetector();
                var markers = det.Detect(img, 0);
                output.WriteLine($"{Path.GetFileName(file)} {label}: {markers.Count} marker(s) {string.Join(" ", markers.Select(m => m.Code))} [{det.Quads.LastStats}] result={det.LastResult:X8}");
                foreach (var (q, m, reason) in det.LastQuads)
                    output.WriteLine($"    quad [{string.Join(" ", q.Corners.Select(c => $"({c.X:F0},{c.Y:F0})"))}] px={q.ComponentPixels} -> {(m is null ? "rejected: " + reason : m.Code.ToString())}");
                if (Environment.GetEnvironmentVariable("COZMO_NIGHT_TRACE") is { Length: > 0 } box) Trace(img, box);
            }
        }
    }

    // box "x0,y0,x1,y1": print the dark mask there and every component touching it through the filters.
    private void Trace(GrayImage img, string box)
    {
        var b = box.Split(',').Select(int.Parse).ToArray();
        var p = new QuadDetectorParameters();
        var mask = EcvcsExtractor.BinaryMask(img, p);
        for (int y = b[1]; y <= b[3]; y++)
        {
            var row = new System.Text.StringBuilder();
            for (int x = b[0]; x <= b[2]; x++) row.Append(mask[x, y] != 0 ? '#' : '.');
            output.WriteLine("      " + row);
        }
        var seg = EcvcsExtractor.ExtractComponents(mask, p.MinRunLength, p.RunThresholdB, out _);
        bool In(ConnectedComponentSegment s) => s.Row >= b[1] && s.Row <= b[3] && s.End >= b[0] && s.Start <= b[2];
        void Report(string stage)
        {
            foreach (var g in seg.Where(s => s.Id != 0).GroupBy(s => s.Id).Where(g => g.Any(In)))
            {
                int area = g.Sum(s => s.End - s.Start + 1);
                int minX = g.Min(s => s.Start), maxX = g.Max(s => s.End), minY = g.Min(s => s.Row), maxY = g.Max(s => s.Row);
                int gaps = g.GroupBy(s => s.Row).Sum(r => { var o = r.OrderBy(s => s.Start).ToList(); int m = 0; for (int i = 1; i < o.Count; i++) m = Math.Max(m, o[i].Start - o[i - 1].End - 1); return m; });
                double fill = area / (double)((maxX - minX + 1) * (maxY - minY + 1));
                output.WriteLine($"      {stage}: id {g.Key} px={area} box=({minX},{minY})-({maxX},{maxY}) fill={fill:F2} hollow={gaps / (double)area:F2}");
            }
        }
        var (min, max) = p.ComponentSizeRange(img.Width, img.Height);
        EcvcsExtractor.CompressIds(seg); Report("extracted");
        EcvcsExtractor.InvalidateSmallOrLargeComponents(seg, min, max); EcvcsExtractor.CompressIds(seg); Report($"size[{min},{max}]");
        EcvcsExtractor.InvalidateSolidOrSparseComponents(seg, p.SolidSparseMinFill, p.SolidSparseMaxFill); EcvcsExtractor.CompressIds(seg); Report("fill<=0.5");
        EcvcsExtractor.InvalidateFilledCenterComponents(seg, p.HollowFraction); EcvcsExtractor.CompressIds(seg); Report("hollow>=1");
    }
}
