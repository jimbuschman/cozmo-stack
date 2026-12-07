using System.Collections.Concurrent;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class MarkerResumeRecordedReplayTests(ITestOutputHelper output)
{
    // Exact received pixels and native image IMU for the CUBE-UNOBSERVED-1
    // window. Frame 24268 is the user's empty view, not a synthetic marker.
    [Fact]
    public void DecemberSixEmptyCubeViewHasNoMarkerAndRealStillImuBracket()
    {
        if(Environment.GetEnvironmentVariable("COZMO_DEC6_DESK_EDGE_BUNDLE") is not {Length:>0} bundle)return;
        var camera=new CozmoCamera();var history=new NativeImageImuHistory();var detector=new MarkerDetector();
        bool decoded=false;NativeImageImu before=default,after=default;
        camera.FrameReceived+=frame=>
        {
            history.Associate(frame.ImageId,frame.Timestamp,frame.Height);
            if(frame.ImageId!=24268)return;
            Assert.Equal(1140170u,frame.Timestamp);
            Assert.True(frame.TryDecodeGray(out var gray,out var error),error);
            Assert.Empty(detector.Detect(VisionSystem.SelectMarkerImage(gray!),frame.Timestamp));
            decoded=true;
        };
        foreach(var (at,message) in RecordedRobotInput.ReadInbound(bundle,
            at=>at is >=1134800 and <=1135700,1135700,[0xF2,0xF4]))
        {
            if(message is ImageImuData imu)history.Add(imu);
            else if(message is ImageChunk chunk)camera.Handle(chunk);
            if(decoded&&NativeImageImuHistory.TryBracket(history.Snapshot(),1140170,ref before,ref after))break;
        }
        Assert.True(decoded);
        Assert.True(NativeImageImuHistory.TryBracket(history.Snapshot(),1140170,ref before,ref after));
        float threshold=BitConverter.UInt32BitsToSingle(0x3E32B8C2); // 0x00621C9A..AE
        Assert.All(new[]{before,after},sample=>
        {
            Assert.InRange(Math.Abs(sample.RateY),0,threshold);
            Assert.InRange(Math.Abs(sample.RateZ),0,threshold);
        });
        output.WriteLine($"Empty image 24268, native rotation gate bracket Y={before.RateY:R},{after.RateY:R}, Z={before.RateZ:R},{after.RateZ:R}");
    }
    [Fact]
    public void SessionTwelveStillPixelsAndImu()
    {
        if (Environment.GetEnvironmentVariable("COZMO_SESSION12_VISION_BUNDLE") is not { Length: > 0 } bundle) return;
        // Original ARM ApplyCLAHE/Detect (0x006B44E0, 0x006B47A8, 0x008753B6)
        // on exact decoded pixels: no quads for 6595/18430 or 6878/37545; code 2
        // for 7065/50180 and 7080/51190. Do not turn the former into fake sightings.
        var checkpoints = new Dictionary<uint, (uint Timestamp, double DeliveryAt, bool Charger)>
        {
            [6595] = (18430, 19515.9, false), [6878] = (37545, 38595.5, false),
            [7063] = (50045, 50991.2, true), [7064] = (50110, 51076.2, true),
            [7065] = (50180, 51170.8, true), [7066] = (50245, 51256.1, true),
            [7068] = (50380, 51354.4, true), [7069] = (50450, 51436.1, true),
            [7080] = (51190, 52156.6, true),
        };
        var chunks = checkpoints.ToDictionary(x => x.Key, _ => new List<ImageChunk>());
        var imus = new List<(double At, ImageImuData Sample)>();
        var states = new SortedDictionary<uint, RobotState>();
        var camera = new CozmoCamera();
        var history = new NativeImageImuHistory();
        var detector = new MarkerDetector();
        var decoded = new HashSet<uint>();
        var delivered = new HashSet<uint>();
        byte[]? calibration = null;
        uint? body = null;
        camera.FrameReceived += frame =>
        {
            history.Associate(frame.ImageId, frame.Timestamp, frame.Height);
            if (!checkpoints.TryGetValue(frame.ImageId, out var expected)) return;
            Assert.Equal(expected.Timestamp, frame.Timestamp);
            Assert.True(frame.TryDecodeGray(out var gray, out var error), error);
            var found = detector.Detect(VisionSystem.SelectMarkerImage(gray!), frame.Timestamp);
            Assert.Equal(expected.Charger, found.Any(marker => marker.Code == MarkerType.Charger));
            decoded.Add(frame.ImageId);
        };
        var timeline = RecordedRobotInput.ReadInbound(bundle, at => at <= 52500, 52500,
            [0xCD,0xED,0xF0,0xF2,0xF4]).ToArray();
        int index = 0;
        foreach (var (id, expected) in checkpoints.OrderBy(pair => pair.Value.DeliveryAt))
        {
            for (; index < timeline.Length && timeline[index].At <= expected.DeliveryAt; ++index)
            {
                var (at, message) = timeline[index];
                switch (message)
                {
                    case NVOpResult { Tag: CameraCalibration.NvEntryTag, Result: 0 } nv: calibration = nv.Data; break;
                    case ManufacturingID info: body = info.BodyHwVersion; break;
                    case RobotState state: states[state.Timestamp] = state; break;
                    case ImageImuData imu: imus.Add((at, imu)); history.Add(imu); break;
                    case ImageChunk chunk:
                        if (chunks.TryGetValue(chunk.ImageId, out var selected)) selected.Add(chunk);
                        camera.Handle(chunk); break;
                }
            }
            // At the recorded engine result delivery (not at the final F2 chunk), the
            // live 20-slot source history brackets the frame and the rates are below
            // the marker thresholds. The stationary no-marker images were not IMU drops.
            NativeImageImu before = default, after = default;
            Assert.True(NativeImageImuHistory.TryBracket(history.Snapshot(), expected.Timestamp, ref before, ref after));
            Assert.All(new[] { before, after }, sample =>
            {
                Assert.InRange(Math.Abs(sample.RateY), 0, BitConverter.UInt32BitsToSingle(0x3E32B8C2));
                Assert.InRange(Math.Abs(sample.RateZ), 0, BitConverter.UInt32BitsToSingle(0x3F060A92));
            });
            delivered.Add(id);
        }
        Assert.Equal(checkpoints.Count, decoded.Count);
        Assert.Equal(checkpoints.Count, delivered.Count);
        Assert.NotNull(calibration); Assert.NotNull(body);
        // F4 continues while the robot is stationary, about 39.6 samples/s.
        Assert.InRange(imus.Count(sample => sample.At is >= 32000 and < 42000), 380, 410);

        using var fixture = new Fixture(sourceNvEmpty: true, bodyHwVersion: body.Value,
            sourceNvRaw: tag => tag == CameraCalibration.NvEntryTag ? calibration : null);
        var rig = fixture.Rig; var robot = fixture.Robot; var vision = fixture.M.Vision;
        rig.Robot.SetEnableFreeplayActivity(false);
        vision.ModeEnableMask = 1 << (int)VisionMode.DetectingMarkers;
        vision.Schedules = AllVisionModesSchedule.InitDefaultSchedules();
        var seen = new ConcurrentQueue<NativeObservedObject>();
        using var reports = rig.Engine.AnimationMessages.SubscribeMessage(0x44, true,
            message => seen.Enqueue(Assert.IsType<NativeObservedObject>(message)));
        foreach (var (id, expected) in checkpoints.OrderBy(pair => pair.Value.Timestamp))
        {
            uint time = expected.Timestamp;
            robot.PoseHistory.Clear();
            var around = states.Values.Where(state => state.Timestamp >= time - 120 && state.Timestamp <= time + 35).ToArray();
            Assert.NotEmpty(around);
            foreach (var state in around)
            {
                state.PoseOriginId = robot.CurrentOriginId;
                using var pose = new Pose3d(Rotation3d.FromAngleAxis(state.Pose.Angle, new Vec3(0, 0, 1)),
                    new Vec3(state.Pose.X, state.Pose.Y, state.Pose.Z), parent: robot.GetNativeOrigin(robot.CurrentOriginId));
                Assert.Equal(0u, robot.PoseHistory.AddRawOdomState(state.Timestamp, pose, state));
            }
            using var context = new HistRobotState(); uint resolved = 0;
            Assert.Equal(0u, robot.PoseHistory.GetRawStateAt(time, ref resolved, context, true));
            robot.SetPose(context.Pose);
            // Deliver the recorded source samples available at the result gate, including
            // the next frame's unassociated samples; do not fabricate a zero-rate bracket.
            foreach (var (_, sample) in imus.Where(sample => sample.At > expected.DeliveryAt - 400 && sample.At <= expected.DeliveryAt)) rig.Data(sample);
            foreach (var chunk in chunks[id]) rig.Data(chunk);
            rig.Tick(); vision.WaitForProcessorIdle();
            using (rig.Engine.EnterSynchronousOwner()) Assert.False(rig.Engine.VisionUpdateAllResultsFailed!());
            Assert.Equal(time, vision.LastResult?.Timestamp);
            Assert.Equal(expected.Charger, vision.LastResult!.Markers.Any(marker => marker.Code == MarkerType.Charger));
            if (!expected.Charger) Assert.DoesNotContain(seen, report => report.Timestamp == time);
        }
        Assert.Contains(seen, report => report.Type == (uint)ObjectType.Charger_Basic && report.Timestamp >= 50045);
    }

    [Fact]
    public void StillMarkerAndFaceGatesDoNotDropAndRealRotationStillDrops()
    {
        using var fixture = new Fixture();
        fixture.Rig.Robot.SetEnableFreeplayActivity(false);
        var vision = fixture.M.Vision;
        var observed = new List<NativeObservedObject>();
        using var reports = fixture.Rig.Engine.AnimationMessages.SubscribeMessage(0x44, true,
            message => observed.Add(Assert.IsType<NativeObservedObject>(message)));
        fixture.Motors();
        for (uint id = 7900; id < 7910; ++id)
        {
            fixture.Motors();
            fixture.Image(id, cube: true, cubeX: 150, markerObjectType: ObjectType.Charger_Basic);
            Assert.False(vision.NativeFaceRotatingTooFast(fixture.Robot, fixture.Robot.StoredState!.Timestamp, changedTrack: false));
            if (id >= 7904) Assert.Contains(observed, report => report.Timestamp == vision.LastResult!.Timestamp && report.Type == (uint)ObjectType.Charger_Basic);
        }
        // Let the previous synthetic zero-timestamp successor age beyond the
        // engine's 64 ms fallback (0x00538ED0), then supply a rotating bracket.
        for (int i = 0; i < 4; ++i) fixture.Motors();
        fixture.Image(7910, cube: true, cubeX: 150, markerObjectType: ObjectType.Charger_Basic, imuHead: 1f);
        uint stamp = vision.LastResult!.Timestamp;
        Assert.DoesNotContain(observed, report => report.Timestamp == stamp);
        Assert.True(vision.NativeFaceRotatingTooFast(fixture.Robot, stamp, changedTrack: false));
        Assert.True(vision.NativeFaceRotatingTooFast(fixture.Robot, stamp + 1000, changedTrack: false)); // no next IMU sample
        var logs = new List<EngineLogEntry>();
        fixture.Rig.Engine.LogEntry += logs.Add;
        vision.FlushRotationDiagnostics(fixture.Robot, stamp + 60000);
        var diagnostic = Assert.Single(logs, log => log.Name == "VisionComponent.RotationGateDropsPerMinute");
        Assert.Equal(EngineLogLevel.Warning, diagnostic.Level);
        Assert.Contains("marker rotating=1", diagnostic.Text);
        Assert.Contains("face rotating=1", diagnostic.Text);
        Assert.Contains("face no bracket=1", diagnostic.Text);
    }

    [Fact]
    public void SessionNineChargerImagesDecode()
    {
        if (Environment.GetEnvironmentVariable("COZMO_SESSION9_CLIFF_BUNDLE") is not { Length: > 0 } bundle) return;
        var camera = new CozmoCamera();
        var count = 0;
        camera.FrameReceived += frame =>
        {
            Assert.True(frame.TryDecodeGray(out var gray, out var error), error);
            var detector = new MarkerDetector();
            var found = detector.Detect(VisionSystem.SelectMarkerImage(gray!), frame.Timestamp);
            // Shipped ARM DetectMarkersWithCLAHE (0x006B47A8): on these same decoded
            // pixels only 11067 yields code 2; 18934 yields no quad, not a disabled mode.
            Assert.False(VisionSystem.IsDarkForClahe(gray!));
            if (frame.ImageId == 11067) Assert.Equal(MarkerType.Charger, Assert.Single(found).Code);
            else Assert.Empty(found);
            ++count;
        };
        foreach (var (_, message) in RecordedRobotInput.ReadInbound(bundle, at => at is >= 348500 and <= 349120 or >= 877800 and <= 878400, 878400, [0xF2]))
            if (message is ImageChunk { ImageId: 11067 or 11068 or 11069 or 11070 or 11071 or 18933 or 18934 or 18935 }) camera.Handle(message);
        Assert.Equal(8, count);
    }

    [Fact]
    public void DockContactAndDriveOffDoNotSuppressRenderedChargerObservations()
    {
        using var f = new Fixture();
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        var observed = new ConcurrentQueue<NativeObservedObject>();
        using var reports = f.Rig.Engine.AnimationMessages.SubscribeMessage(0x44, true,
            message => observed.Enqueue(Assert.IsType<NativeObservedObject>(message)));
        uint image = 7000;
        void SeeCharger()
        {
            for (int i = 0; i < 5; i++)
            {
                f.Image(++image, cube: true, cubeX: 150, markerObjectType: ObjectType.Charger_Basic);
                f.Rig.Tick();
            }
        }
        f.Motors();
        SeeCharger();
        Assert.Contains(observed, o => o.Type == (uint)ObjectType.Charger_Basic);
        f.Motors(RobotStatusFlag.IsOnCharger);
        f.Motors(RobotStatusFlag.IsOnCharger);
        f.Motors();
        f.Motors();
        observed.Clear();
        // Render a visible charger in the new pose after drive-off. This is an
        // observation-path regression, not a physical claim about charging geometry.
        SeeCharger();
        Assert.Contains(observed, o => o.Type == (uint)ObjectType.Charger_Basic);
    }

    [Fact]
    public void CollisionObstacleUsesTheCheckedMainParentAndExistingMarkerlessPose()
    {
        using var fixture = new Fixture();
        var robot = fixture.Robot;
        var world = fixture.M.World;
        var origin = robot.GetNativeOrigin(robot.CurrentOriginId);
        using var intermediate = new Pose3d(Rotation3d.Identity, new Vec3(100, 0, 0), "intermediate", origin);
        using var main = new Pose3d(Rotation3d.Identity, Vec3.Zero, "MAIN", intermediate);
        robot.SetPose(main);

        using var input = new Pose3d(Rotation3d.Identity, new Vec3(300, 50, 0), "collision input", origin);
        var obstacle = world.AddCollisionObstacle(input);
        Assert.True(obstacle.IsLocated);
        Assert.Same(intermediate.Node, obstacle.NativePose.Node!.Parent);
        Assert.Equal(300, obstacle.Pose.Translation.X); // SetParent changes the node, keeping its transform.
        Assert.Equal(50, obstacle.Pose.Translation.Y);
        using var rooted = obstacle.NativePose.GetWithRespectToRoot();
        Assert.Equal(400, rooted.Translation.X);
        Assert.Same(obstacle, world.AddCollisionObstacle(input)); // same-type pose overlap stamps the original
        Assert.Single(world.LocatedObjects, o => o.Type == ObjectType.CollisionObstacle);
    }

    private const uint RejectedTime = 746025;
    private static readonly (uint Image, uint Timestamp, MarkerType? Code, ObjectType? Type)[] Checkpoints =
    [
        (12003, 743850, MarkerType.LightCubeJ_Top, null), // build the initial cube confirmer entry
        (12004, 743915, MarkerType.LightCubeJ_Top, null),
        (12005, 743985, MarkerType.LightCubeJ_Top, ObjectType.Block_LIGHTCUBE2), // last cube report before the cancel
        (12035, RejectedTime, null, null), // recorded frame-ID boundary 11 -> 12
        (12203, 757375, null, null), // cube body in view
        (12940, 807215, null, null),
        (13053, 814850, null, null), // charger in view
        (14275, 897430, null, null), // centred charger, stationary interval
        (14325, 900840, null, null),
        (14400, 905905, null, null),
        (14432, 908065, MarkerType.Charger, null), // isolated decode before any charger report
        (14985, 945420, MarkerType.Charger, ObjectType.Charger_Basic), // first charger report in the capture
        (15136, 955635, MarkerType.LightCubeI_Back, null),
        (15140, 955905, MarkerType.LightCubeI_Back, ObjectType.Block_LIGHTCUBE1),
        (15141, 955970, MarkerType.LightCubeI_Back, ObjectType.Block_LIGHTCUBE1),
        (15413, 974360, MarkerType.Charger, null),
        (15418, 974710, MarkerType.Charger, ObjectType.Charger_Basic),
    ];

    [Fact]
    public void CapturedMarkerScheduleContinuesAndRawImagesExplainTheObservationGap()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_MARKER_RESUME_BUNDLE");
        if (string.IsNullOrWhiteSpace(bundle)) return;

        var images = Checkpoints.ToDictionary(checkpoint => checkpoint.Image, _ => new List<ImageChunk>());
        var imus = new List<(double At, ImageImuData Sample)>();
        var states = new SortedDictionary<uint, RobotState>();
        var received = new Dictionary<uint, double>();
        byte[]? calibration = null;
        uint? body = null;
        foreach (var (at, packet) in RecordedRobotInput.ReadInbound(bundle,
            time => time <= 30000 || time is >= 735000 and <= 973000, 973000, [0xCD, 0xED, 0xF0, 0xF2, 0xF4]))
        {
            switch (packet)
            {
                case NVOpResult { Tag: CameraCalibration.NvEntryTag, Result: 0 } nv:
                    calibration = nv.Data;
                    break;
                case ManufacturingID id:
                    body = id.BodyHwVersion;
                    break;
                case RobotState state when at > 735000:
                    states[state.Timestamp] = state;
                    break;
                case ImageImuData imu when at > 735000:
                    imus.Add((at, imu));
                    break;
                case ImageChunk chunk when images.TryGetValue(chunk.ImageId, out var chunks):
                    chunks.Add(chunk);
                    received[chunk.ImageId] = at;
                    break;
            }
        }
        Assert.NotNull(calibration);
        Assert.NotNull(body);

        const uint chargerTime = 945420;
        var markerFrames = new HashSet<uint>();
        var reportedObjects = new List<uint>();
        bool sawOriginMismatch = false;
        foreach (string line in File.ReadLines(Path.Combine(bundle, "events.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            var at = row.GetProperty("atMs").GetDouble();
            if (at > 973000) break;
            if (at < 741000) continue;
            if (row.TryGetProperty("line", out var log) &&
                log.GetString()!.Contains("VisionComponent.SetNextImage.OriginMismatch: Could not get pose data for t=746025", StringComparison.Ordinal))
                sawOriginMismatch = true;
            if (row.GetProperty("kind").GetString() != "engine-to-game") continue;
            var tag = row.GetProperty("tag").GetString();
            var payload = Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);
            if (tag == "0x43")
            {
                var reader = new CladReader(payload);
                uint time = reader.U32();
                int count = reader.U8();
                bool ranMarkers = false;
                for (int i = 0; i < count; ++i)
                    ranMarkers |= reader.U32() == (uint)VisionMode.DetectingMarkers;
                Assert.True(ranMarkers, $"missing marker mode at t={time}");
                markerFrames.Add(time);
            }
            if (tag == "0x44")
                reportedObjects.Add(BitConverter.ToUInt32(payload));
        }
        Assert.True(sawOriginMismatch);
        Assert.DoesNotContain(RejectedTime, markerFrames);
        Assert.True(markerFrames.Count(time => time > RejectedTime && time < chargerTime) > 2700);
        Assert.Contains(chargerTime, reportedObjects);
        Assert.DoesNotContain(reportedObjects, time => time > 743985 && time < chargerTime);

        using var fixture = new Fixture(sourceNvEmpty: true, bodyHwVersion: body.Value,
            sourceNvRaw: tag => tag == CameraCalibration.NvEntryTag ? calibration : null);
        var rig = fixture.Rig;
        var robot = fixture.Robot;
        var vision = fixture.M.Vision;
        rig.Robot.SetEnableFreeplayActivity(false);
        // The capture confirms marker mode is enabled for every selected frame. Keep only
        // that mode in the fixture so face/quality work and their queues do not affect the replay.
        vision.ModeEnableMask = 1 << (int)VisionMode.DetectingMarkers;
        vision.Schedules = AllVisionModesSchedule.InitDefaultSchedules();
        var results = new ConcurrentQueue<VisionFrameResult>();
        var observed = new ConcurrentQueue<NativeObservedObject>();
        var logs = new ConcurrentQueue<string>();
        rig.Engine.LogEntry += entry => logs.Enqueue(entry.Name + ": " + entry.Text);
        vision.World.Log += logs.Enqueue;
        var processed = new ConcurrentQueue<ProcessedImageReport>();
        using var processedReports = rig.Engine.AnimationMessages.SubscribeMessage(0x43, true,
            message => processed.Enqueue(Assert.IsType<ProcessedImageReport>(message)));
        vision.FrameProcessed += results.Enqueue;
        using var reports = rig.Engine.AnimationMessages.SubscribeMessage(0x44, true,
            message => observed.Enqueue(Assert.IsType<NativeObservedObject>(message)));

        foreach (var (image, time, code, type) in Checkpoints)
        {
            bool discarded = time == RejectedTime;
            Assert.Equal(!discarded, markerFrames.Contains(time));
            if (type.HasValue) Assert.Contains(time, reportedObjects);
            robot.PoseHistory.Clear();
            var around = states.Values.Where(state => state.Timestamp >= time - 120 && state.Timestamp <= time + 35).ToArray();
            Assert.NotEmpty(around);
            Assert.Contains(around, state => state.Timestamp <= time);
            Assert.Contains(around, state => state.Timestamp >= time);
            foreach (var state in around)
            {
                // Rebase the recorded origin ID to the fixture's owned root. Keep the firmware
                // frame IDs so the 11 -> 12 boundary still rejects the straddling image.
                state.PoseOriginId = robot.CurrentOriginId;
                using var pose = new Pose3d(Rotation3d.FromAngleAxis(state.Pose.Angle, new Vec3(0, 0, 1)),
                    new Vec3(state.Pose.X, state.Pose.Y, state.Pose.Z), parent: robot.GetNativeOrigin(robot.CurrentOriginId));
                Assert.Equal(0u, robot.PoseHistory.AddRawOdomState(state.Timestamp, pose, state));
            }
            using var context = new HistRobotState();
            uint resolved = 0;
            Assert.Equal(discarded ? 0x06000000u : 0u, robot.PoseHistory.GetRawStateAt(time, ref resolved, context, true));
            if (!discarded) robot.SetPose(context.Pose);

            var at = received[image];
            foreach (var (_, imu) in imus.Where(sample => sample.At > at - 280 && sample.At <= at))
                rig.Data(imu);
            foreach (var chunk in images[image]) rig.Data(chunk);
            rig.Tick();
            vision.WaitForProcessorIdle();
            using (rig.Engine.EnterSynchronousOwner())
                Assert.False(rig.Engine.VisionUpdateAllResultsFailed!());
            if (discarded)
            {
                Assert.Empty(results);
                Assert.DoesNotContain(processed, report => report.Timestamp == time);
                Assert.Contains(logs, line => line.Contains("VisionComponent.SetNextImage.OriginMismatch:", StringComparison.Ordinal) &&
                    line.Contains($"t={time}", StringComparison.Ordinal));
                output.WriteLine($"image {image}, timestamp {time}, discarded at the captured odometry frame boundary");
                continue;
            }
            Assert.True(results.TryDequeue(out var frame), $"no frame delivered for {image}/{time}");
            Assert.Equal(time, frame.Timestamp);
            Assert.Empty(results);
            Assert.Equal(code is { } marker ? new[] { marker } : [], frame.Markers.Select(m => m.Code));
            Assert.Contains(processed, report => report.Timestamp == time && report.Modes.Contains((uint)VisionMode.DetectingMarkers));
            var objectReports = observed.Where(r => r.Timestamp == time).ToArray();
            if (type is { } expected)
            {
                Assert.True(objectReports.Length == 1, $"image {image}/{time} produced {frame.Objects.Count} objects and {objectReports.Length} reports: {string.Join(" | ", logs.TakeLast(30))}");
                Assert.Equal((uint)expected, objectReports[0].Type);
            }
            else if (code is null || time == 908065)
                Assert.Empty(objectReports);
            output.WriteLine($"image {image}, timestamp {time}, markers {frame.Markers.Count}, observations {objectReports.Length}");
        }
    }
}
