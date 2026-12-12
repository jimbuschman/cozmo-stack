using Cozmo.Robot;
using Cozmo.Robot.Vision;
using ObjectType = Cozmo.Protocol.ObjectType;

namespace Cozmo.Bridge;

// C2:map-guard (operator 2026-12-10: "it keeps running into the same spot, which tells me it doesn't have a map").
// approach-image-point is a native straight drive that never looked at the map, so he drove into places he had already
// bumped (15 collision obstacles in session 20261210-210836). Before the straight drive, the corridor ahead is checked
// against the engine's memory map: obstacles (seen, sensed or bumped) and cliffs stop the drive short of them.
// Camera edges are left out: on their own they are specks (see C2:edge-walls). Our own design; the cells and types are
// the engine's map (MemoryMapContentType, M14-007).
public sealed partial class CozmoBridge
{
    // The margin is measured from the robot's pose point, whose front edge is RobotFrontMm (22.1 mm, Robot::GetBoundingQuadXY
    // 0x00514D74) ahead of it: stop with the front 20 mm clear of the cell (sim run 2026-12-10: 30 mm from the pose
    // point left 8 mm and he still touched mapped spots).
    internal const float MapGuardHalfWidthMm = 35f, MapGuardClearanceMm = 20f, MapGuardMinimumDriveMm = 10f;
    internal static float MapGuardMarginMm => Cozmo.Robot.Manipulation.LatticeEnvironment.RobotFrontMm + MapGuardClearanceMm;

    internal static bool MapGuardBlocks(MemoryMapContentType t) => t is MemoryMapContentType.ObstacleObservable or
        MemoryMapContentType.ObstacleProx or MemoryMapContentType.ObstacleUnrecognized or MemoryMapContentType.ObstacleCharger or
        MemoryMapContentType.Cliff;

    /// <summary>The nearest blocking cell in the straight corridor ahead, as (distance ahead in mm, type), or null.</summary>
    internal const float MapGuardTargetMm = 80f;

    internal static (float AheadMm, MemoryMapContentType Type)? MapGuardFirstHit(IEnumerable<MemoryMapCell> cells,
        double x, double y, double heading, float lengthMm, (double X, double Y)? target = null)
    {
        var (sin, cos) = Math.SinCos(heading);
        (float, MemoryMapContentType)? best = null;
        foreach (var c in cells)
        {
            if (!MapGuardBlocks(c.Type)) continue;
            // cubes and custom objects are ObstacleObservable on the map (MemoryMap.cs:33); the one he drives to is not in the way
            if (target is { } t && Math.Pow(Math.Clamp(t.X, c.Bounds.MinX, c.Bounds.MaxX) - t.X, 2) +
                Math.Pow(Math.Clamp(t.Y, c.Bounds.MinY, c.Bounds.MaxY) - t.Y, 2) < MapGuardTargetMm * MapGuardTargetMm) continue;
            // the cell's corners in the robot frame (x ahead, y left)
            double minA = double.MaxValue, maxA = double.MinValue, minL = double.MaxValue, maxL = double.MinValue;
            foreach (var (cx, cy) in new[] { (c.Bounds.MinX, c.Bounds.MinY), (c.Bounds.MaxX, c.Bounds.MinY),
                         (c.Bounds.MaxX, c.Bounds.MaxY), (c.Bounds.MinX, c.Bounds.MaxY) })
            {
                double dx = cx - x, dy = cy - y;
                double a = dx * cos + dy * sin, l = -dx * sin + dy * cos;
                minA = Math.Min(minA, a); maxA = Math.Max(maxA, a); minL = Math.Min(minL, l); maxL = Math.Max(maxL, l);
            }
            if (maxA <= 0 || minA > lengthMm || maxL < -MapGuardHalfWidthMm || minL > MapGuardHalfWidthMm) continue;
            if (minA <= 0) continue; // a cell already under him is not ahead of him
            float ahead = (float)minA;
            if (best is null || ahead < best.Value.Item1) best = (ahead, c.Type);
        }
        return best;
    }

    /// <summary>drive-straight with C2:map-guard on forward drives: shortened or refused by what the map knows ahead.</summary>
    private Task<CommandResult> GuardedDriveStraight(float distanceMm, float speedMmps, bool animate, CancellationToken token)
    {
        string? note = null;
        if (distanceMm != 0 && Robot.Engine.Options.C2.MapGuard)
        {
            (float Distance, string? Blocked, string? Note) guard;
            using (Robot.Engine.EnterSynchronousOwner()) guard = MapGuard(Math.Abs(distanceMm), backwards: distanceMm < 0);
            if (guard.Blocked is { } blocked) return Task.FromResult(Refused(blocked));
            distanceMm = Math.Sign(distanceMm) * guard.Distance; note = guard.Note;
        }
        var run = FromAction(Robot.Motion.QueueAiDriveStraightAsync(distanceMm, speedMmps, animate, token));
        return note is null ? run : run.ContinueWith(t => t.Result with { Detail = $"{t.Result.Detail}; shortened: {note}" },
            TaskScheduler.Default);
    }

    // His back corners are hypot(55.9, 27.1) = 62 mm from the pose point (0x00514D74), so a turn in place sweeps that
    // circle. With a mapped obstacle inside it, he eases 60 mm forward (or back) first (sim 2026-12-10: turns near a
    // wall he had bumped failed again and again, including look-around).
    internal const float TurnSweepMm = 65f, TurnClearMm = 60f;

    internal static bool SweepBlocked(IEnumerable<MemoryMapCell> cells, double x, double y) => cells.Any(c => MapGuardBlocks(c.Type) &&
        Math.Pow(Math.Clamp(x, c.Bounds.MinX, c.Bounds.MaxX) - x, 2) + Math.Pow(Math.Clamp(y, c.Bounds.MinY, c.Bounds.MaxY) - y, 2) < TurnSweepMm * TurnSweepMm);

    /// <summary>Whether a cell touches his footprint (Robot::GetBoundingQuadXY 0x00514D74: RobotFrontMm ahead,
    /// RobotBackMm behind, RobotHalfWidthMm each side), grown by padMm, at heading h.</summary>
    internal static bool FootprintTouches(MemoryMapCell c, double x, double y, double h, double padMm)
    {
        double front = Cozmo.Robot.Manipulation.LatticeEnvironment.RobotFrontMm + padMm;
        double back = Cozmo.Robot.Manipulation.LatticeEnvironment.RobotBackMm - padMm;
        double half = Cozmo.Robot.Manipulation.LatticeEnvironment.RobotHalfWidthMm + padMm;
        var (sin, cos) = Math.SinCos(h);
        var b = c.Bounds;
        double mx = (b.MinX + b.MaxX) / 2, my = (b.MinY + b.MaxY) / 2;
        foreach (var (px, py) in new[] { (b.MinX, b.MinY), (b.MaxX, b.MinY), (b.MaxX, b.MaxY), (b.MinX, b.MaxY),
                     (mx, b.MinY), (mx, b.MaxY), (b.MinX, my), (b.MaxX, my), (mx, my) })
        {
            double dx = px - x, dy = py - y, a = dx * cos + dy * sin, l = -dx * sin + dy * cos;
            if (a >= back && a <= front && Math.Abs(l) <= half) return true;
        }
        foreach (var (a, l) in new[] { (front, half), (front, -half), (back, half), (back, -half) })
        {
            double px = x + a * cos - l * sin, py = y + a * sin + l * cos;
            if (px >= b.MinX && px <= b.MaxX && py >= b.MinY && py <= b.MaxY) return true;
        }
        return false;
    }

    internal const double TurnSweepPadMm = 8;

    /// <summary>Would turning by delta (signed, radians; either way round) swing his body into a mapped obstacle he
    /// isn't already touching?</summary>
    internal static bool TurnSweepHits(IEnumerable<MemoryMapCell> cells, double x, double y, double heading, double delta)
    {
        var near = cells.Where(c => MapGuardBlocks(c.Type) && !FootprintTouches(c, x, y, heading, 0)).ToList();
        // Something already inside the margin where he stands is checked against his body itself: with the margin it
        // counted as hit at the first step either way round, so any turn at all was refused as boxed in (sim
        // 2026-12-11, S4 and S6: stuck against a wall for most of the run, even 0.15 rad turns refused).
        var inMargin = near.Where(c => FootprintTouches(c, x, y, heading, TurnSweepPadMm)).ToList();
        var clear = near.Except(inMargin).ToList();
        int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(delta) / (Math.PI / 36)));
        for (int k = 1; k <= n; k++)
        {
            double h = heading + delta * k / n;
            if (clear.Any(c => FootprintTouches(c, x, y, h, TurnSweepPadMm)) || inMargin.Any(c => FootprintTouches(c, x, y, h, 0)))
                return true;
        }
        return false;
    }

    // A turn that bumps leaves its CollisionObstacle on the side he turned toward (Respond B14 picks the side from the
    // wheel commands), not where his corner touched, so the map alone lets him make the same turn into the same wall
    // again. The turn guard remembers where a turn bumped and which way (our own design; sim 2026-12-11, S4: thirteen
    // repeat turn bumps in one corner).
    internal readonly record struct TurnBump(uint Origin, double X, double Y, double Heading, int Direction);
    internal const double TurnBumpNearMm = 40, TurnBumpHeadingRad = 0.35;
    private readonly List<TurnBump> turnBumps = [];

    internal static bool TurnBumpedHere(IEnumerable<TurnBump> bumps, uint origin, double x, double y, double heading, double delta) =>
        bumps.Any(b => b.Origin == origin && b.Direction == Math.Sign(delta) && Math.Abs(delta) > 1e-3 &&
            Math.Sqrt((b.X - x) * (b.X - x) + (b.Y - y) * (b.Y - y)) < TurnBumpNearMm &&
            Math.Abs(Math.IEEERemainder(b.Heading - heading, 2 * Math.PI)) < TurnBumpHeadingRad);

    /// <summary>turn-to-object and turn-to-cube with C2:map-guard: the engine's turn toward the object goes the short way, unchecked
    /// against his map. If that way swings into his map or repeats a turn that bumped here, turn the long way round
    /// first (GuardedTurnInPlace); the engine's action then turns the little that is left. Both ways blocked: refused.
    /// Our own design (sim 2026-12-11, round 4: repeated turn-to-object bumps in one corner).</summary>
    private async Task<CommandResult> GuardedTurnToObject(uint id, Func<Task<CommandResult>> engineTurn, CancellationToken token)
    {
        if (Robot.Engine.Options.C2.MapGuard)
        {
            float? bearing = null;
            using (Robot.Engine.EnterSynchronousOwner())
            using (Robot.LocalizationWorld.EnterPoseMutation())
                if (ReadWorldPose() is { } here && Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is { IsLocated: true } obj &&
                    obj.OriginId == here.OriginId)
                {
                    using var root = obj.Pose.GetWithRespectToRoot();
                    bearing = (float)Math.Atan2(root.Translation.Y - here.YMm, root.Translation.X - here.XMm);
                    var way = TurnWay(bearing.Value, true);
                    if (!way.Known || !way.Long && way.Delta is not null) bearing = null;   // no map, or the short way is clear
                }
            if (bearing is { } face)
            {
                var turned = await GuardedTurnInPlace(face, TurnInPlaceAction.DefaultMaxSpeed, TurnInPlaceAction.DefaultAccel, 0, true, token);
                if (turned.EngineResult is not 0) return turned;
            }
        }
        return await engineTurn();
    }

    /// <summary>A relative turn inside a skill (explore's scan and no-path turns): with C2:map-guard it goes the way
    /// round that keeps clear of his map and of a turn that bumped here, is skipped when both ways would hit, and a bump
    /// during it is remembered. Our own design (sim 2026-12-11, round 5: an explore turn hit a wall it had hit before).
    /// Returns whether it turned.</summary>
    private async Task<bool> MapCheckedTurn(float delta, float speed, CancellationToken token)
    {
        double turn = delta; WorldPose? from = null;
        if (Robot.Engine.Options.C2.MapGuard)
            using (Robot.Engine.EnterSynchronousOwner())
            {
                var way = TurnWay(delta, false);
                if (way.Known && way.Delta is null)
                {
                    Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: skipping a {delta:F2} rad turn: either way would swing me into something on my map");
                    return false;
                }
                if (way.Known && way.Delta is { } d) turn = d;
                from = ReadWorldPose();
            }
        bool bumped = false;
        void Unexpected(UnexpectedMovementReport _) => bumped = true;
        Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
        try { await Robot.Motion.QueueAiTurnInPlaceAsync((float)turn, speed, TurnInPlaceAction.DefaultAccel, 0, false, token).ConfigureAwait(false); }
        finally
        {
            Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
            if (bumped && from is not null) using (Robot.Engine.EnterSynchronousOwner()) RecordTurnBump(from, turn);
        }
        return true;
    }

    internal const string BoxedForTurn = "turning either way would swing me into something on my map";

    /// <summary>An engine turn in place queued inside a skill (turn-toward-image-point, approach-image-point, the
    /// charger and explore searches). Call under the engine owner. With C2:map-guard it turns the way round that keeps
    /// clear of his map and of a turn that bumped here, is refused when both would hit, and a bump during it is
    /// remembered; without it, the engine turn as asked. Our own design (sim 2026-12-11, round 5, S4: go-home search
    /// and image-point turns hit the same spot again).</summary>
    private Task<CommandResult> MapCheckedTurnAction(float angle, bool absolute, CancellationToken token)
    {
        Task<AiTurnActionResult> Queue(float a, bool abs) => Robot.Motion.QueueAiTurnInPlaceAsync(a, TurnInPlaceAction.DefaultMaxSpeed,
            TurnInPlaceAction.DefaultAccel, absolute: abs, cancellationToken: token);
        if (!Robot.Engine.Options.C2.MapGuard) return FromAction(Queue(angle, absolute));
        var way = TurnWay(angle, absolute);
        if (!way.Known) return FromAction(Queue(angle, absolute));
        if (way.Delta is not { } turned)
        {
            string refused = BoxedForTurn + TurnLimitsText();
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: refusing a turn: {refused}");
            return Task.FromResult(Refused(refused));
        }
        if (way.Long) Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: the short way round swings into my map; turning {turned:F2} rad the long way");
        return Watched(way.Long ? Queue((float)turned, false) : Queue(angle, absolute), ReadWorldPose(), turned);

        async Task<CommandResult> Watched(Task<AiTurnActionResult> action, WorldPose? from, double turnedBy)
        {
            bool bumped = false;
            void Unexpected(UnexpectedMovementReport _) => bumped = true;
            Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
            try { return await FromAction(action).ConfigureAwait(false); }
            finally
            {
                Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
                if (bumped && from is not null) using (Robot.Engine.EnterSynchronousOwner()) RecordTurnBump(from, turnedBy);
            }
        }
    }

    internal const float FaceGoalMinMm = 40;

    /// <summary>go-to-pose. With C2:map-guard it first faces the goal with the map-checked turn (the clear way round,
    /// refused when both ways would hit), so the path's own first turn, which the engine makes without his map, is
    /// small; as explore's legs do. Mind simulator 2026-12-12 (round 10, S1): a go-to-pose path turn hit a spot he had
    /// bumped before. Our own design; without the guard, the engine's go-to-pose as asked.</summary>
    private async Task<CommandResult> GuardedGoToPose(float x, float y, float angle, CancellationToken token)
    {
        if (Robot.Engine.Options.C2.MapGuard)
        {
            Task<CommandResult>? face = null;
            using (Robot.Engine.EnterSynchronousOwner())
                if (ReadWorldPose() is { } here && Math.Sqrt((x - here.XMm) * (x - here.XMm) + (y - here.YMm) * (y - here.YMm)) >= FaceGoalMinMm)
                    face = MapCheckedTurnAction((float)Math.Atan2(y - here.YMm, x - here.XMm), true, token);
            if (face is not null)
            {
                var faced = await face.ConfigureAwait(false);
                if (faced.Status == "not-admitted")
                    return Refused("I can't turn toward that spot: " + faced.Detail);
                if (faced.EngineResult is not (null or 0)) return faced;
            }
        }
        return await FromAction(Robot.Motion.QueueAiGotoPoseAsync(x, y, angle, token)).ConfigureAwait(false);
    }

    /// <summary>Remember that a turn from here bumped, and which way. Call under the engine owner.</summary>
    private void RecordTurnBump(WorldPose start, double turned)
    {
        turnBumps.RemoveAll(b => b.Origin != start.OriginId);
        turnBumps.Add(new(start.OriginId, start.XMm, start.YMm, start.HeadingRad, Math.Sign(turned)));
        if (turnBumps.Count > 32) turnBumps.RemoveAt(0);
    }

    /// <summary>The way round to turn: the turn asked for, or the long way round, whichever doesn't swing him into his
    /// map or repeat a turn that bumped here; Delta null when both do. Known false without a pose or map. Call under
    /// the engine owner.</summary>
    /// <summary>How far he can turn each way from here before his body would swing into his map or repeat a turn that
    /// bumped here, in 5-degree steps up to a half turn, for a refusal the mind can act on (sim 2026-12-11, round 5, S4:
    /// in a real corner he kept asking for the blocked way; a quarter turn the other way was open). Call under the
    /// engine owner.</summary>
    internal static (int Left, int Right) TurnLimits(Func<double, bool> hits)
    {
        int Limit(int sign)
        {
            int clear = 0;
            for (int d = 5; d <= 180; d += 5)
            {
                if (hits(sign * d * Math.PI / 180)) break;
                clear = d;
            }
            return clear;
        }
        return (Limit(1), Limit(-1));
    }

    /// <summary>C2:map-guard: his bumps near him for get_map, each with world centre and robot-relative bounds like the
    /// map's regions. The memory map never holds them (0x0067F4EC), so without this the map he reads never showed
    /// where he had bumped. Call under the engine owner.</summary>
    private object[] BumpList(WorldPose here, double radius)
    {
        var size = MarkerlessObject.SizeByType(ObjectType.CollisionObstacle)!.Value;
        var list = new List<(double D, object Item)>();
        using var poses = Robot.LocalizationWorld.EnterPoseMutation();
        var (hs, hc) = Math.SinCos(here.HeadingRad);
        foreach (var o in Robot.LocalizationWorld.LocatedObjects)
        {
            if (o.Type != ObjectType.CollisionObstacle || o.OriginId != here.OriginId) continue;
            using var root = o.Pose.GetWithRespectToRoot();
            double ox = root.Translation.X, oy = root.Translation.Y;
            double d = Math.Sqrt((ox - here.XMm) * (ox - here.XMm) + (oy - here.YMm) * (oy - here.YMm));
            if (d > radius) continue;
            var (bs, bc) = Math.SinCos(root.AngleAroundZ);
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var (u, v) in new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) })
            {
                double wx = ox + u * size.X / 2 * bc - v * size.Y / 2 * bs - here.XMm;
                double wy = oy + u * size.X / 2 * bs + v * size.Y / 2 * bc - here.YMm;
                double rx = wx * hc + wy * hs, ry = -wx * hs + wy * hc;
                minX = Math.Min(minX, rx); maxX = Math.Max(maxX, rx); minY = Math.Min(minY, ry); maxY = Math.Max(maxY, ry);
            }
            list.Add((d, new { objectId = o.ObjectId, xMm = Math.Round(ox), yMm = Math.Round(oy),
                robotBoundsMm = new[] { Math.Round(minX), Math.Round(minY), Math.Round(maxX), Math.Round(maxY) } }));
        }
        return list.OrderBy(b => b.D).Take(32).Select(b => b.Item).ToArray();
    }

    internal const float ClearanceReachMm = 300;

    /// <summary>C2:map-guard: how far he can turn each way and drive each way from here before his map or a turn that
    /// bumped here, the same checks the guards make; in get_map so the mind sees its way out before a refusal (mind
    /// simulator 2026-12-12: nose in a corner, the camera showing only wall, it asked for the map's clear angle for
    /// half an hour). Our own design. Call under the engine owner.</summary>
    private object? Clearance()
    {
        if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map) return null;
        var cells = GuardCells(map, here, 150);
        var (left, right) = TurnLimits(d => TurnSweepHits(cells, here.XMm, here.YMm, here.HeadingRad, d) ||
            TurnBumpedHere(turnBumps, here.OriginId, here.XMm, here.YMm, here.HeadingRad, d));
        return new
        {
            turnLeftDeg = left, turnRightDeg = right,
            driveAheadMm = Math.Round(MapGuard(ClearanceReachMm, quiet: true).Distance),
            driveBehindMm = Math.Round(MapGuard(ClearanceReachMm, backwards: true, quiet: true).Distance),
            upToMm = ClearanceReachMm,
        };
    }

    private string TurnLimitsText()
    {
        if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map) return "";
        var cells = GuardCells(map, here, 150);
        var (left, right) = TurnLimits(d => TurnSweepHits(cells, here.XMm, here.YMm, here.HeadingRad, d) ||
            TurnBumpedHere(turnBumps, here.OriginId, here.XMm, here.YMm, here.HeadingRad, d));
        return left == 0 && right == 0
            ? "; no turn at all is clear on my map from here: drive out the way I came, or ask for help"
            : $"; clear on my map from here: up to {left} degrees left (positive) and {right} degrees right (negative)";
    }

    private (bool Known, double? Delta, bool Long) TurnWay(float angle, bool absolute)
    {
        if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map) return (false, null, false);
        double delta = absolute ? Math.IEEERemainder(angle - here.HeadingRad, 2 * Math.PI) : angle;
        var cells = GuardCells(map, here, 150);
        bool Hits(double d) => TurnSweepHits(cells, here.XMm, here.YMm, here.HeadingRad, d) ||
            TurnBumpedHere(turnBumps, here.OriginId, here.XMm, here.YMm, here.HeadingRad, d);
        if (Math.Abs(delta) < 1e-3 || !Hits(delta)) return (true, delta, false);
        double other = delta - Math.CopySign(2 * Math.PI, delta);
        if (!Hits(other)) return (true, other, true);
        return (true, null, false);
    }

    /// <summary>turn-in-place with C2:map-guard: turn the way round that is clear on his map (a relative turn past half a
    /// circle goes the long way: TurnInPlaceAction Init 0x00545FA0 sends the half-revolution count); with neither clear,
    /// ease forward or back first; still boxed in, refuse (sim 2026-12-11: turns that ease and then swing anyway were
    /// most of his repeat bumps).</summary>
    private async Task<CommandResult> GuardedTurnInPlace(float angle, float speed, float accel, float tolerance, bool absolute,
        CancellationToken token)
    {
        Task<CommandResult> AsAsked() => FromAction(Robot.Motion.QueueAiTurnInPlaceAsync(angle, speed, accel, tolerance, absolute, token));
        if (!Robot.Engine.Options.C2.MapGuard) return await AsAsked();
        (bool Known, double? Delta, bool Long) way;
        using (Robot.Engine.EnterSynchronousOwner()) way = TurnWay(angle, absolute);
        if (way.Known && way.Delta is null)
        {
            if (await EaseOutOfTurnSweep(token) is { EngineResult: not 0 } eased) return eased;
            using (Robot.Engine.EnterSynchronousOwner()) way = TurnWay(angle, absolute);
            if (way.Known && way.Delta is null)
            {
                string limits;
                using (Robot.Engine.EnterSynchronousOwner()) limits = TurnLimitsText();
                string boxed = "boxed in for that turn: either way round would swing me into something on my map, and I can't " +
                               "ease forward or back" + limits;
                Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: {boxed}");
                return Refused(boxed);
            }
        }
        WorldPose? start;
        using (Robot.Engine.EnterSynchronousOwner()) start = ReadWorldPose();
        bool bumped = false;
        void Unexpected(UnexpectedMovementReport _) => bumped = true;
        Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
        try
        {
            if (!way.Known || !way.Long) return await AsAsked();
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: the short way round swings into my map; turning {way.Delta:F2} rad the long way");
            var run = await FromAction(Robot.Motion.QueueAiTurnInPlaceAsync((float)way.Delta!.Value, speed, accel, tolerance, false, token));
            return run with { Detail = $"{run.Detail}; turned the long way round: the short way would hit something on my map" };
        }
        finally
        {
            Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
            if (bumped && start is not null && way.Delta is { } turned)
                using (Robot.Engine.EnterSynchronousOwner()) RecordTurnBump(start, turned);
        }
    }

    /// <summary>The shortest ease that still helps (our own design): something he set down just in front of him and a
    /// bump just behind left 26 mm clear ahead, and an all-or-nothing 60 mm ease never moved him, so every turn stayed
    /// refused for the rest of the run (sim 2026-12-11, S4). A full 60 mm either way first, else as far as the map
    /// allows, whichever way is roomier, if that is at least MinEaseMm.</summary>
    internal const float MinEaseMm = 12f;

    internal static float EaseNudge(float ahead, float behind)
    {
        if (ahead >= TurnClearMm - 1) return TurnClearMm;
        if (behind >= TurnClearMm - 1) return -TurnClearMm;
        if (Math.Max(ahead, behind) < MinEaseMm) return 0;
        return ahead >= behind ? ahead : -behind;
    }

    /// <summary>C2:map-guard before any turn in place (turn-in-place, look-around): with a mapped obstacle in his turning
    /// sweep, ease forward or back where the map is clear (EaseNudge). Null when nothing was needed.</summary>
    private async Task<CommandResult?> EaseOutOfTurnSweep(CancellationToken token)
    {
        float nudge = 0;
        if (!Robot.Engine.Options.C2.MapGuard) return null;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map ||
                !SweepBlocked(GuardCells(map, here, 150), here.XMm, here.YMm)) return null;
            float ahead = MapGuard(TurnClearMm).Distance, behind = MapGuard(TurnClearMm, backwards: true).Distance;
            nudge = EaseNudge(ahead, behind);
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: obstacle in my turning sweep; easing {nudge:F0} mm first");
        }
        return nudge == 0 ? null : await FromAction(Robot.Motion.QueueAiDriveStraightAsync(nudge, 40, false, token));
    }

    // The engine keeps a bump's CollisionObstacle in the world model only: ObjectFamilyToMemoryMapContentType
    // 0x0067F4EC refuses markerless objects ("ContentType MarkerlessObject addition is not supported"), so the memory
    // map never holds a bump, and stock planning imports only the map's ObstacleObservable polygons (0x004FDF18). The
    // guard reads the located CollisionObstacles in the current origin as well, as boxes of GetSizeByType's
    // 20 x 54.2 mm (0x005026EC) at their poses, sampled into small cells. Without this the guard never saw a bump
    // on the robot; the mind simulator assumed it did.
    internal const float CollisionCellMm = 6f;

    internal static IEnumerable<MemoryMapCell> CollisionObstacleCells(double x, double y, double heading)
    {
        var size = MarkerlessObject.SizeByType(ObjectType.CollisionObstacle)!.Value;
        double halfDepth = size.X / 2, halfWidth = size.Y / 2;
        var (sin, cos) = Math.SinCos(heading);
        // squares inside the box, evenly spaced, the outer ones' edges on its faces
        static IEnumerable<double> Across(double half)
        {
            double first = -half + CollisionCellMm / 2, span = 2 * half - CollisionCellMm;
            int n = Math.Max(1, (int)Math.Ceiling(span / CollisionCellMm));
            for (int i = 0; i <= n; i++) yield return first + span * i / n;
        }
        foreach (double u in Across(halfDepth))
            foreach (double v in Across(halfWidth))
                yield return new MemoryMapCell(MemoryMapContentType.ObstacleUnrecognized,
                    new SourceQuadBounds((float)(x + u * cos - v * sin), (float)(y + u * sin + v * cos), CollisionCellMm));
    }

    /// <summary>The memory map's cells near him plus his bumps from the world model. Call under the engine owner.</summary>
    private List<MemoryMapCell> GuardCells(MemoryMap map, WorldPose here, double radius)
    {
        var cells = map.Tree.CaptureCells(here.XMm, here.YMm, radius).Cells.ToList();
        cells.AddRange(BumpCells(here, radius));
        return cells;
    }

    /// <summary>His bumps alone (located CollisionObstacles in the current origin), as cells. Call under the engine owner.</summary>
    private List<MemoryMapCell> BumpCells(WorldPose here, double radius)
    {
        var cells = new List<MemoryMapCell>();
        using var poses = Robot.LocalizationWorld.EnterPoseMutation();
        foreach (var o in Robot.LocalizationWorld.LocatedObjects)
        {
            if (o.Type != ObjectType.CollisionObstacle || o.OriginId != here.OriginId) continue;
            using var root = o.Pose.GetWithRespectToRoot();
            double ox = root.Translation.X, oy = root.Translation.Y;
            if (Math.Sqrt((ox - here.XMm) * (ox - here.XMm) + (oy - here.YMm) * (oy - here.YMm)) > radius + 60) continue;
            cells.AddRange(CollisionObstacleCells(ox, oy, root.AngleAroundZ));
        }
        return cells;
    }

    /// <summary>Shortens or refuses a straight forward drive by what the map knows ahead. Call under the engine owner.</summary>
    private (float Distance, string? Blocked, string? Note) MapGuard(float distance, bool backwards = false, (double X, double Y)? target = null, bool quiet = false)
    {
        // Backing up: his back edge is -RobotBackMm (55.9 mm, 0x00514D74) behind the pose point. Cozmo can't see
        // behind him, so only the map (earlier bumps, cliffs) can stop him backing into something (sim 2026-12-10:
        // most repeat bumps were reverse drives).
        float margin = backwards ? -Cozmo.Robot.Manipulation.LatticeEnvironment.RobotBackMm + MapGuardClearanceMm : MapGuardMarginMm;
        if (!Robot.Engine.Options.C2.MapGuard || distance <= 0) return (distance, null, null);
        if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map) return (distance, null, null);
        var cells = GuardCells(map, here, distance + 200);
        double heading = here.HeadingRad + (backwards ? Math.PI : 0);
        if (MapGuardFirstHit(cells, here.XMm, here.YMm, heading, distance + margin, target) is not { } hit)
            return (distance, null, null);
        string what = hit.Type == MemoryMapContentType.Cliff ? "a drop" : "an obstacle";
        float allowed = Math.Max(0, hit.AheadMm - margin);
        string note = $"my map has {what} ({hit.Type}) {hit.AheadMm:F0} mm {(backwards ? "behind" : "ahead")}";
        if (!quiet) Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: {note}; drive {distance:F0} -> {Math.Min(distance, allowed):F0} mm");
        if (allowed < MapGuardMinimumDriveMm) return (0, note + (backwards ? "; not backing into it" : "; not driving into it"), note);
        return (Math.Min(distance, allowed), null, note);
    }
}
