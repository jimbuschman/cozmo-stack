using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class BridgeCommandTests
{
    [Theory]
    [InlineData("go-home", "{}")]
    [InlineData("explore", "{}")]
    [InlineData("come-here", "{}")]
    [InlineData("search-for-face", "{}")]
    [InlineData("mount-charger", """{"chargerId":31}""")]
    public async Task FailedNavigationWithoutAnObservationOffersACameraStep(string command, string json)
    {
        using var robot = CozmoRobot.CreateOffline();
        using var bridge = new CozmoBridge(robot);
        var result = await Invoke(bridge, command, json);
        var help = result.GetProperty("help");
        foreach (string field in new[] { "anchored", "distanceMm", "bearingDeg", "ageMs" })
            Assert.Equal(JsonValueKind.Null, help.GetProperty(field).ValueKind);
        Assert.Contains("get_camera_image", help.GetProperty("next").GetString());
    }

    [Fact]
    public async Task UnreturnedImageCannotQueueATurn()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var result = await Invoke(bridge, "turn-toward-image-point", """{"imageId":9,"x":90}""");
        Assert.False(result.GetProperty("admitted").GetBoolean());
        Assert.Equal("not verified", result.GetProperty("outcome").GetProperty("physical").GetProperty("status").GetString());
        Assert.Contains("imageId", result.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("event cursor gap")]
    [InlineData("bridge session ended")]
    [InlineData("robot disconnected")]
    public async Task EvidenceLossClosesPendingReceipts(string reason)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot, eventCapacity: 2);
        var call = Invoke(bridge, "turn-in-place", """{"angleRadians":1,"speedRadPerSec":1,"accelRadPerSec2":2}""");
        var runner = Assert.IsType<NativeTurnInPlaceRunner>(f.Robot.ActionList.GetCurrentAction());
        if (reason == "bridge session ended") bridge.Dispose();
        else if (reason == "robot disconnected") bridge.ReportLinkRecovery("link-lost", reason);
        else
            for (int i = 0; i < 3; i++) bridge.ReportLinkRecovery("diagnostic", "fixture");
        var result = await call.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("unknown", result.GetProperty("status").GetString());
        var receipt = result.GetProperty("outcome");
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("terminalEngineResult").ValueKind);
        Assert.Equal("unknown", receipt.GetProperty("physical").GetProperty("status").GetString());
        Assert.Equal(reason, receipt.GetProperty("physical").GetProperty("reason").GetString());
        Assert.Same(runner, f.Robot.ActionList.GetCurrentAction());
    }

    [Fact]
    public async Task PixelTurnUsesStampedExposurePoseForPreviouslyReturnedImageAfterNativeHistoryExpires()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        var clock = new BridgeEventPushTests.EventClock();
        using var bridge = new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        f.Yaw=.3f; f.Head=-.15f; f.Motors();
        f.Image(101, cube: true);
        var first=bridge.GetCameraImage().Metadata;
        Assert.Equal(101u, first.GetProperty("imageId").GetUInt32());
        uint exposure=first.GetProperty("robotTimestamp").GetUInt32();
        // Real history cull: advance the fixture's robot state/engine clock 15s,
        // then return another frame from a different body/head direction.
        f.Yaw=.7f; f.Head=.1f;
        for(int i=0;i<250;i++) f.Motors();
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.True(f.Robot.PoseHistory.OldestTimeStamp>exposure);
        f.Image(102, cube: true);
        Assert.Equal(102u, bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        var turn = Invoke(bridge, "turn-toward-image-point", """{"imageId":101,"x":200,"y":90}""");
        var runner = Assert.IsType<NativeTurnInPlaceRunner>(f.Robot.ActionList.GetCurrentAction());
        Assert.True(runner.Parameters.IsAbsolute);
        Assert.Equal(.3-Math.Atan2(40, 290), runner.Parameters.Angle0x88, 4);
        f.Robot.ActionList.Cancel(runner.Tag);
        f.Rig.Tick();
        var result = await turn.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.GetProperty("admitted").GetBoolean(), result.ToString());
        var angles = result.GetProperty("report");
        Assert.Equal(.3-Math.Atan2(40, 290), angles.GetProperty("bodyRadians").GetDouble(), 4);
        Assert.Equal(-0.15 + Math.Atan2(30, 291), angles.GetProperty("headRadians").GetDouble(), 4);
        clock.Advance(TimeSpan.FromSeconds(46));
        var expired=await Invoke(bridge,"turn-toward-image-point","""{"imageId":101,"x":200}""");
        Assert.False(expired.GetProperty("admitted").GetBoolean());
        Assert.Contains("expired imageId",expired.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ReturnedImageOriginChangeRefusesBothPixelCommands()
    {
        using var f=new Fixture(sourceNvEmpty:true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Motors(); f.Image(103,cube:true);
        Assert.Equal(103u,bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        uint origin=f.Robot.CurrentOriginId;
        f.Robot.Delocalize(false); f.Motors();
        Assert.NotEqual(origin,f.Robot.CurrentOriginId);
        int mark=f.Rig.Mark();
        foreach(string command in new[]{"turn-toward-image-point","approach-image-point"})
        {
            string json=command=="approach-image-point" ? """{"imageId":103,"x":200,"distanceMm":40}""" : """{"imageId":103,"x":200}""";
            var result=await Invoke(bridge,command,json);
            Assert.False(result.GetProperty("admitted").GetBoolean());
            Assert.Contains("origin changed",result.GetProperty("detail").GetString());
        }
        Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
    }

    [Fact]
    public void ExpectedPixelInvertsNativeAimAnglesUsingMeasuredPose()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        var cal = f.Rig.Robot.CameraSettings.Calibration!.Scaled(320, 240);
        var target = TurnTowardsImagePoint.Angles(cal, 200, 90, 0.3, -0.15);
        var before = CozmoBridge.ExpectedPixel(cal, target.BodyRad, target.HeadRad, 0.3, -0.15)!;
        Assert.Equal(200, before.X, 4);
        Assert.Equal(90, before.Y!.Value, 4);
        var after = CozmoBridge.ExpectedPixel(cal, target.BodyRad, target.HeadRad, target.BodyRad, target.HeadRad)!;
        Assert.Equal(cal.CenterX, after.X);
        Assert.Equal(cal.CenterY, after.Y!.Value);
        Assert.True(after.WithinFrame);
        Assert.Null(CozmoBridge.ExpectedPixel(cal, target.BodyRad, null, target.BodyRad, 0)!.Y);
        Assert.Null(CozmoBridge.ExpectedPixel(cal, Math.PI, null, 0, 0));
    }

    [Fact]
    public async Task ImageApproachCompletesNativeDriveAndWaitsForPostDriveFrame()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors(); f.Image(220, cube: true);
        Assert.Equal(220u, bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        var stale = await Invoke(bridge, "approach-image-point", """{"imageId":219,"x":160,"distanceMm":40}""");
        Assert.False(stale.GetProperty("admitted").GetBoolean());
        using var cancel = new CancellationTokenSource();
        var approach = Invoke(bridge, "approach-image-point", """{"imageId":220,"x":160,"distanceMm":40}""", cancel.Token);
        int mark = f.Rig.Mark();
        for (int i = 0; i < 100 && !f.Rig.SentSince(mark).OfType<ExecutePath>().Any() && !approach.IsCompleted; i++)
        {
            f.Motors(); await Task.Delay(5);
        }
        var path = Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        var drive = Assert.IsType<Robot.Manipulation.DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal(40d, drive.DistanceMm);
        f.Rig.Data(new PathFollowingEvent { EventId = path.EventId, EventType = (byte)PathEventType.Started });
        f.X += 40; f.Motors();
        f.Rig.Data(new PathFollowingEvent { EventId = path.EventId, EventType = (byte)PathEventType.Completed });
        f.Rig.Tick();
        // No captured post-drive frame yet: do not mislabel the original image.
        Assert.False(approach.IsCompleted);
        for (uint id = 221; id < 250 && !approach.IsCompleted; id++)
        {
            f.Motors(); f.Image(id, cube: true); await Task.Delay(10);
        }
        var reply = await approach.WaitAsync(TimeSpan.FromSeconds(4));
        var report = reply.GetProperty("report");
        Assert.Equal(0u, report.GetProperty("turnEngineResult").GetUInt32());
        Assert.Equal(0u, report.GetProperty("driveEngineResult").GetUInt32());
        Assert.Null(report.GetProperty("stopReason").GetString());
        Assert.True(report.GetProperty("freshImageAvailable").GetBoolean());
        Assert.True(report.GetProperty("freshImageId").GetUInt32() > 220);
        Assert.Equal(160d, report.GetProperty("turn").GetProperty("expectedPixel").GetProperty("x").GetDouble(), 3);
    }

    [Fact]
    public async Task ImageApproachCannotStartSecondLegAfterBridgeDisposes()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors(); f.Image(230, cube: true);
        bridge.GetCameraImage();
        var approach = Invoke(bridge, "approach-image-point", """{"imageId":230,"x":200,"distanceMm":40}""");
        var turn = Assert.IsType<NativeTurnInPlaceRunner>(f.Robot.ActionList.GetCurrentAction());
        int mark = f.Rig.Mark();
        bridge.Dispose();
        var reply = await approach.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("unknown", reply.GetProperty("status").GetString());
        for (int i = 0; i < 30; i++) { f.Motors(); await Task.Delay(5); }
        Assert.True(turn.DestructionObserved);
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
        Assert.IsNotType<Robot.Manipulation.DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
    }

    [Fact]
    public async Task ImageApproachCapsNativeDriveAndCliffStopPreventsContinuation()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors(); f.Image(210, cube: true);
        Assert.Equal(210u, bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        using var cancel = new CancellationTokenSource();
        var approach = Invoke(bridge, "approach-image-point", """{"imageId":210,"x":160,"distanceMm":900}""", cancel.Token);
        for (int i = 0; i < 100 && f.Robot.ActionList.GetCurrentAction() is not Robot.Manipulation.DriveStraightAction && !approach.IsCompleted; i++)
        {
            f.Motors(); await Task.Delay(5);
        }
        var drive = Assert.IsType<Robot.Manipulation.DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal((double)CozmoBridge.ApproachMaximumDistanceMm, drive.DistanceMm); // 500 since 2026-12-15 (floor)
        Assert.Equal(50f, drive.SpeedMmps);
        Assert.False(drive.ShouldPlayAnimation);
        f.Rig.Data(new RobotStopped { Field0 = 1 });
        f.Rig.Data(new CliffEvent { Timestamp = f.Robot.StoredState!.Timestamp, DetectedFlags = 3, DidStopForCliff = true });
        f.Rig.Tick();
        // A camera frame strictly newer than the completion state provides the return ID.
        for (uint id = 211; id < 250 && !approach.IsCompleted; id++)
        {
            f.Motors(RobotStatusFlag.CliffDetected); f.Image(id, cube: true); await Task.Delay(10);
        }
        var reply = await approach.WaitAsync(TimeSpan.FromSeconds(4));
        var report = reply.GetProperty("report");
        Assert.Equal(900f, report.GetProperty("requestedDistanceMm").GetSingle());
        Assert.Equal(CozmoBridge.ApproachMaximumDistanceMm, report.GetProperty("commandedDistanceMm").GetSingle());
        Assert.Contains("cliff", report.GetProperty("stopReason").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(0u, report.GetProperty("driveEngineResult").GetUInt32());
        Assert.True(report.GetProperty("freshImageAvailable").GetBoolean());
        Assert.True(report.GetProperty("freshImageId").GetUInt32() > 210);
        Assert.NotSame(drive, f.Robot.ActionList.GetCurrentAction());
    }

    // 0x005404F2/0x00540506 -> 0x006415C4..0x0064169A: requested tracks in
    // bit order, nonempty trees only, debug[key] in key order, and three trailing spaces.
    [Theory]
    [InlineData("head", """{"radians":0.18}""", CozmoMotion.HeadTrack, "HEAD_TRACK")]
    [InlineData("mount-charger", """{"chargerId":27}""", CozmoMotion.BodyTrack, "BODY_TRACK")]
    [InlineData("roll", """{"objectId":23}""", CozmoMotion.BodyTrack, "BODY_TRACK")]
    public async Task LockedTrackRefusalReportsTheNativeOwnerTextThroughRootCompletion(string command, string json, byte track, string trackName)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var motion = f.Rig.Robot.Motion;
        motion.LockTracks(track, "z", "Last");
        motion.LockTracks(track, "a", "First");
        motion.LockTracks(track, "a", "Second");
        motion.LockTracks(CozmoMotion.LiftTrack, "none", "NotRequested");
        string ownerText = $"{trackName} locked by First[a] Second[a] Last[z]   ";
        // DriveToRoll's initial drive failure is ignored. The eventual RollObject
        // requests all three motor tracks, so the root must carry that later warning.
        string expected = command == "roll"
            ? $"Required tracks HEAD_TRACK+LIFT_TRACK+BODY_TRACK locked because LIFT_TRACK locked by NotRequested[none]   {ownerText}"
            : $"Required tracks {trackName} locked because {ownerText}";
        var reports = new List<ActionCompletionReport>();
        f.Rig.Engine.ActionCompleted += reports.Add;
        var task = Invoke(bridge, command, json);
        var action = Assert.IsAssignableFrom<ActionRunner>(f.Robot.ActionList.GetCurrentAction());
        for (int tick = 0; tick < 5 && f.Robot.ActionList.ContainsRunner(action); tick++)
            f.Rig.Tick();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(EngineActionResult.TracksLocked, result.GetProperty("engineResult").GetUInt32());
        Assert.Equal("TRACKS_LOCKED", result.GetProperty("engineResultName").GetString());
        Assert.Equal(expected, result.GetProperty("detail").GetString());
        Assert.Equal(expected, Assert.Single(reports.Where(r => r.Tag == action.Tag)).TrackLockDetail);
        Assert.Contains(f.Rig.Log, line => line.EndsWith("IActionRunner.Update.TracksLockedBecause: " + expected, StringComparison.Ordinal));
        Assert.DoesNotContain(f.Rig.Log, line => line.Contains("MISSING") && line.Contains("TracksLockedBecause"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoHomeChoosesNativePlannerAfterLiveChargerWasDeleted(bool enabled)
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions {
            ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
            C2 = CozmoC2Settings.McpDefaults with { GoHome = enabled } });
        using var bridge = new CozmoBridge(f.Rig.Robot);
        for (uint frame = 501; frame < 506; frame++)
        {
            f.Motors();
            f.Image(frame, cube:true, cubeX:180, markerObjectType:Cozmo.Protocol.ObjectType.Charger_Basic);
        }
        var charger = Assert.Single(f.M.World.LocatedObjects.Where(o => o.Type == Cozmo.Protocol.ObjectType.Charger_Basic));
        var filter = new BlockWorldFilter();
        filter.AllowedIds.Add(charger.ObjectId);
        f.M.World.DeleteLocatedObjects(filter);
        // The ramp geometry alone does not establish electrical contact.
        f.Rig.Robot.Sensors.SetOnChargerPlatform(true);
        Assert.False(f.Rig.Robot.Sensors.OnChargerContacts);
        var result = Invoke(bridge, "go-home", "{}");
        if (!enabled)
        {
            var declined = await result;
            Assert.Contains("disabled", declined.GetProperty("detail").GetString());
            var help = declined.GetProperty("help");
            Assert.True(help.GetProperty("anchored").GetBoolean());
            Assert.InRange(help.GetProperty("distanceMm").GetDouble(), 140, 220);
            Assert.InRange(help.GetProperty("bearingDeg").GetDouble(), -10, 10);
            Assert.True(help.GetProperty("ageMs").TryGetUInt32(out _));
            return;
        }
        // docs/go-home-plan.md step 4: with no room map, the charger pose in his current origin takes him to the staging spot.
        const string staging = "driving to the staging spot from the charger pose in his current origin (no room map)";
        for (int i = 0; i < 300 && !f.Rig.Log.Any(line => line.Contains("C2:go-home: " + staging)); i++) { f.Motors(); await Task.Delay(10); }
        Assert.Contains(f.Rig.Log, line => line.Contains("C2:go-home: " + staging));
        Assert.False(result.IsCompleted);
        // Every failure to reach the staging spot is one try and he goes back for it; after three he reports.
        for (int i = 0; i < 2000 && !result.IsCompleted; i++)
        {
            if (f.Robot.ActionList.GetCurrentAction() is ActionRunner next) f.Robot.ActionList.Cancel(next.Tag);
            f.Rig.Tick();
            await Task.Delay(5);
        }
        var ended = await result.WaitAsync(TimeSpan.FromSeconds(10));
        var report = ended.GetProperty("report");
        Assert.Equal("tries-used", report.GetProperty("outcome").GetString());
        Assert.Equal(3, report.GetProperty("tries").GetArrayLength());
        Assert.Equal(3, report.GetProperty("stages").EnumerateArray().Count(e => e.GetString() == staging));
        Assert.Contains("back to the staging spot (try 3 of 3)", report.GetProperty("stages").ToString());
        Assert.True(report.GetProperty("facts").TryGetProperty("camera", out _));
        Assert.True(report.GetProperty("facts").TryGetProperty("headDeg", out _));
        Assert.DoesNotContain(f.Rig.Log, line => line.Contains("docking from the marker"));
    }

    // Robot session 2026-12-20 (baseline with C2:charger-dock off): go-home refused outright. docs/docking-design.md rule 6:
    // the plan runs with the engine's own mount whatever the docking layer's switches.
    [Fact]
    public async Task GoHomeRunsWithChargerDockAndMemoryOff()
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions {
            ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
            C2 = CozmoC2Settings.McpDefaults with { ChargerDock = false, ChargerMemory = false } });
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        using var cancel = new CancellationTokenSource();
        var pending = Invoke(bridge, "go-home", "{}", cancel.Token);
        for (int i = 0; i < 300 && !pending.IsCompleted && !f.Rig.Log.Any(line => line.Contains("one look round for the charger")); i++) { f.Motors(); await Task.Delay(10); }
        Assert.DoesNotContain("must be enabled", pending.IsCompleted ? (await pending).GetRawText() : "");
        Assert.Contains(f.Rig.Log, line => line.Contains("C2:go-home: ") && line.Contains("one look round for the charger"));
        cancel.Cancel();
        f.Rig.Tick();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    [Fact]
    public async Task GoHomeWithAnUnanchoredChargerRequestsLowHeadScanBeforeAnyDrive()
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions {
            ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
            C2 = CozmoC2Settings.McpDefaults });
        using var bridge = new CozmoBridge(f.Rig.Robot);
        for (uint frame = 501; frame < 506; frame++)
        {
            f.Motors();
            f.Image(frame, cube:true, cubeX:180, markerObjectType:Cozmo.Protocol.ObjectType.Charger_Basic);
        }
        f.Robot.Delocalize(false);
        f.Motors();
        Assert.Null(CozmoBridge.GoHomeGoal(f.Robot));
        using var cancel = new CancellationTokenSource();
        var pending = Invoke(bridge, "go-home", "{}", cancel.Token);
        // docs/go-home-plan.md step 3: not placed, he looks once before any drive.
        for (int i = 0; i < 300 && !f.Rig.Log.Any(line => line.Contains("one look round for the charger")); i++) { f.Motors(); await Task.Delay(10); }
        Assert.Contains(f.Rig.Log, line => line.Contains("C2:go-home: no room map yet and no charger pose in his current origin: one look round"));
        Assert.DoesNotContain(f.Rig.Log, line => line.Contains("C2:go-home: driving to the staging spot"));
        cancel.Cancel();
        f.Rig.Tick();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    [Fact]
    public async Task MissingFaceSuccessExplainsThatNoTurnTargetWasAvailable()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        int mark = f.Rig.Mark();
        var task = Invoke(bridge, "turn-to-face", """{"faceId":1,"maximumTurnRadians":3.14}""");
        f.Rig.Tick();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0u, result.GetProperty("engineResult").GetUInt32());
        Assert.False(result.GetProperty("report").GetProperty("facePoseAvailable").GetBoolean());
        var outcome = result.GetProperty("outcome");
        Assert.True(outcome.GetProperty("submitted").GetBoolean());
        Assert.True(outcome.GetProperty("admitted").GetBoolean());
        Assert.Equal(0u, outcome.GetProperty("terminalEngineResult").GetUInt32());
        Assert.Equal("not verified", outcome.GetProperty("physical").GetProperty("status").GetString());
        Assert.Contains("no target face pose", outcome.GetProperty("physical").GetProperty("reason").GetString());
        Assert.Contains("no turn target was available", result.GetProperty("detail").GetString());
        Assert.DoesNotContain(f.Rig.SentSince(mark), message => message is Cozmo.Protocol.SetHeadAngle or Cozmo.Protocol.SetBodyAngle);
    }

    [Fact]
    public async Task SessionSevenFaceTurnWithNoObservationKeepsTheNativeResult()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_SESSION7_CLIFF_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var log = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(bundle))!,
            "20261126-095137-LLM-SESSION", "events.jsonl");
        int? missingFace = null;
        uint? recordedResult = null;
        foreach (string line in File.ReadLines(log))
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("structuredContent", out var data) || data.ValueKind != JsonValueKind.Object) continue;
            if (data.TryGetProperty("knownFaces", out var faces))
                foreach (var face in faces.EnumerateArray())
                    if (face.GetProperty("lastObservedTimestamp").ValueKind == JsonValueKind.Null)
                        missingFace = face.GetProperty("faceId").GetInt32();
            if (data.TryGetProperty("events", out var events))
                foreach (var entry in events.EnumerateArray())
                    if (entry.GetProperty("type").GetString() == "action-completed" &&
                        entry.GetProperty("payload").GetProperty("completion") is var completion &&
                        completion.GetProperty("actionType").GetInt32() == 41)
                        recordedResult = completion.GetProperty("result").GetUInt32();
        }
        Assert.Equal(1, missingFace);
        Assert.Equal(0u, recordedResult);
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var turn = bridge.ExecuteAsync("turn-to-face", JsonSerializer.SerializeToElement(new { faceId = missingFace, maximumTurnRadians = MathF.PI }));
        f.Rig.Tick();
        var reply = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(recordedResult, reply.GetProperty("engineResult").GetUInt32());
        Assert.Equal("not verified", reply.GetProperty("outcome").GetProperty("physical").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("head", """{"radians":0.18}""", "MoveAction", 18)]
    [InlineData("lift", """{"heightMm":45}""", "MoveAction", 19)]
    [InlineData("drive-straight", """{"distanceMm":-125,"speedMmps":35,"shouldPlayAnimation":false}""", "DriveStraightAction", 8)]
    [InlineData("turn-in-place", """{"angleRadians":-1.2,"speedRadPerSec":1.4,"accelRadPerSec2":0.8}""", "NativeTurnInPlaceRunner", 40)]
    [InlineData("turn-to-face", """{"faceId":-7,"maximumTurnRadians":2}""", "NativeLastFaceRunner", 41)]
    [InlineData("turn-to-cube", """{"objectId":23,"maximumTurnRadians":2}""", "NativeTurnTowardsObjectRunner", 44)]
    [InlineData("track-face", """{"faceId":-7,"headOnly":true}""", "NativeTrackFaceRunner", 35)]
    [InlineData("animation", """{"trigger":"CodeLabHappy","loops":2,"useSafeLiftMotion":false,"ignoreHeadTrack":true}""", "TriggerAnimationAction", 26)]
    [InlineData("pickup", """{"objectId":23,"driveToObject":false}""", "NativePickupObjectRunner", 21)]
    [InlineData("put-down", "{}", "NativePlaceGroundRunner", 24)]
    [InlineData("roll", """{"objectId":23}""", "NativeDriveToRollRunner", 31)]
    [InlineData("stack", """{"objectId":23}""", "NativeDriveToPlaceOnBeaconRunner", 21)]
    [InlineData("flip", """{"objectId":23}""", "NativeDriveAndFlipRunner", 15)]
    [InlineData("wheelie", """{"objectId":23}""", "NativeDriveToPopAWheelieRunner", 29)]
    [InlineData("go-to-pose", """{"xMm":200,"yMm":54,"angleRadians":1.4}""", "DriveToPoseAction", 12)]
    [InlineData("mount-charger", """{"chargerId":27}""", "NativeDriveToMountChargerRunner", -2)]
    public async Task CommandsReachTheExistingActionListAndKeepTheNativeResult(string command, string json, string runnerName, int type)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        using var cancel = new CancellationTokenSource();

        var task = Invoke(bridge, command, json, cancel.Token);
        var runner = Assert.IsAssignableFrom<ActionRunner>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal(runnerName, runner.GetType().Name);
        Assert.Equal(type, runner.Type);
        switch (runner)
        {
            case Robot.Manipulation.DriveStraightAction drive:
                Assert.False(drive.ShouldPlayAnimation);
                Assert.Equal((-125d, 35f), (drive.DistanceMm, drive.SpeedMmps));
                break;
            case NativeTurnInPlaceRunner turn:
                Assert.Equal(-1.2f, turn.Parameters.Angle0x88);
                break;
            case NativeLastFaceRunner face:
                Assert.Equal(-7, face.RequestedId);
                Assert.Equal(2f, face.MaximumTurn);
                break;
            case NativeTrackFaceRunner track:
                Assert.Equal(1u, track.RequiredTrackMask);
                break;
            case Robot.Manipulation.NativePickupObjectRunner pickup:
                Assert.Equal(23u, pickup.TargetId);
                break;
            case Robot.Manipulation.NativeDriveToRollRunner roll:
                Assert.Equal(23u, roll.Roll.Action.ObjectId);
                break;
            case Robot.Manipulation.NativeDriveToPlaceOnBeaconRunner stack:
                Assert.Equal(23u, stack.Drive!.Action.ObjectId);
                break;
            case Robot.Manipulation.DriveToPoseAction goTo:
                var goal = Assert.Single(goTo.Goals!);
                Assert.Equal(new Vec3(200, 54, 0), goal.Translation);
                Assert.Equal(1.4f, (float)goal.AngleAroundZ, 5);
                break;
            case TriggerAnimationAction animation:
                Assert.Equal((AnimationTrigger.CodeLabHappy, 2, 1), (animation.Request.Trigger, animation.Request.Argument2, animation.Request.Argument4));
                break;
            case Robot.Manipulation.NativeDriveAndFlipRunner flip:
                Assert.Equal(23u, flip.Flip.Target);
                break;
            case Robot.Manipulation.NativeDriveToPopAWheelieRunner wheelie:
                Assert.Equal(23u, wheelie.Pop.Action.ObjectId);
                break;
            case Robot.Manipulation.NativeDriveToMountChargerRunner mount:
                Assert.Equal(27u, mount.Drive.Action.ObjectId);
                break;
        }
        if (command == "track-face")
        {
            var admission = await task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("submitted", admission.GetProperty("status").GetString());
            Assert.Equal(runner.Tag, admission.GetProperty("report").GetProperty("actionTag").GetUInt32());
            Assert.True(f.Robot.ActionList.ContainsRunner(runner));
            Assert.Equal("submitted", (await Invoke(bridge, "cancel-action", $"{{\"actionTag\":{runner.Tag}}}")).GetProperty("status").GetString());
            f.Rig.Tick();
            f.Rig.Engine.DrainAppDelivery();
            var ended = Assert.Single(bridge.ReadEvents().GetProperty("events").EnumerateArray(),
                e => e.GetProperty("type").GetString() == "action-completed" && e.GetProperty("payload").GetProperty("completion").GetProperty("tag").GetUInt32() == runner.Tag);
            Assert.Equal(0x02000001u, ended.GetProperty("payload").GetProperty("completion").GetProperty("result").GetUInt32());
            return;
        }
        cancel.Cancel();
        f.Rig.Tick();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0x02000001u, result.GetProperty("engineResult").GetUInt32());
        Assert.Equal("NOT_STARTED", result.GetProperty("engineResultName").GetString());
    }

    [Fact]
    public async Task SayTextAdmitsTheExistingSpeechAction()
    {
        if (!OperatingSystem.IsWindows() || Robot.Emulation.ShippedLibraries.FindLibDir() is null) return;
        string banks = GraphRig.FindMeta() ?? throw new InvalidOperationException("Shipped banks missing");
        var options = new CozmoEngineOptions
        {
            ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), SpeechSoundBankDirectory = banks,
            LabLocaleLanguage = "en", BlockPoolPath = "",
        };
        using var f = new Fixture(engineOptions: options, sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        using var cancel = new CancellationTokenSource();

        var task = Invoke(bridge, "say-text", """{"text":"Hello Cozmo"}""", cancel.Token);
        Assert.Equal("Hello Cozmo", Assert.IsType<SayTextAction>(f.Robot.ActionList.GetCurrentAction()).Text);

        cancel.Cancel();
        f.Rig.Tick();
        var reply = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(reply.GetProperty("admitted").GetBoolean());
        Assert.Equal("NOT_STARTED", reply.GetProperty("engineResultName").GetString());
    }

    [Theory]
    [InlineData(true,true)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task ChargerSpeechUsesScopedBodyMaskAndSurvivesContactBlip(bool enabled,bool onCharger)
    {
        if(!OperatingSystem.IsWindows() || Robot.Emulation.ShippedLibraries.FindLibDir() is null)return;
        using var sink=new SpeechLatencyTests.SilentSink();
        var options=new CozmoEngineOptions { ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
            LabLocaleLanguage="en",BlockPoolPath="",C2=CozmoC2Settings.Baseline with { SpeechExpression=enabled } };
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:options,engineCreated:e=>e.RuntimeAudioSinkForTest=()=>sink);
        await Assert.IsType<CannedSpeechOwner>(f.Rig.Engine.RuntimeWwiseAudio).Ready.WaitAsync(TimeSpan.FromSeconds(25));
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        var manager=f.Robot.BehaviorManagerOwner!;
        var status=onCharger?RobotStatusFlag.IsOnCharger:0;
        // The native manager's sticky first-queued-action gate opens before
        // the first PlacedOnCharger WantsToRun call (M8-012 C3).
        var warmup=f.Rig.Robot.Motion.QueueAiHeadAngleAsync(0);
        for(int i=0;i<20&&!warmup.IsCompleted;i++)f.Motors();
        Assert.Equal(0u,(await warmup.WaitAsync(TimeSpan.FromSeconds(3))).EngineResult);
        f.Motors(status);
        // Native PlacedOnCharger's first WantsToRun call starts a 20s gate,
        // not a debounce of each contact edge (0x00614474..0x006144B6).
        f.Rig.NowNs+=21_000_000_000;
        f.Motors(status);
        Assert.False(f.Robot.ActionList.ExternalActionsDisabled);
        Assert.Equal(onCharger,f.Rig.Robot.Sensors.OnChargerContacts);
        f.Rig.Robot.DirectSpeechComponentForTest=new TextToSpeechComponent((_,_,_)=>Enumerable.Repeat(.1f,44100*2).ToArray());
        using var bridge=new CozmoBridge(f.Rig.Robot);
        using var cancel=new CancellationTokenSource();
        var pending=Invoke(bridge,"say-text","""{"text":"Hmm, I wonder where my cube went?", "trigger":"CodeLabWondering", "tracksToLock":1}""",cancel.Token);
        var runner=Assert.IsType<SayTextAction>(f.Robot.ActionList.GetCurrentAction());
        bool protectedSpeech=enabled&&onCharger;
        try
        {
            Assert.Equal(protectedSpeech?5:1,runner.CannedTracks);
            Assert.Equal(!protectedSpeech,manager.IsReactionTriggerEnabled(ReactionTrigger.PlacedOnCharger));
            Assert.Equal(!enabled,manager.IsReactionTriggerEnabled(ReactionTrigger.FacePositionUpdated));
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp));
            for(int i=0;i<150&&!pending.IsCompleted && runner.ChildForTest is not { State:EngineActionResult.Running };i++)
            {
                f.Motors(status);await Task.Delay(10);
            }
            Assert.NotNull(runner.ChildForTest);
            Assert.False(pending.IsCompleted,string.Join("\n",f.Rig.Log.TakeLast(25)));
            Assert.Equal(protectedSpeech,f.Rig.Robot.Motion.AreAnyTracksLocked(4));
            if(onCharger)
            {
                var edges=new List<bool>();
                f.Rig.Robot.Sensors.ChargerEvent += edges.Add;
                // 540 ms contact gap from session 10, delivered via native F0.
                for(int i=0;i<9;i++)f.Motors();
                f.Motors(RobotStatusFlag.IsOnCharger);
                Assert.Equal(new[]{false,true},edges);
                if(protectedSpeech)
                {
                    Assert.True(f.Robot.ActionList.ContainsRunner(runner));
                    Assert.NotEqual(ReactionTrigger.PlacedOnCharger,manager.CurrentReactionTrigger);
                    Assert.False(pending.IsCompleted);
                }
                else
                {
                    Assert.True(manager.CurrentReactionTrigger==ReactionTrigger.PlacedOnCharger,string.Join("\n",f.Rig.Log.TakeLast(45)));
                    Assert.False(f.Robot.ActionList.ContainsRunner(runner));
                }
            }
        }
        finally {cancel.Cancel();f.Rig.Tick();f.Robot.ActionList.Clear();}
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(protectedSpeech?5:1,reply.GetProperty("report").GetProperty("tracksToLock").GetInt32());
        if(enabled)
        {
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.FacePositionUpdated));
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.PlacedOnCharger));
            Assert.False(f.Rig.Robot.Motion.AreAnyTracksLocked(4));
        }
    }

    [Fact]
    public async Task ACompletedHeadCommandReportsTheMotorResult()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var rig = f.Rig;
        int mark = rig.Mark();
        var task = Invoke(bridge, "head", """{"radians":0.23}""");
        rig.Tick();
        var motor = Assert.Single(rig.SentSince(mark).OfType<SetHeadAngle>());
        Assert.Equal(0.23f, motor.AngleRad);
        rig.Data(new MotorActionAck { ActionId = motor.ActionId });
        rig.Tick();
        rig.State(RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos, head: 0.23f);

        var result = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.GetProperty("admitted").GetBoolean());
        Assert.Equal(0u, result.GetProperty("engineResult").GetUInt32());
        Assert.Equal("SUCCESS", result.GetProperty("engineResultName").GetString());
    }

    [Fact]
    public async Task FaceCommandsUseTheNativeGameMessagesAndWaitForMatchingReports()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var engine = f.Rig.Engine;
        var requests = new List<object>();
        using var enroll = engine.AnimationMessages.SubscribeMessage(0x87, false, message => requests.Add(message));
        using var rename = engine.AnimationMessages.SubscribeMessage(0x8C, false, message => requests.Add(message));
        using var erase = engine.AnimationMessages.SubscribeMessage(0x89, false, message => requests.Add(message));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var teaching = Invoke(bridge, "teach-face", """{"name":"Ada","saveId":7}""", cancel.Token);
        f.Rig.Tick();
        var enrollRequest = Assert.IsType<NativeEnrollmentRequest>(Assert.Single(requests));
        Assert.NotNull(enrollRequest.MusicScope);
        Assert.Equal(new NativeEnrollmentRequest("Ada", 0, 7, true, true, true), enrollRequest with { MusicScope = null });
        Assert.Equal("MeetCozmo", bridge.GetState().GetProperty("activity").GetString());
        f.Robot.PublishEnrollmentResult(0, 8, "Unrelated");
        engine.DrainAppDelivery();
        Assert.False(teaching.IsCompleted);
        f.Robot.PublishEnrollmentResult(3, 7, "Ada");
        engine.DrainAppDelivery();
        var enrollment = await teaching;
        Assert.Equal(3u, enrollment.GetProperty("engineResult").GetUInt32());
        Assert.Equal("TimedOut", enrollment.GetProperty("engineResultName").GetString());
        Assert.Equal(7, enrollment.GetProperty("report").GetProperty("id").GetInt32());
        Assert.Equal("failed", enrollment.GetProperty("faceOperation").GetProperty("outcome").GetString());

        var renaming = Invoke(bridge, "rename-face", """{"faceId":7,"oldName":"Ada","newName":"Grace"}""", cancel.Token);
        f.Rig.Tick();
        Assert.Equal(new NativeRenameFaceRequest(7, "Ada", "Grace"), requests[1]);
        f.Robot.PublishFaceRenamed(7, "Unrelated");
        engine.DrainAppDelivery();
        Assert.False(renaming.IsCompleted);
        f.Robot.PublishFaceRenamed(7, "Grace");
        engine.DrainAppDelivery();
        var renamed = await renaming;
        Assert.Equal("confirmed", renamed.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, renamed.GetProperty("engineResult").ValueKind);
        Assert.Equal("Grace", renamed.GetProperty("report").GetProperty("name").GetString());
        Assert.Equal("renamed", renamed.GetProperty("faceOperation").GetProperty("outcome").GetString());

        var erasing = Invoke(bridge, "erase-face", """{"faceId":7}""", cancel.Token);
        f.Rig.Tick();
        var request = Assert.IsType<NativeEraseFaceRequest>(requests[2]);
        Assert.Equal(7, request.Id);
        Assert.Same(f.Robot, request.Owner);
        engine.DeliverAnimationReportToApp(0x57, new byte[] { 7, 0, 0, 0, 0 }, engine.CaptureFaceErased(new(7, "")));
        engine.DrainAppDelivery();
        var erased = await erasing;
        Assert.Equal(7, erased.GetProperty("report").GetProperty("id").GetInt32());
        Assert.Equal("confirmed", erased.GetProperty("status").GetString());
        Assert.Null(erased.GetProperty("engineResultName").GetString());
        Assert.Equal("erased", erased.GetProperty("faceOperation").GetProperty("outcome").GetString());
        Assert.Equal("", erased.GetProperty("report").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, erased.GetProperty("faceOperation").GetProperty("lastKnownName").ValueKind);

        var wrongFace = Invoke(bridge, "teach-face", """{"name":"Ada"}""", cancel.Token);
        f.Rig.Tick();
        f.Robot.PublishEnrollmentResult(1, 8, "Grace");
        engine.DrainAppDelivery();
        var refused = await wrongFace;
        Assert.Equal("SawWrongFace", refused.GetProperty("engineResultName").GetString());
        Assert.Equal(8, refused.GetProperty("report").GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FreeplayPostsThePublicActivityRequest(bool enabled)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Rig.Robot.SetEnableFreeplayActivity(!enabled);
        f.Rig.Tick();

        var result = await Invoke(bridge, "freeplay", enabled ? """{"enabled":true}""" : """{"enabled":false}""");
        f.Rig.Tick();
        Assert.Equal("submitted", result.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("engineResult").ValueKind);
        Assert.Equal(enabled, !f.Runtime.Tracker.PausedFlags.Contains(FreeplayPauseFlag.GameControl));
    }

    [Fact]
    public void CatalogueExposesAllCommandsAndTheirArgumentSchemas()
    {
        using var robot = CozmoRobot.CreateOffline();
        using var bridge = new CozmoBridge(robot);
        var entries = bridge.GetCommandCatalogue().EnumerateArray().ToArray();
        Assert.Equal(new[]
        {
            "turn-toward-image-point", "ground-distance", "approach-image-point", "head", "lift", "back-on", "cross-obstacle", "drive-straight", "calibrate-heading", "turn-in-place", "turn-to-face", "turn-to-cube", "track-face",
            "animation", "say-text", "pickup", "set-carrying", "put-down", "roll", "stack", "flip", "wheelie", "go-to-pose",
            "define-custom-object", "mark-object-gone", "forget-custom-object", "list-custom-objects", "turn-to-object", "go-to-object", "remember-fact", "forget-fact", "list-facts", "surface-boundary", "label-place", "list-places", "confirm-place", "forget-place", "go-to-place", "reanchor", "approach-person", "drive-off-charger", "explore", "get-room-map", "go-to-room-point", "relocalize", "explore-room", "label-room-place", "go-to-room-place", "go-home", "mount-charger", "search-for-face", "come-here", "face-directed-response", "teach-face", "enroll-face", "rename-face", "erase-face", "set_camera_color", "camera-settings", "set-headlight",
            "set-backpack-lights", "set-cube-lights", "connect", "lock-reactions", "unlock-reactions", "cancel-action", "request-behavior", "emotion-event", "request-activity", "request-spark", "play-arbitrary-anim", "freeplay", "wake", "set_needs_mode", "set_needs",
        }, entries.Select(entry => entry.GetProperty("name").GetString()));
        Assert.All(entries, entry =>
        {
            var schema = entry.GetProperty("argumentsSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            foreach (var name in schema.GetProperty("required").EnumerateArray())
                Assert.True(schema.GetProperty("properties").TryGetProperty(name.GetString()!, out _));
        });
        var animation = entries.Single(e => e.GetProperty("name").GetString() == "animation").GetProperty("argumentsSchema").GetProperty("properties");
        Assert.Contains(animation.GetProperty("trigger").GetProperty("enum").EnumerateArray(), name => name.GetString() == "CodeLabHappy");
        Assert.Equal(1, animation.GetProperty("loops").GetProperty("default").GetInt32());
        var carrying = entries.Single(e => e.GetProperty("name").GetString() == "set-carrying").GetProperty("argumentsSchema");
        Assert.Equal(new[] { "enabled" }, carrying.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("boolean", carrying.GetProperty("properties").GetProperty("enabled").GetProperty("type").GetString());
        Assert.Equal("string", carrying.GetProperty("properties").GetProperty("note").GetProperty("type").GetString());

    }

    [Theory]
    [InlineData("unknown", "{}", "unknown-command")]
    [InlineData("head", "[]", "invalid-arguments")]
    [InlineData("head", "{}", "invalid-arguments")]
    [InlineData("head", """{"radians":0.2,"radians":0.3}""", "invalid-arguments")]
    [InlineData("head", """{"radians":1e40}""", "invalid-arguments")]
    [InlineData("head", """{"radians":"0.2"}""", "invalid-arguments")]
    [InlineData("head", """{"radians":0.2,"misspelling":true}""", "invalid-arguments")]
    [InlineData("roll", """{"objectId":-1}""", "invalid-arguments")]
    [InlineData("roll", """{"objectId":2.3}""", "invalid-arguments")]
    [InlineData("animation", """{"trigger":"12"}""", "invalid-arguments")]
    [InlineData("freeplay", """{"enabled":1}""", "invalid-arguments")]
    [InlineData("say-text", """{"text":""}""", "invalid-arguments")]
    [InlineData("say-text", """{"text":"\ud800"}""", "invalid-arguments")]
    public async Task InvalidRequestsFailBeforeTouchingTheApi(string command, string json, string code)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var initial = f.Robot.ActionList.GetCurrentAction();
        var result = await Invoke(bridge, command, json);
        Assert.Equal(code, result.GetProperty("error").GetProperty("code").GetString());
        Assert.Same(initial, f.Robot.ActionList.GetCurrentAction());
    }

    [Fact]
    public async Task Camera_settings_returns_to_auto_with_only_auto_given()
    {
        // Robot session 2026-12-17: {"auto":true} failed with "Missing argument 'exposureMs'" though the tool says to omit it.
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        foreach (var args in new[] { """{"auto":true}""", "{}" })
        {
            var r = await Invoke(bridge, "camera-settings", args);
            Assert.False(r.TryGetProperty("error", out _), r.ToString());
        }
    }

    [Fact]
    public async Task Camera_image_reports_the_exposure_in_force_and_whether_auto_is_on()
    {
        // Robot sessions 2026-12-19: a hand-set 20 ms / gain 2 was left on unseen; the image now says which is in force.
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        f.Image(101);
        Assert.True(bridge.GetCameraImage().Metadata.GetProperty("camera").GetProperty("autoExposure").GetBoolean());
        var r = await Invoke(bridge, "camera-settings", """{"exposureMs":20,"gain":2}""");
        Assert.False(r.TryGetProperty("error", out _), r.ToString());
        f.Motors();
        f.Image(102);
        var camera = bridge.GetCameraImage().Metadata.GetProperty("camera");
        Assert.False(camera.GetProperty("autoExposure").GetBoolean());
        Assert.True(camera.TryGetProperty("exposureMs", out _));
        Assert.True(camera.TryGetProperty("maxExposureMs", out _));
        await Invoke(bridge, "camera-settings", """{"auto":true}""");
        Assert.True(bridge.GetCameraImage().Metadata.GetProperty("camera").GetProperty("autoExposure").GetBoolean());
    }

    [Fact]
    public async Task Go_home_turns_auto_exposure_on_unless_a_caller_hand_set_it()
    {
        // Operator 2026-12-19: auto-exposure during go-home looks unless the caller explicitly set otherwise; say which.
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        Assert.Contains("auto-exposure on", bridge.GoHomeCameraSetup());
        // Something other than camera-settings left it off: go-home turns it back on.
        using (f.Rig.Robot.Engine.EnterSynchronousOwner()) f.Rig.Robot.CameraSettings.SetAndDisableAutoExposure(20, 2f);
        Assert.False(f.Rig.Robot.CameraSettings.AutoExposureEnabled);
        Assert.Contains("turned it on", bridge.GoHomeCameraSetup());
        Assert.True(f.Rig.Robot.CameraSettings.AutoExposureEnabled);
        // A caller's hand-set exposure is left as set, and the stage says so.
        var r = await Invoke(bridge, "camera-settings", """{"exposureMs":20,"gain":2}""");
        Assert.False(r.TryGetProperty("error", out _), r.ToString());
        Assert.Contains("left as set", bridge.GoHomeCameraSetup());
        Assert.False(f.Rig.Robot.CameraSettings.AutoExposureEnabled);
        await Invoke(bridge, "camera-settings", """{"auto":true}""");
        Assert.Contains("auto-exposure on", bridge.GoHomeCameraSetup());
    }

    [Fact]
    public void Go_home_holds_mood_reactions_and_releases_them()
    {
        // Robot trial 2026-12-19 (4): a hiccup took his actions mid-dock; on the way home they move his lift and head.
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        var manager = f.Robot.BehaviorManagerOwner!;
        Assert.True(manager.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.Hiccup));
        using (var held = bridge.GoHomeReactionLock(f.Robot))
        {
            Assert.NotNull(held);
            Assert.False(manager.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.Hiccup));
            Assert.False(manager.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.Frustration));
            Assert.True(manager.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.UnexpectedMovement));
        }
        Assert.True(manager.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.Hiccup));
    }

    internal static Task<JsonElement> Invoke(CozmoBridge bridge, string command, string args, CancellationToken token = default)
    {
        using var json = JsonDocument.Parse(args);
        return bridge.ExecuteAsync(command, json.RootElement, token);
    }
}
