using Cozmo.Room.Map;
using Xunit;

namespace Cozmo.Protocol.Tests;

public class DockCliffFilterTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_cliff_while_docking_is_the_ramp_and_its_engine_copy_is_left_out()
    {
        var f = new DockCliffFilter();
        f.Begin();
        Assert.True(f.TakeIfDocking([(1, 1), (1, 2)], T0));
        f.End(T0.AddSeconds(10));
        var drop = new HashSet<(int, int)> { (1, 1), (1, 2), (9, 9) };
        f.RemoveRampCells(drop);
        Assert.Equal([(9, 9)], drop);   // a drop elsewhere stays
    }

    [Fact]
    public void A_cliff_just_after_the_dock_ends_still_counts_as_the_ramp_but_not_later()
    {
        var f = new DockCliffFilter();
        f.Begin(); f.End(T0);
        Assert.True(f.TakeIfDocking([(2, 2)], T0.AddSeconds(3)));
        Assert.False(f.TakeIfDocking([(3, 3)], T0.AddSeconds(30)));
        var drop = new HashSet<(int, int)> { (3, 3) };
        f.RemoveRampCells(drop);
        Assert.Contains((3, 3), drop);   // a real cliff later, even near the charger, is mapped
    }

    [Fact]
    public void Without_a_dock_every_cliff_is_a_drop()
    {
        var f = new DockCliffFilter();
        Assert.False(f.TakeIfDocking([(1, 1)], T0));
        var drop = new HashSet<(int, int)> { (1, 1) };
        f.RemoveRampCells(drop);
        Assert.Single(drop);
    }
}

/// <summary>2026-12-22: 224 drops on a living-room map, all of them the charger's own ramp.</summary>
public class ChargerCliffAreaTests
{
    static readonly Cozmo.Room.Pose2 Charger = new(1000, 500, Math.PI / 2);   // anywhere, facing anywhere
    static Cozmo.Room.Pose2 At(double x, double y, double deg) => Charger.Compose(new(x, y, deg * Math.PI / 180));

    [Theory]
    [InlineData(62, 46)] [InlineData(53, -7)] [InlineData(29, 0)] [InlineData(23, -35)] [InlineData(2, 6)] [InlineData(-11, -64)]
    public void Every_cliff_marked_that_night_was_read_standing_on_the_charger(double x, double y) =>
        Assert.True(Cozmo.Bridge.CozmoBridge.StandingOnCharger(Charger, At(x, y, 180)));

    [Theory]
    [InlineData(-120, 0)] [InlineData(30, 140)] [InlineData(200, 0)] [InlineData(-60, 90)]
    public void A_cliff_read_beside_or_in_front_of_the_charger_is_still_a_drop(double x, double y) =>
        Assert.False(Cozmo.Bridge.CozmoBridge.StandingOnCharger(Charger, At(x, y, 0)));

    [Fact]
    public void Engine_copies_are_left_out_only_near_the_charger()
    {
        var near = At(-200, 200, 0); var far = At(-400, 0, 0);
        Assert.True(Cozmo.Bridge.CozmoBridge.NearCharger(Charger, (near.X, near.Y)));
        Assert.False(Cozmo.Bridge.CozmoBridge.NearCharger(Charger, (far.X, far.Y)));
    }
}

public class DockBumpAreaTests
{
    [Theory]
    [InlineData(Cozmo.Robot.UnexpectedMovementSide.Front)]
    [InlineData(Cozmo.Robot.UnexpectedMovementSide.Back)]
    [InlineData(Cozmo.Robot.UnexpectedMovementSide.Left)]
    [InlineData(Cozmo.Robot.UnexpectedMovementSide.Right)]
    public void The_area_left_out_after_a_docking_bump_covers_the_engines_collision_obstacle(Cozmo.Robot.UnexpectedMovementSide side)
    {
        // The engine's obstacle: 20 x 54.2 mm, placed by UnexpectedMovementResponse.ObstacleInRobotFrame.
        using var at = Cozmo.Robot.UnexpectedMovementResponse.ObstacleInRobotFrame(side);
        var t = at.Translation;
        bool sideways = side is Cozmo.Robot.UnexpectedMovementSide.Left or Cozmo.Robot.UnexpectedMovementSide.Right;
        double halfX = sideways ? 54.2 / 2 : 10, halfY = sideways ? 10 : 54.2 / 2;
        Assert.InRange(Math.Abs(t.X) + halfX, 0, Cozmo.Bridge.CozmoBridge.DockBumpReachMm);
        Assert.InRange(Math.Abs(t.Y) + halfY, 0, Cozmo.Bridge.CozmoBridge.DockBumpWidthMm / 2);
    }
}

public class RoomFrameBrightnessTests
{
    [Fact]
    public void A_frame_is_too_dark_to_use_below_the_bridges_dark_threshold()
    {
        // Robot trials 2026-12-16: evening frames at full exposure and gain were 10-32 of 255.
        Assert.True(Cozmo.Bridge.CozmoBridge.RoomFrameBrightness(Enumerable.Repeat((byte)17, 320 * 240).ToArray()) < Cozmo.Bridge.CozmoBridge.RoomDarkBrightness);
        // 2026-12-23: dim views lit by the light on his lift keep him placed.
        Assert.True(Cozmo.Bridge.CozmoBridge.RoomFrameBrightness(Enumerable.Repeat((byte)25, 320 * 240).ToArray()) >= Cozmo.Bridge.CozmoBridge.RoomDarkBrightness);
        Assert.True(Cozmo.Bridge.CozmoBridge.RoomFrameBrightness(Enumerable.Repeat((byte)90, 320 * 240).ToArray()) >= Cozmo.Bridge.CozmoBridge.RoomDarkBrightness);
        Assert.Equal(0, Cozmo.Bridge.CozmoBridge.RoomFrameBrightness([]));
    }
}

public class ConnectionStateAgeTests
{
    [Fact]
    public void A_connected_link_with_old_robot_state_is_reported_stale_not_live()
    {
        // Robot session 2026-12-16: "Connected" with the other robot's 4.5-minute-old battery and charger flags.
        var (receiving, data) = Cozmo.Bridge.CozmoBridge.DescribeStateAge(true, 272_940);
        Assert.False(receiving);
        Assert.StartsWith("stale: no state from the robot for 273 s", data);
        Assert.Equal((true, "live"), Cozmo.Bridge.CozmoBridge.DescribeStateAge(true, 40));
        Assert.False(Cozmo.Bridge.CozmoBridge.DescribeStateAge(true, null).Receiving);
        Assert.Contains("has not sent its state yet", Cozmo.Bridge.CozmoBridge.DescribeStateAge(true, null).Data);
        Assert.Equal((false, "not connected"), Cozmo.Bridge.CozmoBridge.DescribeStateAge(false, 40));
    }
}

public class ChargerStampTests
{
    [Theory]
    // Robot trials 2026-12-17: charger stamps beside the approach lane (x -330..-130, y +-20..60) closed it.
    [InlineData(0, 0, true)]      // the charger itself
    [InlineData(30, 0, true)]     // where he sits on it
    [InlineData(-50, 30, true)]   // its ramp lip
    [InlineData(-170, 0, false)]  // the viewing spot in front
    [InlineData(-150, 50, false)] // beside the lane
    [InlineData(-250, -30, false)]
    [InlineData(40, 120, false)]  // beside the charger
    public void Only_stamps_on_the_real_charger_are_kept(double x, double y, bool kept)
    {
        Assert.Equal(kept, Cozmo.Bridge.CozmoBridge.OnChargerBody(new Cozmo.Room.Pose2(0, 0, 0), (x, y)));
        // The same holds wherever the charger sits in the room and however it faces.
        var charger = new Cozmo.Room.Pose2(500, -300, 2.0);
        var p = charger.Compose(new Cozmo.Room.Pose2(x, y, 0));
        Assert.Equal(kept, Cozmo.Bridge.CozmoBridge.OnChargerBody(charger, (p.X, p.Y)));
    }
}

public class SlippedWheelTests
{
    [Fact]
    public void A_bump_reports_how_far_the_wheels_turned_while_he_stood_still()
    {
        // 59 mm/s average for 0.9 s of mismatch: 53 mm of ground he never covered (the ramp-lip stall, trial 2026-12-17).
        var r = new Cozmo.Robot.UnexpectedMovementReport(10_900, default, default, -60, -58, 30) { StartTimestamp = 10_000 };
        Assert.Equal(53.1, Cozmo.Bridge.CozmoBridge.SlippedWheelMm(r), 3);
    }

    [Fact]
    public void Without_a_start_time_the_tick_count_gives_the_stall_length()
    {
        var r = new Cozmo.Robot.UnexpectedMovementReport(10_900, default, default, 30, 100, 20);
        Assert.Equal(39, Cozmo.Bridge.CozmoBridge.SlippedWheelMm(r), 3);
    }

    [Fact]
    public void A_bump_with_a_known_side_was_rewound_by_the_engine_and_one_while_docking_was_not()
    {
        // The engine rewinds his pose only when the reaction is on (side known); held off while docking it reports Unknown.
        Assert.True(Cozmo.Bridge.CozmoBridge.EngineRewound(new Cozmo.Robot.UnexpectedMovementReport(1, default, Cozmo.Robot.UnexpectedMovementSide.Front, 60, 60, 20)));
        Assert.False(Cozmo.Bridge.CozmoBridge.EngineRewound(new Cozmo.Robot.UnexpectedMovementReport(1, default, Cozmo.Robot.UnexpectedMovementSide.Unknown, -60, -60, 20)));
    }

    [Fact]
    public void A_stalled_turn_in_place_moves_his_position_by_nothing()
    {
        // Trials 2026-12-18: a turn stuck on the charger ramp, treads spinning opposite ways (TURNED_BUT_STOPPED).
        var r = new Cozmo.Robot.UnexpectedMovementReport(33_265, default, default, -74, 74, 25) { StartTimestamp = 32_265 };
        Assert.Equal(0, Cozmo.Bridge.CozmoBridge.SlippedWheelMm(r), 3);
    }
}
