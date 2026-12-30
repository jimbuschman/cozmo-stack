using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Room;
using Cozmo.Room.Map;
using RoomPose2 = Cozmo.Room.Pose2;
using RoomPlace = Cozmo.Room.RoomPlace;

namespace Cozmo.Bridge;

// C2:room-frame navigation. The room grid is filled from what the engine already knows (its memory map),
// the floor he drives over, and cliffs and bumps; it is written only while he is localized. Room goals are
// planned on the grid and driven leg by leg through the engine's own go-to-pose, so its path follower and
// safety reactions stay in charge. Everything reports what physically happened.
public sealed partial class CozmoBridge
{
    private readonly OccupancyGrid roomGrid = new();
    private CancellationTokenSource? roomLoopStop;
    private DateTimeOffset roomGridSavedAt;
    private int roomGridSavedRevision = -1;
    private RoomPose2? roomLastFootprint;
    private bool roomWasOnCharger;
    private int roomNavBusy;
    private int roomContacts;

    // Cozmo's tread footprint and where his front cliff sensors and bumper sit (host estimates, mm).
    private const double BodyLengthMm = 70, BodyWidthMm = 55, FrontMm = 45;

    private void StartRoomLoop()
    {
        roomLoopStop = new CancellationTokenSource();
        var token = roomLoopStop.Token;
        Robot.Sensors.CliffDetected += OnRoomCliff;
        Robot.Sensors.UnexpectedMovementDetected += OnRoomBump;
        Robot.Sensors.WheelSlipDetected += OnRoomWheelSlip;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(1000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                try { IntegrateEngineMap(); SaveGrid(force: false); }
                catch (Exception e) when (e is not OutOfMemoryException)
                { Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: map update failed: {e.Message}"); }
            }
        });
    }

    private void StopRoomLoop()
    {
        Robot.Sensors.CliffDetected -= OnRoomCliff;
        Robot.Sensors.UnexpectedMovementDetected -= OnRoomBump;
        Robot.Sensors.WheelSlipDetected -= OnRoomWheelSlip;
        roomLoopStop?.Cancel();
        SaveGrid(force: true);
    }

    // ---------- grid inputs ----------

    private void IntegrateEngineMap()
    {
        if (disposed || room.MapRadiusMm is not { } radius || Robot.Engine.ConnectionState != 2) return;
        uint origin; MemoryMapCell[] cells; double ex, ey;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            var world = Robot.LocalizationWorld;
            using var poseRead = world.EnterPoseMutation();
            var pose = ReadWorldPose();
            if (pose is null || world.Maps.CurrentOrigin != pose.OriginId || world.Maps.Current is not { } map) return;
            origin = pose.OriginId; ex = pose.XMm; ey = pose.YMm;
            (_, cells) = map.Tree.CaptureCells(pose.XMm, pose.YMm, radius);
        }
        if (!room.CanMap) return;
        var now = timeProvider.GetUtcNow();
        var free = new HashSet<(int, int)>(); var obstacle = new HashSet<(int, int)>(); var drop = new HashSet<(int, int)>();
        var chargerStamp = new HashSet<(int, int)>();
        foreach (var cell in cells)
        {
            var set = cell.Type switch
            {
                MemoryMapContentType.ClearOfObstacle or MemoryMapContentType.ClearOfCliff or MemoryMapContentType.ObstacleChargerRemoved => free,
                // Edge cells are not obstacles: on a wood floor they are mostly grain lines (hardware 2026-12-14). Real
                // obstacles come from the engine's obstacle types and from bumps; drops from the cliff sensor.
                MemoryMapContentType.ObstacleObservable or MemoryMapContentType.ObstacleProx or MemoryMapContentType.ObstacleUnrecognized => obstacle,
                MemoryMapContentType.ObstacleCharger => chargerStamp,
                MemoryMapContentType.Cliff => drop,
                _ => null,
            };
            if (set is null) continue;
            var b = cell.Bounds;
            double step = OccupancyGrid.CellMm * 0.7;
            for (double x = b.MinX + step / 2; x < b.MaxX; x += step)
                for (double y = b.MinY + step / 2; y < b.MaxY; y += step)
                    if ((x - ex) * (x - ex) + (y - ey) * (y - ey) <= radius * radius &&
                        room.ToRoom(origin, new RoomPose2(x, y, 0)) is { } r) set.Add(OccupancyGrid.Index(r.X, r.Y));
        }
        // Robot trials 2026-12-17: go-home kept failing "no way there on his map" next to the charger. The engine stamps
        // the charger where it last saw it in its own frame; each time his room pose was off (358 mm on one docking),
        // the stamp landed on open floor, and two rows of them beside the approach lane closed it. His room map knows
        // where the charger is: keep only stamps on its real footprint.
        if (room.Room?.ChargerRoom is { } chargerRoom)
            obstacle.UnionWith(chargerStamp.Where(c => OnChargerBody(chargerRoom, OccupancyGrid.Centre(c.Item1, c.Item2))));
        // The engine's own copies of cliffs read while docking (see OnRoomCliff) are the ramp, not drops.
        roomDockCliffs.RemoveRampCells(drop);
        roomDockCliffs.RemoveRampCells(obstacle);
        // Those copies stay in his engine frame, so each correction of his room pose stamps them somewhere new: by 2026-12-22
        // all 224 drops on his living-room map lay within 35 cm of the charger, and he thought himself boxed in by them. Near
        // the charger only the cliff event itself (RoomCliff) marks a drop.
        if (room.Room?.ChargerRoom is { } dock)
            drop.RemoveWhere(c => NearCharger(dock, OccupancyGrid.Centre(c.Item1, c.Item2)));
        // Order matters: obstacles and drops win over clear on shared cells.
        roomGrid.ObserveCells(free.Except(obstacle).Except(drop), Evidence.SeenFree, now);
        roomGrid.ObserveCells(obstacle, Evidence.SeenObstacle, now);
        roomGrid.ObserveCells(drop, Evidence.Cliff, now);
    }

    private void RoomFootprint()
    {
        if (!room.CanMap || room.Current is not { } c) return;
        if (roomLastFootprint is { } last && last.DistanceTo(c.Pose) < 10 && last.HeadingTo(c.Pose) < 0.1) return;
        roomLastFootprint = c.Pose;
        roomGrid.ObserveCells(OccupancyGrid.CellsInFootprint(c.Pose, BodyLengthMm, BodyWidthMm), Evidence.DroveOver, timeProvider.GetUtcNow());
    }

    // Engine-thread events go through the room inbox (CozmoBridge.Room RoomPost): the engine never waits for the map.
    private void OnRoomCliff(CliffReport report) => RoomPost(() => RoomCliff(report));

    private void RoomCliff(CliffReport report)
    {
        if (report.Sensors == CliffSensors.None) return;
        Interlocked.Increment(ref roomContacts);
        if (!room.CanMap || room.Current is not { } c) return;
        // The cliff sensors sit at his front edge: the spot is a box round that edge, widened by the margin each way.
        if (roomDockCliffs.TakeIfDocking(OccupancyGrid.CellsInFootprint(c.Pose, 2 * DockCliffMarginMm, BodyWidthMm + 2 * DockCliffMarginMm,
                FrontMm), timeProvider.GetUtcNow()))
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: cliff while docking at ({c.Pose.X:F0}, {c.Pose.Y:F0}): the ramp, not marked");
            return;
        }
        // Whoever drives him on (cozmo-mind's own docking included): standing on the charger, the edge ahead is its ramp.
        if (room.Room?.ChargerRoom is { } dock && StandingOnCharger(dock, c.Pose))
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: cliff on the charger at ({c.Pose.X:F0}, {c.Pose.Y:F0}): the ramp, not marked");
            return;
        }
        roomGrid.ObserveCells(OccupancyGrid.CellsInFootprint(c.Pose, 30, BodyWidthMm, FrontMm + 15), Evidence.Cliff, timeProvider.GetUtcNow());
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: cliff marked ahead of ({c.Pose.X:F0}, {c.Pose.Y:F0})");
    }

    // Hardware 2026-12-15: climbing the ramp registers as unexpected movement on most docks; each was marked as a bump
    // ahead of him, and over many docks a wall of them grew down the charger's lane. From the charger or just in front
    // of it explore-room then found no reachable frontier at all ("no more edges of unknown ground").
    internal const double RampBackMm = -60, RampHalfWidthMm = 50, LaneLengthMm = 260, LaneCentreMm = -90;

    // Cliff readings while docking (the ramp under him) are not drops. Only those spots are left out of the map, so a
    // real drop beside a charger (one on a desk near its edge) is still mapped.
    private readonly DockCliffFilter roomDockCliffs = new();
    internal const double DockCliffMarginMm = 40;
    // Where the engine puts its collision obstacle (UnexpectedMovementResponse.ObstacleInRobotFrame): a 20 mm deep box
    // 25 mm past the front or back offset, or past the side offset turned sideways. Furthest reach each way from his centre:
    // behind 55.9 + 25 + 10 = 91 mm, to the side 27.1 + 25 + 10 = 62 mm.
    private const double CollisionDepthMm = 20;
    internal static readonly double DockBumpReachMm = -UnexpectedMovementResponse.BackOffsetMm + UnexpectedMovementResponse.ClearanceMm + CollisionDepthMm * 1.5,
        DockBumpWidthMm = 2 * (UnexpectedMovementResponse.SideOffsetMm + UnexpectedMovementResponse.ClearanceMm + CollisionDepthMm * 1.5);
    private void RoomDockBegin() => roomDockCliffs.Begin();
    private void RoomDockEnd() => roomDockCliffs.End(timeProvider.GetUtcNow());

    /// <summary>On the charger or its ramp (charger frame: the ramp's lip is near x=-45).</summary>

    internal const double ChargerBackMm = 120, ChargerHalfWidthMm = 60;
    /// <summary>A room point on the charger itself (charger frame: from the ramp lip back to its rear, body-wide).</summary>
    internal static bool OnChargerBody(RoomPose2 charger, (double X, double Y) p)
    {
        var q = charger.Inverse().Compose(new RoomPose2(p.X, p.Y, 0));
        return q.X >= RampBackMm && q.X <= ChargerBackMm && Math.Abs(q.Y) <= ChargerHalfWidthMm;
    }

    internal const double NearChargerMm = 350;
    internal static bool NearCharger(RoomPose2 charger, (double X, double Y) p) =>
        charger.DistanceTo(new RoomPose2(p.X, p.Y, 0)) <= NearChargerMm;

    /// <summary>His body is over the charger (80 mm wide, 96 mm deep), with room for a few cm of pose error.</summary>
    internal static bool StandingOnCharger(RoomPose2 charger, RoomPose2 robot)
    {
        var q = charger.Inverse().Compose(robot);
        return q.X is >= -40 and <= 110 && Math.Abs(q.Y) <= 75;
    }

    internal static bool OnChargerRamp(RoomPose2 charger, RoomPose2 robot)
    {
        var q = charger.Inverse().Compose(robot);
        return q.X > RampBackMm && Math.Abs(q.Y) < RampHalfWidthMm;
    }

    /// <summary>The lane he just drove up to mount: body-wide, from the ramp's top out to about 20 cm in front.</summary>
    internal static IEnumerable<(int I, int J)> ChargerLaneCells(RoomPose2 charger) =>
        OccupancyGrid.CellsInFootprint(charger.Compose(new RoomPose2(LaneCentreMm, 0, 0)), LaneLengthMm, BodyWidthMm + 10);

    private void RoomChargerLanding(bool onCharger)
    {
        bool landed = onCharger && !roomWasOnCharger;
        roomWasOnCharger = onCharger;
        if (!landed || !room.CanMap || room.Room?.ChargerRoom is not { } charger) return;
        var cells = ChargerLaneCells(charger).ToArray();
        var now = timeProvider.GetUtcNow();
        roomGrid.ObserveCells(cells, Evidence.DroveOver, now);
        roomGrid.ObserveCells(cells, Evidence.DroveOver, now);
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: on the charger: marked the {cells.Length}-cell lane he came up as driven over");
    }

    /// <summary>
    /// How far his wheels drove him forward or back while his body did not follow, for the bump report's stall. Only the
    /// average of the two treads moves his position: a stalled turn in place spins them opposite ways and moves nothing
    /// (robot trials 2026-12-18: a turn stuck on the ramp gave twenty 70 mm "slips" from the faster tread, his certainty
    /// went from 15 mm to 2 m, and he could not find the charger in five trials).
    /// </summary>
    internal static double SlippedWheelMm(UnexpectedMovementReport r)
    {
        double speed = Math.Abs((r.AverageLeftMmps + r.AverageRightMmps) / 2);
        double seconds = r.StartTimestamp != 0 && r.Timestamp > r.StartTimestamp ? (r.Timestamp - r.StartTimestamp) / 1000.0 : r.Count * 0.03;
        return speed * seconds;
    }

    internal static bool EngineRewound(UnexpectedMovementReport r) => r.Side != UnexpectedMovementSide.Unknown;

    private void OnRoomWheelSlip(double mm)
    {
        var at = timeProvider.GetUtcNow();
        RoomPost(() => room.Slipped(at, mm));
    }

    private void OnRoomBump(UnexpectedMovementReport report)
    {
        var at = timeProvider.GetUtcNow();
        RoomPost(() => RoomBump(report, at));
    }

    private readonly RecentBumps roomBumps = new();
    private sealed record PendingBump(DateTimeOffset At, UnexpectedMovementSide Side);
    private volatile PendingBump? roomBumpPending; // set by the room inbox, taken by the engine thread

    /// <summary>The engine puts his pose back to before the stall as it reports one: take it once that has come through.</summary>
    private void SettleBump(EngineRobotState s)
    {
        if (roomBumpPending is not { } b || timeProvider.GetUtcNow() - b.At < TimeSpan.FromMilliseconds(150)) return;
        roomBumpPending = null;
        double ahead = FrontMm + 10, beside = BodyWidthMm / 2 + 10;
        var body = Enumerable.Range(-2, 5).Select(k => k * BodyWidthMm / 4).Select(k => b.Side switch
        {
            UnexpectedMovementSide.Back => (-ahead, k), UnexpectedMovementSide.Left => (k, beside), UnexpectedMovementSide.Right => (k, -beside),
            _ => (ahead, k),
        }).ToArray();
        roomBumps.Add(s.Pose.OriginId, new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad), body, b.At);
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: bump ({b.Side}) remembered from where he stands");
    }

    /// <summary>His room map with what he ran into lately laid over it.</summary>
    private GridSnapshot PlanningMap()
    {
        var now = timeProvider.GetUtcNow(); var map = roomGrid.Snapshot(now);
        return room.Current is { } c && roomLastState is { } s
            ? roomBumps.Over(map, c.Pose, new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad), s.Pose.OriginId, now) : map;
    }

    private void RoomBump(UnexpectedMovementReport report, DateTimeOffset at)
    {
        Interlocked.Increment(ref roomContacts);
        // With the reaction on, the engine rewinds his pose to before the stall (UnexpectedMovementDetector.Respond: side
        // known); with it held off (docking) the side is Unknown and odometry kept the ground he never covered.
        room.Slipped(at, SlippedWheelMm(report), rewound: EngineRewound(report));
        bool docking = room.Current is { } here && (roomDockCliffs.TakeIfDocking(OccupancyGrid.CellsInFootprint(here.Pose, 1, 1), at) ||
            (room.Room?.ChargerRoom is { } dock && OnChargerRamp(dock, here.Pose)));
        if (!docking) roomBumpPending = new(at, report.Side);
        if (!room.CanMap || room.Current is not { } c) return;
        // Robot trials 2026-12-16: every ramp stall while docking is an unexpected movement, and the engine adds its own
        // collision obstacle ahead of or behind him (UnexpectedMovement.ObstacleInRobotFrame, up to ~57 mm out, after
        // rewinding his pose). Copied in from the engine map, those walled off the spot in front of the charger and
        // go-home failed "no way there on his map". A bump while docking is the ramp: leave that spot out of the map.
        if (roomDockCliffs.TakeIfDocking(OccupancyGrid.CellsInFootprint(c.Pose, 2 * (DockBumpReachMm + DockCliffMarginMm),
                DockBumpWidthMm + 2 * DockCliffMarginMm), timeProvider.GetUtcNow()))
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: bump ({report.Side}) while docking at ({c.Pose.X:F0}, {c.Pose.Y:F0}): the ramp, not marked");
            return;
        }
        if (room.Room?.ChargerRoom is { } ch && OnChargerRamp(ch, c.Pose))
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: bump ({report.Side}) on the charger ramp at ({c.Pose.X:F0}, {c.Pose.Y:F0}) not marked");
            return;
        }
        var cells = report.Side switch
        {
            UnexpectedMovementSide.Back => OccupancyGrid.CellsInFootprint(c.Pose, 20, BodyWidthMm, -(FrontMm + 10)),
            UnexpectedMovementSide.Left => OccupancyGrid.CellsInFootprint(c.Pose.Compose(new RoomPose2(0, 0, Math.PI / 2)), 20, BodyLengthMm, BodyWidthMm / 2 + 10),
            UnexpectedMovementSide.Right => OccupancyGrid.CellsInFootprint(c.Pose.Compose(new RoomPose2(0, 0, -Math.PI / 2)), 20, BodyLengthMm, BodyWidthMm / 2 + 10),
            _ => OccupancyGrid.CellsInFootprint(c.Pose, 20, BodyWidthMm, FrontMm + 10),
        };
        roomGrid.ObserveCells(cells, Evidence.Contact, timeProvider.GetUtcNow());
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: bump ({report.Side}) marked near ({c.Pose.X:F0}, {c.Pose.Y:F0})");
    }

    private void LoadGrid(uint serial)
    {
        var path = OccupancyGrid.PathFor(Robot.Engine.Options.FilesPath, serial);
        if (File.Exists(path)) roomGrid.Load(path); else roomGrid.Clear();
        roomGridSavedRevision = roomGrid.Revision;
        roomUnreachable.Load(UnreachableSpots.PathFor(path));
    }

    private readonly UnreachableSpots roomUnreachable = new();

    private void SaveGrid(bool force)
    {
        if (roomMapSerial == 0 || roomGrid.Revision == roomGridSavedRevision) return;
        var now = timeProvider.GetUtcNow();
        if (!force && now - roomGridSavedAt < TimeSpan.FromSeconds(60)) return;
        try
        {
            roomGrid.Save(OccupancyGrid.PathFor(Robot.Engine.Options.FilesPath, roomMapSerial));
            roomGridSavedAt = now; roomGridSavedRevision = roomGrid.Revision;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not save grid: {e.Message}"); }
    }

    // ---------- what the mind reads ----------

    private static readonly (string Name, double Deg)[] Directions =
        [("ahead", 0), ("ahead-left", 45), ("left", 90), ("behind-left", 135), ("behind", 180), ("behind-right", -135), ("right", -90), ("ahead-right", -45)];

    internal object RoomMapView(double radiusMm)
    {
        var snap = room.Snapshot();
        var now = timeProvider.GetUtcNow();
        var grid = PlanningMap();
        object? around = null, frontiers = null, charger = null;
        if (room.Current is { } cur)
        {
            around = Directions.Select(d =>
            {
                double a = cur.Pose.Theta + d.Deg * Math.PI / 180, dist = 0; string what = "nothing within range";
                for (dist = 30; dist <= radiusMm; dist += OccupancyGrid.CellMm / 2)
                {
                    var (i, j) = OccupancyGrid.Index(cur.Pose.X + dist * Math.Cos(a), cur.Pose.Y + dist * Math.Sin(a));
                    var st = grid[i, j];
                    if (st == CellState.Free) continue;
                    what = st switch { CellState.Occupied => "something in the way", CellState.Drop => "a drop", _ => "unknown ground" };
                    break;
                }
                return new { direction = d.Name, clearForMm = Math.Round(Math.Min(dist, radiusMm)), then = what };
            }).ToArray();
            var home = room.Room?.ChargerRoom;
            frontiers = RoomPlanner.Frontiers(grid, cur.Pose, home).Take(6).Select(f => new
            {
                f.Id, kind = f.Stale ? "not seen for a while" : "edge of the unknown",
                atMm = new { x = Math.Round(f.Centroid.X), y = Math.Round(f.Centroid.Y) },
                straightMm = Math.Round(Math.Sqrt(Math.Pow(f.Centroid.X - cur.Pose.X, 2) + Math.Pow(f.Centroid.Y - cur.Pose.Y, 2))),
                pathMm = Math.Round(f.PathCost), sizeCm2 = f.Size * 4,
                viewFrom = RoomPoseView(f.ViewPose),
            }).ToArray();
            if (home is { } h)
            {
                double dx = h.X - cur.Pose.X, dy = h.Y - cur.Pose.Y;
                charger = new
                {
                    distanceMm = Math.Round(Math.Sqrt(dx * dx + dy * dy)),
                    bearingDeg = Math.Round(Pose2Wrap(Math.Atan2(dy, dx) - cur.Pose.Theta) * 180 / Math.PI),
                };
            }
        }
        var counts = grid.Known.GroupBy(k => k.State).ToDictionary(g => g.Key.ToString().ToLowerInvariant(), g => g.Count());
        return new
        {
            room = RoomView(),
            around,
            chargerFromHere = charger,
            frontiers,
            places = (room.Room?.Places ?? []).Select(p => new { p.Name, pose = RoomPoseView(p.Pose), labelled = p.LabelledUtc }).ToArray(),
            grid = new { cellMm = OccupancyGrid.CellMm, known = counts, note = "free/blocked from his engine's map, floor he drove over, bumps and cliffs; written only while localized" },
        };
    }

    private static double Pose2Wrap(double a) => RoomPose2.Wrap(a);

    // ---------- actions ----------

    private sealed record RoomMoveReport(bool Arrived, string StopReason, int Legs, double DistanceMm, object? FinalPose, int Relocalizations, int Replans);

    private async Task<CommandResult> RoomCommand(Func<CancellationToken, Task<CommandResult>> body, CancellationToken token)
    {
        if (!RoomEnabled) return new("not-admitted", false, null, null, "C2:room-frame disabled");
        if (Interlocked.CompareExchange(ref roomNavBusy, 1, 0) != 0) return new("not-admitted", false, null, null, "another room action is running");
        try { return await body(token).ConfigureAwait(false); }
        finally { Volatile.Write(ref roomNavBusy, 0); }
    }

    private string? PhysicalStop()
    {
        if (Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow) return "cliff";
        if (Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) return "picked up or off his treads";
        return null;
    }

    // A native reaction (a bump, a pickup) holds external actions for a moment; a room move started then is refused
    // (hardware 2026-12-14: a bump's reaction made relocalize's head move fail and ended the explore). Wait it out.
    private static readonly TimeSpan ReactionWait = TimeSpan.FromSeconds(8);

    private async Task<bool> WaitForActions(CancellationToken token)
    {
        var until = timeProvider.GetUtcNow() + ReactionWait;
        while (true)
        {
            using (Robot.Engine.EnterSynchronousOwner())
                if (Robot.Engine.Robot is not { } owner || !owner.ActionList.ExternalActionsDisabled) return true;
            if (timeProvider.GetUtcNow() > until) return false;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    private async Task<(bool Ok, string? Why)> RoomDrive(RoomPose2 roomTarget, CancellationToken token)
    {
        if (!await WaitForActions(token).ConfigureAwait(false)) return (false, "a reaction kept hold of him");
        if (room.ToEngine(roomTarget) is not { } e) return (false, "no room pose");
        Task<AiDriveActionResult> drive;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            if (PhysicalStop() is { } stop) return (false, stop);
            drive = Robot.Motion.QueueAiGotoPoseAsync((float)e.X, (float)e.Y, (float)e.Theta, token);
        }
        var r = await drive.ConfigureAwait(false);
        if (!r.Admitted) return (false, "drive not admitted: " + r.Detail);
        if (r.OwnerRetired) return (false, "robot connection changed");
        return r.EngineResult == 0 ? (true, null) : (false, $"drive failed ({(r.EngineResult is { } code ? Enum.GetName((NativeActionResultName)code) : "?")}): {r.Detail}");
    }

    private async Task<bool> RoomStraight(double mm, CancellationToken token)
    {
        if (!await WaitForActions(token).ConfigureAwait(false)) return false;
        Task<AiDriveActionResult> drive;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            if (PhysicalStop() is not null) return false;
            drive = Robot.Motion.QueueAiDriveStraightAsync((float)mm, 40, false, token);
        }
        var r = await drive.ConfigureAwait(false);
        return r.Admitted && r.EngineResult == 0;
    }

    private async Task<bool> RoomTurn(double radians, CancellationToken token)
    {
        if (!await WaitForActions(token).ConfigureAwait(false)) return false;
        Task<AiTurnActionResult> turn;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            if (PhysicalStop() is not null) return false;
            turn = Robot.Motion.QueueAiTurnInPlaceAsync((float)radians, TurnInPlaceAction.DefaultMaxSpeed, TurnInPlaceAction.DefaultAccel,
                absolute: false, cancellationToken: token);
        }
        var r = await turn.ConfigureAwait(false);
        return r.Admitted && r.EngineResult == 0;
    }

    private async Task<bool> RoomHead(double radians, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!await WaitForActions(token).ConfigureAwait(false)) return false;
            Task<AiHeadActionResult> head;
            using (Robot.Engine.EnterSynchronousOwner()) head = Robot.Motion.QueueAiHeadAngleAsync((float)radians, token);
            var r = await head.ConfigureAwait(false);
            if (r.Admitted && r.EngineResult == 0) return true;
        }
        return false;
    }

    // Long enough for the still settle (300 ms) plus one processed frame (400 ms) and the engine's map.
    private static readonly TimeSpan LookPause = TimeSpan.FromMilliseconds(1100);

    /// <summary>Slow look-around at two head angles until localized (or, from lost, at least placed).</summary>
    private async Task<(bool Ok, string Why, int Views)> RoomRelocalize(TimeSpan budget, CancellationToken token)
    {
        var start = timeProvider.GetUtcNow();
        bool wasLost = room.Snapshot().State == RoomLocalization.Lost;
        if (!room.Snapshot().HasRoom) return (false, "no room yet: sit him on the charger, or let him see it from two spots", 0);
        if (room.Snapshot().State == RoomLocalization.Localized) return (true, "already localized", 0);
        int views = 0, blocked = 0; double dir = 1;
        foreach (double head in new[] { 0.0, -0.3 })
        {
            if (!await RoomHead(head, token).ConfigureAwait(false)) return (false, "head move failed", views);
            for (int k = 0; k < 8; k++)
            {
                await Task.Delay(LookPause, token).ConfigureAwait(false);
                views++;
                var st = room.Snapshot().State;
                if (st == RoomLocalization.Localized) return (true, "localized", views);
                if (timeProvider.GetUtcNow() - start > budget)
                    return (st != RoomLocalization.Lost, st == RoomLocalization.Lost ? $"still lost when time ran out after {views} of 16 views (a full look takes about 40 s)" : "placed, but only roughly", views);
                if (PhysicalStop() is { } stop) return (false, stop, views);
                // Robot session 2026-12-17: one blocked turn (MOTOR_STOPPED_MAKING_PROGRESS against furniture) ended the whole
                // look and go-home fell back to a blind search. Turn the other way instead; give up only if that keeps failing.
                if (!await RoomTurn(dir * Math.PI / 4, token).ConfigureAwait(false))
                {
                    if (PhysicalStop() is { } why) return (false, why, views);
                    if (++blocked >= 3) return (false, $"turns kept being blocked ({blocked} times); something is close around him", views);
                    Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: look-around turn blocked; turning the other way");
                    dir = -dir;
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }
            }
        }
        // Turning in place never moves him, so one charger sighting cannot get its independent second (hardware
        // 2026-12-14: lost 25 cm from a visible charger after a full look). Face the charger, step 6 cm, look again.
        if (room.Snapshot().State == RoomLocalization.Lost && room.LastChargerSighting is { } seen &&
            timeProvider.GetUtcNow() - seen.At < TimeSpan.FromSeconds(60) && roomLastState is { } now && now.Pose.OriginId == seen.OriginId)
        {
            for (int step = 0; step < 2 && room.Snapshot().State == RoomLocalization.Lost; step++)
            {
                if (PhysicalStop() is { } stop) return (false, stop, views);
                var e = roomLastState!;
                double dx = seen.ChargerInOrigin.X - e.Pose.X, dy = seen.ChargerInOrigin.Y - e.Pose.Y, range = Math.Sqrt(dx * dx + dy * dy);
                double face = Math.Atan2(dy, dx), move = range > 220 ? 60 : -60;
                // A plain turn and straight drive: the path planner refuses in clutter.
                if (!await RoomTurn(RoomPose2.Wrap(face - e.PoseAngleRad), token).ConfigureAwait(false)) break;
                if (!await RoomStraight(move, token).ConfigureAwait(false)) break;
                await Task.Delay(LookPause, token).ConfigureAwait(false);
                views++;
            }
        }
        var final = room.Snapshot().State;
        return final switch
        {
            RoomLocalization.Localized => (true, "localized", views),
            RoomLocalization.Uncertain => (true, wasLost ? "placed, but only roughly" : "still only roughly placed after a full look", views),
            _ => (false, "still lost after a full look at two head angles; nothing he saw matched his room closely enough", views),
        };
    }

    // Robot session 2026-12-15 (living-room floor): the desk-era 600 mm probe kept him within a step of known floor;
    // on the floor his front cliff sensor and bump stop guard the unknown part, so legs reach further past the edge.
    private const double ProbeBeyondMm = 400, ProbeMaxMm = 1200, ProbeSpacingMm = 120;
    internal const double LostLegMm = 350, LostTurnRad = 100 * Math.PI / 180;
    internal const int LostLegsMax = 6;

    private async Task<RoomMoveReport> RoomGoTo((double X, double Y) target, double? heading, bool allowUnknown, TimeSpan budget, CancellationToken token,
        bool onBestGuess = false)
    {
        var start = timeProvider.GetUtcNow();
        int legs = 0, relocs = 0, replans = 0, failures = 0; double dist = 0;
        RoomPose2? prev = room.Current?.Pose;
        RoomMoveReport Done(bool ok, string why) => new(ok, why, legs, Math.Round(dist), RoomPoseView(room.Current?.Pose), relocs, replans);
        void Track() { if (room.Current?.Pose is { } p) { if (prev is { } q) dist += q.DistanceTo(p); prev = p; } }
        while (true)
        {
            if (timeProvider.GetUtcNow() - start > budget) return Done(false, "out of time");
            if (PhysicalStop() is { } stop) return Done(false, stop);
            var state = room.Snapshot().State;
            // Robot sessions 2026-12-15: relocalizing (spinning) before trips made him more lost, not less. Unsure, he drives
            // on and recognition corrects him as he goes; lost, there is no room pose to drive to, and the caller decides.
            if (state == RoomLocalization.Lost && !(onBestGuess && room.Current is not null))
                return Done(false, "lost: no room pose to plan from (explore-room keeps mapping while lost)");
            if (room.Current is not { } cur) return Done(false, "no room pose");
            if (cur.Pose.DistanceTo(new RoomPose2(target.X, target.Y, 0)) <= 35 &&
                (heading is not { } hh || Math.Abs(RoomPose2.Wrap(cur.Pose.Theta - hh)) < 0.2))
                return Done(true, "arrived");
            var plan = RoomPlanner.Plan(PlanningMap(), cur.Pose, target, heading,
                allowUnknown ? UnknownPolicy.AllowCostly : UnknownPolicy.Avoid);
            if (plan is null)
                return Done(false, allowUnknown ? "no way there on his map" : "no way there over floor he knows; try allowUnknown or explore first");
            int contactsBefore = Volatile.Read(ref roomContacts);
            bool replan = false;
            for (int k = 0; k < plan.Legs.Count; k++)
            {
                // Robot session 2026-12-15 run 27: "uncertain and far from the target" also refused each leg, so every explore
                // target (40-120 cm out) replanned seven times in 0.3 s and he drove nothing. Unsure, he drives on; recognition
                // corrects him and the next plan starts from the corrected pose. Only lost stops a trip.
                // Robot trials 2026-12-18: on his best guess he is lost by definition; stopping here replanned seven times in
                // a row and he drove 0 mm ("kept having to replan"). Driving on his best guess means driving while lost.
                if (StopLegWhenLost(room.Snapshot().State, onBestGuess)) { replan = true; break; }
                var (ok, why) = await RoomDrive(plan.Legs[k], token).ConfigureAwait(false);
                Track();
                if (!ok)
                {
                    if (why is "cliff" or "picked up or off his treads" or "robot connection changed") return Done(false, why);
                    if (++failures > 3) return Done(false, why!);
                    replan = true; break;
                }
                legs++;
                if (Volatile.Read(ref roomContacts) != contactsBefore) { replan = true; break; }
            }
            if (replan) replans++;
            else if (room.Current is { } end && end.Pose.DistanceTo(new RoomPose2(target.X, target.Y, 0)) <= 60) return Done(true, "arrived");
            else replans++;
            if (replans > 6) return Done(false, "kept having to replan");
        }
    }

    internal Task<CommandResult> RoomGoToCommand(double x, double y, double? headingDeg, bool allowUnknown, CancellationToken token) =>
        RoomCommand(async ct =>
        {
            var r = await RoomGoTo((x, y), headingDeg is { } h ? h * Math.PI / 180 : null, allowUnknown, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
            return Outcome(r.Arrived, r.StopReason, r);
        }, token);

    internal Task<CommandResult> RoomRelocalizeCommand(int maxSeconds, CancellationToken token) =>
        RoomCommand(async ct =>
        {
            var (ok, why, views) = await RoomRelocalize(TimeSpan.FromSeconds(maxSeconds), ct).ConfigureAwait(false);
            return Outcome(ok, why, new { views, room = RoomView() });
        }, token);

    internal Task<CommandResult> RoomPlaceCommand(string action, string name, CancellationToken token) =>
        RoomCommand(async ct =>
        {
            await Task.CompletedTask;
            name = name.Trim();
            if (name.Length == 0) return Outcome(false, "a place needs a name", null);
            if (action == "forget")
                return room.SetPlaces(ps => ps.Where(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
                    ? Outcome(true, $"forgot {name}", null) : Outcome(false, "no room yet", null);
            if (room.Snapshot().State != RoomLocalization.Localized || room.Current is not { } cur)
                return Outcome(false, "he has to be localized to label a place (relocalize first)", null);
            var place = new RoomPlace(name, cur.Pose, timeProvider.GetUtcNow());
            room.SetPlaces(ps => ps.Where(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Append(place).ToArray());
            return Outcome(true, $"labelled {name}", new { name, pose = RoomPoseView(cur.Pose) });
        }, token);

    internal Task<CommandResult> RoomGoToPlaceCommand(string name, CancellationToken token)
    {
        var place = (room.Room?.Places ?? []).FirstOrDefault(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (place is null) return Task.FromResult(Outcome(false, $"no room place called '{name}'", new { known = (room.Room?.Places ?? []).Select(p => p.Name) }));
        return RoomGoToCommand(place.Pose.X, place.Pose.Y, place.Pose.Theta * 180 / Math.PI, false, token);
    }

    internal Task<CommandResult> RoomExploreCommand(int maxSeconds, CancellationToken token) =>
        RoomCommand(async ct =>
        {
            var start = timeProvider.GetUtcNow();
            var budget = TimeSpan.FromSeconds(maxSeconds);
            var visited = new List<object>(); var failed = new List<(double X, double Y)>(); var reached = new List<(double X, double Y)>();
            var failures = new List<object>();
            string stop = "out of time"; double dist = 0; var relocalizing = TimeSpan.Zero;
            int lostLegs = 0, lostBlocked = 0; double lostDist = 0;
            while (timeProvider.GetUtcNow() - start < budget)
            {
                if (PhysicalStop() is { } p) { stop = p; break; }
                if (room.Room is null) { stop = "no room yet: sitting on the charger, or seeing it from two spots, starts one"; break; }
                if (room.Snapshot().State == RoomLocalization.Lost || room.Current is null)
                {
                    // Robot sessions 2026-12-15: lost, explore spun to relocalize, recognised nothing (nothing out there was in his
                    // map), and stopped; every turn made him more lost. Now, like a SLAM robot, he keeps going: a short leg over
                    // open floor, a look, and the views go into a floating map segment that joins the room when he recognises
                    // a place. Cliff and bump detection guard each leg; a blocked leg turns him away.
                    if (lostLegs >= LostLegsMax) { stop = $"still lost after {lostLegs} legs ({Math.Round(lostDist / 10)} cm) of driving and looking; nothing he saw matched his room yet"; break; }
                    lostLegs++;
                    if (lostLegs > 1 && !await RoomTurn(LostTurnRad * (lostLegs % 2 == 0 ? 1 : -1), ct).ConfigureAwait(false))
                    {
                        // Run 26: one failed turn (a bump reaction holding the wheels) ended the whole explore.
                        if (PhysicalStop() is { } p1) { stop = p1; break; }
                        Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: explore lost leg {lostLegs}: turn failed");
                        if (++lostBlocked >= 3) { stop = "lost, and blocked three times while trying to turn or drive on"; break; }
                        continue;
                    }
                    var before = roomLastState is { } b0 ? (b0.Pose.X, b0.Pose.Y) : (X: 0f, Y: 0f);
                    bool drove = await RoomStraight(LostLegMm, ct).ConfigureAwait(false);
                    if (roomLastState is { } b1) { double moved = Math.Sqrt(Math.Pow(b1.Pose.X - before.X, 2) + Math.Pow(b1.Pose.Y - before.Y, 2)); lostDist += moved; dist += moved; }
                    if (PhysicalStop() is { } p2) { stop = p2; break; }
                    if (!drove) Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: explore lost leg {lostLegs}: drive failed");
                    if (!drove && ++lostBlocked >= 3) { stop = "lost, and blocked three times while trying to turn or drive on"; break; }
                    await LookHere(ct).ConfigureAwait(false);
                    continue;
                }
                var cur = room.Current!.Value;
                var options = RoomPlanner.Frontiers(PlanningMap(), cur.Pose, room.Room?.ChargerRoom)
                    .Where(f => !failed.Concat(reached).Any(q => Math.Abs(q.X - f.Centroid.X) < ProbeSpacingMm && Math.Abs(q.Y - f.Centroid.Y) < ProbeSpacingMm)).ToArray();
                // Spots he could not reach in earlier sessions come last, not never: things get moved.
                var known = roomUnreachable.At(timeProvider.GetUtcNow());
                options = options.OrderBy(f => known.Any(q => Math.Abs(q.X - f.Centroid.X) < ProbeSpacingMm && Math.Abs(q.Y - f.Centroid.Y) < ProbeSpacingMm)).ToArray();
                if (options.Length == 0)
                {
                    // Nothing reachable to look at: look around where he is once, then stop.
                    if (visited.Count == 0 && failed.Count == 0) await LookHere(ct).ConfigureAwait(false);
                    stop = "no more edges of unknown ground he has not already probed"; break;
                }
                var f = options[0];
                var left = budget - (timeProvider.GetUtcNow() - start);
                // Drive a little past the edge of what he knows (hardware 2026-12-14: his engine marks floor free only where he
                // has driven, so staying on known floor never got him more than 20 cm from the charger). Cliff sensors and
                // bump detection guard the unknown part; each leg is short.
                double dx = f.Centroid.X - cur.Pose.X, dy = f.Centroid.Y - cur.Pose.Y, d = Math.Sqrt(dx * dx + dy * dy);
                double reach = Math.Min(d + ProbeBeyondMm, ProbeMaxMm), ux = d > 1 ? dx / d : Math.Cos(cur.Pose.Theta), uy = d > 1 ? dy / d : Math.Sin(cur.Pose.Theta);
                var probe = (X: cur.Pose.X + ux * reach, Y: cur.Pose.Y + uy * reach);
                var go = await RoomGoTo(probe, null, true, left, ct).ConfigureAwait(false);
                dist += go.DistanceMm;
                if (!go.Arrived)
                {
                    // Robot session 2026-12-15 run 26: the spot where he stopped was also marked probed, which on a small map
                    // ruled out every frontier near him after one failed leg ("no more edges" with frontiers 20 cm away).
                    failed.Add(f.Centroid);
                    // Out of time, lost or carried off says nothing about the spot itself.
                    if (!go.StopReason.StartsWith("out of time") && !go.StopReason.StartsWith("lost") && go.StopReason is not ("picked up or off his treads" or "robot connection changed"))
                    {
                        roomUnreachable.Add(f.Centroid.X, f.Centroid.Y, timeProvider.GetUtcNow());
                        try { if (roomMapSerial != 0) roomUnreachable.Save(UnreachableSpots.PathFor(OccupancyGrid.PathFor(Robot.Engine.Options.FilesPath, roomMapSerial))); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        { Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not save unreachable spots: {e.Message}"); }
                    }
                    failures.Add(new { target = new { x = Math.Round(f.Centroid.X), y = Math.Round(f.Centroid.Y) }, why = go.StopReason, drovemm = Math.Round(go.DistanceMm) });
                    Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: explore leg to ({f.Centroid.X:F0}, {f.Centroid.Y:F0}) failed: {go.StopReason} after {go.DistanceMm:F0} mm");
                    if (go.StopReason is "cliff" or "picked up or off his treads" or "robot connection changed" || go.StopReason.StartsWith("relocalize"))
                    { stop = go.StopReason; break; }
                    continue;
                }
                reached.Add(f.Centroid); reached.Add(probe);
                await LookHere(ct).ConfigureAwait(false);
                visited.Add(new { at = RoomPoseView(room.Current?.Pose), lookedToward = new { x = Math.Round(f.Centroid.X), y = Math.Round(f.Centroid.Y) }, kind = f.Stale ? "re-check" : "new ground" });
            }
            if (stop.StartsWith("no more edges") && failures.Count > 0) stop += $" ({failures.Count} leg{(failures.Count == 1 ? "" : "s")} failed; see failures)";
            return Outcome(visited.Count > 0 || lostDist > 0, stop, new { visited, failedTargets = failed.Count, failures, distanceMm = Math.Round(dist),
                lostLegs, lostDistanceMm = Math.Round(lostDist), rejoined = lostLegs > 0 && room.Snapshot().State != RoomLocalization.Lost,
                final = RoomPoseView(room.Current?.Pose), map = RoomMapView(1000) });
        }, token);

    private async Task LookHere(CancellationToken ct)
    {
        foreach (double turn in new[] { -0.5, 1.0, -0.5 })
        {
            await Task.Delay(LookPause, ct).ConfigureAwait(false);
            if (!await RoomTurn(turn, ct).ConfigureAwait(false)) return;
        }
        await Task.Delay(LookPause, ct).ConfigureAwait(false);
        IntegrateEngineMap();
    }

    internal static bool StopLegWhenLost(RoomLocalization state, bool onBestGuess) => state == RoomLocalization.Lost && !onBestGuess;

    /// <summary>The span of everything he has mapped (bounding-box diagonal of known cells), in mm; null with no map.</summary>
    internal static double? MappedSpanMm(GridSnapshot grid)
    {
        int minI = int.MaxValue, minJ = int.MaxValue, maxI = int.MinValue, maxJ = int.MinValue;
        foreach (var (c, _, _) in grid.Known) { minI = Math.Min(minI, c.I); minJ = Math.Min(minJ, c.J); maxI = Math.Max(maxI, c.I); maxJ = Math.Max(maxJ, c.J); }
        if (minI > maxI) return null;
        return Math.Sqrt(Math.Pow((maxI - minI + 1) * OccupancyGrid.CellMm, 2) + Math.Pow((maxJ - minJ + 1) * OccupancyGrid.CellMm, 2));
    }

    private static CommandResult Outcome(bool ok, string why, object? report) =>
        new(ok ? "completed" : "failed", true, null, null, why, Report: report);
}
