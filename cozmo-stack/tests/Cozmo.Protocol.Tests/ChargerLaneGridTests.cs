using Cozmo.Bridge;
using Cozmo.Room;
using Cozmo.Room.Map;
using Xunit;

namespace Cozmo.Protocol.Tests;

// Hardware 2026-12-15: ramp-climb "bumps" walled in the charger's lane until explore-room found nothing to explore.
public class ChargerLaneGridTests
{
    [Fact]
    public void Bumps_on_the_ramp_are_told_apart_from_bumps_in_front_of_it()
    {
        var charger = new Pose2(0, 0, 0);
        Assert.True(CozmoBridge.OnChargerRamp(charger, new Pose2(30, 0, Math.PI)));    // docked
        Assert.True(CozmoBridge.OnChargerRamp(charger, new Pose2(-30, 20, Math.PI)));  // halfway up
        Assert.False(CozmoBridge.OnChargerRamp(charger, new Pose2(-120, 0, 0)));       // out in front
        Assert.False(CozmoBridge.OnChargerRamp(charger, new Pose2(20, 120, 0)));       // beside it
        // the charger turned round: the frame follows it
        Assert.True(CozmoBridge.OnChargerRamp(new Pose2(500, 0, Math.PI), new Pose2(530, 0, 0)));
    }

    [Fact]
    public void Landing_on_the_charger_clears_the_lane_he_came_up()
    {
        var grid = new OccupancyGrid();
        var now = DateTimeOffset.UtcNow;
        var lane = CozmoBridge.ChargerLaneCells(new Pose2(0, 0, 0)).ToArray();
        Assert.Contains(OccupancyGrid.Index(-150, 0), lane);
        Assert.DoesNotContain(OccupancyGrid.Index(-150, 80), lane);
        Assert.DoesNotContain(OccupancyGrid.Index(-300, 0), lane);
        grid.ObserveCells(lane, Evidence.Contact, now);
        Assert.Equal(CellState.Occupied, grid.Snapshot(now)[OccupancyGrid.Index(-150, 0).I, OccupancyGrid.Index(-150, 0).J]);
        grid.ObserveCells(lane, Evidence.DroveOver, now);
        grid.ObserveCells(lane, Evidence.DroveOver, now);
        Assert.Equal(CellState.Free, grid.Snapshot(now)[OccupancyGrid.Index(-150, 0).I, OccupancyGrid.Index(-150, 0).J]);
    }
}
