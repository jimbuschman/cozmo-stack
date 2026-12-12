using System.Collections.Concurrent;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

// C2:explore-roam (operator 2026-12-10: "roam is better than spinning in circles"; stock Hiking only studied edges
// within ~10 cm). Cozmo's engine has no open-space roaming, so this follows Vector's BehaviorExploring design
// (victor engine/aiComponent/behaviorComponent/behaviors/exploring/behaviorExploring.cpp and
// engine/utils/robotPointSamplerHelper.cpp; exploring.json). Read for design only; no code copied. Numbers:
//   search annulus 0..500 mm around the robot (minSearchRadius_m 0, maxSearchRadius_m 0.5); when at least
//   0.75*(0.5+2.0) m from the charger, 68.89..2000 mm around the charger instead (kChargerRadius_mm, maxChargerDistance_m 2.0);
//   point checks in Vector's order: within 2 m of the charger; RejectIfWouldCrossCliff (reject within 100 mm of a
//   remembered cliff's edge line, acceptance falling linearly to 600 mm); charger in view (goal behind the charger lip);
//   footprint checks: reject overlap with obstacles, cliffs and edges (kTypesToBlockSampling); accept a footprint
//   touching known ground with p 0.4 (pAcceptKnownAreas), so unknown ground is preferred;
//   50 samples, 2 accepted positions with 1+5 random headings each; one DriveToPose over all of them at 120 mm/s;
//   on arrival a look-around animation before or after a 45..140 degree turn at pi/2 rad/s;
//   up to 5 drive attempts, a +/-90 degree turn after a planning or traversal failure; ends when nothing samples.
// No straight-line check to the goal, as in Vector (operator, 2026-12-10: a forward-drive ray over the BlocksTheRobot
// mask rejected 39 of 50 desk samples on scattered camera edge cells). Cozmo's stock planner avoids only cubes
// (type-3 polygons, 0x004FDF18); remembered cliff strips are planner walls under C2:cliff-edge, and an edge not yet
// hit is caught by the cliff sensor.
// Left out: Vector's prox-sensor ExamineObstacle (Cozmo has no prox sensor), face referencing and searches, and
// charger re-referencing. The animation is Cozmo's shipped HikingLookAround (Vector's ExploringLookAround has no
// Cozmo counterpart). Cliff and pickup reactions stay on; on the robot the firmware cliff stop is the last guard.
public sealed partial class CozmoBridge
{
    internal const float RoamMinSearchMm = 0, RoamMaxSearchMm = 500, RoamMaxChargerDistanceMm = 2000, RoamChargerRadiusMm = 68.89f;
    internal const float RoamMinCliffMm = 100, RoamMaxCliffMm = 600, RoamAcceptKnown = 0.4f, RoamSpeedMmps = 120;
    internal const int RoamSampleSteps = 50, RoamPositions = 2, RoamExtraAngles = 5, RoamMaxDriveAttempts = 5;
    internal const float RoamMinScanRad = 45 * MathF.PI / 180, RoamMaxScanRad = 140 * MathF.PI / 180;

    internal readonly record struct RoamCliff(Vec2 Centre, Vec2 Normal);
    internal readonly record struct RoamGoal(float X, float Y, float Angle);
    internal sealed record RoamWorld(Vec2 Robot, Pose2? Charger, RoamCliff[] Cliffs,
        Func<Vec2[], Func<MemoryMapContentType, bool>, bool> Touches, Func<Vec2, bool>? Reachable = null,
        Func<Vec2, bool>? BumpInTheWay = null);
    internal readonly record struct Pose2(double X, double Y, double Heading);

    // Vector RejectIfWouldCrossCliff::operator() on the straight robot-to-sample line.
    internal static bool RoamCliffAccepts(Vec2 robot, Vec2 sample, RoamCliff[] cliffs, Random rng)
    {
        double accept = 1;
        foreach (var cliff in cliffs)
        {
            var n = cliff.Normal;
            if (n.Length < 1e-9) continue;
            var edge = new Vec2(-n.Y, n.X) * (1 / n.Length);
            var hit = MemoryMap.SegmentIntersection(robot, sample, cliff.Centre + edge * 10000, cliff.Centre - edge * 10000);
            if (hit is not { } at) continue;
            double d2 = Math.Pow((at - cliff.Centre).Length, 2);
            if (d2 < RoamMinCliffMm * RoamMinCliffMm) return false;
            double p = d2 > RoamMaxCliffMm * RoamMaxCliffMm ? 0
                : 1 - (d2 - RoamMinCliffMm * RoamMinCliffMm) / (RoamMaxCliffMm * RoamMaxCliffMm - RoamMinCliffMm * RoamMinCliffMm);
            accept -= p;
            if (accept <= 0) return false;
        }
        return !(accept <= 0 || accept < rng.NextDouble());
    }

    internal const float RoamReachCellMm = 20, RoamReachClearanceMm = 10, RoamReachRadiusMm = RoamMaxSearchMm + 100;

    // C2:edge-walls, our design: a flood fill from the robot over a 20 mm grid, blocked by map cells that block him
    // (seen edge runs, cliffs, obstacles) grown by 10 mm, so a goal past a seen edge (off a desk) is never picked. Cells
    // under him are not walls, as in the planner.
    internal static Func<Vec2, bool> RoamReachable(Vec2 robot, IReadOnlyList<Vec2[]> blocking)
    {
        int n = (int)MathF.Ceiling(RoamReachRadiusMm / RoamReachCellMm);
        int size = 2 * n + 1;
        var blocked = new bool[size, size];
        int Ix(double v, double o) => (int)Math.Floor((v - o) / RoamReachCellMm + 0.5) + n;
        foreach (var rect in blocking)
        {
            double minX = rect.Min(q => q.X) - RoamReachClearanceMm, maxX = rect.Max(q => q.X) + RoamReachClearanceMm;
            double minY = rect.Min(q => q.Y) - RoamReachClearanceMm, maxY = rect.Max(q => q.Y) + RoamReachClearanceMm;
            if (robot.X >= minX && robot.X <= maxX && robot.Y >= minY && robot.Y <= maxY) continue; // under him
            for (int i = Math.Max(0, Ix(minX, robot.X)); i <= Math.Min(size - 1, Ix(maxX, robot.X)); i++)
                for (int j = Math.Max(0, Ix(minY, robot.Y)); j <= Math.Min(size - 1, Ix(maxY, robot.Y)); j++)
                    blocked[i, j] = true;
        }
        var seen = new bool[size, size];
        var queue = new Queue<(int, int)>();
        seen[n, n] = true; queue.Enqueue((n, n));
        while (queue.Count > 0)
        {
            var (i, j) = queue.Dequeue();
            foreach (var (di, dj) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int a = i + di, b = j + dj;
                if (a < 0 || b < 0 || a >= size || b >= size || seen[a, b] || blocked[a, b]) continue;
                seen[a, b] = true; queue.Enqueue((a, b));
            }
        }
        return p =>
        {
            int i = Ix(p.X, robot.X), j = Ix(p.Y, robot.Y);
            return i >= 0 && j >= 0 && i < size && j < size && seen[i, j];
        };
    }

    // Vector SampleVisitLocations / SampleVisitLocationsOpenSpace.
    internal static List<RoamGoal> SampleRoamGoals(RoamWorld w, Random rng, out int tried, Dictionary<string, int>? rejected = null)
    {
        void Reject(string why) { if (rejected is not null) rejected[why] = rejected.GetValueOrDefault(why) + 1; }
        var goals = new List<RoamGoal>();
        var charger = w.Charger ?? new Pose2(w.Robot.X, w.Robot.Y, 0);
        var chargerPos = new Vec2(charger.X, charger.Y);
        bool tooFar = w.Charger is not null &&
            (chargerPos - w.Robot).Length >= 0.75 * (RoamMaxSearchMm + RoamMaxChargerDistanceMm);
        float r1 = tooFar ? RoamChargerRadiusMm : RoamMinSearchMm, r2 = tooFar ? RoamMaxChargerDistanceMm : RoamMaxSearchMm;
        var centre = tooFar ? chargerPos : w.Robot;
        int accepted = 0;
        for (tried = 0; tried < RoamSampleSteps && accepted < RoamPositions; tried++)
        {
            double theta = rng.NextDouble() * 2 * Math.PI;
            double r = Math.Sqrt(r1 * r1 + (r2 * r2 - r1 * r1) * rng.NextDouble());
            var p = centre + new Vec2(r * Math.Cos(theta), r * Math.Sin(theta));
            if ((p - chargerPos).Length > RoamMaxChargerDistanceMm) { Reject("chargerRange"); continue; }
            if (w.Reachable is { } reach && !reach(p)) { Reject("beyondSeenEdge"); continue; }
            if (w.BumpInTheWay is { } bumpInTheWay && bumpInTheWay(p)) { Reject("bumpInTheWay"); continue; }
            if (!RoamCliffAccepts(w.Robot, p, w.Cliffs, rng)) { Reject("crossesCliff"); continue; }
            if (w.Charger is { } c)
            {
                double dx = p.X - c.X, dy = p.Y - c.Y;
                double xInCharger = dx * Math.Cos(c.Heading) + dy * Math.Sin(c.Heading);
                if (xInCharger >= 0) { Reject("chargerOutOfView"); continue; }
            }
            float angle = (float)(rng.NextDouble() * 2 * Math.PI);
            var quad = LatticeEnvironment.RobotQuad(angle, 0f).Select(q => new Vec2(p.X + q.X, p.Y + q.Y)).ToArray();
            if (w.Touches(quad, MemoryMapTypes.BlocksTheRobot)) { Reject("footprintBlocked"); continue; }
            if (w.Touches(quad, t => t != MemoryMapContentType.Unknown) && rng.NextDouble() > RoamAcceptKnown) { Reject("knownGround"); continue; }
            accepted++;
            goals.Add(new((float)p.X, (float)p.Y, angle));
            for (int i = 0; i < RoamExtraAngles; i++) goals.Add(new((float)p.X, (float)p.Y, (float)(rng.NextDouble() * 2 * Math.PI)));
        }
        return goals;
    }

    private async Task<CommandResult> ExploreRoamRun(int maxSeconds, int limit, CancellationToken token)
    {
        var engine = Robot.Engine;
        void Log(string detail) => engine.EmitStackLog($"{CozmoC2Settings.ExploreRoamName}: {detail}");
        CommandResult Refuse(string reason) { Log(reason); return new("not-admitted", false, null, null, reason); }
        var owner = engine.Robot;
        if (owner?.NativeBehaviorRuntime is not { IsRetired: false } runtime || !engine.IsReadyDelivered)
            return CommandResult.NotReady();
        if (Robot.Sensors.OnChargerPlatform || Robot.Sensors.OnChargerContacts)
            return Refuse("on the charger; drive off first (drive-off-charger)");
        if (Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) return Refuse("picked up or off treads");
        if (!Robot.Sensors.CliffSensorEnabled || owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected) != true)
            return Refuse("cliff protection is disabled");
        if (owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp) != true) return Refuse("pickup protection is disabled");
        if (Interlocked.Exchange(ref exploring, 1) != 0) return Refuse("explore already running");
        int seed = Environment.TickCount;
        var rng = new Random(seed);
        var events = new List<object>(); int omittedEvents = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Note(string type, object detail)
        {
            lock (events)
            {
                if (events.Count < limit) events.Add(new { atS = Math.Round(clock.Elapsed.TotalSeconds, 1), type, detail });
                else omittedEvents++;
            }
        }
        var chargers = new ConcurrentDictionary<uint, byte>(); var cubes = new ConcurrentDictionary<uint, byte>();
        var customs = new ConcurrentDictionary<uint, byte>(); var faces = new ConcurrentDictionary<int, byte>();
        int cliffs = 0, legs = 0, arrivals = 0, failures = 0, noPathTurns = 0;
        string? stopReason = null;
        void Cliff(CliffReport report) { if (report.Sensors != CliffSensors.None) { Interlocked.Increment(ref cliffs); Note("cliff", report.Sensors.ToString()); } }
        void Treads(OffTreadsState from, OffTreadsState to) { if (to != OffTreadsState.OnTreads) Volatile.Write(ref stopReason, "picked up or off treads"); }
        void ObjectSeen(RobotObservedObjectReport o)
        {
            if (o.Type == (uint)ObjectType.Charger_Basic) chargers.TryAdd(o.ObjectId, 0);
            else if (o.Family == (uint)ObjectFamily.LightCube) cubes.TryAdd(o.ObjectId, 0);
            else if (o.Family == (uint)ObjectFamily.CustomObject) customs.TryAdd(o.ObjectId, 0);
        }
        void FaceSeen(RobotObservedFaceReport f) => faces.TryAdd(f.FaceId, 0);
        int bumpedLeg = 0;
        void Bumped(UnexpectedMovementReport _) => Volatile.Write(ref bumpedLeg, 1);
        WorldPose? Pose() { using (Robot.LocalizationWorld.EnterPoseMutation()) return ReadWorldPose(); }
        RoamWorld? World()
        {
            using var engineLease = engine.EnterSynchronousOwner();
            using var mutation = Robot.LocalizationWorld.EnterPoseMutation();
            if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map) return null;
            Pose2? charger = null;
            foreach (var o in Robot.LocalizationWorld.LocatedObjects)
                if (o.Type == ObjectType.Charger_Basic && o.IsLocated && o.OriginId == here.OriginId)
                {
                    using var flat = o.NativePose.GetWithRespectToRoot();
                    charger = new(flat.Translation.X, flat.Translation.Y, flat.AngleAroundZ);
                    break;
                }
            var robot = new Vec2(here.XMm, here.YMm);
            // C2:map-guard: his bumps join the footprint check, as Vector's collision obstacles are in the map its
            // sampler checks (kTypesToBlockSampling); Cozmo's memory map never holds them (0x0067F4EC). In the mind
            // simulator (2026-12-11, round 7) explore legs ended on spots he had bumped 29 times in one run.
            IReadOnlyList<MemoryMapCell> captured = engine.Options.C2.MapGuard
                ? GuardCells(map, here, RoamMaxChargerDistanceMm + 500)
                : map.Tree.CaptureCells(here.XMm, here.YMm, RoamMaxChargerDistanceMm + 500).Cells;
            var cells = captured.Select(c => (c.Type, Rect: new[] { new Vec2(c.Bounds.MinX, c.Bounds.MinY), new Vec2(c.Bounds.MaxX, c.Bounds.MinY),
                new Vec2(c.Bounds.MaxX, c.Bounds.MaxY), new Vec2(c.Bounds.MinX, c.Bounds.MaxY) })).ToArray();
            var cliffList = map.Tree.CaptureCliffs(here.XMm, here.YMm, RoamMaxChargerDistanceMm + 500).Select(c => new RoamCliff(c.Centre, c.Normal)).ToArray();
            var wallCells = MemoryMap.C2EdgeWallCells(captured);
            var blocking = cells.Where((c, i) => MemoryMapTypes.BlocksTheRobot(c.Type) && (!MemoryMap.IsEdgeType(c.Type) || wallCells.Contains(i)))
                .Select(c => c.Rect).ToList();
            // C2:map-guard: no goal straight through a spot he has bumped. The engine's planner never sees a bump
            // (0x004FDF18 imports only ObstacleObservable) and its path to a goal behind one runs straight back into
            // it (mind simulator 2026-12-11: 47 of 49 bumps in one explore were at a spot he had hit before). Only
            // bumps, not camera cells (operator 2026-12-10: a ray over all blocking cells rejected 39 of 50 desk
            // samples). Our own design.
            Func<Vec2, bool>? bumpInTheWay = null;
            if (engine.Options.C2.MapGuard)
            {
                var bumps = BumpCells(here, RoamMaxSearchMm + 100);
                if (bumps.Count > 0)
                    bumpInTheWay = p => MapGuardFirstHit(bumps, robot.X, robot.Y, Math.Atan2(p.Y - robot.Y, p.X - robot.X),
                        (float)(p - robot).Length) is not null;
            }
            return new(robot, charger, cliffList,
                (quad, types) => cells.Any(c => types(c.Type) && MemoryMap.PolygonsTouch(quad, c.Rect, 0)),
                engine.Options.C2.EdgeWalls ? RoamReachable(robot, blocking) : null, bumpInTheWay);
        }
        async Task<bool> WaitForReaction()
        {
            while (owner.ActionList.ExternalActionsDisabled)
            {
                if (Volatile.Read(ref stopReason) is not null) return false;
                await Task.Delay(100, token).ConfigureAwait(false);
            }
            return true;
        }
        Robot.Sensors.CliffDetectedInternal += Cliff;
        Robot.Sensors.OffTreadsStateChangedInternal += Treads;
        Robot.Sensors.UnexpectedMovementDetectedInternal += Bumped;
        engine.RobotObservedObject += ObjectSeen;
        engine.RobotObservedFace += FaceSeen;
        double pathMm = 0;
        WorldPose? start = Pose(), last = start;
        void Track()
        {
            if (Pose() is not { } here) return;
            if (last is { } prior && prior.OriginId == here.OriginId)
            {
                double step = Math.Sqrt(Math.Pow(here.XMm - prior.XMm, 2) + Math.Pow(here.YMm - prior.YMm, 2));
                if (step >= 2) { pathMm += step; last = here; }
            }
            else last = here;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(maxSeconds), timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var profile = new PathMotionProfile { SpeedMmps = RoamSpeedMmps, IsCustom = true };
        Log($"start, {maxSeconds} s, seed {seed}");
        try
        {
            int attempts = 0;
            while (Volatile.Read(ref stopReason) is null && !linked.IsCancellationRequested)
            {
                if (Robot.Sensors.OnChargerPlatform) { stopReason = "on charger"; break; }
                if (!await WaitForReaction().ConfigureAwait(false)) break;
                if (World() is not { } world) { stopReason = "robot pose or map unavailable"; break; }
                var rejected = new Dictionary<string, int>();
                var goals = SampleRoamGoals(world, rng, out int tried, rejected);
                if (goals.Count == 0)
                {
                    stopReason = $"no reachable sample poses ({tried} tried: {string.Join(", ", rejected.Select(r => $"{r.Key} {r.Value}"))})";
                    break;
                }
                attempts++; legs++;
                var g = goals[0];
                Note("leg", new { goals = goals.Count / (RoamExtraAngles + 1), firstXMm = Math.Round(g.X), firstYMm = Math.Round(g.Y),
                    fromXMm = Math.Round(world.Robot.X), fromYMm = Math.Round(world.Robot.Y), charger = world.Charger is not null, cliffs = world.Cliffs.Length });
                if (engine.Options.C2.MapGuard)
                {
                    // C2:map-guard: face the goal first with the map-checked turn (the clear way round, refused when
                    // both ways would hit), so the path's own first turn, which the engine makes without his map, is
                    // small. Mind simulator 2026-12-12: the remaining repeat bumps in explore were that first turn,
                    // in a corner. Our own design.
                    Task<CommandResult> face;
                    using (engine.EnterSynchronousOwner())
                        face = MapCheckedTurnAction((float)Math.Atan2(g.Y - world.Robot.Y, g.X - world.Robot.X), true, linked.Token);
                    var faced = await face.ConfigureAwait(false);
                    Track();
                    if (linked.IsCancellationRequested || Volatile.Read(ref stopReason) is not null) break;
                    if (faced.Status == "not-admitted")
                    {
                        Note("goal-turn-refused", new { firstXMm = Math.Round(g.X), firstYMm = Math.Round(g.Y) });
                        if (attempts > RoamMaxDriveAttempts) { stopReason = $"could not turn toward a goal after {attempts} attempts"; break; }
                        continue;
                    }
                }
                Volatile.Write(ref bumpedLeg, 0);
                var drive = await Robot.Motion.QueueAiGotoPosesAsync(goals.Select(x => (x.X, x.Y, x.Angle)).ToArray(), profile, linked.Token).ConfigureAwait(false);
                Track();
                if (linked.IsCancellationRequested || Volatile.Read(ref stopReason) is not null) break;
                if (!drive.Admitted)
                {
                    if (owner.ActionList.ExternalActionsDisabled) continue;
                    stopReason = "drive not admitted: " + drive.Detail; break;
                }
                if (drive.EngineResult == 0)
                {
                    arrivals++; attempts = 0;
                    Note("arrived", new { xMm = Math.Round(last?.XMm ?? 0), yMm = Math.Round(last?.YMm ?? 0) });
                    bool animFirst = rng.NextDouble() < 0.5;
                    float turn = (float)(RoamMinScanRad + rng.NextDouble() * (RoamMaxScanRad - RoamMinScanRad));
                    if (animFirst) await Robot.Motion.QueueAiAnimationAsync(AnimationTrigger.HikingLookAround, 1, true, false, false, false, linked.Token).ConfigureAwait(false);
                    if (!linked.IsCancellationRequested)
                        await MapCheckedTurn(turn, MathF.PI / 2, linked.Token).ConfigureAwait(false);
                    if (!animFirst && !linked.IsCancellationRequested)
                        await Robot.Motion.QueueAiAnimationAsync(AnimationTrigger.HikingLookAround, 1, true, false, false, false, linked.Token).ConfigureAwait(false);
                    Track();
                    continue;
                }
                failures++;
                Note("drive-failed", drive.EngineResult is uint r ? $"0x{r:X8}" : drive.Detail ?? "unknown");
                if (Volatile.Read(ref bumpedLeg) == 1 && engine.Options.C2.MapGuard)
                {
                    // C2:map-guard: the engine's reaction to a bump only animates (0x00609AC0), leaving him against it;
                    // back off as far as his map allows (EaseNudge) before the next leg. Our own design.
                    if (!await WaitForReaction().ConfigureAwait(false)) break;
                    float nudge;
                    using (engine.EnterSynchronousOwner())
                        nudge = EaseNudge(MapGuard(TurnClearMm).Distance, MapGuard(TurnClearMm, backwards: true).Distance);
                    Note("bump-back-off", new { mm = Math.Round(nudge) });
                    if (nudge != 0)
                        await Robot.Motion.QueueAiDriveStraightAsync(nudge, ReactToCliffBehavior.BackUpSpeedMmps, false, linked.Token).ConfigureAwait(false);
                    Track();
                }
                if (drive.EngineResult == (uint)ActionResult.CancelledWhileRunning) continue; // a reaction interrupted it
                if (attempts > RoamMaxDriveAttempts) { stopReason = $"could not plan after {attempts} attempts"; break; }
                if (drive.EngineResult is (uint)ActionResult.PathPlanningFailedAbort or (uint)ActionResult.FailedTraversingPath)
                {
                    noPathTurns++;
                    float angle = rng.NextDouble() > 0.5 ? MathF.PI / 2 : -MathF.PI / 2;
                    await MapCheckedTurn(angle, TurnInPlaceAction.DefaultMaxSpeed, linked.Token).ConfigureAwait(false);
                    Track();
                }
            }
            stopReason ??= token.IsCancellationRequested ? "cancelled" : "time limit reached";
        }
        catch (OperationCanceledException) { stopReason ??= token.IsCancellationRequested ? "cancelled" : "time limit reached"; }
        finally
        {
            Robot.Sensors.CliffDetectedInternal -= Cliff;
            Robot.Sensors.OffTreadsStateChangedInternal -= Treads;
            Robot.Sensors.UnexpectedMovementDetectedInternal -= Bumped;
            engine.RobotObservedObject -= ObjectSeen;
            engine.RobotObservedFace -= FaceSeen;
            Volatile.Write(ref exploring, 0);
        }
        var end = Pose();
        double? displacement = start is { } s && end is { } e && s.OriginId == e.OriginId
            ? Math.Round(Math.Sqrt(Math.Pow(e.XMm - s.XMm, 2) + Math.Pow(e.YMm - s.YMm, 2))) : null;
        Log($"ended: {stopReason}; legs {legs}, arrived {arrivals}, path {pathMm:F0} mm, cliffs {cliffs}");
        object[] eventList; int omitted;
        lock (events) { eventList = events.ToArray(); omitted = omittedEvents; }
        return CommandResult.Confirmed(new
        {
            mode = CozmoC2Settings.ExploreRoamName, stopReason, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1), seed,
            legs, arrivals, failures, noPathTurns, pathMm = Math.Round(pathMm), displacementMm = displacement, cliffs,
            seen = new { chargers = chargers.Keys.ToArray(), cubes = cubes.Keys.ToArray(), customObjects = customs.Keys.ToArray(), faces = faces.Keys.ToArray() },
            events = eventList, omittedEvents = omitted,
        });
    }
}
