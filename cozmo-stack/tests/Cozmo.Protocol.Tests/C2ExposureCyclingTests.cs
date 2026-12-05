using System.Collections.Concurrent;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ExposureCyclingTests
{
    private static Fixture Create(bool enabled)=>new(sourceNvEmpty:true,keepNeedsFull:true,preloadAnimations:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {ExposureMarkers=enabled}});

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeModeSevenCadenceAndManualDisable(bool enabled)
    {
        using var f=Create(enabled);
        var camera=f.Rig.Robot.CameraSettings;var vision=f.M.Vision;
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Motors();f.Motors();
        Assert.Equal(0u,vision.SetAutoExposureParams(2,115,.5f,.8f));
        vision.ModeEnableMask=1<<7;
        var schedule=AllVisionModesSchedule.InitDefaultSchedules();
        schedule.Set(7,new VisionModeSchedule(Enumerable.Range(0,15).Select(i=>i==0)));
        vision.Schedules=schedule;
        var logs=new ConcurrentQueue<string>();
        f.Rig.Engine.StackLogLine+=line=>{if(line.StartsWith(CozmoC2Settings.ExposureMarkersName+": cycle"))logs.Enqueue(line);};
        using var scope=camera.BeginC2Exposure(f.Robot);
        // 0x006B55E4..0x006B5600 gates the quality calculation; only
        // first/16th frames are scheduled, irrespective of C2's own state.
        for(uint i=1;i<=16;i++)
        {
            f.Motors();
            var stamp=f.Robot.StoredState!.Timestamp;
            f.Rig.Data(new ImageImuData{ImageId=1000+i,Line2Number=239});f.Rig.Tick();
            f.Rig.CameraGrayFrame(1000+i,stamp,Enumerable.Repeat((byte)100,320*240).ToArray());
            vision.WaitForProcessorIdle();f.Rig.Engine.VisionUpdateAllResultsFailed!();
            Assert.Equal(i==1||i==16,vision.LastResult!.ImageQuality.HasValue);
        }
        Assert.Equal(enabled?2:0,logs.Count);
        if(enabled){Assert.Contains("target=115",logs.First());Assert.Contains("target=70",logs.Last());}
        camera.EnableAutoExposure(false);
        f.Rig.Tick();
        // Even if a source-quality mode request is still present, C2 is off
        // for manual exposure. No additional cycle step or hold is emitted.
        vision.ModeEnableMask=1<<7;vision.Schedules=AllVisionModesSchedule.InitDefaultSchedules();
        f.Motors();
        f.Rig.CameraGrayFrame(1020,f.Robot.StoredState!.Timestamp,Enumerable.Repeat((byte)100,320*240).ToArray());
        vision.WaitForProcessorIdle();f.Rig.Engine.VisionUpdateAllResultsFailed!();
        Assert.Equal(enabled?2:0,logs.Count);
    }

    [Fact]
    public async Task MountCriticalLeaseEndsOnNativeBadObjectAndNestedScopesStayIndependent()
    {
        using var f=Create(true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        var camera=f.Rig.Robot.CameraSettings;var owner=f.Robot;
        Assert.Equal((false,false),camera.C2ExposureScope(owner));
        using(var scan=camera.BeginC2Exposure(owner))
        {
            Assert.Equal((true,false),camera.C2ExposureScope(owner));
            using(var dock=camera.BeginC2Exposure(owner,docking:true))
                Assert.Equal((true,true),camera.C2ExposureScope(owner));
            Assert.Equal((true,false),camera.C2ExposureScope(owner));
        }
        Assert.Equal((false,false),camera.C2ExposureScope(owner));
        var pending=f.Rig.Robot.Motion.QueueAiMountChargerAsync(123456);
        Assert.Equal((true,true),camera.C2ExposureScope(owner));
        f.Rig.Tick();
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal((uint)ActionResult.BadObject,result.EngineResult);
        Assert.Equal((false,false),camera.C2ExposureScope(owner));
    }
}
