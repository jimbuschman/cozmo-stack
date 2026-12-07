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
public sealed class C2SurfaceBoundaryTests
{
    private static SurfacePolygon Rect(double min=-400,double max=400)=>SurfacePolygon.Create(
        [new(min,min),new(max,min),new(max,max),new(min,max)])!;
    private static CozmoEngineOptions Options(string path,bool enabled=true,bool fresh=false)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=path,
        C2=CozmoC2Settings.Baseline with {SurfaceBoundary=enabled,MapFreshOrigin=fresh}
    };
    private static void SeeCharger(Fixture f,float x)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        for(uint i=0;i<4;i++){f.Motors();f.Image(700+i,cube:true,cubeX:x,markerObjectType:ObjectType.Charger_Basic);}
        Assert.Contains(f.M.World.LocatedObjects,o=>o.Type==ObjectType.Charger_Basic&&o.PoseState==PoseState.Known);
    }
    private static RoomPose ChargerPose(Fixture f)
    {
        var charger=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==ObjectType.Charger_Basic&&o.OriginId==f.Robot.CurrentOriginId));
        using var relative=new Pose3d();
        Assert.True(Pose3d.GetWithRespectTo(charger.NativePose,f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId),relative));
        return new(relative.Translation.X,relative.Translation.Y,relative.AngleAroundZ);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistedBoundaryRestoresOnlyAfterFreshChargerAndRejectsGoal(bool fresh)
    {
        var path=Directory.CreateTempSubdirectory("cozmo-boundary-").FullName;
        try
        {
            Vec2[] firstPoints; RoomPose originalAnchor;
            using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(path,fresh:fresh)))
            using(var b=new CozmoBridge(f.Rig.Robot))
            {
                SeeCharger(f,150);
                f.M.World.Maps.Current!.InsertCliff([new(290,-10),new(300,-10),new(300,10),new(290,10)],new CliffMapData(new(-1,0),f.Robot.StoredState!.Timestamp));
                var points=Rect().Points.Select(p=>new {xMm=p.X,yMm=p.Y});
                var defined=await BridgeCommandTests.Invoke(b,"surface-boundary",JsonSerializer.Serialize(new {mode="define",originId=f.Robot.CurrentOriginId,points}));
                Assert.Equal("confirmed",defined.GetProperty("status").GetString());
                var status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
                Assert.True(status.Anchored,status.Reason);firstPoints=status.Points!; originalAnchor=ChargerPose(f);
                Assert.Equal(1,status.CliffConstraints);Assert.False(new SurfacePolygon(firstPoints).Contains(new(350,0)));
                int mark=f.Rig.Mark();
                var blocked=await f.Rig.Robot.Motion.QueueAiGotoPoseAsync(500,0,0);
                Assert.False(blocked.Admitted);Assert.Contains("boundary",blocked.Detail);
                Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
                Assert.True(b.GetState().GetProperty("surfaceBoundary").GetProperty("anchored").GetBoolean());
            }
            using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(path,fresh:fresh)))
            using(var b=new CozmoBridge(f.Rig.Robot))
            {
                var status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
                Assert.True(status.Active);Assert.False(status.Anchored);Assert.Null(f.M.World.Maps.Current!.ReadC2SurfaceBoundary!());
                RoomPose? restoredAnchor=null;
                f.Rig.Robot.SetEnableFreeplayActivity(false);
                for(uint frame=800;frame<806;frame++)
                {
                    f.Motors();f.Image(frame,cube:true,cubeX:200,markerObjectType:ObjectType.Charger_Basic);
                    if(f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World).Anchored){restoredAnchor=ChargerPose(f);break;}
                }
                status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
                Assert.True(status.Anchored,status.Reason);
                Assert.NotNull(restoredAnchor);
                var expected=new SurfacePolygon(firstPoints).Transform(originalAnchor.Inverse()).Transform(restoredAnchor!.Value);
                for(int i=0;i<expected.Points.Length;i++)
                {Assert.Equal(expected.Points[i].X,status.Points![i].X,4);Assert.Equal(expected.Points[i].Y,status.Points[i].Y,4);}
                f.Robot.C2RoomPickup();
                Assert.False(f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World).Applied);
                var cleared=await BridgeCommandTests.Invoke(b,"surface-boundary","""{"mode":"clear"}""");
                Assert.Equal("confirmed",cleared.GetProperty("status").GetString());
                Assert.False(f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World).Active);
            }
            using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(path,false)))
            using(var b=new CozmoBridge(f.Rig.Robot))
            {
                Assert.False(b.GetState().TryGetProperty("surfaceBoundary",out _));
                Assert.Null(f.M.World.Maps.Current!.ReadC2SurfaceBoundary);
                Assert.Equal("not-admitted",(await BridgeCommandTests.Invoke(b,"surface-boundary","""{"mode":"status"}""")).GetProperty("status").GetString());
            }
        }
        finally{Directory.Delete(path,true);}
    }

    [Fact]
    public void LearnedCliffChecksWholeBodyAndTurnEnvelopeNotJustCentre()
    {
        var surface=new SurfacePolygon([], [new DeskCliffStop(new(250,0,0),3,100)]);
        Assert.True(surface.Allows(new(210,0)));
        Assert.False(surface.AllowsPose(new(210,0),0)); // front extends 42.1 mm plus pad
        Assert.True(surface.AllowsPose(new(210,0),Math.PI/2));
        Assert.False(surface.AllowsTurn(new(210,0)));
        Assert.False(surface.AllowsPath([new PathSegment.PointTurn(210,0,0,.1f,1,1,1,true)]));
        Assert.True(surface.AllowsTurn(new(100,0)));
        Assert.False(surface.AllowsPath([new PathSegment.Line(100,0,210,0,30,100,100)]));
        Assert.True(surface.AllowsPath([new PathSegment.Line(100,0,180,0,30,100,100)]));
        Assert.True(surface.AllowsCliffRetreat([new PathSegment.Line(235,0,150,0,-30,100,100)]));
        Assert.False(surface.AllowsCliffRetreat([new PathSegment.Line(235,0,260,0,-30,100,100)]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FlaggedNativeStopWithoutDirectionLearnsLocalLimitAndRefusesDirectTurn(bool enabled)
    {
        string directory=Directory.CreateTempSubdirectory("cozmo-learned-d4-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory,enabled:enabled,fresh:true));
            f.Rig.Robot.SetEnableFreeplayActivity(false);
            f.X=250;f.Y=0;f.Yaw=0;f.Motors(RobotStatusFlag.CliffDetected);
            f.Rig.Robot.Sensors.SetCliffSensorEnabled(true);
            f.Rig.Data(new RobotStopped {Field0=1});f.Rig.Tick();
            var status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
            if(!enabled)
            {
                Assert.False(status.Active);
                Assert.True(f.Robot.SendChecked(new SetBodyAngle{AngleRad=1,MaxSpeedRadPerSec=1}));
                return;
            }
            var stop=Assert.Single(status.LearnedStops!);
            Assert.True(stop.LocalOnly);Assert.Equal(0,stop.Flags);
            Assert.Equal(250,stop.Pose.XMm,3);
            int mark=f.Rig.Mark();
            Assert.False(f.Robot.SendChecked(new SetBodyAngle{AngleRad=1,MaxSpeedRadPerSec=1}));
            Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
            Assert.Contains(f.Rig.Log,l=>l.Contains("swept footprint too close to learned cliff"));
            f.X=100;f.Motors();
            Assert.True(f.Robot.SendChecked(new SetBodyAngle{AngleRad=1,MaxSpeedRadPerSec=1}));
        }
        finally{Directory.Delete(directory,true);}
    }

    [Fact]
    public void ConvexEdgesTrimCliffAndRejectAnArcThatLeavesTheSurface()
    {
        var polygon=Rect(-300,300);
        Assert.True(polygon.Allows(new(0,0)));
        Assert.False(polygon.Allows(new(290,0)));
        var trimmed=polygon.ClipCliff(new(0,0),new(200,0))!;
        Assert.False(trimmed.Contains(new(250,0)));Assert.True(trimmed.Allows(new(0,0)));
        Assert.Null(SurfacePolygon.Create([new(0,0),new(10,10),new(0,10),new(10,0)]));
        Assert.True(polygon.AllowsPath([new PathSegment.Line(-100,0,100,0,30,100,100)]));
        Assert.False(polygon.AllowsPath([new PathSegment.Arc(0,0,260,(float)(-Math.PI/4),(float)(Math.PI/2),30,100,100)]));
    }

    [Fact]
    public void ExploreDoesNotChooseFrontierOutsideBoundary()
    {
        var map=new MemoryMap();var surface=Rect(-260,260);
        map.ReadC2SurfaceBoundary=()=>surface;
        var result=CozmoBridge.ChooseExploreLeg(map,new(0,0),0,[],minimum:150,preferred:600);
        Assert.NotNull(result);
        Assert.True(surface.Allows(new(result.Value.XMm,result.Value.YMm)));
        map.ReadC2SurfaceBoundary=()=>Rect(-100,100);
        Assert.Null(CozmoBridge.ChooseExploreLeg(map,new(0,0),0,[],minimum:150,preferred:600));
    }

    [Fact]
    public void LatticeRejectsOutsideStartGoalsAndSuccessors()
    {
        var primitives=MotionPrimitiveSet.FromObb("re-analysis/obb");
        if(primitives is null)
        {
            for(var d=new DirectoryInfo(AppContext.BaseDirectory);d is not null&&primitives is null;d=d.Parent)
                primitives=MotionPrimitiveSet.FromObb(Path.Combine(d.FullName,"re-analysis/obb"));
        }
        Assert.NotNull(primitives);
        var env=new LatticeEnvironment(primitives!){SurfaceBoundary=Rect(-200,200)};
        Assert.False(env.IsInCollision(0,0,0));Assert.True(env.IsInCollision(500,0,0));
        var planner=new LatticePlanner(env);
        Assert.False(planner.CheckContextStart(new StateC(500,0,0),out _));
        Assert.False(planner.CheckContextGoals([new StateC(500,0,0)],[],[]));
        Assert.True(planner.CheckContextStart(new StateC(0,0,0),out var start));
        foreach(var successor in env.Successors(start,0,false))
        {
            var next=LatticeState.FromId(successor.NextId);
            Assert.False(env.IsInCollision(next));
        }
    }

    [Fact]
    public void BaselineAndIndividualOptOutDisableBoundary()
    {
        Assert.False(CozmoC2Settings.Baseline.SurfaceBoundary);
        Assert.True(CozmoC2Settings.McpDefaults.SurfaceBoundary);
        Assert.False(CozmoC2Settings.McpDefaults.Without([CozmoC2Settings.SurfaceBoundaryName]).SurfaceBoundary);
    }
    [Fact]
    public void LearnedNativeCliffPersistsAndRefusesBeyondItAfterFreshCharger()
    {
        var directory=Directory.CreateTempSubdirectory("cozmo-learned-boundary-").FullName;
        try
        {
        RoomPose firstAnchor;
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory,fresh:true)))
        {
            SeeCharger(f,150);firstAnchor=ChargerPose(f);
            using var stop=new Pose3d(Rotation3d.FromAngleAxis(0,new(0,0,1)),new Vec3(250,0,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
            f.Rig.Robot.Sensors.CliffHistoricalPoseForTest=_=>(0,new Pose3d(stop));
            Assert.Equal(OffTreadsState.OnTreads,f.Rig.Robot.Sensors.OffTreadsState);
            f.Rig.Robot.Sensors.SetCliffSensorEnabled(true);
            f.Rig.Data(new CliffEvent {Timestamp=f.Robot.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});f.Rig.Tick();
            var status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
            Assert.True(status.LearnedChargerAnchored,status.Reason+"; "+string.Join("\n",f.Rig.Log.TakeLast(25)));Assert.Single(status.LearnedStops!);
            var boundary=f.Rig.Engine.SurfaceBoundary.Current(f.Robot,f.M.World)!;
            Assert.True(boundary.Allows(new(100,0)));Assert.False(boundary.Allows(new(300,0)));
            Assert.False(boundary.AllowsPath([NativePlanDependencies.DefineLine(100,0,300,0,40,100,100)]));
        }
        using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory,fresh:true)))
        {
            var status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
            Assert.True(status.Active);Assert.False(status.Anchored);
            SeeCharger(f,200);var anchor=ChargerPose(f);
            status=f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World);
            var expected=anchor.Apply(firstAnchor.Inverse().Apply(new RoomPose(250,0,0)));
            var stop=Assert.Single(status.LearnedStops!);
            Assert.Equal(expected.XMm,stop.Pose.XMm,4);Assert.Equal(expected.YMm,stop.Pose.YMm,4);
            var beyond=new Vec2(stop.Pose.XMm+50*Math.Cos(stop.Pose.HeadingRad),stop.Pose.YMm+50*Math.Sin(stop.Pose.HeadingRad));
            Assert.False(f.Rig.Engine.SurfaceBoundary.Current(f.Robot,f.M.World)!.Allows(beyond));
            using var goal=new Pose3d(Rotation3d.FromAngleAxis((float)stop.Pose.HeadingRad,new(0,0,1)),new Vec3(beyond.X,beyond.Y,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
            int mark=f.Rig.Mark();
            Assert.Equal(1,f.Rig.Robot.Motion.Path.StartNativeDrivingToPose(f.M,[goal],new PathGoalIndex(),false));
            Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
            Assert.Contains(f.Rig.Log,l=>l.Contains("goal or start outside surface boundary"));
        }
        }
        finally { Directory.Delete(directory,true); }
    }
    [Fact]
    public void UnanchoredCliffStaysLocalUntilActualChargerAndMixedFlagsRemainHard()
    {
        string directory=Directory.CreateTempSubdirectory("cozmo-learned-local-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory,fresh:true));
            f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
            using var stop=new Pose3d(Rotation3d.FromAngleAxis(0,new(0,0,1)),new Vec3(250,100,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
            var boundary=f.Rig.Engine.SurfaceBoundary;
            boundary.ObserveCliff(f.Robot,f.M.World,stop,15,f.Robot.StoredState!.Timestamp);
            var local=boundary.Status(f.Robot,f.M.World);
            Assert.True(local.Applied);Assert.False(local.LearnedChargerAnchored);
            Assert.Empty(Directory.EnumerateFiles(directory,"*-learned.json",SearchOption.AllDirectories));
            Assert.False(boundary.Current(f.Robot,f.M.World)!.AllowsRay(new(100,100),new(400,100)));
            Assert.True(boundary.Current(f.Robot,f.M.World)!.AllowsRay(new(100,-100),new(400,-100)));
            SeeCharger(f,150);
            Assert.Single(Directory.EnumerateFiles(directory,"*-learned.json",SearchOption.AllDirectories));
            Assert.True(boundary.Status(f.Robot,f.M.World).LearnedChargerAnchored);
            f.Robot.C2RoomPickup();f.Robot.Delocalize(false);f.Motors();
            Assert.False(boundary.Status(f.Robot,f.M.World).Anchored);
        }
        finally { Directory.Delete(directory,true); }
    }
    [Fact]
    public void SavingNewCliffMergesIndependentPersistedEvidence()
    {
        string directory=Directory.CreateTempSubdirectory("cozmo-learned-merge-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(directory,fresh:true));
            SeeCharger(f,150);
            var boundary=f.Rig.Engine.SurfaceBoundary;
            using var first=new Pose3d(Rotation3d.FromAngleAxis(0,new(0,0,1)),new Vec3(250,0,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
            boundary.ObserveCliff(f.Robot,f.M.World,first,3,100);
            string file=Assert.Single(Directory.EnumerateFiles(directory,"*-learned.json",SearchOption.AllDirectories));
            using var saved=JsonDocument.Parse(File.ReadAllText(file));
            var serial=saved.RootElement.GetProperty("Serial").GetUInt32();
            var prior=saved.RootElement.GetProperty("Stops").Deserialize<DeskCliffStop[]>()!;
            var independent=new DeskCliffStop(new RoomPose(0,250,Math.PI/2),3,200);
            File.WriteAllText(file,JsonSerializer.Serialize(new {Version=1,Serial=serial,Stops=prior.Append(independent).ToArray()}));
            using var second=new Pose3d(Rotation3d.FromAngleAxis(MathF.PI,new(0,0,1)),new Vec3(-250,0,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
            boundary.ObserveCliff(f.Robot,f.M.World,second,3,300);
            using var combined=JsonDocument.Parse(File.ReadAllText(file));
            var stops=combined.RootElement.GetProperty("Stops").Deserialize<DeskCliffStop[]>()!;
            Assert.Equal(new uint[]{100,200,300},stops.Select(stop=>stop.Timestamp).Order().ToArray());
        }
        finally { Directory.Delete(directory,true); }
    }
}
