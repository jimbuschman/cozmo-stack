using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;
using Client=Cozmo.Protocol.Tests.McpServerTests.Client;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2UnstickTests
{
    private static CozmoEngineOptions Options(bool enabled)=>new()
    {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new CozmoC2Settings{CrossObstacle=enabled}};

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossingWithoutAnEligibleDriveDoesNotMove(bool enabled)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(enabled));
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        int mark=f.Rig.Mark();var result=await bridge.Unstick(.25f,null,null,60,false,CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains(enabled?"no recent eligible":"disabled",result.Metadata.GetProperty("reason").GetString());
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
    }

    // 2026-12-23: nosed into a corner, he asked to back out, was refused, and drove forward into it again.
    [Theory]
    [InlineData(false,0,-40)]
    [InlineData(true,0,-40)]
    [InlineData(false,70,-40)]    // bumped going forward, then the startle moved him 30 mm
    [InlineData(false,-70,40)]    // bumped in reverse: away from it is forwards
    public async Task PlainBackingOutAlwaysWorks(bool enabled,int failedDrive,double expected)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(enabled));
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int mark=f.Rig.Mark();
        if(failedDrive!=0)
        {
            var stalled=BridgeCommandTests.Invoke(bridge,"drive-straight",$$"""{"distanceMm":{{failedDrive}},"speedMmps":30,"shouldPlayAnimation":false}""",cancel.Token);
            for(int tick=0;tick<120&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any();tick++){f.Motors();await Task.Delay(5);}
            var initial=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
            f.Rig.Data(new PathFollowingEvent{EventId=initial.EventId,EventType=(byte)PathEventType.Started});f.Rig.Tick();
            f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=initial.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
            for(int tick=0;tick<90&&!stalled.IsCompleted;tick++){f.Motors();await Task.Delay(5);}
            await stalled.WaitAsync(TimeSpan.FromSeconds(5));
            f.X+=30;f.Motors();
        }
        mark=f.Rig.Mark();
        var pending=bridge.Unstick(null,null,null,60,false,cancel.Token);
        var movements=new List<double>();int seen=0;uint image=2000;
        for(int tick=0;tick<520&&!pending.IsCompleted;tick++)
        {
            var paths=f.Rig.SentSince(mark).OfType<ExecutePath>().ToArray();
            if(paths.Length>seen)
            {
                var path=paths[^1];seen=paths.Length;
                var runner=Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
                movements.Add(runner.DistanceMm);
                f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});f.Rig.Tick();
                f.X+=(float)(runner.DistanceMm*Math.Cos(f.Yaw));f.Y+=(float)(runner.DistanceMm*Math.Sin(f.Yaw));
                f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
            }
            f.Motors();f.Image(image++);await Task.Delay(7);
        }
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError,result.Metadata.GetRawText());
        Assert.Equal(new[]{expected},movements);
        Assert.Single(result.Images);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task StalledDriveRetreatsAndInspectsThenRetriesAtMostTwice(bool alwaysStall,bool retreatStall)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true));
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var manager=f.Robot.BehaviorManagerOwner!;
        int mark=f.Rig.Mark();
        var stalled=BridgeCommandTests.Invoke(bridge,"drive-straight","""{"distanceMm":70,"speedMmps":30,"shouldPlayAnimation":false}""",cancel.Token);
        for(int tick=0;tick<120&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any();tick++){f.Motors();await Task.Delay(5);}
        var initial=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        f.Rig.Data(new PathFollowingEvent{EventId=initial.EventId,EventType=(byte)PathEventType.Started});f.Rig.Tick();
        // Robot reports completion but its measured forward pose never advanced.
        f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=initial.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
        for(int tick=0;tick<90&&!stalled.IsCompleted;tick++){f.Motors();await Task.Delay(5);}
        Assert.Equal(0u,(await stalled.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("engineResult").GetUInt32());

        await using var client=new Client(bridge);await client.Initialize();
        mark=f.Rig.Mark();
        int call=await client.Send("tools/call",new {name="unstick",arguments=new {headingRadians=.25f,distanceMm=60,detail=true}});
        var pending=client.Receive(call);
        var movements=new List<double>();int seen=0;uint image=2000;
        for(int tick=0;tick<520&&!pending.IsCompleted;tick++)
        {
            var paths=f.Rig.SentSince(mark).OfType<ExecutePath>().ToArray();
            if(paths.Length>seen)
            {
                var path=paths[^1];seen=paths.Length;
                var runner=Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
                movements.Add(runner.DistanceMm);
                Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
                Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp));
                Assert.Equal(runner.DistanceMm<0,manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
                f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});f.Rig.Tick();
                if(!retreatStall&&(runner.DistanceMm<0||!alwaysStall))
                {f.X+=(float)(runner.DistanceMm*Math.Cos(f.Yaw));f.Y+=(float)(runner.DistanceMm*Math.Sin(f.Yaw));}
                f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
            }
            f.Motors();f.Image(image++);await Task.Delay(7);
        }
        var reply=(await pending.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("result");
        var data=reply.GetProperty("structuredContent");
        var firstDrive=f.Rig.SentSince(mark).ToList().FindIndex(m=>m is ExecutePath);
        var firstLift=f.Rig.SentSince(mark).ToList().FindIndex(m=>m is SetLiftHeight lift&&lift.HeightMm==CozmoMotion.MaxLiftHeightMm);
        Assert.True(firstLift>=0&&firstLift<firstDrive);
        if(retreatStall)
        {
            Assert.False(data.GetProperty("success").GetBoolean());
            Assert.Contains("reverse stalled",data.GetProperty("reason").GetString());
            Assert.Equal(new double[]{-40},movements);
            Assert.Empty(data.GetProperty("imageIds").EnumerateArray());
            return;
        }
        Assert.True(data.GetProperty("success").GetBoolean()==!alwaysStall,data.GetRawText());
        Assert.Equal(alwaysStall?2:1,data.GetProperty("attempts").GetArrayLength());
        Assert.Equal(alwaysStall?2:1,data.GetProperty("imageIds").GetArrayLength());
        Assert.Equal(alwaysStall?3:2,reply.GetProperty("content").GetArrayLength());
        Assert.Equal(alwaysStall?new double[]{-40,60,-40,-40,60,-40}:new double[]{-40,60},movements);
        Assert.Equal(.25f,f.Yaw,3);
        Assert.Equal(CozmoBridge.UnstickLowHeadRadians,f.Head,3);
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.UnexpectedMovement));
        Assert.DoesNotContain(manager.GetReactionLocks(),l=>l.Id.StartsWith(CozmoC2Settings.CrossObstacleName+":",StringComparison.Ordinal));
        Assert.True((await bridge.Unstick(.25f,null,null,60,false,cancel.Token)).IsError);
    }
}
