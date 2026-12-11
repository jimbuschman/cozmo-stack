using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

// C2:cliff-edge: one cliff hit marks Vector's edge strip (victor mapComponent.cpp: 200 mm each side along the
// edge, 20 mm deep) and the planner treats remembered cliff cells as hard obstacles. Robot run 20261210 (desk):
// the second leg after a cliff hit swung back over the edge because the stock planner ignores cliffs.
[Collection("SteppedBehavior missing-report statics")]
public sealed class C2CliffEdgeTests
{
    private static readonly Vec2[] Spot=[new(300,-10),new(320,-10),new(320,10),new(300,10)];   // a stop facing +x at x~310

    private static bool CliffAt(MemoryMap map,double x,double y)=>
        map.Tree.CaptureCells(x,y,1).Cells.Any(c=>c.Type==MemoryMapContentType.Cliff&&c.Bounds.MinX<=x&&x<=c.Bounds.MaxX&&c.Bounds.MinY<=y&&y<=c.Bounds.MaxY);

    [Fact]
    public void OneCliffHitMarksAFortyCentimetreStripAlongTheEdge()
    {
        var learned=new MemoryMap{C2CliffEdges=true};
        learned.InsertCliff(Spot,new CliffMapData(new(1,0),100));
        Assert.True(CliffAt(learned,305,180));   // 170 mm along the edge from the hit
        Assert.True(CliffAt(learned,305,-180));
        Assert.False(CliffAt(learned,305,260));  // beyond 200 mm
        var stock=new MemoryMap();
        stock.InsertCliff(Spot,new CliffMapData(new(1,0),100));
        Assert.False(CliffAt(stock,305,180));    // the engine alone keeps only the spot
        // The engine's forward-drive ray now blocks a drive across the edge well away from the hit.
        Assert.True(learned.HasCollisionRayWithTypes(new(200,150),new(400,150)));
        Assert.False(stock.HasCollisionRayWithTypes(new(200,150),new(400,150)));
    }

    [Fact]
    public void ThePlannerTreatsTheRememberedEdgeAsHard()
    {
        using var f=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new(){CliffEdge=true}});
        var map=f.M.World.Maps.Current!;
        Assert.True(map.C2CliffEdges);
        map.InsertCliff(Spot,new CliffMapData(new(1,0),100));
        string obb=Path.GetDirectoryName(Path.GetDirectoryName(PickupPyramidNativeExecutionTests.Resources()))!;
        var env=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        env.ImportBlockWorldObstacles(f.M.World,uint.MaxValue,false,[]);
        Assert.True(env.IsInCollision(305,150,0));   // on the learned strip
        Assert.False(env.IsInCollision(0,0,0));      // open ground
        using var stock=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath=""});
        stock.M.World.Maps.Current!.InsertCliff(Spot,new CliffMapData(new(1,0),100));
        var stockEnv=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        stockEnv.ImportBlockWorldObstacles(stock.M.World,uint.MaxValue,false,[]);
        Assert.False(stockEnv.IsInCollision(305,0,0)); // stock: cliffs are not planner obstacles
    }

    private static SourceMapData Edge=>new(MemoryMapContentType.InterestingEdge,100,100);

    [Fact]
    public void EdgeWallsMakeSeenEdgesHardExceptUnderHim()
    {
        // C2:edge-walls (robot run 20261210: explore drove off a camera-seen desk edge). Robot at the origin.
        using var f=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new(){EdgeWalls=true}});
        var map=f.M.World.Maps.Current!;
        Assert.True(map.C2EdgeWalls);
        map.InsertObject([new(200,-100),new(220,-100),new(220,100),new(200,100)],Edge);  // a seen edge ahead
        map.InsertObject([new(-10,-10),new(10,-10),new(10,10),new(-10,10)],Edge);       // a speck under him
        map.InsertObject([new(-200,-10),new(-180,-10),new(-180,10),new(-200,10)],Edge);  // an isolated speck behind him
        map.InsertObject([new(-70,-60),new(70,-60),new(70,-40),new(-70,-40)],Edge);       // a 140 mm run beside him
        string obb=Path.GetDirectoryName(Path.GetDirectoryName(PickupPyramidNativeExecutionTests.Resources()))!;
        var env=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        env.ImportBlockWorldObstacles(f.M.World,uint.MaxValue,false,[]);
        Assert.True(env.IsInCollision(210,0,0));    // the seen edge is a wall
        Assert.False(env.IsInCollision(0,0,0));     // the speck under him is not, so he can drive away
        Assert.False(env.IsInCollision(-190,0,0));  // an isolated speck is not an edge
        Assert.True(env.IsInCollision(0,-50,0));    // a run of edge beside him is
        using var stock=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath=""});
        stock.M.World.Maps.Current!.InsertObject([new(200,-100),new(220,-100),new(220,100),new(200,100)],Edge);
        var stockEnv=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        stockEnv.ImportBlockWorldObstacles(stock.M.World,uint.MaxValue,false,[]);
        Assert.False(stockEnv.IsInCollision(210,0,0)); // stock: seen edges are not planner obstacles
    }
}
