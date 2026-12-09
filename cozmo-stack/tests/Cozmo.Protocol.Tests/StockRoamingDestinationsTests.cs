using Cozmo.Robot.Animation;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class StockRoamingDestinationsTests
{
    [Fact]
    public void DestinationsStayWithinNativeResetRadiusAndEndAtCenter()
    {
        var center = new RoomPose(120, -90, .63);
        var roaming = new StockRoamingDestinations(center, new EngineRandom(29));
        var destinations = new List<RoomPose>();
        while (roaming.Next() is { } goal) destinations.Add(goal);
        Assert.Equal(StockRoamingDestinations.DestinationCount + 1, destinations.Count);
        Assert.Equal(center, destinations[^1]);
        foreach (var goal in destinations.SkipLast(1))
            Assert.InRange(Math.Sqrt(Math.Pow(goal.XMm - center.XMm, 2) + Math.Pow(goal.YMm - center.YMm, 2)), 112.5, 150);
    }
}
