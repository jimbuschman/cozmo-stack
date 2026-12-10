using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>C2:dock-axis-check (our design) is its own switch: on in McpDefaults, off at MCP startup and in baseline.</summary>
public sealed class C2DockAxisCheckTests
{
    [Fact]
    public void TheSwitchIsNamedOffAtStartupAndInBaseline()
    {
        Assert.False(CozmoC2Settings.Baseline.DockAxisCheck);
        Assert.True(CozmoC2Settings.McpDefaults.DockAxisCheck);
        Assert.True(CozmoC2Settings.McpStartup.DockAxisCheck);
        Assert.DoesNotContain(CozmoC2Settings.DockAxisCheckName, CozmoC2Settings.StockResetOff);
        Assert.Contains(CozmoC2Settings.DockAxisCheckName, CozmoC2Settings.DockingBroughtBack);
        Assert.False(CozmoC2Settings.McpStartup.Without(["dock-axis-check"]).DockAxisCheck);
    }

    [Fact]
    public void TheNearTurnSwitchIsNamedOnAtStartupAndOffInBaseline()
    {
        Assert.False(CozmoC2Settings.Baseline.DockNearTurn);
        Assert.True(CozmoC2Settings.McpDefaults.DockNearTurn);
        Assert.True(CozmoC2Settings.McpStartup.DockNearTurn);
        Assert.DoesNotContain(CozmoC2Settings.DockNearTurnName, CozmoC2Settings.StockResetOff);
        Assert.Contains(CozmoC2Settings.DockNearTurnName, CozmoC2Settings.DockingBroughtBack);
        Assert.False(CozmoC2Settings.McpStartup.Without(["dock-near-turn"]).DockNearTurn);
    }
}
