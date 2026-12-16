namespace Cozmo.Room.Graph;

/// <summary>A relative-pose constraint: node <see cref="To"/> seen from node <see cref="From"/> is <see cref="Z"/>.</summary>
public sealed record GraphEdge(int From, int To, Pose2 Z, double SigmaPosMm, double SigmaYawRad, string Kind);

/// <summary>
/// A 2-D pose graph, the back end of graph SLAM (the structure RTAB-Map and ORB-SLAM use; Grisetti et al.,
/// "A Tutorial on Graph-Based SLAM", 2010). Nodes are robot poses in the room frame; edges are odometry between
/// consecutive views, visual matches between views (loop closures) and charger sightings to the fixed anchor.
/// <see cref="Optimize"/> moves every node so all constraints agree as well as they can, so recognising one place
/// corrects the whole path that led there, not only where he is now. A Huber loss lets a wrong match be outvoted
/// instead of bending the map. Nodes not connected to a fixed node float: their component keeps its shape and is
/// held in place by its first node until a constraint joins it to the anchor.
/// Not thread-safe: the owner locks.
/// </summary>
public sealed class PoseGraph
{
    public const int Anchor = 0; // the charger: the room frame's origin, never moved

    private readonly Dictionary<int, Pose2> _nodes = new() { [Anchor] = Pose2.Identity };
    private readonly HashSet<int> _fixed = [Anchor];
    private readonly List<GraphEdge> _edges = new();

    public IReadOnlyDictionary<int, Pose2> Nodes => _nodes;
    public IReadOnlyList<GraphEdge> Edges => _edges;
    public bool Contains(int id) => _nodes.ContainsKey(id);
    public Pose2 this[int id] => _nodes[id];

    public void AddNode(int id, Pose2 guess) { if (id == Anchor) throw new ArgumentException("node 0 is the anchor"); _nodes[id] = guess; }
    public void SetNode(int id, Pose2 pose) { if (id != Anchor) _nodes[id] = pose; }

    public void RemoveNode(int id)
    {
        if (id == Anchor) return;
        _nodes.Remove(id);
        _edges.RemoveAll(e => e.From == id || e.To == id);
    }

    public void AddEdge(GraphEdge e)
    {
        if (!_nodes.ContainsKey(e.From) || !_nodes.ContainsKey(e.To) || e.From == e.To) throw new ArgumentException($"edge {e.From}->{e.To} needs two existing nodes");
        _edges.Add(e);
    }

    /// <summary>
    /// Add, or replace an edge of the same kind between the same two nodes (a view matched again from where he
    /// already stands is the same constraint, not new evidence: replay of 2026-12-15 run 25 piled up 9948 edges on 114
    /// nodes while he sat still). Returns the edge now in the graph.
    /// </summary>
    public GraphEdge AddOrReplaceEdge(GraphEdge e)
    {
        int i = _edges.FindIndex(x => x.From == e.From && x.To == e.To && x.Kind == e.Kind);
        if (i < 0) { AddEdge(e); return e; }
        _edges[i] = e;
        return e;
    }

    public void Clear() { _nodes.Clear(); _nodes[Anchor] = Pose2.Identity; _edges.Clear(); }

    /// <summary>Nodes connected (through any edges) to <paramref name="id"/>, including it.</summary>
    public HashSet<int> Component(int id)
    {
        var seen = new HashSet<int>();
        if (!_nodes.ContainsKey(id)) return seen;
        var adj = Adjacency();
        var stack = new Stack<int>(); stack.Push(id); seen.Add(id);
        while (stack.Count > 0)
            foreach (var (n, _) in adj.GetValueOrDefault(stack.Pop(), []))
                if (seen.Add(n)) stack.Push(n);
        return seen;
    }

    public bool Anchored(int id) => Component(id).Contains(Anchor);

    /// <summary>The measured pose of b seen from a, under the current estimates.</summary>
    public Pose2 Relative(int a, int b) => _nodes[a].Inverse().Compose(_nodes[b]);

    /// <summary>
    /// Error of one edge against the current estimates, in sigmas (Mahalanobis length). Big values after
    /// <see cref="Optimize"/> mean the edge disagrees with the rest of the map.
    /// </summary>
    public double Residual(GraphEdge e)
    {
        var err = Error(e, _nodes[e.From], _nodes[e.To]);
        return Math.Sqrt(err.X * err.X / Sq(e.SigmaPosMm) + err.Y * err.Y / Sq(e.SigmaPosMm) + err.Theta * err.Theta / Sq(e.SigmaYawRad));
    }

    /// <summary>
    /// Gauss-Newton with a Huber loss (k sigmas). Each step solves the sparse normal equations by block-Jacobi
    /// preconditioned conjugate gradients, which suits a few hundred nodes. Each floating component is held by its
    /// lowest node id (gauge). Returns the number of iterations run.
    /// </summary>
    public int Optimize(int maxIterations = 20, double huberK = 3.0, double stopStep = 1e-3)
    {
        var free = _nodes.Keys.Where(k => !_fixed.Contains(k)).ToList();
        if (free.Count == 0 || _edges.Count == 0) return 0;
        // Gauge: one held node per component without a fixed node.
        var held = new HashSet<int>(_fixed);
        var seen = new HashSet<int>();
        foreach (var n in _nodes.Keys.OrderBy(k => k))
        {
            if (seen.Contains(n)) continue;
            var comp = Component(n);
            seen.UnionWith(comp);
            if (!comp.Overlaps(_fixed)) held.Add(comp.Min());
        }
        free.RemoveAll(held.Contains);
        if (free.Count == 0) return 0;
        var index = new Dictionary<int, int>();
        for (int i = 0; i < free.Count; i++) index[free[i]] = i;
        int n3 = free.Count;

        int it = 0;
        for (; it < maxIterations; it++)
        {
            var H = new Dictionary<(int, int), double[]>(); // 3x3 blocks, row-major
            var b = new double[n3 * 3];
            foreach (var e in _edges)
            {
                var xi = _nodes[e.From]; var xj = _nodes[e.To];
                var err = Error(e, xi, xj);
                double[] ev = [err.X, err.Y, err.Theta];
                double[] info = [1 / Sq(e.SigmaPosMm), 1 / Sq(e.SigmaPosMm), 1 / Sq(e.SigmaYawRad)];
                double m = Math.Sqrt(ev[0] * ev[0] * info[0] + ev[1] * ev[1] * info[1] + ev[2] * ev[2] * info[2]);
                double w = m <= huberK ? 1 : huberK / m;
                Jacobians(e, xi, xj, out var A, out var B);
                bool fi = index.TryGetValue(e.From, out int ii), fj = index.TryGetValue(e.To, out int jj);
                if (fi) { AddBlock(H, ii, ii, A, A, info, w); AddGrad(b, ii, A, info, ev, w); }
                if (fj) { AddBlock(H, jj, jj, B, B, info, w); AddGrad(b, jj, B, info, ev, w); }
                if (fi && fj) { AddBlock(H, ii, jj, A, B, info, w); AddBlock(H, jj, ii, B, A, info, w); }
            }
            // Tiny damping keeps a weakly constrained node (one heading-only edge) solvable.
            for (int i = 0; i < n3; i++)
            {
                if (!H.TryGetValue((i, i), out var d)) H[(i, i)] = d = new double[9];
                d[0] += 1e-6; d[4] += 1e-6; d[8] += 1e-2;
            }
            var dx = SolveCg(H, b, n3);
            double step = 0;
            for (int i = 0; i < n3; i++)
            {
                int id = free[i];
                var p = _nodes[id];
                _nodes[id] = new Pose2(p.X + dx[3 * i], p.Y + dx[3 * i + 1], Pose2.Wrap(p.Theta + dx[3 * i + 2]));
                step = Math.Max(step, Math.Abs(dx[3 * i]) + Math.Abs(dx[3 * i + 1]) + 1000 * Math.Abs(dx[3 * i + 2]));
            }
            if (step < stopStep) { it++; break; }
        }
        return it;
    }

    /// <summary>
    /// Optimize, then drop the worst-fitting match (any edge but odometry) while one is off by more than
    /// <paramref name="limitSigmas"/>, re-optimizing each time: RTAB-Map's check that a loop closure fits the rest of the
    /// map before it is kept. Odometry is never dropped: it is what holds the path together. Returns the dropped edges.
    /// </summary>
    public List<GraphEdge> OptimizeRejecting(double limitSigmas = 5, int maxDrops = 10)
    {
        var dropped = new List<GraphEdge>();
        Optimize();
        for (int i = 0; i < maxDrops; i++)
        {
            GraphEdge? worst = null; double worstR = limitSigmas;
            foreach (var e in _edges)
            {
                if (e.Kind == "odometry") continue;
                double r = Residual(e);
                if (r > worstR) { worstR = r; worst = e; }
            }
            if (worst is null) break;
            _edges.Remove(worst); dropped.Add(worst);
            Optimize();
        }
        return dropped;
    }

    /// <summary>
    /// Approximate uncertainty of every node anchored to a fixed node: the cheapest chain of edges from the anchor,
    /// adding each edge's variance and the sideways error its length picks up from the heading uncertainty so far
    /// (Dijkstra on that cost). Conservative where loops exist (it ignores the averaging a loop gives). Floating nodes
    /// are absent.
    /// </summary>
    public Dictionary<int, (double SigmaPosMm, double SigmaYawRad)> Uncertainty()
    {
        var adj = Adjacency();
        // Heading first, over every edge (a compass match fixes heading even though it says nothing about position).
        var vy = Dijkstra(adj, e => true, (from, e) => Sq(e.SigmaYawRad));
        // Then position over edges that measure it, each adding the sideways error its length picks up from the
        // heading uncertainty at its start.
        var vp = Dijkstra(adj, e => e.SigmaPosMm < 1e4, (from, e) =>
        {
            double len = Math.Sqrt(e.Z.X * e.Z.X + e.Z.Y * e.Z.Y);
            return Sq(e.SigmaPosMm) + len * len * vy.GetValueOrDefault(from, double.PositiveInfinity);
        });
        var result = new Dictionary<int, (double, double)>();
        foreach (var (id, p) in vp)
            if (vy.TryGetValue(id, out var y)) result[id] = (Math.Sqrt(p), Math.Sqrt(y));
        return result;
    }

    private Dictionary<int, double> Dijkstra(Dictionary<int, List<(int Other, GraphEdge E)>> adj, Func<GraphEdge, bool> use, Func<int, GraphEdge, double> cost)
    {
        var best = new Dictionary<int, double>();
        var queue = new PriorityQueue<int, double>();
        foreach (var f in _fixed) { best[f] = 0; queue.Enqueue(f, 0); }
        while (queue.TryDequeue(out int n, out double c))
        {
            if (c > best[n]) continue;
            foreach (var (m, e) in adj.GetValueOrDefault(n, []))
            {
                if (!use(e)) continue;
                double nc = c + cost(n, e);
                if (!double.IsFinite(nc) || (best.TryGetValue(m, out var cur) && cur <= nc)) continue;
                best[m] = nc;
                queue.Enqueue(m, nc);
            }
        }
        return best;
    }

    // e = t2v(Z^-1 (Xi^-1 Xj))
    private static Pose2 Error(GraphEdge e, Pose2 xi, Pose2 xj)
    {
        var rel = xi.Inverse().Compose(xj);
        return e.Z.Inverse().Compose(rel);
    }

    private static void Jacobians(GraphEdge e, Pose2 xi, Pose2 xj, out double[] A, out double[] B)
    {
        double ci = Math.Cos(xi.Theta), si = Math.Sin(xi.Theta);
        double cz = Math.Cos(e.Z.Theta), sz = Math.Sin(e.Z.Theta);
        double dx = xj.X - xi.X, dy = xj.Y - xi.Y;
        // Rz^T Ri^T
        double r00 = cz * ci - sz * si, r01 = cz * si + sz * ci;
        double r10 = -sz * ci - cz * si, r11 = -sz * si + cz * ci;
        // Rz^T dRi^T/dtheta (tj - ti)
        double gx = -si * dx + ci * dy, gy = -ci * dx - si * dy;
        double d0 = cz * gx + sz * gy, d1 = -sz * gx + cz * gy;
        A = [-r00, -r01, d0, -r10, -r11, d1, 0, 0, -1];
        B = [r00, r01, 0, r10, r11, 0, 0, 0, 1];
    }

    private static void AddBlock(Dictionary<(int, int), double[]> H, int r, int c, double[] Jr, double[] Jc, double[] info, double w)
    {
        if (!H.TryGetValue((r, c), out var blk)) H[(r, c)] = blk = new double[9];
        for (int a = 0; a < 3; a++)
            for (int bb = 0; bb < 3; bb++)
            {
                double s = 0;
                for (int k = 0; k < 3; k++) s += Jr[3 * k + a] * info[k] * Jc[3 * k + bb];
                blk[3 * a + bb] += w * s;
            }
    }

    private static void AddGrad(double[] b, int r, double[] J, double[] info, double[] ev, double w)
    {
        for (int a = 0; a < 3; a++)
        {
            double s = 0;
            for (int k = 0; k < 3; k++) s += J[3 * k + a] * info[k] * ev[k];
            b[3 * r + a] += w * s;
        }
    }

    /// <summary>Solve H dx = -b (H symmetric positive definite, sparse 3x3 blocks).</summary>
    private static double[] SolveCg(Dictionary<(int, int), double[]> H, double[] b, int n)
    {
        int N = 3 * n;
        var rows = new List<(int C, double[] Blk)>[n];
        for (int i = 0; i < n; i++) rows[i] = new();
        foreach (var ((r, c), blk) in H) rows[r].Add((c, blk));
        var pre = new double[n][];
        for (int i = 0; i < n; i++) pre[i] = Inverse3(H[(i, i)]);

        double[] Mul(double[] v)
        {
            var o = new double[N];
            for (int r = 0; r < n; r++)
                foreach (var (c, blk) in rows[r])
                    for (int a = 0; a < 3; a++)
                        o[3 * r + a] += blk[3 * a] * v[3 * c] + blk[3 * a + 1] * v[3 * c + 1] + blk[3 * a + 2] * v[3 * c + 2];
            return o;
        }
        double[] Pre(double[] v)
        {
            var o = new double[N];
            for (int i = 0; i < n; i++)
                for (int a = 0; a < 3; a++)
                    o[3 * i + a] = pre[i][3 * a] * v[3 * i] + pre[i][3 * a + 1] * v[3 * i + 1] + pre[i][3 * a + 2] * v[3 * i + 2];
            return o;
        }
        var x = new double[N];
        var r0 = new double[N];
        for (int i = 0; i < N; i++) r0[i] = -b[i];
        var z = Pre(r0); var p = (double[])z.Clone();
        double rz = Dot(r0, z), norm0 = Math.Sqrt(Dot(r0, r0));
        if (norm0 == 0) return x;
        for (int k = 0; k < Math.Max(50, 2 * N); k++)
        {
            var Ap = Mul(p);
            double alpha = rz / Dot(p, Ap);
            for (int i = 0; i < N; i++) { x[i] += alpha * p[i]; r0[i] -= alpha * Ap[i]; }
            if (Math.Sqrt(Dot(r0, r0)) < 1e-10 * norm0) break;
            z = Pre(r0);
            double rz2 = Dot(r0, z);
            double beta = rz2 / rz; rz = rz2;
            for (int i = 0; i < N; i++) p[i] = z[i] + beta * p[i];
        }
        return x;
    }

    private static double[] Inverse3(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
        double det = a * A + b * B + c * C;
        if (Math.Abs(det) < 1e-300) return [1, 0, 0, 0, 1, 0, 0, 0, 1];
        return [A / det, -(b * i - c * h) / det, (b * f - c * e) / det,
                B / det, (a * i - c * g) / det, -(a * f - c * d) / det,
                C / det, -(a * h - b * g) / det, (a * e - b * d) / det];
    }

    private Dictionary<int, List<(int Other, GraphEdge E)>> Adjacency()
    {
        var adj = new Dictionary<int, List<(int, GraphEdge)>>();
        foreach (var e in _edges)
        {
            if (!adj.TryGetValue(e.From, out var a)) adj[e.From] = a = new();
            if (!adj.TryGetValue(e.To, out var b)) adj[e.To] = b = new();
            a.Add((e.To, e)); b.Add((e.From, e));
        }
        return adj;
    }

    private static double Dot(double[] a, double[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }
    private static double Sq(double v) => v * v;
}
