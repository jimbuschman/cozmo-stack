using System.Collections.Concurrent;
using System.Text.Json;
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
        LatticeEnvironment? obstacles = null)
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
            // Native continuous footprint test (0x008515F8). Sample the proposed
            // straight corridor at the resolution shipped with the lattice.
            if (obstacles is not null)
            {
                int steps = (int)Math.Ceiling(length / obstacles.Primitives.ResolutionMm);
                bool blocked = false;
                for (int step = 0; step <= steps && !blocked; step++)
                {
                    var point = start + forward * (step * length / steps);
                    blocked = obstacles.IsInCollision((float)point.X, (float)point.Y, (float)direction);
                }
                if (blocked) continue;
            }
            // Check the center and both sides of the intended corridor. The
            // native planner independently checks footprint and obstacle padding.
            if (new[] { 0, -30, 30 }.Any(side =>
                map.HasCollisionRayWithTypes(start + left * side, end + left * side))) continue;
            var goal = new RoomPose(end.X, end.Y, Math.Atan2(forward.Y, forward.X));
            if (!cells.Any(c => c.Type != MemoryMapContentType.Unknown && c.Bounds.MinX <= end.X &&
                c.Bounds.MaxX >= end.X && c.Bounds.MinY <= end.Y && c.Bounds.MaxY >= end.Y)) return goal;
            clear ??= goal;
        }
        return clear;
    }

    private async Task<CommandResult> Explore(int maxSeconds,int limit,CancellationToken token)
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
        var blockedLegs = new List<object>();
        UnexpectedMovementReport? movement = null;
        void Unexpected(UnexpectedMovementReport report) => Volatile.Write(ref movement, report);
        int legs = 0;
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
        async Task<string?> ScanWithFaceLock(uint iterations)
        {
            // C2 only: the shipped reactionTrigger_behavior_map.json binds
            // FacePositionUpdated to AcknowledgeFace (face event reader
            // 0x0060CB84..0x0060CE20). Hold the native named lock through just
            // the scan request and its cleanup, not a leg. The manager's
            // 0x005A27F6 / 0x005A3A52 lock/release leave other triggers intact.
            var manager=owner.BehaviorManagerOwner;
            if(manager is null)return "native reaction manager unavailable";
            string id=CozmoC2Settings.MapExploreName+":scan:"+Guid.NewGuid().ToString("N");
            bool acquired=false;
            bool Current() => ReferenceEquals(engine.Robot,owner) && !owner.Lifetime.Destroying &&
                !runtime.IsRetired && ReferenceEquals(owner.BehaviorManagerOwner,manager);
            try
            {
                Task<string?> pending;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return "scan owner retired";
                    stop.Token.ThrowIfCancellationRequested();
                    var mask=new bool[BehaviorManager.TriggerCount];
                    mask[(int)ReactionTrigger.FacePositionUpdated]=true;
                    acquired=true;
                    manager.DisableReactionsWithLock(id,mask,stopCurrent:false);
                    Log("scan FacePositionUpdated lock held; safety reactions unchanged");
                    if(!Current())return "scan owner retired while acquiring face lock";
                    pending=runtime.ScanForC2Goal("Hiking_LookInPlace360",()=>scan.SearchIterations!=iterations,stop.Token);
                }
                return await pending.ConfigureAwait(false);
            }
            finally
            {
                if(acquired)
                {
                    using(engine.EnterSynchronousOwner())
                        if(Current())manager.RemoveDisableReactionsLock(id);
                    Log("scan ended; own face reaction lock released or owner retired");
                }
            }
        }
        CommandResult Finish(string reason, bool success)
        {
            Log(reason);
            var newHazards = engine.RoomMap.Hazards(owner).Where(h => !initialHazards.Any(old =>
                old.Origin == h.Origin && old.Type == h.Type && old.ObjectId == h.ObjectId &&
                old.LocalPolygon.SequenceEqual(h.LocalPolygon))).ToArray();
            // Host report only: the complete hazard overlay and visited set
            // still feed exploration/planning. Keep the nearest current-map
            // hazards, report omissions, and bound the serialized result.
            WorldPose? pose;
            using(engine.EnterSynchronousOwner())
            using(Robot.LocalizationWorld.EnterPoseMutation()) pose=ReadWorldPose();
            var orderedHazards=newHazards.OrderBy(h=>HazardDistance(h,pose)).ThenBy(h=>h.AgeMs).ToArray();
            int detail=Math.Min(limit,MapDetailLimit);
            JsonElement report;
            while(true)
            {
                var selected=orderedHazards.Where(h=>h.LocalPolygon.Length<=MapMaximumPolygonVertices &&
                    (h.CurrentPolygon?.Length??0)<=MapMaximumPolygonVertices).Take(detail).ToArray();
                var shownChargers=chargers.Keys.Order().Take(detail).ToArray();
                var shownCubes=cubes.Keys.Order().Take(detail).ToArray();
                var shownFaces=faces.Keys.Order().Take(detail).ToArray();
                var shownBlocked=blockedLegs.Take(detail).ToArray();
                var layers=orderedHazards.GroupBy(h=>h.Origin).Take(detail).Select(g=>new {
                    origin=g.Key,hazardCount=g.Count(),hazardsOmitted=g.Count()-selected.Count(h=>h.Origin==g.Key) }).ToArray();
                report=JsonSerializer.SerializeToElement(new { reason,completedLegs=legs,limit,detailLimit=detail,
                    chargerIds=shownChargers,cubeIds=shownCubes,faceIds=shownFaces,newHazards=selected,blockedLegs=shownBlocked,
                    hazardLayers=layers,omitted=new { chargerIds=chargers.Count-shownChargers.Length,
                        cubeIds=cubes.Count-shownCubes.Length,faceIds=faces.Count-shownFaces.Length,
                        newHazards=newHazards.Length-selected.Length,blockedLegs=blockedLegs.Count-shownBlocked.Length,
                        hazardLayers=orderedHazards.Select(h=>h.Origin).Distinct().Count()-layers.Length } },Json);
                if(System.Text.Encoding.UTF8.GetByteCount(report.GetRawText())<=ContextByteLimit)break;
                if(detail==0)throw new InvalidOperationException("Explore report exceeds its fixed response budget.");
                detail/=2;
            }
            return success ? CommandResult.Confirmed(report) : new("interrupted", false, null, null, reason, Report: report);
        }
        if (Interlocked.CompareExchange(ref exploring, 1, 0) != 0) return Refuse("explore already running");
        Robot.Sensors.CliffDetectedInternal += Cliff;
        Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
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
                    pendingScan = ScanWithFaceLock(iterations);
                }
                string? failure = await pendingScan.ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (failure is not null) return Finish(failure, false);
                Task<AiDriveActionResult> drive;
                RoomPose goal;
                using (engine.EnterSynchronousOwner())
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (Block() is { } blocked) return Finish(blocked, false);
                    using var mutation = Robot.LocalizationWorld.EnterPoseMutation();
                    if (ReadWorldPose() is not { } pose || Robot.LocalizationWorld.Maps.Current is not { } map)
                        return Finish("current map unavailable", false);
                    var start = new Vec2(pose.XMm, pose.YMm);
                    visited.Add(start);
                    var manipulation = runtime.Manipulation;
                    if (manipulation?.Planner is not { } planner || owner.CarryingOwner is not { } carrying)
                        return Finish("native planner or carrying state unavailable", false);
                    // ComputePath imports the current world before validating goals
                    // at 0x004FD2B0..0x004FD382. Isolate the chooser's buckets
                    // from the native planner worker while using the same inputs.
                    var obstacles = new LatticeEnvironment(planner.Env.Primitives);
                    if (!obstacles.ImportBlockWorldObstaclesWithCarrying(manipulation.World,
                        () => LatticeCarryingState.FromRaw(carrying.CarriedObjectId), false))
                        return Finish("native obstacle import failed", false);
                    if (ChooseExploreLeg(map, start, pose.HeadingRad, visited, obstacles) is not { } next)
                    {
                        Log("no clear unexplored leg; scanning again until the time limit");
                        continue;
                    }
                    goal = next;
                    visited.Add(new(goal.XMm, goal.YMm));
                    Log(FormattableString.Invariant($"driving leg {legs + 1} to ({goal.XMm:F0}, {goal.YMm:F0}) mm"));
                    Add("explore-leg", new { leg = legs + 1, goal.XMm, goal.YMm, goal.HeadingRad, state = "started" });
                    Volatile.Write(ref movement, null);
                    drive = Robot.Motion.QueueAiGotoPoseAsync((float)goal.XMm, (float)goal.YMm, (float)goal.HeadingRad, stop.Token);
                }
                var result = await drive.ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (!result.Admitted || result.OwnerRetired || result.EngineResult != 0)
                {
                    var obstruction = Volatile.Read(ref movement);
                    if (!result.Admitted || result.OwnerRetired || (obstruction is null && result.EngineResult != 0x03000013u))
                        return Finish($"native drive failed: {result.Detail}, result {result.EngineResult}", false);
                    // Native UnexpectedMovement places its side-specific obstacle
                    // (0x0063E6D4..0x0063EAF0) and runs the lift-safe reaction
                    // (0x00609B12..0x00609B92). A refusal before motion has no
                    // physical obstacle location. Exclude its goal in this run.
                    var blocker = new { goal, result.EngineResult, movement = obstruction };
                    blockedLegs.Add(blocker);
                    Add("explore-leg", new { state = "blocked", blocker });
                    Task<AiDriveActionResult>? retreat = null;
                    using (engine.EnterSynchronousOwner())
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        if (Block() is { } blocked) return Finish(blocked, false);
                        // C2 only selects a retreat for a measured front obstruction.
                        // Use the native backing action and its distance/speed from
                        // 0x00605332..0x0060536C, with the engine reaction retaining priority.
                        if (obstruction?.Side == UnexpectedMovementSide.Front && !owner.ActionList.ExternalActionsDisabled &&
                            runtime.Manipulation is { Planner: { } backend } m && owner.CarryingOwner is { } carried)
                        {
                            using var mutation = m.World.EnterPoseMutation();
                            if (ReadWorldPose() is { } here)
                            {
                                var rear = new LatticeEnvironment(backend.Env.Primitives);
                                bool clear = rear.ImportBlockWorldObstaclesWithCarrying(m.World,
                                    () => LatticeCarryingState.FromRaw(carried.CarriedObjectId), false);
                                for (double d = 0; clear && d < -ReactToCliffBehavior.BackUpDistanceMm + rear.Primitives.ResolutionMm;
                                    d += rear.Primitives.ResolutionMm)
                                {
                                    double distance = Math.Min(d, -ReactToCliffBehavior.BackUpDistanceMm);
                                    clear = !rear.IsInCollision((float)(here.XMm-distance*Math.Cos(here.HeadingRad)),
                                        (float)(here.YMm-distance*Math.Sin(here.HeadingRad)), (float)here.HeadingRad);
                                }
                                if (clear) retreat = Robot.Motion.QueueAiDriveStraightAsync(ReactToCliffBehavior.BackUpDistanceMm,
                                    ReactToCliffBehavior.BackUpSpeedMmps, true, stop.Token);
                            }
                        }
                    }
                    if (retreat is not null)
                    {
                        var backed = await retreat.ConfigureAwait(false);
                        Add("explore-leg", new { state = "back-off", backed.Admitted, backed.EngineResult, backed.Detail });
                        if (backed.OwnerRetired) return Finish("owner retired during back-off", false);
                    }
                    continue;
                }
                legs++;
                Add("explore-leg", new { leg = legs, state = "completed" });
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
                Robot.Sensors.CliffDetectedInternal -= Cliff;
                Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
                Robot.Sensors.OffTreadsStateChangedInternal -= Treads;
            }
            engine.RobotObservedObject -= ObjectSeen;
            engine.RobotObservedFace -= FaceSeen;
            Volatile.Write(ref exploring, 0);
        }
    }
}
