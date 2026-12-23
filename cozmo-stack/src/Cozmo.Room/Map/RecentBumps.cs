namespace Cozmo.Room.Map;

/// <summary>
/// What he ran into in the last few minutes, kept where his wheels place it (engine odometry), not where the room map does.
/// A bump goes into the room map only while he is sure where he is, and out on the floor he seldom is: over 2026-12-22/23
/// a handful of well over a hundred bumps were marked, and he planned straight back into the cat bed he had just met. How far
/// away something is from him stays right for minutes however unsure he is of the room, so it is laid over the map, through
/// where he stands now, whenever he plans.
/// </summary>
public sealed class RecentBumps
{
    public static readonly TimeSpan Remember = TimeSpan.FromMinutes(10);
    private sealed record Bump(uint Origin, Pose2 Engine, IReadOnlyList<(double X, double Y)> Body, DateTimeOffset At);
    private readonly object _gate = new();
    private readonly List<Bump> _bumps = new();

    /// <param name="engine">His engine pose once he had stopped.</param>
    /// <param name="body">Points of the thing he met, in his own frame (x ahead, y left).</param>
    public void Add(uint origin, Pose2 engine, IReadOnlyList<(double X, double Y)> body, DateTimeOffset at)
    {
        lock (_gate) { _bumps.RemoveAll(b => at - b.At >= Remember || b.Origin != origin); _bumps.Add(new(origin, engine, body, at)); }
    }

    public void Clear() { lock (_gate) _bumps.Clear(); }

    /// <summary>The map with the bumps on it, for a robot now at <paramref name="room"/> in the room and <paramref name="engine"/>
    /// by his wheels. Bumps from another odometry origin (he was picked up) are left out.</summary>
    public GridSnapshot Over(GridSnapshot map, Pose2 room, Pose2 engine, uint origin, DateTimeOffset now)
    {
        Bump[] live; lock (_gate) live = _bumps.Where(b => b.Origin == origin && now - b.At < Remember).ToArray();
        if (live.Length == 0) return map;
        var roomFromEngine = room.Compose(engine.Inverse());
        var cells = new HashSet<(int, int)>();
        foreach (var b in live)
        {
            var at = roomFromEngine.Compose(b.Engine);
            foreach (var (x, y) in b.Body) { var p = at.Compose(new Pose2(x, y, 0)); cells.Add(OccupancyGrid.Index(p.X, p.Y)); }
        }
        return map.WithOccupied(cells);
    }
}
