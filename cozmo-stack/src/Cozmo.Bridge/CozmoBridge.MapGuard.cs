using Cozmo.Robot;
using Cozmo.Robot.Vision;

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

    /// <summary>A turn in place with C2:map-guard: clear a mapped obstacle out of his turning sweep first.</summary>
    private async Task<CommandResult> GuardedTurn<T>(Func<Task<T>> turn, CancellationToken token)
    {
        if (await EaseOutOfTurnSweep(token) is { EngineResult: not 0 } eased) return eased;
        return await FromAction(turn());
    }

    /// <summary>C2:map-guard before any turn in place (turn-in-place, look-around): with a mapped obstacle in his turning
    /// sweep, drive 60 mm forward, or back, where the map is clear. Null when nothing was needed.</summary>
    private async Task<CommandResult?> EaseOutOfTurnSweep(CancellationToken token)
    {
        float nudge = 0;
        if (!Robot.Engine.Options.C2.MapGuard) return null;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map ||
                !SweepBlocked(map.Tree.CaptureCells(here.XMm, here.YMm, 150).Cells, here.XMm, here.YMm)) return null;
            if (MapGuard(TurnClearMm).Distance >= TurnClearMm - 1) nudge = TurnClearMm;
            else if (MapGuard(TurnClearMm, backwards: true).Distance >= TurnClearMm - 1) nudge = -TurnClearMm;
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: obstacle in my turning sweep; easing {nudge:F0} mm first");
        }
        return nudge == 0 ? null : await FromAction(Robot.Motion.QueueAiDriveStraightAsync(nudge, 40, false, token));
    }

    /// <summary>Shortens or refuses a straight forward drive by what the map knows ahead. Call under the engine owner.</summary>
    private (float Distance, string? Blocked, string? Note) MapGuard(float distance, bool backwards = false, (double X, double Y)? target = null)
    {
        // Backing up: his back edge is -RobotBackMm (55.9 mm, 0x00514D74) behind the pose point. Cozmo can't see
        // behind him, so only the map (earlier bumps, cliffs) can stop him backing into something (sim 2026-12-10:
        // most repeat bumps were reverse drives).
        float margin = backwards ? -Cozmo.Robot.Manipulation.LatticeEnvironment.RobotBackMm + MapGuardClearanceMm : MapGuardMarginMm;
        if (!Robot.Engine.Options.C2.MapGuard || distance <= 0) return (distance, null, null);
        if (ReadWorldPose() is not { } here || Robot.LocalizationWorld.Maps.Current is not { } map) return (distance, null, null);
        var cells = map.Tree.CaptureCells(here.XMm, here.YMm, distance + 200).Cells;
        double heading = here.HeadingRad + (backwards ? Math.PI : 0);
        if (MapGuardFirstHit(cells, here.XMm, here.YMm, heading, distance + margin, target) is not { } hit)
            return (distance, null, null);
        string what = hit.Type == MemoryMapContentType.Cliff ? "a drop" : "an obstacle";
        float allowed = Math.Max(0, hit.AheadMm - margin);
        string note = $"my map has {what} ({hit.Type}) {hit.AheadMm:F0} mm {(backwards ? "behind" : "ahead")}";
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: {note}; drive {distance:F0} -> {Math.Min(distance, allowed):F0} mm");
        if (allowed < MapGuardMinimumDriveMm) return (0, note + (backwards ? "; not backing into it" : "; not driving into it"), note);
        return (Math.Min(distance, allowed), null, note);
    }
}
