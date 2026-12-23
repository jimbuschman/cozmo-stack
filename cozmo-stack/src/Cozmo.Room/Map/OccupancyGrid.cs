namespace Cozmo.Room.Map;

public enum CellState : byte { Unknown, Free, Occupied, Drop }

/// <summary>What an observation says about a spot, and how strongly.</summary>
public enum Evidence : byte
{
    /// <summary>The engine's memory map says clear (seen floor, no obstacle).</summary>
    SeenFree,
    /// <summary>He drove over it.</summary>
    DroveOver,
    /// <summary>The engine's memory map says an obstacle or a visual edge is there.</summary>
    SeenObstacle,
    /// <summary>He bumped, stalled or was blocked there: certain.</summary>
    Contact,
    /// <summary>His cliff sensor fired there.</summary>
    Cliff,
}

/// <summary>
/// The room grid: 20 mm cells in the room frame, sparse. Each cell holds log-odds of being occupied, a
/// last-seen time, how often it was seen and how often it flipped between free and occupied. Readers see a
/// decayed value: cells drift back toward unknown over hours; cells seen many times without flipping are
/// static and decay over days; cells that flip are movable things and fade in minutes.
/// Write only while localized: the caller enforces that (writing while unsure is what corrupts maps).
/// Thread-safe.
/// </summary>
public sealed class OccupancyGrid
{
    public const double CellMm = 20;
    internal const float MaxLo = 4f, MinLo = -4f;
    internal const float OccupiedLo = 0.8f, FreeLo = -0.8f;
    internal static readonly TimeSpan FreshLife = TimeSpan.FromHours(6), StaticLife = TimeSpan.FromDays(7), MovableLife = TimeSpan.FromMinutes(20);
    internal const int StaticSeen = 20;

    private struct Cell
    {
        public float Lo; public long LastSeenTicks; public ushort Seen; public byte Flips; public bool Drop; public sbyte LastSign;
    }

    private readonly object _gate = new();
    private readonly Dictionary<(int, int), Cell> _cells = new();
    public int Revision { get; private set; }

    public static (int I, int J) Index(double x, double y) => ((int)Math.Floor(x / CellMm), (int)Math.Floor(y / CellMm));
    public static (double X, double Y) Centre(int i, int j) => ((i + 0.5) * CellMm, (j + 0.5) * CellMm);

    public int Count { get { lock (_gate) return _cells.Count; } }

    public void Observe(double x, double y, Evidence e, DateTimeOffset at)
    {
        var (i, j) = Index(x, y);
        lock (_gate) { ObserveLocked(i, j, e, at); Revision++; }
    }

    public void ObserveCells(IEnumerable<(int I, int J)> cells, Evidence e, DateTimeOffset at)
    {
        lock (_gate) { foreach (var (i, j) in cells) ObserveLocked(i, j, e, at); Revision++; }
    }

    /// <summary>Every cell whose centre lies inside the axis-aligned box (room mm).</summary>
    public static IEnumerable<(int I, int J)> CellsInBox(double minX, double minY, double maxX, double maxY)
    {
        var (i0, j0) = Index(minX, minY); var (i1, j1) = Index(maxX, maxY);
        for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
            {
                var c = Centre(i, j);
                if (c.X >= minX && c.X <= maxX && c.Y >= minY && c.Y <= maxY) yield return (i, j);
            }
    }

    /// <summary>Cells under a rotated rectangle (his footprint): centre pose, length along heading, width across.</summary>
    public static IEnumerable<(int I, int J)> CellsInFootprint(Pose2 p, double length, double width, double forwardOffset = 0)
    {
        double r = Math.Sqrt(length * length + width * width) / 2 + Math.Abs(forwardOffset);
        var inv = p.Inverse();
        foreach (var c in CellsInBox(p.X - r, p.Y - r, p.X + r, p.Y + r))
        {
            var (cx, cy) = Centre(c.I, c.J);
            var q = inv.Compose(new Pose2(cx, cy, 0));
            if (Math.Abs(q.X - forwardOffset) <= length / 2 && Math.Abs(q.Y) <= width / 2) yield return c;
        }
    }

    private void ObserveLocked(int i, int j, Evidence e, DateTimeOffset at)
    {
        _cells.TryGetValue((i, j), out var c);
        // Engine-map evidence is re-read many times: blend toward a target so repeats converge instead of piling up.
        // Contacts and cliffs are direct, certain events.
        switch (e)
        {
            case Evidence.SeenFree: c.Lo = c.Drop ? c.Lo : Blend(c.Lo, -2f, 0.3f); break;
            case Evidence.DroveOver: c.Lo = Blend(c.Lo, -3f, 0.6f); c.Drop = false; break;
            case Evidence.SeenObstacle: c.Lo = Blend(c.Lo, 2f, 0.3f); break;
            case Evidence.Contact: c.Lo = Math.Max(c.Lo, 3.5f); break;
            case Evidence.Cliff: c.Lo = MaxLo; c.Drop = true; break;
        }
        c.Lo = Math.Clamp(c.Lo, MinLo, MaxLo);
        sbyte sign = c.Lo > OccupiedLo ? (sbyte)1 : c.Lo < FreeLo ? (sbyte)-1 : (sbyte)0;
        if (sign != 0 && c.LastSign != 0 && sign != c.LastSign && c.Flips < 255) c.Flips++;
        if (sign != 0) c.LastSign = sign;
        c.LastSeenTicks = at.UtcTicks;
        if (c.Seen < ushort.MaxValue) c.Seen++;
        _cells[(i, j)] = c;
    }

    private static float Blend(float lo, float target, float rate) => lo + rate * (target - lo);

    public bool IsStatic(int i, int j) { lock (_gate) return _cells.TryGetValue((i, j), out var c) && c.Seen >= StaticSeen && c.Flips == 0; }

    /// <summary>Decayed log-odds at a time.</summary>
    public float Value(int i, int j, DateTimeOffset now)
    {
        lock (_gate) return _cells.TryGetValue((i, j), out var c) ? Decayed(c, now) : 0f;
    }

    public CellState State(int i, int j, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_cells.TryGetValue((i, j), out var c)) return CellState.Unknown;
            float v = Decayed(c, now);
            if (v > OccupiedLo) return c.Drop ? CellState.Drop : CellState.Occupied;
            return v < FreeLo ? CellState.Free : CellState.Unknown;
        }
    }

    /// <summary>Age of the last observation, or null if never seen.</summary>
    public TimeSpan? Age(int i, int j, DateTimeOffset now)
    {
        lock (_gate) return _cells.TryGetValue((i, j), out var c) ? now - new DateTimeOffset(c.LastSeenTicks, TimeSpan.Zero) : null;
    }

    private static float Decayed(Cell c, DateTimeOffset now)
    {
        var life = c.Drop ? StaticLife : c.Flips > 0 ? MovableLife : c.Seen >= StaticSeen ? StaticLife : FreshLife;
        double age = Math.Max(0, (now.UtcTicks - c.LastSeenTicks) / (double)TimeSpan.TicksPerSecond);
        return (float)(c.Lo * Math.Exp(-age / life.TotalSeconds));
    }

    /// <summary>A consistent copy of every cell's state for planning.</summary>
    public GridSnapshot Snapshot(DateTimeOffset now)
    {
        lock (_gate)
        {
            var states = new Dictionary<(int, int), (CellState State, double AgeS, bool Static)>(_cells.Count);
            foreach (var (k, c) in _cells)
            {
                float v = Decayed(c, now);
                var s = v > OccupiedLo ? (c.Drop ? CellState.Drop : CellState.Occupied) : v < FreeLo ? CellState.Free : CellState.Unknown;
                states[k] = (s, (now.UtcTicks - c.LastSeenTicks) / (double)TimeSpan.TicksPerSecond, c.Seen >= StaticSeen && c.Flips == 0);
            }
            return new GridSnapshot(states, now);
        }
    }

    public void Clear() { lock (_gate) { _cells.Clear(); Revision++; } }

    public static string PathFor(string filesPath, uint serial) => Path.Combine(filesPath, "room", $"{serial:X8}.grid.bin");
    private const int Magic = 0x47524431; // "GRD1"

    public void Save(string path)
    {
        KeyValuePair<(int, int), Cell>[] all;
        lock (_gate) all = _cells.ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var w = new BinaryWriter(File.Create(temp)))
            {
                w.Write(Magic); w.Write(all.Length);
                foreach (var (k, c) in all)
                { w.Write(k.Item1); w.Write(k.Item2); w.Write(c.Lo); w.Write(c.LastSeenTicks); w.Write(c.Seen); w.Write(c.Flips); w.Write(c.Drop); w.Write(c.LastSign); }
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Load(string path)
    {
        var cells = new Dictionary<(int, int), Cell>();
        using (var r = new BinaryReader(File.OpenRead(path)))
        {
            if (r.ReadInt32() != Magic) throw new InvalidDataException($"{path} is not a grid file");
            int n = r.ReadInt32();
            for (int x = 0; x < n; x++)
            {
                var k = (r.ReadInt32(), r.ReadInt32());
                cells[k] = new Cell { Lo = r.ReadSingle(), LastSeenTicks = r.ReadInt64(), Seen = r.ReadUInt16(), Flips = r.ReadByte(), Drop = r.ReadBoolean(), LastSign = r.ReadSByte() };
            }
        }
        lock (_gate) { _cells.Clear(); foreach (var (k, c) in cells) _cells[k] = c; Revision++; }
    }
}

/// <summary>An immutable view of the grid at one time.</summary>
public sealed class GridSnapshot(Dictionary<(int, int), (CellState State, double AgeS, bool Static)> cells, DateTimeOffset at)
{
    public DateTimeOffset At { get; } = at;
    public CellState this[int i, int j] => cells.TryGetValue((i, j), out var c) ? c.State : CellState.Unknown;
    public double? AgeS(int i, int j) => cells.TryGetValue((i, j), out var c) ? c.AgeS : null;
    public bool Static(int i, int j) => cells.TryGetValue((i, j), out var c) && c.Static;
    public IEnumerable<((int I, int J) Cell, CellState State, double AgeS)> Known =>
        cells.Where(kv => kv.Value.State != CellState.Unknown).Select(kv => (kv.Key, kv.Value.State, kv.Value.AgeS));
    public int Count => cells.Count;

    /// <summary>A copy with these cells blocked.</summary>
    public GridSnapshot WithOccupied(IEnumerable<(int, int)> blocked)
    {
        var copy = new Dictionary<(int, int), (CellState, double, bool)>(cells);
        foreach (var c in blocked) copy[c] = (CellState.Occupied, 0, false);
        return new GridSnapshot(copy, At);
    }
}
