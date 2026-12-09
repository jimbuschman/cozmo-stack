using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Protocol;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ExploreLowHeadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockExploreRequestsNativeScanBeforeAnyTranslation(bool floor)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,
            engineOptions:new CozmoEngineOptions { ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
                C2=CozmoC2Settings.McpStartup with { ExploreFloor=floor } });
        using var bridge=new CozmoBridge(f.Rig.Robot);
        using var cancel=new CancellationTokenSource();
        var pending=BridgeCommandTests.Invoke(bridge,"explore","""{"maxSeconds":30}""",cancel.Token);
        var manager=f.Robot.BehaviorManagerOwner!;
        var scan=Assert.IsType<NativeSparksLookInPlace>(f.Runtime.Bound["Hiking_LookInPlace360"]);
        for(int i=0;i<200&&!manager.IsRunning(scan)&&!pending.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        Assert.True(manager.IsRunning(scan));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp));
        cancel.Cancel();
        for(int i=0;i<100&&!pending.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(3));
        var report=result.GetProperty("report");
        Assert.Equal(floor,report.GetProperty("floorConfirmed").GetBoolean());
        Assert.Equal(0,report.GetProperty("legsAttempted").GetInt32());
        Assert.False(manager.IsRunning(scan));
    }

    [Fact]
    public void RetiredFrontierCannotOptIntoStockOrFloor()
    {
        var settings=CozmoC2Settings.Baseline with { MapExplore=true };
        Assert.False(settings.ExploreStock);
        Assert.False(settings.ExploreFloor);
        Assert.True(CozmoC2Settings.McpStartup.ExploreStock);
        Assert.False(CozmoC2Settings.McpStartup.ExploreFloor);
    }
    [Fact]
    public async Task FloorOptInQueuesTheNativeParallelPreparationThenDriveAndRevokesOnPickup()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.McpStartup with { ExploreFloor=true } });
        Assert.True(f.Robot.C2ExploreFloorConfirmed);
        using var cancel=new CancellationTokenSource();
        var task=f.Rig.Robot.Motion.QueueAiStockRoamAsync(120,0,0,cancel.Token);
        try
        {
            var compound=Assert.IsType<Cozmo.Robot.Manipulation.NativeStockRoamingRunner>(f.Robot.ActionList.GetCurrentAction());
            Assert.Equal(2,compound.Children.Count);
            var preparation=Assert.IsType<CompoundActionParallel>(compound.Children[0]);
            Assert.Equal(2,preparation.Children.Count);
            var drive=Assert.IsType<Cozmo.Robot.Manipulation.DriveToPoseAction>(compound.Children[1]);
            Assert.False(drive.LowersHead);Assert.False(drive.UsesManualSpeed);
            Assert.Equal(10d,drive.DistanceToleranceMm);
            Assert.Equal(120d,Assert.Single(drive.Goals!).Translation.X);
            f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.OnTreads,OffTreadsState.InAir);
            Assert.False(f.Robot.C2ExploreFloorConfirmed);
            cancel.Cancel();f.Rig.Tick();
            var result=await task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(result.Admitted);Assert.NotEqual(0u,result.EngineResult);
            Assert.False((await f.Rig.Robot.Motion.QueueAiStockRoamAsync(120,0,0,CancellationToken.None)).Admitted);
            Assert.False(f.Rig.Engine.ClaimExploreFloor()); // a replacement cannot inherit startup assertion
        }
        finally { f.Robot.ActionList.Clear(); }
    }
}
