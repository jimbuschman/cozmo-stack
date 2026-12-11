using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2CustomObjectsTests
{
    private const string BoxArgs="""
        {"label":"Desk box","kind":"box","markers":["Sdk2Circles","Sdk3Circles","Sdk4Circles","Sdk5Circles","Sdk2Diamonds","Sdk3Diamonds"],
         "sizes":{"depthMm":60,"widthMm":80,"heightMm":60,"markerWidthMm":32,"markerHeightMm":32},"unique":true}
        """;
    private static CozmoEngineOptions Options(string path,bool enabled=true,bool mapPlaces=false,bool pickup=false,bool markGone=false,bool outcomeConfirm=false,bool worldFacts=false,bool localize=false)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=path,
        C2=CozmoC2Settings.Baseline with {CustomObjects=enabled,MapImage=enabled,MapPlaces=mapPlaces,CustomPickup=pickup,CarryGuard=pickup,MarkGone=markGone,OutcomeConfirm=outcomeConfirm,WorldFacts=worldFacts,CustomLocalize=localize}
    };
    private sealed class TempFolder:IDisposable
    {
        internal string Path{get;}=Directory.CreateTempSubdirectory("cozmo-custom-").FullName;
        public void Dispose()=>Directory.Delete(Path,true);
    }
    private static async Task<CustomObjectDefinition> Define(Fixture f,CozmoBridge bridge)
    {
        var result=await BridgeCommandTests.Invoke(bridge,"define-custom-object",BoxArgs);
        Assert.True(result.TryGetProperty("status",out var status)&&status.GetString()=="confirmed",result.GetRawText());
        return Assert.Single(f.Robot.C2CustomObjectDefinitions);
    }
    private static void Prepare(Fixture f)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.15f;f.Motors();
        f.Robot.HandleFirmwareVersion(new FirmwareVersion {Signature=System.Text.Encoding.UTF8.GetBytes("{\"sim\":true}")});
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
    }

    private static void Frame(Fixture f,CustomObjectDefinition definition,uint id,float? x,float y=0,double markerRotation=0)
    {
        var vision=f.M.Vision;vision.Enabled=true;vision.ModeEnableMask=1<<1;vision.Schedules=AllVisionModesSchedule.InitDefaultSchedules();
        uint stamp=f.Robot.StoredState!.Timestamp;
        f.Rig.Data(new ImageImuData{ImageId=id,RateX=0,RateY=0,RateZ=0,Line2Number=239});
        f.Rig.Data(new ImageImuData{ImageId=id+10000,RateX=0,RateY=0,RateZ=0,Line2Number=239});f.Rig.Tick();
        var cal=vision.Calibration!;var image=new GrayImage(cal.Columns,cal.Rows);image.Fill(150);
        if(x is float distance)
        {
            using var hist=HistRobotState.From(f.Robot.GetCheckedMainPose(),f.Robot.StoredState!);
            using var camera=f.Robot.CopyHistoricalCameraPose(hist);using var flat=camera.GetWithRespectToRoot();
            using var obj=new Pose3d(Rotation3d.Identity,new Vec3(distance,y,definition.HeightMm/2));
            var model=new CameraModel(cal,flat);
            var marker=definition.MakeMarkers()[0];
            var corners=marker.Corners3d().Select(p=>obj.Apply(marker.PoseOnObject.Apply(Mat3.AboutY(markerRotation)*p))).Select(p=>model.Project(p)).ToArray();
            Assert.All(corners,p=>Assert.True(p is {} pt&&pt.X>=0&&pt.X<cal.Columns&&pt.Y>=0&&pt.Y<cal.Rows));
            var lib=MarkerLibrary.Embedded;
            MarkerRenderer.Draw(image,lib,MarkerRenderer.RowForCode(lib,marker.Code),corners.Select(p=>p!.Value).ToArray());
        }
        f.Rig.CameraGrayFrame(id,stamp,image.Pixels);vision.WaitForProcessorIdle();f.Rig.Engine.VisionUpdateAllResultsFailed!();f.Rig.Tick();
    }

    [Fact]
    public async Task LegacyCustomDefinitionGetsIdentityOnlyWhenFactBindsWithoutRetiringPose()
    {
        using var dir=new TempFolder();
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path)))
        using(var b=new CozmoBridge(f.Rig.Robot))
        {
            Prepare(f);
            Assert.Equal(Guid.Empty,(await Define(f,b)).DefinitionId);
        }
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path,worldFacts:true)))
        using(var b=new CozmoBridge(f.Rig.Robot))
        {
            Prepare(f);var definition=Assert.Single(f.Robot.C2CustomObjectDefinitions);
            Assert.Equal(Guid.Empty,definition.DefinitionId);
            for(uint i=700;i<705;i++){f.Motors();Frame(f,definition,i,150);}
            var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==definition.Type));
            var reply=await BridgeCommandTests.Invoke(b,"remember-fact",JsonSerializer.Serialize(new {text="legacy marker",objectId=obj.ObjectId}));
            Assert.Equal("confirmed",reply.GetProperty("status").GetString());
            Assert.NotEqual(Guid.Empty,definition.DefinitionId);
            Assert.Same(obj,f.M.World.GetLocatedObjectById(obj.ObjectId));
        }
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path,worldFacts:true)))
        using(var b=new CozmoBridge(f.Rig.Robot))
        {
            Assert.NotEqual(Guid.Empty,Assert.Single(f.Robot.C2CustomObjectDefinitions).DefinitionId);
            var reply=await BridgeCommandTests.Invoke(b,"list-facts","{}");
            Assert.False(Assert.Single(reply.GetProperty("report").GetProperty("facts").EnumerateArray()).GetProperty("orphaned").GetBoolean());
        }
    }

    [Fact]
    public async Task FactBoundToForgottenCustomDefinitionStaysOrphanedAfterSlotReuseAndRestart()
    {
        using var dir=new TempFolder();Guid factId,definitionId;
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,worldFacts:true)))
        using(var b=new CozmoBridge(f.Rig.Robot))
        {
            Prepare(f);var definition=await Define(f,b);definitionId=definition.DefinitionId;Assert.NotEqual(Guid.Empty,definitionId);
            for(uint i=700;i<705;i++){f.Motors();Frame(f,definition,i,150);}
            var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==definition.Type));
            var remembered=await BridgeCommandTests.Invoke(b,"remember-fact",JsonSerializer.Serialize(new {text="marker measured 16mm",tag="object",objectId=obj.ObjectId}));
            Assert.Equal("confirmed",remembered.GetProperty("status").GetString());
            var fact=remembered.GetProperty("report").GetProperty("fact");
            factId=fact.GetProperty("factId").GetGuid();Assert.False(fact.GetProperty("orphaned").GetBoolean());
            var forgotten=await BridgeCommandTests.Invoke(b,"forget-custom-object","""{"label":"Desk box"}""");
            Assert.Equal("confirmed",forgotten.GetProperty("status").GetString());
            var list=await BridgeCommandTests.Invoke(b,"list-facts","{}");
            Assert.True(Assert.Single(list.GetProperty("report").GetProperty("facts").EnumerateArray()).GetProperty("orphaned").GetBoolean());
            var replacement=await Define(f,b);Assert.Equal(definition.Type,replacement.Type);Assert.NotEqual(definitionId,replacement.DefinitionId);
        }
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,worldFacts:true)))
        using(var b=new CozmoBridge(f.Rig.Robot))
        {
            var list=await BridgeCommandTests.Invoke(b,"list-facts","{}");
            var fact=Assert.Single(list.GetProperty("report").GetProperty("facts").EnumerateArray());
            Assert.Equal(factId,fact.GetProperty("factId").GetGuid());
            Assert.True(fact.GetProperty("orphaned").GetBoolean());
            Assert.Equal("Desk box",fact.GetProperty("objectLabel").GetString());
        }
    }

    [Fact]
    public async Task MarkGoneRetiresOnlyCustomLocationAndKeepsDefinition()
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,markGone:true));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var definition=await Define(f,bridge);
        for(uint i=700;i<705;i++){f.Motors();Frame(f,definition,i,150);}
        var cube=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==definition.Type));
        var id=cube.ObjectId;uint stamp=f.Robot.StoredState!.Timestamp;
        while(unchecked(f.Robot.StoredState!.Timestamp-stamp)<=1200)f.Motors();
        var result=await BridgeCommandTests.Invoke(bridge,"mark-object-gone",JsonSerializer.Serialize(new {objectId=id,reason="Marker no longer at its former position"}));
        Assert.Equal("confirmed",result.GetProperty("status").GetString());
        Assert.Null(f.M.World.GetLocatedObjectById(id));
        Assert.Same(definition,Assert.Single(f.Robot.C2CustomObjectDefinitions));
        var listed=await BridgeCommandTests.Invoke(bridge,"list-custom-objects","{}");
        Assert.False(Assert.Single(listed.GetProperty("report").GetProperty("objects").EnumerateArray()).GetProperty("located").GetBoolean());
        for(uint i=710;i<715;i++){f.Motors();Frame(f,definition,i,170);}
        Assert.Contains(f.M.World.LocatedObjects,o=>o.Type==definition.Type&&o.IsLocated);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeeingTheLightAfterAPickUpBringsTheOldMapBack(bool localize)
    {
        // Operator 2026-12-10: "why would we clear the map every single time?" C2:custom-localize makes a unique
        // custom object a landmark like a cube: after a delocalize, re-seeing it rejoins the old origin.
        using var dir=new TempFolder();
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,localize:localize));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var definition=await Define(f,bridge);
        uint image=700;
        for(int i=0;i<6;i++){f.Motors();Frame(f,definition,image++,150);}
        uint first=f.Robot.CurrentOriginId;
        Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==definition.Type&&o.OriginId==first));
        using(f.Rig.Engine.EnterSynchronousOwner())f.Robot.Delocalize(false);
        uint second=f.Robot.CurrentOriginId;
        Assert.NotEqual(first,second);
        Assert.Equal(localize,f.M.World.LocatedObjects.Any(o=>o.Type==definition.Type&&o.OriginId==first)); // stock drops an origin with no cube
        for(int i=0;i<8;i++){for(int j=0;j<3;j++)f.Motors();Frame(f,definition,image++,150);}
        var lights=f.M.World.LocatedObjects.Where(o=>o.Type==definition.Type).ToArray();
        if(localize)
        {
            var light=Assert.Single(lights);
            Assert.Equal(f.Robot.CurrentOriginId,light.OriginId);
            Assert.Equal(light.ObjectId,f.M.World.LocalizedToObjectId);
            Assert.Contains(CozmoC2Settings.CustomLocalizeName,f.Rig.Engine.Options.C2.ActiveExtensions);
        }
        else Assert.DoesNotContain(lights,o=>o.OriginId==first);
    }

    [Fact]
    public async Task RenderedBoxIsSeenWithNativeIdMovesAndMissingRequiresVisibleWindow()
    {
        using var dir=new TempFolder();
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var definition=await Define(f,bridge);
        uint image=700;
        for(int i=0;i<4;i++){f.Motors();Frame(f,definition,image++,150);}
        var world=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==definition.Type));
        Assert.Equal(ObjectFamily.CustomObject,world.Family);Assert.True(world.IsPoseConfirmed);Assert.InRange(world.Pose.Translation.X,148,152);
        uint id=world.ObjectId;
        var initial=Assert.Single(bridge.GetState().GetProperty("customObjects").EnumerateArray());
        Assert.Equal("Desk box",initial.GetProperty("label").GetString());Assert.Equal(id,initial.GetProperty("objectId").GetUInt32());
        Assert.Single(bridge.GetContext().GetProperty("customObjects").EnumerateArray());
        Assert.Contains(bridge.GetMap(500,16,true).Metadata.GetProperty("objects").EnumerateArray(),o=>o.GetProperty("label").GetString()=="Desk box");
        int Count(string type)=>bridge.ReadEvents().GetProperty("events").EnumerateArray().Count(e=>e.GetProperty("type").GetString()==type);
        Assert.Equal(1,Count("custom-object-seen"));
        for(int i=0;i<5;i++){f.Motors();Frame(f,definition,image++,300);}
        Assert.Equal(1,Count("custom-object-moved"));
        Assert.Equal(id,Assert.Single(f.Robot.C2CustomSightings).ObjectId);
        // Frames while facing away do not imply a missing object: side-on (robot run 20261210-000900 counted the
        // light at 99 degrees off as visible) and turned round.
        foreach(var away in new[]{MathF.PI/2,MathF.PI})
        {
            f.Yaw=away;f.Motors();
            for(int i=0;i<8;i++){for(int j=0;j<10;j++)f.Motors();Frame(f,definition,image++,null);}
            Assert.Equal(0,Count("custom-object-missing"));
        }
        f.Yaw=0;f.Motors();f.Motors();
        for(int i=0;i<9;i++){for(int j=0;j<10;j++)f.Motors();Frame(f,definition,image++,null);}
        Assert.Equal(1,Count("custom-object-missing"));
        Assert.True(Assert.Single(f.Robot.C2CustomSightings).Missing);
    }

    [Fact]
    public async Task DefinitionsPersistAndBaselineDoesNotInstallThem()
    {
        using var dir=new TempFolder();ObjectType type;
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path)))
        using(var bridge=new CozmoBridge(f.Rig.Robot))
        {
            type=(await Define(f,bridge)).Type;
            Assert.True(File.Exists(Path.Combine(dir.Path,"custom-objects.json")));
            var duplicate=await BridgeCommandTests.Invoke(bridge,"define-custom-object",BoxArgs);
            Assert.Equal("confirmed",duplicate.GetProperty("status").GetString());Assert.Equal("redefined",duplicate.GetProperty("report").GetProperty("change").GetString());
        }
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path)))
        using(var bridge=new CozmoBridge(f.Rig.Robot))
        {
            Assert.Equal(type,Assert.Single(f.Robot.C2CustomObjectDefinitions).Type);
            var result=await BridgeCommandTests.Invoke(bridge,"list-custom-objects","{}");
            Assert.Single(result.GetProperty("report").GetProperty("definitions").EnumerateArray());
        }
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path,false)))
        using(var bridge=new CozmoBridge(f.Rig.Robot))
        {
            Assert.Empty(f.Robot.C2CustomObjectDefinitions);
            Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(bridge,"define-custom-object",BoxArgs)).GetProperty("status").GetString());
            Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(bridge,"forget-custom-object","""{"label":"Desk box"}""")).GetProperty("status").GetString());
        }
        Assert.DoesNotContain(CozmoC2Settings.CustomObjectsName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.CustomObjectsName,CozmoC2Settings.McpDefaults.ActiveExtensions);
    }

    [Fact]
    public async Task RedefineRetiresOldPoseAndForgetPersistsWithoutReconnecting()
    {
        using var dir=new TempFolder();
        const string wrong="""{"label":"light","kind":"cube","markers":["Sdk2Diamonds"],"sizes":{"sizeMm":37,"markerWidthMm":26,"markerHeightMm":26}}""";
        var correct=wrong.Replace("26","22");
        using(var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path)))
        using(var bridge=new CozmoBridge(f.Rig.Robot))
        {
            Prepare(f);
            Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"define-custom-object",wrong)).GetProperty("status").GetString());
            var before=Assert.Single(f.Robot.C2CustomObjectDefinitions);
            for(uint i=700;i<704;i++){f.Motors();Frame(f,before,i,150);}
            var old=Assert.Single(f.Robot.C2CustomSightings);
            var reply=await BridgeCommandTests.Invoke(bridge,"define-custom-object",correct);
            Assert.Equal("redefined",reply.GetProperty("report").GetProperty("change").GetString());
            var after=Assert.Single(f.Robot.C2CustomObjectDefinitions);
            Assert.Equal(before.Type,after.Type);Assert.Equal(22,after.MarkerWidthMm);
            Assert.Null(f.M.World.GetLocatedObjectByIdHelper(old.ObjectId));Assert.Empty(f.Robot.C2CustomSightings);
            for(uint i=710;i<714;i++){f.Motors();Frame(f,after,i,150);}
            // SetID 0x004EF468 reuses a unique type's identity after deletion.
            // The old location is gone until a new, correctly sized sighting.
            var fresh=Assert.Single(f.Robot.C2CustomSightings);
            Assert.Equal(old.ObjectId,fresh.ObjectId);Assert.Same(after,fresh.Definition);
            Assert.True(fresh.LastSeenTimestamp>old.LastSeenTimestamp);
            var reply2=await BridgeCommandTests.Invoke(bridge,"forget-custom-object","""{"label":"LIGHT"}""");
            Assert.Equal("confirmed",reply2.GetProperty("status").GetString());
            Assert.Contains("immediate",reply2.GetProperty("report").GetProperty("effective").GetString());
            Assert.Empty(f.Robot.C2CustomObjectDefinitions);Assert.Empty(f.Robot.C2CustomSightings);
            Assert.DoesNotContain(f.M.World.LocatedObjects,o=>o.Type==after.Type);
            for(uint i=720;i<724;i++){f.Motors();Frame(f,after,i,150);}
            Assert.Empty(f.Robot.C2CustomSightings);
        }
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path)))
        using(var bridge=new CozmoBridge(f.Rig.Robot))
        {
            Assert.Empty(f.Robot.C2CustomObjectDefinitions);
            Assert.Empty(JsonSerializer.Deserialize<CustomObjectDefinition[]>(File.ReadAllText(Path.Combine(dir.Path,"custom-objects.json")))!);
            Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(bridge,"forget-custom-object","""{"label":"light"}""")).GetProperty("status").GetString());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task RotatedPrintedCubeMarkerChoosesEquivalentUprightPose(int degrees)
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var args="""{"label":"light","kind":"cube","markers":["Sdk2Diamonds"],"sizes":{"sizeMm":37,"markerWidthMm":22,"markerHeightMm":22}}""";
        Assert.Equal("confirmed",(await BridgeCommandTests.Invoke(bridge,"define-custom-object",args)).GetProperty("status").GetString());
        var def=Assert.Single(f.Robot.C2CustomObjectDefinitions);
        for(uint i=700;i<705;i++){f.Motors();Frame(f,def,i,140,markerRotation:degrees*Math.PI/180);}
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==def.Type));
        Assert.InRange(obj.Pose.Translation.X,136,144);
        Assert.InRange(obj.Pose.Translation.Z,16,21);
        Assert.InRange(obj.Pose.Quaternion.Rotate(new Vec3(0,0,1)).Z,.98,1.001);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(180)]
    public async Task PickableFrontGripIsUprightWithEitherPrintOrientation(int degrees)
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,pickup:true));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var defined=await BridgeCommandTests.Invoke(bridge,"define-custom-object","""
            {"label":"Lamp","kind":"box","markers":["Sdk2Circles"],"pickable":true,"gripFace":"front",
            "sizes":{"depthMm":27,"widthMm":44,"heightMm":44,"markerWidthMm":28,"markerHeightMm":28}}
            """);
        Assert.Equal("confirmed",defined.GetProperty("status").GetString());
        var d=Assert.Single(f.Robot.C2CustomObjectDefinitions);
        for(uint i=0;i<4;i++){f.Motors();Frame(f,d,900+i,180,markerRotation:degrees*Math.PI/180);}
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==d.Type));
        Assert.InRange(obj.Pose.Quaternion.Rotate(new Vec3(0,0,1)).Z,.98,1.001);
        Assert.True(obj.C2FreshGrip(f.Robot));
        var action=new DriveToObjectAction(f.M,obj.ObjectId,PreActionType.Docking){NativeOwner=f.Robot};
        bool positioned=false;
        Assert.Equal(ActionResult.Success,action.GetPossiblePoses(obj,out var poses,ref positioned));
        Assert.Single(poses);
        Assert.InRange(poses[0].WorldPose.Quaternion.Rotate(new Vec3(0,0,1)).Z,.98,1.001);
    }
    [Fact]
    public async Task ReopeningBridgeOnLiveOwnerRetiresOldGenerationThenSeesFreshObject()
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path));
        Prepare(f);
        CustomObjectDefinition definition;
        using(var first=new CozmoBridge(f.Rig.Robot))
        {
            definition=await Define(f,first);
            for(uint i=700;i<704;i++){f.Motors();Frame(f,definition,i,150);}
            Assert.Single(f.Robot.C2CustomSightings);
        }
        using var next=new CozmoBridge(f.Rig.Robot);
        var active=Assert.Single(f.Robot.C2CustomObjectDefinitions);
        Assert.NotSame(definition,active);
        Assert.Empty(f.Robot.C2CustomSightings);
        for(uint i=710;i<714;i++){f.Motors();Frame(f,active,i,150);}
        Assert.Same(active,Assert.Single(f.Robot.C2CustomSightings).Definition);
    }

    [Fact]
    public async Task SameBridgeReinstallsOnReplacementConnection()
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir.Path));
        using var bridge=new CozmoBridge(f.Rig.Robot);var definition=await Define(f,bridge);
        var prior=f.Robot;
        f.Rig.Engine.Robots.RemoveRobot(1,false);
        f.Rig.ToSynced();
        f.Rig.Calibrate();f.Motors();f.Rig.Tick();
        Assert.NotSame(prior,f.Robot);
        Assert.Equal(definition.Type,Assert.Single(f.Robot.C2CustomObjectDefinitions).Type);
        Assert.Empty(f.Robot.C2CustomSightings);
    }

    [Theory]
    [InlineData("cube","Sdk2Hexagons")]
    [InlineData("wall","Sdk2Triangles")]
    public async Task RepeatedMarkerShapeHasOneLocatedInstance(string kind,string marker)
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        object sizes=kind=="cube"?new {sizeMm=60,markerWidthMm=32,markerHeightMm=32}:
            (object)new {widthMm=80,heightMm=60,markerWidthMm=32,markerHeightMm=32};
        var result=await BridgeCommandTests.Invoke(bridge,"define-custom-object",JsonSerializer.Serialize(new {label="Object",kind,markers=new[]{marker},sizes,unique=true}));
        Assert.Equal("confirmed",result.GetProperty("status").GetString());
        var def=Assert.Single(f.Robot.C2CustomObjectDefinitions);
        for(uint frame=700;frame<705;frame++){f.Motors();Frame(f,def,frame,150);}
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==def.Type));
        Assert.InRange(obj.Pose.Translation.X,148,152);
        Assert.Single(f.Robot.C2CustomSightings);
    }

    [Fact]
    public async Task ExplicitUniqueObjectLinkCreatesMarkerSourcedPlaceAndCanTurn()
    {
        using var dir=new TempFolder();
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,mapPlaces:true));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var args=BoxArgs.Replace("\"unique\":true","\"unique\":true,\"placeLabel\":\"Desk\"");
        var define=await BridgeCommandTests.Invoke(bridge,"define-custom-object",args);
        Assert.Equal("confirmed",define.GetProperty("status").GetString());
        var def=Assert.Single(f.Robot.C2CustomObjectDefinitions);
        for(uint frame=700;frame<705;frame++){f.Motors();Frame(f,def,frame,160,20);}
        var place=Assert.Single(f.Rig.Engine.RoomMap.Places(f.Robot));
        Assert.Equal("marker",place.Place.Source);Assert.Equal("Desk",place.Place.Name);
        Assert.InRange(place.Place.Pose.XMm,158,162);
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==def.Type));
        var task=BridgeCommandTests.Invoke(bridge,"turn-to-object",JsonSerializer.Serialize(new{objectId=obj.ObjectId}));
        Assert.IsType<NativeTurnTowardsObjectRunner>(f.Robot.ActionList.GetCurrentAction());
        for(int i=0;i<60&&!task.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        Assert.Equal(0u,(await task.WaitAsync(TimeSpan.FromSeconds(4))).GetProperty("engineResult").GetUInt32());
    }

    [Fact]
    public async Task NativeGenericNavigationUsesLocatedIdAndCentreStopShort()
    {
        using var dir=new TempFolder();using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);var def=await Define(f,bridge);
        for(uint i=700;i<704;i++){f.Motors();Frame(f,def,i,180);}
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==def.Type));
        var manipulation=await BridgeCommandTests.Invoke(bridge,"pickup",JsonSerializer.Serialize(new {objectId=obj.ObjectId}));
        Assert.Equal("not-admitted",manipulation.GetProperty("status").GetString());
        Assert.Contains("navigation-only",manipulation.GetProperty("detail").GetString()!);
        for(uint i=710;i<715;i++){f.Motors();Frame(f,def,i,205);}
        obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==def.Type));
        using var cancel=new CancellationTokenSource();
        var pending=BridgeCommandTests.Invoke(bridge,"go-to-object",JsonSerializer.Serialize(new {objectId=obj.ObjectId,stopShortMm=100}),cancel.Token);
        var drive=Assert.IsType<DriveToPoseAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.InRange(drive.Goal!.Translation.X,103,107);Assert.InRange(Math.Abs(drive.Goal.Translation.Y),0,1);
        Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(bridge,"forget-custom-object","""{"label":"Desk box"}""")).GetProperty("status").GetString());
        f.Robot.ActionList.Cancel(drive.Tag);f.Rig.Tick();await pending.WaitAsync(TimeSpan.FromSeconds(4));
        uint stale=f.Robot.StoredState!.Timestamp;
        while(unchecked(f.Robot.StoredState!.Timestamp-stale)<2200)f.Motors();
        // Like a cube (DriveToObjectAction goal from the located pose, 0x005590AE), an old sighting still drives to the
        // last located pose; CUSTOM-OBJECT-STALE-1 removed the 2 s freshness gate.
        var stalePending=BridgeCommandTests.Invoke(bridge,"go-to-object",JsonSerializer.Serialize(new {objectId=obj.ObjectId,stopShortMm=100}));
        var staleDrive=Assert.IsType<DriveToPoseAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.InRange(staleDrive.Goal!.Translation.X,103,107);
        f.Robot.ActionList.Cancel(staleDrive.Tag);f.Rig.Tick();await stalePending.WaitAsync(TimeSpan.FromSeconds(4));
    }
    [Theory]
    [InlineData(false,true,false)]
    [InlineData(true,true,true)]
    [InlineData(false,true,true)]
    [InlineData(false,false,true)]
    public async Task CustomGripPickupUsesRealDockAndKeepsFullLift(bool carryCleared,bool firmwareLoad,bool carryingFlag)
    {
        using var dir=new TempFolder();
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(dir.Path,pickup:true,outcomeConfirm:true));
        Prepare(f);using var bridge=new CozmoBridge(f.Rig.Robot);
        var defined=await BridgeCommandTests.Invoke(bridge,"define-custom-object","""
            {"label":"Lamp","kind":"box","markers":["Sdk2Circles"],"pickable":true,"gripFace":"front",
            "sizes":{"depthMm":27,"widthMm":44,"heightMm":44,"markerWidthMm":26,"markerHeightMm":26}}
            """);
        Assert.Equal("confirmed",defined.GetProperty("status").GetString());
        var d=Assert.Single(f.Robot.C2CustomObjectDefinitions);
        Assert.True(d.ValidGrip);Assert.Equal(92,d.CarryLiftMm);
        for(uint i=0;i<4;i++){f.Motors();Frame(f,d,900+i,130);}
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==d.Type));
        Assert.False(obj.IsActive);Assert.True(obj.C2FreshGrip(f.Robot));
        uint seenAt=f.Robot.StoredState!.Timestamp;
        while(unchecked(f.Robot.StoredState!.Timestamp-seenAt)<2200)f.Motors();
        Assert.True(obj.C2FreshGrip(f.Robot)); // the cube rule: a remembered sighting still admits pickup (dark room, 20261210)
        var pre=Assert.Single(CubePreActionPoses.GenerateStored(obj,PreActionType.Docking));
        Assert.Equal(BlockFace.Front,pre.Marker.Face);Assert.Equal(75,pre.DistanceMm);
        Assert.Equal(new Vec3(0,-65,-22),pre.BuiltTranslation);
        Assert.Equal(-13.5,pre.Marker.PoseOnObject.Translation.X,3);
        int mark=f.Rig.Mark();
        var task=BridgeCommandTests.Invoke(bridge,"pickup",$"{{\"objectId\":{obj.ObjectId},\"driveToObject\":false}}");
        bool dock=false,cleared=false;uint frame=1000;int carriedMark=0;
        try
        {
            for(int i=0;i<180&&!task.IsCompleted;i++)
            {
                f.Motors(dock&&carryingFlag?RobotStatusFlag.IsCarryingBlock:0);
                if(!dock&&f.Rig.SentSince(mark).OfType<DockWithObject>().Any())
                {
                    f.Motors(RobotStatusFlag.IsPickingOrPlacing);
                    f.Rig.Data(new LiftLoad{Field0=firmwareLoad});
                    f.Rig.Data(new PickAndPlaceResult{Field1=true,Field3=2});
                    f.Lift=RobotState.LiftAngleRadFromHeight(92);carriedMark=f.Rig.Mark();f.Motors();dock=true;
                }
                var action=f.Robot.ActionList.GetCurrentAction() as NativePickupObjectRunner;
                if(!dock)Frame(f,d,frame++,action?.Prepared?.Children.OfType<NativeTurnTowardsObjectRunner>().Any(c=>c.Initialized)==true?130:null);
                else Frame(f,d,frame++,null);
                if(carryCleared&&!cleared&&dock&&f.Robot.CarryingOwner?.CarriedObjectId==obj.ObjectId&&
                    f.Rig.SentSince(carriedMark).OfType<SetHeadAngle>().Any(h=>h.AngleRad>.70f))
                {f.Robot.CarryingOwner.UnSetCarryObject(obj.ObjectId);cleared=true;}
                await Task.Yield();
            }
            var result=await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(dock,result.GetRawText());Assert.Equal(0u,result.GetProperty("engineResult").GetUInt32());
            Assert.Equal(carryCleared?null:(uint?)obj.ObjectId,f.Robot.CarryingOwner!.CarriedObjectId);
            Assert.Equal(carryCleared,cleared);
            Assert.DoesNotContain(f.Rig.SentSince(carriedMark).OfType<SetLiftHeight>(),l=>l.HeightMm<90);
            bool confirmed=!carryCleared&&firmwareLoad&&carryingFlag;
            Assert.Equal(confirmed,result.GetProperty("report").GetProperty("holdConfirmed").GetBoolean());
            Assert.Equal(confirmed?"confirmed":"unconfirmed",result.GetProperty("held").GetString());
            Assert.Equal(confirmed?CozmoBridge.FirmwareLiftConfirmation:"engine result only",result.GetProperty("confirmed").GetProperty("how").GetString());
            if(carryCleared){Assert.Equal("not-held",result.GetProperty("report").GetProperty("held").GetString());return;}
            if(confirmed)
            {
                Assert.Equal("firmware-lift-load",result.GetProperty("outcome").GetProperty("physical").GetProperty("evidence").GetString());
                var look=bridge.LookWhileCarrying(.55f,1,CancellationToken.None);
                for(int i=0;i<120&&!look.IsCompleted;i++){f.Motors(RobotStatusFlag.IsCarryingBlock);Frame(f,d,frame++,null);await Task.Yield();}
                var inspected=await look.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(inspected.Metadata.GetProperty("loadConfirmed").GetBoolean());
                Assert.Equal(CozmoBridge.FirmwareLiftConfirmation,inspected.Metadata.GetProperty("confirmationHow").GetString());
                // Same object ID reacquired does not inherit the old DA result.
                var carry=f.Robot.CarryingOwner!;var prior=carry.CarryIdentity;
                carry.SetCarrying(obj.ObjectId);
                Assert.NotEqual(prior.Generation,carry.CarryIdentity.Generation);
                var again=bridge.LookWhileCarrying(.55f,1,CancellationToken.None);
                for(int i=0;i<120&&!again.IsCompleted;i++){f.Motors(RobotStatusFlag.IsCarryingBlock);Frame(f,d,frame++,null);await Task.Yield();}
                Assert.False((await again.WaitAsync(TimeSpan.FromSeconds(5))).Metadata.GetProperty("loadConfirmed").GetBoolean());
            }
            f.M.Vision.World.SetPhysicalRobot(true);
            f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
            f.Motors();
            var head=BridgeCommandTests.Invoke(bridge,"head","""{"radians":0.75}""");
            for(int i=0;i<80&&!head.IsCompleted;i++){f.Motors();await Task.Yield();}
            Assert.True((await head.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("report").GetProperty("clamped").GetBoolean());
        }
        finally{f.Robot.ActionList.Clear();}
    }
}
