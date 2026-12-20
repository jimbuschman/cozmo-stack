using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// Robot trials 2026-12-18: docking counted a 0.1 s brush of the contacts as docked (twice he was left a few mm short,
/// off the charger), and gave up when the forward retry off the ramp was stopped by the ramp's front edge reading as a
/// cliff. These run against the robot rig, no recording needed.
/// </summary>
public class DockContactHoldTests
{
    private static Func<bool> Current(Fixture f) { var owner = f.Robot; return () => ReferenceEquals(owner, f.Rig.Engine.Robot); }

    [Fact]
    public async Task Contacts_that_stay_closed_with_the_wheels_stopped_count_as_docked()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        var held = f.Rig.Robot.Motion.C2ContactsHeld(f.Robot, Current(f), CancellationToken.None);
        for (int i = 0; i < 40 && !held.IsCompleted; i++) { f.Motors(RobotStatusFlag.IsOnCharger); await Task.Delay(50); }
        Assert.True(await held.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_brush_of_the_contacts_does_not_count_as_docked()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        int closes = f.Rig.Robot.Sensors.ChargerContactCloses;
        var held = f.Rig.Robot.Motion.C2ContactsHeld(f.Robot, Current(f), CancellationToken.None);
        f.Motors(RobotStatusFlag.IsOnCharger);   // 0.1 s brush on the way off the ramp
        f.Motors();
        Assert.Equal(closes + 1, f.Rig.Robot.Sensors.ChargerContactCloses);
        for (int i = 0; i < 70 && !held.IsCompleted; i++) { f.Motors(); await Task.Delay(50); }
        Assert.False(await held.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Contacts_closed_while_the_wheels_still_turn_are_not_yet_docked()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        var held = f.Rig.Robot.Motion.C2ContactsHeld(f.Robot, Current(f), CancellationToken.None);
        for (int i = 0; i < 70 && !held.IsCompleted; i++)
        { f.Motors(RobotStatusFlag.IsOnCharger | RobotStatusFlag.AreWheelsMoving); await Task.Delay(50); }
        Assert.False(await held.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Backing_on_from_the_ramp_edge_drives_back_and_returns_once_the_contacts_hold()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        int mark = f.Rig.Mark();
        var seated = f.Rig.Robot.Motion.C2BackOnFromRampEdge(f.Robot, Current(f), CancellationToken.None, 20);
        for (int i = 0; i < 200 && !f.Rig.SentSince(mark).OfType<ExecutePath>().Any(); i++) { f.Motors(); await Task.Delay(5); }
        var line = Assert.Single(f.Rig.SentSince(mark).OfType<AppendPathSegmentLine>());
        Assert.Equal(-60, line.Speed.SpeedMmps);
        Assert.InRange(Math.Sqrt(Math.Pow(line.XEndMm - line.XStartMm, 2) + Math.Pow(line.YEndMm - line.YStartMm, 2)), 19.95, 20.05);
        var path = f.Rig.SentSince(mark).OfType<ExecutePath>().Last();
        f.Rig.Data(new PathFollowingEvent { EventId = path.EventId, EventType = (byte)PathEventType.Started }); f.Motors();
        f.Rig.Data(new PathFollowingEvent { EventId = path.EventId, EventType = (byte)PathEventType.Completed });
        for (int i = 0; i < 80 && !seated.IsCompleted; i++) { f.Motors(RobotStatusFlag.IsOnCharger); await Task.Delay(50); }
        Assert.NotNull(await seated.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(f.Rig.Log, l => l.Contains("stage=edge-back-on"));
    }

    [Fact]
    public void Only_a_cliff_after_the_forward_retry_began_counts_as_the_ramp_edge()
    {
        var before = new CliffReport(900, default, true);
        var during = new CliffReport(1200, default, true);
        Assert.False(CozmoMotion.C2StoppedAtRampEdge(new[] { before }, 1000));
        Assert.True(CozmoMotion.C2StoppedAtRampEdge(new[] { before, during }, 1000));
        Assert.False(CozmoMotion.C2StoppedAtRampEdge(new[] { during }, 0));
    }
}
