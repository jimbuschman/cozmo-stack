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
    private readonly RoomLocalizer room = new();
    private uint roomSerial;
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

    private void OnRoomState(EngineRobotState s)
    {
        if (disposed) return;
        roomLastState = s;
        if (Robot.Engine.AcquiredSerialNumber is uint serial && serial != 0 && serial != roomSerial) LoadRoom(serial);
        var status = (RobotStatusFlag)s.Status;
        bool still = !status.HasFlag(RobotStatusFlag.AreWheelsMoving) && status.HasFlag(RobotStatusFlag.HeadInPos) &&
            !status.HasFlag(RobotStatusFlag.IsPickedUp) && Math.Abs(s.LeftWheelSpeedMmps) < 1 && Math.Abs(s.RightWheelSpeedMmps) < 1;
        roomStillSince = still ? roomStillSince ?? timeProvider.GetUtcNow() : null;
        room.Tick(new RobotTick(timeProvider.GetUtcNow(), s.Pose.OriginId, new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad),
            OnTreads: !status.HasFlag(RobotStatusFlag.IsPickedUp),
            OnCharger: status.HasFlag(RobotStatusFlag.IsOnCharger),
            WheelsMoving: status.HasFlag(RobotStatusFlag.AreWheelsMoving)));
        RoomFootprint();
        RoomChargerLanding(status.HasFlag(RobotStatusFlag.IsOnCharger));
        RoomResumeOrSavePose(status);
        ReportRoomStateChange();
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
        room.ChargerSeen(new ChargerSighting(timeProvider.GetUtcNow(), o.Pose.OriginId,
            new RoomPose2(o.Pose.X, o.Pose.Y, YawOf(o.Pose)), new RoomPose2(s.Pose.X, s.Pose.Y, s.PoseAngleRad), still));
        ReportRoomStateChange();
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
        if (roomSerial == 0) return;
        var now = timeProvider.GetUtcNow();
        int count = roomKeyframes.Count, edges = room.GraphEdges;
        // Every new view is saved at once: a killed bridge must not lose views (hardware 2026-12-14). Graph changes (matches
        // that move views) are saved at most every few seconds.
        bool graphChanged = edges != roomGraphSavedEdges && now - roomKeyframesSavedAt >= RoomGraphSaveInterval;
        if (count == roomKeyframesSavedCount && !graphChanged && !force) return;
        try
        {
            roomKeyframes.Save(KeyframeStore.PathFor(Robot.Engine.Options.FilesPath, roomSerial));
            room.SaveGraph(RoomLocalizer.GraphPathFor(Robot.Engine.Options.FilesPath, roomSerial));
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
        try
        {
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
        if (roomSerial == 0) return;
        try { (file with { Serial = roomSerial }).Save(RoomFile.PathFor(Robot.Engine.Options.FilesPath, roomSerial)); }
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
