using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class VisionStill3RecordedTests
{
    // Source oracle: shipped ApplyCLAHE 0x006B44E0 / image pick
    // 0x006B47A8 and MarkerDetector::Detect 0x008753B6. Do not demand a
    // marker report from frames on which the shipped detector finds none.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealStillAndPostPickupFramesMatchShippedDetectorAndResumeReports(bool roughPickup)
    {
        string? bundle=Environment.GetEnvironmentVariable(roughPickup?"COZMO_SESSION13_PICKUP_BUNDLE":"COZMO_SESSION13_VISION_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var expected=roughPickup
            ? new Dictionary<uint,bool>{{39095,false},{39305,false},{39620,false},{39795,false},{39820,true},{39821,true},{39822,true},{39823,true},{39824,true},{39825,true},{39826,true},{39827,true},{39828,true},{39829,true},{39830,true},{39831,true},{39832,true},{39833,true},{39834,true},{39835,true},{39842,true}}
            : new Dictionary<uint,bool>{{40523,true},{40530,true},{40544,true},{40558,true},{40565,false},{40572,false},
                {40586,false},{40607,false},{40614,true},{40628,true},{40635,true},{40649,true},{40670,true}};
        var from=roughPickup?1480000:22000;
        var to=roughPickup?1540000:36000;
        var input=Read(bundle,from,to,expected.Keys);
        using var f=Create(input);var vision=f.M.Vision;
        var reports=new ConcurrentQueue<NativeObservedObject>();
        using var subscription=f.Rig.Engine.AnimationMessages.SubscribeMessage(0x44,true,m=>reports.Enqueue(Assert.IsType<NativeObservedObject>(m)));
        var actual=NativeReportTimes(bundle,from,to);
        int positive=0;
        foreach(var id in expected.Keys.Order())
        {
            var frame=Deliver(f,input,id);
            Assert.Equal(expected[id],vision.LastResult!.Markers.Any(m=>m.Code==MarkerType.Charger));
            // Only exact hardware 0x44 timestamps are source-positive
            // reports: frames not processed by the original mailbox or
            // still awaiting native pose confirmation are not forced positive.
            if(expected[id])positive++;
            if(positive>=3&&expected[id]&&actual.Charger.Contains(frame.Timestamp))
                Assert.Contains(reports,r=>r.Timestamp==frame.Timestamp&&r.Type==(uint)ObjectType.Charger_Basic);
        }
        Assert.Contains(reports,r=>r.Type==(uint)ObjectType.Charger_Basic);
        Assert.True(actual.Processed>100);
        Assert.Equal(actual.Processed,actual.MarkerAndFaceModes);
        // The real raw results (not the compact/significant MCP page) show
        // resumed detections after the no-detection interval.
        Assert.Contains(actual.Charger,t=>t> (roughPickup?1542000u:29300u));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExposurePolicyUsesRecordedPixelsAndNeverExceedsReportedLimits(bool pickup)
    {
        string? bundle=Environment.GetEnvironmentVariable(pickup?"COZMO_SESSION13_PICKUP_BUNDLE":"COZMO_SESSION13_VISION_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        uint[] ids=pickup?[39095,39305,39620,39795,39820,39830]:[40565,40572,40586,40607,40614,47295,53186,53215,53241,53261,53280,53298];
        var input=Read(bundle,pickup?1480000:22000,pickup?1540000:906000,ids);
        var pipe=new ExposurePipeline((_,_,_,_)=>{});pipe.SetExposureParameters(115,.5f,.8f,2);
        var processor=new ImageQualityProcessor {Pipeline=pipe,Settings=new ImageQualitySettings()};
        var settings=new List<(double At,float Gain,int Exposure)>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            if(!line.Contains("\"tag\":\"0x57\"",StringComparison.Ordinal))continue;
            using var json=JsonDocument.Parse(line);
            if(!json.RootElement.GetProperty("outbound").GetBoolean())continue;
            var bytes=Convert.FromHexString(json.RootElement.GetProperty("payloadHex").GetString()!);
            if(bytes.Length==8 && bytes[7]==0)
                settings.Add((json.RootElement.GetProperty("atMs").GetDouble(),
                    BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1))),
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(5))));
        }
        int changed=0;
        foreach(var id in ids)
        {
            Assert.True(input.Frames[id].TryDecodeGray(out var gray,out var error),error);
            var sent=settings.Last(x=>x.At<=input.At[id]);
            var state=new CameraSettings.QualityCameraState(sent.Exposure,sent.Gain,1,67,.1f,3.984375f);
            if(pickup && id<=39795)Assert.Equal(67,sent.Exposure);
            Assert.True(processor.TryCheck(gray!,[],state,0,out uint status,out var native));
            Assert.Equal(0u,status);
            var c2=C2ExposureMarkers.Adjust(gray!,[],processor,state,0,native,true);
            Assert.Equal(native.Quality,c2.Quality);
            Assert.InRange(c2.Exposure,1,67);
            Assert.InRange(c2.Gain,.1f,3.984375f);
            Assert.True(c2.Exposure*c2.Gain>=native.Exposure*native.Gain);
            Assert.Equal(native,C2ExposureMarkers.Adjust(gray!,[],processor,state,0,native,false));
            if(pickup && id<=39795)Assert.Equal(native,c2); // dark already at both ceilings
            if(c2!=native)changed++;
        }
        if(!pickup)Assert.True(changed>0);
    }

    [Fact]
    public void ExposureCycleReplaysDarkStillWindowToRecordedRecoveryLevel()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_SESSION13_VISION_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        uint[] ids=[40565,40586,40607,40614];
        var input=Read(bundle,22000,36000,ids);
        var pipe=new ExposurePipeline((_,_,_,_)=>{});pipe.SetExposureParameters(115,.5f,.8f,2);
        var proc=new ImageQualityProcessor{Pipeline=pipe,Settings=new ImageQualitySettings()};
        var state=new CameraSettings.QualityCameraState(25,3.984375f,1,67,.1f,3.984375f);
        var cycle=new C2ExposureCycle();var logs=new List<string>();
        // Counterfactual proposal replay only: uninterrupted no-detection sweep,
        // using captured pixels as observations, not simulating sensor response.
        // Source capture recovered at 40614 with commanded 67ms/3.984375 gain.
        for(int i=0;i<3;i++)
        {
            var f=input.Frames[ids[i]];Assert.True(f.TryDecodeGray(out var gray,out var error),error);
            Assert.True(proc.TryCheck(gray!,[],state,0,out var status,out var native));Assert.Equal(0u,status);
            var proposed=cycle.Adjust(f.Timestamp,gray!,[],proc,state,0,native,true,false,logs.Add);
            Assert.InRange(proposed.Exposure,1,67);Assert.InRange(proposed.Gain,.1f,3.984375f);
            state=state with{Exposure=proposed.Exposure,Gain=proposed.Gain};
        }
        Assert.Equal(67,state.Exposure);Assert.Equal(3.984375f,state.Gain);
        Assert.Equal(3,logs.Count);
    }

    [Fact]
    public void Session13CustomLightUsesCapturedMarkerAndCorrectSize()
    {
        var bundle=Environment.GetEnvironmentVariable("COZMO_SESSION13_VISION_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        uint[] ids=[60124,60130,60135,60140,60145];
        var input=Read(bundle,1341500,1344500,ids);
        (double z,double up) Replay(float size)
        {
            using var f=Create(input,new CozmoEngineOptions
            {
                ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
                C2=CozmoC2Settings.Baseline with{CustomObjects=true}
            });
            f.Robot.C2CustomObjectDefinitions=[new CustomObjectDefinition((ObjectType)17,"light","cube",
                [MarkerType.Sdk2Diamonds],37,37,37,size,size,true)];
            foreach(uint id in ids)
            {
                Deliver(f,input,id);
                Assert.Contains(f.M.Vision.LastResult!.Markers,m=>m.Code==MarkerType.Sdk2Diamonds);
            }
            var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.CustomDefinition is not null));
            return (obj.Pose.Translation.Z,obj.Pose.Quaternion.Rotate(new Vec3(0,0,1)).Z);
        }
        var wrong=Replay(26);var corrected=Replay(22);
        // Physical marker size is operator-measured approximately 22mm,
        // original capture used 26. Correcting scale should bring the centre
        // closer to half the 37mm cube height; do not fabricate exact truth.
        Assert.True(Math.Abs(corrected.z-18.5)<Math.Abs(wrong.z-18.5),$"26mm z={wrong.z}; 22mm z={corrected.z}");
        Assert.InRange(corrected.up,.95,1.001);
    }
    [Fact]
    public void ActualUnseenFaceAndScanAgreeWithStockDetectorThenPositiveStillFacesReturn()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_SESSION13_VISION_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        // OKAO DT video source 0x0086D75E..76; configured 2/2/5 search
        // cycle and 500 confidence (0x0086BC40..48, 0x0086B9F2).
        uint[] ids=[47295,53186,53215,53241,53261,53280,53298,53984,53991,53998,54005,54012,54019,54026,54047,54054];
        var input=Read(bundle,468000,936000,ids);
        using var detector=new OkaoFaceDetector();
        foreach(uint id in ids.Take(7))
        {
            Assert.True(input.Frames[id].TryDecodeGray(out var gray,out var error),error);
            Assert.Empty(detector.Detect(gray!,input.Frames[id].Timestamp));
        }
        // The shipped DT oracle first reports at 933940; do not require
        // wrapper/eye/recognition output for an isolated raw DT result.
        using var f=Create(input);f.M.Vision.ModeEnableMask=(1<<1)|(1<<2);
        var faces=new ConcurrentQueue<RobotObservedFaceReport>();f.Rig.Engine.RobotObservedFace+=faces.Enqueue;
        foreach(uint id in ids.Skip(7))Deliver(f,input,id);
        Assert.NotEmpty(faces);
        Assert.Contains(faces,x=>x.Timestamp>=933940);
        var raw=NativeReportTimes(bundle,929000,936000);
        Assert.True(raw.Face.Count>20);Assert.Equal(raw.Processed,raw.MarkerAndFaceModes);
    }

    [Fact]
    public async Task StillReadPairsDelayedExactVisionCommitAndDistinguishesEmptyAndUnavailable()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Motors();f.Motors();f.Image(700);
        var processed=f.M.Vision.LastResult!.CameraCapture!;
        Assert.Equal(700u,processed.Frame.ImageId);
        var latest=processed;
        f.M.Vision.Enabled=false;
        for(uint id=701;id<=708;id++)
        {
            f.Motors();
            f.Rig.CameraGrayFrame(id,f.Robot.StoredState!.Timestamp,Enumerable.Repeat((byte)130,320*240).ToArray());
        }
        var read=await bridge.GetCameraImageAsync(false,true,CancellationToken.None);
        Assert.Equal(latest.Frame.ImageId,read.Metadata.GetProperty("imageId").GetUInt32());
        Assert.Equal(708u,read.Metadata.GetProperty("latestReceivedImageId").GetUInt32());
        Assert.True(read.Metadata.GetProperty("visionProcessed").GetBoolean());
        Assert.True(read.Metadata.GetProperty("observationReportsAvailable").GetBoolean());
        Assert.False(read.Metadata.GetProperty("hasObservations").GetBoolean());
        Assert.Contains(read.Metadata.GetProperty("processedModes").EnumerateArray(),m=>m.GetUInt32()==1);
        Assert.Equal(JsonValueKind.Null,read.Metadata.GetProperty("visionReportReason").ValueKind);
        for(uint id=709;id<733;id++)
        {
            f.Motors();f.Rig.CameraGrayFrame(id,f.Robot.StoredState!.Timestamp,Enumerable.Repeat((byte)140,320*240).ToArray());
        }
        var raw=await bridge.GetCameraImageAsync(false,true,CancellationToken.None);
        Assert.Equal(732u,raw.Metadata.GetProperty("imageId").GetUInt32());
        Assert.False(raw.Metadata.GetProperty("visionProcessed").GetBoolean());
        Assert.False(raw.Metadata.GetProperty("observationReportsAvailable").GetBoolean());
        Assert.Contains("no matching",raw.Metadata.GetProperty("visionReportReason").GetString());
    }

    private sealed record Input(Dictionary<uint,List<ImageChunk>> Chunks,Dictionary<uint,CameraFrame> Frames,
        Dictionary<uint,double> At,SortedDictionary<uint,RobotState> States,List<(double At,ImageImuData Sample)> Imus,byte[] Calibration,uint Body);
    private static Input Read(string bundle,double from,double to,IEnumerable<uint> ids)
    {
        var chunks=ids.ToDictionary(id=>id,_=>new List<ImageChunk>());
        var frames=new Dictionary<uint,CameraFrame>();var at=new Dictionary<uint,double>();
        var states=new SortedDictionary<uint,RobotState>();var imus=new List<(double,ImageImuData)>();
        byte[]? calibration=null;uint? body=null;double now=0;
        var camera=new CozmoCamera();camera.FrameReceived+=frame=>{if(chunks.ContainsKey(frame.ImageId)){frames.Add(frame.ImageId,frame);at.Add(frame.ImageId,now);}};
        foreach(var (time,message) in RecordedRobotInput.ReadInbound(bundle,t=>t<=10000||t>=from&&t<=to,to,[0xCD,0xED,0xF0,0xF2,0xF4]))
        {
            now=time;
            switch(message)
            {
                case NVOpResult {Tag:CameraCalibration.NvEntryTag,Result:0} nv:calibration=nv.Data;break;
                case ManufacturingID info:body=info.BodyHwVersion;break;
                case RobotState state:states[state.Timestamp]=state;break;
                case ImageImuData imu:imus.Add((time,imu));break;
                case ImageChunk chunk when chunks.TryGetValue(chunk.ImageId,out var selected):
                    selected.Add(chunk);camera.Handle(chunk);break;
            }
        }
        Assert.Equal(chunks.Keys.Order(),frames.Keys.Order());Assert.NotNull(calibration);Assert.NotNull(body);
        return new(chunks,frames,at,states,imus,calibration!,body!.Value);
    }
    private static Fixture Create(Input input,CozmoEngineOptions? options=null)
    {
        var f=new Fixture(sourceNvEmpty:true,bodyHwVersion:input.Body,keepNeedsFull:true,
            sourceNvRaw:tag=>tag==CameraCalibration.NvEntryTag?input.Calibration:null,engineOptions:options);
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.M.Vision.ModeEnableMask=1<<(int)VisionMode.DetectingMarkers;
        f.M.Vision.Schedules=AllVisionModesSchedule.InitDefaultSchedules();
        return f;
    }
    private static CameraFrame Deliver(Fixture f,Input input,uint id)
    {
        var rig=f.Rig;var robot=f.Robot;var frame=input.Frames[id];var ts=frame.Timestamp;var time=input.At[id];
        robot.PoseHistory.Clear();
        var around=input.States.Values.Where(s=>s.Timestamp>=ts-120&&s.Timestamp<=ts+35).ToArray();Assert.NotEmpty(around);
        foreach(var state in around)
        {
            state.PoseOriginId=robot.CurrentOriginId;state.PoseFrameId=robot.PoseFrameId;
            using var pose=new Pose3d(Rotation3d.FromAngleAxis(state.Pose.Angle,new Vec3(0,0,1)),
                new Vec3(state.Pose.X,state.Pose.Y,state.Pose.Z),parent:robot.GetNativeOrigin(robot.CurrentOriginId));
            Assert.Equal(0u,robot.PoseHistory.AddRawOdomState(state.Timestamp,pose,state));
        }
        using var context=new HistRobotState();uint resolved=0;
        Assert.Equal(0u,robot.PoseHistory.GetRawStateAt(ts,ref resolved,context,true));robot.SetPose(context.Pose);
        foreach(var (_,sample) in input.Imus.Where(s=>s.At>time-300&&s.At<=time+100))rig.Data(sample);
        foreach(var chunk in input.Chunks[id])rig.Data(chunk);
        rig.Tick();f.M.Vision.WaitForProcessorIdle();
        using(rig.Engine.EnterSynchronousOwner())Assert.False(rig.Engine.VisionUpdateAllResultsFailed!());
        rig.Engine.DrainAppDelivery();
        Assert.Equal(ts,f.M.Vision.LastResult?.Timestamp);
        return frame;
    }
    private sealed record Reports(HashSet<uint> Charger,HashSet<uint> Face,int Processed,int MarkerAndFaceModes);
    private static Reports NativeReportTimes(string bundle,double from,double to)
    {
        var charger=new HashSet<uint>();var face=new HashSet<uint>();int processed=0,both=0;
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            if(!line.Contains("\"kind\":\"engine-to-game\"",StringComparison.Ordinal))continue;
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;double t=row.GetProperty("atMs").GetDouble();
            if(t>to)break;if(t<from)continue;
            var tag=row.GetProperty("tag").GetString();if(tag is not ("0x43" or "0x44" or "0x46"))continue;
            byte[] bytes=Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);
            if(tag=="0x43")
            {
                processed++;var modes=Enumerable.Range(0,bytes[4]).Select(i=>BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(5+4*i))).ToArray();
                if(modes.Contains(1u)&&modes.Contains(2u))both++;
            }
            else if(tag=="0x44"&&BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8))==(uint)ObjectType.Charger_Basic)
                charger.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            else if(tag=="0x46")face.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        }
        return new(charger,face,processed,both);
    }
}
