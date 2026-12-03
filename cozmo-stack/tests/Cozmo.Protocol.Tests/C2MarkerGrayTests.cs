using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2MarkerGrayTests
{
    private static Fixture Create(bool enabled)=>new(sourceNvEmpty:true,keepNeedsFull:true,preloadAnimations:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {MarkerGray=enabled}});
    [Fact]
    public void NestedScopesRestoreOnlyAfterOuterEndsAndDoNotChangeExposureOrVisionModes()
    {
        using var f=Create(true);var camera=f.Rig.Robot.CameraSettings;
        camera.EnableColorImages(true);int mark=f.Rig.Mark();int modes=f.M.Vision.ModeEnableMask;
        var exp=camera.CurrentExposureMs;var gain=camera.CurrentGain;
        using(var outer=camera.BeginC2MarkerGray(f.Robot))
        {
            Assert.NotNull(outer);Assert.False(camera.ColorImagesEnabled);
            Assert.False(Assert.Single(f.Rig.SentSince(mark).OfType<EnableColorImages>()).Enable);
            using(var inner=camera.BeginC2MarkerGray(f.Robot)){Assert.NotNull(inner);}
            Assert.False(camera.ColorImagesEnabled);
            Assert.Single(f.Rig.SentSince(mark).OfType<EnableColorImages>());
        }
        Assert.True(camera.ColorImagesEnabled);
        Assert.Equal(new[]{false,true},f.Rig.SentSince(mark).OfType<EnableColorImages>().Select(p=>p.Enable));
        Assert.Equal(modes,f.M.Vision.ModeEnableMask);Assert.Equal(exp,camera.CurrentExposureMs);Assert.Equal(gain,camera.CurrentGain);
        Assert.DoesNotContain(f.Rig.SentSince(mark),p=>p is SetCameraParams or ImageRequest);
    }

    [Fact]
    public async Task MountFailureStillRestoresModeAndBaselineSendsNothing()
    {
        foreach(bool enabled in new[]{true,false})
        {
            using var f=Create(enabled);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
            var camera=f.Rig.Robot.CameraSettings;camera.EnableColorImages(true);int mark=f.Rig.Mark();
            var task=f.Rig.Robot.Motion.QueueAiMountChargerAsync(123456);
            if(enabled)Assert.False(camera.ColorImagesEnabled);
            f.Rig.Tick(); // 0x0052A292 compound admits even a missing object; next Update returns BadObject.
            var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(result.Admitted);Assert.Equal((uint)ActionResult.BadObject,result.EngineResult);
            Assert.True(camera.ColorImagesEnabled);
            Assert.Equal(enabled?new[]{false,true}:Array.Empty<bool>(),f.Rig.SentSince(mark).OfType<EnableColorImages>().Select(p=>p.Enable));
        }
        Assert.Contains(CozmoC2Settings.MarkerGrayName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.DoesNotContain(CozmoC2Settings.MarkerGrayName,CozmoC2Settings.Baseline.ActiveExtensions);
    }

    [Fact]
    public void ManualModeChangeAndOwnerRetirementNeverGetOverwritten()
    {
        using var f=Create(true);var camera=f.Rig.Robot.CameraSettings;
        camera.EnableColorImages(true);var mark=f.Rig.Mark();
        using(var scope=camera.BeginC2MarkerGray(f.Robot))camera.EnableColorImages(false);
        Assert.Equal(new[]{false,false},f.Rig.SentSince(mark).OfType<EnableColorImages>().Select(p=>p.Enable));
        camera.EnableColorImages(true);var original=f.Robot;var stale=camera.BeginC2MarkerGray(original);
        f.Rig.Port.TimedOut=true;f.Rig.Port.Raise(Cozmo.Transport.ReceiverMarker.OnDisconnected,M4ControlTests.Rig.RobotEp);f.Rig.Tick();
        mark=f.Rig.Mark();stale!.Dispose();
        Assert.Empty(f.Rig.SentSince(mark).OfType<EnableColorImages>());
    }
}
