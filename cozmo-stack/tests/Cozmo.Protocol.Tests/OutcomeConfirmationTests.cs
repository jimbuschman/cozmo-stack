using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using System.Text.Json;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class OutcomeConfirmationTests
{
    [Fact]
    public void LiftConfirmationRequiresMatchingFreshRenderedMarkerInRegion()
    {
        var image=new GrayImage(320,240);image.Fill(140);
        var lib=MarkerLibrary.Embedded;
        var code=MarkerType.LightCubeI_Front;
        MarkerRenderer.Draw(image,lib,MarkerRenderer.RowForCode(lib,code),
            [new Vec2(100,60),new Vec2(100,160),new Vec2(200,60),new Vec2(200,160)]);
        var markers=new MarkerDetector().Detect(image,1010);
        Assert.Contains(markers,m=>m.Code==code);
        var region=new FaceRect(90,50,120,120);
        var confirmed=CozmoBridge.LiftConfirmation(true,true,1100,1000,12,1010,region,markers,[code]);
        Assert.Equal("lift-camera marker seen while carried",confirmed.How);
        Assert.Equal(12u,confirmed.Frame);Assert.Equal(90,confirmed.LastSeenAgeMs);
        Assert.Equal("engine result only",CozmoBridge.LiftConfirmation(false,true,1100,1000,12,1010,region,markers,[code]).How);
        Assert.Equal("engine result only",CozmoBridge.LiftConfirmation(true,true,1100,1010,12,1010,region,markers,[code]).How);
        Assert.Equal("engine result only",CozmoBridge.LiftConfirmation(true,true,1100,1000,12,1010,new FaceRect(0,0,40,40),markers,[code]).How);
        Assert.Equal("engine result only",CozmoBridge.LiftConfirmation(true,true,1100,1000,12,1010,region,markers,[MarkerType.Charger]).How);
    }

    [Fact]
    public void PlaceNeedsFreshMatchedPoseAtTarget()
    {
        using var root=new Pose3d("root");
        using var target=new Pose3d(Rotation3d.Identity,new Vec3(100,0,22),parent:root);
        using var observed=new Pose3d(Rotation3d.Identity,new Vec3(102,1,22),parent:root);
        using var elsewhere=new Pose3d(Rotation3d.Identity,new Vec3(180,0,22),parent:root);
        var tolerance=new Vec3(10,10,10);
        Assert.True(CozmoBridge.PlacementMatches(target,observed,tolerance,Math.PI/4,100,101,110));
        Assert.False(CozmoBridge.PlacementMatches(target,observed,tolerance,Math.PI/4,100,99,110));
        Assert.False(CozmoBridge.PlacementMatches(target,elsewhere,tolerance,Math.PI/4,100,101,110));
        Assert.False(CozmoBridge.PlacementMatches(target,observed,tolerance,Math.PI/4,100,101,2110));
    }

    [Fact]
    public void Dec6MissedLightPickupReplayDoesNotUpgradeEngineSuccess()
    {
        if(Environment.GetEnvironmentVariable("COZMO_DEC6_DESK_EDGE_BUNDLE") is not {Length:>0} bundle)return;
        // Recorded MCP result id 48 at 555266ms: the old reply claimed holdConfirmed
        // from native carrying. Native pose confirmer subsequently unsets carry.
        bool nativeSuccess=false,cleared=false;
        foreach(var line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var root=doc.RootElement;
            if(!root.TryGetProperty("atMs",out var at)||at.GetDouble()<555000)continue;
            if(at.GetDouble()>560000)break;
            if(root.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.GetInt32()==48&&
                root.TryGetProperty("result",out var reply)&&reply.TryGetProperty("structuredContent",out var result))
                nativeSuccess=result.GetProperty("engineResult").GetUInt32()==0&&result.GetProperty("report").GetProperty("carriedObjectId").GetUInt32()==2;
            if(root.TryGetProperty("line",out var log)&&log.GetString()!.Contains("SeeingCarriedObject: We changed the pose of 2"))cleared=true;
        }
        Assert.True(nativeSuccess);Assert.True(cleared);
        // Replay the exact post-result image traffic through the marker decoder.
        var camera=new CozmoCamera();var detector=new MarkerDetector();int frames=0;
        camera.FrameReceived+=frame=>
        {
            if(frame.ImageId!=15713)return;
            Assert.True(frame.TryDecodeGray(out var gray,out var error),error);
            frames++;
            var markers=detector.Detect(VisionSystem.SelectMarkerImage(gray!),frame.Timestamp);
            // A cleared native carrying ID cannot verify hold, even in a frame with the old marker.
            Assert.Equal("engine result only",CozmoBridge.LiftConfirmation(!cleared,true,frame.Timestamp,frame.Timestamp-1,
                frame.ImageId,frame.Timestamp,new FaceRect(0,0,320,240),markers,[MarkerType.Sdk2Circles]).How);
        };
        foreach(var (_,message) in RecordedRobotInput.ReadInbound(bundle,at=>at>=550000&&at<=565000,565000,[0xF2]))
            if(message is ImageChunk chunk)camera.Handle(chunk);
        Assert.True(frames>0);
    }

    [Fact]
    public void BaselineAndOptOutDisableNewField()
    {
        Assert.False(CozmoC2Settings.Baseline.OutcomeConfirm);
        Assert.True(CozmoC2Settings.McpDefaults.OutcomeConfirm);
        Assert.False(CozmoC2Settings.McpDefaults.Without([CozmoC2Settings.OutcomeConfirmName]).OutcomeConfirm);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineRefusalAddsEvidenceOnlyWhenEnabled(bool enabled)
    {
        using var robot=CozmoRobot.CreateOffline(engineOptions:new CozmoEngineOptions
        {C2=CozmoC2Settings.Baseline with {OutcomeConfirm=enabled}});
        using var bridge=new CozmoBridge(robot);
        var result=await BridgeCommandTests.Invoke(bridge,"pickup","""{"objectId":2,"driveToObject":false}""");
        Assert.Equal("not-admitted",result.GetProperty("status").GetString());
        Assert.Equal(enabled,result.TryGetProperty("confirmed",out var evidence));
        if(enabled)Assert.Equal("engine result only",evidence.GetProperty("how").GetString());
        Assert.Equal(enabled,result.TryGetProperty("held",out _));
    }
}
