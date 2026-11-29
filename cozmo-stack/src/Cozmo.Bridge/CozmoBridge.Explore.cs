using System.Collections.Concurrent;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private int exploring;

    // Our C2 policy chooses 90 mm legs. Prefer an unknown endpoint, then a
    // clear endpoint not yet visited. Native collision rays 0x0068176E include
    // the anchored C2 hazard overlay; the actual drive still runs DriveToPose.
    internal static RoomPose? ChooseExploreLeg(MemoryMap map, Vec2 start, double heading, List<Vec2> visited,
        Func<RoomPose, bool>? plannerAllows = null)
    {
        const double length = 90;
        var cells = map.Tree.CaptureCells(start.X, start.Y, length).Cells;
        RoomPose? clear = null;
        foreach (int degrees in new[] { 0, 45, -45, 90, -90, 135, -135, 180 })
        {
            double direction = heading + degrees * Math.PI / 180;
            var forward = new Vec2(Math.Cos(direction), Math.Sin(direction));
            var left = new Vec2(-forward.Y, forward.X);
            var end = start + forward * length;
            if (visited.Any(v => (v - end).Length < length / 2)) continue;
            // Check the center and both sides of the intended corridor. The
            // native planner independently checks footprint and obstacle padding.
            if (new[] { 0, -30, 30 }.Any(side =>
                map.HasCollisionRayWithTypes(start + left * side, end + left * side))) continue;
            var goal = new RoomPose(end.X, end.Y, Math.Atan2(forward.Y, forward.X));
            if (plannerAllows is not null && !plannerAllows(goal)) continue;
            if (!cells.Any(c => c.Type != MemoryMapContentType.Unknown && c.Bounds.MinX <= end.X &&
                c.Bounds.MaxX >= end.X && c.Bounds.MinY <= end.Y && c.Bounds.MaxY >= end.Y)) return goal;
            clear ??= goal;
        }
        return clear;
    }

    // Host candidate filter, not a new native planner. Import the same footprints
    // (0x004FDF18..8C) and expanded heading buckets (0x00855528), then ask the
    // existing path-safety recipient 0x004FF936 to inspect the turn and corridor.
    internal static bool ExplorePlannerAllows(NativeLatticePlannerRuntime planner, Vec2 start, double heading, RoomPose goal)
    {
        var profile = PathMotionProfile.Default;
        var path = new List<PathSegment>();
        if (Math.Abs(Math.IEEERemainder(goal.HeadingRad - heading, 2 * Math.PI)) > StraightLinePlanner.PointTurnToleranceRad)
            path.Add(new PathSegment.PointTurn(start.X, start.Y, goal.HeadingRad, StraightLinePlanner.PointTurnToleranceRad,
                profile.PointTurnSpeedRadPerSec, profile.PointTurnAccelRadPerSec2, profile.PointTurnDecelRadPerSec2, true));
        path.Add(new PathSegment.Line(start.X, start.Y, goal.XMm, goal.YMm,
            profile.SpeedMmps, profile.AccelMmps2, profile.DecelMmps2));
        // The native new search uses normal padding after validation (0x004FF0C6);
        // keep the original tighter default for existing path-safety callers.
        return planner.CheckIsPathSafe(path, (float)heading, tightPadding: false);
    }

    private sealed record ExploreBlocker(RoomPose Goal, uint? EngineResult, string Detail, UnexpectedMovementReport? Movement);

    private async Task<CommandResult> Explore(int maxSeconds, CancellationToken token)
    {
        var engine = Robot.Engine;
        if (!engine.Options.C2.MapExplore) return new("not-admitted", false, null, null, "C2:map-explore disabled");
        void Log(string detail) => engine.EmitStackLog($"{CozmoC2Settings.MapExploreName}: {detail}");
        CommandResult Refuse(string reason)
        {
            Log(reason);
            return new("not-admitted", false, null, null, reason);
        }
        var owner = engine.Robot;
        if (owner?.NativeBehaviorRuntime is not { IsRetired: false } runtime || !engine.IsReadyDelivered)
            return CommandResult.NotReady();
        if (!engine.Options.C2.ObstacleMemory) return Refuse("remembered hazard overlay is disabled");
        if (!runtime.Bound.TryGetValue("Hiking_LookInPlace360", out var behavior) ||
            behavior is not NativeSparksLookInPlace scan) return Refuse("native look-around unavailable");
        var initialHazards = engine.RoomMap.Hazards(owner);
        var chargers = new ConcurrentDictionary<uint, byte>();
        var cubes = new ConcurrentDictionary<uint, byte>();
        var faces = new ConcurrentDictionary<int, byte>();
        var visited = new List<Vec2>();
        int legs = 0, attempts = 0;
        var blockers = new List<ExploreBlocker>();
        UnexpectedMovementReport? unexpected = null;
        void Unexpected(UnexpectedMovementReport report) => Volatile.Write(ref unexpected, report);
        uint origin = owner.CurrentOriginId;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(maxSeconds));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        string? interruption = null;
        void Halt(string reason)
        {
            if (Interlocked.CompareExchange(ref interruption, reason, null) == null) stop.Cancel();
        }
        void Cliff(CliffReport report) { if (report.Sensors != CliffSensors.None) Halt("cliff detected"); }
        void Treads(OffTreadsState from, OffTreadsState to) { if (to != OffTreadsState.OnTreads) Halt("picked up or off treads"); }
        void ObjectSeen(RobotObservedObjectReport observation)
        {
            if (observation.Type == (uint)ObjectType.Charger_Basic) chargers.TryAdd(observation.ObjectId, 0);
            if (observation.Family == (uint)ObjectFamily.LightCube) cubes.TryAdd(observation.ObjectId, 0);
        }
        void FaceSeen(RobotObservedFaceReport observation) => faces.TryAdd(observation.FaceId, 0);
        string? Block()
        {
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying || runtime.IsRetired ||
                owner.CurrentOriginId != origin) return "robot or map origin changed";
            if (Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) return "picked up or off treads";
            if (Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow) return "cliff detected";
            if (!Robot.Sensors.CliffSensorEnabled || owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected) != true)
                return "cliff protection is disabled";
            if (Robot.Sensors.OnChargerPlatform || Robot.Sensors.OnChargerContacts) return "on charger";
            return null;
        }
        CommandResult Finish(string reason, bool success)
        {
            Log(reason);
            var newHazards = engine.RoomMap.Hazards(owner).Where(h => !initialHazards.Any(old =>
                old.Origin == h.Origin && old.Type == h.Type && old.ObjectId == h.ObjectId &&
                old.LocalPolygon.SequenceEqual(h.LocalPolygon))).ToArray();
            var report = new { reason, completedLegs = legs, chargerIds = chargers.Keys.Order().ToArray(),
                cubeIds = cubes.Keys.Order().ToArray(), faceIds = faces.Keys.Order().ToArray(), newHazards, blockers };
            return success ? CommandResult.Confirmed(report) : new("interrupted", false, null, null, reason, Report: report);
        }
        if (Interlocked.CompareExchange(ref exploring, 1, 0) != 0) return Refuse("explore already running");
        Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
        Robot.Sensors.CliffDetectedInternal += Cliff;
        Robot.Sensors.OffTreadsStateChangedInternal += Treads;
        engine.RobotObservedObject += ObjectSeen;
        engine.RobotObservedFace += FaceSeen;
        try
        {
            Log($"starting exploration with {maxSeconds} second limit");
            while (true)
            {
                Task<string?> pendingScan;
                using (engine.EnterSynchronousOwner())
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (Block() is { } blocked) return Finish(blocked, false);
                    // Hiking_LookInPlace360 uses the engine's scan core. One
                    // completed S7 iteration is recorded at 0x005E3674..0x005E3724.
                    uint iterations = scan.SearchIterations;
                    Log("looking around in place");
                    pendingScan = runtime.ScanForC2Goal("Hiking_LookInPlace360", () => scan.SearchIterations != iterations, stop.Token);
                }
                string? failure = await pendingScan.ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (failure is not null) return Finish(failure, false);
                Task<AiDriveActionResult> drive;
                RoomPose attemptedGoal;
                using (engine.EnterSynchronousOwner())
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (Block() is { } blocked) return Finish(blocked, false);
                    using var mutation = Robot.LocalizationWorld.EnterPoseMutation();
                    if (ReadWorldPose() is not { } pose || Robot.LocalizationWorld.Maps.Current is not { } map)
                        return Finish("current map unavailable", false);
                    var start = new Vec2(pose.XMm, pose.YMm);
                    visited.Add(start);
                    if (runtime.Manipulation?.GetNativePlanners().Lattice is not { } planner)
                        return Finish("native lattice planner unavailable", false);
                    if (ChooseExploreLeg(map, start, pose.HeadingRad, visited,
                        goal => ExplorePlannerAllows(planner, start, pose.HeadingRad, goal)) is not { } goal)
                    {
                        Log("no clear unexplored leg; scan again until deadline");
                        continue;
                    }
                    attemptedGoal = goal;
                    attempts++;
                    Volatile.Write(ref unexpected, null);
                    visited.Add(new(goal.XMm, goal.YMm));
                    Log(FormattableString.Invariant($"driving leg {attempts} to ({goal.XMm:F0}, {goal.YMm:F0}) mm"));
                    Add("explore-leg", new { leg = attempts, goal.XMm, goal.YMm, goal.HeadingRad, state = "started" });
                    drive = Robot.Motion.QueueAiGotoPoseAsync((float)goal.XMm, (float)goal.YMm, (float)goal.HeadingRad, stop.Token);
                }
                var result = await drive.ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (!result.Admitted || result.OwnerRetired || result.EngineResult != 0)
                {
                    using (engine.EnterSynchronousOwner())
                    {
                        if (Block() is { } blocked) return Finish(blocked, false);
                        var movement = Volatile.Read(ref unexpected);
                        if (result.OwnerRetired || !result.Admitted ||
                            (result.EngineResult != (uint)ActionResult.PathPlanningFailedAbort && movement is null))
                            return Finish($"native drive failed: {result.Detail}, result {result.EngineResult}", false);
                        // Native DriveToPose failure 0x0055AB4C and ReactToUnexpectedMovement
                        // 0x00609B12..92 do not supply a blocker polygon or a reverse drive.
                        // Keep the attempted endpoint as a host-only refused-leg hazard, not
                        // a fabricated native obstacle; leave the native reaction to finish.
                        var blocker = new ExploreBlocker(attemptedGoal, result.EngineResult, result.Detail, movement);
                        blockers.Add(blocker);
                        Log($"leg {attempts} blocked: {result.Detail}, result {result.EngineResult}");
                        Add("explore-leg", new { leg = attempts, state = "blocked", blocker });
                    }
                    while (true)
                    {
                        using (engine.EnterSynchronousOwner())
                        {
                            stop.Token.ThrowIfCancellationRequested();
                            if (Block() is { } blocked) return Finish(blocked, false);
                            if (owner.BehaviorManagerOwner?.CurrentReactionTrigger is null &&
                                !owner.ActionList.ExternalActionsDisabled) break;
                        }
                        await Task.Delay(50, stop.Token).ConfigureAwait(false);
                    }
                    continue;
                }
                legs++;
                Add("explore-leg", new { leg = attempts, state = "completed" });
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            string reason = interruption ?? (token.IsCancellationRequested ? "cancelled" : "time limit reached");
            return Finish(reason, reason == "time limit reached");
        }
        finally
        {
            using (engine.EnterSynchronousOwner())
            {
                Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
                Robot.Sensors.CliffDetectedInternal -= Cliff;
                Robot.Sensors.OffTreadsStateChangedInternal -= Treads;
            }
            engine.RobotObservedObject -= ObjectSeen;
            engine.RobotObservedFace -= FaceSeen;
            Volatile.Write(ref exploring, 0);
        }
    }
}
