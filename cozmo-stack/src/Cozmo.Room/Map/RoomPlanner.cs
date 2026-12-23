namespace Cozmo.Room.Map;

public enum UnknownPolicy { Avoid, AllowCostly }

public sealed record PlannedPath(IReadOnlyList<Pose2> Legs, double LengthMm, double Cost, int UnknownCells);

public sealed record Frontier(int Id, (double X, double Y) Centroid, int Size, Pose2 ViewPose, double PathCost, double DistanceFromHomeMm, bool Stale, double Openness = 1);

/// <summary>
/// A* over the room grid. Obstacles are inflated by his half-width plus a margin (drops by more); unknown cells
/// are either avoided or allowed at a high cost. The path is cut into straight legs of at most
/// <see cref="MaxLegMm"/> that each go to the engine's own go-to-pose, so its path follower and safety
/// reactions stay in charge. Frontiers are free cells next to unknown ones (plus long-unseen free areas),
/// clustered, each with a reachable viewing pose that looks into the unknown rather than driving into it.
/// </summary>
public static class RoomPlanner
{
    public const double RobotRadiusMm = 40, MarginMm = 20, DropMarginMm = 60, MaxLegMm = 400;
    public const double UnknownCost = 6, NearObstacleCost = 3, EscapeCost = 10;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(2);

    private static readonly (int Di, int Dj, double Cost)[] Steps =
        [(1, 0, 1), (-1, 0, 1), (0, 1, 1), (0, -1, 1), (1, 1, Math.Sqrt(2)), (1, -1, Math.Sqrt(2)), (-1, 1, Math.Sqrt(2)), (-1, -1, Math.Sqrt(2))];

    /// <summary>Per-cell traversal: blocked, or a cost multiplier (1 = clear free floor).</summary>
    public sealed class CostMap
    {
        private readonly GridSnapshot _g;
        private readonly HashSet<(int, int)> _blocked = new();
        private readonly HashSet<(int, int)> _near = new();
        private readonly HashSet<(int, int)> _escape = new();
        public UnknownPolicy Policy { get; }
        public (int MinI, int MinJ, int MaxI, int MaxJ) Bounds { get; private set; }

        public CostMap(GridSnapshot g, UnknownPolicy policy, (int, int)? keepClear = null)
        {
            _g = g; Policy = policy;
            int r = (int)Math.Ceiling((RobotRadiusMm + MarginMm) / OccupancyGrid.CellMm);
            int rd = (int)Math.Ceiling((RobotRadiusMm + DropMarginMm) / OccupancyGrid.CellMm);
            int minI = int.MaxValue, minJ = int.MaxValue, maxI = int.MinValue, maxJ = int.MinValue;
            foreach (var (cell, state, _) in g.Known)
            {
                minI = Math.Min(minI, cell.I); minJ = Math.Min(minJ, cell.J); maxI = Math.Max(maxI, cell.I); maxJ = Math.Max(maxJ, cell.J);
                if (state is not (CellState.Occupied or CellState.Drop)) continue;
                int rr = state == CellState.Drop ? rd : r;
                for (int di = -rr - 1; di <= rr + 1; di++)
                    for (int dj = -rr - 1; dj <= rr + 1; dj++)
                    {
                        double d = Math.Sqrt(di * di + dj * dj);
                        if (d <= rr) _blocked.Add((cell.I + di, cell.J + dj));
                        else if (d <= rr + 1.5) _near.Add((cell.I + di, cell.J + dj));
                    }
            }
            // He is where he is: never let inflation wall him in. Robot trials 2026-12-17: a bump put an obstacle at his
            // nose, its margin covered every cell around him, and go-home found "no way there" after 0 mm. Within one
            // margin of where he stands, cells blocked only by margin (not obstacles or drops themselves) stay passable
            // at a high cost, so he can back or turn away from what he touched but never plan into it.
            if (keepClear is (int, int) k)
            {
                _blocked.Remove(k);
                for (int di = -r; di <= r; di++)
                    for (int dj = -r; dj <= r; dj++)
                    {
                        var c = (k.Item1 + di, k.Item2 + dj);
                        if (Math.Sqrt(di * di + dj * dj) > r || !_blocked.Contains(c) || g[c.Item1, c.Item2] is CellState.Occupied or CellState.Drop) continue;
                        _blocked.Remove(c); _escape.Add(c);
                    }
            }
            Bounds = minI == int.MaxValue ? (int.MaxValue / 2, int.MaxValue / 2, int.MinValue / 2, int.MinValue / 2) : (minI - 25, minJ - 25, maxI + 25, maxJ + 25);
            if (keepClear is { } kc) Include(kc);
        }

        /// <summary>Grow the search area to include a cell (start, goal) with a margin.</summary>
        public void Include((int I, int J) c) => Bounds = (Math.Min(Bounds.MinI, c.I - 25), Math.Min(Bounds.MinJ, c.J - 25),
            Math.Max(Bounds.MaxI, c.I + 25), Math.Max(Bounds.MaxJ, c.J + 25));

        public bool Blocked(int i, int j) => _blocked.Contains((i, j)) || (Policy == UnknownPolicy.Avoid && _g[i, j] == CellState.Unknown);
        public double Cost(int i, int j) =>
            Blocked(i, j) ? double.PositiveInfinity : (_g[i, j] == CellState.Unknown ? UnknownCost : 1) *
            (_escape.Contains((i, j)) ? EscapeCost : _near.Contains((i, j)) ? NearObstacleCost : 1);
        public bool Unknown(int i, int j) => _g[i, j] == CellState.Unknown;
        public bool InBounds(int i, int j) => i >= Bounds.MinI && i <= Bounds.MaxI && j >= Bounds.MinJ && j <= Bounds.MaxJ;
    }

    public static PlannedPath? Plan(GridSnapshot g, Pose2 from, (double X, double Y) to, double? finalHeading = null,
        UnknownPolicy policy = UnknownPolicy.AllowCostly)
    {
        var start = OccupancyGrid.Index(from.X, from.Y);
        var goal = OccupancyGrid.Index(to.X, to.Y);
        var cm = new CostMap(g, policy, start);
        cm.Include(goal);
        if (cm.Blocked(goal.I, goal.J)) return null;
        var cells = AStar(cm, start, goal);
        if (cells is null) return null;
        int unknown = cells.Count(c => cm.Unknown(c.I, c.J));
        double cost = 0;
        for (int k = 1; k < cells.Count; k++) cost += cm.Cost(cells[k].I, cells[k].J) * Dist(cells[k - 1], cells[k]);
        var legs = Legs(cm, from, cells, to, finalHeading);
        double len = 0; var prev = from;
        foreach (var l in legs) { len += prev.DistanceTo(l); prev = l; }
        return new(legs, len, cost, unknown);
    }

    private static double Dist((int I, int J) a, (int I, int J) b) => Math.Sqrt((a.I - b.I) * (a.I - b.I) + (a.J - b.J) * (a.J - b.J));

    private static List<(int I, int J)>? AStar(CostMap cm, (int I, int J) start, (int I, int J) goal)
    {
        var open = new PriorityQueue<(int, int), double>();
        var g = new Dictionary<(int, int), double> { [start] = 0 };
        var came = new Dictionary<(int, int), (int, int)>();
        open.Enqueue(start, Dist(start, goal));
        int expanded = 0;
        while (open.TryDequeue(out var cur, out _))
        {
            if (cur == goal) break;
            if (++expanded > 400_000) return null;
            double gc = g[cur];
            foreach (var (di, dj, sc) in Steps)
            {
                var n = (cur.Item1 + di, cur.Item2 + dj);
                if (!cm.InBounds(n.Item1, n.Item2) && n != goal) continue;
                double c = cm.Cost(n.Item1, n.Item2);
                if (double.IsInfinity(c)) continue;
                // No corner cutting past blocked cells.
                if (di != 0 && dj != 0 && (cm.Blocked(cur.Item1 + di, cur.Item2) || cm.Blocked(cur.Item1, cur.Item2 + dj))) continue;
                double ng = gc + sc * c;
                if (g.TryGetValue(n, out var old) && old <= ng) continue;
                g[n] = ng; came[n] = cur;
                open.Enqueue(n, ng + Dist(n, goal));
            }
        }
        if (!g.ContainsKey(goal)) return null;
        var path = new List<(int, int)> { goal };
        while (path[^1] != start) path.Add(came[path[^1]]);
        path.Reverse();
        return path;
    }

    /// <summary>Line-of-sight shortcutting into legs no longer than MaxLegMm, never across blocked or (newly) unknown cells.</summary>
    private static List<Pose2> Legs(CostMap cm, Pose2 from, List<(int I, int J)> cells, (double X, double Y) to, double? finalHeading)
    {
        var pts = new List<(double X, double Y)>();
        int a = 0;
        while (a < cells.Count - 1)
        {
            int b = cells.Count - 1;
            while (b > a + 1 && !(Clear(cm, cells[a], cells[b]) && Len(cells[a], cells[b]) <= MaxLegMm)) b--;
            pts.Add(b == cells.Count - 1 ? to : OccupancyGrid.Centre(cells[b].I, cells[b].J));
            a = b;
        }
        if (pts.Count == 0) pts.Add(to);
        var legs = new List<Pose2>();
        var prev = (from.X, from.Y);
        for (int k = 0; k < pts.Count; k++)
        {
            var p = pts[k];
            double h = k == pts.Count - 1 && finalHeading is { } fh ? fh : Math.Atan2(p.Y - prev.Y, p.X - prev.X);
            legs.Add(new(p.X, p.Y, h));
            prev = p;
        }
        return legs;
    }

    private static double Len((int I, int J) a, (int I, int J) b) => Dist(a, b) * OccupancyGrid.CellMm;

    private static bool Clear(CostMap cm, (int I, int J) a, (int I, int J) b)
    {
        bool unknownA = cm.Unknown(a.I, a.J);
        int n = (int)Math.Ceiling(Dist(a, b) * 2);
        for (int k = 0; k <= n; k++)
        {
            double t = n == 0 ? 0 : (double)k / n;
            int i = (int)Math.Round(a.I + t * (b.I - a.I)), j = (int)Math.Round(a.J + t * (b.J - a.J));
            if (cm.Blocked(i, j)) return false;
            if (!unknownA && cm.Unknown(i, j) && (i, j) != b) return false; // shortcuts never add unknown ground
        }
        return true;
    }

    /// <summary>Path cost from his cell to every reachable cell (Dijkstra), for scoring many goals at once.</summary>
    public static Dictionary<(int, int), double> CostsFrom(CostMap cm, (int I, int J) start, double maxCost = 2000)
    {
        var dist = new Dictionary<(int, int), double> { [start] = 0 };
        var open = new PriorityQueue<(int, int), double>();
        open.Enqueue(start, 0);
        while (open.TryDequeue(out var cur, out double d))
        {
            if (d > dist[cur] || d > maxCost) continue;
            foreach (var (di, dj, sc) in Steps)
            {
                var n = (cur.Item1 + di, cur.Item2 + dj);
                if (!cm.InBounds(n.Item1, n.Item2) || cm.Unknown(n.Item1, n.Item2)) continue; // reach over known floor only
                double c = cm.Cost(n.Item1, n.Item2);
                if (double.IsInfinity(c)) continue;
                if (di != 0 && dj != 0 && (cm.Blocked(cur.Item1 + di, cur.Item2) || cm.Blocked(cur.Item1, cur.Item2 + dj))) continue;
                double nd = d + sc * c;
                if (dist.TryGetValue(n, out var old) && old <= nd) continue;
                dist[n] = nd; open.Enqueue(n, nd);
            }
        }
        return dist;
    }

    /// <summary>
    /// Frontiers: known-free cells beside unknown ones, and free cells not seen for <see cref="StaleAfter"/>.
    /// Only clusters with a viewing cell reachable over known-free floor are returned; the view pose stands
    /// back from the edge and faces into the unknown.
    /// </summary>
    public static IReadOnlyList<Frontier> Frontiers(GridSnapshot g, Pose2 robot, Pose2? home, int minSize = 4, double viewBackMm = 120)
    {
        var start = OccupancyGrid.Index(robot.X, robot.Y);
        var cm = new CostMap(g, UnknownPolicy.Avoid, start);
        var reach = CostsFrom(cm, start);
        var edge = new HashSet<(int, int)>(); var stale = new HashSet<(int, int)>();
        foreach (var (cell, state, age) in g.Known)
        {
            if (state != CellState.Free) continue;
            bool beside = false;
            foreach (var (di, dj, _) in Steps.Take(4)) if (g[cell.I + di, cell.J + dj] == CellState.Unknown) { beside = true; break; }
            if (beside) edge.Add(cell);
            else if (age > StaleAfter.TotalSeconds) stale.Add(cell);
        }
        // Robot session 2026-12-15 (living-room floor): the outline of a blob of known floor is all edge, so it joined
        // into one cluster whose centre was the middle of the blob, where he already stood; explore went there and
        // stopped ("no more edges"). Edge cells now join only neighbours facing the same way (one of 8 sectors).
        int Facing((int I, int J) c)
        {
            int ux = 0, uy = 0;
            foreach (var (di, dj, _) in Steps.Take(4)) if (g[c.I + di, c.J + dj] == CellState.Unknown) { ux += di; uy += dj; }
            if (ux == 0 && uy == 0) return -1;
            return (int)Math.Round(Math.Atan2(uy, ux) / (Math.PI / 4) + 8) % 8;
        }
        var result = new List<Frontier>();
        int id = 1;
        foreach (var (set, isStale) in new[] { (edge, false), (stale, true) })
        {
            var seen = new HashSet<(int, int)>();
            foreach (var seed in set)
            {
                if (!seen.Add(seed)) continue;
                int facing = isStale ? -1 : Facing(seed);
                var cluster = new List<(int I, int J)> { seed };
                var q = new Queue<(int, int)>(); q.Enqueue(seed);
                while (q.TryDequeue(out var c))
                    foreach (var (di, dj, _) in Steps)
                    {
                        var n = (c.Item1 + di, c.Item2 + dj);
                        if (!set.Contains(n) || seen.Contains(n)) continue;
                        if (!isStale) { int f = Facing(n); if (f != facing && f != -1 && facing != -1 && Math.Min((f - facing + 8) % 8, (facing - f + 8) % 8) > 0) continue; }
                        seen.Add(n); cluster.Add(n); q.Enqueue(n);
                    }
                if (cluster.Count < minSize) continue;
                double cx = cluster.Average(c => OccupancyGrid.Centre(c.I, c.J).X), cy = cluster.Average(c => OccupancyGrid.Centre(c.I, c.J).Y);
                // Unknown side: average direction from the cluster's cells to their unknown neighbours.
                double ux = 0, uy = 0;
                foreach (var c in cluster)
                    foreach (var (di, dj, _) in Steps.Take(4))
                        if (g[c.I + di, c.J + dj] == CellState.Unknown) { ux += di; uy += dj; }
                if (isStale || (ux == 0 && uy == 0)) { ux = cx - robot.X; uy = cy - robot.Y; }
                double norm = Math.Sqrt(ux * ux + uy * uy); ux /= norm; uy /= norm;
                // Stand back from the edge, on known floor he can reach, facing the unknown.
                (int, int)? best = null; double bestCost = double.PositiveInfinity;
                for (double back = viewBackMm; back <= viewBackMm + 200 && best is null; back += 40)
                {
                    var target = OccupancyGrid.Index(cx - ux * back, cy - uy * back);
                    for (int di = -3; di <= 3; di++)
                        for (int dj = -3; dj <= 3; dj++)
                            if (reach.TryGetValue((target.I + di, target.J + dj), out var c) && c < bestCost) { bestCost = c; best = (target.I + di, target.J + dj); }
                }
                if (best is not { } v) continue;
                var vc = OccupancyGrid.Centre(v.Item1, v.Item2);
                var view = new Pose2(vc.X, vc.Y, Math.Atan2(cy - vc.Y, cx - vc.X));
                double homeDist = home is { } h ? Math.Sqrt((cx - h.X) * (cx - h.X) + (cy - h.Y) * (cy - h.Y)) : 0;
                result.Add(new(id++, (cx, cy), cluster.Count, view, bestCost * OccupancyGrid.CellMm, homeDist, isStale, Openness(g, cm, v, OccupancyGrid.Index(cx, cy))));
            }
        }
        return result.OrderBy(f => Score(f)).ToArray();
    }

    /// <summary>How much of the floor round a spot he can stand on, 0 to 1: a gap between boxes is low, open floor near 1.</summary>
    private static double Openness(GridSnapshot g, CostMap cm, (int I, int J) c, (int I, int J) edge)
    {
        int r = (int)(OpenRadiusMm / OccupancyGrid.CellMm), all = 0, open = 0, shut = 0;
        for (int di = -r; di <= r; di++)
            for (int dj = -r; dj <= r; dj++)
            {
                if (di * di + dj * dj > r * r) continue;
                all++;
                if (g[c.I + di, c.J + dj] == CellState.Free && !cm.Blocked(c.I + di, c.J + dj)) open++;
                if (cm.Blocked(edge.I + di, edge.J + dj)) shut++;   // where he is headed: half of it is unknown, so count what is in the way
            }
        return Math.Min((double)open / all, 1 - (double)shut / all);
    }

    public const double OpenRadiusMm = 160, CrampedCostMm = 1500;

    /// <summary>Lower is better: travel cost and distance from home, against how much there is to see. A cramped spot costs as
    /// much as a long drive (robot runs 2026-12-23: the nearest edges were the gaps round his dock, and he bumped about in
    /// them with a room of open floor in front of him).</summary>
    public static double Score(Frontier f) => 0.5 * f.PathCost + 0.3 * f.DistanceFromHomeMm + CrampedCostMm * (1 - f.Openness)
        - 60 * Math.Sqrt(f.Size) * (f.Stale ? 0.5 : 1);
}
