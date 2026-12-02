using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2CrossObstacleTests
{
    [Fact]
    public async Task BaselineRefusesCrossing()
    {
        Assert.DoesNotContain(CozmoC2Settings.CrossObstacleName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.CrossObstacleName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var result=await BridgeCommandTests.Invoke(bridge,"cross-obstacle","""{"headingRadians":0,"distanceMm":100}""");
        Assert.Equal("not-admitted",result.GetProperty("status").GetString());
        Assert.True(f.Robot.BehaviorManagerOwner!.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
    }

    [Theory]
    [InlineData("straight")]
    [InlineData("cliff")]
    [InlineData("twist")]
    [InlineData("stall")]
    public async Task CrossingScopedLockAndBoundedRecovery(string outcome)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new CozmoC2Settings{CrossObstacle=true}});
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var manager=f.Robot.BehaviorManagerOwner!;
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int mark=f.Rig.Mark();
        var task=BridgeCommandTests.Invoke(bridge,"cross-obstacle","""{"headingRadians":0,"distanceMm":100}""",cancel.Token);
        for(int i=0;i<120&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any()&&!task.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        Assert.False(task.IsCompleted,task.IsCompletedSuccessfully?task.Result.GetRawText():"crossing ended early");
        var path=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        var drive=Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal(80,drive.DistanceMm);Assert.Equal(30,drive.SpeedMmps);
        Assert.False(manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp));
        f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});
        if(outcome=="cliff")
        {
            f.Rig.Data(new RobotStopped{Field0=1});f.Rig.Data(new CliffEvent{Timestamp=f.Robot.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});f.Rig.Tick();
        }
        else
        {
            if(outcome!="stall")f.X+=80;if(outcome=="twist")f.Yaw+=.4f;
            f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
        }
        if(outcome is "twist" or "stall")
        {
            for(int i=0;i<120&&f.Rig.SentSince(mark).OfType<ExecutePath>().Count()<2&&!task.IsCompleted;i++){f.Motors();await Task.Delay(5);}
            var reverse=Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
            Assert.Equal(-40,reverse.DistanceMm);
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
            var retreat=f.Rig.SentSince(mark).OfType<ExecutePath>().Last();
            f.Rig.Data(new PathFollowingEvent{EventId=retreat.EventId,EventType=(byte)PathEventType.Started});
            f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=retreat.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
        }
        for(int i=0;i<120&&!task.IsCompleted;i++){f.Motors(outcome=="cliff"?RobotStatusFlag.CliffDetected:0);await Task.Delay(5);}
        var reply=await task.WaitAsync(TimeSpan.FromSeconds(5));var report=reply.GetProperty("report");
        Assert.Equal(outcome=="straight",report.GetProperty("success").GetBoolean());
        if(outcome is "twist" or "stall"){Assert.Contains(outcome=="twist"?"twisted":"stalled",report.GetProperty("reason").GetString());Assert.True(report.GetProperty("backedOff").GetBoolean());}
        else if(outcome=="straight")Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        // A real native cliff reaction can queue its own backup (CliffPickupBehaviors.cs).
        // Assert the crossing skill did not initiate a back-off rather than forbidding that native path.
        else Assert.Equal(System.Text.Json.JsonValueKind.Null,report.GetProperty("reverseDistanceMm").ValueKind);
        Assert.DoesNotContain(manager.GetReactionLocks(),l=>l.Id.StartsWith(CozmoC2Settings.CrossObstacleName+":",StringComparison.Ordinal));
        if(outcome!="cliff")
        {
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
            Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
        }
        else {Assert.Contains("cliff",report.GetProperty("reason").GetString());Assert.True(drive.DestructionObserved);}
    }
}
