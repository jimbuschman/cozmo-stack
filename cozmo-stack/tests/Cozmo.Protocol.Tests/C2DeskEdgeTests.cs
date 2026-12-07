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
    public void VerificationIsLocalButNeitherCameraFragmentInvalidatesPath()
    {
        var map=new MemoryMap();Vec2[] line=[new(0,-100),new(0,100)];
        map.ReadC2Hazards=()=>[new(default,MemoryMapContentType.InterestingEdge,null,line,line,130000)];
        Assert.True(map.C2HasUnverifiedEdgeOnRay(new(-90,0),new(90,0)));
        uint stamp=1;
        for(int x=-90;x<=90;x+=5,stamp+=30)map.ObserveC2EdgeTravel(State(x,stamp),true);
        Assert.Contains(map.PlanningHazards(),h=>h.Crossable);
        Assert.Contains(map.PlanningHazards(),h=>!h.Crossable);
        Assert.False(map.C2HasUnverifiedEdgeOnRay(new(-90,0),new(90,0)));
        Assert.True(map.C2HasUnverifiedEdgeOnRay(new(-90,80),new(90,80)));
        var previous=C2PlanningFootprint.Capture(map);
        Vec2[] newEdge=[new(50,-10),new(50,10)];
        var prior=map.ReadC2Hazards;
        map.ReadC2Hazards=()=>prior().Append(new(default,MemoryMapContentType.InterestingEdge,null,newEdge,newEdge,0)).ToArray();
        // This edge was not crossed far enough on both sides (x=90 only).
        PathSegment[] path=[NativePlanDependencies.DefineLine(-90,0,90,0,50,100,100)];
        Assert.False(C2PlanningFootprint.ChangedAlong(previous,C2PlanningFootprint.Capture(map),path,0,new(-90,0)));
        Assert.False(map.HasPlanningCollisionRay(new(-90,0),new(90,0)));
        map.ReadC2Hazards=()=>[new(default,MemoryMapContentType.Cliff,null,newEdge,newEdge,0)];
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
        Assert.True(map.C2HasUnverifiedEdgeOnRay(new(-90,0),new(90,0)));
        for(int x=-85;x<=90;x+=5)
        {
            f.X=x;var flags=RobotStatusFlag.AreWheelsMoving|RobotStatusFlag.IsMoving;
            if(cliff&&x==0)flags|=RobotStatusFlag.CliffDetected;
            f.Motors(flags);
        }
        Assert.Equal(cliff,map.C2HasUnverifiedEdgeOnRay(new(-90,0),new(90,0)));
    }

    [Fact]
    public void RecordedDecemberSixCliffStopReproducesMeasuredOverrun()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC6_DESK_EDGE_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var samples=RecordedRobotInput.ReadInbound(bundle,t=>t>=1274900,1275560,[0xF0],discardRetries:true)
            .Select(e=>(RobotState)e.Message).Where(s=>s.PoseOriginId==3&&s.PoseFrameId==15).ToArray();
        int flag=Array.FindIndex(samples,s=>s.Timestamp==1280535);
        Assert.True(flag>0);
        Assert.False(samples[flag-1].Has(RobotStatusFlag.CliffDetected));
        Assert.True(samples[flag].Has(RobotStatusFlag.CliffDetected));
        Assert.Equal(1280505u,samples[flag-1].Timestamp);
        int zero=Array.FindIndex(samples,flag,s=>s.LwheelSpeedMmps==0&&s.RwheelSpeedMmps==0);
        Assert.True(zero>flag);
        Assert.Equal(210u,samples[zero].Timestamp-samples[flag].Timestamp);
        double travel=0;
        for(int i=flag;i<=zero;i++)
        {
            Assert.Equal(0u,samples[i].Status&(uint)(RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsPickedUp|RobotStatusFlag.IsFalling));
            if(i==flag)continue;
            double dx=samples[i].Pose.X-samples[i-1].Pose.X,dy=samples[i].Pose.Y-samples[i-1].Pose.Y;
            travel+=Math.Sqrt(dx*dx+dy*dy);
        }
        Assert.InRange(travel,6.53,6.57);
        Assert.Equal(7,samples[flag-1].CurrPathSegment);
        Assert.True(samples[flag-1].Pose.Pitch<-.7f); // already pitching before firmware reports cliff
        Assert.Equal(-1,samples[flag].CurrPathSegment);
        var inAir=Array.FindIndex(samples,zero,s=>s.Has(RobotStatusFlag.IsPickedUp));
        Assert.True(inAir>zero);
        Assert.All(samples[zero..(inAir+1)],s=>{Assert.Equal(0f,s.LwheelSpeedMmps);Assert.Equal(0f,s.RwheelSpeedMmps);});
        var outbound=RecordedRobotInput.ReadOutbound(bundle,t=>t>=1275070,1275507.5,
            Enumerable.Range(0,256).Select(t=>(byte)t).ToArray()).Select(e=>e.Message.Id).ToArray();
        Assert.Contains(RobotMessageId.Stop,outbound);
        Assert.All(outbound,id=>Assert.Contains(id,new[]{RobotMessageId.Stop,RobotMessageId.SetBackpackLightsMiddle,RobotMessageId.SetBackpackLightsTurnSignals}));
        // Even infinite braking cannot meet half this measured displacement
        // at the ordinary native planner reverse default (80 mm/s, 0x00C535E0),
        // with the observed 210 ms interval alone. No guessed crossing speed.
        Assert.True(PathMotionProfile.Default.ReverseSpeedMmps*.210>travel/2);
    }

    [Fact]
    public void RecordedDecemberSixCameraEdgesAreSoftButLearnedStopRefusesTheGoal()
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
        string directory=Directory.CreateTempSubdirectory("cozmo-dec6-stop-").FullName;
        try
        {
        using var f=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=directory,C2=new(){ObstacleMemory=true,SurfaceBoundary=true}});
        f.X=(float)cx;f.Y=(float)cy;f.Yaw=pose.GetProperty("headingRad").GetSingle();f.Motors();
        var map=f.M.World.Maps.Current!;map.ReadC2Hazards=()=>hazards.ToArray();
        Assert.True(map.C2HasUnverifiedEdgeOnRay(new(cx,cy),new(-290,-100)));
        using var goal=new Pose3d(Rotation3d.FromAngleAxis(3.14f,new(0,0,1)),new(-290,-100,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId));
        int mark=f.Rig.Mark();
        Assert.False(map.HasPlanningCollisionRay(new(cx,cy),new(-290,-100)));
        var physicalStop=new DeskCliffStop(new(-240.297,-91.964,-2.015),0,1280535,true);
        var boundary=new SurfacePolygon([], [physicalStop]);
        Assert.False(boundary.Allows(new(-290,-100)));
        // The captured F0 position is a conservative local constraint, not a guessed detector line.
        Assert.False(boundary.AllowsPath([new PathSegment.Line(-170,-10,-252.928924f,-92.928932f,55.205547f,99.634453f,80.365547f)]));
        using(var learned=new Pose3d(Rotation3d.FromAngleAxis((float)physicalStop.Pose.HeadingRad,new(0,0,1)),new(physicalStop.Pose.XMm,physicalStop.Pose.YMm,0),parent:f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId)))
            f.Rig.Engine.SurfaceBoundary.ObserveCliff(f.Robot,f.M.World,learned,0,physicalStop.Timestamp,localOnly:true);
        Assert.Equal(1,f.Rig.Robot.Motion.Path.StartNativeDrivingToPose(f.M,[goal],new PathGoalIndex(),false));
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
        Assert.Contains(f.Rig.Log,l=>l.Contains("goal or start outside surface boundary"));
        }
        finally{Directory.Delete(directory,true);}
        // The baseline does not import the C2 overlay; its original native
        // type-3-only import is unchanged. No actual hardware safety claim.
    }
    // The recorded report disclosed the fragment's bounding box rather than
    // its endpoint ordering; both possible diagonals must have the same result.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DecemberSevenDisclosedCameraFragmentAdmitsCapturedStartAndChargerGoal(bool reversed)
    {
        using var f=new Fixture(engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new(){ObstacleMemory=true}});
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        const float startX=247.968475f,startY=-11.066286f,startYaw=-2.3496768f;
        const float goalX=196.25061f,goalY=-.18751669f,goalYaw=3.140484f;
        Vec2[] fragment=[new(226.87435913085938,reversed?14.835428237915039:12.859073638916016),new(232.15133666992188,reversed?12.859073638916016:14.835428237915039)];
        var map=f.M.World.Maps.Current!;
        map.ReadC2Hazards=()=>[new(new(1,1),MemoryMapContentType.InterestingEdge,null,fragment,fragment,20150,ObservedTimestamp:50000)];
        var diagnostics=new List<string>();map.C2HazardDecision=diagnostics.Add;
        string obb=Path.GetDirectoryName(Path.GetDirectoryName(PickupPyramidNativeExecutionTests.Resources()))!;
        var env=new LatticeEnvironment(MotionPrimitiveSet.FromObb(obb)!);
        env.ImportBlockWorldObstacles(f.M.World,uint.MaxValue,false,[]);
        bool StartCollision()=>env.IsInCollision(startX-20*MathF.Cos(startYaw),startY-20*MathF.Sin(startYaw),startYaw);
        bool GoalCollision()=>env.IsInCollision(goalX-20*MathF.Cos(goalYaw),goalY-20*MathF.Sin(goalYaw),goalYaw);
        Assert.False(StartCollision());
        Assert.False(GoalCollision());
        var planner=new LatticePlanner(env);
        var start=new StateC(startX-20*MathF.Cos(startYaw),startY-20*MathF.Sin(startYaw),startYaw);
        var goal=new StateC(goalX-20*MathF.Cos(goalYaw),goalY-20*MathF.Sin(goalYaw),goalYaw);
        Assert.True(planner.CheckContextStart(start,out _));
        Assert.True(planner.GoalIsValid(goal));
        Assert.NotNull(planner.ComputePath(start,[goal]));
        Assert.DoesNotContain(diagnostics,l=>l.Contains("hard collision")&&l.Contains("InterestingEdge"));

        // Two exact recorded consecutive safe moving samples (the earlier
        // one starts the continuity chain; only the latter supplies the quad).
        var first=State(220,56305);first.Pose.X=218.6139221f;first.Pose.Y=.5371906f;first.Pose.Angle=.01201232f;first.PoseFrameId=0;
        var second=State(221,56335);second.Pose.X=220.5517273f;second.Pose.Y=.5521431f;second.Pose.Angle=.0110288f;second.PoseFrameId=0;
        map.ObserveC2EdgeTravel(first,true);map.ObserveC2EdgeTravel(second,true);
        Assert.True(Assert.Single(map.PlanningHazards()).Crossable);
        env.ImportBlockWorldObstacles(f.M.World,uint.MaxValue,false,[]);
        Assert.False(StartCollision());Assert.False(GoalCollision());
        Assert.False(map.C2HasUnverifiedEdgeOnRay(new(230,0),new(230,30)));
    }

    [Fact]
    public void FootprintProofIsLocalLaterThanObservationAndNeverSurvivesUnsafeSampleOrFrameChange()
    {
        var map=new MemoryMap();
        Vec2[] near=[new(-3,-3),new(3,3)],far=[new(0,60),new(0,70)];
        var origin=new RoomOrigin(1,1);
        MappedHazard Edge(Vec2[] p,uint observed,RoomOrigin? source=null)=>new(source??origin,MemoryMapContentType.InterestingEdge,null,p,p,0,ObservedTimestamp:observed);
        var hazards=new[]{Edge(near,1),Edge(near,91),Edge(far,1),Edge(near,1,new(1,1,Guid.NewGuid()))};
        map.ReadC2Hazards=()=>hazards;
        // In-place turn: accepted wheel motion with no straight crossing.
        var a=State(0,30);var b=State(0,60);b.Pose.Angle=.3f;
        map.ObserveC2EdgeTravel(a,true);map.ObserveC2EdgeTravel(b,true);
        Assert.Equal(new[]{true,false,false,false},map.PlanningHazards().Select(h=>h.Crossable).ToArray());
        map.ObserveC2EdgeTravel(State(0,90,flags:RobotStatusFlag.CliffDetected),false);
        Assert.DoesNotContain(map.PlanningHazards(),h=>h.Crossable);
        map.ObserveC2EdgeTravel(State(0,120),true);map.ObserveC2EdgeTravel(State(0,150),true);
        Assert.True(map.PlanningHazards().First().Crossable);
        map.ObserveC2EdgeTravel(State(0,180,frame:2),true);
        Assert.DoesNotContain(map.PlanningHazards(),h=>h.Crossable);
        // A line partly covered must remain an unverified drop at its outer end.
        Vec2[] longEdge=[new(0,-80),new(0,80)];
        map.ReadC2Hazards=()=>[Edge(longEdge,1)];
        map.ObserveC2EdgeTravel(State(0,210,frame:2),true);
        Assert.Contains(map.PlanningHazards(),h=>h.Crossable);
        Assert.True(map.C2HasUnverifiedEdgeOnRay(new(-30,60),new(30,60)));
    }

    [Fact]
    public void RecordedDecemberSevenCliffFreeDriveCoversTheDisclosedFragment()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC7_DESK_EDGE_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        using var stream=new FileStream(Path.Combine(bundle,"events.jsonl"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        using var reader=new StreamReader(stream);JsonElement result=default;double replyAt=0;
        while(reader.ReadLine() is {} line)
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(row.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.GetInt32()==14&&
                row.TryGetProperty("result",out var value))
            {result=value.GetProperty("structuredContent").Clone();replyAt=row.TryGetProperty("atMs",out var at)?at.GetDouble():70271;break;}
        }
        Assert.Equal(50331667u,result.GetProperty("engineResult").GetUInt32());
        var report=result.GetProperty("report").GetProperty("plannerContext").GetProperty("points")[0];
        var hazard=report.GetProperty("rememberedHazards")[0];
        var bounds=hazard.GetProperty("bounds").EnumerateArray().Select(x=>x.GetDouble()).ToArray();
        Vec2[][] alternatives=[[new(bounds[0],bounds[1]),new(bounds[2],bounds[3])],[new(bounds[0],bounds[3]),new(bounds[2],bounds[1])]];
        // Age is host time, not exact robot observation timestamp. Begin
        // 500 ms AFTER the age-derived host cutoff, then use the first raw
        // robot stamp as a conservative later threshold for physical proof.
        double cutoff=replyAt-hazard.GetProperty("ageMs").GetInt64()+500;
        var travel=new C2EdgeTravel();uint? afterObservation=null;int accepted=0;
        foreach(var (_,message) in RecordedRobotInput.ReadInbound(bundle,t=>t>=cutoff,replyAt,[0xF0],discardRetries:true))
        {
            var state=(RobotState)message;
            if(state.PoseOriginId!=1||state.PoseFrameId!=0)continue;
            afterObservation??=state.Timestamp;
            bool safe=(state.Status&(uint)(RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsPickedUp|RobotStatusFlag.IsFalling|RobotStatusFlag.CliffDetected))==0;
            travel.Observe(state,safe);if(safe)accepted++;
        }
        Assert.True(accepted>100);Assert.NotNull(afterObservation);
        foreach(var fragment in alternatives)
        {
            Assert.False(travel.Verifies(fragment)); // former long straight-crossing criterion did not certify it
            Assert.True(travel.CoveredSince(new(1,1),afterObservation,fragment));
        }
    }
}