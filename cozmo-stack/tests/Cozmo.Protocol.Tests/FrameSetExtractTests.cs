using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// Tool, not a test: with COZMO_FRAMESET_SPEC (a JSON list of {session, present:[t...], dets:[t...]}) and COZMO_FRAMESET_OUT,
/// writes the camera payloads of the listed frames (and of frames 15 s or more from any logged charger sighting, as
/// "absent" candidates, with a PGM next to each for a look) in the fixture format the frame regression reads.
/// </summary>
public class FrameSetExtractTests
{
    [Fact]
    public void Extract()
    {
        string? spec = Environment.GetEnvironmentVariable("COZMO_FRAMESET_SPEC"), outDir = Environment.GetEnvironmentVariable("COZMO_FRAMESET_OUT");
        if (string.IsNullOrEmpty(spec) || string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        string root = Environment.GetEnvironmentVariable("COZMO_FRAMESET_SESSIONS") ?? Path.Combine(AppContext.BaseDirectory, "../../../../../../re-analysis/acceptance/hardware");
        foreach (var s in JsonDocument.Parse(File.ReadAllText(spec)).RootElement.EnumerateArray())
        {
            string session = s.GetProperty("session").GetString()!;
            var present = s.GetProperty("present").EnumerateArray().Select(x => x.GetUInt32()).ToHashSet();
            var dets = s.GetProperty("dets").EnumerateArray().Select(x => x.GetUInt32()).OrderBy(x => x).ToArray();
            // optional "range": [from, to, stepMs]: every frame in that robot-time window, at most one per step, labelled "range"
            uint[]? range = s.TryGetProperty("range", out var rg) ? rg.EnumerateArray().Select(x => x.GetUInt32()).ToArray() : null;
            uint lastRange = 0;
            string dir = Directory.GetDirectories(root, session + "*-SESSION").Single();
            var chunks = new Dictionary<uint, List<ImageChunk>>();
            uint lastAbsent = 0; int absent = 0;
            // A live session is still being written: read alongside the writer.
            using var stream = new FileStream(Path.Combine(dir, "frames.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (string? line; (line = reader.ReadLine()) is not null;)
            {
                if (!line.Contains("\"outbound\":false")) continue;
                using var doc = JsonDocument.Parse(line);
                if (!FrameCodec.TryDecode(Convert.FromBase64String(doc.RootElement.GetProperty("rawBase64").GetString()!), out var fr, out _) || fr is null) continue;
                foreach (var sub in fr.Messages)
                {
                    if (sub.Payload.Length == 0 || sub.Payload[0] != 0xF2) continue;
                    RobotMessage? msg;
                    try { msg = RobotMessage.Parse(sub.Payload); } catch { continue; }
                    if (msg is not ImageChunk c) continue;
                    if (!chunks.TryGetValue(c.ImageId, out var list)) chunks[c.ImageId] = list = [];
                    list.Add(c); if (c.ImageChunkCount == 0) continue; chunks.Remove(c.ImageId);
                    if (list.Count != c.ImageChunkCount) continue;
                    uint t = c.FrameTimestamp;
                    int k = Array.BinarySearch(dets, t); if (k < 0) k = ~k;
                    uint gap = Math.Min(k < dets.Length ? dets[k] - t : uint.MaxValue, k > 0 ? t - dets[k - 1] : uint.MaxValue);
                    string? label = present.Contains(t) ? "day-present" : gap >= 15000 && t - lastAbsent >= 20000 && absent < 8 ? "day-absent" : null;
                    if (range is not null)
                    {
                        label = null;
                        if (t >= range[0] && t <= range[1] && t - lastRange >= range[2]) { label = "range"; lastRange = t; }
                    }
                    if (label is null) continue;
                    if (label == "day-absent") { lastAbsent = t; absent++; }
                    list.Sort((a, b) => a.ChunkId.CompareTo(b.ChunkId));
                    var first = list[0];
                    string name = $"{label}-{session}-t{t}-res{first.ImageResolution}-enc{first.ImageEncoding}";
                    File.WriteAllBytes(Path.Combine(outDir, name + ".bin"), list.SelectMany(x => x.Data).ToArray());
                    if (FrameSetFrame.Load(Path.Combine(outDir, name + ".bin")) is { } g) g.SavePgm(Path.Combine(outDir, name + ".pgm"));
                }
            }
        }
    }
}

/// <summary>Tool: COZMO_FRAMESET_DETECT=dir runs the live detection order on every fixture-format frame there and prints the result.</summary>
public class FrameSetDetectTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void Detect()
    {
        string? dir = Environment.GetEnvironmentVariable("COZMO_FRAMESET_DETECT");
        if (string.IsNullOrEmpty(dir)) return;
        foreach (var file in Directory.GetFiles(dir, "*.bin").OrderBy(f => f))
        {
            var gray = FrameSetFrame.Load(file); if (gray is null) continue;
            var det = new MarkerDetector(); var img = VisionSystem.SelectMarkerImage(gray);
            var markers = det.Detect(img, 1);
            if (VisionSystem.C2MarkerPlainRetry(det, gray, img, markers, 1, () => true, out _) is { } r) markers = r;
            long sum = 0; foreach (var p in gray.Pixels) sum += p;
            output.WriteLine($"{Path.GetFileName(file)} mean={sum / gray.Pixels.Length} {string.Join(" ", markers.Select(m => $"{m.Code}@({m.Center.X:F0},{m.Center.Y:F0})"))}");
        }
    }
}

/// <summary>Loads a fixture frame: a camera payload named *-t{stamp}-res{r}-enc{e}.bin, or a grayscale still *.gray.gz with its size in the name.</summary>
public static class FrameSetFrame
{
    public static GrayImage? Load(string path)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(".gray.gz", StringComparison.Ordinal))
        {
            var sz = System.Text.RegularExpressions.Regex.Match(name, @"-(\d+)x(\d+)\.gray\.gz$");
            using var gz = new System.IO.Compression.GZipStream(File.OpenRead(path), System.IO.Compression.CompressionMode.Decompress);
            using var ms = new MemoryStream(); gz.CopyTo(ms);
            return new GrayImage(int.Parse(sz.Groups[1].Value), int.Parse(sz.Groups[2].Value), ms.ToArray());
        }
        var m = System.Text.RegularExpressions.Regex.Match(name, @"-t(\d+)-res(\d+)-enc(\d+)\.bin$");
        if (!m.Success) return null;
        byte res = byte.Parse(m.Groups[2].Value), enc = byte.Parse(m.Groups[3].Value);
        var bytes = File.ReadAllBytes(path);
        var (w, h) = CameraResolutions.Size(res); int jw = enc == 9 ? w / 2 : w;
        var frame = new CameraFrame { ImageId = 1, Timestamp = uint.Parse(m.Groups[1].Value), Width = w, Height = h, Encoding = enc, JpegWidth = jw, RawPayload = bytes, Jpeg = MiniJpeg.ToJpeg(bytes, jw, h, enc) };
        return frame.TryDecodeGray(out var gray, out _) ? gray : null;
    }
}
