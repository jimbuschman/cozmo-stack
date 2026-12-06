using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class SessionEightPlanningTests
{
    [Fact]
    public void UnverifiedVisualEdgesAndCliffsAreHardOnlyVerifiedCrossingsAreSoft()
    {
        using var fixture = new Fixture();
        var world = fixture.M.World;
        var obb = Path.GetFullPath(Path.Combine(PickupPyramidNativeExecutionTests.Resources(), "..", ".."));
        var environment = new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        Vec2[] polygon = [new(-20, -20), new(20, -20), new(20, 20), new(-20, 20)];
        bool Blocked(MemoryMapContentType type, bool crossable)
        {
            var hazard = new MappedHazard(default, type, null, polygon, polygon, 0,Crossable:crossable);
            world.Maps.Current!.ReadC2Hazards = () => [hazard];
            Assert.True(environment.ImportBlockWorldObstaclesWithCarrying(world,
                () => LatticeCarryingState.FromRaw(null), false));
            return environment.IsInCollision(0, 0, 0);
        }

        Assert.True(Blocked(MemoryMapContentType.InterestingEdge, false));
        Assert.False(Blocked(MemoryMapContentType.InterestingEdge, true));
        Assert.True(Blocked(MemoryMapContentType.Cliff, true));
        Assert.True(Blocked(MemoryMapContentType.NotInterestingEdge, false));
    }

    // Reconstructed from the Session 12 report, not a raw hardware replay.
    internal static MappedHazard[] FloorRing(double x=0,bool crossable=false) => Enumerable.Range(0,175).Select(i=>
    {
        double a=i*Math.PI*2/175,r=50+i%26;
        Vec2[] polygon=[new(x+r*Math.Cos(a),r*Math.Sin(a)),new(x+r*Math.Cos(a+.08),r*Math.Sin(a+.08))];
        return new MappedHazard(default,MemoryMapContentType.InterestingEdge,null,polygon,polygon,0,Crossable:crossable);
    }).ToArray();

    [Fact]
    public void VerifiedRingIsSoftDecaysAndDoesNotRelaxCliffs()
    {
        using var fixture=new Fixture();var world=fixture.M.World;
        var obb=Path.GetFullPath(Path.Combine(PickupPyramidNativeExecutionTests.Resources(),"..",".."));
        var environment=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        var map=world.Maps.Current!;map.ReadC2Hazards=()=>FloorRing(crossable:true);
        Assert.True(environment.ImportBlockWorldObstaclesWithCarrying(world,()=>LatticeCarryingState.FromRaw(null),false));
        Assert.False(environment.IsInCollision(0,0,0));
        Assert.Equal(.1f,C2RoomMap.VisualEdgePenalty(0),5);Assert.Equal(.05f,C2RoomMap.VisualEdgePenalty(60000),5);Assert.Equal(0f,C2RoomMap.VisualEdgePenalty(120000));
        Vec2[] cliff=[new(60,-20),new(80,-20),new(80,20),new(60,20)];
        map.ReadC2Hazards=()=>FloorRing(crossable:true).Append(new MappedHazard(default,MemoryMapContentType.Cliff,null,cliff,cliff,0)).ToArray();
        Assert.True(environment.ImportBlockWorldObstaclesWithCarrying(world,()=>LatticeCarryingState.FromRaw(null),false));
        Assert.True(environment.IsInCollision(70,0,0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplanBudgetOnlyAppliesToC2(bool enabled)
    {
        using var f=new Fixture(engineOptions:new CozmoEngineOptions
        {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=new CozmoC2Settings {ObstacleMemory=enabled}
        });
        var path=f.Rig.Robot.Motion.Path;
        for(int i=0;i<PathComponent.C2MaximumReplans;i++)Assert.True(path.AdmitC2Replan("test changed cliff"));
        Assert.Equal(!enabled,path.AdmitC2Replan("test changed cliff"));
        Assert.Equal(enabled,f.Rig.Log.Any(x=>x.Contains("replan limit reached")&&x.Contains("test changed cliff")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedParallelSeamsSuppressVisualFrontiersOnlyWithC2(bool c2)
    {
        var map=new MemoryMap();
        if(c2)map.ReadC2Hazards=()=>[];
        var edges=new[]{(new Point2f(20,-60),new Point2f(20,60)),
            (new Point2f(65,-60),new Point2f(65,60)),(new Point2f(110,-60),new Point2f(110,60))};
        Vec2[] cliff=[new(100,-10),new(120,-10),new(120,10),new(100,10)];
        map.InsertCliff(cliff,new CliffMapData(new Vec2(1,0),1));
        map.InsertPreparedInterestingEdges(edges,2);
        Assert.True(map.NativeContentCounts.GetValueOrDefault(MemoryMapContentType.Cliff)>0);
        Assert.Equal(c2,map.NativeContentCounts.GetValueOrDefault(MemoryMapContentType.NotInterestingEdge)>0);
        if(!c2)Assert.True(map.NativeContentCounts.GetValueOrDefault(MemoryMapContentType.InterestingEdge)>0);
    }

    [Fact]
    public void ChangedFootprintInvalidatesOnlyRemainingRelevantPath()
    {
        PathSegment[] path=[NativePlanDependencies.DefineLine(0,0,200,0,50,100,100),NativePlanDependencies.DefineLine(200,0,400,0,50,100,100)];
        C2PlanningFootprint Footprint(string key,double x,double y,bool edge=false)=>new(key,[new(x-5,y-5),new(x+5,y-5),new(x+5,y+5),new(x-5,y+5)],edge,!edge);
        var near=Footprint("near",10,0,true);var farEdge=Footprint("seam",300,0,true);var distant=Footprint("off",150,500);var later=Footprint("later",300,0);
        Assert.False(C2PlanningFootprint.ChangedAlong([], [near,distant],path,0,new(0,0)));
        Assert.False(C2PlanningFootprint.ChangedAlong([], [farEdge],path,1,new(200,0)));
        Assert.True(C2PlanningFootprint.ChangedAlong([], [later],path,1,new(200,0)));
        Assert.True(C2PlanningFootprint.ChangedAlong([later], [],path,1,new(200,0)));
        Assert.False(C2PlanningFootprint.ChangedAlong([later], [later],path,1,new(200,0)));
        Assert.False(C2PlanningFootprint.ChangedAlong([], [Footprint("behind",20,0)],path,1,new(200,0)));
    }
}
