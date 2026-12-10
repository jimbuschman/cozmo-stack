using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Robot;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

// EXPLORE-STOCK-1: explore runs Cozmo's own Hiking activity (shipped
// activities/freeplay/hiking.json) and restores the Freeplay setting.
[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ExploreHikingTests
{
    private static Fixture Create(CozmoC2Settings c2)=>new(preloadAnimations:true,pumpAnimations:true,
        sourceNvEmpty:true,keepNeedsFull:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=c2});

    [Fact]
    public async Task ExploreRunsShippedHikingThenRestoresFreeplayOff()
    {
        using var f=Create(CozmoC2Settings.Baseline with {ActivityRequest=true,ExploreHiking=true});
        f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Assert.NotEqual(true,f.Rig.Robot.GetFreeplayObservation()?.Enabled);
        var pending=BridgeCommandTests.Invoke(bridge,"explore",JsonSerializer.Serialize(new{maxSeconds=1}));
        bool hiking=false;
        for(int i=0;i<400&&!pending.IsCompleted;i++)
        {
            f.Motors();
            if(f.Runtime.FreeplayObserver.Current?.Id=="Hiking")hiking=true;
            await Task.Delay(10);
        }
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("confirmed",result.GetProperty("status").GetString());
        var report=result.GetProperty("report");
        Assert.Equal(CozmoC2Settings.ExploreHikingName,report.GetProperty("mode").GetString());
        Assert.Equal("time limit reached",report.GetProperty("stopReason").GetString());
        Assert.True(hiking,"the native picker never selected the shipped Hiking activity");
        Assert.False(report.GetProperty("freeplayRestoredTo").GetBoolean());
        for(int i=0;i<4;i++)f.Motors();
        Assert.NotEqual(true,f.Rig.Robot.GetFreeplayObservation()?.Active);
    }

    [Fact]
    public async Task BaselineRefusesExplore()
    {
        using var f=Create(CozmoC2Settings.Baseline with {ActivityRequest=true});
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var result=await BridgeCommandTests.Invoke(bridge,"explore","{}");
        Assert.Equal("not-admitted",result.GetProperty("status").GetString());
        Assert.Contains("explore-hiking",result.GetProperty("detail").GetString());
    }

    [Fact]
    public void McpStartupHasExploreHikingAndNotTheRetiredFrontierLegs()
    {
        Assert.True(CozmoC2Settings.McpStartup.ExploreHiking);
        Assert.False(CozmoC2Settings.McpStartup.MapExplore);
        Assert.False(CozmoC2Settings.Baseline.ExploreHiking);
    }
}
