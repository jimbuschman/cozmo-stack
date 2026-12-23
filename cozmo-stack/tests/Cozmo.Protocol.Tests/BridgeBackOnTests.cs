using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

/// <summary>back-on: both wheels back at one speed, no path steering, until the contacts close (hardware 2026-12-22).</summary>
[Collection("SteppedBehavior missing-report statics")]
public sealed class BridgeBackOnTests
{
    private static Fixture NewFixture()
    {
        var f = new Fixture(sourceNvEmpty: true, keepNeedsFull: true, engineOptions: new CozmoEngineOptions
        { ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "", C2 = new CozmoC2Settings() });
        f.Rig.Robot.SetEnableFreeplayActivity(false); f.Motors();
        return f;
    }

    private static async Task<(JsonElement Report, DriveWheels[] Wheels, int Paths)> Run(float distance, Func<int, RobotStatusFlag> flags, float stepMm)
    {
        using var f = NewFixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        int mark = f.Rig.Mark();
        var pending = BridgeCommandTests.Invoke(bridge, "back-on", $$"""{"distanceMm":{{distance}},"speedMmps":120}""", CancellationToken.None);
        for (int i = 0; i < 400 && !pending.IsCompleted; i++)
        {
            f.X -= stepMm; f.Motors(flags(i)); await Task.Delay(10);
        }
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var sent = f.Rig.SentSince(mark);
        return (result.GetProperty("report").Clone(), sent.OfType<DriveWheels>().ToArray(), sent.OfType<ExecutePath>().Count());
    }

    private static void AssertStraightBackThenStopped(DriveWheels[] wheels, int paths)
    {
        Assert.Equal(0, paths);
        Assert.Equal((-120f, -120f), (wheels[0].LwheelSpeedMmps, wheels[0].RwheelSpeedMmps));
        Assert.Equal((0f, 0f), (wheels[^1].LwheelSpeedMmps, wheels[^1].RwheelSpeedMmps));
        Assert.All(wheels, w => Assert.Equal(w.LwheelSpeedMmps, w.RwheelSpeedMmps));
    }

    [Fact]
    public async Task StopsWhenTheContactsClose()
    {
        var (report, wheels, paths) = await Run(200, i => i >= 12 ? RobotStatusFlag.IsOnCharger : 0, 2);
        Assert.Equal("contacts", report.GetProperty("stoppedBy").GetString());
        Assert.True(report.GetProperty("onContacts").GetBoolean());
        AssertStraightBackThenStopped(wheels, paths);
    }

    [Fact]
    public async Task StopsAtTheDistanceWithoutContacts()
    {
        var (report, wheels, paths) = await Run(40, _ => 0, 4);
        Assert.Equal("distance", report.GetProperty("stoppedBy").GetString());
        Assert.False(report.GetProperty("onContacts").GetBoolean());
        Assert.InRange(report.GetProperty("backedMm").GetDouble(), 40, 60);
        AssertStraightBackThenStopped(wheels, paths);
    }

    [Fact]
    public async Task StopsWhenHisWheelsTurnButHeDoesNotMove()
    {
        var (report, wheels, paths) = await Run(40, _ => 0, 0);
        Assert.Equal("time", report.GetProperty("stoppedBy").GetString());
        AssertStraightBackThenStopped(wheels, paths);
    }

    [Fact]
    public async Task RefusesADistanceBeyondTheLimit()
    {
        using var f = NewFixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        int mark = f.Rig.Mark();
        var result = await BridgeCommandTests.Invoke(bridge, "back-on", """{"distanceMm":400,"speedMmps":120}""", CancellationToken.None);
        Assert.Equal("not-admitted", result.GetProperty("status").GetString());
        Assert.Empty(f.Rig.SentSince(mark).OfType<DriveWheels>());
    }
}
