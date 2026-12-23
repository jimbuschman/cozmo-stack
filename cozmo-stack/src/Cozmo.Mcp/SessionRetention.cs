using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cozmo.Mcp;

/// <summary>
/// Keeps the raw session journals under a size cap: oldest first, raw files only, so every session keeps its stack log and
/// result. On 2026-12-22 the disk was down to 2 GB with 72 GB of sessions, 30 GB of them one bridge left running.
/// Only sessions whose result.json says "trim-raw" are touched. Those recorded before this existed never are (recorded-replay
/// tests read some of them), and a file named KEEP in a session exempts it.
/// </summary>
internal static class SessionRetention
{
    internal const long DefaultCapBytes = 25L * 1024 * 1024 * 1024;
    internal const string Property = "retention", TrimRaw = "trim-raw", KeepName = "KEEP";
    private static readonly string[] RawNames = ["frames.jsonl", "messages.jsonl", "events.jsonl"];
    private static readonly Regex SessionName = new(@"^\d{8}-\d{6}-LLM-SESSION$", RegexOptions.CultureInvariant);
    private static readonly EnumerationOptions NoLinks = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>Trims under <paramref name="root"/>, never <paramref name="current"/>. Returns the sessions trimmed.</summary>
    internal static List<string> Trim(string root, string current, long capBytes = DefaultCapBytes)
    {
        var trimmed = new List<string>();
        if (!Directory.Exists(root)) return trimmed;
        var sessions = new DirectoryInfo(root).GetDirectories()
            .Where(d => SessionName.IsMatch(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint) && MayTrim(d.FullName))
            .Select(d => (Dir: d, Raw: RawFiles(d)))
            .OrderByDescending(s => s.Dir.Name, StringComparer.Ordinal).ToList();
        long kept = 0;
        foreach (var (dir, raw) in sessions)
        {
            long size = raw.Sum(f => f.Length);
            bool isCurrent = string.Equals(dir.FullName, Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase);
            if (isCurrent || kept + size <= capBytes) { kept += size; continue; }
            if (size == 0) continue;
            try
            {
                // A session another bridge still writes is open without delete sharing: the first delete fails and it is left alone.
                foreach (var file in raw) file.Delete();
                trimmed.Add(dir.Name);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kept += size; }
        }
        return trimmed;
    }

    private static FileInfo[] RawFiles(DirectoryInfo dir) =>
        dir.GetFiles("*.jsonl", NoLinks).Where(f => RawNames.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).ToArray();

    private static bool MayTrim(string session)
    {
        if (File.Exists(Path.Combine(session, KeepName))) return false;
        try
        {
            return JsonNode.Parse(File.ReadAllText(Path.Combine(session, "result.json"))) is JsonObject result
                && result[Property] is JsonValue v && v.TryGetValue(out string? mode) && mode == TrimRaw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }
}
