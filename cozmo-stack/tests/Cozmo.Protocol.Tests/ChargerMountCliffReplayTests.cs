using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class ChargerMountCliffReplayTests
{
    private static string? Bundle => Environment.GetEnvironmentVariable("COZMO_CHARGER_CLIFF_BUNDLE");
    private static string? SessionFive => Environment.GetEnvironmentVariable("COZMO_SESSION5_CHARGER_BUNDLE");
    private static string? SessionSix => Environment.GetEnvironmentVariable("COZMO_SESSION6_CHARGER_BUNDLE");

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task InitialRejectedConnectionRetriesWithoutRobotDisconnectedBroadcast(bool recoverAfterConnect)
    {
        using var rig=new M4ControlTests.Rig();
        using var bridge=new CozmoBridge(rig.Robot);
        using var cancellation=new CancellationTokenSource();
        var attempt=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts=0, disconnects=0;
        rig.Engine.RobotDisconnected+=_=>Interlocked.Increment(ref disconnects);
        await using var recovery=new Cozmo.Mcp.C2LinkRecovery(rig.Robot,bridge,M4ControlTests.Rig.RobotIp,
            _=>{},(kind,data)=>{if(kind=="reconnect-attempt")
            {
                Assert.Equal("ConnectionRejected",data.GetProperty("reason").GetString());
                Interlocked.Increment(ref attempts);
            } if(kind=="reconnected")restored.TrySetResult();},cancellation.Token,ct=>
            {
                rig.Robot.ConnectToRobot(M4ControlTests.Rig.RobotIp);
                attempt.TrySetResult();
                return new Cozmo.Conformance.HarnessStartup.Gate(Cozmo.Conformance.HarnessStartup.Outcome.Ready,0,null,1);
            },retryInterval:TimeSpan.FromMilliseconds(40), recoverAfterConnect:recoverAfterConnect);
        Assert.Equal(recoverAfterConnect,bridge.RequestSleepReconnect is not null);
        rig.Engine.ConnectToRobot(M4ControlTests.Rig.RobotIp);rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);rig.Tick();
        await attempt.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1,Volatile.Read(ref attempts));
        Assert.Equal(0,Volatile.Read(ref disconnects));
        Assert.Contains(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>
            e.GetProperty("type").GetString()=="link-lost"&&e.GetProperty("payload").GetProperty("reason").GetString()=="ConnectionRejected");
        await Task.Delay(100);
        Assert.Equal(1,Volatile.Read(ref attempts));
        rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnConnected,M4ControlTests.Rig.RobotEp);rig.Tick();
        rig.Data(new RobotAvailable{SerialNumberHead=1,HwVersion=5});
        rig.Data(new FirmwareVersion{RobotId=1,Signature=System.Text.Encoding.UTF8.GetBytes("""{"version":2381,"time":1546972025,"build":"DEVELOPMENT"}""")});rig.Tick();
        rig.Data(new ManufacturingID{SerialNumber=2,BodyHwVersion=7,BodyColor=2});rig.Tick();
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1,Volatile.Read(ref attempts));
        if(!recoverAfterConnect)
        {
            // Baseline's shared startup policy must stop once the initial handshake succeeds.
            rig.Port.TimedOut=true;
            rig.Port.Raise(ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);rig.Tick();
            await Task.Delay(150);
            Assert.Equal(1,Volatile.Read(ref attempts));
        }
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task InitialRejectedConnectionStopsAfterBoundedRetryBudget(bool recoverAfterConnect)
    {
        using var rig=new M4ControlTests.Rig();
        using var bridge=new CozmoBridge(rig.Robot);
        using var cancellation=new CancellationTokenSource();
        var exhausted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts=0;
        await using var recovery=new Cozmo.Mcp.C2LinkRecovery(rig.Robot,bridge,M4ControlTests.Rig.RobotIp,
            _=>{},(kind,data)=>
            {
                if(kind=="reconnect-attempt")Interlocked.Increment(ref attempts);
                if(kind=="link-still-lost"&&data.GetProperty("reason").GetString()!.Contains("budget exhausted"))exhausted.TrySetResult();
            },cancellation.Token,_=>new Cozmo.Conformance.HarnessStartup.Gate(Cozmo.Conformance.HarnessStartup.Outcome.TimedOut,0,null,1),
            retryInterval:TimeSpan.FromMilliseconds(30),recoverAfterConnect:recoverAfterConnect,initialRetryWindow:TimeSpan.FromMilliseconds(200));
        rig.Engine.ConnectToRobot(M4ControlTests.Rig.RobotIp);rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);rig.Tick();
        await exhausted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        int count=Volatile.Read(ref attempts);Assert.True(count>0);
        // A delayed/repeated rejected answer must not open a fresh retry window.
        rig.Engine.ConnectToRobot(M4ControlTests.Rig.RobotIp);rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);rig.Tick();
        await Task.Delay(150);
        Assert.Equal(count,Volatile.Read(ref attempts));
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task InitialRetryBudgetEndsWhileNativeAnswerIsOutstanding(bool recoverAfterConnect)
    {
        using var rig=new M4ControlTests.Rig();using var bridge=new CozmoBridge(rig.Robot);
        using var stop=new CancellationTokenSource();
        var attempted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exhausted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts=0;
        await using var recovery=new Cozmo.Mcp.C2LinkRecovery(rig.Robot,bridge,M4ControlTests.Rig.RobotIp,
            _=>{},(kind,data)=>
            {
                if(kind=="reconnect-attempt")Interlocked.Increment(ref attempts);
                if(kind=="link-still-lost"&&data.GetProperty("reason").GetString()!.Contains("final native answer pending"))exhausted.TrySetResult();
            },stop.Token,_=>
            {
                rig.Robot.ConnectToRobot(M4ControlTests.Rig.RobotIp);attempted.TrySetResult();
                return new Cozmo.Conformance.HarnessStartup.Gate(Cozmo.Conformance.HarnessStartup.Outcome.Ready,0,null,1);
            },retryInterval:TimeSpan.FromMilliseconds(30),recoverAfterConnect:recoverAfterConnect,initialRetryWindow:TimeSpan.FromMilliseconds(200));
        rig.Engine.ConnectToRobot(M4ControlTests.Rig.RobotIp);rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);rig.Tick();
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(3));rig.Tick();
        await exhausted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1,Volatile.Read(ref attempts));
        // Let the native final attempt fail after the host budget. It must not reopen the loop.
        rig.Port.Raise(ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);rig.Tick();
        await Task.Delay(150);Assert.Equal(1,Volatile.Read(ref attempts));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task WifiTimeoutReconnectsThroughReadinessAndPublishesOnlyAfterTheNewHandshake(int failedGates, bool sleep = false)
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions {
            ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
            C2 = CozmoC2Settings.McpDefaults });
        var rig = f.Rig;
        var original = rig.Engine.Robot;
        using var bridge = new CozmoBridge(rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, failed = 0;
        using var cancellation = new CancellationTokenSource();
        await using var recovery = new Cozmo.Mcp.C2LinkRecovery(rig.Robot, bridge, M4ControlTests.Rig.RobotIp,
            _ => { }, (kind, data) => {
                if (kind == "reconnect-attempt") Interlocked.Increment(ref attempts);
                if (kind == "reconnect-gate" && !data.GetProperty("ready").GetBoolean()) Interlocked.Increment(ref failed);
                if (kind == "reconnect-gate" && data.GetProperty("ready").GetBoolean()) attempt.TrySetResult();
                if (kind == "reconnected") restored.TrySetResult();
            }, cancellation.Token, ct => Volatile.Read(ref failed) < failedGates
                ? new Cozmo.Conformance.HarnessStartup.Gate(Cozmo.Conformance.HarnessStartup.Outcome.TimedOut, 1, null, 1)
                : Cozmo.Conformance.HarnessStartup.ConnectAfterReadiness(rig.Robot, () => rig.Robot.ConnectToRobot(M4ControlTests.Rig.RobotIp), () => ct.IsCancellationRequested),
            retryInterval: TimeSpan.FromMilliseconds(40), lostInterval: TimeSpan.FromMilliseconds(20));
        Assert.Equal("confirmed", Data(await client.Tool("lock-reactions", new { id = "operator", triggers = "all" })).GetProperty("status").GetString());
        if (sleep)
        {
            rig.Engine.SetRobotDisconnectReason(RobotDisconnectReason.SleepPlacedOnCharger);
            rig.Engine.StartIdleTimeout(-1, 0.1f);
            rig.Tick();
            rig.Tick(120);
            rig.Tick();
            await Task.Delay(100);
            Assert.Equal(0, Volatile.Read(ref attempts));
            Assert.Equal("submitted", Data(await client.Tool("connect", new { })).GetProperty("status").GetString());
            Assert.Equal("not-admitted", Data(await client.Tool("connect", new { })).GetProperty("status").GetString());
        }
        else
        {
        rig.Port.TimedOut = true;
        rig.Port.Raise(ReceiverMarker.OnDisconnected, M4ControlTests.Rig.RobotEp);
        rig.Tick();
        }
        await attempt.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(failedGates, Volatile.Read(ref failed));
        Assert.Equal(failedGates + 1, Volatile.Read(ref attempts));
        var before = bridge.ReadEvents().GetProperty("events").EnumerateArray().ToArray();
        var loss = Assert.Single(before, e => e.GetProperty("type").GetString() == "link-lost");
        Assert.Equal(sleep ? "SleepPlacedOnCharger" : "WifiTimeout", loss.GetProperty("payload").GetProperty("reason").GetString());
        Assert.DoesNotContain(before, e => e.GetProperty("type").GetString() == "reconnected");
        if (failedGates > 0) Assert.Contains(before, e => e.GetProperty("type").GetString() == "link-still-lost");
        rig.Port.TimedOut = false;
        rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnConnected, M4ControlTests.Rig.RobotEp);
        rig.Tick();
        rig.Data(new RobotAvailable { SerialNumberHead = 1, HwVersion = 5 });
        rig.Data(new FirmwareVersion { RobotId = 1, Signature = System.Text.Encoding.UTF8.GetBytes(
            """{"version":2381,"time":1546972025,"build":"DEVELOPMENT"}""") });
        rig.Tick();
        rig.Data(new ManufacturingID { SerialNumber = 2, BodyHwVersion = 7, BodyColor = 2 });
        rig.Tick();
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotSame(original, rig.Engine.Robot);
        var events = Data(await client.Tool("read_events", new { since = 0, types = new[] { "link-lost", "reconnected" } }))
            .GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(new[] { "link-lost", "reconnected" }, events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(new[] { "actions", "map origin", "face IDs" }, events[1].GetProperty("payload")
            .GetProperty("lostState").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(rig.Engine.Robot!.BehaviorManagerOwner!.GetReactionLocks(), l => l.Id == "operator");
        Assert.Equal("operator", Assert.Single(events[1].GetProperty("payload").GetProperty("restoredReactionLocks").EnumerateArray()).GetString());
        Assert.True(Data(await client.Tool("get_state", new { })).GetProperty("connection").GetProperty("connected").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepConnectionNeverRetriesWithoutAnotherExplicitRequest(bool enabled)
    {
        using var fixture = new Fixture(sourceNvEmpty: true);
        var rig = fixture.Rig;
        using var bridge = new CozmoBridge(rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        using var cancellation = new CancellationTokenSource();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var recovery = enabled ? new Cozmo.Mcp.C2LinkRecovery(rig.Robot, bridge, M4ControlTests.Rig.RobotIp,
            _ => { }, (kind, data) => {
                if (kind == "link-lost") lost.TrySetResult();
                if (kind == "reconnect-attempt") Interlocked.Increment(ref attempts);
                if (kind == "link-still-lost") failed.TrySetResult();
            }, cancellation.Token, _ => new Cozmo.Conformance.HarnessStartup.Gate(
                Cozmo.Conformance.HarnessStartup.Outcome.TimedOut, 1, null, 1),
            retryInterval: TimeSpan.FromMilliseconds(20)) : null;
        Assert.Equal("not-admitted", Data(await client.Tool("connect", new { })).GetProperty("status").GetString());
        rig.Engine.SetRobotDisconnectReason(RobotDisconnectReason.SleepPlacedOnCharger);
        rig.Engine.StartIdleTimeout(-1, 0.1f);
        rig.Tick();
        rig.Tick(120);
        rig.Tick();
        if (!enabled)
        {
            Assert.Equal("not-admitted", Data(await client.Tool("connect", new { })).GetProperty("status").GetString());
            Assert.DoesNotContain(bridge.ReadEvents().GetProperty("events").EnumerateArray(),
                e => e.GetProperty("type").GetString() == "link-lost");
            return;
        }
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref attempts));
        Assert.Equal("submitted", Data(await client.Tool("connect", new { })).GetProperty("status").GetString());
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(60);
        Assert.Equal(1, Volatile.Read(ref attempts));
        Assert.Equal("submitted", Data(await client.Tool("connect", new { })).GetProperty("status").GetString());
    }

    [Fact]
    public async Task WifiRetryCancellationStopsBeforeAnotherGate()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        using var cancel = new CancellationTokenSource();
        int attempts = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var recovery = new Cozmo.Mcp.C2LinkRecovery(f.Rig.Robot, bridge, M4ControlTests.Rig.RobotIp,
            _ => { }, (kind, data) => {
                if (kind == "reconnect-attempt") Interlocked.Increment(ref attempts);
                if (kind == "reconnect-gate") { cancel.Cancel(); failed.TrySetResult(); }
            }, cancel.Token, _ => new Cozmo.Conformance.HarnessStartup.Gate(
                Cozmo.Conformance.HarnessStartup.Outcome.TimedOut, 1, null, 1),
            retryInterval: TimeSpan.FromMilliseconds(10)))
        {
            f.Rig.Port.TimedOut = true;
            f.Rig.Port.Raise(ReceiverMarker.OnDisconnected, M4ControlTests.Rig.RobotEp);
            f.Rig.Tick();
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    [Theory]
    [InlineData(false, 677360, 677875, 14)]
    [InlineData(true, 668850, 669390, 13)]
    public async Task RecordedRobotStopCancelsTheLiveMountBeforeTheCliffReport(bool retry, double start, double end, ushort pathId)
    {
        if (Bundle is not { Length: > 0 } bundle) return;
        var feedback = RecordedRobotInput.ReadInbound(bundle, at => at >= start, end, [0xC0, 0xC6, 0xD4, 0xF0],
            discardRetries: true).ToArray();
        var stop = Assert.IsType<RobotStopped>(Assert.Single(feedback.Where(row => row.Message is RobotStopped)).Message);
        var interrupted = Assert.IsType<PathFollowingEvent>(Assert.Single(feedback.Where(row => row.Message is PathFollowingEvent)).Message);
        Assert.Equal(pathId, interrupted.EventId);
        Assert.Equal((byte)PathEventType.Interrupted, interrupted.EventType);
        var cliffs = feedback.Where(row => row.Message is CliffEvent).Select(row => (CliffEvent)row.Message).ToArray();
        Assert.Equal(new byte[] { 3, 0 }, cliffs.Select(cliff => cliff.DetectedFlags));
        Assert.True(cliffs[0].DidStopForCliff);
        Assert.True(feedback.First(row => row.Message is RobotStopped).At < feedback.First(row => row.Message is CliffEvent).At);
        Assert.Empty(RecordedRobotInput.ReadOutbound(bundle, at => at >= (retry ? 650247 : 676347), end, [0x60]));

        using var f = new Fixture(preloadAnimations: true, pumpAnimations: true, sourceNvEmpty: true, keepNeedsFull: true);
        Setup(f, retry);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        int mark = f.Rig.Mark();
        int request = await client.Send("tools/call", new { name = "mount-charger", arguments = new { chargerId = 4 } });
        var root = Assert.IsType<NativeDriveToMountChargerRunner>(f.Robot.ActionList.GetCurrentAction());
        if (retry) AdvancePastAlignment(f, root, bundle, 650247, 656000, 660000, 660500);
        WaitFor(f, mark, sent => sent.OfType<ExecutePath>().Any());
        if (retry)
        {
            var reverse = Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
            Assert.Equal(-30, Assert.Single(f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>()).Speed.SpeedMmps);
            DeliverPath(f, reverse.EventId, PathEventType.Started);
            f.X += 120;
            f.Motors();
            DeliverPath(f, reverse.EventId, PathEventType.Completed);
            WaitFor(f, mark, sent => sent.OfType<ExecutePath>().Count() == 2);
            Assert.Equal(100, f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>().Last().Speed.SpeedMmps);
        }
        var path = f.Rig.SentSince(mark).OfType<ExecutePath>().Last();
        DeliverPath(f, path.EventId, PathEventType.Started);
        Assert.True(f.Robot.BehaviorManagerOwner!.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
        Assert.True(f.Robot.BehaviorManagerOwner.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
        Assert.True(f.Rig.Robot.Motion.Path.IsActive);
        Assert.False(root.DestructionObserved);

        interrupted.EventId = path.EventId;
        f.Rig.Data(interrupted);
        f.Rig.Data(stop);
        f.Rig.Tick();
        Assert.True(root.DestructionObserved); // 0x0053546E cancels before C0.
        var result = Data(await client.Receive(request));
        Assert.Equal(EngineActionResult.Cancelled, result.GetProperty("engineResult").GetUInt32());
        Assert.DoesNotContain(result.GetProperty("during").GetProperty("events").EnumerateArray(),
            e => e.GetProperty("type").GetString() == "cliff-detected");

        foreach (var cliff in cliffs)
        {
            cliff.Timestamp = f.Robot.StoredState!.Timestamp;
            f.Rig.Data(cliff);
        }
        f.Rig.Tick();
        var events = Data(await client.Tool("read_events", new { since = 0, types = new[] { "cliff-detected" } }));
        var report = Assert.Single(events.GetProperty("events").EnumerateArray()).GetProperty("payload");
        Assert.Equal((byte)(CliffSensors.FrontLeft | CliffSensors.FrontRight), report.GetProperty("sensors").GetByte());
        Assert.True(report.GetProperty("stoppedForCliff").GetBoolean());
        Assert.Empty(f.Rig.SentSince(mark).OfType<EnableStopOnCliff>());
    }

    [Theory]
    [InlineData(4, 602292, 610500, 615450, 615620, 619040, 621950, UnexpectedMovementType.TurnedInOppositeDirection)]
    [InlineData(5, 922300, 922400, 927225, 927280, 931270, 933423, UnexpectedMovementType.TurnedButStopped)]
    [InlineData(6, 1407490, 1407505, 1412795, 1412820, 1416500, 1418800, UnexpectedMovementType.TurnedInOppositeDirection)]
    public async Task RecordedUnexpectedMovementPreemptsTheBackupPath(int session, double alignFrom, double alignTo,
        double resultFrom, double resultTo, double reverseFrom, double reverseTo, UnexpectedMovementType expected)
    {
        if ((session switch { 6 => SessionSix, 5 => SessionFive, _ => Bundle }) is not { Length: > 0 } bundle) return;
        var input = RecordedRobotInput.ReadInbound(bundle, at => at >= reverseFrom, reverseTo, [0xF0])
            .Select(row => (row.At, State: Assert.IsType<RobotState>(row.Message))).ToArray();
        using var f = new Fixture(preloadAnimations: true, pumpAnimations: true, sourceNvEmpty: true, keepNeedsFull: true);
        Setup(f, atPreDock: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        var reports = new List<UnexpectedMovementReport>();
        f.Rig.Robot.Sensors.UnexpectedMovementDetected += reports.Add;
        int mark = f.Rig.Mark();
        int request = await client.Send("tools/call", new { name = "mount-charger", arguments = new { chargerId = 4 } });
        var root = Assert.IsType<NativeDriveToMountChargerRunner>(f.Robot.ActionList.GetCurrentAction());
        AdvancePastAlignment(f, root, bundle, alignFrom, alignTo, resultFrom, resultTo);
        WaitFor(f, mark, sent => sent.OfType<ExecutePath>().Any());
        var path = Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        Assert.Equal(-30, Assert.Single(f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>()).Speed.SpeedMmps);
        DeliverPath(f, path.EventId, PathEventType.Started);
        Assert.False(f.Robot.BehaviorManagerOwner!.HasDisableLock(ReactionTrigger.UnexpectedMovement, "dockActions"));
        Assert.True(f.Robot.BehaviorManagerOwner.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
        uint captureStart = input[0].State.Timestamp;
        uint replayStart = f.Robot.StoredState!.Timestamp + 30;
        double time = input[0].At;
        foreach (var (at, state) in input)
        {
            Rebase(f, state, replayStart + state.Timestamp - captureStart);
            f.Rig.Data(state);
            f.Rig.Tick(at - time);
            time = at;
            if (root.DestructionObserved) break;
        }
        Assert.True(root.DestructionObserved);
        var result = Data(await client.Receive(request));
        Assert.Equal(EngineActionResult.Cancelled, result.GetProperty("engineResult").GetUInt32());
        var movement = Assert.Single(reports);
        Assert.Equal(expected, movement.Type);
        Assert.Equal(UnexpectedMovementSide.Back, movement.Side);
        Assert.Equal(ReactionTrigger.UnexpectedMovement, f.Robot.BehaviorManagerOwner.CurrentReactionTrigger);
        Assert.Contains(f.Rig.SentSince(mark), message => message is StopAllMotors);
    }

    [Theory]
    [InlineData(false, 633490, 634580, 633540, 633580, 9, 635415, 636425)]
    [InlineData(true, 554580, 558423, 556940, 556965, 8, 554345, 558195)]
    public async Task CompletedApproachRechecksTheNewChargerPoseAndRejectsItsYOffset(bool sessionFive,
        double poseFrom, double poseTo, double terminalFrom, double terminalTo, int pathId,
        uint initialPoseTimestamp, uint finalPoseTimestamp)
    {
        if ((sessionFive ? SessionFive : Bundle) is not { Length: > 0 } bundle) return;
        var poses = new Dictionary<uint, (Rotation3d Rotation, Vec3 Position)>();
        foreach (string line in File.ReadLines(Path.Combine(bundle, "events.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            double at = row.GetProperty("atMs").GetDouble();
            if (at > poseTo) break;
            if (at < poseFrom || row.GetProperty("kind").GetString() != "engine-to-game" ||
                row.GetProperty("tag").GetString() != "0x44") continue;
            var r = new CladReader(Convert.FromHexString(row.GetProperty("bodyHex").GetString()!));
            uint timestamp = r.U32();
            uint family = r.U32(), type = r.U32(), id = r.U32();
            if (family != 4 || type != (uint)ObjectType.Charger_Basic || id != (sessionFive ? 0u : 4u)) continue;
            for (int i = 0; i < 4; i++) r.F32();
            var position = new Vec3(r.F32(), r.F32(), r.F32());
            poses.Add(timestamp, (new Rotation3d(r.F32(), r.F32(), r.F32(), r.F32()), position));
        }
        var terminal = Assert.IsType<PathFollowingEvent>(Assert.Single(RecordedRobotInput.ReadInbound(bundle,
            at => at >= terminalFrom, terminalTo, [0xC6], discardRetries: true)).Message);
        Assert.Equal((pathId, (byte)PathEventType.Completed), ((int)terminal.EventId, terminal.EventType));
        using var f = new Fixture(preloadAnimations: true, sourceNvEmpty: true, keepNeedsFull: true);
        Setup(f, atPreDock: false);
        var origin = f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId);
        var charger = f.M.World.GetLocatedObjectByIdHelper(4)!;
        // Capture MAIN at DriveToObject.CheckIfDone. The preceding firmware
        // path completed, then the final comparison uses the refreshed pose.
        var original = poses[initialPoseTimestamp];
        using var earlier = new Pose3d(original.Rotation, original.Position, parent: origin);
        using var goal = ChargerGeometry.PreDockPose(earlier);
        if (!sessionFive) Assert.InRange(goal.Translation.Y, -24.20, -24.18);
        var newest = poses[finalPoseTimestamp];
        charger.Pose = new Pose3d(newest.Rotation, newest.Position, parent: origin);
        // Session 5 events.jsonl line 28468 contains the MAIN read before the action ends.
        float yaw = sessionFive ? 3.019374132156372f : 2.8665168f;
        var translation = sessionFive ? new Vec3(197.58929443359375, 29.135700225830078, 1.370034098625183)
            : new Vec3(24.9391556f, -24.0526562f, -.24527323f);
        using var main = new Pose3d(Rotation3d.FromAngleAxis(yaw, new Vec3(0, 0, 1)), translation, parent: origin);
        f.Robot.SetPose(main);

        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        int request = await client.Send("tools/call", new { name = "mount-charger", arguments = new { chargerId = 4 } });
        var root = Assert.IsType<NativeDriveToMountChargerRunner>(f.Robot.ActionList.GetCurrentAction());
        root.Drive.Initialized = true; // archived post-path boundary, no supplied pose verdict
        for (int i = 0; i < 5 && !root.DestructionObserved; i++) f.Rig.Tick();
        Assert.True(root.DestructionObserved);
        var result = Data(await client.Receive(request));
        Assert.Equal((uint)ActionResult.DidNotReachPreActionPose, result.GetProperty("engineResult").GetUInt32());
        var why = result.GetProperty("why");
        var check = why.GetProperty("snapshot").GetProperty("poseCheck");
        if (sessionFive)
            Assert.Equal(2.22314453125, check.GetProperty("offsetXmm").GetDouble(), 5);
        Assert.Equal(sessionFive ? 40.81589126586914 : 30.09600257873535, check.GetProperty("offsetYmm").GetDouble(), 5);
        Assert.Equal(sessionFive ? 21.42310333251953 : 21.4231014251709, check.GetProperty("thresholdYmm").GetDouble(), 5);
        Assert.False(check.GetProperty("yawTested").GetBoolean());
        Assert.Contains(sessionFive ? "19.39 mm outside" : "8.67 mm outside", why.GetProperty("hint").GetString());
        Assert.Equal(-1, f.Rig.Robot.Cubes.ChargerObjectId); // align child never entered
    }

    [Fact]
    public async Task RecordedTooHighFirmwareResultEndsAlignmentWithoutAReverseOrRetry()
    {
        if (SessionFive is not { Length: > 0 } bundle) return;
        using var f = new Fixture(preloadAnimations: true, pumpAnimations: true, sourceNvEmpty: true, keepNeedsFull: true);
        Setup(f, atPreDock: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        int mark = f.Rig.Mark();
        int request = await client.Send("tools/call", new { name = "mount-charger", arguments = new { chargerId = 4 } });
        var root = Assert.IsType<NativeDriveToMountChargerRunner>(f.Robot.ActionList.GetCurrentAction());
        var firmwareResult = AdvancePastAlignment(f, root, bundle, 570870, 570950, 573240, 573275, success: false);
        Assert.Equal(6, firmwareResult.Field2); // DOCK_FAILURE_TOO_HIGH, DockingResultFromString 0x007C0D34..0x007C0D4A.
        Assert.Equal(0, firmwareResult.Field3);
        for (int i = 0; i < 5 && !root.DestructionObserved; i++) f.Motors();
        Assert.True(root.DestructionObserved);
        var result = Data(await client.Receive(request));
        // 0x00553514..0x005535A0 fails alignment on the clear success byte.
        // Mount CheckIfDone returns that child error before configuring the backup.
        Assert.Equal(0x04000003u, result.GetProperty("engineResult").GetUInt32());
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiveWatchdogReportsWifiTimeoutBeforeTheChargerSleepDeadlines(bool sessionSeven)
    {
        string? bundle = sessionSeven ? Environment.GetEnvironmentVariable("COZMO_SESSION7_CLIFF_BUNDLE") : Bundle;
        if (string.IsNullOrEmpty(bundle)) return;
        double noticeAt = 0;
        double timeoutAt = 0;
        foreach (string line in File.ReadLines(Path.Combine(bundle, "events.jsonl")))
        {
            if (line.Contains("disconnect_reason WifiTimeout", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(line);
                timeoutAt = doc.RootElement.GetProperty("atMs").GetDouble();
            }
            else if (line.Contains("\"tag\":\"0x2D\"", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(line);
                noticeAt = doc.RootElement.GetProperty("atMs").GetDouble();
            }
        }
        Assert.True(timeoutAt > 0);
        byte[]? last = null;
        double lastAt = 0;
        foreach (string line in File.ReadLines(Path.Combine(bundle, "frames.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (row.GetProperty("outbound").GetBoolean()) continue;
            lastAt = row.GetProperty("atMs").GetDouble();
            last = Convert.FromBase64String(row.GetProperty("rawBase64").GetString()!);
        }
        Assert.NotNull(last);
        Assert.InRange(timeoutAt - lastAt, 5000, 5060);
        if (sessionSeven)
        {
            // Native charger deadline is 300/330 s (shipped reactToOnCharger.json); the capture
            // ended at the receive watchdog (0x00836080..98), not either sleep deadline.
            Assert.InRange(noticeAt, 272098, 272099);
            Assert.InRange(lastAt - noticeAt, 5900, 6000);
            var sent = new List<(double At, SubMessage Message)>();
            foreach (string line in File.ReadLines(Path.Combine(bundle, "frames.jsonl")))
            {
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                double at = row.GetProperty("atMs").GetDouble();
                if (at < noticeAt || !row.GetProperty("outbound").GetBoolean()) continue;
                var frame = FrameCodec.Decode(row.GetProperty("rawBase64").GetBytesFromBase64());
                sent.AddRange(frame.Messages.Select(message => (at, message)));
            }
            // No robot radio/power-down command or deliberate disconnect was sent.
            Assert.DoesNotContain(sent, item => item.Message.Type == ReliableMessageType.DisconnectRequest);
            Assert.DoesNotContain(sent, item => (item.Message.Type is ReliableMessageType.SingleReliableMessage or ReliableMessageType.SingleUnreliableMessage)
                && item.Message.Payload.Length > 0 && item.Message.Payload[0] is 0x52 or 0x53 or 0xA9);
            // Native Update emits idle pings when no reliable messages are pending (0x00836564..90);
            // thereafter resends continue while awaiting acks (0x00836592..A4).
            Assert.Contains(sent, item => item.At > lastAt && item.Message.Type == ReliableMessageType.Ping);
            Assert.Contains(sent, item => item.At > lastAt + 4900 && item.Message.Type == ReliableMessageType.SingleReliableMessage
                && item.Message.Payload[0] == 0x8F);
            Assert.Contains(sent, item => item.At > lastAt + 4900 && item.Message.Type == ReliableMessageType.SingleReliableMessage
                && item.Message.Payload[0] == 0x97);
        }

        // The offline transport advances the real receive watchdog. Relay its
        // timeout into the engine fixture at the same RCM transport boundary.
        var clock = new ManualClock { NowMs = lastAt };
        using var transport = ReliableTransport.CreateOffline(clock: clock);
        transport.OfflineConnect();
        transport.OfflineAcceptConnection();
        transport.ProcessIncoming(last);
        clock.NowMs = lastAt + 5000;
        Assert.True(transport.OfflineTick());
        clock.NowMs = timeoutAt;
        Assert.False(transport.OfflineTick());

        var contacts = RecordedRobotInput.ReadInbound(bundle, at => at >= (sessionSeven ? 272077 : 683840), sessionSeven ? 272150 : 683980, [0xF0])
            .Select(row => (row.At, State: (RobotState)row.Message))
            .First(row => row.State.Has(RobotStatusFlag.IsOnCharger));
        using var f = new Fixture(preloadAnimations: true, pumpAnimations: true, sourceNvEmpty: true, keepNeedsFull: true);
        Setup(f, atPreDock: false);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        int head = await client.Send("tools/call", new { name = "head", arguments = new { radians = .25 } });
        for (int i = 0; i < 8; i++) f.Motors();
        Assert.Equal(0u, Data(await client.Receive(head)).GetProperty("engineResult").GetUInt32());
        // The native placed-on-charger strategy sets its first-check deadline
        // to now + 20 s (0x006143F8..0x006144D0). The capture was past it.
        f.Rig.Tick(21000);
        var owner = f.Robot;
        Rebase(f, contacts.State, owner.StoredState!.Timestamp + 30);
        int mark = f.Rig.Mark();
        f.Rig.Data(contacts.State);
        f.Rig.Tick();
        Assert.True(f.Rig.Robot.Sensors.OnChargerContacts);
        Assert.Equal(RobotDisconnectReason.SleepPlacedOnCharger, f.Rig.Engine.DisconnectReason);
        float armedAt = f.Rig.Engine.Timer.SecondsF;
        Assert.Equal(300, owner.Idle.FaceOffDeadline - armedAt, 2);
        Assert.Equal(330, owner.Idle.DisconnectDeadline - armedAt, 2);
        f.Rig.Tick(lastAt - contacts.At);
        Assert.Equal(2, f.Rig.Engine.ConnectionState);
        Assert.True(f.Rig.Engine.Timer.SecondsF < owner.Idle.FaceOffDeadline);
        Assert.DoesNotContain(f.Rig.SentSince(mark), message => message is EnterSleepMode or PowerState or ShutdownRobot);

        f.Rig.Port.TimedOut = !transport.OfflineTick();
        f.Rig.Port.Raise(ReceiverMarker.OnDisconnected, M4ControlTests.Rig.RobotEp);
        f.Rig.Tick(timeoutAt - lastAt);
        var events = Data(await client.Tool("read_events", new { since = 0,
            types = new[] { "going-to-sleep", "robot-disconnected" } })).GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(new[] { "going-to-sleep", "robot-disconnected" }, events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal("WifiTimeout", events[1].GetProperty("payload").GetProperty("reason").GetString());
        Assert.Equal(1, events[1].GetProperty("payload").GetProperty("reasonCode").GetByte());
    }

    [Fact]
    public async Task C2DockWaitsForSessionEightLateContactBeforeRetry()
    {
        using var f=new Fixture(sourceNvEmpty:true);
        var owner=f.Robot;
        RobotState? captured=null;
        if(Environment.GetEnvironmentVariable("COZMO_SESSION8_CHARGER_BUNDLE") is {Length:>0} bundle)
        {
            // Decode before arming the bounded host wait; capture parsing itself
            // does not represent elapsed time in the robot's feedback window.
            captured=RecordedRobotInput.ReadInbound(bundle,at=>at>=1003369,1003500,[0xF0])
                .Select(row=>(RobotState)row.Message).First(state=>state.Has(RobotStatusFlag.IsOnCharger));
        }
        var pending=f.Rig.Robot.Motion.C2WaitForChargerContact(owner,()=>ReferenceEquals(owner,f.Rig.Engine.Robot),CancellationToken.None);
        Assert.False(pending.IsCompleted);
        if(captured is not null)
        {
            Rebase(f,captured,owner.StoredState!.Timestamp+30);
            f.Rig.Data(captured);
            f.Rig.Tick();
        }
        else f.Motors(RobotStatusFlag.IsOnCharger);
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C2ViewingUsesLivePoseRatherThanMemory(bool stale)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions { ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
                BlockPoolPath="",C2=new CozmoC2Settings { ChargerMemory=true,ChargerDock=true,MarkerGray=true } });
        Setup(f,true);
        f.Motors();
        var owner=f.Robot;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        uint stamp=owner.StoredState!.Timestamp;
        using var remembered=new Pose3d(Rotation3d.Identity,new Vec3(180,0,0),parent:origin);
        using var live=new Pose3d(Rotation3d.Identity,new Vec3(250,0,0),parent:origin);
        for(int i=0;i<3;i++)
        {
            charger.LastObservedTimestamp=stamp-(uint)(3-i);
            owner.Engine.C2ChargerMemory.Observe(owner,charger,4,remembered);
        }
        charger.Pose=live;
        // A sighting a little past the 2 s live window is still used while he has not moved (C2CopyBestDockPose,
        // docs/docking-design.md rule 4); only one past the recent window leaves the dock nothing to go on.
        charger.LastObservedTimestamp=stale ? unchecked(stamp-CozmoMotion.C2DockRecentMountMs-1) : stamp;
        using var goal=CozmoMotion.C2CopyViewingGoal(owner,f.M,4,out var age);
        if(stale)
        {
            Assert.Null(goal);
            Assert.Null(age);
            var refused=await f.Rig.Robot.Motion.QueueAiMountChargerAsync(4).WaitAsync(System.TimeSpan.FromSeconds(20)); // he looks again for 5 s before giving up;
            Assert.False(refused.Admitted);
            Assert.Contains("fresh current-origin",refused.Detail);
            Assert.Contains(f.Rig.Log,x=>x.Contains("dock summary id=4")&&x.Contains("viewingSource=none")&&x.Contains("camera="));
            return;
        }
        using var expected=ChargerGeometry.PreDockPose(live);
        Assert.NotNull(goal);
        Assert.Equal(expected.Translation.X,goal!.Translation.X,3);
        Assert.Equal((uint?)0,age);
        Assert.Null(CozmoMotion.C2CopyLiveDockPose(owner,charger,stamp));
        using var fresh=CozmoMotion.C2CopyLiveDockPose(owner,charger,stamp-1);
        Assert.NotNull(fresh);
        Assert.Equal(250,fresh!.Translation.X,3);
        using var cancel=new CancellationTokenSource();
        var pending=f.Rig.Robot.Motion.QueueAiMountChargerAsync(4,cancel.Token);
        cancel.Cancel();
        f.Rig.Tick();
        owner.ActionList.Clear();
        await pending.WaitAsync(System.TimeSpan.FromSeconds(3));
        Assert.Contains(f.Rig.Log,x=>x.Contains("dock summary id=4")&&x.Contains("camera=")&&x.Contains("live-native"));
    }

    [Theory]
    [InlineData(199.0008,8.8197,3.0855255,47.29994,53.40913,2.9192874)]
    [InlineData(206.1667,-8.38569,2.7394726,56.30598,90.50344,2.4805861)]
    public void SessionDecemberFourPreActionPoseUsesFifteenDegreesOnlyForC2(double x,double y,double yaw,double cx,double cy,double cyaw)
    {
        using var f=new Fixture();
        Setup(f,true);
        f.X=(float)x;f.Y=(float)y;f.Yaw=(float)yaw;f.Motors();
        var owner=f.Robot;var charger=f.M.World.GetLocatedObjectById(4)!;
        using var pose=new Pose3d(Rotation3d.FromAngleAxis((float)cyaw,new Vec3(0,0,1)),new Vec3(cx,cy,0),parent:owner.GetNativeOrigin(owner.CurrentOriginId));
        charger.Pose=pose;
        var native=new DriveToObjectAction(f.M,4,PreActionType.Docking){NativeOwner=owner};
        bool inPosition=false;
        Assert.Equal(ActionResult.Success,native.GetPossiblePoses(charger,out _,ref inPosition));
        Assert.False(inPosition);
        native.PreActionAngleTolerance=CozmoMotion.C2DockDriveAngleToleranceRad;
        Assert.Equal(ActionResult.Success,native.GetPossiblePoses(charger,out _,ref inPosition));
        Assert.True(inPosition,native.LastPreActionCheckForDiagnostics);
        f.Yaw=(float)(cyaw+20*Math.PI/180);f.Motors();
        Assert.Equal(ActionResult.Success,native.GetPossiblePoses(charger,out _,ref inPosition));
        Assert.False(inPosition);
        Assert.True(CozmoMotion.C2DockRetryResult((uint)ActionResult.DidNotReachPreActionPose));
        Assert.False(CozmoMotion.C2DockRetryResult((uint)ActionResult.BadPose));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DecemberSixCloseViewingPoseKeepsNativeSkipButC2RequiresPredock(bool c2)
    {
        using var f=new Fixture();
        Setup(f,true);
        f.X=-2.3754134f;f.Y=20.5053f;f.Yaw=.01767349f;f.Motors();
        var owner=f.Robot;var charger=f.M.World.GetLocatedObjectById(4)!;
        using var pose=new Pose3d(Rotation3d.FromAngleAxis(-.014637398f,new Vec3(0,0,1)),new Vec3(79.23058,8.38585,0),parent:owner.GetNativeOrigin(owner.CurrentOriginId));
        charger.Pose=pose;charger.LastObservedTimestamp=owner.StoredState!.Timestamp;
        var runner=new NativeDriveToObjectRunner(f.M,owner,4,PreActionType.Docking);
        runner.Action.PreActionAngleTolerance=CozmoMotion.C2DockDriveAngleToleranceRad;
        runner.C2FreshGeometryAtEnd=c2;
        if(c2)runner.C2ChargerGeometry=charger;
        try
        {
            Assert.Equal(c2?0x04000001u:0u,runner.CheckIfDone());
            runner.BeforeInitialUpdateForTest=children=>
                Assert.Equal(c2,children.Any(child=>child is DriveToPoseAction));
            runner.Init();
        }
        finally {runner.WatcherEnding();}
    }
    [Fact]
    public void C2ViewingRecoveryOnlyAcceptsVisualFailureOrExplicitStaleView()
    {
        Assert.True(CozmoMotion.C2DockViewRetry(new(true,(uint)ActionResult.VisualObservationFailed,"visual")));
        Assert.True(CozmoMotion.C2DockViewRetry(new(false,null,"no fresh current-origin charger sighting for mount")));
        Assert.False(CozmoMotion.C2DockViewRetry(new(false,null,"cliff detected; docking refused")));
        Assert.False(CozmoMotion.C2DockViewRetry(new(true,(uint)ActionResult.BadPose,"bad pose")));
    }
    [Fact]
    public async Task C2TwentyDegreeArrivalRetriesDriveTo()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions
        {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new CozmoC2Settings {ChargerMemory=true,ChargerDock=true}});
        Setup(f,true);f.Yaw=(float)(20*Math.PI/180);f.Motors();
        var owner=f.Robot;var charger=f.M.World.GetLocatedObjectById(4)!;
        charger.LastObservedTimestamp=owner.StoredState!.Timestamp;
        owner.Engine.C2ChargerMemory.Observe(owner,charger,4,charger.NativePose);
        using var cancel=new CancellationTokenSource();
        var pending=f.Rig.Robot.Motion.QueueAiMountChargerAsync(4,cancel.Token);
        var first=Assert.IsType<NativeDriveToMountChargerRunner>(owner.ActionList.GetCurrentAction());
        first.Drive.Initialized=true;
        try
        {
            for(int i=0;i<100&&!f.Rig.Log.Any(l=>l.Contains("retry drive-to 1/3"));i++)
            {f.Motors();await Task.Delay(1);}
            Assert.Contains(f.Rig.Log,l=>l.Contains("stage=drive-to, result=04000001"));
            Assert.Contains(f.Rig.Log,l=>l.Contains("retry drive-to 1/3"));
            Assert.False(pending.IsCompleted);
        }
        finally {cancel.Cancel();f.Rig.Tick();owner.ActionList.Clear();}
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task C2DockStartsFromFreshSightingsAndKeepsOnlyRampReactionLocked(int sightings)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions { ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
                BlockPoolPath="",C2=new CozmoC2Settings { ChargerMemory=true,ChargerDock=true } });
        Setup(f,true);
        f.Motors();
        var owner=f.Robot;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        uint stamp=owner.StoredState!.Timestamp;
        using(var at=new Pose3d(Rotation3d.Identity,new Vec3(16,0,0),parent:origin))
        {
            for(int i=0;i<sightings;i++)
            {
                charger.LastObservedTimestamp=stamp-(uint)(sightings-1-i);
                owner.Engine.C2ChargerMemory.Observe(owner,charger,4,at);
            }
        }
        var manager=owner.BehaviorManagerOwner!;
        using var cancel=new CancellationTokenSource();
        var resultTask=f.Rig.Robot.Motion.QueueAiMountChargerAsync(4,cancel.Token);
        try
        {
            Assert.False(manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
            var drive=Assert.IsType<NativeDriveToMountChargerRunner>(owner.ActionList.GetCurrentAction());
            Assert.NotNull(drive.C2Geometry);
            Assert.NotSame(charger,drive.C2Geometry);
            Assert.Equal(0,drive.C2Geometry!.NativePose.Translation.Z);
            Assert.Single(drive.Children);
            Assert.Same(drive.Drive,drive.Children[0]);
            Assert.Equal(CozmoMotion.C2DockDriveAngleToleranceRad,drive.Drive.Action.PreActionAngleTolerance);
        }
        finally
        {
            cancel.Cancel();
            f.Rig.Tick();
            owner.ActionList.Clear();
        }
        await resultTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C2CloseInMountPreservesNativeAlignmentAndRefusesMappedCliff(bool cliff)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions { ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
                BlockPoolPath="",C2=new CozmoC2Settings { ChargerMemory=true,ChargerDock=true } });
        Setup(f,true);
        var owner=f.Robot;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        uint stamp=owner.StoredState!.Timestamp;
        using var at=new Pose3d(Rotation3d.Identity,new Vec3(16,0,0),parent:origin);
        for(int i=0;i<3;i++)
        {
            charger.LastObservedTimestamp=stamp-(uint)(2-i);
            owner.Engine.C2ChargerMemory.Observe(owner,charger,4,at);
        }
        Assert.NotNull(f.M.World.Maps.Current);
        if(cliff)f.M.World.Maps.Current!.InsertObject([new(55,-20),new(80,-20),new(80,20),new(55,20)],
            new CliffMapData(new Vec2(1,0),stamp));
        Assert.Equal(!cliff,CozmoMotion.C2CanUseCloseInMount(owner,f.M,4));
        if(cliff)return;
        using var cancel=new CancellationTokenSource();
        var pending=f.Rig.Robot.Motion.QueueAiMountChargerAsync(4,cancel.Token);
        try
        {
            var mount=Assert.IsType<NativeDriveToMountChargerRunner>(owner.ActionList.GetCurrentAction());
            Assert.False(mount.C2CloseIn);
            Assert.Single(mount.Children);
            Assert.Same(mount.Drive,mount.Children[0]);
            Assert.True(owner.BehaviorManagerOwner!.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
        }
        finally { cancel.Cancel(); f.Rig.Tick(); owner.ActionList.Clear(); }
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(-1.23f)]
    [InlineData(-1.26f)]
    [InlineData(-1.41f)]
    public void C2DockUsesLiveSessionNineHeadingAndChecksBeforeReverse(float yaw)
    {
        using var f=new Fixture();
        Setup(f,true);
        var owner=f.Robot;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        // Session 9 observed 97 mm memory vs 159 mm live, with these native
        // yaw estimates. Normalize the observations into this fixture's root.
        using var memoryPose=new Pose3d(Rotation3d.FromAngleAxis(yaw,new Vec3(0,0,1)),
            new Vec3(97*Math.Cos(yaw),97*Math.Sin(yaw),0),parent:origin);
        var snapshot=new ObservableObject(4,ObjectType.Charger_Basic,ChargerGeometry.Markers)
        { OriginId=owner.CurrentOriginId,PoseState=PoseState.Known,Pose=memoryPose };
        var mount=new MountChargerAction(f.M,4) { C2Geometry=snapshot };
        try
        {
            f.X=f.Y=0; f.Yaw=yaw; f.Motors();
            void ObserveAt(double distance)
            {
                using var pose=new Pose3d(Rotation3d.FromAngleAxis(yaw,new Vec3(0,0,1)),
                    new Vec3(distance*Math.Cos(yaw),distance*Math.Sin(yaw),0),parent:origin);
                charger.Pose=pose;
                charger.LastObservedTimestamp=owner.StoredState!.Timestamp;
            }
            ObserveAt(159);
            // The historical estimate cannot authorize turning early; the
            // native baseline still configures its original turn/reverse.
            Assert.Equal((uint)ActionResult.BadPose,mount.ConfigureTurnAndMount(owner).Result);
            var baseline=new MountChargerAction(f.M,4);
            Assert.Equal(0u,baseline.ConfigureTurnAndMount(owner).Result);
            Assert.Equal(0u,baseline.C2CheckBeforeBackup(owner));
            // After the native visual servo, the actual dock point is within
            // the native reverse span. Refresh the live pose at this point.
            ObserveAt(80);
            var configured=mount.ConfigureTurnAndMount(owner);
            Assert.Equal(0u,configured.Result);
            float expected=Radians.Rescale(yaw+MathF.PI);
            Assert.InRange(Math.Abs(Radians.Rescale(configured.TurnAngle-expected)),0,0.0001f);
            f.Yaw=Radians.Rescale(expected+.10f);f.Motors();
            Assert.Equal((uint)ActionResult.BadPose,mount.C2CheckBeforeBackup(owner));
            f.Yaw=expected;f.Motors();
            Assert.Equal(0u,mount.C2CheckBeforeBackup(owner));
        }
        finally { snapshot.DisposeC2ChargerGeometry(); }
    }

    [Fact]
    public void C2SessionElevenFreshSightingSequenceUsesMarkerCrossCheck()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_SESSION11_CHARGER_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        using var f=new Fixture(sourceNvEmpty:true,
            engineOptions:new CozmoEngineOptions {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
                BlockPoolPath="",C2=new CozmoC2Settings {ChargerMemory=true,ChargerDock=true}});
        Setup(f,true);
        var owner=f.Robot;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        // Captured cursor 153..160 (robot timestamp 181725..182600); use the actual
        // quaternion, translation, robot state, and decoded marker quadrilateral.
        var poses=new Dictionary<uint,JsonElement>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var row=JsonDocument.Parse(line);
            if(!row.RootElement.TryGetProperty("id",out var id)||id.ValueKind!=JsonValueKind.Number||id.GetInt32()!=19||
                !row.RootElement.TryGetProperty("result",out var result))continue;
            foreach(var e in result.GetProperty("structuredContent").GetProperty("during").GetProperty("events").EnumerateArray())
                if(e.GetProperty("type").GetString()=="charger-seen" && e.GetProperty("cursor").GetInt64() is >=153 and <=160)
                    poses[e.GetProperty("robotTimestamp").GetUInt32()]=e.GetProperty("payload").GetProperty("pose").Clone();
        }
        Assert.Equal(8,poses.Count);
        var receiver=new CozmoCamera();
        var markers=new Dictionary<uint,ObservedMarker>();
        var detector=new MarkerDetector();
        receiver.FrameReceived+=frame=>
        {
            if(!poses.ContainsKey(frame.Timestamp)||!frame.TryDecodeGray(out var image,out _))return;
            var detected=detector.Detect(VisionSystem.SelectMarkerImage(image!),frame.Timestamp);
            var marker=detected.FirstOrDefault(m=>m.Code==ChargerGeometry.Markers[0].Code);
            if(marker is not null)markers[frame.Timestamp]=marker;
        };
        var states=new List<RobotState>();
        foreach(var (_,message) in RecordedRobotInput.ReadInbound(bundle,at=>at>=180000,196000,[0xF0,0xF2],discardRetries:true))
        {
            if(message is RobotState state)states.Add(state);
            else receiver.Handle(message);
        }
        Assert.True(markers.Count>=3,$"Captured charger marker squares available: {markers.Count}");
        var last=poses.Keys.Max();
        var lastState=states.MinBy(state=>Math.Abs((long)state.Timestamp-last))!;
        f.X=lastState.Pose.X;f.Y=lastState.Pose.Y;f.Yaw=lastState.Pose.Angle;f.Head=lastState.HeadAngle;f.Motors();
        uint now=owner.StoredState!.Timestamp;
        // Use a nominal/full-width calibration for the relative pixel symmetry.
        var cal=CameraCalibration.Nominal();
        foreach(var (stamp,pose) in poses.OrderBy(p=>p.Key))
        {
            double N(string field)=>pose.GetProperty(field).GetDouble();
            using var seen=new Pose3d(new Rotation3d(N("q0"),N("q1"),N("q2"),N("q3")),new Vec3(N("x"),N("y"),N("z")),parent:origin);
            charger.Pose=seen;charger.LastObservedTimestamp=now-(last-stamp);
            var at=states.MinBy(state=>Math.Abs((long)state.Timestamp-stamp))!;
            using var robotAt=new Pose3d(Rotation3d.FromAngleAxis(at.Pose.Angle,new Vec3(0,0,1)),new Vec3(at.Pose.X,at.Pose.Y,0),parent:origin);
            owner.Engine.C2ChargerMemory.Observe(owner,charger,4,robotAt,
                markers.TryGetValue(stamp,out var marker)?C2ChargerMemory.MarkerLooksSquare(marker,cal):null);
        }
        Assert.Null(CozmoMotion.C2DockReadiness(owner,f.M,4));
    }

    [Fact]
    public async Task C2DockArchivedChargerDoesNotSuppressCliffOrNativeMap()
    {
        using var f=new Fixture(sourceNvEmpty:true,preloadAnimations:true,pumpAnimations:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=new CozmoC2Settings {ChargerMemory=true,ChargerDock=true,ObstacleMemory=true,MapReanchor=true}});
        Setup(f,true);
        var owner=f.Robot;var map=f.M.World.Maps.Current!;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        uint stamp=owner.StoredState!.Timestamp;
        charger.LastObservedTimestamp=stamp;
        owner.Engine.C2ChargerMemory.Observe(owner,charger,4,owner.GetCheckedMainPose());
        Vec2[] ghost=[new(200,-40),new(230,-40),new(230,40),new(200,40)];
        owner.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,ghost,new SourceMapData(MemoryMapContentType.ObstacleCharger,stamp-10,stamp-10));
        Vec2[] cliff=[new(400,-40),new(410,-40),new(410,40),new(400,40)];
        owner.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,cliff,new CliffMapData(new Vec2(1,0),stamp));
        Assert.Contains(owner.Engine.RoomMap.Hazards(owner,true),h=>h.Type==MemoryMapContentType.ObstacleCharger);
        var obb=Path.GetFullPath(Path.Combine(PickupPyramidNativeExecutionTests.Resources(),"..",".."));
        var env=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        Assert.True(env.ImportBlockWorldObstaclesWithCarrying(f.M.World,()=>LatticeCarryingState.FromRaw(null),false));
        Assert.Contains(env.Bucket(8), item=>item.Poly.Contains(219.309296f,4.327695f)); // Session 11 start, 192550 log 7442.
        owner.C2DockInFlight=true;
        Assert.DoesNotContain(owner.Engine.RoomMap.Hazards(owner,true),h=>h.Type==MemoryMapContentType.ObstacleCharger);
        Assert.True(env.ImportBlockWorldObstaclesWithCarrying(f.M.World,()=>LatticeCarryingState.FromRaw(null),false));
        Assert.DoesNotContain(env.Bucket(8), item=>item.Poly.Contains(219.309296f,4.327695f));
        Assert.DoesNotContain(env.Bucket(8), item=>item.Poly.Contains(210.292694f,35.190109f)); // Session 11 viewing goal.
        Assert.Contains(owner.Engine.RoomMap.Hazards(owner,true),h=>h.Type==MemoryMapContentType.Cliff);
        Assert.True(env.IsInCollision(405,0,0));
        Assert.Contains(owner.Engine.RoomMap.Hazards(owner),h=>h.Type==MemoryMapContentType.ObstacleCharger);
        // Session-11 initial and requested pose from the actual planner log.
        // The archived outline above is a modeled hazard: the capture does not
        // record its vertices. Drive the normal native path and model exact
        // firmware arrival at the sent FORWARD endpoint (not prescribed goal).
        f.X=219.309296f;f.Y=4.327695f;f.Yaw=3.08955f;f.Motors();
        // This fixture models path feedback, not firmware animation transport.
        // Use the same explicit no-animation group input as AiGotoPoseControlTests.
        var noAnimation=(AnimationTrigger)0x23F;
        f.Rig.Robot.Animations.DrivingAnimations.Push(new(noAnimation,noAnimation,noAnimation),"Session11ViewingPathFixture");
        int mark=f.Rig.Mark();
        using var cancel=new CancellationTokenSource();
        var drive=f.Rig.Robot.Motion.QueueAiGotoPoseAsync(210.292694f,35.190109f,-3.063762f,cancel.Token);
        try
        {
            WaitFor(f,mark,sent=>sent.OfType<ExecutePath>().Any());
            var sent=f.Rig.SentSince(mark);
            var path=Assert.Single(sent.OfType<ExecutePath>());
            float x=f.X,y=f.Y,yaw=f.Yaw;
            foreach(var msg in sent)
            {
                if(msg is AppendPathSegmentLine line)
                { x=line.XEndMm;y=line.YEndMm;yaw=MathF.Atan2(line.YEndMm-line.YStartMm,line.XEndMm-line.XStartMm)+(line.Speed.SpeedMmps<0?MathF.PI:0); }
                if(msg is AppendPathSegmentPointTurn turn)
                { x=turn.XMm;y=turn.YMm;yaw=turn.TargetAngleRad; }
                if(msg is AppendPathSegmentArc arc)
                { float end=arc.StartRad+arc.SweepRad;x=arc.XCenterMm+arc.RadiusMm*MathF.Cos(end);y=arc.YCenterMm+arc.RadiusMm*MathF.Sin(end);yaw=end+(arc.SweepRad>0?MathF.PI/2:-MathF.PI/2)+(arc.Speed.SpeedMmps<0?MathF.PI:0); }
            }
            DeliverPath(f,path.EventId,PathEventType.Started);
            f.X=x+20*MathF.Cos(yaw);f.Y=y+20*MathF.Sin(yaw);f.Yaw=yaw;f.Motors();
            DeliverPath(f,path.EventId,PathEventType.Completed);
            for(int i=0;i<100&&!drive.IsCompleted;i++){f.Motors();await Task.Delay(1);}
            Assert.True(drive.IsCompleted,$"path status {f.Rig.Robot.Motion.Path.DriveToPoseStatus}; pose {owner.GetCheckedMainPose().Translation}; goal 210.29,35.19; "+
                string.Join("\n", f.Rig.Log.TakeLast(30)));
            var result=await drive.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0u,result.EngineResult);
        }
        finally {cancel.Cancel();f.Rig.Tick();owner.ActionList.Clear();owner.C2DockInFlight=false;}
        Assert.Contains(owner.Engine.RoomMap.Hazards(owner,true),h=>h.Type==MemoryMapContentType.ObstacleCharger);
    }

    [Theory]
    [InlineData(22.2012,10.04535,.1662381,false)]
    [InlineData(.99454,-13.94067,.2588865,false)]
    [InlineData(16,0,0,true)]
    [InlineData(16,0,0,true,true)]
    [InlineData(22.2012,10.04535,.1662381,false,false,true)]
    public async Task C2StagedReplayMountsAfterRecordedArrivalOrDrivesForwardOnRetry(double x,double y,double yaw,bool forwardRetry,bool pitchFailure=false,bool twistOnSeat=false)
    {
        // Explicit firmware model: complete native marker alignment at a known
        // close pose, feed the detector the session-11 reverse wheel/gyro states
        // at the last ten mm of the native path, then deliver the real contact bit.
        // No injected action result, no physical robot.
        string? bundle=Environment.GetEnvironmentVariable("COZMO_SESSION11_CHARGER_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var states=RecordedRobotInput.ReadInbound(bundle,at=>at>=247500,248160,[0xF0],discardRetries:true)
            .Select(row=>(RobotState)row.Message).ToArray();
        Assert.NotEmpty(states);
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),
                BlockPoolPath="",C2=new CozmoC2Settings {ChargerMemory=true,ChargerDock=true}});
        Setup(f,true);
        // Recorded end poses are transformed into a charger-at-(180,0), yaw0 frame.
        f.X=(float)x;f.Y=(float)y;f.Yaw=(float)yaw;f.Motors();
        var owner=f.Robot;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        var charger=f.M.World.GetLocatedObjectById(4)!;
        uint stamp=owner.StoredState!.Timestamp;
        for(int i=0;i<3;i++)
        {
            charger.LastObservedTimestamp=stamp-(uint)(2-i);
            owner.Engine.C2ChargerMemory.Observe(owner,charger,4,owner.GetCheckedMainPose());
        }
        using var cancel=new CancellationTokenSource();
        var pending=f.Rig.Robot.Motion.QueueAiMountChargerAsync(4,cancel.Token);
        var root=Assert.IsType<NativeDriveToMountChargerRunner>(owner.ActionList.GetCurrentAction());
        Assert.False(root.C2CloseIn);
        // Supply the recorded drive-end boundary; actual native final pose
        // check (not a fabricated result) must admit the 9.5/14.8 deg arrivals.
        root.Drive.Initialized=true;
        int mark=f.Rig.Mark();
        try
        {
            for(int i=0;i<100&&!f.Rig.SentSince(mark).OfType<DockWithObject>().Any();i++)
            {
                f.Motors(RobotStatusFlag.IsBodyAccMode);
                f.Image((uint)(61000+i),cube:true,cubeX:180,markerObjectType:ObjectType.Charger_Basic);
                charger.LastObservedTimestamp=owner.StoredState!.Timestamp;
                owner.Engine.C2ChargerMemory.Observe(owner,charger,4,charger.NativePose);
                await Task.Delay(1);
            }
            Assert.True(f.Rig.SentSince(mark).OfType<DockWithObject>().Count()==1,string.Join("\n",f.Rig.Log.Where(l=>l.Contains("C2:charger-dock:")||l.Contains("PreActionCheck:")||l.Contains("AlignWithObject")||l.Contains("DriveToObject")||l.Contains("TurnTowardsObject")).TakeLast(100)));
            // The native fixture is initially simulated for marker detection.
            // The same captured physical firmware response enables the native IMU detector.
            var firmware=Assert.IsType<FirmwareVersion>(Assert.Single(RecordedRobotInput.ReadInbound(bundle,
                _=>true,30000,[0xEE],discardRetries:true)).Message);
            owner.HandleFirmwareVersion(firmware);
            f.X=115;f.Y=0;f.Yaw=0;f.Motors(RobotStatusFlag.IsPickingOrPlacing);
            // The rendered view can update localization; synthesize the successful
            // firmware marker-alignment endpoint in the *actual* MAIN frame,
            // not the raw firmware x/y frame (which may now have a correction).
            charger=f.M.World.GetLocatedObjectById(4)!;
            var alignedMain=owner.GetCheckedMainPose();
            // A one-degree residual avoids an exactly pi sign tie in the instantaneous firmware model.
            double headingAtAlign=alignedMain.AngleAroundZ+Math.PI/180;
            var alignedPosition=alignedMain.Translation+new Vec3(65*Math.Cos(headingAtAlign),65*Math.Sin(headingAtAlign),0);
            using(var alignedPose=new Pose3d(Rotation3d.FromAngleAxis((float)headingAtAlign,new Vec3(0,0,1)),alignedPosition,parent:owner.GetNativeOrigin(owner.CurrentOriginId))) charger.Pose=alignedPose;
            charger.LastObservedTimestamp=owner.StoredState!.Timestamp;
            using(var flat=CozmoMotion.C2CopyLiveDockPose(owner,charger)) Assert.NotNull(flat);
            f.Rig.Data(new PickAndPlaceResult {Field0=owner.StoredState.Timestamp,Field1=true});
            f.Motors();
            for(int i=0;i<100&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any();i++)
            {f.Motors();await Task.Delay(1);}
            Assert.True(f.Rig.SentSince(mark).OfType<ExecutePath>().Any(),string.Join("\n",f.Rig.Log.TakeLast(180)));
            root=Assert.IsType<NativeDriveToMountChargerRunner>(owner.ActionList.GetCurrentAction());
            Assert.True(root.C2CloseIn); // distinct mount-only stage, no second align
            var reverse=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
            var backup=Assert.Single(f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>());
            Assert.Equal(-30,backup.Speed.SpeedMmps);
            DeliverPath(f,reverse.EventId,PathEventType.Started);
            // Rebase physical stall states to the modeled reverse endpoint and
            // retain their wheels/gyro/status bits; no alteration of the detector.
            // Use displacement from actual measured MAIN after initial turn,
            // not the fixture's assumed world frame.
            var start=owner.GetCheckedMainPose().Translation; var heading=owner.GetCheckedMainPose().AngleAroundZ;
            f.X=(float)(start.X-110*Math.Cos(heading));f.Y=(float)(start.Y-110*Math.Sin(heading));
            if(forwardRetry)
            {
                if(pitchFailure)
                {
                    // 20261204-112646 F0 at 341054ms: -15.92deg at 81.4mm.
                    f.X=(float)(start.X-81.4*Math.Cos(heading));f.Y=(float)(start.Y-81.4*Math.Sin(heading));f.Motors();
                    var state=f.Rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos,origin:owner.CurrentOriginId,frame:owner.PoseFrameId,x:f.X,y:f.Y,head:f.Head,liftAngle:f.Lift);
                    state.Pose.Angle=f.Yaw;state.Pose.Pitch=-.2779092f;
                    f.Rig.Data(state);f.Rig.Tick();
                    charger.LastObservedTimestamp=unchecked(owner.StoredState!.Timestamp-CozmoMotion.C2DockFreshnessMs-1);
                }
                else
                {
                    f.X=(float)(start.X-120*Math.Cos(heading));f.Y=(float)(start.Y-120*Math.Sin(heading));f.Motors();
                    DeliverPath(f,reverse.EventId,PathEventType.Completed);
                }
                for(int i=0;i<100&&f.Rig.SentSince(mark).OfType<ExecutePath>().Count()<2;i++)
                {f.Motors();await Task.Delay(1);}
                var retry=Assert.Single(f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>(),line=>line.Speed.SpeedMmps==100);
                Assert.InRange(Math.Sqrt(Math.Pow(retry.XEndMm-retry.XStartMm,2)+Math.Pow(retry.YEndMm-retry.YStartMm,2)),119.99,120.01);
                var retryPath=f.Rig.SentSince(mark).OfType<ExecutePath>().Last();
                DeliverPath(f,retryPath.EventId,PathEventType.Started);
                f.X=(float)(start.X);f.Y=(float)(start.Y);f.Motors();
                DeliverPath(f,retryPath.EventId,PathEventType.Completed);
                for(int i=0;i<150&&!f.Rig.Log.Any(l=>l.Contains("retry mount 1/2"));i++)
                {f.Motors();await Task.Delay(5);}
                Assert.Contains(f.Rig.Log,l=>l.Contains("retry mount 1/2"));
                if(pitchFailure)
                {
                    Assert.True(root.Mount.C2ReverseRecoveryCompleted);
                    Assert.Contains(f.Rig.Log,l=>l.Contains("nativeReverseResult=0400000A"));
                    Assert.Contains(f.Rig.Log,l=>l.Contains("reverse pitch minDeg=-15.92")&&l.Contains("crossedMinus15At=")&&!l.Contains("crossedMinus15At=none"));
                    for(int i=0;i<100&&!f.Rig.Log.Any(l=>l.Contains("stage=ramp-recovery-turn, result=00000000"));i++)
                    {f.Motors();await Task.Delay(5);}
                    Assert.Contains(f.Rig.Log,l=>l.Contains("stage=ramp-recovery-turn, result=00000000"));
                    Assert.Equal(2,f.Rig.SentSince(mark).OfType<ExecutePath>().Count());
                    for(int i=0;i<100&&!f.Rig.Log.Any(l=>l.Contains("stage=drive-to, result=")&&f.Rig.Log.Count(x=>x.Contains("stage=drive-to, result="))>=2);i++)
                    {
                        f.Motors();f.Image((uint)(72000+i),cube:true,cubeX:180,markerObjectType:ObjectType.Charger_Basic);
                        charger.LastObservedTimestamp=owner.StoredState!.Timestamp;
                        owner.Engine.C2ChargerMemory.Observe(owner,charger,4,charger.NativePose);
                        await Task.Delay(5);
                        if(owner.ActionList.GetCurrentAction() is NativeDriveToMountChargerRunner next&&!ReferenceEquals(next,root)&&!next.C2CloseIn)
                        {Assert.False(next.C2CloseIn);return;}
                    }
                    Assert.True(false,"no new drive-to after fresh observation: "+string.Join("\n",f.Rig.Log.TakeLast(70)));
                }
                return;
            }
            uint baseStamp=owner.StoredState!.Timestamp;
            for(int i=0;i<states.Length && root.Mount.C2SeatAttempts==0;i++)
            {
                var state=states[i];Rebase(f,state,baseStamp+33u*(uint)(i+1));
                state.Pose.X=f.X;state.Pose.Y=f.Y;state.Pose.Angle=f.Yaw;
                f.Rig.Data(state);f.Rig.Tick();
            }
            Assert.True(root.Mount.C2SeatAttempts==1,$"seat attempts {root.Mount.C2SeatAttempts}; state={owner.StoredState?.Timestamp}; pose={owner.GetCheckedMainPose().Translation}; start={start}; heading={heading}; report={f.Rig.Robot.Sensors.UnexpectedMovement.Last}; eval={f.Rig.Robot.Sensors.UnexpectedMovement.LastEvaluation}; ended={root.DestructionObserved}; result={root.State:X8}"+
                "\n"+string.Join("\n",f.Rig.Log.TakeLast(50)));
            WaitFor(f,mark,sent=>sent.OfType<ExecutePath>().Count()>=2);
            // First seat step: Vector's wiggle, no turn, back 15 mm at 100 mm/s, done on contacts.
            Assert.DoesNotContain(f.Rig.SentSince(mark).OfType<SetBodyAngle>(),t=>Math.Abs(Radians.Rescale(t.AngleRad-(float)heading))>.01);
            Assert.InRange(root.Mount.C2LipRemainingMm,0,20);
            Assert.Contains(f.Rig.Log,l=>l.Contains("seat wiggle 1/3, back 15 mm at 100 mm/s"));
            var seat=f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>().Last();
            Assert.Equal(-100,seat.Speed.SpeedMmps);
            double expected=15;
            Assert.InRange(Math.Sqrt(Math.Pow(seat.XEndMm-seat.XStartMm,2)+Math.Pow(seat.YEndMm-seat.YStartMm,2)),expected-.05,expected+.05);
            var seatPath=f.Rig.SentSince(mark).OfType<ExecutePath>().Last();
            DeliverPath(f,seatPath.EventId,PathEventType.Started);
            if(twistOnSeat)
            {
                // Hardware 2026-12-15: the wiggle turned him off the ramp, one tread up, until the tilt read as a pick-up.
                f.Yaw+=.3f;f.Motors();f.Rig.Tick();
                var twisted=await pending.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Contains(f.Rig.Log,l=>l.Contains("seating twisted"));
                Assert.DoesNotContain(f.Rig.Log,l=>l.Contains("seat wiggle 2/3"));
                Assert.False(f.Rig.Robot.Sensors.OnChargerContacts);
                Assert.NotEqual(0u,twisted.EngineResult??0u);
                return;
            }
            f.Motors(RobotStatusFlag.IsOnCharger);
            f.Rig.Tick();
            var result=await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0u,result.EngineResult);
            Assert.Contains(f.Rig.Log,l=>l.Contains("stage=drive-to, result=00000000"));
            Assert.Contains(f.Rig.Log,l=>l.Contains("stage=turn-to-dock, result=00000000"));
            Assert.Contains(f.Rig.Log,l=>l.Contains("stage=mount, result=00000000"));
            Assert.Equal(1,result.DockSeatAttempts);
            Assert.True(f.Rig.Robot.Sensors.OnChargerContacts);
            Assert.Equal(2,f.Rig.SentSince(mark).OfType<ExecutePath>().Count());
        }
        finally {cancel.Cancel();f.Rig.Tick();owner.ActionList.Clear();}
    }

    [Theory]
    [InlineData(0,true)]
    [InlineData(19.9,true)]
    [InlineData(20.1,false)]
    [InlineData(-.1,false)]
    public void SeatOnlyQualifiesARecentReverseMismatchReportInLastTwentyMm(double remaining,bool expected)
    {
        var report=new UnexpectedMovementReport(1000,UnexpectedMovementType.TurnedInOppositeDirection,UnexpectedMovementSide.Back,-6,-6,17);
        Assert.Equal(expected,NativeDriveToMountChargerRunner.C2IsRampLipStall(remaining,900,1050,report));
        Assert.False(NativeDriveToMountChargerRunner.C2IsRampLipStall(10,1000,1050,report));
        Assert.False(NativeDriveToMountChargerRunner.C2IsRampLipStall(10,900,1600,report));
        Assert.False(NativeDriveToMountChargerRunner.C2IsRampLipStall(10,900,1050,report with {AverageLeftMmps=20}));
        Assert.True(NativeDriveToMountChargerRunner.C2IsRampLipStall(10,900,1050,report with {AverageLeftMmps=-40,AverageRightMmps=-53}));
    }

    private static JsonElement Data(JsonElement reply) => reply.GetProperty("result").GetProperty("structuredContent");

    private static void Setup(Fixture f, bool atPreDock)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.X = atPreDock ? 16 : 0;
        f.Motors();
        f.M.World.AddLocatedObject(new ObservableObject(4, ObjectType.Charger_Basic, ChargerGeometry.Markers)
        {
            Pose = new Pose3d(Rotation3d.Identity, new Vec3(atPreDock ? 180 : 340, 0, 0),
                parent: f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId)),
            OriginId = f.Robot.CurrentOriginId,
            PoseState = PoseState.Known,
        });
    }

    private static PickAndPlaceResult AdvancePastAlignment(Fixture f, NativeDriveToMountChargerRunner root, string bundle,
        double alignFrom, double alignTo, double resultFrom, double resultTo, bool success = true)
    {
        // Use a supplied in-position pre-dock boundary. The actual queued
        // mount still performs alignment, turns, raises its lift and reverses.
        root.Drive.Initialized = true;
        root.Drive.Action.CheckAtEnd = false;
        int mark = f.Rig.Mark();
        bool DockSent() => f.Rig.SentSince(mark).OfType<DockWithObject>().Any();
        for (int i = 0; i < 30 && !DockSent() && !root.DestructionObserved; i++)
        {
            f.Motors(RobotStatusFlag.IsBodyAccMode);
            if (i % 2 == 0)
                f.Image((uint)(54000 + i), cube: true, cubeX: 180, markerObjectType: ObjectType.Charger_Basic);
        }
        Assert.True(DockSent(), string.Join("\n", f.Rig.Log.TakeLast(35)));
        var firmware = Assert.IsType<FirmwareVersion>(Assert.Single(RecordedRobotInput.ReadInbound(bundle,
            _ => true, 30000, [0xEE], discardRetries: true)).Message);
        f.Robot.HandleFirmwareVersion(firmware);
        Assert.True(f.Robot.IsPhysicalRobot);
        var captured = Assert.IsType<DockWithObject>(Assert.Single(
            RecordedRobotInput.ReadOutbound(bundle, at => at >= alignFrom, alignTo, [0x42])).Message);
        Assert.Equal(captured.ToBytes(), Assert.Single(f.Rig.SentSince(mark).OfType<DockWithObject>()).ToBytes());
        var result = Assert.IsType<PickAndPlaceResult>(Assert.Single(
            RecordedRobotInput.ReadInbound(bundle, at => at >= resultFrom, resultTo, [0xB8], discardRetries: true)).Message);
        Assert.Equal(success, result.Field1);
        f.Motors(RobotStatusFlag.IsPickingOrPlacing);
        result.Field0 = f.Robot.StoredState!.Timestamp;
        f.Rig.Data(result);
        f.Motors();
        return result;
    }

    private static void WaitFor(Fixture f, int mark, Func<IReadOnlyList<RobotMessage>, bool> done)
    {
        for (int i = 0; i < 100 && !done(f.Rig.SentSince(mark)); i++)
        {
            if (f.M.GetNativePlanners().Lattice is { CheckPlanningStatus: 1 } planner)
                Assert.True(SpinWait.SpinUntil(() => planner.CheckPlanningStatus != 1, TimeSpan.FromSeconds(10)));
            f.Motors();
        }
        Assert.True(done(f.Rig.SentSince(mark)), string.Join("\n", f.Rig.Log.TakeLast(22)));
    }

    private static void DeliverPath(Fixture f, ushort id, PathEventType kind)
    {
        f.Rig.Data(new PathFollowingEvent { EventId = id, EventType = (byte)kind });
        f.Motors();
    }

    private static void Rebase(Fixture f, RobotState state, uint timestamp)
    {
        state.Timestamp = timestamp;
        state.PoseOriginId = f.Robot.CurrentOriginId;
        state.PoseFrameId = f.Robot.PoseFrameId;
    }
}
