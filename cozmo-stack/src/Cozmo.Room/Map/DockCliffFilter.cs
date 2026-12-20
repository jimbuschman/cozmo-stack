namespace Cozmo.Room.Map;

/// <summary>
/// Cliff readings while docking are the charger ramp under him, not drops (robot session 2026-12-16: nose-up and ramp-lip
/// readings during failed docks were mapped as permanent drops and walled off the charger). Only the spots read while a
/// dock was in progress, or just after, are left out of the map; a real drop beside a charger is still mapped.
/// </summary>
public sealed class DockCliffFilter
{
    public static readonly TimeSpan After = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private readonly HashSet<(int I, int J)> _cells = new();
    private int _depth;
    private DateTimeOffset _endedAt = DateTimeOffset.MinValue;

    public void Begin() { lock (_gate) _depth++; }
    public void End(DateTimeOffset now) { lock (_gate) { _depth = Math.Max(0, _depth - 1); _endedAt = now; } }
    public bool Docking(DateTimeOffset now) { lock (_gate) return _depth > 0 || now - _endedAt < After; }

    /// <summary>A cliff reading over these cells: true (and remembered) when it is the ramp while docking.</summary>
    public bool TakeIfDocking(IEnumerable<(int I, int J)> cells, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!(_depth > 0 || now - _endedAt < After)) return false;
            foreach (var c in cells) _cells.Add(c);
            return true;
        }
    }

    /// <summary>Drop cells from the engine's map, less the spots read while docking.</summary>
    public void RemoveRampCells(HashSet<(int I, int J)> drop) { lock (_gate) if (_cells.Count > 0) drop.ExceptWith(_cells); }
}
