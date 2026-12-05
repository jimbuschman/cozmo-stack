using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("ObjectID process statics")]
public sealed class C2CarryViewTests
{
    private static Fixture Create(bool enabled)
    {
        var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions
        {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {CarryGuard=enabled}
        });
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.M.Vision.World.SetPhysicalRobot(true);
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        f.Motors();
        return f;
    }

    [Fact]
    public void PhysicalLiftAt92LimitsUpperViewBut45ClearsFullHeadRange()
    {
        using var f=Create(true);
        var points=f.M.Vision.World.LiftOccluderPoints;
        var cal=CameraCalibration.Nominal();
        // Independent expected boundary: at 92 mm the lower occluder
        // corner meets the upper image ray at about 32.14 degrees
        // (neck (-13,0,49), rotated cam (17.52,0,-8), lift 66 mm).
        var high=C2CarryView.HighestClearHead(cal,points,92);
        Assert.NotNull(high);
        Assert.InRange(high.Value*180/MathF.PI,31.9f,32.4f);
        var low=C2CarryView.HighestClearHead(cal,points,C2CarryView.CarryHeightMm);
        Assert.Equal((float)HeadGeometry.MaxHeadAngleRad,low);
        var narrower=C2CarryView.HighestClearHead(cal with {FocalLengthY=400},points,92);
        Assert.True(narrower>high);
    }

    [Theory]
    [InlineData(true,true)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task DirectHeadUsesLiveHeightAndReportsClampOnlyForC2Carry(bool enabled,bool unmarked)
    {
        using var f=Create(enabled);using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Lift=RobotState.LiftAngleRadFromHeight(92);f.Motors();
        if(unmarked && enabled)Assert.True(f.Robot.SetC2CarryGuard(f.Rig.Robot,true,"lamp","test"));
        else f.Robot.CarryingOwner!.SetCarrying(7);
        int mark=f.Rig.Mark();
        var pending=BridgeCommandTests.Invoke(bridge,"head","""{"radians":0.75}""");
        for(int i=0;i<80&&!pending.IsCompleted;i++){f.Motors();await Task.Yield();}
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0u,result.GetProperty("engineResult").GetUInt32());
        var sent=Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadAngle>());
        if(enabled)
        {
            var report=result.GetProperty("report");Assert.True(report.GetProperty("clamped").GetBoolean());
            Assert.InRange(sent.AngleRad*180/MathF.PI,31.8f,32.5f);
            Assert.Equal(sent.AngleRad,report.GetProperty("appliedRadians").GetSingle());
            Assert.Equal("verified",result.GetProperty("outcome").GetProperty("physical").GetProperty("status").GetString());
            Assert.True(bridge.GetState().GetProperty("carryGuard").GetProperty("carrying").GetBoolean());
            if(!unmarked)Assert.False(f.Robot.C2CarryGuardActive);
        }
        else Assert.Equal(.75f,sent.AngleRad,4);
    }

    [Fact]
    public async Task ScanRequestedAboveLimitReportsClampAndReturnsImagesAtAppliedAngle()
    {
        using var f=Create(true);using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Lift=RobotState.LiftAngleRadFromHeight(92);f.Motors();
        Assert.True(f.Robot.SetC2CarryGuard(f.Rig.Robot,true,"lamp","test"));
        var pending=bridge.LookAround(4,.75f,false,CancellationToken.None,waitForStill:true);
        for(uint id=800;id<1040&&!pending.IsCompleted;id++){f.Motors();f.Image(id);await Task.Delay(5);}
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed",result.Metadata.GetProperty("status").GetString());
        var report=result.Metadata.GetProperty("carryView");
        Assert.True(report.GetProperty("clamped").GetBoolean());
        float applied=report.GetProperty("appliedRadians").GetSingle();
        Assert.InRange(applied*180/MathF.PI,31.8f,32.5f);
        Assert.Equal(4,result.Images.Length);
        foreach(var frame in result.Metadata.GetProperty("images").EnumerateArray())
            Assert.InRange(frame.GetProperty("headAngleRad").GetSingle(),applied-.005f,applied+.005f);
    }

    [Fact]
    public async Task DisabledHelperRefusesWithoutMotion()
    {
        using var f=Create(false);using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Robot.CarryingOwner!.SetCarrying(7);int mark=f.Rig.Mark();
        var result=await bridge.LookWhileCarrying(.5f,1,CancellationToken.None);
        Assert.True(result.IsError);Assert.Contains("disabled",result.Metadata.GetProperty("reason").GetString());
        Assert.Empty(f.Rig.SentSince(mark));
    }

    [Fact]
    public async Task KnownLoadHelperUsesRealGroundAndPickupRunners()
    {
        using var scene=new StackFirmwareScene(true,options:new CozmoEngineOptions
        {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {CarryGuard=true}
        });
        var f=scene.F;f.Rig.Robot.SetEnableFreeplayActivity(false);
        // The fixture's reaction masking is independent of this test;
        // keep the real cliff protection armed.
        Assert.True(f.Robot.BehaviorManagerOwner!.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.CliffDetected));
        f.X=200;scene.Motors();using var bridge=new CozmoBridge(f.Rig.Robot);
        var pending=bridge.LookWhileCarrying(.32f,1,CancellationToken.None);
        for(int i=0;i<180&&!pending.IsCompleted;i++){scene.Step();await Task.Delay(5);}
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError,result.Metadata.GetRawText()+"; "+string.Join(" | ",scene.Trace.TakeLast(20)));
        Assert.Single(result.Images);Assert.Equal(1,scene.Grounds);Assert.Equal(1,scene.Pickups);
        Assert.Equal(scene.Top,f.Robot.CarryingOwner!.CarriedObjectId);
        Assert.True(bridge.GetState().GetProperty("carryGuard").GetProperty("carrying").GetBoolean());
    }

    [Fact]
    public async Task DeclarationLowersHighLiftAndUnmarkedHelperReturnsFreshView()
    {
        using var f=Create(true);using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Lift=RobotState.LiftAngleRadFromHeight(92);f.Motors();
        int mark=f.Rig.Mark();
        var declaration=BridgeCommandTests.Invoke(bridge,"set-carrying","""{"enabled":true,"note":"lamp"}""");
        for(int i=0;i<80&&!declaration.IsCompleted;i++){f.Motors();await Task.Yield();}
        var declared=await declaration.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("submitted",declared.GetProperty("status").GetString());
        Assert.Contains(f.Rig.SentSince(mark).OfType<SetLiftHeight>(),m=>m.HeightMm==45);
        mark=f.Rig.Mark();
        var pending=bridge.LookWhileCarrying(.65f,1,CancellationToken.None);
        for(uint id=600;id<745&&!pending.IsCompleted;id++){f.Motors();f.Image(id);await Task.Delay(5);}
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsError,result.Metadata.GetRawText());
        Assert.Single(result.Images);
        Assert.Equal(System.Text.Json.JsonValueKind.Null,result.Metadata.GetProperty("loadConfirmed").ValueKind);
        Assert.True(result.Metadata.GetProperty("restored").GetBoolean());
        Assert.Contains("cannot confirm",result.Metadata.GetProperty("summary").GetString());
        Assert.Equal(new float[]{32,45},f.Rig.SentSince(mark).OfType<SetLiftHeight>().Select(m=>m.HeightMm));
        Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.True(f.Robot.C2CarryGuardActive);
    }
}
