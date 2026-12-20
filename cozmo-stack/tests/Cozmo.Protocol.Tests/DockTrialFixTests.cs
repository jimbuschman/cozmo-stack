using Cozmo.Protocol;
using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>Robot trials 2026-12-19 (session 20261219-084451): what stopped the docks, against docs/docking-design.md.</summary>
public class DockTrialFixTests
{
    const double Deg = Math.PI / 180;

    [Fact]
    public void Backing_up_the_ramp_nose_down_is_not_a_forward_tip()
    {
        // Trial 1: reversing at -49/-47 mm/s, pitch -20.5 deg from +3.7: the tilt stop cancelled the mount 40 mm short.
        var tracker = new C2TiltTracker();
        var reversing = new RobotState { PoseOriginId = 1, Status = (uint)(RobotStatusFlag.AreWheelsMoving | RobotStatusFlag.IsPathing), LwheelSpeedMmps = -49, RwheelSpeedMmps = -47 };
        tracker.Sent(new ExecutePath { EventId = 9 });
        Assert.Null(tracker.State(reversing, .065f, true, true));
        Assert.Null(tracker.State(reversing, -.358f, true, true));
        Assert.Null(tracker.State(reversing, -.36f, true, true));
        // Session 20261219-090827: two reverses tipped him forward to -57 deg; past the ramp's range the stop comes back.
        Assert.NotNull(tracker.State(reversing, -.60f, true, true));
        // Driving forward the same drop still stops him (the desk-edge case it was made for).
        var forward = new C2TiltTracker();
        var ahead = new RobotState { PoseOriginId = 1, Status = reversing.Status, LwheelSpeedMmps = 50, RwheelSpeedMmps = 50 };
        forward.Sent(new ExecutePath { EventId = 10 });
        Assert.Null(forward.State(ahead, .065f, true, true));
        Assert.NotNull(forward.State(ahead, -.358f, true, true));
        // A turn in place (treads opposite ways) is not reversing.
        Assert.False(C2TiltTracker.Reversing(-72, 70));
        Assert.True(C2TiltTracker.Reversing(-78, -51));
    }

    [Fact]
    public void After_the_search_turn_carried_past_the_charger_he_faces_it_before_looking()
    {
        // Trial 2: seen at 243 mm from (188, 26) heading 174, then the search turn left him at heading -140.
        double cx = -54.84, cy = 34.18;
        double seen = CozmoMotion.C2BearingTo(188, 26, 174 * Deg, cx, cy);
        Assert.InRange(Math.Abs(seen), 0, CozmoMotion.C2DockFaceRad);
        double after = CozmoMotion.C2BearingTo(192, 11, -140 * Deg, cx, cy);
        Assert.InRange(Math.Abs(after) / Deg, 40, 50);
        Assert.True(Math.Abs(after) > CozmoMotion.C2DockFaceRad);
    }

    [Fact]
    public void The_dock_stops_a_forward_tip_before_the_tilt_stop_would()
    {
        // Ramp climbs recorded at -13..-23 deg; the dock's own stop must come first so the seat retry runs (the tilt stop
        // cancels the whole mount), and both must come well before the -57 deg forward tip.
        float ramp = Cozmo.Robot.Manipulation.MountChargerAction.C2RampMaxPitchRad;
        Assert.InRange(ramp / Deg, -22, -20);
        Assert.True(-C2TiltTracker.ReverseDropRad < ramp);
        Assert.True(C2TiltTracker.ReverseDropRad < 57 * Deg);
    }

    [Theory]
    [InlineData(92f, true)]   // go-home's look height: lowered to back on
    [InlineData(50f, false)]  // within the engine's 5 mm of 45: left alone
    [InlineData(31f, false)]  // below: the engine raises it itself
    public void The_lift_comes_down_to_mount_height_to_back_on(float lift, bool lower) =>
        Assert.Equal(lower, Cozmo.Robot.Manipulation.MountChargerAction.C2LiftAboveMount(lift));

    [Theory]
    [InlineData(0, 0, true)]      // standing where he saw it
    [InlineData(30, 4, true)]
    [InlineData(80, 0, false)]    // moved on since: needs a new look (or the map)
    [InlineData(0, 46, false)]    // trial 2's turn away
    public void The_last_sighting_holds_while_he_has_barely_moved(double movedMm, double turnedDeg, bool ok) =>
        Assert.Equal(ok, CozmoMotion.C2DockRecentMotionOk(movedMm, turnedDeg));
}
