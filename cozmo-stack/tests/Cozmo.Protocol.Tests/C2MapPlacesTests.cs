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
public sealed class C2MapPlacesTests
{
    private static JsonElement Data(JsonElement reply)=>reply.GetProperty("result").GetProperty("structuredContent");
    private static CozmoEngineOptions Options(string? directory=null,bool enabled=true)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
        FilesPath=directory??new CozmoEngineOptions().FilesPath,C2=new CozmoC2Settings {MapPlaces=enabled,MapReanchor=enabled,ObstacleMemory=enabled,MapSave=directory is not null,MapImage=enabled}
    };
    private static void SeeCharger(Fixture f,uint frame,float x)
    {
        for(uint i=0;i<4;i++){f.Motors();f.Image(frame+i,cube:true,cubeX:x,markerObjectType:ObjectType.Charger_Basic);}
    }
    [Fact]
    public async Task PlaceSurvivesArchiveAndFreshLandmarkReanchorsItAndTheMapRendersItsLabel()
    {
        using var directory= new TempDirectory();
        RoomPose saved;
        using(var first=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory.Path)))
        using(first.Rig.Robot.OpenRoomMapSession())
        using(var bridge=new CozmoBridge(first.Rig.Robot))
        {
            SeeCharger(first,700,150);first.X=30;first.Y=20;first.Motors();
            var result=await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Kitchen","note":"doorway"}""");
            Assert.Equal("confirmed",result.GetProperty("status").GetString());
            var place=Assert.Single(first.Rig.Engine.RoomMap.Places(first.Robot));
            saved=place.Place.Pose;
            Assert.Equal(30,saved.XMm,2);Assert.Equal(20,saved.YMm,2);
        }
        using(var second=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory.Path)))
        using(second.Rig.Robot.OpenRoomMapSession())
        using(var bridge=new CozmoBridge(second.Rig.Robot))
        {
            second.Motors();await using var client=new McpServerTests.Client(bridge);await client.Initialize();
            var old=Assert.Single(Data(await client.Tool("list-places",new {})).GetProperty("report").GetProperty("places").EnumerateArray());
            Assert.False(old.GetProperty("anchored").GetBoolean());Assert.Equal("doorway",old.GetProperty("place").GetProperty("note").GetString());
            int mark=second.Rig.Mark();var unanchored=Data(await client.Tool("go-to-place",new {name="kitchen"}));
            Assert.Contains("not anchored",unanchored.GetProperty("detail").GetString()!);
            Assert.Empty(second.Rig.SentSince(mark).OfType<ExecutePath>());
            var detached=Data(await client.Tool("get_map",new {render=true}));
            Assert.Equal(1,Assert.Single(detached.GetProperty("image").GetProperty("unanchoredLayers").EnumerateArray()).GetProperty("places").GetInt32());
            SeeCharger(second,800,195);
            var now=Assert.Single(second.Rig.Engine.RoomMap.Places(second.Robot));
            Assert.True(now.Anchored);Assert.Equal(saved,now.Place.Pose);
            var layer=Assert.Single(second.Rig.Engine.RoomMap.Snapshot(second.Robot),layer=>layer.Origin==now.Origin);
            Assert.Equal(layer.ToCurrent!.Value.Apply(saved),now.CurrentPose!.Value);
            Assert.True(Math.Abs(now.CurrentPose.Value.XMm-saved.XMm)>10);
            var rendered=await client.Tool("get_map",new {render=true,radiusMm=500});var info=Data(rendered).GetProperty("image");
            var drawn=Assert.Single(info.GetProperty("places").EnumerateArray());Assert.Equal("Kitchen",drawn.GetProperty("name").GetString());
            var bytes=Convert.FromBase64String(rendered.GetProperty("result").GetProperty("content")[1].GetProperty("data").GetString()!);
            var image=StbImageSharp.ImageResult.FromMemory(bytes,StbImageSharp.ColorComponents.RedGreenBlue);
            Assert.Contains(Enumerable.Range(0,image.Data.Length/3),i=>image.Data[i*3]==0x73&&image.Data[i*3+1]==0xFF&&image.Data[i*3+2]==0xB0);
            Assert.Equal("llm",old.GetProperty("place").GetProperty("source").GetString());
            Assert.NotEqual(Guid.Empty,old.GetProperty("place").GetProperty("placeId").GetGuid());
            Assert.Equal("confirmed",Data(await client.Tool("forget-place",new {name="Kitchen"})).GetProperty("status").GetString());
            Assert.Empty(second.Rig.Engine.RoomMap.Places(second.Robot));
        }
        using(var third=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory.Path)))
        using(third.Rig.Robot.OpenRoomMapSession())Assert.Empty(third.Rig.Engine.RoomMap.Places(third.Robot));
    }

    [Fact]
    public async Task FloorPixelLabelUsesStampedGroundPointAndNativeDriveToPose()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.15f;f.Motors();f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        using var bridge=new CozmoBridge(f.Rig.Robot);f.Image(700);Assert.Equal(700u,bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        var ground=(await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""")).GetProperty("report");
        var partial=await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"bad","imageId":700}""");
        Assert.Equal("not-admitted",partial.GetProperty("status").GetString());
        var label=await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk","imageId":700,"x":160,"y":120}""");
        Assert.Equal("confirmed",label.GetProperty("status").GetString());
        var place=Assert.Single(f.Rig.Engine.RoomMap.Places(f.Robot)).CurrentPose!.Value;
        Assert.Equal(ground.GetProperty("worldPoint").GetProperty("xMm").GetDouble(),place.XMm,5);
        using var cancel=new CancellationTokenSource();
        var pending=BridgeCommandTests.Invoke(bridge,"go-to-place","""{"name":"Desk"}""",cancel.Token);
        var runner=Assert.IsType<DriveToPoseAction>(f.Robot.ActionList.GetCurrentAction());
        double bearing=Math.Atan2(place.YMm,place.XMm);
        double distance=Math.Sqrt(place.XMm*place.XMm+place.YMm*place.YMm);
        Assert.Equal(Math.Max(0,distance-60)*Math.Cos(bearing),runner.Goal!.Translation.X,3);
        Assert.Equal(Math.Max(0,distance-60)*Math.Sin(bearing),runner.Goal!.Translation.Y,3);
        Assert.Equal(bearing,runner.Goal.AngleAroundZ,3);
        f.Robot.ActionList.Cancel(runner.Tag);f.Rig.Tick();
        var stopped=await pending.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1,stopped.GetProperty("report").GetProperty("attempts").GetInt32());
        Assert.Contains("Stopped at",stopped.GetProperty("detail").GetString()!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlannerRefusalScansOnceAndRetriesOnlyWithoutSafetyInterruption(bool cliff)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=200;f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""")).GetProperty("status").GetString());
        f.X=0;f.Motors();f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var owner=f.Robot;uint stamp=owner.StoredState!.Timestamp;
        owner.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,[new(-80,-80),new(80,-80),new(80,80),new(-80,80)],
            new CliffMapData(new(1,0),stamp));
        var completed=new System.Collections.Concurrent.ConcurrentQueue<RobotCompletedAction>();
        owner.ActionList.RegisterActionEndedCallback(completed.Enqueue);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var task=BridgeCommandTests.Invoke(bridge,"go-to-place","""{"name":"Desk"}""",cancel.Token);
        uint image=900;bool stopped=false;
        for(int tick=0;tick<350&&!task.IsCompleted;tick++)
        {
            if(cliff&&!stopped&&owner.ActionList.GetCurrentAction() is NativeTurnInPlaceRunner)
            {
                f.Rig.Data(new RobotStopped{Field0=1});
                f.Rig.Data(new CliffEvent{Timestamp=owner.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});
                f.Rig.Tick();stopped=true;
            }
            f.Motors(stopped?RobotStatusFlag.CliffDetected:0);f.Image(image++);
            if(f.M.GetNativePlanners().Lattice is {} lattice&&lattice.CheckPlanningStatus==1)
                Assert.True(SpinWait.SpinUntil(()=>lattice.CheckPlanningStatus!=1,TimeSpan.FromSeconds(10)));
            await Task.Delay(10);
        }
        var result=await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cliff?1:2,result.GetProperty("report").GetProperty("attempts").GetInt32());
        Assert.Equal(0x03000013u,result.GetProperty("engineResult").GetUInt32());
        Assert.Equal(cliff?1:2,completed.Count(c=>c.ActionType==12&&c.Result==0x03000013u));
        if(cliff){Assert.True(stopped);Assert.Contains("cliff",result.GetProperty("detail").GetString()!);}
        else Assert.Equal(5,completed.Count(c=>c.ActionType==0x28&&c.Result==0&&c.Tag<=1_000_000));
    }

    [Fact]
    public async Task BaselineRefusesLabelsWithoutChangingMap()
    {
        Assert.DoesNotContain(CozmoC2Settings.MapPlacesName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.MapPlacesName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(enabled:false));f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""")).GetProperty("status").GetString());
        Assert.Empty(f.Rig.Engine.RoomMap.Places(f.Robot));
    }

    private sealed class PlaceClock:TimeProvider
    {
        internal DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    [Fact]
    public async Task ExplicitDuplicateMoveAndMissingPreserveIdentityAndEmitEvents()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=300;f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        async Task<JsonElement> Label()=>await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""");
        Assert.Equal("confirmed",(await Label()).GetProperty("status").GetString());
        var created=Assert.Single(f.Rig.Engine.RoomMap.Places(f.Robot)).Place;
        f.X=350;f.Motors();
        Assert.Equal("confirmed",(await Label()).GetProperty("report").GetProperty("change").GetString());
        var confirmed=Assert.Single(f.Rig.Engine.RoomMap.Places(f.Robot)).Place;
        Assert.Equal(created.PlaceId,confirmed.PlaceId);Assert.Equal(created.CreatedAt,confirmed.CreatedAt);
        Assert.Equal(2,confirmed.ConfirmCount);Assert.NotNull(confirmed.UncertaintyMm);
        f.X=550;f.Motors();
        Assert.Equal("moved",(await Label()).GetProperty("report").GetProperty("change").GetString());
        var moved=Assert.Single(f.Rig.Engine.RoomMap.Places(f.Robot)).Place;
        Assert.Equal(created.PlaceId,moved.PlaceId);Assert.Equal(3,moved.ConfirmCount);
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"confirm-place","""{"label":"desk","present":false}""")).GetProperty("status").GetString());
        Assert.Equal(1,Assert.Single(f.Rig.Engine.RoomMap.Places(f.Robot)).Place.MissingCount);
        var events=bridge.ReadEvents().GetProperty("events").EnumerateArray().ToArray();
        Assert.Contains(events,e=>e.GetProperty("type").GetString()=="place-moved"&&e.GetProperty("significant").GetBoolean());
        Assert.Contains(events,e=>e.GetProperty("type").GetString()=="place-missing"&&e.GetProperty("significant").GetBoolean());
    }

    [Fact]
    public async Task NearbyOnlyFiresOnFacingEntryAndRearmsOutsideLargerRadius()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=300;f.Motors();
        var clock=new PlaceClock();using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""");
        f.Motors();f.Motors();
        Assert.DoesNotContain(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="place-nearby");
        f.X=-200;f.Yaw=0;f.Motors();f.Motors();
        int Count()=>bridge.ReadEvents().GetProperty("events").EnumerateArray().Count(e=>e.GetProperty("type").GetString()=="place-nearby");
        Assert.Equal(0,Count());
        f.X=100;f.Yaw=MathF.PI;f.Motors();f.Motors();Assert.Equal(0,Count());
        f.Yaw=0;f.Motors();f.Motors();Assert.Equal(1,Count());
        clock.Now+=TimeSpan.FromMinutes(3);f.Motors();f.Motors();Assert.Equal(1,Count());
        f.X=-50;f.Motors();f.Motors();f.X=100;f.Motors();f.Motors();Assert.Equal(1,Count());
        f.X=-200;f.Motors();f.Motors();f.X=100;f.Motors();f.Motors();Assert.Equal(2,Count());
        var context=Assert.Single(bridge.GetContext().GetProperty("places").EnumerateArray());
        Assert.Equal(200,context.GetProperty("distanceMm").GetDouble(),1);
        f.X=-1000;f.Motors();f.Motors();
        Assert.Empty(bridge.GetContext().GetProperty("places").EnumerateArray());
        var near=await BridgeCommandTests.Invoke(bridge,"list-places","""{"near":true,"limit":1}""");
        Assert.Empty(near.GetProperty("report").GetProperty("places").EnumerateArray());
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task NativeReplayReturnsFromOneMetreAndFacesPlaceAtRequestedStopShort(bool floorRing,bool session13)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(),preloadAnimations:true);
        var noAnimation=(AnimationTrigger)0x23F;
        f.Rig.Robot.Animations.DrivingAnimations.Push(new(noAnimation,noAnimation,noAnimation),"PlaceReplay");
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=300;f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""")).GetProperty("status").GetString());
        f.X=session13?40:floorRing?170:-700;f.Y=150;f.Yaw=MathF.PI/2;f.Motors();f.Y=0;f.Yaw=0;f.Motors();
        var seamHazards=new List<MappedHazard>();
        if(session13)
        {
            // Reconstructed from session 13's P1 floorboard-seam report, not
            // an exact captured polygon dump: parallel lines across a 20cm path.
            foreach(int x in new[]{85,135,185})
            {
                Vec2[] polygon=[new(x,-10),new(x,10)];
                seamHazards.Add(new(default,MemoryMapContentType.InterestingEdge,null,polygon,polygon,0));
            }
            var map=f.M.World.Maps.Current!;
            map.ReadC2Hazards=()=>seamHazards.ToArray();
            // A model of prior continuous floor travel across these local
            // seam fragments; unlike the old heuristic, parallelism alone
            // does not admit a crossing.
            for(int x=-100,i=0;x<=300;x+=5,i++)
            {
                var state=f.Rig.MakeState(RobotStatusFlag.AreWheelsMoving,
                    origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,x:x,y:0);
                state.Timestamp=(uint)(i*30+1);
                map.ObserveC2EdgeTravel(state,true);
            }
            Assert.All(map.PlanningHazards(),h=>Assert.True(h.Crossable));
            // Native PlannerRunMode 0x005008E4 -> SetIsSynchronous 0x004FFF34:
            // test geometry and native path lifecycle without racing the FIFO
            // worker against the fixture's accelerated four-second engine clock.
            f.M.GetNativePlanners().Lattice!.F5=true;
        }
        else if(floorRing) f.M.World.Maps.Current!.ReadC2Hazards=()=>SessionEightPlanningTests.FloorRing(170,crossable:true);
        var mark=f.Rig.Mark();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending=BridgeCommandTests.Invoke(bridge,"go-to-place","""{"name":"Desk"}""",timeout.Token);
        for(int tick=0;tick<150&&!pending.IsCompleted&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any();tick++)
        {
            f.Motors();await Task.Delay(10);
        }
        if(!f.Rig.SentSince(mark).OfType<ExecutePath>().Any())
        {
            string hazards=string.Join(";",f.M.World.Maps.Current!.PlanningHazards().Select(h=>$"{h.Type}:{h.Crossable}:{h.CurrentPolygon?[0]}"));
            string diagnosticResult=pending.IsCompletedSuccessfully?pending.Result.GetRawText():"pending";
            Assert.Fail($"No path: frame={f.Robot.PoseFrameId}, hazards={hazards}, result={diagnosticResult}\n"+string.Join("\n",f.Rig.Log.Where(l=>l.Contains("Planner")||l.Contains("C2:map-obstacle-memory")).TakeLast(80)));
        }
        var path=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        // Replay each sent wire segment, including the firmware's current
        // segment index so the native doler can send any subsequent segments.
        f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});f.Motors();
        if(session13)
        {
            Vec2[] fresh=[new(155,-10),new(155,10)];
            seamHazards.Add(new(default,MemoryMapContentType.InterestingEdge,null,fresh,fresh,0));
            f.Motors();f.Motors();
            Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        }
        int count=(int)f.Rig.Robot.Motion.Path.DoleSegmentCount;
        for(int segment=0;segment<count;segment++)
        {
            var wire=f.Rig.SentSince(mark).Where(m=>m is AppendPathSegmentLine or AppendPathSegmentArc or AppendPathSegmentPointTurn).ToArray();
            Assert.True(wire.Length>segment,$"Missing wire segment {segment}/{count}");
            float x=0,y=0;
            switch(wire[segment])
            {
                case AppendPathSegmentLine line:x=line.XEndMm;y=line.YEndMm;f.Yaw=MathF.Atan2(line.YEndMm-line.YStartMm,line.XEndMm-line.XStartMm);break;
                case AppendPathSegmentArc arc:
                    float angle=arc.StartRad+arc.SweepRad;x=arc.XCenterMm+arc.RadiusMm*MathF.Cos(angle);
                    y=arc.YCenterMm+arc.RadiusMm*MathF.Sin(angle);f.Yaw=angle+MathF.Sign(arc.SweepRad)*MathF.PI/2;break;
                case AppendPathSegmentPointTurn turn:x=turn.XMm;y=turn.YMm;f.Yaw=turn.TargetAngleRad;break;
            }
            // Native drive-centre offset (-20 mm from published body pose).
            f.X=x+20*MathF.Cos(f.Yaw);f.Y=y+20*MathF.Sin(f.Yaw);
            var state=f.Rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos,
                origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,x:f.X,y:f.Y,head:f.Head,liftAngle:f.Lift);
            state.Pose.Angle=f.Yaw;state.CurrPathSegment=checked((sbyte)segment);f.Rig.Data(state);f.Rig.Tick();
        }
        f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});
        for(int tick=0;tick<100&&!pending.IsCompleted;tick++){f.Motors();await Task.Delay(5);}
        var report=(await pending.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(0u,report.GetProperty("engineResult").GetUInt32());
        var result=report.GetProperty("report");var final=result.GetProperty("lastPose");
        Assert.InRange(Math.Abs(final.GetProperty("xMm").GetDouble()-240),0,5);
        Assert.InRange(Math.Abs(final.GetProperty("yMm").GetDouble()),0,5);
        Assert.InRange(Math.Abs(final.GetProperty("headingRad").GetDouble()),0,.05);
        Assert.Equal(60,result.GetProperty("stopShortMm").GetDouble());
        Assert.True(result.TryGetProperty("uncertaintyMm",out var uncertainty)&&uncertainty.ValueKind==JsonValueKind.Number);
    }

    [Fact]
    public async Task LabelRefusesReturnedGroundPointNowOneAndAHalfMetresAway()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.15f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        using var bridge=new CozmoBridge(f.Rig.Robot);f.Image(700);bridge.GetCameraImage();
        var floor=(await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""")).GetProperty("report");
        f.X=(float)(floor.GetProperty("worldPoint").GetProperty("xMm").GetDouble()-1500);f.Motors();
        var result=await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Far","imageId":700,"x":160,"y":120}""");
        Assert.Equal("not-admitted",result.GetProperty("status").GetString());
        Assert.Contains("exceeds 500 mm from current robot",result.GetProperty("detail").GetString()!);
        Assert.Empty(f.Rig.Engine.RoomMap.Places(f.Robot));
    }

    [Fact]
    public void LegacyPlaceMetadataIsNormalizedWithoutChangingItsPose()
    {
        const string legacy="""{"Name":"Desk","Note":"corner","Pose":{"XMm":30,"YMm":40,"HeadingRad":0},"LabelledAt":"2026-11-30T12:00:00Z"}""";
        var old=JsonSerializer.Deserialize<RoomPlace>(legacy)!;
        Assert.True(old.Valid);
        var upgraded=old.NormalizeLegacy();
        Assert.NotEqual(Guid.Empty,upgraded.PlaceId);Assert.Equal(old.Pose,upgraded.Pose);
        Assert.Equal(old.LabelledAt,upgraded.CreatedAt);Assert.Equal(old.LabelledAt,upgraded.LastConfirmedAt);
        Assert.Equal("llm",upgraded.Source);Assert.Equal(1,upgraded.ConfirmCount);Assert.Equal(0,upgraded.MissingCount);
        Assert.Null(upgraded.UncertaintyMm);
        Assert.Equal(upgraded,JsonSerializer.Deserialize<RoomPlace>(JsonSerializer.Serialize(upgraded))!.NormalizeLegacy());
    }

    private sealed class TempDirectory:IDisposable
    {
        internal string Path{get;}=Directory.CreateTempSubdirectory("cozmo-places-").FullName;
        public void Dispose()=>Directory.Delete(Path,true);
    }

    [Fact]
    public async Task KeepOutPlaceIsHardAndExplicitlyCleared()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=200;f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk","keepOut":true}""")).GetProperty("status").GetString());
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk","keepOut":true,"radiusMm":30}""")).GetProperty("status").GetString());
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""")).GetProperty("status").GetString());
        var world=f.M.World;var map=world.Maps.Current!;
        var zone=Assert.Single(map.ReadC2KeepOutZones!());Assert.Equal(30,zone.RadiusMm);
        var obb=Path.GetFullPath(Path.Combine(PickupPyramidNativeExecutionTests.Resources(),"..",".."));
        var environment=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        Assert.True(environment.ImportBlockWorldObstaclesWithCarrying(world,()=>LatticeCarryingState.FromRaw(null),false));
        Assert.True(environment.IsInCollision(200,0,0));Assert.True(map.HasPlanningCollisionRay(new(0,0),new(300,0)));
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk","keepOut":false}""")).GetProperty("status").GetString());
        Assert.Empty(map.ReadC2KeepOutZones!());
        Assert.True(environment.ImportBlockWorldObstaclesWithCarrying(world,()=>LatticeCarryingState.FromRaw(null),false));
        Assert.False(environment.IsInCollision(200,0,0));Assert.False(map.HasPlanningCollisionRay(new(0,0),new(300,0)));
    }

    [Fact]
    public async Task NewKeepOutAlongFollowingPathClearsAndReplans()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(),preloadAnimations:true);
        var noAnimation=(AnimationTrigger)0x23F;
        f.Rig.Robot.Animations.DrivingAnimations.Push(new(noAnimation,noAnimation,noAnimation),"PlaceHazardReplay");
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=300;f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Desk"}""")).GetProperty("status").GetString());
        f.X=0;f.Motors();int mark=f.Rig.Mark();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending=BridgeCommandTests.Invoke(bridge,"go-to-place","""{"name":"Desk"}""",timeout.Token);
        for(int tick=0;tick<150&&!pending.IsCompleted&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any();tick++)
        {f.Motors();await Task.Delay(10);}
        var original=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        f.Rig.Data(new PathFollowingEvent{EventId=original.EventId,EventType=(byte)PathEventType.Started});f.Motors();
        var map=f.M.World.Maps.Current!;
        map.ReadC2KeepOutZones=()=>[new(Guid.Empty,"new exclusion",new(260,0),30)];
        int changed=f.Rig.Mark();
        for(int tick=0;tick<20&&!f.Rig.SentSince(changed).OfType<ClearPath>().Any();tick++){f.Motors();await Task.Delay(10);}
        Assert.NotEmpty(f.Rig.SentSince(changed).OfType<ClearPath>());
        timeout.Cancel();f.Motors();await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FloorLabelRetainsGeometryAndRecomputesDriftOnRead()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options());
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.15f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        using var bridge=new CozmoBridge(f.Rig.Robot);f.Image(700);bridge.GetCameraImage();
        var ground=(await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""")).GetProperty("report");
        double pixel=ground.GetProperty("onePixelUncertaintyMm").GetDouble();
        var owner=f.Robot;uint stamp=owner.StoredState!.Timestamp;
        var before=owner.C2Drift.Snapshot().EstimateMm;
        owner.C2Drift.Observe(owner.CurrentOriginId,new(10,0,0),new RobotState{Timestamp=stamp+100,PoseFrameId=owner.PoseFrameId,LwheelSpeedMmps=42,RwheelSpeedMmps=134,Gyro=new GyroData{Z=0}});
        Assert.True(owner.C2Drift.Snapshot().EstimateMm>before);
        var floor=await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Floor","imageId":700,"x":160,"y":120}""");
        Assert.Equal("confirmed",floor.GetProperty("status").GetString());
        var pose=await BridgeCommandTests.Invoke(bridge,"label-place","""{"name":"Here"}""");
        Assert.Equal("confirmed",pose.GetProperty("status").GetString());
        var places=owner.Engine.RoomMap.Places(owner);
        Assert.Equal(pixel+owner.C2Drift.EstimateMm,places.Single(p=>p.Place.Name=="Floor").Place.UncertaintyMm!.Value,5);
        Assert.Equal(owner.C2Drift.Snapshot().EstimateMm,places.Single(p=>p.Place.Name=="Here").Place.UncertaintyMm!.Value,5);
        Assert.Equal(pixel,places.Single(p=>p.Place.Name=="Floor").Place.LabelGeometryUncertaintyMm!.Value,5);
        owner.C2Drift.Reset(owner.CurrentOriginId,new(10,0,0),"landmark");
        places=owner.Engine.RoomMap.Places(owner);
        Assert.Equal(pixel,places.Single(p=>p.Place.Name=="Floor").Place.UncertaintyMm!.Value,5);
        Assert.Equal(0,places.Single(p=>p.Place.Name=="Here").Place.UncertaintyMm!.Value,5);
    }
}
