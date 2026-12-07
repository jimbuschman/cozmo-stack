using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;
using Client=Cozmo.Protocol.Tests.McpServerTests.Client;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class PersonSkillsTests
{
    private sealed class Detector(string? name,bool detect):IFaceDetector
    {
        internal bool DetectNow=detect;
        internal string? CurrentName=name;
        public bool IsAvailable=>true;
        public string Description=>"offline supplied face detector observation";
        public IReadOnlyList<DetectedFace> Detect(GrayImage image,uint timestamp)=>DetectNow?
            [new DetectedFace(CurrentName is null?-7:7,new FaceRect(65,35,90,90),new Vec2(75,80),new Vec2(115,80),Name:CurrentName,RollRad:0){NativeNewEntryRotatingTooFast=false}]:[];
    }
    private static JsonElement Data(JsonElement reply)=>reply.GetProperty("result").GetProperty("structuredContent");
    [Theory]
    [InlineData(null,null,true)]
    [InlineData("Jim","Jim",true)]
    [InlineData("Jim","Taylor",false)]
    [InlineData(null,null,false)]
    public async Task FindPersonTurnsToFreshMatchingFaceOrReturnsUsableScanImages(string? actualName,string? requestedName,bool expected)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var detector=new Detector(actualName,expected||actualName is not null);f.M.Vision.FaceDetector=detector;
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);await client.Initialize();
        object arguments=requestedName is null?new {detail=true}:new {name=requestedName,detail=true};
        int call=await client.Send("tools/call",new {name="find-person",arguments});var pending=client.Receive(call);
        uint image=1000;NativeLastFaceRunner? faceTurn=null;
        for(int tick=0;tick<800&&!pending.IsCompleted;tick++)
        {
            faceTurn??=f.Robot.ActionList.GetCurrentAction() as NativeLastFaceRunner;
            f.Motors();f.Image(image++,modes:1<<2);await Task.Delay(10);
        }
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));var data=Data(reply);
        Assert.True(expected==data.GetProperty("success").GetBoolean(),$"reply={data.GetProperty("status")} reason={data.GetProperty("reason")} report={data.GetProperty("report")} current={f.Robot.BehaviorManagerOwner?.Current?.Id}");
        if(expected)
        {
            Assert.Equal("completed",data.GetProperty("status").GetString());Assert.NotNull(faceTurn);
            Assert.Equal($"Cozmo found {(string.IsNullOrWhiteSpace(actualName)?"a face":actualName)} and turned toward the face.",data.GetProperty("summary").GetString());
            Assert.Equal(actualName is null?-7:7,data.GetProperty("faceId").GetInt32());
            Assert.Equal(0u,data.GetProperty("engineResult").GetUInt32());
            Assert.True(faceTurn.FacePoseAvailable);
            Assert.True(f.M.Vision.Faces.GetFace(actualName is null?-7:7)!.TurnedTowards);
            Assert.Empty(data.GetProperty("imageIds").EnumerateArray());
        }
        else
        {
            Assert.Equal("not-found",data.GetProperty("status").GetString());Assert.Null(faceTurn);
            var ids=data.GetProperty("imageIds").EnumerateArray().Select(i=>i.GetUInt32()).ToArray();
            int count=2*CozmoBridge.PersonScanHeadings(f.M.Vision.Calibration!);
            Assert.Equal(count,ids.Length);Assert.Equal(count,ids.Distinct().Count());
            Assert.Equal(count+1,reply.GetProperty("result").GetProperty("content").GetArrayLength());
            var details=data.GetProperty("images").EnumerateArray().ToArray();
            Assert.Equal(count,details.Length);
            Assert.Equal(Enumerable.Range(1,count),details.Select(i=>i.GetProperty("contentIndex").GetInt32()));
            Assert.Equal(count/2,details.Count(i=>i.GetProperty("scanPhase").GetString()=="raised"));
            Assert.All(details,entry=>Assert.Contains(2u,entry.GetProperty("processedModes").EnumerateArray().Select(m=>m.GetUInt32())));
            Assert.All(reply.GetProperty("result").GetProperty("content").EnumerateArray().Skip(1),p=>Assert.Equal("image/png",p.GetProperty("mimeType").GetString()));
            // A returned image may be used by the existing image-pose path; no unreturned ID was invented.
            var floor=await BridgeCommandTests.Invoke(bridge,"ground-distance",$"{{\"imageId\":{ids[0]},\"x\":160,\"y\":230}}");
            Assert.Equal("confirmed",floor.GetProperty("status").GetString());
        }
        var narrated=Data(await client.Tool("get_context",new {narrate=true,detail=true}));
        var action=narrated.GetProperty("narrationFacts").GetProperty("lastAction");
        Assert.Equal("find-person",action.GetProperty("command").GetString());
        Assert.Contains(expected?"completed":"failed: not-found",action.GetProperty("outcome").GetString()!);
    }

    [Fact]
    public async Task FindPersonRepeatsAtRaisedAngleWhenNeutralHasNoFace()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var detector=new Detector(null,false);f.M.Vision.FaceDetector=detector;
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var pending=bridge.FindPerson(null,true,CancellationToken.None);
        bool raised=false;uint image=1400;int mark=f.Rig.Mark();
        for(int i=0;i<700&&!pending.IsCompleted;i++)
        {
            f.Motors();raised|=f.Head>=CozmoBridge.PersonRaisedScanRadians-.02;
            detector.DetectNow=raised;f.Image(image++,modes:1<<2);await Task.Delay(10);
        }
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(raised,reply.Metadata.GetRawText());
        Assert.True(reply.Metadata.GetProperty("success").GetBoolean(),reply.Metadata.GetRawText());
        Assert.Equal(-7,reply.Metadata.GetProperty("faceId").GetInt32());
        Assert.Equal(CozmoBridge.PersonScanHeadings(f.M.Vision.Calibration!),reply.Metadata.GetProperty("report").GetProperty("scan").GetProperty("capturedHeadings").GetInt32());
        Assert.Equal(JsonValueKind.True,reply.Metadata.GetProperty("report").GetProperty("raisedScan").GetProperty("goalReached").ValueKind);
        Assert.Contains(f.Rig.SentSince(mark).OfType<SetHeadAngle>(),h=>Math.Abs(h.AngleRad-CozmoBridge.PersonRaisedScanRadians)<.01);
    }

    [Theory]
    [InlineData("Jim",true)]
    [InlineData("Taylor",false)]
    public async Task NamedFindHoldsUnnamedFaceUntilNativeIdentityRemap(string recognized,bool expected)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var detector=new Detector(null,true);f.M.Vision.FaceDetector=detector;
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var pending=bridge.FindPerson("Jim",true,CancellationToken.None);
        uint image=1700;NativeLastFaceRunner? turn=null;int held=0;
        for(int i=0;i<700&&!pending.IsCompleted;i++)
        {
            turn??=f.Robot.ActionList.GetCurrentAction() as NativeLastFaceRunner;
            f.Motors();f.Image(image++,modes:1<<2);
            if(turn is not null&&!ReferenceEquals(turn,f.Robot.ActionList.GetCurrentAction()))
            {
                held++;
                Assert.False(pending.IsCompleted);
                if(held==8)
                {
                    Assert.True(f.M.Vision.Faces.ChangeFaceID(-7,7,recognized));
                    detector.CurrentName=recognized;
                }
            }
            await Task.Delay(10);
            if(held>=8)break;
        }
        for(int i=0;i<100&&!pending.IsCompleted;i++)
        {f.Motors();f.Image(image++,modes:1<<2);await Task.Delay(10);}
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(held>=8,reply.Metadata.GetRawText());
        Assert.Equal(expected,reply.Metadata.GetProperty("success").GetBoolean());
        if(expected)
        {
            Assert.Equal(7,reply.Metadata.GetProperty("faceId").GetInt32());
            Assert.Equal("Jim",reply.Metadata.GetProperty("name").GetString());
        }
        else Assert.Contains("different person",reply.Metadata.GetProperty("reason").GetString());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApproachPersonUsesMeasuredStopShortAndLooksUpUnlessNativeCliffStopsIt(bool cliff)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Head=-.03f;f.Motors();f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var detector=new Detector(null,false);f.M.Vision.FaceDetector=detector;
        using var bridge=new CozmoBridge(f.Rig.Robot);f.Image(700);Assert.Equal(700u,bridge.GetCameraImage().Metadata.GetProperty("imageId").GetUInt32());
        var ground=(await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":160,"y":120}""")).GetProperty("report");
        double expected=ground.GetProperty("distanceMm").GetDouble()-300;Assert.InRange(expected,1,200);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(20));int mark=f.Rig.Mark();
        var task=BridgeCommandTests.Invoke(bridge,"approach-person","""{"imageId":700,"x":160,"y":120}""",cancel.Token);
        for(int i=0;i<100&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any()&&!task.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        var path=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());var drive=Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal(expected,drive.DistanceMm,3);f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});
        if(cliff)
        {
            f.Rig.Data(new RobotStopped{Field0=1});f.Rig.Data(new CliffEvent{Timestamp=f.Robot.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});f.Rig.Tick();
        }
        else
        {
            f.X+=(float)expected;f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});f.Rig.Tick();
        }
        for(uint id=701;id<900&&!task.IsCompleted;id++)
        {
            f.Motors(cliff?RobotStatusFlag.CliffDetected:0);detector.DetectNow=!cliff&&Math.Abs(f.Head-CozmoBridge.PersonLookUpRadians)<.01;
            f.Image(id,modes:1<<2);await Task.Delay(10);
        }
        var result=await task.WaitAsync(TimeSpan.FromSeconds(5));var report=result.GetProperty("report");
        Assert.Equal(!cliff,report.GetProperty("success").GetBoolean());
        bool raised=f.Rig.SentSince(mark).OfType<SetHeadAngle>().Any(h=>Math.Abs(h.AngleRad-CozmoBridge.PersonLookUpRadians)<.001);
        Assert.Equal(!cliff,raised);
        if(cliff){Assert.Contains("cliff",result.GetProperty("detail").GetString()!);Assert.True(drive.DestructionObserved);}
        else
        {
            Assert.Equal(0u,result.GetProperty("engineResult").GetUInt32());Assert.True(report.GetProperty("faceDetected").GetBoolean());
            Assert.Equal(300,report.GetProperty("stopShortMm").GetDouble());Assert.Equal(expected,report.GetProperty("approach").GetProperty("commandedDistanceMm").GetDouble(),3);
        }
        Assert.True(f.Robot.BehaviorManagerOwner!.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
    }

    [Fact]
    public async Task PersonAlreadyInsideMarginTurnsAndLooksUpWithoutDrivingCloser()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Head=-.15f;f.Motors();f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var detector=new Detector(null,false);f.M.Vision.FaceDetector=detector;
        using var bridge=new CozmoBridge(f.Rig.Robot);f.Image(700);bridge.GetCameraImage();
        var ground=(await BridgeCommandTests.Invoke(bridge,"ground-distance","""{"imageId":700,"x":200,"y":120}""")).GetProperty("report");
        Assert.InRange(ground.GetProperty("distanceMm").GetDouble(),1,299);
        int mark=f.Rig.Mark();var pending=BridgeCommandTests.Invoke(bridge,"approach-person","""{"imageId":700,"x":200,"y":120}""");
        for(uint id=701;id<870&&!pending.IsCompleted;id++)
        {
            f.Motors();detector.DetectNow=Math.Abs(f.Head-CozmoBridge.PersonLookUpRadians)<.01;f.Image(id,modes:1<<2);await Task.Delay(10);
        }
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(4));Assert.True(reply.GetProperty("report").GetProperty("success").GetBoolean(),reply.GetRawText());
        Assert.Equal(ground.GetProperty("worldHeadingRad").GetDouble(),f.Yaw,3);
        Assert.Empty(f.Rig.SentSince(mark).OfType<ExecutePath>());
        Assert.Contains(f.Rig.SentSince(mark).OfType<SetHeadAngle>(),h=>Math.Abs(h.AngleRad-CozmoBridge.PersonLookUpRadians)<.001);
        Assert.True(reply.GetProperty("report").GetProperty("approach").GetProperty("withinStopShortMargin").GetBoolean());
    }

    [Fact]
    public async Task PersonScanKeepsFreeplayParkedUntilItsLastTurnAndReleasesItOnExit()
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(true);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);f.M.Vision.FaceDetector=new Detector(null,false);
        using var bridge=new CozmoBridge(f.Rig.Robot);using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True(f.Rig.Robot.GetFreeplayObservation()!.Enabled);
        var pending=bridge.FindPerson(null,false,cancel.Token);
        Assert.True(f.Rig.Robot.GetFreeplayObservation()!.PausedForCommand);
        uint frame=1200;
        for(int i=0;i<200&&!pending.IsCompleted;i++)
        {
            f.Motors();f.Image(frame++,modes:1<<2);await Task.Delay(10);
        }
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(4));Assert.Equal("not-found",reply.Metadata.GetProperty("status").GetString());
        Assert.True(f.Rig.Robot.GetFreeplayObservation()!.Enabled);
        Assert.True(f.Rig.Robot.GetFreeplayObservation()!.Active);
        Assert.False(f.Rig.Robot.GetFreeplayObservation()!.PausedForCommand);
    }

    [Fact]
    public async Task AboveHorizonRefusesWithoutAnyBodyOrHeadMotion()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=-.03f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);using var bridge=new CozmoBridge(f.Rig.Robot);f.Image(700);bridge.GetCameraImage();int mark=f.Rig.Mark();
        await using var client=new Client(bridge);await client.Initialize(normal:false);
        var reply=await client.Tool("approach-person",new {imageId=700,x=160,y=0});var result=Data(reply);
        Assert.False(result.GetProperty("success").GetBoolean());Assert.Contains("horizon",result.GetProperty("reason").GetString()!);
        Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(result.GetProperty("summary").GetString(),reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain(f.Rig.SentSince(mark),m=>m is SetBodyAngle or SetHeadAngle or ExecutePath);
    }
    [Fact]
    public void RecordedPrincipalPointRequiresFourteenOverlappingStops()
    {
        var calibration=CameraCalibration.Nominal() with {FocalLengthX=294.716431,CenterX=143.162918,FocalLengthY=294.899353,CenterY=117.454437};
        int headings=CozmoBridge.PersonScanHeadings(calibration);
        Assert.Equal(14,headings);
        double smallerHalf=Math.Atan2(calibration.CenterX,calibration.FocalLengthX);
        Assert.True(Math.Tau/headings<=smallerHalf);
        Assert.True(Math.Tau/6>Math.Atan2(calibration.Columns-calibration.CenterX,calibration.FocalLengthX)+smallerHalf);
    }

    [Fact]
    public async Task RaisedOverlappingScanFindsSeatedFaceBetweenOldSixtyDegreeStops()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var detector=new Detector("Jim",false);f.M.Vision.FaceDetector=detector;
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var pending=bridge.FindPerson("Jim",true,CancellationToken.None);
        const float target=MathF.PI/6;uint image=1900;
        for(int i=0;i<800&&!pending.IsCompleted;i++)
        {
            f.Motors();
            // Half-offscreen at both old 60-degree stops, fully visible when
            // the raised scan actually overlaps the direction.
            detector.DetectNow=f.Head>=CozmoBridge.PersonRaisedScanRadians-.02&&Math.Abs(Math.IEEERemainder(f.Yaw-target,Math.Tau))<.15;
            f.Image(image++,modes:1<<2);await Task.Delay(10);
        }
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reply.Metadata.GetProperty("success").GetBoolean(),reply.Metadata.GetRawText());
        Assert.Equal("Jim",reply.Metadata.GetProperty("name").GetString());
        var raised=reply.Metadata.GetProperty("report").GetProperty("raisedScan");
        Assert.True(raised.GetProperty("goalReached").GetBoolean());
        Assert.Contains(raised.GetProperty("images").EnumerateArray(),i=>Math.Abs(Math.IEEERemainder(i.GetProperty("worldHeadingRad").GetDouble()-target,Math.Tau))<.15);
    }

    [Fact]
    public async Task FindPersonDoesNotLeaveStopOnWrongModeEvenWhenImageIsStill()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        f.M.Vision.FaceDetector=new Detector("Jim",true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        int mark=f.Rig.Mark();uint image=2300;
        var pending=bridge.FindPerson("Jim",true,CancellationToken.None);
        // First heading is the current heading: native zero-turn may send
        // no body command. A premature still-frame acceptance would queue
        // the NONZERO second heading, which does send SetBodyAngle.
        for(int i=0;i<12;i++)
        {f.Motors();f.Image(image++,modes:1<<1);await Task.Delay(5);}
        Assert.False(pending.IsCompleted);
        Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        int turns=0;
        for(int i=0;i<8;i++){f.Motors();f.Image(image++,modes:1<<4);await Task.Delay(5);}
        Assert.False(pending.IsCompleted);
        Assert.Equal(turns,f.Rig.SentSince(mark).OfType<SetBodyAngle>().Count());
        for(int i=0;i<120&&!pending.IsCompleted;i++){f.Motors();f.Image(image++,modes:1<<2);await Task.Delay(10);}
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reply.Metadata.GetProperty("success").GetBoolean(),reply.Metadata.GetRawText());
        var scan=reply.Metadata.GetProperty("report").GetProperty("scan");
        Assert.Single(scan.GetProperty("images").EnumerateArray());
        Assert.Contains(2u,scan.GetProperty("images")[0].GetProperty("processedModes").EnumerateArray().Select(v=>v.GetUInt32()));
    }
    [Fact]
    public void RecordedDecemberSevenScanReturnedRawImagesAndBothComparisonFramesRanModeTwo()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC7_PERSON_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var replies=new Dictionary<int,JsonElement>();
        using var stream=new FileStream(Path.Combine(bundle,"events.jsonl"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        using var reader=new StreamReader(stream);
        while(reader.ReadLine() is {} line)
        {
            using var doc=JsonDocument.Parse(line);var r=doc.RootElement;
            if(r.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.GetInt32() is 18 or 21 or 24&&
                r.TryGetProperty("result",out var result)&&result.TryGetProperty("structuredContent",out var content))
                replies[id.GetInt32()]=content.Clone();
            if(replies.Count==3)break;
        }
        Assert.Equal("not-found",replies[18].GetProperty("status").GetString());
        var neutral=replies[18].GetProperty("images").EnumerateArray().ToArray();
        Assert.Equal(6,neutral.Length);Assert.All(neutral,i=>Assert.False(i.GetProperty("visionProcessed").GetBoolean()));
        Assert.Equal(6983u,replies[21].GetProperty("imageId").GetUInt32());
        Assert.Equal(7083u,replies[24].GetProperty("imageId").GetUInt32());
        Assert.Empty(replies[21].GetProperty("faces").EnumerateArray());
        Assert.Single(replies[24].GetProperty("faces").EnumerateArray());
        foreach(int id in new[]{21,24})Assert.Contains(2u,replies[id].GetProperty("processedModes").EnumerateArray().Select(m=>m.GetUInt32()));
        Assert.DoesNotContain(4u,replies[21].GetProperty("processedModes").EnumerateArray().Select(m=>m.GetUInt32()));
    }
}
