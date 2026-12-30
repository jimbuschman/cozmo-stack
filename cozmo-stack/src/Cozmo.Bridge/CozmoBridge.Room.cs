using System.Text.Json;
using System.Text.Json.Nodes;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Room;
using Cozmo.Room.Vision;
using RoomPose2 = Cozmo.Room.Pose2;

namespace Cozmo.Bridge;

// C2:room-frame. One persistent room frame above the engine's origins. The bridge only feeds it
// what the engine already publishes (state ticks, charger sightings, camera frames); it sends nothing
// to the robot. Corrections live in the room transform, never in the engine's own pose.
public sealed partial class CozmoBridge
{
    private readonly RoomLocalizer room = new() { TurnScale = RoomLocalizer.MeasuredTurnScale };
    private uint roomSerial;
    private uint roomMapSerial; // whose map files he uses: his own, or the shared map (RoomFile.MapSerial); 0 = none, nothing is saved
    // Robot session 2026-12-15: last room pose kept across bridge restarts (see RoomLocalizer.Resume). Saved every few
    // seconds, since the bridge is usually stopped by killing the process.
    private bool roomResumePending;
    private DateTimeOffset roomLastPoseSavedAt;
    private static readonly TimeSpan RoomLastPoseInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan RoomResumeMaxAge = TimeSpan.FromHours(12);
    private sealed record RoomLastPose(uint Serial, double X, double Y, double Theta, double SigmaPosMm, double SigmaYawRad, DateTimeOffset At);
    private static string RoomLastPosePath(string filesPath, uint serial) => Path.Combine(filesPath, "room", $"{serial:X8}.last.json");
    private EngineRobotState? roomLastState;
    private RoomLocalization? roomReportedState;
    private bool roomAttached;
    private readonly object roomReportGate = new();
    private readonly KeyframeStore roomKeyframes = new();
    private int roomGraphSavedEdges;
    private static readonly TimeSpan RoomGraphSaveInterval = TimeSpan.FromSeconds(5);
    private RoomVision? roomVision;
    private DateTimeOffset? roomStillSince;
    private DateTimeOffset roomLastFrameAt;
    private DateTimeOffset roomKeyframesSavedAt;
    private int roomKeyframesSavedCount;
    private int roomVisionBusy;
    private VisionStep? roomLastStep;
    private static readonly TimeSpan RoomFrameInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan RoomStillSettle = TimeSpan.FromMilliseconds(300);

    private bool RoomEnabled => Robot.Engine.Options.C2.RoomFrame;

    private void AttachRoom()
    {
        if (!RoomEnabled || roomAttached) return;
        roomAttached = true;
        room.Evidence += OnRoomEvidence;
        room.RoomChanged += SaveRoom;
        roomVision = new RoomVision(room, roomKeyframes);
        Robot.Camera.FrameReceived += OnRoomFrame;
        Robot.Engine.RobotStatePublished += OnRoomState;
        Robot.Engine.RobotObservedObject += OnRoomObject;
        StartRoomLoop();
    }

    private void DetachRoom()
    {
        if (!roomAttached) return;
        roomAttached = false;
        StopRoomLoop();
        Robot.Camera.FrameReceived -= OnRoomFrame;
        SaveKeyframes(force: true);
        Robot.Engine.RobotStatePublished -= OnRoomState;
        Robot.Engine.RobotObservedObject -= OnRoomObject;
        room.Evidence -= OnRoomEvidence;
        room.RoomChanged -= SaveRoom;
    }

    private void OnRoomEvidence(RoomEvidence e) =>
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: {(e.Accepted ? "accepted" : "rejected")} {e.Kind}: {e.Detail}");

    // Robot state, charger sightings, slips, bumps and cliffs arrive on the engine's thread. The localizer holds its lock
    // for seconds while it re-optimizes the map after a fix (RoomLocalizer.Settle; sessions 2026-12-20 10:36 and 10:50:
    // every accepted fix was followed by a 1-2.4 s engine stall, 30+ camera frames dropped, and the charger re-observe of
    // the dock timed out with the marker in plain view). So each event is queued in order and run at once only when the
    // localizer is free; otherwise a worker runs the queue, and the engine thread never waits for the map.
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> roomInbox = new();
    private readonly object roomInboxGate = new();
    private int roomInboxWorker;

    // On the robot every room event runs on the worker: the event itself can trigger the re-optimization (a charger fix,
    // seating on the charger), and run on the engine thread that stalled it 1.2 s (session 2026-12-20 12:05, at the seat).
    // The offline engine (tests) runs the event at once when the localizer is free, so tests see it synchronously.
    internal bool? RoomInlineForTest;
    private bool RoomInline => RoomInlineForTest ?? Robot.Engine.IsOfflineEngine;

    internal void RoomPost(Action work)
    {
        roomInbox.Enqueue(work);
        if (RoomInline) DrainRoomInbox(wait: false);
        else StartRoomWorker();
    }

    private void StartRoomWorker()
    {
        if (Interlocked.CompareExchange(ref roomInboxWorker, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { DrainRoomInbox(wait: true); }
            finally { Volatile.Write(ref roomInboxWorker, 0); }
            if (!roomInbox.IsEmpty) StartRoomWorker();
        });
    }

    private void DrainRoomInbox(bool wait)
    {
        // Another thread is draining: it runs this one too, in order.
        if (!Monitor.TryEnter(roomInboxGate)) return;
        bool busy = false;
        try
        {
            while (!disposed && roomInbox.TryPeek(out var work))
            {
                if (wait) room.Run(work);
                else if (!room.TryRun(work)) { busy = true; break; }
                roomInbox.TryDequeue(out _);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            roomInbox.TryDequeue(out _);
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: room update failed: {e.Message}");
        }
        finally { Monitor.Exit(roomInboxGate); }
        if (busy) StartRoomWorker();
    }

    private long roomEpoch; // which connection to the robot the state came from (RobotTick.Epoch)

    private void OnRoomState(EngineRobotState s)
    {
        if (disposed) return;
        roomLastState = s;
        SettleBump(s);
        var now = timeProvider.GetUtcNow();
        var status = (RobotStatusFlag)s.Status;
        bool still = !status.HasFlag(RobotStatusFlag.AreWheelsMoving) && status.HasFlag(RobotStatusFlag.HeadInPos) &&
            !status.HasFlag(RobotStatusFlag.IsPickedUp) && Math.Abs(s.LeftWheelSpeedMmps) < 1 && Math.Abs(s.RightWheelSpeedMmps) < 1;
        roomStillSince = still ? roomStillSince ?? now : null;
        uint? serial = Robot.Engine.AcquiredSerialNumber;
        long epoch = Robot.Engine.Robot?.C2MapOwnerEpoch ?? roomEpoch;
        // A new connection counts his wheels from nothing again, under the same origin id: old bumps would lie in the wrong place.
        if (epoch != roomEpoch) { roomBumpPending = null; roomBumps.Clear(); }
        roomEpoch = epoch;
        RoomPost(() =>
        {
            if (serial is uint id && id != 0 && id != roomSerial) LoadRoom(id);
            room.Tick(new RobotTick(now, s.Pose.OriginId, new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad),
                OnTreads: !status.HasFlag(RobotStatusFlag.IsPickedUp),
                OnCharger: status.HasFlag(RobotStatusFlag.IsOnCharger),
                WheelsMoving: status.HasFlag(RobotStatusFlag.AreWheelsMoving), epoch));
            RoomFootprint();
            RoomChargerLanding(status.HasFlag(RobotStatusFlag.IsOnCharger));
            RoomResumeOrSavePose(status);
            ReportRoomStateChange();
        });
    }

    private void RoomResumeOrSavePose(RobotStatusFlag status)
    {
        if (roomSerial == 0) return;
        var now = timeProvider.GetUtcNow();
        string path = RoomLastPosePath(Robot.Engine.Options.FilesPath, roomSerial);
        if (roomResumePending)
        {
            roomResumePending = false;
            try
            {
                if (!status.HasFlag(RobotStatusFlag.IsOnCharger) && File.Exists(path) &&
                    JsonSerializer.Deserialize<RoomLastPose>(File.ReadAllText(path)) is { } last && last.Serial == roomSerial &&
                    now - last.At < RoomResumeMaxAge &&
                    room.Resume(new RoomPose2(last.X, last.Y, last.Theta), last.SigmaPosMm, last.SigmaYawRad, last.At, now))
                    return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not read last pose: {e.Message}");
            }
        }
        if (room.Snapshot().State == RoomLocalization.Lost)
        {
            // A pose saved before he got lost is out of date once he moves on; a restart then starts lost, honestly.
            if (roomLastPoseSavedAt != default) { try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } roomLastPoseSavedAt = default; }
            return;
        }
        if (now - roomLastPoseSavedAt < RoomLastPoseInterval || status.HasFlag(RobotStatusFlag.IsPickedUp) ||
            room.Current is not { } cur) return;
        roomLastPoseSavedAt = now;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new RoomLastPose(roomSerial, cur.Pose.X, cur.Pose.Y, cur.Pose.Theta, cur.SigmaPos, cur.SigmaYaw, now)));
            File.Move(tmp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not save last pose: {e.Message}");
        }
    }

    private void OnRoomObject(RobotObservedObjectReport o)
    {
        if (disposed || o.Type != (uint)ObjectType.Charger_Basic || roomLastState is not { } s || o.Pose.OriginId != s.Pose.OriginId) return;
        // A charger cut off by the edge of the picture gives a poor pose (hardware 2026-12-14).
        const float edge = 2;
        if (o.ImageX < edge || o.ImageY < edge || o.ImageX + o.ImageWidth > EncodedImageDecoder.Columns - edge ||
            o.ImageY + o.ImageHeight > EncodedImageDecoder.Rows - edge) return;
        var status = (RobotStatusFlag)s.Status;
        bool still = !status.HasFlag(RobotStatusFlag.AreWheelsMoving) && status.HasFlag(RobotStatusFlag.HeadInPos) &&
            !status.HasFlag(RobotStatusFlag.IsPickedUp);
        // The measurement itself (charger and where he stood), not the engine's stored charger pose, which repeats unchanged
        // whenever a new view agrees with it (C2ChargerMemory.RawSighting).
        var (charger, robot) = (new RoomPose2(o.Pose.X, o.Pose.Y, YawOf(o.Pose)), new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad));
        if (Robot.Engine.Robot is { } owner && owner.CurrentOriginId == o.Pose.OriginId &&
            Robot.Engine.C2ChargerMemory.RawSighting(owner, o.Timestamp) is { } raw)
            (charger, robot) = (new RoomPose2(raw.X, raw.Y, raw.Yaw), new RoomPose2(raw.RX, raw.RY, raw.RYaw));
        var sighting = new ChargerSighting(timeProvider.GetUtcNow(), o.Pose.OriginId, charger, robot, still);
        RoomPost(() => { room.ChargerSeen(sighting); ReportRoomStateChange(); });
    }

    // Camera frames: only while robot and head have been still a moment, at most every 400 ms, one at a time
    // off the camera thread. Matching and keyframes are host work; nothing goes back to the robot.
    private void OnRoomFrame(CameraFrame frame)
    {
        if (disposed || roomVision is null || roomLastState is not { } s || roomStillSince is not { } since) return;
        var now = timeProvider.GetUtcNow();
        if (now - since < RoomStillSettle || now - roomLastFrameAt < RoomFrameInterval) return;
        if (Interlocked.CompareExchange(ref roomVisionBusy, 1, 0) != 0) return;
        roomLastFrameAt = now;
        var engine = new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad);
        uint origin = s.Pose.OriginId; double head = s.HeadAngleRad;
        _ = Task.Run(() =>
        {
            try
            {
                if (!frame.TryDecodeGray(out var gray, out _) || gray is null) return;
                // Still the same still spell? A move during decoding makes the pose stale.
                if (roomStillSince != since || roomLastState is not { } latest || latest.Pose.OriginId != origin) return;
                // Robot trials 2026-12-16 (evening, room light on): at full exposure and gain frames were 10-32 of 255
                // (black is 10). Their "features" were sensor noise; they matched saved views wrongly and moved him
                // 18-44 cm, and they were saved as new views of his room. Too dark to trust: neither used nor saved.
                int light = RoomFrameBrightness(gray.Pixels);
                roomLastLight = light;
                if (light < RoomDarkBrightness)
                {
                    roomLastStep = new VisionStep(FormattableString.Invariant($"too dark to use (brightness {light} of 255)"), 0);
                    if (!roomDarkLogged) { roomDarkLogged = true; Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: views too dark to use (brightness {light} of 255); his position runs on his wheels until it is lighter"); }
                    ReportRoomStateChange();
                    return;
                }
                if (roomDarkLogged) { roomDarkLogged = false; Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: views usable again (brightness {light} of 255)"); }
                var features = Features.Extract(new GrayFrame(gray.Width, gray.Height, gray.Pixels), RoomIntrinsics(gray.Width, gray.Height));
                // The lift moves with him: its edge and screws would "match" wherever he is (hardware, 2026-12-14).
                features = WithoutLift(features, frame.Timestamp, gray.Width, gray.Height);
                var step = roomVision.Process(now, origin, engine, head, features);
                roomLastStep = step;
                SaveKeyframes(force: false); // new views at once; graph changes every few seconds
                ReportRoomStateChange();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: frame {frame.ImageId} failed: {e.Message}");
            }
            finally { Volatile.Write(ref roomVisionBusy, 0); }
        });
    }

    /// <summary>Below this a view is neither used nor saved. Lower than <see cref="DarkBrightness"/> (which is about reading
    /// markers): with a light on his lift nine in ten of his still views on 2026-12-22/23 were under 35, and he drove on his
    /// wheels alone. Replayed at 20 (room --slam --min-brightness), he was lost 10% of the time instead of 44% on 12-23 and
    /// 1% instead of 7% on 12-22. The unlit evening frames of 12-16 that matched wrongly were 10-32.</summary>
    internal const int RoomDarkBrightness = 20;

    private bool roomDarkLogged;
    private volatile int roomLastLight = -1;

    /// <summary>The robot streams its state every 30-60 ms; a second without one means it has gone quiet.</summary>
    internal const double RobotQuietAfterMs = 1000;

    // Robot session 2026-12-16: after the operator moved the wifi to another robot, get_state still said link
    // "Connected" and showed the old robot's battery and charger flags, 4.5 minutes old, as if live. The link state
    // alone can't tell a talking robot from a silent one: say how old the robot's last state is.
    internal object ConnectionView(bool connected)
    {
        var last = Robot.State.LastStateUtc;
        double? ageMs = last is { } t ? Math.Round(Math.Max(0, (DateTime.UtcNow - t).TotalMilliseconds)) : null;
        var (receiving, data) = DescribeStateAge(connected, ageMs);
        return new { connected, ready = connected && Robot.Engine.IsReadyDelivered, link = Robot.Transport.State.ToString(),
            receivingState = receiving, lastStateAgeMs = ageMs, data };
    }

    internal static (bool Receiving, string Data) DescribeStateAge(bool connected, double? ageMs)
    {
        bool receiving = connected && ageMs is { } a && a <= RobotQuietAfterMs;
        string data = !connected ? "not connected"
            : ageMs is null ? "connected, but the robot has not sent its state yet (asleep, or still waking)"
            : receiving ? "live"
            : FormattableString.Invariant($"stale: no state from the robot for {ageMs / 1000:F0} s; battery, charger and pose below are from then");
        return (receiving, data);
    }
    internal static int RoomFrameBrightness(byte[] gray)
    {
        if (gray.Length == 0) return 0;
        long sum = 0;
        foreach (var b in gray) sum += b;
        return (int)(sum / gray.Length);
    }

    private const double LiftMarginPx = 8;

    private Feature[] WithoutLift(Feature[] features, uint imageTime, int width, int height)
    {
        var (inView, region) = Robot.Vision.GetLiftImageCoverage(Robot.Engine.Robot, imageTime);
        if (inView != true || region is not { } r) return features;
        // Coverage is in the decoder's image size; scale if the frame differs.
        double sx = width / (double)EncodedImageDecoder.Columns, sy = height / (double)EncodedImageDecoder.Rows;
        double x0 = r.X * sx - LiftMarginPx, x1 = (r.X + r.Width) * sx + LiftMarginPx, y0 = r.Y * sy - LiftMarginPx, y1 = (r.Y + r.Height) * sy + LiftMarginPx;
        return features.Where(f => f.Px < x0 || f.Px > x1 || f.Py < y0 || f.Py > y1).ToArray();
    }

    private CameraIntrinsics RoomIntrinsics(int width, int height)
    {
        if (Robot.CameraSettings.Calibration is not { } c || c.Columns <= 0 || c.Rows <= 0) return CameraIntrinsics.CozmoDefault(width, height);
        double sx = (double)width / c.Columns, sy = (double)height / c.Rows;
        return new(c.FocalLengthX * sx, c.FocalLengthY * sy, c.CenterX * sx, c.CenterY * sy, c.DistortionCoefficients);
    }

    private void SaveKeyframes(bool force)
    {
        if (roomMapSerial == 0) return;
        var now = timeProvider.GetUtcNow();
        int count = roomKeyframes.Count, edges = room.GraphEdges;
        // Every new view is saved at once: a killed bridge must not lose views (hardware 2026-12-14). Graph changes (matches
        // that move views) are saved at most every few seconds.
        bool graphChanged = edges != roomGraphSavedEdges && now - roomKeyframesSavedAt >= RoomGraphSaveInterval;
        if (count == roomKeyframesSavedCount && !graphChanged && !force) return;
        try
        {
            roomKeyframes.Save(KeyframeStore.PathFor(Robot.Engine.Options.FilesPath, roomMapSerial));
            room.SaveGraph(RoomLocalizer.GraphPathFor(Robot.Engine.Options.FilesPath, roomMapSerial));
            roomKeyframesSavedAt = now; roomKeyframesSavedCount = count; roomGraphSavedEdges = edges;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not save keyframes for {roomSerial:X8}: {e.Message}");
        }
    }

    private void ReportRoomStateChange()
    {
        var snap = room.Snapshot();
        RoomLocalization? previous;
        lock (roomReportGate)
        {
            if (roomReportedState == snap.State) return;
            previous = roomReportedState;
            roomReportedState = snap.State;
        }
        if (previous is null && snap.State == RoomLocalization.Lost) return;
        Add("room-localization", new
        {
            state = RoomStateName(snap.State),
            previous = previous is { } p ? RoomStateName(p) : null,
            roomPose = RoomPoseView(snap.RoomPose),
            uncertaintyMm = Round(snap.SigmaPosMm),
            headingUncertaintyDeg = Round(snap.SigmaYawDeg),
            why = snap.RecentEvidence.LastOrDefault()?.Detail,
        }, roomLastState?.LastImageTimestamp);
    }

    private void LoadRoom(uint serial)
    {
        roomSerial = serial;
        roomMapSerial = 0;
        try
        {
            serial = roomMapSerial = RoomFile.MapSerial(Robot.Engine.Options.FilesPath, serial);
            if (RoomFile.Load(RoomFile.PathFor(Robot.Engine.Options.FilesPath, serial), serial) is { } file)
            {
                room.Restore(file);
                roomResumePending = true;
                var kf = KeyframeStore.PathFor(Robot.Engine.Options.FilesPath, serial);
                if (File.Exists(kf)) roomKeyframes.Load(kf); else roomKeyframes.Clear();
                var gp = RoomLocalizer.GraphPathFor(Robot.Engine.Options.FilesPath, serial);
                room.LoadGraph(File.Exists(gp) ? gp : null); // maps from before the graph: each view tied to the room as saved
                roomKeyframesSavedCount = roomKeyframes.Count; roomGraphSavedEdges = room.GraphEdges;
                LoadGrid(serial);
                Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: loaded room for {serial:X8} with {roomKeyframes.Count} keyframes, graph {room.GraphNodes} nodes / {room.GraphEdges} edges");
            }
            else { roomKeyframes.Clear(); roomGrid.Clear(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not load room for {serial:X8}: {e.Message}");
        }
    }

    private void SaveRoom(RoomFile file)
    {
        if (roomMapSerial == 0) return;
        try { (file with { Serial = roomMapSerial }).Save(RoomFile.PathFor(Robot.Engine.Options.FilesPath, roomMapSerial)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Robot.Engine.EmitStackLog($"{CozmoC2Settings.RoomFrameName}: could not save room for {roomSerial:X8}: {e.Message}");
        }
    }

    /// <summary>The room block for get_state / get_map: where he is in his room and how sure he is.</summary>
    internal object? RoomView()
    {
        if (!RoomEnabled) return null;
        var snap = room.Snapshot();
        return new
        {
            state = RoomStateName(snap.State),
            meaning = snap.State switch
            {
                RoomLocalization.Localized => "he knows where he is in his room; long routes are fine",
                RoomLocalization.Uncertain => "roughly placed; fine for short moves, check before long routes",
                _ => snap.HasRoom ? "he does not know where he is in his room right now; he keeps mapping as he moves and is placed again when he recognises a place he has seen, sees the charger from two spots, or sits on it. Driving and looking somewhere new helps more than turning on the spot"
                                  : "no room yet; it is made the first time he sits on the charger or sees it clearly from two spots",
            },
            hasRoom = snap.HasRoom,
            roomPose = RoomPoseView(snap.RoomPose),
            uncertaintyMm = Round(snap.SigmaPosMm),
            headingUncertaintyDeg = Round(snap.SigmaYawDeg),
            charger = RoomPoseView(snap.ChargerRoom),
            hint = snap.Hint is { } h ? new { pose = RoomPoseView(h), reason = snap.HintReason, note = "a guess only; not for planning" } : null,
            lastFix = snap.LastFix,
            lastFixAgeS = snap.LastFixAt is { } at ? Math.Round((timeProvider.GetUtcNow() - at).TotalSeconds, 1) : (double?)null,
            engineOrigin = snap.OriginId,
            recentEvidence = snap.RecentEvidence.TakeLast(6).Select(e => new { at = e.At, e.Kind, e.Accepted, e.Detail }),
            ignoredChargerSightings = snap.IgnoredChargerSightings,
            keyframes = roomKeyframes.Count,
            mapGraph = new { nodes = room.GraphNodes, links = room.GraphEdges, floatingViews = room.FloatingIds().Count },
            places = (room.Room?.Places ?? []).Select(p => new { p.Name, pose = RoomPoseView(p.Pose) }).ToArray(),
            lastView = roomLastStep is { } step ? new { step.Outcome, step.Features, step.MatchedKeyframe, step.KeyframeAdded } : null,
        };
    }

    private JsonElement AttachRoom(JsonElement result)
    {
        if (!RoomEnabled) return result;
        var node = JsonNode.Parse(result.GetRawText())!.AsObject();
        node["room"] = JsonSerializer.SerializeToNode(RoomView(), Json);
        return JsonSerializer.SerializeToElement(node, Json);
    }

    private static string RoomStateName(RoomLocalization s) => s switch
    {
        RoomLocalization.Localized => "localized",
        RoomLocalization.Uncertain => "uncertain",
        _ => "lost",
    };

    private static object? RoomPoseView(RoomPose2? p) => p is { } v
        ? new { xMm = Math.Round(v.X), yMm = Math.Round(v.Y), headingDeg = Math.Round(v.Theta * 180 / Math.PI) }
        : null;

    private static double? Round(double? v) => v is { } x && double.IsFinite(x) ? Math.Round(x, 1) : null;

    // EngineGamePose quaternion: Q0 = w, Q1..Q3 = x, y, z (EngineLocalizationPose.FromPlanar).
    private static double YawOf(EngineGamePose p) =>
        Math.Atan2(2 * (p.Q0 * p.Q3 + p.Q1 * p.Q2), 1 - 2 * (p.Q2 * p.Q2 + p.Q3 * p.Q3));
}
