using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>cozmo-mcp --c2-off (operator, 2026-12-04): switch named extensions off and keep the rest.</summary>
public class C2SettingsWithoutTests
{
    [Fact]
    public void ChargerDockOffKeepsEveryOtherExtension()
    {
        var off = CozmoC2Settings.McpDefaults.Without(["charger-dock"]);
        Assert.False(off.ChargerDock);
        Assert.DoesNotContain(CozmoC2Settings.ChargerDockName, off.ActiveExtensions);
        Assert.Equal(CozmoC2Settings.McpDefaults.ActiveExtensions.Where(n => n != CozmoC2Settings.ChargerDockName),
                     off.ActiveExtensions);
        Assert.True(CozmoC2Settings.McpDefaults.ChargerDock, "the defaults are not changed");
    }

    [Fact]
    public void EveryLoggedNameCanBeSwitchedOff()
    {
        foreach (var name in CozmoC2Settings.McpDefaults.ActiveExtensions)
            Assert.DoesNotContain(name, CozmoC2Settings.McpDefaults.Without([name]).ActiveExtensions);
        Assert.Empty(CozmoC2Settings.McpDefaults.Without(CozmoC2Settings.McpDefaults.ActiveExtensions).ActiveExtensions);
    }

    [Fact]
    public void McpStartupIsTheStockResetAndEachExtensionComesBackAlone()
    {
        var start = CozmoC2Settings.McpStartup;
        foreach (var name in CozmoC2Settings.StockResetOff)
            Assert.DoesNotContain(name, start.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.TiltStopName, start.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.CliffHoldStillName, start.ActiveExtensions);
        Assert.Equal(CozmoC2Settings.McpDefaults.ActiveExtensions.Except(CozmoC2Settings.StockResetOff), start.ActiveExtensions);
        foreach (var name in CozmoC2Settings.DockingBroughtBack)
            Assert.Contains(name, start.ActiveExtensions);
        var withDock = start.With(["charger-localize"]);
        Assert.True(withDock.ChargerLocalize);
        Assert.Equal(start.ActiveExtensions.Count + 1, withDock.ActiveExtensions.Count);
        Assert.Throws<ArgumentException>(() => start.With(["charger-dok"]));
    }

    [Fact]
    public void UnknownNameIsRefused()
    {
        var ex = Assert.Throws<ArgumentException>(() => CozmoC2Settings.McpDefaults.Without(["charger-dok"]));
        Assert.Contains("C2:charger-dock", ex.Message);
    }
}
