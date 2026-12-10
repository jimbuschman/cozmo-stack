using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class C2DockTurnScaleTests
{
    // Robot session 2026-12-09: calibrate-heading measured 740.8 deg of physical turn for 720.7 deg of gyro turn.
    private const double Factor=740.8128617350352/720.747045110281;

    [Theory]
    [InlineData(0.0,179.0)]
    [InlineData(10.0,-170.5)]
    [InlineData(-178.0,3.0)]
    [InlineData(95.0,-80.0)]
    public void GyroTurnTimesFactorIsThePhysicalTurn(double currentDeg,double targetDeg)
    {
        float current=(float)(currentDeg*Math.PI/180), target=(float)(targetDeg*Math.PI/180);
        float gyroTarget=EngineRobot.C2ScaledDockTurn(current,target,Factor);
        double gyroTurn=Radians.Rescale(gyroTarget-current);
        double physicalTurn=Radians.Rescale(target-current);
        Assert.Equal(physicalTurn,gyroTurn*Factor,4);
        Assert.True(Math.Abs(gyroTurn)<Math.Abs(physicalTurn));
    }

    [Fact]
    public void FactorOneLeavesTheTurnUnchanged()
    {
        float gyroTarget=EngineRobot.C2ScaledDockTurn(0.3f,-2.9f,1);
        Assert.Equal(-2.9f,gyroTarget,5);
    }

    [Fact]
    public void OnInMcpDefaultsAndAtStartupOffInBaseline()
    {
        Assert.False(CozmoC2Settings.Baseline.DockTurnScale);
        Assert.True(CozmoC2Settings.McpDefaults.DockTurnScale);
        Assert.True(CozmoC2Settings.McpStartup.DockTurnScale);
        Assert.False(CozmoC2Settings.McpStartup.Without(["dock-turn-scale"]).DockTurnScale);
    }
}
