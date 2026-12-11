using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Protocol;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class MarkObstacleTests
{
    [Fact]
    public async Task AThingHeSeesGoesOnHisMapAndTheGuardKeepsClearOfIt()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions
        {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {MapGuard=true}
        });
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Head=-.15f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var clock=new BridgeEventPushTests.EventClock();
        using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        f.Image(700);
        Assert.Equal(700u,bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        var floor=(await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""")).GetProperty("report");
        double ahead=floor.GetProperty("distanceMm").GetDouble();

        var marked=await BridgeCommandTests.Invoke(bridge,"mark-obstacle","""{"imageId":700,"x":160,"y":120}""");
        Assert.Equal("confirmed",marked.GetProperty("status").GetString());
        var report=marked.GetProperty("report");
        uint id=report.GetProperty("objectId").GetUInt32();
        var obstacle=Assert.Single(f.Rig.Robot.LocalizationWorld.LocatedObjects,o=>o.ObjectId==id);
        Assert.Equal(ObjectType.CollisionObstacle,obstacle.Type);
        Assert.Equal(ahead+CozmoBridge.MarkObstacleDepthMm,report.GetProperty("xMm").GetDouble(),1);

        // the engine keeps it in the world model only (never the memory map); the guard reads it from there
        using var root=obstacle.Pose.GetWithRespectToRoot();
        var cells=CozmoBridge.CollisionObstacleCells(root.Translation.X,root.Translation.Y,root.AngleAroundZ);
        var hit=CozmoBridge.MapGuardFirstHit(cells,0,0,0,(float)(ahead+100));
        Assert.NotNull(hit);
        Assert.InRange(hit!.Value.AheadMm,ahead-15,ahead+15);
    }

    [Fact]
    public async Task WithoutTheMapGuardThereIsNothingToMark()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var refused=await BridgeCommandTests.Invoke(bridge,"mark-obstacle","""{"imageId":1,"x":160,"y":120}""");
        Assert.Equal("not-admitted",refused.GetProperty("status").GetString());
        Assert.Contains(CozmoC2Settings.MapGuardName,refused.GetProperty("detail").GetString()!);
    }
}
