using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// One regression over every labelled camera frame we have, so a vision change shows its effect on all conditions at once.
/// Fixtures/FrameSet: the condition is the file name up to the session date ("day-near-...", "night-e20-...").
/// Day frames are camera payloads from sessions 20261218-093148 / -125757 (present = the charger was detected live at that
/// moment, absent = 15 s or more from any sighting; every frame checked by eye). Night frames are the bridge's grayscale stills
/// from 20261218 evening (auto = 67 ms / gain ~4, e20 = 20 ms / gain 2 at the view pose, close = parked ~10 cm closer).
/// Each frame goes through the live order: the CLAHE/plain pick, then C2:marker-plain-retry (with its 2x pass allowed).
/// The floors are what the code found when the set was made (2026-12-18); raise them when a change finds more.
/// Day sessions were dim enough that the engine's dark test sent every frame to CLAHE.
/// </summary>
public class MarkerFrameRegressionTests(ITestOutputHelper output)
{
    // condition -> (frames expected to show the charger at least, charger false positives allowed)
    private static readonly Dictionary<string, (int Found, int FalsePositives)> Floors = new()
    {
        ["day-near"] = (12, 0),   // marker 50-72 px wide
        ["day-far"] = (16, 0),    // 24-49 px; the native CLAHE pass loses every one, the plain retry finds them
        ["day-absent"] = (0, 0),  // 16 frames, no charger in view
        ["night-auto-present"] = (0, 0),  // lit face saturates, border 135 vs 240: exposure, not detector
        ["night-e20-present"] = (6, 0),   // 3/6 plain, the rest via the 2x pass (rate-limited live)
        ["night-close-present"] = (0, 0), // charger face outside the border unlit at the bottom/right
    };

    [Fact]
    public void Every_condition_keeps_its_detection_rate()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "FrameSet");
        var results = new Dictionary<string, (int Frames, int Found)>();
        foreach (var file in Directory.GetFiles(dir).OrderBy(f => f))
        {
            string name = Path.GetFileName(file);
            string condition = name[..name.IndexOf("-2026", StringComparison.Ordinal)];
            var gray = FrameSetFrame.Load(file);
            Assert.NotNull(gray);
            var detector = new MarkerDetector();
            var markerImage = VisionSystem.SelectMarkerImage(gray!);
            var markers = detector.Detect(markerImage, 1);
            string pass = ReferenceEquals(markerImage, gray) ? "plain" : "clahe";
            if (VisionSystem.C2MarkerPlainRetry(detector, gray!, markerImage, markers, 1, () => true, out bool upsampled) is { } retry)
            { markers = retry; pass = upsampled ? "plain-2x" : "plain-retry"; }
            var charger = markers.FirstOrDefault(m => m.Code == MarkerType.Charger);
            double width = charger is null ? 0 : Math.Max(Math.Abs(charger.Corners[2].X - charger.Corners[0].X), Math.Abs(charger.Corners[3].X - charger.Corners[1].X));
            output.WriteLine($"{name}: {(charger is null ? "-" : $"Charger via {pass}, {width:F0} px wide")}");
            var r = results.GetValueOrDefault(condition);
            results[condition] = (r.Frames + 1, r.Found + (charger is null ? 0 : 1));
        }
        output.WriteLine("");
        foreach (var (condition, r) in results.OrderBy(x => x.Key))
            output.WriteLine($"{condition,-22} {r.Found,3}/{r.Frames,-3} {(condition.EndsWith("absent") ? "false positives" : "found")}");
        foreach (var (condition, floor) in Floors)
        {
            Assert.True(results.ContainsKey(condition), $"no frames for {condition}");
            var r = results[condition];
            if (condition.EndsWith("absent")) Assert.True(r.Found <= floor.FalsePositives, $"{condition}: {r.Found} false positives (allowed {floor.FalsePositives})");
            else Assert.True(r.Found >= floor.Found, $"{condition}: found {r.Found}/{r.Frames}, floor {floor.Found}");
        }
    }
}
