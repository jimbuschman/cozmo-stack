using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2DeskEdgeTests
{
    private static RobotState State(int x,uint t,uint frame=1,RobotStatusFlag flags=RobotStatusFlag.AreWheelsMoving)
        =>new(){Timestamp=t,PoseOriginId=1,PoseFrameId=frame,Pose=new(){X=x,Y=0},Status=(uint)flags};

    [Theory]
    [InlineData("safe",true)]
    [InlineData("approach",false)]
    [InlineData("cliff",false)]
    [InlineData("frame",false)]
    [InlineData("gap",false)]
    [InlineData("pickup",false)]
    public void OnlyContinuousCliffFreeCrossingOfTheFullBodyExtentCertifiesLocalSeam(string kind,bool expected)
    {
        var travel=new C2EdgeTravel();uint stamp=1;
        for(int x=-90;x<=(kind=="approach"?20:90);x+=5,stamp+=30)
        {
            if(kind=="gap"&&x==0)stamp+=500;
            var state=State(x,stamp,kind=="frame"&&x>=0?2u:1u,
                kind=="pickup"&&x==0?RobotStatusFlag.IsPickedUp:RobotStatusFlag.AreWheelsMoving);
            travel.Observe(state,!((kind is "cliff" or "pickup")&&x==0));
        }
        Assert.Equal(expected,travel.Verifies([new(0,-10),new(0,10)]));
        Assert.False(travel.Verifies([new(0,90),new(0,100)]));
        Assert.False(travel.Verifies([new(0,-100),new(0,100)]));
        // A physical cliff remains independently hard in the planner.
    }

    [Fact]
    public void VerifiedCrossingRelaxesOnlyLocalFragmentsAndNewUnverifiedEdgeInvalidatesPath()
    {
        var map=new MemoryMap();Vec2[] line=[new(0,-100),new(0,100)];
        map.ReadC2Hazards=()=>[new(default,MemoryMapContentType.InterestingEdge,null,line,line,130000)];
        Assert.True(map.C2UnverifiedEdgeBlocksRay(new(-90,0),new(90,0)));
        uint stamp=1;
        for(int x=-90;x<=90;x+=5,stamp+=30)map.ObserveC2EdgeTravel(State(x,stamp),true);
        Assert.Contains(map.PlanningHazards(),h=>h.Crossable);
        Assert.Contains(map.PlanningHazards(),h=>!h.Crossable);
        Assert.False(map.C2UnverifiedEdgeBlocksRay(new(-90,0),new(90,0)));
        Assert.True(map.C2UnverifiedEdgeBlocksRay(new(-90,80),new(90,80)));
        var previous=C2PlanningFootprint.Capture(map);
        Vec2[] newEdge=[new(50,-10),new(50,10)];
        var prior=map.ReadC2Hazards;
        map.ReadC2Hazards=()=>prior().Append(new(default,MemoryMapContentType.InterestingEdge,null,newEdge,newEdge,0)).ToArray();
        // This edge was not crossed far enough on both sides (x=90 only).
        PathSegment[] path=[NativePlanDependencies.DefineLine(-90,0,90,0,50,100,100)];
        Assert.True(C2PlanningFootprint.ChangedAlong(previous,C2PlanningFootprint.Capture(map),path,0,new(-90,0)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeAcceptedF0TravelOnlyCertifiesACliffFreeCrossing(bool cliff)
    {
        using var f=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new(){ObstacleMemory=true}});
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.X=-90;f.Y=0;f.Motors();
        var map=f.M.World.Maps.Current!;Vec2[] line=[new(0,-10),new(0,10)];
        map.ReadC2Hazards=()=>[new(default,MemoryMapContentType.InterestingEdge,null,line,line,0)];
        Assert.True(map.C2UnverifiedEdgeBlocksRay(new(-90,0),new(90,0)));
        for(int x=-85;x<=90;x+=5)
        {
            f.X=x;var flags=RobotStatusFlag.AreWheelsMoving|RobotStatusFlag.IsMoving;
            if(cliff&&x==0)flags|=RobotStatusFlag.CliffDetected;
            f.Motors(flags);
        }
        Assert.Equal(cliff,map.C2UnverifiedEdgeBlocksRay(new(-90,0),new(90,0)));
    }

    [Fact]
    public void RecordedDecemberSixMapAndCommandRefuseObservedUnverifiedEdge()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC6_DESK_EDGE_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        // This map response's polygon list was truncated (4 of 946 hazards).
        // Replay the actual full rendered yellow edge pixels, conservatively
        // treating both type-9 and type-10 colours as unverified. Not a claim
        // that the raster can reconstruct the exact native polygon list.
        using var stream=new FileStream(Path.Combine(bundle,"events.jsonl"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        using var reader=new StreamReader(stream);JsonElement mapJson=default;byte[]? image=null;
        while(reader.ReadLine() is {} line)
        {
            using var document=JsonDocument.Parse(line);var row=document.RootElement;
            if(!row.TryGetProperty("id",out var id)||id.ValueKind!=JsonValueKind.Number||id.GetInt32()!=97||
                !row.TryGetProperty("result",out var result))continue;
            mapJson=result.GetProperty("structuredContent").Clone();
            image=Convert.FromBase64String(result.GetProperty("content").EnumerateArray().Single(c=>c.GetProperty("type").GetString()=="image").GetProperty("data").GetString()!);break;
        }
        Assert.NotNull(image);
        var pixels=StbImageSharp.ImageResult.FromMemory(image!,StbImageSharp.ColorComponents.RedGreenBlue);
        Assert.Equal(384,pixels.Width);var pose=mapJson.GetProperty("pose");
        double cx=pose.GetProperty("xMm").GetDouble(),cy=pose.GetProperty("yMm").GetDouble(),scale=1400.0/384;
        var hazards=new List<MappedHazard>();
        for(int y=0;y<384;y++)for(int x=0;x<384;x++)
        {
            int index=(y*pixels.Width+x)*3;var data=pixels.Data;
            if((data[index],data[index+1],data[index+2]) is not ((190,200,124) or (240,196,103)))continue;
            double left=cx+(x-192)*scale,top=cy-(y-192)*scale;
            Vec2[] poly=[new(left,top),new(left+scale,top),new(left+scale,top-scale),new(left,top-scale)];
            hazards.Add(new(default,MemoryMapContentType.InterestingEdge,null,poly,poly,0));
        }
        Assert.Equal(347,hazards.Count);
        // Current-origin/frame F0 prefix is an upper bound on proof: replay
        // clear status bits but do not presume an off-treads/event classifier.
        // Even that generous model does not certify the four actual disclosed
        // edge line footprints (age 145638 ms, previously discarded by age).
        var travel=new C2EdgeTravel();int priorStates=0;
        foreach(var (_,message) in RecordedRobotInput.ReadInbound(bundle,t=>t>=721246,1266138,[0xF0],discardRetries:true))
        {
            var state=(RobotState)message;
            if(state.PoseOriginId!=3||state.PoseFrameId!=15)continue;
            travel.Observe(state,(state.Status&(uint)(RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsPickedUp|RobotStatusFlag.IsFalling|RobotStatusFlag.CliffDetected))==0);
            priorStates++;
        }
        Assert.True(priorStates>1000);
        var disclosed=mapJson.GetProperty("rememberedHazards").EnumerateArray().ToArray();
        Assert.Equal(4,disclosed.Length);
        foreach(var hazard in disclosed)
        {
            var line=hazard.GetProperty("currentPolygon").EnumerateArray().Select(v=>new Vec2(v.GetProperty("x").GetDouble(),v.GetProperty("y").GetDouble())).ToArray();
            Assert.False(travel.Verifies(line));
            hazards.Add(new(default,MemoryMapContentType.InterestingEdge,null,line,line,hazard.GetProperty("ageMs").GetInt64()));
        }
        using var f=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new(){ObstacleMemory=true}});
        f.X=(float)cx;f.Y=(float)cy;f.Yaw=pose.GetProperty("headingRad").GetSingle();f.Motors();
        var map=f.M.World.Maps.Current!;map.ReadC2Hazards=()=>hazards.ToArray();
        Assert.True(map.C2UnverifiedEdgeBlocksRay(new(cx,cy),new(-290,-100)));
        using var goal=new Pose3d(Rotation3d.FromAngleAxis(3.14f,new(0,0,1)),new(-290,-100,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
        int mark=f.Rig.Mark();
        Assert.Equal(1,f.Rig.Robot.Motion.Path.StartNativeDrivingToPose(f.M,[goal],new PathGoalIndex(),false));
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
        Assert.Contains(f.Rig.Log,l=>l.Contains("goal beyond unverified visual edge"));
        // The baseline does not import the C2 overlay; its original native
        // type-3-only import is unchanged. No actual hardware safety claim.
    }
}
