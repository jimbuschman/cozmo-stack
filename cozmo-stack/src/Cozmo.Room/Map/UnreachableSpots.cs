using System.Text.Json;

namespace Cozmo.Room.Map;

/// <summary>
/// Edges of his map he set out for and could not reach, kept between sessions (room frame). Robot runs 2026-12-23: every
/// session began at the dock with an empty list, chose the same gaps beside and behind it, and bumped until he was stopped.
/// Forgotten after <see cref="Remember"/>: rooms get tidied.
/// </summary>
public sealed class UnreachableSpots
{
    public static readonly TimeSpan Remember = TimeSpan.FromDays(2);
    public sealed record Spot(double X, double Y, DateTimeOffset At);
    private readonly object _gate = new();
    private List<Spot> _spots = new();

    public static string PathFor(string gridPath) => Path.ChangeExtension(gridPath, null).Replace(".grid", "") + ".unreachable.json";

    public IReadOnlyList<Spot> At(DateTimeOffset now) { lock (_gate) return _spots.Where(s => now - s.At < Remember).ToArray(); }

    public void Add(double x, double y, DateTimeOffset now)
    {
        lock (_gate) { _spots.RemoveAll(s => now - s.At >= Remember || (Math.Abs(s.X - x) < 60 && Math.Abs(s.Y - y) < 60)); _spots.Add(new(x, y, now)); }
    }

    public void Load(string path)
    {
        List<Spot>? read = null;
        try { if (File.Exists(path)) read = JsonSerializer.Deserialize<List<Spot>>(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        lock (_gate) _spots = read ?? new();
    }

    public void Save(string path)
    {
        string json; lock (_gate) json = JsonSerializer.Serialize(_spots);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }
}
