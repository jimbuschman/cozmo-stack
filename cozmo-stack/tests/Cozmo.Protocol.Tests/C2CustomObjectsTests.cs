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
    private static CozmoEngineOptions Options(string path,bool enabled=true,bool mapPlaces=false)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=path,
        C2=CozmoC2Settings.Baseline with {CustomObjects=enabled,MapImage=enabled,MapPlaces=mapPlaces}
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

    private static void Frame(Fixture f,CustomObjectDefinition definition,uint id,float? x,float y=0)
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
            var marker=definition.MakeMarkers()[0];var corners=marker.CornersInWorld(obj).Select(p=>model.Project(p)).ToArray();
            Assert.All(corners,p=>Assert.True(p is {} pt&&pt.X>=0&&pt.X<cal.Columns&&pt.Y>=0&&pt.Y<cal.Rows));
            var lib=MarkerLibrary.Embedded;
            MarkerRenderer.Draw(image,lib,MarkerRenderer.RowForCode(lib,marker.Code),corners.Select(p=>p!.Value).ToArray());
        }
        f.Rig.CameraGrayFrame(id,stamp,image.Pixels);vision.WaitForProcessorIdle();f.Rig.Engine.VisionUpdateAllResultsFailed!();f.Rig.Tick();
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
        for(int i=0;i<5;i++){f.Motors();Frame(f,definition,image++,215);}
        Assert.Equal(1,Count("custom-object-moved"));
        Assert.Equal(id,Assert.Single(f.Robot.C2CustomSightings).ObjectId);
        // Frames while facing away do not imply a missing object.
        f.Yaw=MathF.PI;f.Motors();
        for(int i=0;i<8;i++){for(int j=0;j<10;j++)f.Motors();Frame(f,definition,image++,null);}
        Assert.Equal(0,Count("custom-object-missing"));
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
            Assert.Equal("not-admitted",duplicate.GetProperty("status").GetString());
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
        }
        Assert.DoesNotContain(CozmoC2Settings.CustomObjectsName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.CustomObjectsName,CozmoC2Settings.McpDefaults.ActiveExtensions);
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
        using var cancel=new CancellationTokenSource();
        var pending=BridgeCommandTests.Invoke(bridge,"go-to-object",JsonSerializer.Serialize(new {objectId=obj.ObjectId,stopShortMm=100}),cancel.Token);
        var drive=Assert.IsType<DriveToPoseAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.InRange(drive.Goal!.Translation.X,79,81);Assert.InRange(Math.Abs(drive.Goal.Translation.Y),0,1);
        f.Robot.ActionList.Cancel(drive.Tag);f.Rig.Tick();await pending.WaitAsync(TimeSpan.FromSeconds(4));
    }
}
