using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class GroundDistanceTests
{
    [Fact]
    public void KnownCalibratedOpticalGeometryIntersectsFloorAndRefusesHorizonOrRange()
    {
        var cal=CameraCalibration.Nominal();
        double s=Math.Sqrt(.5);
        using var down=new Pose3d(new Mat3(0,-s,s,-1,0,0,0,-s,-s),new Vec3(10,0,40));
        var (projection,failure)=CozmoBridge.ProjectGroundPixel(cal,down.Translation,down.Quaternion,Vec3.Zero,0,160,120);
        Assert.Null(failure);Assert.NotNull(projection);
        Assert.Equal(50,projection.Point.X,3);Assert.Equal(0,projection.Point.Y,3);
        Assert.Equal(50,projection.ExposureDistanceMm,3);Assert.Equal(0,projection.ExposureBearingRad,3);
        Assert.InRange(projection.OnePixelUncertaintyMm!.Value,0.1,0.4);
        var right=CozmoBridge.ProjectGroundPixel(cal,down.Translation,down.Quaternion,Vec3.Zero,0,189,120).Projection!;
        Assert.Equal(-4*Math.Sqrt(2),right.Point.Y,3);
        Assert.Equal(Math.Atan2(-4*Math.Sqrt(2),50),right.ExposureBearingRad,4);
        using var horizontal=new Pose3d(new Mat3(0,0,1,-1,0,0,0,-1,0),new Vec3(10,0,40));
        Assert.Contains("horizon",CozmoBridge.ProjectGroundPixel(cal,horizontal.Translation,horizontal.Quaternion,Vec3.Zero,0,160,119).Failure!);
        Assert.Contains("range",CozmoBridge.ProjectGroundPixel(cal,horizontal.Translation,horizontal.Quaternion,Vec3.Zero,0,160,121).Failure!);
    }

    [Theory]
    [InlineData(50,false,.15f,null,false)]
    [InlineData(300,true,.15f,null,false)]
    [InlineData(20,false,.03f,null,false)]
    [InlineData(20,false,.03f,75f,false)]
    [InlineData(50,false,.15f,null,true)]
    public async Task ReturnedCameraPoseTracksGroundAndStopShortQueuesCorrectNativeDistance(float margin,bool alreadyClose,float headDown,float? extraCap,bool cliff)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Head=-headDown;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var clock=new BridgeEventPushTests.EventClock();
        using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        f.Image(700);
        Assert.Equal(700u,bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        var initial=await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""");
        Assert.Equal("confirmed",initial.GetProperty("status").GetString());
        var report=initial.GetProperty("report");
        // Independent flat-floor geometry: native neck (−13,0,49),
        // camera (17.52,0,−8), optical downward 4deg, head −0.15 rad.
        double tilt=headDown,camX=-13+17.52*Math.Cos(tilt)-8*Math.Sin(tilt);
        double camZ=49-17.52*Math.Sin(tilt)-8*Math.Cos(tilt);
        double expectedX=camX+camZ/Math.Tan(tilt+4*Math.PI/180);
        Assert.InRange(report.GetProperty("distanceMm").GetDouble(),expectedX-.25,expectedX+.25);
        Assert.InRange(Math.Abs(report.GetProperty("bearingRad").GetDouble()),0,.001);
        var horizon=await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":0}""");
        Assert.Contains("horizon",horizon.GetProperty("detail").GetString()!);
        // An image may be held while the robot moves and the 3 s native
        // history is culled. Keep the immutable world point and compute the
        // current distance and bearing, rather than replaying the old ray.
        f.X=30;f.Y=10;f.Yaw=.25f;
        for(int i=0;i<80;i++)f.Motors();
        clock.Advance(TimeSpan.FromSeconds(10));
        var moved=await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""");
        var movedReport=moved.GetProperty("report");
        Assert.Equal(report.GetProperty("imageDistanceMm").GetDouble(),movedReport.GetProperty("imageDistanceMm").GetDouble(),5);
        double wx=report.GetProperty("worldPoint").GetProperty("xMm").GetDouble(),wy=report.GetProperty("worldPoint").GetProperty("yMm").GetDouble();
        double range=Math.Sqrt((wx-30)*(wx-30)+(wy-10)*(wy-10));
        double heading=Math.Atan2(wy-10,wx-30);
        Assert.Equal(range,movedReport.GetProperty("distanceMm").GetDouble(),4);
        Assert.Equal(heading-.25,movedReport.GetProperty("bearingRad").GetDouble(),4);
        using var cancel=new CancellationTokenSource();
        int mark=f.Rig.Mark();
        var json=JsonSerializer.Serialize(extraCap.HasValue
            ? (object)new {imageId=700,x=160,y=120,stopShortMm=margin,distanceMm=extraCap.Value}
            : new {imageId=700,x=160,y=120,stopShortMm=margin});
        var approach=BridgeCommandTests.Invoke(bridge,"approach-image-point",json,cancel.Token);
        if(alreadyClose)
        {
            var result=await approach;
            Assert.Equal("confirmed",result.GetProperty("status").GetString());
            Assert.True(result.GetProperty("report").GetProperty("withinStopShortMargin").GetBoolean());
            Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
            Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
            return;
        }
        var turn=Assert.IsType<NativeTurnInPlaceRunner>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal(heading,turn.Parameters.Angle0x88,4);
        for(int i=0;i<100&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any()&&!approach.IsCompleted;i++)
        {f.Motors();await Task.Delay(5);}
        var path=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        var drive=Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
        double cap=CozmoBridge.ApproachMaximumDistanceMm;
        double expectedDistance=Math.Min(extraCap??cap,Math.Min(cap,range-margin));
        Assert.Equal(expectedDistance,drive.DistanceMm,3);
        f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});
        if(cliff)
        {
            f.Rig.Data(new RobotStopped {Field0=1});
            f.Rig.Data(new CliffEvent{Timestamp=f.Robot.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});
            f.Rig.Tick();
            for(uint frame=701;frame<730&&!approach.IsCompleted;frame++)
            {f.Motors(RobotStatusFlag.CliffDetected);f.Image(frame);await Task.Delay(10);}
            var stopped=await approach.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Contains("cliff",stopped.GetProperty("report").GetProperty("stopReason").GetString()!);
            Assert.NotEqual(0u,stopped.GetProperty("engineResult").GetUInt32());
            // The native cliff reaction may itself retreat. The host's
            // approach must end, not suppress that safety path.
            Assert.True(drive.DestructionObserved);
            Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>().Where(p=>p.EventId==path.EventId));
            return;
        }
        f.X+=(float)(expectedDistance*Math.Cos(heading));f.Y+=(float)(expectedDistance*Math.Sin(heading));f.Motors();
        f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
        for(uint id=701;id<730&&!approach.IsCompleted;id++){f.Motors();f.Image(id);await Task.Delay(10);}
        var reply=await approach.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(0u,reply.GetProperty("engineResult").GetUInt32());
        Assert.Equal(expectedDistance,reply.GetProperty("report").GetProperty("commandedDistanceMm").GetDouble(),3);
    }
}
