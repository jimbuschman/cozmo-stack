using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2MapHintReanchorTests
{
    private static CozmoEngineOptions Options(bool enabled=true)=>new()
    {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
        C2=new CozmoC2Settings{MapReanchor=enabled,MapPlaces=enabled,MapImage=enabled,ObstacleMemory=enabled}};
    private static Task<JsonElement> Call(CozmoBridge bridge,string tool,string json)=>BridgeCommandTests.Invoke(bridge,tool,json);
    private static void Idle(Fixture f)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);var m=f.Robot.BehaviorManagerOwner!;
        m.Activity=null;m.Stop(BehaviorStopReason.Interrupted,f.Rig.Engine.Timer.Seconds);
        f.Motors();
    }

    [Fact]
    public async Task PlaceHintCorrectsNativePoseFrameAndTrailAndRetainsHardHazards()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());Idle(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var owner=f.Robot;var initial=owner.GetCheckedMainPose().Translation;
        Assert.Equal("confirmed",(await Call(bridge,"label-place","""{"name":"Start"}""")).GetProperty("status").GetString());
        f.X=100;f.Y=30;f.Motors();f.X=140;f.Y=40;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);f.Image(700);bridge.GetCameraImage();
        var old=owner.C2Drift.Snapshot();Assert.True(old.Trail.Length>=2);
        uint stamp=owner.StoredState!.Timestamp,frame=owner.PoseFrameId;
        f.Rig.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,[new(90,90),new(110,90),new(110,110),new(90,110)],new CliffMapData(new(1,0),stamp));
        int mark=f.Rig.Mark();
        var hint=await Call(bridge,"reanchor","""{"mode":"place","name":"Start"}""");
        Assert.Equal("confirmed",hint.GetProperty("status").GetString());
        var report=hint.GetProperty("report");Assert.False(report.GetProperty("joined").GetBoolean());
        Assert.Equal(initial.X,owner.GetCheckedMainPose().Translation.X,3);Assert.Equal(initial.Y,owner.GetCheckedMainPose().Translation.Y,3);
        Assert.Equal(frame+1,owner.PoseFrameId);
        var shift=report.GetProperty("shift");Assert.Equal(initial.X-140,shift.GetProperty("xMm").GetDouble(),2);
        var corrected=owner.C2Drift.Snapshot();Assert.Equal(0,corrected.EstimateMm);
        Assert.Equal(old.Trail[0].XMm+shift.GetProperty("xMm").GetDouble(),corrected.Trail[0].XMm,4);
        Assert.Equal(initial.X,corrected.Trail[^1].XMm,4);
        var state=bridge.GetState();Assert.Equal(initial.X,state.GetProperty("pose").GetProperty("xMm").GetDouble(),3);
        Assert.Equal(0,state.GetProperty("drift").GetProperty("estimateMm").GetDouble());
        var hazards=owner.Engine.RoomMap.Hazards(owner,forPlanning:true);Assert.True(Assert.Single(hazards).LowConfidence);
        Assert.True(f.M.World.Maps.Current!.HasCollisionRayWithTypes(new(80,100),new(120,100)));
        Assert.Equal("not-admitted",(await Call(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""")).GetProperty("status").GetString());
        f.Rig.Tick();var wire=Assert.Single(f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        Assert.Equal(stamp,wire.Timestamp);Assert.Equal(frame+1,wire.PoseFrameId);Assert.Equal(initial.X,wire.PoseX,3);
        f.X=(float)initial.X;f.Y=(float)initial.Y;f.Motors();
        Assert.Equal(initial.X,owner.GetCheckedMainPose().Translation.X,3);
        Assert.Equal(initial.X,bridge.GetState().GetProperty("pose").GetProperty("xMm").GetDouble(),3);
        owner.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,[new(90,90),new(110,90),new(110,110),new(90,110)],new CliffMapData(new(1,0),owner.StoredState!.Timestamp));
        Assert.False(Assert.Single(owner.Engine.RoomMap.Hazards(owner)).LowConfidence);
    }

    [Fact]
    public void WheelMismatchAndNativeUnexpectedMovementAccumulateThenLandmarkResets()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());Idle(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var owner=f.Robot;
        // Suppress only the fixture's reaction animation, not the native detector or safety inputs.
        var mask=new bool[BehaviorManager.TriggerCount];mask[(int)ReactionTrigger.UnexpectedMovement]=true;
        owner.BehaviorManagerOwner!.DisableReactionsWithLock("test-unexpected",mask);
        var initial=owner.C2Drift.Snapshot();
        for(int i=0;i<15;i++)
        {
            var state=f.Rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos|RobotStatusFlag.AreWheelsMoving,
                origin:owner.CurrentOriginId,frame:owner.PoseFrameId,x:i*5,head:f.Head);
            state.LwheelSpeedMmps=42;state.RwheelSpeedMmps=134;state.Gyro=new GyroData{Z=0};
            f.Rig.Data(state);f.Rig.Tick();
        }
        var drift=owner.C2Drift.Snapshot();Assert.True(drift.WheelMismatchMm>initial.WheelMismatchMm);
        Assert.True(drift.UnexpectedMovements>0);
        Assert.Equal(drift.WheelMismatchMm+25*drift.UnexpectedMovements,drift.EstimateMm,6);
        f.X=70;f.Motors();
        // Native localization requires a connected cube (the first fresh charger
        // is not a guaranteed native localization recipient). Use the real gate
        // and accepted rendered observations as in C2ChargerMemoryTests.
        M4ControlTests.ConnectCube(f.Rig,slot:0);
        f.Image(1000,cube:true,cubeX:150);f.Motors();
        typeof(CozmoEngine).GetProperty("IsOfflineEngine",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(f.Robot.Engine,false);
        f.Image(1001,cube:true,cubeX:150);f.Motors();
        Assert.Equal(f.M.World.ConnectedObjectIdForActiveId(0),f.M.World.LocalizedToObjectId);
        Assert.Equal("landmark",owner.C2Drift.Snapshot().Since);
        Assert.Equal(0,bridge.GetState().GetProperty("drift").GetProperty("estimateMm").GetDouble());
    }

    [Fact]
    public async Task ExplicitArchivedLandmarkJoinsOnlyFreshCompatibleObservation()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());Idle(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var owner=f.Robot;
        Guid archive=Guid.NewGuid();
        owner.Engine.RoomMap.Restore(owner.C2MapOwnerEpoch,new SavedRoom(1,2,
            [new SavedLayer(archive,99,[new RoomLandmark(55,ObjectType.Block_LIGHTCUBE1,0,new RoomPose(20,30,0),1)],[],
               [new RoomPlace("Saved desk",null,new RoomPose(60,30,0),DateTimeOffset.UtcNow)])],[],Guid.NewGuid()));
        for(uint i=1000;i<1005;i++){f.Motors();f.Image(i,cube:true,cubeX:150);}
        var live=Assert.Single(f.M.World.LocatedObjects,o=>CubeGeometry.IsCube(o.Type)&&o.OriginId==owner.CurrentOriginId);
        var before=Assert.Single(owner.Engine.RoomMap.Snapshot(owner),l=>l.Origin.ArchiveId==archive);
        Assert.False(before.Anchored);Idle(f);
        var hint=await Call(bridge,"reanchor",JsonSerializer.Serialize(new {mode="landmark",originId=99,archiveId=archive.ToString(),landmarkId=55,objectId=live.ObjectId}));
        Assert.Equal("confirmed",hint.GetProperty("status").GetString());
        Assert.True(hint.GetProperty("report").GetProperty("joined").GetBoolean());
        var after=Assert.Single(owner.Engine.RoomMap.Snapshot(owner),l=>l.Origin.ArchiveId==archive);
        Assert.True(after.Anchored);
        var place=Assert.Single(owner.Engine.RoomMap.Places(owner));Assert.True(place.Anchored);
        Assert.Equal(after.ToCurrent!.Value.Apply(place.Place.Pose),place.CurrentPose!.Value);
        Assert.Equal("operator/LLM landmark hint",owner.C2Drift.Snapshot().Since);
    }

    [Fact]
    public async Task DetachedPlaceRequiresHeadingAndLaterNativeLandmarkSupersedesHintJoin()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());Idle(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var owner=f.Robot;
        Guid archive=Guid.NewGuid();
        var oldPose=new RoomPose(20,30,0);
        owner.Engine.RoomMap.Restore(owner.C2MapOwnerEpoch,new SavedRoom(1,2,
            [new SavedLayer(archive,99,[new RoomLandmark(55,ObjectType.Charger_Basic,0,new RoomPose(300,200,0),1)],[],
                [new RoomPlace("Saved desk",null,oldPose,DateTimeOffset.UtcNow)])],[],Guid.NewGuid()));
        var refused=await Call(bridge,"reanchor","""{"mode":"place","name":"Saved desk"}""");
        Assert.Contains("heading",refused.GetProperty("detail").GetString()!,StringComparison.OrdinalIgnoreCase);
        var hint=await Call(bridge,"reanchor","""{"mode":"place","name":"Saved desk","sameHeading":true}""");
        Assert.Equal("confirmed",hint.GetProperty("status").GetString());
        var assumed=Assert.Single(owner.Engine.RoomMap.Places(owner));Assert.True(assumed.HintAnchored);
        Assert.Equal(owner.GetCheckedMainPose().Translation.X,assumed.CurrentPose!.Value.XMm,3);
        for(uint i=1100;i<1105;i++){f.Motors();f.Image(i,cube:true,cubeX:150,markerObjectType:ObjectType.Charger_Basic);}
        var measured=Assert.Single(owner.Engine.RoomMap.Places(owner));Assert.True(measured.Anchored);Assert.False(measured.HintAnchored);
        Assert.True(Math.Abs(measured.CurrentPose!.Value.XMm-assumed.CurrentPose.Value.XMm)>10);
        var layer=Assert.Single(owner.Engine.RoomMap.Snapshot(owner),l=>l.Origin.ArchiveId==archive);
        Assert.False(layer.HintAnchored);
        Assert.Equal(layer.ToCurrent!.Value.Apply(oldPose),measured.CurrentPose.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionStartHintRefusesMovingOrBaselineWithoutChangingPose(bool enabled)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(enabled));Idle(f);
        using var bridge=new CozmoBridge(f.Rig.Robot);var owner=f.Robot;
        f.X=12;f.Motors(RobotStatusFlag.IsMoving|RobotStatusFlag.AreWheelsMoving);uint frame=owner.PoseFrameId;
        var result=await Call(bridge,"reanchor","""{"mode":"session-start"}""");
        Assert.Equal("not-admitted",result.GetProperty("status").GetString());Assert.Equal(frame,owner.PoseFrameId);
        Assert.Equal(12,owner.GetCheckedMainPose().Translation.X,3);
        if(!enabled)Assert.Equal(JsonValueKind.Null,bridge.GetState().GetProperty("drift").ValueKind);
    }

    [Fact]
    public void TranslationWeightedDriftExcludesRotationAndUnlockedAnimation()
    {
        var drift=new C2PoseDrift();var pose=new RoomPose(0,0,0);
        void Observe(uint t,float left,float right,float gyro,bool eligible=true)=>drift.Observe(1,pose,
            new RobotState{Timestamp=t,LwheelSpeedMmps=left,RwheelSpeedMmps=right,Gyro=new GyroData{Z=gyro}},eligible);
        Observe(100,0,0,0);
        for(uint t=200;t<=1000;t+=100)Observe(t,-100,100,0);
        Assert.Equal(0,drift.Snapshot().WheelMismatchMm);
        Observe(1100,42,134,2); // turning in expected direction
        Assert.Equal(0,drift.Snapshot().WheelMismatchMm);
        Observe(1200,42,134,0,false); // unlocked native animation body
        Assert.Equal(0,drift.Snapshot().WheelMismatchMm);
        Observe(1300,42,134,0); // native low-gyro residual is 1 rad/s, minus .2 tolerance
        Assert.Equal(1.84,drift.Snapshot().WheelMismatchMm,5);
        Assert.Equal(0,drift.EstimateAt(1,1200));Assert.Equal(1.84,drift.EstimateAt(1,1300)!.Value,5);
        drift.Unexpected();Assert.Equal(26.84,drift.Snapshot().EstimateMm,5);
        drift.Reset(1,pose,"landmark",timestamp:1400);
        Assert.Equal(0,drift.EstimateAt(1,1400));Assert.Equal(1.84,drift.EstimateAt(1,1300)!.Value,5);
        Assert.Null(drift.EstimateAt(2,1400));Assert.Null(drift.EstimateAt(1,2000));
    }
}
