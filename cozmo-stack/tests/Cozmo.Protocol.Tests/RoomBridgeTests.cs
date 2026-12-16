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
}
