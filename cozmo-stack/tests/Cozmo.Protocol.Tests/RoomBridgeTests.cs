using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Robot;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

/// <summary>The room commands are wired through the bridge and refuse cleanly before there is a room.</summary>
public class RoomBridgeTests
{
    private static Fixture Rig(bool room = true) => new(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions
    {
        ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
        FilesPath = Path.Combine(Path.GetTempPath(), "room-bridge-" + Guid.NewGuid().ToString("N")),
        C2 = CozmoC2Settings.McpDefaults with { RoomFrame = room },
    });

    [Fact]
    public async Task Get_state_and_get_room_map_report_no_room_yet()
    {
        using var f = Rig();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        var state = bridge.GetState();
        var room = state.GetProperty("room");
        Assert.Equal("lost", room.GetProperty("state").GetString());
        Assert.False(room.GetProperty("hasRoom").GetBoolean());
        var map = await BridgeCommandTests.Invoke(bridge, "get-room-map", "{}");
        Assert.Equal("confirmed", map.GetProperty("status").GetString());
        Assert.Equal("lost", map.GetProperty("report").GetProperty("room").GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("go-to-room-point", """{"xMm":300,"yMm":0}""")]
    [InlineData("relocalize", """{}""")]
    [InlineData("explore-room", """{"maxSeconds":10}""")]
    [InlineData("label-room-place", """{"name":"rug"}""")]
    [InlineData("go-to-room-place", """{"name":"rug"}""")]
    public async Task Room_actions_refuse_without_a_room_and_never_move(string command, string args)
    {
        using var f = Rig();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        var result = await BridgeCommandTests.Invoke(bridge, command, args).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Null(f.Robot.ActionList.GetCurrentAction());
    }

    [Fact]
    public async Task Disabled_room_frame_is_not_admitted_and_absent_from_state()
    {
        using var f = Rig(room: false);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        Assert.False(bridge.GetState().TryGetProperty("room", out _));
        var r = await BridgeCommandTests.Invoke(bridge, "get-room-map", "{}");
        Assert.Equal("not-admitted", r.GetProperty("status").GetString());
    }

    // Sessions 2026-12-20 10:36 and 10:50: the localizer held its lock 1-2.4 s re-optimizing the map after each accepted
    // fix, the engine thread waited for it on the next robot state, and the dock's charger re-observe timed out with the
    // marker in plain view (30+ frames dropped). Engine events must queue instead of waiting.
    [Fact]
    public void Engine_events_never_wait_for_the_room_map_and_still_run_in_order()
    {
        using var f = Rig();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Motors();
        var room = (Cozmo.Room.RoomLocalizer)typeof(CozmoBridge).GetField("room", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(bridge)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var settle = Task.Run(() => room.Run(() => { held.Set(); release.Wait(TimeSpan.FromSeconds(20)); }));
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        var order = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        f.Motors();                                  // robot state, delivered on this (the engine's) thread
        bridge.RoomPost(() => order.Enqueue(1));
        f.Motors();
        bridge.RoomPost(() => order.Enqueue(2));
        // Vision keeps producing observations while room events wait: the charger is seen and located.
        for (uint frame = 501; frame < 506; frame++) { f.Motors(); f.Image(frame, cube: true, cubeX: 180, markerObjectType: Cozmo.Protocol.ObjectType.Charger_Basic); }
        Assert.Contains(f.M.World.LocatedObjects, o => o.Type == Cozmo.Protocol.ObjectType.Charger_Basic);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"engine thread waited {clock.Elapsed.TotalMilliseconds:F0} ms for the room map");
        Assert.Empty(order);
        release.Set();
        settle.Wait(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 500 && order.Count < 2; i++) Thread.Sleep(10);
        Assert.Equal([1, 2], order.ToArray());
    }

    // Session 2026-12-20 12:05: run inline on the engine thread, seating on the charger re-optimized the map there and
    // stalled the engine 1.2 s (17 camera frames dropped). On the robot no room event runs on the engine's thread.
    [Fact]
    public void On_the_robot_room_events_never_run_on_the_engine_thread()
    {
        using var f = Rig();
        using var bridge = new CozmoBridge(f.Rig.Robot) { RoomInlineForTest = false };
        int caller = Environment.CurrentManagedThreadId, ran = -1;
        using var done = new ManualResetEventSlim();
        bridge.RoomPost(() => { ran = Environment.CurrentManagedThreadId; done.Set(); });
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        Assert.NotEqual(caller, ran);
        // Robot state keeps flowing through the worker, in order.
        var order = new System.Collections.Concurrent.ConcurrentQueue<int>();
        for (int i = 0; i < 50; i++) { int k = i; bridge.RoomPost(() => order.Enqueue(k)); }
        for (int i = 0; i < 500 && order.Count < 50; i++) Thread.Sleep(10);
        Assert.Equal(Enumerable.Range(0, 50), order.ToArray());
    }
}
