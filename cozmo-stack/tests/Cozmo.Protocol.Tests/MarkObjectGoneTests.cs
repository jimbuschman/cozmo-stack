using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class MarkObjectGoneTests
{
    private static Fixture Create(bool enabled=true)=>new(sourceNvEmpty:true,keepNeedsFull:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {MarkGone=enabled}});

    private static ObservableObject Locate(Fixture f,uint id,ObjectType type,bool recent=false)
    {
        var owner=f.Robot;var world=f.M.World;
        using var pose=new Pose3d(Rotation3d.Identity,new Vec3(130,0,type==ObjectType.Charger_Basic?0:22),
            parent:owner.GetNativeOrigin(owner.CurrentOriginId));
        var target=new ObservableObject(id,type,CubeGeometry.MarkersFor(type)){OriginId=owner.CurrentOriginId,
            Pose=pose,PoseState=PoseState.Known,LastObservedTimestamp=unchecked(owner.StoredState!.Timestamp-(recent?100u:1500u))};
        world.AddLocatedObject(target);
        world.ApplyRelativeObservation(target,target.NativePose,PoseState.Known,2);
        world.EntryFor(id)!.LastVisuallyMatchedTime=target.LastObservedTimestamp;
        return target;
    }

    [Fact]
    public async Task OldKnownCubeLeavesNativeLocatedMapAndReportsDriverJudgement()
    {
        using var f=Create();f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var target=Locate(f,3,ObjectType.Block_LIGHTCUBE1);
        var unknown=new List<uint>();var deleted=new List<uint>();var changed=new List<PoseState>();
        f.Rig.Engine.ObjectPoseUnknown+=report=>unknown.Add(report.ObjectId);
        f.M.World.LocatedObjectDeleted+=deleted.Add;
        f.M.World.PoseStateChanged+=(objectSeen,_,state)=>{if(objectSeen.ObjectId==target.ObjectId)changed.Add(state);};
        var result=await BridgeCommandTests.Invoke(bridge,"mark-object-gone","""{"objectId":3,"reason":"The remembered spot is empty in the camera"}""");
        f.Rig.Engine.DrainAppDelivery();
        Assert.Equal("confirmed",result.GetProperty("status").GetString());
        Assert.Null(f.M.World.GetLocatedObjectById(3));
        Assert.Equal(new[]{3u},unknown);Assert.Equal(new[]{3u},deleted);Assert.Contains(PoseState.Unknown,changed);
        Assert.Null(f.M.World.EntryFor(3));
        Assert.Contains(f.Rig.Log,l=>l.Contains("C2:mark-gone object=3 reason=The remembered spot is empty in the camera"));
        var ev=Assert.Single(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="object-pose-lost");
        var payload=ev.GetProperty("payload");
        Assert.Equal(3u,payload.GetProperty("objectId").GetUInt32());
        Assert.Equal("driver-judgement",payload.GetProperty("source").GetString());
        Assert.Equal("The remembered spot is empty in the camera",payload.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("recent",true)]
    [InlineData("carried",true)]
    [InlineData("docking",true)]
    [InlineData("charger",true)]
    [InlineData("disabled",false)]
    public async Task RefusesRecentCarriedDockingChargerAndBaseline(string reason,bool enabled)
    {
        using var f=Create(enabled);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var target=Locate(f,3,reason=="charger"?ObjectType.Charger_Basic:ObjectType.Block_LIGHTCUBE1,reason=="recent");
        if(reason=="carried")f.Robot.CarryingOwner!.SetCarrying(3);
        if(reason=="docking")f.M.World.DockingObjectId=()=>3;
        var result=await BridgeCommandTests.Invoke(bridge,"mark-object-gone","""{"objectId":3,"reason":"Empty spot"}""");
        f.Rig.Engine.DrainAppDelivery();
        Assert.Equal("not-admitted",result.GetProperty("status").GetString());
        Assert.Contains(reason=="recent"?"last second":reason,result.GetProperty("detail").GetString(),StringComparison.OrdinalIgnoreCase);
        Assert.Same(target,f.M.World.GetLocatedObjectById(3));
        Assert.DoesNotContain(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="object-pose-lost");
    }
}
