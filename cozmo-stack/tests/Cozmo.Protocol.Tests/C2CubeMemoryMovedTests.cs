using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2CubeMemoryMovedTests
{
    private static CozmoEngineOptions Options(bool enabled)=>new()
    {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new CozmoC2Settings{MapReanchor=enabled,MapImage=enabled}};
    private static void Ready(Fixture f)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.15f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
    }
    private static void See(Fixture f,uint frame,float x,ObjectType type)
    {
        for(uint i=0;i<4;i++){f.Motors();f.Image(frame+i,cube:true,cubeX:x,markerObjectType:type);}
    }
    private static JsonElement[] Events(CozmoBridge b)=>b.ReadEvents().GetProperty("events").EnumerateArray()
        .Where(e=>e.GetProperty("type").GetString()=="cube-moved-from-memory").ToArray();

    [Theory]
    [InlineData(true,200)]
    [InlineData(true,30)]
    [InlineData(false,200)]
    public void ArchivedCubeAndFreshMarkerSightingCompareInTheChargerAnchoredMap(bool enabled,int displacement)
    {
        SavedRoom saved;RoomLandmark old;
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true)))
        {
            Ready(f);See(f,700,125,ObjectType.Charger_Basic);See(f,710,150,ObjectType.Block_LIGHTCUBE1);
            saved=f.Rig.Engine.RoomMap.Capture(f.Robot.C2MapOwnerEpoch,123);
            old=Assert.Single(saved.Layers.SelectMany(l=>l.Landmarks),l=>l.Type==ObjectType.Block_LIGHTCUBE1);
            Assert.Equal("marker",old.Source);Assert.Equal(1,old.Confidence);Assert.NotNull(old.ObservedAt);
            Assert.True(saved.ValidFor(123));
            saved=JsonSerializer.Deserialize<SavedRoom>(JsonSerializer.Serialize(saved))!;
            Assert.True(saved.ValidFor(123));
        }
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(enabled)))
        {
            Ready(f);using var bridge=new CozmoBridge(f.Rig.Robot);
            f.Rig.Engine.RoomMap.Restore(f.Robot.C2MapOwnerEpoch,saved);
            See(f,800,125,ObjectType.Charger_Basic);
            if(enabled)Assert.Contains(f.Rig.Engine.RoomMap.Snapshot(f.Robot),l=>l.Origin.ArchiveId!=Guid.Empty&&l.Anchored);
            f.X=displacement;f.Motors();See(f,810,150+displacement,ObjectType.Block_LIGHTCUBE1);
            if(enabled)Assert.Contains(f.Rig.Engine.RoomMap.Snapshot(f.Robot).Where(l=>l.Origin.ArchiveId==Guid.Empty).SelectMany(l=>l.Landmarks),l=>l.Type==old.Type);
            var events=Events(bridge);
            if(enabled&&displacement==200)
            {
                var e=Assert.Single(events);Assert.True(e.GetProperty("significant").GetBoolean());
                var payload=e.GetProperty("payload");
                Assert.InRange(payload.GetProperty("distanceMm").GetDouble(),160,240);
                Assert.Equal("marker",payload.GetProperty("source").GetString());
                Assert.NotEqual(payload.GetProperty("oldPose").GetProperty("xMm").GetDouble(),payload.GetProperty("newPose").GetProperty("xMm").GetDouble());
                Assert.Equal(old.Timestamp,payload.GetProperty("oldTimestamp").GetUInt32());
                See(f,820,150+displacement,ObjectType.Block_LIGHTCUBE1);Assert.Single(Events(bridge));
            }
            else Assert.Empty(events);
        }
    }

    private static SavedRoom Archive(params RoomLandmark[] records)=>new(1,123,[new SavedLayer(Guid.NewGuid(),99,records,[])],[],Guid.NewGuid());
    private static void Observe(Fixture f,uint id,uint factory,RoomPose p,uint stamp)
    {
        using(f.Rig.Engine.EnterSynchronousOwner())
        {
        using var pose=new Pose3d(new Rotation3d((float)p.HeadingRad,new Vec3(0,0,1)),new Vec3(p.XMm,p.YMm,22),
            parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
        var item=new ObservableObject(ObjectType.Block_LIGHTCUBE1,CubeGeometry.CubeMarkers(ObjectType.Block_LIGHTCUBE1))
        {ObjectId=id,FactoryId=factory,OriginId=f.Robot.CurrentOriginId,LastObservedTimestamp=stamp};
        item.SetPose(pose,-1,PoseState.Known);f.Rig.Engine.RoomMap.Observe(f.Robot,item,item);
        }
        f.Rig.Engine.DrainAppDelivery();
    }

    [Theory]
    [InlineData(0.1,false)]
    [InlineData(0.5,true)]
    public void HeadingChangeUsesWrappedMarkerOrientationAfterIndependentHint(double yaw,bool moves)
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var archive=Archive(new RoomLandmark(57,ObjectType.Block_LIGHTCUBE1,0,new(150,0,Math.PI-.05),77));
        var room=f.Rig.Engine.RoomMap;room.Restore(f.Robot.C2MapOwnerEpoch,archive);
        var previous=Assert.Single(room.Snapshot(f.Robot)).Origin;
        Assert.True(room.TryHintJoin(f.Robot,previous,new(0,0,0),new(0,0,0),out _));
        Observe(f,5,0,new(150,0,-Math.PI-.05+yaw),100);
        var items=Events(bridge);
        if(moves)
        {
            var data=Assert.Single(items).GetProperty("payload");
            Assert.InRange(Math.Abs(data.GetProperty("headingChangeRad").GetDouble()),yaw-.01,yaw+.01);
            Assert.True(data.GetProperty("hintAnchored").GetBoolean());
            Observe(f,5,0,new(150,0,-Math.PI-.05+yaw),101);Assert.Single(Events(bridge));
        }
        else Assert.Empty(items);
    }

    [Fact]
    public void NativeOwnerOriginChangeRearmsTheComparisonWithoutDuplicatingSameOriginSightings()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Observe(f,5,1234,new(100,0,0),100);
        Observe(f,5,1234,new(120,0,0),101);Assert.Empty(Events(bridge));
        var room=f.Rig.Engine.RoomMap;var before=Assert.Single(room.Snapshot(f.Robot)).Origin;
        f.Robot.Delocalize(false);f.Motors();
        Assert.NotEqual(before.Id,f.Robot.CurrentOriginId);
        Assert.True(room.TryHintJoin(f.Robot,before,new(0,0,0),new(0,0,0),out _));
        Observe(f,5,1234,new(320,0,0),102);
        var payload=Assert.Single(Events(bridge)).GetProperty("payload");
        Assert.Equal("factory-id",payload.GetProperty("identityBasis").GetString());
        Assert.Equal(200,payload.GetProperty("distanceMm").GetDouble(),3);
        Observe(f,5,1234,new(340,0,0),103);Assert.Single(Events(bridge));
    }

    [Fact]
    public void ContradictoryFactoryIdentityDoesNotMatchMarkerType()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var room=f.Rig.Engine.RoomMap;
        room.Restore(f.Robot.C2MapOwnerEpoch,Archive(new RoomLandmark(57,ObjectType.Block_LIGHTCUBE1,1234,new(100,0,0),77)));
        var previous=Assert.Single(room.Snapshot(f.Robot)).Origin;
        Assert.True(room.TryHintJoin(f.Robot,previous,new(0,0,0),new(0,0,0),out _));
        Observe(f,5,5678,new(300,0,0),100);Assert.Empty(Events(bridge));
    }

    [Fact]
    public void ADetachedCubeCannotProveMovementWithItsOwnReanchor()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var room=f.Rig.Engine.RoomMap;room.Restore(f.Robot.C2MapOwnerEpoch,
            Archive(new RoomLandmark(57,ObjectType.Block_LIGHTCUBE1,1234,new(100,0,0),77)));
        Observe(f,5,1234,new(300,0,0),100);
        Assert.Contains(room.Snapshot(f.Robot),l=>l.Origin.ArchiveId!=Guid.Empty&&l.Anchored);
        Observe(f,5,1234,new(500,0,0),101);Assert.Empty(Events(bridge));
    }

    [Fact]
    public void LegacyMarkerDefaultsAndDetectorRecordsRoundTripWithoutNativeIdentity()
    {
        // Version 1 legacy marker records have no source fields.
        var legacy=JsonSerializer.Deserialize<RoomLandmark>("""{"WorldObjectId":57,"Type":1,"FactoryId":0,"Pose":{"XMm":100,"YMm":0,"HeadingRad":0},"Timestamp":77}""")!;
        Assert.True(legacy.Valid);Assert.Equal("marker",legacy.Source);Assert.Equal(1,legacy.Confidence);
        var a=new RoomLandmark(0,ObjectType.UnknownObject,0,new(100,0,0),77,"detector",.8,ExternalId:"obj-a",Label:"lamp");
        var b=a with {ExternalId="obj-b",Label="chair",Pose=new(200,0,0)};
        var saved=Archive(legacy,a,b);Assert.True(saved.ValidFor(123));
        saved=JsonSerializer.Deserialize<SavedRoom>(JsonSerializer.Serialize(saved))!;
        Assert.True(saved.ValidFor(123));
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var room=f.Rig.Engine.RoomMap;room.Restore(f.Robot.C2MapOwnerEpoch,saved);
        var previous=Assert.Single(room.Snapshot(f.Robot));Assert.Equal(3,previous.Landmarks.Length);
        Assert.True(room.TryHintJoin(f.Robot,previous.Origin,new(0,0,0),new(0,0,0),out _));
        var objects=bridge.GetMap(500,32,false).Metadata.GetProperty("objects").EnumerateArray()
            .Where(o=>o.TryGetProperty("externalId",out _)).ToArray();
        Assert.Equal(2,objects.Length);
        Assert.All(objects,o=>
        {
            Assert.True(o.GetProperty("memoryOnly").GetBoolean());Assert.Equal(0u,o.GetProperty("worldObjectId").GetUInt32());
            Assert.Equal("detector",o.GetProperty("source").GetString());Assert.Equal(.8,o.GetProperty("confidence").GetDouble());
        });
        Assert.Empty(Events(bridge));
    }
}
