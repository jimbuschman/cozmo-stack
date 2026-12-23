using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Room;
using Cozmo.Room.Vision;
using Cozmo.Room.Map;

namespace Cozmo.Conformance;

/// <summary>
/// <c>room --replay &lt;frames.jsonl&gt; --keyframes &lt;file&gt; [--cut-bottom 0.25] [--out file.csv]</c>: feeds the still camera
/// frames of a recorded LLM session through the room's lost-robot keyframe matching, offline. For every match it
/// prints the room-from-odometry transform it implies. Within one odometry frame the true transform is fixed, so
/// correct matches cluster and wrong ones scatter: this measures how trustworthy matches are by floor-point count
/// (relocalize in clutter, robot session 2026-12-14). Keyframes are the current saved ones, so views added later in
/// the same session can make the replay look better than the robot had it.
/// </summary>
internal static class RoomReplay
{
    internal sealed record Match(uint FrameIndex, uint Origin, int Keyframe, int Inliers, double RmsMm, Pose2 Robot, Pose2 Measured)
    {
        public Pose2 Transform => Measured.Compose(Robot.Inverse());
    }

    /// <summary>
    /// room --slam &lt;frames.jsonl&gt;: replays a recorded session through the room localizer and pose-graph map from an
    /// empty map, as the bridge would have run it live (state ticks, and still frames through the bridge's gate), and
    /// reports how long he was localized, uncertain and lost, how far he drove in each, and what the map grew to.
    /// Robot sessions 2026-12-15: the check that the graph map keeps him placed on real floor and real light.
    /// </summary>
    private static int Slam(string log, bool stack = true, bool trace = false, double untilSeconds = double.MaxValue, double minBrightness = 0, string? startMap = null, string? trail = null, bool vision = true, double turnScale = RoomLocalizer.MeasuredTurnScale)
    {
        RoomLocalization? prevState = null; double sinceFixMm = 0, sinceFixRad = 0; string lastOutcome = ""; double lastFixT = 0;
        var recent = new Queue<string>();
        uint? firstTs = null; bool done = false;
        using var robot = CozmoRobot.CreateOffline();
        var stacker = new FrameStack();
        double meanSum = 0; int meanN = 0; RobotState? last0 = null; long epoch = 0;
        robot.Message += m => { if (m is Cozmo.Protocol.DefaultCameraParams d) stacker.Gamma = (byte[])d.Field4.Clone(); };
        var l = new RoomLocalizer { TurnScale = turnScale }; var store = new KeyframeStore(); var v = new RoomVision(l, store);
        // --start-map <folder>/<serial>: begin from a saved room map (json, keyframes, graph), as the bridge does.
        if (startMap is not null)
        {
            var dir = Path.GetDirectoryName(startMap)!; string name = Path.GetFileName(startMap);
            if (RoomFile.Load(Path.Combine(dir, name + ".json"), Convert.ToUInt32(name, 16)) is not { } room) { Console.WriteLine($"no room at {startMap}"); return 1; }
            l.Restore(room); store.Load(Path.Combine(dir, name + ".keyframes.bin")); l.LoadGraph(Path.Combine(dir, name + ".graph.bin"));
            Console.WriteLine($"starting from {store.Count} views, graph {l.GraphNodes} nodes / {l.GraphEdges} edges");
        }
        // --trail <file.csv>: where he believed he was, each second and at every accepted correction, next to the engine's own
        // pose, so the error can be worked back from the next docking.
        using var trailOut = trail is null ? null : new StreamWriter(trail);
        trailOut?.WriteLine("t,origin,frame,ex,ey,eth,rx,ry,rth,sp,sy,state,on,note");
        double trailNext = 0; double nowT = 0;
        void Trail(string note)
        {
            if (trailOut is null || last0 is not { } q) return;
            var c = l.Current;
            trailOut.WriteLine(FormattableString.Invariant($"{nowT:F1},{q.PoseOriginId},{q.PoseFrameId},{q.Pose.X:F0},{q.Pose.Y:F0},{q.Pose.Angle:F4},{c?.Pose.X:F0},{c?.Pose.Y:F0},{c?.Pose.Theta:F4},{c?.SigmaPos:F0},{c?.SigmaYaw:F3},{l.Snapshot().State},{(((RobotStatusFlag)q.Status).HasFlag(RobotStatusFlag.IsOnCharger) ? 1 : 0)},\"{note.Replace('"', ' ')}\""));
        }
        l.Evidence += e => { if (e.Kind is not ("visual-disagrees" or "closure-hint" or "map-rejects")) Trail($"{e.Kind}{(e.Accepted ? "" : " (refused)")}: {e.Detail}"); };
        double seatErr = 0; bool wasOn = false; double lastParked = double.NegativeInfinity;
        var honest = new List<(double Err, double Sigma, double Drove)>(); double droveSinceSeat = 0;
        var t0 = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        RobotState? last = null; uint stillSince = 0, lastUsed = 0; bool stillNow = false;
        var time = new Dictionary<RoomLocalization, double>(); var dist = new Dictionary<RoomLocalization, double>();
        var counts = new Dictionary<string, int>();
        int frames = 0, views = 0, dark = 0;
        void Count(string k) => counts[k] = counts.GetValueOrDefault(k) + 1;
        if (trace) l.Evidence += e => { if (e.Kind is not ("visual" or "visual-fix")) { recent.Enqueue($"{e.Kind}{(e.Accepted ? "" : " (refused)")}: {e.Detail}"); while (recent.Count > 4) recent.Dequeue(); } };
        l.Evidence += e => { if (e.Kind is "segment-joined" or "map-dropped" or "map-rejects" or "floating" or "on-charger" or "lost-after-pickup" || e.Kind.EndsWith("-rejoin")) Count(e.Kind + (e.Accepted ? "" : " (refused)")); };
        // Back on the charger he knows where he is: how far this moves him is the error he had built up.
        l.Evidence += e => { if (e.Kind == "on-charger") Console.WriteLine($"  on-charger{(e.Accepted ? "" : " (refused)")}: {e.Detail}"); };
        robot.Message += m =>
        {
            if (m is not RobotState s || done) return;
            firstTs ??= s.Timestamp;
            if ((s.Timestamp - firstTs.Value) / 1000.0 > untilSeconds) { done = true; return; }
            // A dropped and restored connection starts the pose frames again at 0; the bridge sees a new engine robot.
            if (last is { } pr && (s.PoseFrameId < pr.PoseFrameId || s.PoseOriginId < pr.PoseOriginId)) { epoch++; Console.WriteLine(FormattableString.Invariant($"  reconnected at {(s.Timestamp - firstTs.Value) / 1000.0:F0} s")); }
            nowT = (s.Timestamp - firstTs.Value) / 1000.0; last0 = s;
            var st = (RobotStatusFlag)s.Status;
            bool still = !st.HasFlag(RobotStatusFlag.AreWheelsMoving) && st.HasFlag(RobotStatusFlag.HeadInPos) && !st.HasFlag(RobotStatusFlag.IsPickedUp)
                && Math.Abs(s.LwheelSpeedMmps) < 1 && Math.Abs(s.RwheelSpeedMmps) < 1;
            if (still && !stillNow) stillSince = s.Timestamp;
            if (!still) stacker.Reset();
            if (trace && last is { } q0 && s.PoseOriginId == q0.PoseOriginId)
            {
                sinceFixMm += Math.Sqrt(Math.Pow(s.Pose.X - q0.Pose.X, 2) + Math.Pow(s.Pose.Y - q0.Pose.Y, 2));
                sinceFixRad += Math.Abs(Math.IEEERemainder(s.Pose.Angle - q0.Pose.Angle, 2 * Math.PI));
            }
            if (trace)
            {
                var now = l.Snapshot().State;
                double t = (s.Timestamp - (firstTs ?? s.Timestamp)) / 1000.0;
                if (prevState is { } ps && ps != now)
                {
                    Console.WriteLine($"{t,6:F0} s  {ps} -> {now}   since last fix: {sinceFixMm:F0} mm, {sinceFixRad * 180 / Math.PI:F0} deg, {t - lastFixT:F0} s; last frame: {lastOutcome}");
                    foreach (var r in recent) Console.WriteLine($"          {r}");
                    recent.Clear();
                }
                prevState = now;
            }
            bool onCharger = st.HasFlag(RobotStatusFlag.IsOnCharger);
            if (last is { } dp && s.PoseOriginId == dp.PoseOriginId) droveSinceSeat += Math.Sqrt(Math.Pow(s.Pose.X - dp.Pose.X, 2) + Math.Pow(s.Pose.Y - dp.Pose.Y, 2));
            if (onCharger && !wasOn && droveSinceSeat > 300)
            {
                var (cur, at) = (l.Current, (s.Timestamp - firstTs.Value) / 1000.0);
                if (cur is { } c) { seatErr = c.Pose.DistanceTo(new Pose2(30, 0, Math.PI)); honest.Add((seatErr, c.SigmaPos, droveSinceSeat)); }
                Console.WriteLine(FormattableString.Invariant($"  DOCKED at {at:F0} s after {droveSinceSeat / 10:F0} cm: ") + (cur is null ? "lost" : FormattableString.Invariant($"off by {seatErr:F0} mm, believed within {cur.Value.SigmaPos:F0} mm ({l.Snapshot().State})")));
            }
            if (onCharger) droveSinceSeat = 0;
            wasOn = onCharger;
            if (last is { } p)
            {
                var state = l.Snapshot().State;
                time[state] = time.GetValueOrDefault(state) + (s.Timestamp - p.Timestamp) / 1000.0;
                if (s.PoseOriginId == p.PoseOriginId) dist[state] = dist.GetValueOrDefault(state) + Math.Sqrt(Math.Pow(s.Pose.X - p.Pose.X, 2) + Math.Pow(s.Pose.Y - p.Pose.Y, 2));
            }
            stillNow = still; last = s;
            l.Tick(new RobotTick(t0.AddMilliseconds(s.Timestamp), s.PoseOriginId, new Pose2(s.Pose.X, s.Pose.Y, s.Pose.Angle),
                !st.HasFlag(RobotStatusFlag.IsPickedUp), st.HasFlag(RobotStatusFlag.IsOnCharger), st.HasFlag(RobotStatusFlag.AreWheelsMoving), epoch));
            if (nowT >= trailNext) { trailNext = nowT + 1; Trail(""); }
        };
        robot.Camera.FrameReceived += f =>
        {
            if (!vision || done || last is not { } s || !stillNow || s.Timestamp - stillSince < 300) return;
            if (stacker.Count == 0 && f.Timestamp - lastUsed < 400) return;
            if (wasOn && f.Timestamp - lastUsed < 20000) return;   // parked: nothing to learn
            if (!f.TryDecodeGray(out var gray, out _) || gray is null) return;
            var frame = new GrayFrame(gray.Width, gray.Height, gray.Pixels);
            // The bridge's darkness cutoff, on the frame as it came (before any stacking).
            if (FrameStack.Mean(frame) < minBrightness) { dark++; return; }
            if (stack) { if (stacker.Add(frame) is not { } view) return; frame = view; }
            lastUsed = f.Timestamp;
            meanSum += FrameStack.Mean(frame); meanN++;
            var feats = Features.Extract(frame, CameraIntrinsics.CozmoDefault(gray.Width, gray.Height));
            var step = v.Process(t0.AddMilliseconds(s.Timestamp), s.PoseOriginId, new Pose2(s.Pose.X, s.Pose.Y, s.Pose.Angle), s.HeadAngle, feats);
            frames++; if (step.KeyframeAdded is not null) views++;
            Count("frame: " + (step.Outcome.Split(';')[0].StartsWith("lost") ? "lost" : step.Outcome.Split(';')[0]));
            lastOutcome = step.Outcome.Length > 90 ? step.Outcome[..90] : step.Outcome;
            if (step.Outcome.StartsWith("pose fix") || step.Outcome.StartsWith("heading fix")) { sinceFixMm = 0; sinceFixRad = 0; lastFixT = (s.Timestamp - (firstTs ?? s.Timestamp)) / 1000.0; }
        };
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); // a live session is still open
        while (!done && reader.ReadLine() is { } line)
        {
            if (!line.Contains("\"outbound\":false")) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.GetProperty("rawBase64").GetString() is { } b64) robot.Transport.ProcessIncoming(Convert.FromBase64String(b64));
            }
            catch (Exception e) when (e is FormatException or InvalidDataException or JsonException) { }
        }
        if (honest.Count > 0)
            Console.WriteLine(FormattableString.Invariant($"  at {honest.Count} docks: median error {honest.Select(h => h.Err).Order().ElementAt(honest.Count / 2):F0} mm, worst {honest.Max(h => h.Err):F0} mm; within twice what he believed {honest.Count(h => h.Err <= 2 * h.Sigma)}/{honest.Count}"));
        double total = time.Values.Sum();
        Console.WriteLine($"stacking {(stack ? "on" : "off")}, mean brightness of the views used {(meanN > 0 ? meanSum / meanN : 0):F0}");
        Console.WriteLine($"{frames} still frames used, {dark} skipped as too dark (under {minBrightness:F0}), {views} views saved, graph {l.GraphNodes} nodes / {l.GraphEdges} edges, {l.FloatingIds().Count} floating at the end");
        foreach (var st in new[] { RoomLocalization.Localized, RoomLocalization.Uncertain, RoomLocalization.Lost })
            Console.WriteLine(FormattableString.Invariant($"  {st,-10} {time.GetValueOrDefault(st),7:F0} s ({100 * time.GetValueOrDefault(st) / Math.Max(total, 1),3:F0}%)  drove {dist.GetValueOrDefault(st) / 10,6:F0} cm"));
        foreach (var (k, n) in counts.OrderBy(kv => kv.Key)) Console.WriteLine($"  {k}: {n}");
        var far = store.All().Where(kf => !l.IsFloating(kf.Id)).Select(kf => kf.RoomPose.DistanceTo(Pose2.Identity)).DefaultIfEmpty(0).Max();
        Console.WriteLine(FormattableString.Invariant($"  farthest view from the charger: {far / 10:F0} cm"));
        return 0;
    }

    /// <summary>
    /// room --frontiers &lt;grid.bin&gt; --at x,y[;x,y...]: draws the saved room grid round each spot (charger frame) and
    /// lists the frontiers explore-room would find from there.
    /// </summary>
    private static int Frontiers(string gridPath, string[] a)
    {
        var grid = new OccupancyGrid(); grid.Load(gridPath);
        var g = grid.Snapshot(DateTimeOffset.UtcNow);
        Console.WriteLine($"{g.Known.Count()} known cells: " + string.Join(", ", g.Known.GroupBy(k => k.State).Select(x => $"{x.Key} {x.Count()}")));
        foreach (var spot in (Arg(a, "--at") ?? "30,0").Split(';'))
        {
            var xy = spot.Split(',').Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var pose = new Pose2(xy[0], xy[1], Math.PI);
            var start = OccupancyGrid.Index(pose.X, pose.Y);
            var cm = new RoomPlanner.CostMap(g, UnknownPolicy.Avoid, start);
            var fs = RoomPlanner.Frontiers(g, pose, new Pose2(0, 0, 0));
            Console.WriteLine($"\nfrom ({pose.X:F0},{pose.Y:F0}): {fs.Count} frontier(s)");
            foreach (var f in fs.Take(8)) Console.WriteLine($"  at ({f.Centroid.X:F0},{f.Centroid.Y:F0})  size {f.Size}, path {f.PathCost:F0} mm, openness {f.Openness:F2}, score {RoomPlanner.Score(f):F0}");
            // x grows up the page, y to the left (charger frame seen from above, the charger at the centre's origin)
            for (int i = start.I + 20; i >= start.I - 20; i--)
            {
                var row = new System.Text.StringBuilder();
                for (int j = start.J + 30; j >= start.J - 30; j--)
                {
                    char ch = (i, j) == start ? '@' : (i, j) == OccupancyGrid.Index(0, 0) ? 'C' : g[i, j] switch
                    {
                        CellState.Free => cm.Blocked(i, j) ? ':' : '.', CellState.Occupied => '#', CellState.Drop => 'v', _ => ' ',
                    };
                    row.Append(ch);
                }
                Console.WriteLine("  |" + row + "|");
            }
        }
        Console.WriteLine("legend: . free  : free but too close to something  # blocked  v drop  (blank) unknown  @ him  C charger");
        return 0;
    }

    /// <summary>
    /// room --brightness &lt;frames.jsonl&gt; [--seconds 30]: each camera frame's mean brightness over the session's first
    /// seconds (2026-12-15: is the exposure the engine sends actually used by the camera?).
    /// </summary>
    private static int Brightness(string log, string? secondsArg)
    {
        double seconds = double.TryParse(secondsArg, System.Globalization.CultureInfo.InvariantCulture, out var sec) ? sec : 30;
        using var robot = CozmoRobot.CreateOffline();
        double? first = null; int shown = 0; double atMs = 0;
        robot.Message += m => { if (m is Cozmo.Protocol.DefaultCameraParams d) Console.WriteLine($"DefaultCameraParams maxGain {d.Field0} gain {d.Field1} exp [{d.Field2},{d.Field3}] gamma [{string.Join(",", d.Field4)}]"); };
        robot.Camera.FrameReceived += f =>
        {
            if (!f.TryDecodeGray(out var g, out _) || g is null) return;
            first ??= f.Timestamp;
            double t = (f.Timestamp - first.Value) / 1000.0;
            if (t > seconds || shown++ % 3 != 0) return;
            Console.WriteLine($"{atMs,9:F0} ms  frame {f.ImageId}  mean {FrameStack.Mean(new GrayFrame(g.Width, g.Height, g.Pixels)),6:F1}");
        };
        foreach (var line in File.ReadLines(log))
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.GetProperty("rawBase64").GetString() is not { } b64) continue;
            atMs = r.GetProperty("atMs").GetDouble();
            var raw = Convert.FromBase64String(b64);
            if (r.GetProperty("outbound").GetBoolean())
            {
                // SetCameraParams {f32 gain, u16 exposure, bool}: look for the gain bytes followed by an exposure.
                foreach (float gn in new[] { 3.984375f, 3.6f, 2.0f })
                {
                    var gb = BitConverter.GetBytes(gn);
                    for (int i = 0; i + 6 < raw.Length; i++)
                        if (raw[i] == gb[0] && raw[i + 1] == gb[1] && raw[i + 2] == gb[2] && raw[i + 3] == gb[3])
                            Console.WriteLine($"{atMs,9:F0} ms  SENT camera params gain {gn} exposure {BitConverter.ToUInt16(raw, i + 4)} ms auto {raw[i + 6]}");
                }
                continue;
            }
            try { robot.Transport.ProcessIncoming(raw); } catch (Exception e) when (e is FormatException or InvalidDataException) { }
        }
        return 0;
    }

    public static int Run(string[] a)
    {
        if (Arg(a, "--frontiers") is { } gridPath) return Frontiers(gridPath, a);
        if (Arg(a, "--slam") is { } slamLog) return Slam(slamLog, !a.Contains("--no-stack") && !a.Contains("--trace"), a.Contains("--trace"),
            double.TryParse(Arg(a, "--until"), System.Globalization.CultureInfo.InvariantCulture, out var until) ? until : double.MaxValue,
            double.TryParse(Arg(a, "--min-brightness"), System.Globalization.CultureInfo.InvariantCulture, out var minB) ? minB : 0, Arg(a, "--start-map"), Arg(a, "--trail"), !a.Contains("--no-vision"),
            double.TryParse(Arg(a, "--turn-scale"), System.Globalization.CultureInfo.InvariantCulture, out var ts) ? ts : RoomLocalizer.MeasuredTurnScale);
        if (Arg(a, "--brightness") is { } brightLog) return Brightness(brightLog, Arg(a, "--seconds"));
        string? log = Arg(a, "--replay"), kfPath = Arg(a, "--keyframes"), outPath = Arg(a, "--out");
        double cut = double.TryParse(Arg(a, "--cut-bottom"), System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : 0;
        if (log is null || kfPath is null) { Console.WriteLine("room --replay <frames.jsonl> --keyframes <file> [--cut-bottom 0.25] [--out file.csv]"); return 1; }
        var keyframes = new KeyframeStore(); keyframes.Load(kfPath);
        Console.WriteLine($"{keyframes.Count} keyframes from {kfPath}");

        using var robot = CozmoRobot.CreateOffline();
        RobotState? last = null; uint stillSince = 0, segment = 0; bool stillNow = false;
        var frames = new List<(CameraFrame F, RobotState S, uint Seg)>();
        robot.Message += m =>
        {
            if (m is not RobotState s) return;
            var st = (RobotStatusFlag)s.Status;
            bool still = !st.HasFlag(RobotStatusFlag.AreWheelsMoving) && st.HasFlag(RobotStatusFlag.HeadInPos) && !st.HasFlag(RobotStatusFlag.IsPickedUp)
                && Math.Abs(s.LwheelSpeedMmps) < 1 && Math.Abs(s.RwheelSpeedMmps) < 1;
            if (still && !stillNow) stillSince = s.Timestamp;
            // A jump between two state ticks (about 30 ms) is the engine re-setting his pose, not driving.
            if (last is { } p && (Math.Abs(s.Pose.X - p.Pose.X) + Math.Abs(s.Pose.Y - p.Pose.Y) > 25 ||
                Math.Abs(Pose2.Wrap(s.Pose.Angle - p.Pose.Angle)) > 0.2 || s.PoseFrameId != p.PoseFrameId || s.PoseOriginId != p.PoseOriginId)) segment++;
            stillNow = still; last = s;
        };
        uint lastUsed = 0;
        // --save <dir> --from <robot ms> --to <robot ms>: every camera frame in that window as PGM, named by robot time.
        string? saveDir = Arg(a, "--save");
        uint from = uint.TryParse(Arg(a, "--from"), out var fr) ? fr : 0, to = uint.TryParse(Arg(a, "--to"), out var tt) ? tt : uint.MaxValue;
        if (saveDir is not null)
        {
            Directory.CreateDirectory(saveDir);
            robot.Camera.FrameReceived += f =>
            {
                if (f.Timestamp < from || f.Timestamp > to || !f.TryDecodeGray(out var g, out _) || g is null) return;
                g.SavePgm(Path.Combine(saveDir, $"t{f.Timestamp}.pgm"));
            };
        }
        robot.Camera.FrameReceived += f =>
        {
            // The bridge's gate: still for 300 ms, at most one frame every 400 ms.
            if (last is not { } s || !stillNow || s.Timestamp - stillSince < 300 || f.Timestamp - lastUsed < 400) return;
            lastUsed = f.Timestamp; frames.Add((f, s, segment));
        };
        int lines = 0;
        foreach (var line in File.ReadLines(log))
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.GetProperty("outbound").GetBoolean() || r.GetProperty("rawBase64").GetString() is not { } b64) continue;
            try { robot.Transport.ProcessIncoming(Convert.FromBase64String(b64)); } catch (Exception e) when (e is FormatException or InvalidDataException) { }
            lines++;
        }
        Console.WriteLine($"{lines} inbound datagrams, {frames.Count} still frames");
        if (saveDir is not null) { Console.WriteLine($"frames saved to {saveDir}"); return 0; }

        var matches = new List<Match>();
        var k = CameraIntrinsics.CozmoDefault();
        uint n = 0;
        foreach (var (f, s, seg) in frames)
        {
            n++;
            if (!f.TryDecodeGray(out var gray, out _) || gray is null) continue;
            var feats = Features.Extract(new GrayFrame(gray.Width, gray.Height, gray.Pixels), CameraIntrinsics.CozmoDefault(gray.Width, gray.Height));
            if (cut > 0 && s.HeadAngle < -0.15) feats = feats.Where(x => x.Py < gray.Height * (1 - cut)).ToArray();
            if (feats.Length < KeyframeStore.MinFeatures) continue;
            var pose = new Pose2(s.Pose.X, s.Pose.Y, s.Pose.Angle);
            foreach (var kf in keyframes.All())
            {
                if (Math.Abs(kf.HeadAngle - s.HeadAngle) > 0.3) continue;
                if (VisualCompass.Floor(kf.Features, kf.HeadAngle, feats, s.HeadAngle) is { } fl)
                    matches.Add(new(n, seg, kf.Id, fl.Inliers, fl.RmsMm, pose, kf.RoomPose.Compose(fl.Relative)));
            }
        }
        Console.WriteLine($"{matches.Count} keyframe matches in {matches.Select(m => m.FrameIndex).Distinct().Count()} frames");
        Report(matches);
        if (outPath is not null)
            File.WriteAllLines(outPath, matches.Select(m => FormattableString.Invariant(
                $"{m.FrameIndex},{m.Origin},{m.Keyframe},{m.Inliers},{m.RmsMm:F1},{m.Robot.X:F0},{m.Robot.Y:F0},{m.Robot.Theta:F3},{m.Transform.X:F0},{m.Transform.Y:F0},{m.Transform.Theta:F3}"))
                .Prepend("frame,origin,keyframe,inliers,rmsMm,robotX,robotY,robotTheta,tX,tY,tTheta"));
        return 0;
    }

    /// <summary>
    /// Per odometry frame, the consensus transform is the one most matches agree with (30 mm / 8 deg, the rejoin gate).
    /// A match "agrees" when it lies within that gate of the consensus, measured at the robot's own spot.
    /// </summary>
    internal static void Report(IReadOnlyList<Match> matches)
    {
        var buckets = new SortedDictionary<int, (int All, int Good)>();
        foreach (var group in matches.GroupBy(m => m.Origin))
        {
            var list = group.ToList();
            if (list.Count < 4) continue;
            Match? best = null; int bestVotes = -1;
            foreach (var m in list)
            {
                int votes = list.Count(o => Agrees(m.Transform, o.Transform, o.Robot));
                if (votes > bestVotes) { bestVotes = votes; best = m; }
            }
            Console.WriteLine($"odometry segment {group.Key}: {list.Count} matches, consensus held by {bestVotes} (transform {best!.Transform.X:F0},{best.Transform.Y:F0},{best.Transform.Theta * 180 / Math.PI:F0} deg)");
            foreach (var m in list)
            {
                int b = m.Inliers < 10 ? 8 : m.Inliers < 15 ? 10 : m.Inliers < 20 ? 15 : m.Inliers < 30 ? 20 : 30;
                var (all, good) = buckets.GetValueOrDefault(b);
                buckets[b] = (all + 1, good + (Agrees(best.Transform, m.Transform, m.Robot) ? 1 : 0));
            }
        }
        foreach (var (b, (all, good)) in buckets)
            Console.WriteLine($"  {b,2}+ floor points: {good}/{all} agree with the consensus ({100.0 * good / Math.Max(1, all):F0}%)");
    }

    internal static bool Agrees(Pose2 t1, Pose2 t2, Pose2 robot)
    {
        var a = t1.Compose(robot); var b = t2.Compose(robot);
        return a.DistanceTo(b) <= 30 && a.HeadingTo(b) <= 8 * Math.PI / 180;
    }

    private static string? Arg(string[] a, string name) { int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
}
