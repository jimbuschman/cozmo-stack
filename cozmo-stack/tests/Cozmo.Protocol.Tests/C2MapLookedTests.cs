using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2MapLookedTests
{
    private static CozmoEngineOptions Options(bool enabled)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
        C2=new CozmoC2Settings{MapImage=enabled,MapReanchor=enabled,ObstacleMemory=enabled}
    };
    private static void Ready(Fixture f)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=0;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyDeliveredImageMarksCalibratedFloorAndChangesMapShade(bool enabled)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(enabled));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Motors();f.Image(400);
        var before=bridge.GetMap(500,32,true);
        Assert.Empty(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
        bridge.GetCameraImage();var after=bridge.GetMap(500,32,true);
        if(!enabled)
        {
            Assert.False(after.Metadata.TryGetProperty("lookedCoverage",out _));
            Assert.Empty(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
            Assert.Equal(before.Png,after.Png);return;
        }
        var layer=Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
        Assert.True(layer.Anchored);Assert.NotEmpty(layer.Local);
        Assert.All(layer.Local,c=>Assert.True(c.Center.X>0&&c.Center.Length<=500));
        var coverage=after.Metadata.GetProperty("lookedCoverage");
        Assert.Equal(layer.Local.Length,coverage.GetProperty("lookedCells").GetInt32());
        Assert.InRange(coverage.GetProperty("fraction").GetDouble(),.01,.4);
        Assert.NotEqual(before.Png,after.Png);
        var pixelsBefore=StbImageSharp.ImageResult.FromMemory(before.Png!,StbImageSharp.ColorComponents.RedGreenBlue);
        var pixelsAfter=StbImageSharp.ImageResult.FromMemory(after.Png!,StbImageSharp.ColorComponents.RedGreenBlue);
        Assert.Contains(Enumerable.Range(0,pixelsBefore.Data.Length/3),i=>pixelsAfter.Data[i*3+1]>pixelsBefore.Data[i*3+1]+10&&pixelsAfter.Data[i*3+2]>pixelsBefore.Data[i*3+2]+10);
        bridge.GetCameraImage();Assert.Equal(layer.Local.Length,Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot)).Local.Length);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task RotationCoversAllDirectionsAndArchiveJoinsWithoutMixingOrigins()
    {
        SavedRoom saved;int firstCount;
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true)))
        {
            Ready(f);using var bridge=new CozmoBridge(f.Rig.Robot);
            for(int i=0;i<8;i++)
            {
                f.Yaw=(float)(i*Math.Tau/8);f.Motors();f.Image((uint)(450+i));bridge.GetCameraImage();
                if(i==0)Assert.InRange(Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot)).Local.Length,1,500);
            }
            var layer=Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));firstCount=layer.Local.Length;
            Assert.True(firstCount>800,$"looked cells {firstCount}");
            for(int i=0;i<8;i++)
            {
                double angle=i*Math.Tau/8;
                Assert.Contains(LookedCell.At(Math.Cos(angle)*250,Math.Sin(angle)*250),layer.Local);
            }
            saved=f.Rig.Engine.RoomMap.Capture(f.Robot.C2MapOwnerEpoch,123);
            var restored=JsonSerializer.Deserialize<SavedRoom>(JsonSerializer.Serialize(saved));
            Assert.NotNull(restored);Assert.True(restored.ValidFor(123));saved=restored;
        }
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true)))
        {
            Ready(f);using var bridge=new CozmoBridge(f.Rig.Robot);
            f.Rig.Engine.RoomMap.Restore(f.Robot.C2MapOwnerEpoch,saved);
            var detached=Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
            Assert.False(detached.Anchored);Assert.Null(detached.Current);Assert.Equal(firstCount,detached.Local.Length);
            var map=bridge.GetMap(500,32,true);
            Assert.Equal(0,map.Metadata.GetProperty("lookedCoverage").GetProperty("lookedCells").GetInt32());
            Assert.Equal(firstCount,Assert.Single(map.Metadata.GetProperty("image").GetProperty("unanchoredLayers").EnumerateArray()).GetProperty("lookedCells").GetInt32());
            Assert.True(f.Rig.Engine.RoomMap.TryHintJoin(f.Robot,detached.Origin,new(0,0,0),new(100,0,0),out _));
            var now=Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
            Assert.True(now.Anchored);Assert.Contains(LookedCell.At(350,0),now.Current!);
            Assert.True(bridge.GetMap(500,32,false).Metadata.GetProperty("lookedCoverage").GetProperty("lookedCells").GetInt32()>0);
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task OnlyReturnedScanImagesMarkLooked()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);uint image=900;
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Scan(bool delivered)
        {
            var scan=bridge.LookAround(8,0,true,cancel.Token,waitForStill:true,markLooked:delivered);
            for(int tick=0;tick<260&&!scan.IsCompleted;tick++){f.Motors();f.Image(image++);await Task.Delay(5);}
            var result=await scan.WaitAsync(TimeSpan.FromSeconds(5));Assert.Equal("completed",result.Metadata.GetProperty("status").GetString());
            Assert.Equal(8,result.Images.Length);
        }
        await Scan(false);Assert.Empty(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
        await Scan(true);Assert.True(Assert.Single(f.Rig.Engine.RoomMap.LookedLayers(f.Robot)).Local.Length>800);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrontierIsOfferedOnlyAfterNativeReachabilityAndIsRateLimited(bool blocked)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true));Ready(f);
        Assert.NotNull(f.M.Planner);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        if(blocked)
        {
            var map=f.M.World.Maps.Current!;
            uint stamp=f.Robot.StoredState!.Timestamp;
            foreach(var polygon in new Vec2[][]{
                [new(65,-90),new(85,-90),new(85,90),new(65,90)],
                [new(-85,-90),new(-65,-90),new(-65,90),new(-85,90)],
                [new(-85,65),new(85,65),new(85,85),new(-85,85)],
                [new(-85,-85),new(85,-85),new(85,-65),new(-85,-65)]})
                map.InsertCliff(polygon,new CliffMapData(new(1,0),stamp));
        }
        f.Motors();f.Image(700);int mark=f.Rig.Mark();bridge.GetCameraImage();
        var page=await bridge.ReadEventPageAsync(0,3000,100,["frontier-nearby"],null,true,CancellationToken.None,true);
        if(blocked)Assert.Empty(page.GetProperty("events").EnumerateArray());
        else
        {
            var offered=Assert.Single(page.GetProperty("events").EnumerateArray());Assert.True(offered.GetProperty("significant").GetBoolean());
            Assert.True(offered.GetProperty("payload").GetProperty("nativePlannerReachable").GetBoolean());
            Assert.InRange(offered.GetProperty("payload").GetProperty("distanceMm").GetDouble(),1,1000);
        }
        bridge.GetMap(500,32,false);bridge.GetCameraImage();
        var repeat=await bridge.ReadEventPageAsync(page.GetProperty("cursor").GetInt64(),100,100,["frontier-nearby"],null,true,CancellationToken.None,true);
        Assert.Empty(repeat.GetProperty("events").EnumerateArray());
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
    }
}
