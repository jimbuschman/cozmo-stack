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
        Assert.False(CozmoC2Settings.McpStartup.DockAxisCheck);
        Assert.Contains(CozmoC2Settings.DockAxisCheckName, CozmoC2Settings.StockResetOff);
        Assert.Contains("C2:dock-axis-check", CozmoC2Settings.McpStartup.With(["dock-axis-check"]).ActiveExtensions);
    }

    [Fact]
    public void TheNearTurnSwitchIsNamedOffAtStartupAndInBaseline()
    {
        Assert.False(CozmoC2Settings.Baseline.DockNearTurn);
        Assert.True(CozmoC2Settings.McpDefaults.DockNearTurn);
        Assert.False(CozmoC2Settings.McpStartup.DockNearTurn);
        Assert.Contains(CozmoC2Settings.DockNearTurnName, CozmoC2Settings.StockResetOff);
        Assert.Contains("C2:dock-near-turn", CozmoC2Settings.McpStartup.With(["dock-near-turn"]).ActiveExtensions);
    }
}
