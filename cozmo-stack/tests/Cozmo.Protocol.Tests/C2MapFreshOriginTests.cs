using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2MapFreshOriginTests
{
    private static CozmoEngineOptions Options(bool fresh=true)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
        C2=new(){MapFreshOrigin=fresh,MapReanchor=true,ObstacleMemory=true,MapPlaces=true,ChargerMemory=true,MapSave=true,QuietState=true}
    };
    private static void See(Fixture f,uint frame,float x,ObjectType type)
    {
        for(uint i=0;i<4;i++){f.Motors();f.Image(frame+i,cube:true,cubeX:x,markerObjectType:type);}
    }
    private static void Ready(Fixture f)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.15f;f.Motors();
    }

    [Fact]
    public void DefaultsAndIndividualSwitch()
    {
        Assert.False(CozmoC2Settings.Baseline.MapFreshOrigin);
        Assert.Contains(CozmoC2Settings.MapFreshOriginName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.False(CozmoC2Settings.McpDefaults.Without(["map-fresh-origin"]).MapFreshOrigin);
    }

    [Fact]
    public void CarryThenCubeSightingCannotReturnToOldRoot()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options());Ready(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        See(f,700,150,ObjectType.Block_LIGHTCUBE1);
        uint old=f.Robot.CurrentOriginId;
        Assert.Contains(f.M.World.LocatedObjects,o=>o.OriginId==old&&o.Type==ObjectType.Block_LIGHTCUBE1);
        f.Robot.C2RoomPickup();f.Robot.Delocalize(false,"pickup");f.Motors();
        uint fresh=f.Robot.CurrentOriginId;
        Assert.NotEqual(old,fresh);
        Assert.DoesNotContain(f.M.World.LocatedObjects,o=>o.OriginId==old);
        See(f,800,220,ObjectType.Block_LIGHTCUBE1);
        Assert.Equal(fresh,f.Robot.CurrentOriginId);
        Assert.False(Assert.Single(f.Rig.Engine.RoomMap.Snapshot(f.Robot),l=>l.Origin.Id==old).Anchored);
        Assert.DoesNotContain(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="cube-moved-from-memory");
        Assert.Equal("pickup",bridge.GetState().GetProperty("freshMap").GetProperty("reason").GetString());
        Assert.Equal(fresh,bridge.GetMap(500,16,false).Metadata.GetProperty("freshMap").GetProperty("originId").GetUInt32());
        Assert.Equal(fresh,bridge.GetDriverState(full:false).GetProperty("freshMap").GetProperty("originId").GetUInt32());
        Assert.False(f.M.World.Maps.Maps.ContainsKey(old));
    }

    [Fact]
    public void RestartOnlyProjectsPlacesAfterChargerAndDoesNotProjectHazards()
    {
        SavedRoom saved;
        using(var first=new Fixture(sourceNvEmpty:true,engineOptions:Options()))
        {
            Ready(first);See(first,700,150,ObjectType.Charger_Basic);
            var room=first.Rig.Engine.RoomMap;
            Assert.NotNull(room.LabelPlace(first.Robot,new("desk",null,new(10,20,0),DateTimeOffset.UtcNow)).Place);
            room.RememberHazard(first.Robot,first.Robot.CurrentOriginId,[new(100,100),new(120,100),new(120,120),new(100,120)],new CliffMapData(new(-1,0),first.Robot.StoredState!.Timestamp));
            saved=room.Capture(first.Robot.C2MapOwnerEpoch,123);
        }
        using var second=new Fixture(sourceNvEmpty:true,engineOptions:Options());Ready(second);
        using var bridge=new CozmoBridge(second.Rig.Robot);
        var map=second.Rig.Engine.RoomMap;
        map.Restore(second.Robot.C2MapOwnerEpoch,saved);
        Assert.False(Assert.Single(map.Places(second.Robot)).Anchored);
        Assert.False(map.FreshChargerFound(second.Robot));
        See(second,800,200,ObjectType.Charger_Basic);
        Assert.True(map.FreshChargerFound(second.Robot));
        Assert.True(Assert.Single(map.Places(second.Robot)).Anchored);
        Assert.All(map.Snapshot(second.Robot).Where(l=>l.Origin.ArchiveId!=Guid.Empty),l=>Assert.False(l.Anchored));
        Assert.NotEmpty(map.Hazards(second.Robot).Where(h=>h.Origin.ArchiveId!=Guid.Empty));
        Assert.All(map.Hazards(second.Robot).Where(h=>h.Origin.ArchiveId!=Guid.Empty),h=>{Assert.Null(h.CurrentPolygon);Assert.False(h.PlanningEligible);});
        Assert.DoesNotContain(map.Hazards(second.Robot,true),h=>h.Origin.ArchiveId!=Guid.Empty);
        Assert.True(bridge.GetState().GetProperty("freshMap").GetProperty("chargerAnchorRefound").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DelocalizePreservesChargerIdentityButOnlyLegacyKeepsLocalizableOrigins(bool fresh)
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(fresh));Ready(f);
        See(f,700,150,ObjectType.Charger_Basic);
        var charger=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==ObjectType.Charger_Basic));
        uint old=f.Robot.CurrentOriginId,id=charger.ObjectId;
        // Native charger alone is not localizable (0x004EA66E); the whole
        // old bucket is kept only when it also contains a localizable cube.
        var cube=f.Add(700,210,30);cube.ActiveId=1;cube.FromDistance=100;
        f.Robot.Delocalize(false);f.Motors();
        Assert.Equal(!fresh,f.M.World.LocatedObjects.Any(o=>o.OriginId==old&&o.ObjectId==id));
        if(fresh)
        {
            See(f,800,200,ObjectType.Charger_Basic);
            Assert.Equal(id,Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==ObjectType.Charger_Basic)).ObjectId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectedCubeSightingsOnlyRejoinWhenFreshPolicyOff(bool fresh)
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(fresh));Ready(f);
        M4ControlTests.ConnectCube(f.Rig,slot:0);
        f.Image(700,cube:true,cubeX:150);f.Motors();
        typeof(CozmoEngine).GetProperty("IsOfflineEngine",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(f.Robot.Engine,false);
        f.Image(701,cube:true,cubeX:150);f.Motors();
        var id=f.M.World.ConnectedObjectIdForActiveId(0);
        Assert.NotNull(id);Assert.Equal(id,f.M.World.LocalizedToObjectId);
        uint before=f.Robot.CurrentOriginId;
        f.Robot.Delocalize(false);f.Motors();
        uint after=f.Robot.CurrentOriginId;Assert.NotEqual(before,after);
        See(f,710,150,ObjectType.Block_LIGHTCUBE1);
        Assert.Equal(fresh?after:before,f.Robot.CurrentOriginId);
    }

    [Fact]
    public void PickedUpThenContactsFreshensMapWithoutClaimingMarkerFound()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options());Ready(f);
        See(f,700,150,ObjectType.Charger_Basic);
        uint old=f.Robot.CurrentOriginId;
        for(int i=0;i<20 && f.Rig.Robot.Sensors.OffTreadsState!=OffTreadsState.InAir;i++)f.Motors(RobotStatusFlag.IsPickedUp);
        Assert.Equal(OffTreadsState.InAir,f.Rig.Robot.Sensors.OffTreadsState);
        uint air=f.Robot.CurrentOriginId;Assert.NotEqual(old,air);
        for(int i=0;i<25 && f.Rig.Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads;i++)f.Motors(RobotStatusFlag.IsOnCharger);
        Assert.Equal(OffTreadsState.OnTreads,f.Rig.Robot.Sensors.OffTreadsState);
        Assert.NotEqual(air,f.Robot.CurrentOriginId);
        Assert.Equal("placed on charger after pickup",f.Robot.C2FreshMap.Reason);
        Assert.False(f.Rig.Engine.RoomMap.FreshChargerFound(f.Robot));
    }
}
