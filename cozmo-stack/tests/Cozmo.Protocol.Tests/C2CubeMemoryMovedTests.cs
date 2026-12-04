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
    public void FactorylessArchivedCubeNeverClaimsMovementFromMarkerType(bool enabled,int displacement)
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
            // Native rendered marker alone has no radio factory identity.
            // Even a verified charger transform cannot identify the physical cube.
            Assert.Empty(events);
        }
    }

    private static SavedRoom Archive(params RoomLandmark[] records)=>new(1,123,[new SavedLayer(Guid.NewGuid(),99,records,[])],[],Guid.NewGuid());
    private static void Observe(Fixture f,uint id,uint factory,RoomPose p,uint stamp,ObjectType type=ObjectType.Block_LIGHTCUBE1)
    {
        using(f.Rig.Engine.EnterSynchronousOwner())
        {
        using var pose=new Pose3d(new Rotation3d((float)p.HeadingRad,new Vec3(0,0,1)),new Vec3(p.XMm,p.YMm,22),
            parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
        var item=new ObservableObject(type,type==ObjectType.Charger_Basic?ChargerGeometry.Markers:CubeGeometry.CubeMarkers(type))
        {ObjectId=id,FactoryId=factory,OriginId=f.Robot.CurrentOriginId,LastObservedTimestamp=stamp};
        item.SetPose(pose,-1,PoseState.Known);f.Rig.Engine.RoomMap.Observe(f.Robot,item,item);
        }
        f.Rig.Engine.DrainAppDelivery();
    }

    [Theory]
    [InlineData(0.1,false)]
    [InlineData(0.5,true)]
    public void HeadingChangeUsesWrappedMarkerOrientationAfterVerifiedSameSurfaceJoin(double yaw,bool moves)
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Observe(f,57,1234,new(150,0,Math.PI-.05),77);
        Observe(f,1,0,new(100,0,0),78,ObjectType.Charger_Basic);
        var old=f.Robot.CurrentOriginId;
        f.Robot.Delocalize(false);f.Motors();Assert.NotEqual(old,f.Robot.CurrentOriginId);
        Observe(f,1,0,new(100,0,0),98,ObjectType.Charger_Basic);
        Observe(f,1,0,new(100,0,0),99,ObjectType.Charger_Basic);
        Observe(f,5,1234,new(150,0,-Math.PI-.05+yaw),100);
        var items=Events(bridge);
        if(moves)
        {
            var data=Assert.Single(items).GetProperty("payload");
            Assert.InRange(Math.Abs(data.GetProperty("headingChangeRad").GetDouble()),yaw-.01,yaw+.01);
            Assert.False(data.GetProperty("hintAnchored").GetBoolean());
            Observe(f,5,1234,new(150,0,-Math.PI-.05+yaw),101);Assert.Single(Events(bridge));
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
        Observe(f,1,0,new(100,90,0),102,ObjectType.Charger_Basic);
        var room=f.Rig.Engine.RoomMap;var before=Assert.Single(room.Snapshot(f.Robot)).Origin;
        f.Robot.Delocalize(false);f.Motors();
        Assert.NotEqual(before.Id,f.Robot.CurrentOriginId);
        Observe(f,1,0,new(100,90,0),103,ObjectType.Charger_Basic);
        Assert.False(Assert.Single(room.Snapshot(f.Robot),l=>l.Origin==before).Anchored);
        Observe(f,1,0,new(100,90,0),104,ObjectType.Charger_Basic);
        Assert.True(Assert.Single(room.Snapshot(f.Robot),l=>l.Origin==before).Verified);
        Observe(f,5,1234,new(320,0,0),105);
        var payload=Assert.Single(Events(bridge)).GetProperty("payload");
        Assert.Equal("factory-id",payload.GetProperty("identityBasis").GetString());
        Assert.Equal(200,payload.GetProperty("distanceMm").GetDouble(),3);
        Observe(f,5,1234,new(340,0,0),106);Assert.Single(Events(bridge));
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
        Observe(f,6,1234,new(300,0,0),101);Assert.Empty(Events(bridge)); // a hint alone is not verified
    }

    [Fact]
    public void ADetachedCubeCannotProveMovementWithItsOwnReanchor()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var room=f.Rig.Engine.RoomMap;room.Restore(f.Robot.C2MapOwnerEpoch,
            Archive(new RoomLandmark(57,ObjectType.Block_LIGHTCUBE1,1234,new(100,0,0),77)));
        Observe(f,5,1234,new(300,0,0),100);
        Assert.Contains(room.Snapshot(f.Robot),l=>l.Origin.ArchiveId!=Guid.Empty&&!l.Anchored);
        Observe(f,5,1234,new(500,0,0),101);
        Assert.Contains(room.Snapshot(f.Robot),l=>l.Origin.ArchiveId!=Guid.Empty&&!l.Anchored); // incompatible second sighting
        Observe(f,5,1234,new(500,0,0),102);
        Assert.Contains(room.Snapshot(f.Robot),l=>l.Origin.ArchiveId!=Guid.Empty&&l.Verified);
        Observe(f,5,1234,new(700,0,0),103);Assert.Empty(Events(bridge));
    }

    [Fact]
    public void NativeLocalizationAnchorCannotClaimItsOwnMovement()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var room=f.Rig.Engine.RoomMap;
        Observe(f,5,1234,new(100,0,0),100);
        var old=f.Robot.CurrentOriginId;f.Robot.Delocalize(false);f.Motors();
        using var transform=new Pose3d();
        room.NativeJoin(f.Robot,old,f.Robot.CurrentOriginId,transform,anchorFactoryId:1234);
        Observe(f,8,1234,new(300,0,0),101);
        Assert.Empty(Events(bridge));
    }

    [Fact]
    public void SessionTwelvePickupOffsetAndReusedIdsDoNotCreateMemoryMove()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var room=f.Rig.Engine.RoomMap;
        // Session 12 test 11: cube 3 (battery-less) at (4,-203) in origin 1.
        Observe(f,3,0,new(4,-203,0),100);
        Observe(f,1,9876,new(150,0,0),101,ObjectType.Block_LIGHTCUBE2);
        Observe(f,4,0,new(100,90,0),102,ObjectType.Charger_Basic);
        var before=f.Robot.C2RoomSurfaceId;
        f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.OnTreads,OffTreadsState.InAir);
        Assert.NotEqual(before,f.Robot.C2RoomSurfaceId);
        f.Robot.Delocalize(false);f.Motors();
        f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.InAir,OffTreadsState.OnTreads);
        Observe(f,4,0,new(100,90,0),103,ObjectType.Charger_Basic);
        Observe(f,4,0,new(100,90,0),104,ObjectType.Charger_Basic);
        Observe(f,3,0,new(-47,-255,2.52),105);
        Observe(f,3,0,new(4,-203,0),106); // matching geometry but no known factory identity
        Observe(f,1,9876,new(350,0,0),107,ObjectType.Block_LIGHTCUBE2);
        Assert.Empty(Events(bridge)); // no known common surface across pickup, even with factory ID
        Assert.Contains(room.Snapshot(f.Robot),l=>l.Verified&&!l.TwoLandmarks&&l.Origin.Id!=f.Robot.CurrentOriginId);
    }

    [Fact]
    public void SessionTwelveRestartOldEdgesAreFadedAndNeverImportedByThePlanner()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions
        {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new CozmoC2Settings{MapReanchor=true,MapImage=true,ObstacleMemory=true}});Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var room=f.Rig.Engine.RoomMap;
        var oldAt=DateTimeOffset.UtcNow-TimeSpan.FromHours(22.5);
        Vec2[] polygon=[new(300,0),new(320,0),new(320,20),new(300,20)];
        Vec2[] recent=[new(400,0),new(420,0),new(420,20),new(400,20)];
        var stored=Enumerable.Range(0,4).Select(i=>new SavedLayer(Guid.NewGuid(),(uint)(i+1),
            [new RoomLandmark(4,ObjectType.Charger_Basic,0,new(100,90,0),99),
             new RoomLandmark(5,ObjectType.Block_LIGHTCUBE2,7654,new(100,-90,0),99)],
            [new RememberedHazard(MemoryMapContentType.InterestingEdge,polygon,null,99,oldAt),
             new RememberedHazard(MemoryMapContentType.Cliff,recent,null,99,DateTimeOffset.UtcNow)])).ToArray();
        room.Restore(f.Robot.C2MapOwnerEpoch,new SavedRoom(1,123,stored,[],Guid.NewGuid()));
        Observe(f,4,0,new(100,90,0),100,ObjectType.Charger_Basic);
        Assert.All(room.Snapshot(f.Robot).Where(l=>l.Origin.ArchiveId!=Guid.Empty),l=>Assert.False(l.Anchored));
        Observe(f,4,0,new(100,90,0),101,ObjectType.Charger_Basic);
        Assert.All(room.Snapshot(f.Robot).Where(l=>l.Origin.ArchiveId!=Guid.Empty),l=>Assert.True(l.Verified));
        Assert.All(room.Hazards(f.Robot),h=>{Assert.NotNull(h.CurrentPolygon);Assert.True(h.LowConfidence);Assert.False(h.PlanningEligible);});
        Assert.Empty(room.Hazards(f.Robot,true));
        // A second, distinct stable known radio landmark verifies the surface,
        // but cannot make 22.5-hour-old edge observations current.
        Observe(f,5,7654,new(100,-90,0),102,ObjectType.Block_LIGHTCUBE2);
        Assert.All(room.Hazards(f.Robot,true),h=>Assert.Equal(MemoryMapContentType.Cliff,h.Type));
        Assert.Equal(4,room.Hazards(f.Robot,true).Length);
        var map=f.M.World.Maps.Current!;
        Assert.False(map.HasCollisionRayWithTypes(new(280,10),new(340,10),t=>t==MemoryMapContentType.InterestingEdge));
        Assert.True(map.HasCollisionRayWithTypes(new(380,10),new(440,10),t=>t==MemoryMapContentType.Cliff));
        var obb=Path.GetFullPath(Path.Combine(PickupPyramidNativeExecutionTests.Resources(),"..",".."));
        var env=new Cozmo.Robot.Manipulation.LatticeEnvironment(Cozmo.Robot.Manipulation.MotionPrimitiveSet.FromObb(obb)!);
        Assert.True(env.ImportBlockWorldObstaclesWithCarrying(f.M.World,()=>Cozmo.Robot.Manipulation.LatticeCarryingState.FromRaw(null),false));
        Assert.False(env.IsInCollision(310,10,0));Assert.True(env.IsInCollision(410,10,0));
        // Session 12 reused a world ID for two types. A current native object's
        // identity takes precedence over all memory-only archive copies.
        f.Add(id:5,x:100);
        var objects=bridge.GetMap(500,32,false).Metadata.GetProperty("objects").EnumerateArray().ToArray();
        Assert.Equal(objects.Length,objects.Select(o=>o.GetProperty("worldObjectId").GetUInt32()).Distinct().Count());
        var live=Assert.Single(objects,o=>o.GetProperty("worldObjectId").GetUInt32()==5);
        Assert.False(live.GetProperty("memoryOnly").GetBoolean());
        Assert.Equal(ObjectType.Block_LIGHTCUBE1.ToString(),live.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionThirteenChargerRelativeMemoryMoveAcrossRestart(bool pickedUp)
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(true));Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var room=f.Rig.Engine.RoomMap;
        // Captured session 13: archive 4c754a6b factory 605720300 with
        // legacy SurfaceId/ObservedAt, verified non-hint charger path,
        // remembered (0.567,44.740) versus raw 0x44 new (68.977,263.650).
        var chargerLayer=new SavedLayer(Guid.NewGuid(),1,[new RoomLandmark(1,ObjectType.Charger_Basic,0,new(100,0,0),1)],[]);
        var cubeLayer=new SavedLayer(Guid.Parse("4c754a6b-d6a3-47d4-a494-b5b045f2bccc"),1,
            [new RoomLandmark(0,ObjectType.Block_LIGHTCUBE2,605720300,new(.567,44.740,0),1)],[]);
        var unverified=new SavedLayer(Guid.Parse("5dc669fc-dd6c-47b9-8432-b9e16b557157"),3,
            [new RoomLandmark(2,ObjectType.Block_LIGHTCUBE1,0,new(124,-13,1.48),1)],[]);
        var more=Enumerable.Range(0,68).Select(i=>new SavedLayer(Guid.NewGuid(),(uint)(10+i),
            [new RoomLandmark(1,ObjectType.Charger_Basic,0,new(100,0,0),1)],[])).ToArray();
        var joins=new List<SavedJoin>{new(chargerLayer.Id,cubeLayer.Id,default,DateTimeOffset.UtcNow,Verified:true),
            new(chargerLayer.Id,unverified.Id,new(204,389,-1.09),DateTimeOffset.UtcNow)};
        // A large verified saved component must not admit all its layers.
        joins.AddRange(more.Take(20).Select(x=>new SavedJoin(chargerLayer.Id,x.Id,default,DateTimeOffset.UtcNow,Verified:true)));
        room.Restore(f.Robot.C2MapOwnerEpoch,new SavedRoom(1,123,[chargerLayer,cubeLayer,unverified,..more],joins.ToArray(),Guid.NewGuid()));
        Observe(f,1,0,new(100,0,0),100,ObjectType.Charger_Basic);
        Assert.Empty(room.Snapshot(f.Robot).Where(l=>l.Origin.ArchiveId!=Guid.Empty&&l.Anchored));
        for(uint i=101;i<110;i++)Observe(f,1,0,new(100,0,0),i,ObjectType.Charger_Basic);
        var snapshot=room.Snapshot(f.Robot);
        Assert.InRange(snapshot.Count(l=>l.Origin.ArchiveId!=Guid.Empty&&l.Anchored),2,C2RoomMap.MaxAutomaticArchiveLayers);
        Assert.False(Assert.Single(snapshot,l=>l.Origin.ArchiveId==unverified.Id).Anchored);
        Assert.True(Assert.Single(snapshot,l=>l.Origin.ArchiveId==cubeLayer.Id).Verified);
        if(pickedUp)
        {
            f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.OnTreads,OffTreadsState.InAir);
            f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.InAir,OffTreadsState.OnTreads);
        }
        // The radio was disconnected at the first sighting, so the
        // native located object has factory 0 until its actual radio rejoin.
        f.Motors();
        var stamp=f.Robot.StoredState!.Timestamp;
        using var pose=new Pose3d(Rotation3d.Identity,new Vec3(68.977,263.650,12.27),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
        var located=new ObservableObject(0,ObjectType.Block_LIGHTCUBE2,CubeGeometry.CubeMarkers(ObjectType.Block_LIGHTCUBE2))
        { OriginId=f.Robot.CurrentOriginId,PoseState=PoseState.Known,LastObservedTimestamp=stamp,Pose=pose };
        f.M.World.AddLocatedObject(located);
        room.Observe(f.Robot,located,located);
        Assert.Empty(Events(bridge));
        Assert.Contains(f.Rig.Log,x=>x.Contains("reject: no radio factory identity"));
        f.Rig.Robot.HandleActiveObjectConnectionState(0,605720300,ObjectType.Block_LIGHTCUBE2,1);
        f.Rig.Engine.DrainAppDelivery();
        Assert.Equal(605720300u,located.FactoryId);
        Observe(f,0,605720300,new(70,266,0),stamp+1,ObjectType.Block_LIGHTCUBE2);
        if(pickedUp)
        {
            Assert.Empty(Events(bridge));
            Assert.Contains(f.Rig.Log,x=>x.Contains("reject: no same-surface proof"));
        }
        else
        {
            var payload=Assert.Single(Events(bridge)).GetProperty("payload");
            Assert.Equal("factory-id/charger-relative",payload.GetProperty("identityBasis").GetString());
            Assert.InRange(payload.GetProperty("distanceMm").GetDouble(),228,232);
            Assert.Contains(f.Rig.Log,x=>x.Contains("factory-id/charger-relative")&&x.Contains("emit cube-moved-from-memory"));
        }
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
