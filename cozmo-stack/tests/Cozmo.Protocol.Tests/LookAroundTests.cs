using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class LookAroundTests
{
    [Theory]
    [InlineData(4,true,false)]
    [InlineData(6,false,false)]
    [InlineData(8,true,false)]
    [InlineData(4,true,true)]
    public async Task NativeScanReturnsDistinctStampedImagesAndStopsForCliff(int headings,bool returnToStart,bool cliff)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.X=30;f.Y=-20;f.Yaw=.25f;f.Head=.1f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var clock=new BridgeEventPushTests.EventClock();
        using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        await using var client=new McpServerTests.Client(bridge);
        await client.Initialize();
        object args=headings==6 ? new { headings,returnToStart } : new { headings,headRadians=-.15f,returnToStart };
        int call=await client.Send("tools/call",new {name="look-around",arguments=args});
        var pending=client.Receive(call);
        var turns=new HashSet<uint>();
        var completed=new System.Collections.Concurrent.ConcurrentQueue<RobotCompletedAction>();
        f.Robot.ActionList.RegisterActionEndedCallback(completed.Enqueue);
        bool stopped=false;
        uint id=1000;
        for(int tick=0;tick<180&&!pending.IsCompleted;tick++)
        {
            if(f.Robot.ActionList.GetCurrentAction() is NativeTurnInPlaceRunner turn)
            {
                turns.Add(turn.Tag);
                if(cliff&&!stopped)
                {
                    // The first heading has been captured, and the next native
                    // turn has been admitted. Deliver the native D4 recipients.
                    f.Rig.Data(new RobotStopped {Field0=1});
                    f.Rig.Data(new CliffEvent{Timestamp=f.Robot.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});
                    f.Rig.Tick();stopped=true;
                }
            }
            f.Motors(stopped?RobotStatusFlag.CliffDetected:0);
            f.Image(id++);
            clock.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(10);
        }
        var reply=(await pending.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("result");
        Assert.False(reply.GetProperty("isError").GetBoolean());
        var data=reply.GetProperty("structuredContent");
        var images=data.GetProperty("images").EnumerateArray().ToArray();
        int expected=cliff?1:headings;
        Assert.Equal(expected,images.Length);
        Assert.Equal(expected,data.GetProperty("capturedHeadings").GetInt32());
        Assert.Equal(expected,images.Select(i=>i.GetProperty("imageId").GetUInt32()).Distinct().Count());
        Assert.Equal(expected+1,reply.GetProperty("content").GetArrayLength());
        double start=data.GetProperty("startHeadingRad").GetDouble();
        for(int i=0;i<images.Length;i++)
        {
            var image=images[i];
            Assert.Equal(i+1,image.GetProperty("contentIndex").GetInt32());
            Assert.Equal("image/png",reply.GetProperty("content")[i+1].GetProperty("mimeType").GetString());
            Assert.Equal(.25,start,3);
            double heading=image.GetProperty("worldHeadingRad").GetDouble();
            Assert.InRange(Math.Abs(Radians.Rescale((float)(heading-start-Math.Tau*i/headings))),0,TurnInPlaceAction.MinToleranceRad+.001);
            Assert.InRange(Math.Abs(Radians.Rescale((float)(image.GetProperty("relativeHeadingRad").GetDouble()-Math.Tau*i/headings))),0,TurnInPlaceAction.MinToleranceRad+.001);
            Assert.Equal(headings==6?.1:-.15,image.GetProperty("headAngleRad").GetDouble(),2);
            Assert.Equal(30,image.GetProperty("robotPose").GetProperty("xMm").GetDouble(),2);
            Assert.Equal(-20,image.GetProperty("robotPose").GetProperty("yMm").GetDouble(),2);
            Assert.Equal(f.Robot.CurrentOriginId,image.GetProperty("robotPose").GetProperty("originId").GetUInt32());
        }
        if(cliff)
        {
            Assert.True(stopped);
            Assert.Equal("interrupted",data.GetProperty("status").GetString());
            Assert.Contains("cliff",data.GetProperty("stopReason").GetString()!);
            Assert.False(data.GetProperty("returnedToStart").GetBoolean());
            Assert.Single(turns); // the nonzero first turn following start settle
            Assert.Single(completed.Where(c=>c.ActionType==0x28&&c.Result==0&&c.Tag<=1_000_000));
            return;
        }
        Assert.Equal("completed",data.GetProperty("status").GetString());
        Assert.Equal(returnToStart,data.GetProperty("returnedToStart").GetBoolean());
        // The zero-angle start turn can complete within one tick, so use
        // the native action completion stream, not sampling CurrentAction.
        Assert.Equal(headings+(returnToStart?1:0),completed.Count(c=>c.ActionType==0x28&&c.Result==0&&c.Tag<=1_000_000));
        if(returnToStart)Assert.InRange(Math.Abs(Radians.Rescale(f.Yaw-(float)start)),0,TurnInPlaceAction.MinToleranceRad+.001);
        // The first frame's exposure can leave native history during a scan.
        // Every returned ID gets its full 60 s delivery window, including first.
        for(int i=0;i<80;i++)f.Motors();
        // The Client receipt can complete a scheduling tick after the scan
        // metadata is assembled. Stay several seconds inside the 60 s edge.
        clock.Advance(TimeSpan.FromSeconds(55));
        uint firstId=images[0].GetProperty("imageId").GetUInt32();
        var floor=await BridgeCommandTests.Invoke(bridge,"ground-distance",$"{{\"imageId\":{firstId},\"x\":160,\"y\":230}}");
        Assert.Equal("confirmed",floor.GetProperty("status").GetString());
        foreach(var image in images)
        {
            uint imageId=image.GetProperty("imageId").GetUInt32();
            using var cancel=new CancellationTokenSource();
            var point=BridgeCommandTests.Invoke(bridge,"turn-toward-image-point",$"{{\"imageId\":{imageId},\"x\":160}}",cancel.Token);
            if(f.Robot.ActionList.GetCurrentAction() is not NativeTurnInPlaceRunner)
                Assert.Fail((await point.WaitAsync(TimeSpan.FromSeconds(3))).GetRawText());
            var turn=Assert.IsType<NativeTurnInPlaceRunner>(f.Robot.ActionList.GetCurrentAction());
            Assert.Equal(image.GetProperty("worldHeadingRad").GetDouble(),turn.Parameters.Angle0x88,4);
            cancel.Cancel();f.Rig.Tick();
            Assert.True((await point.WaitAsync(TimeSpan.FromSeconds(3))).GetProperty("admitted").GetBoolean());
        }
    }
}
