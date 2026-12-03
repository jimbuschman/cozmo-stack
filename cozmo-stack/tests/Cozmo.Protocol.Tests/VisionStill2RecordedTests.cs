using System.Collections.Concurrent;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Robot.Vision.Jpeg;
using Xunit;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class VisionStill2RecordedTests
{
    [Fact]
    public void ActualColorMarkerInputAndExposureUpdatesInStationaryWindowMatchEngine()
    {
        if(Environment.GetEnvironmentVariable("COZMO_SESSION12_VISION_BUNDLE") is not {Length:>0} bundle)return;
        // Native ARM Detect 0x008753B6 on the RGB-derived 320x240 image:
        // misses at 37545, 98890, 101930; charger at 50180. Exposure 43/45 ms
        // vs 25 ms with identical max 3.984375 gain. This is not an IMU gate.
        var expected=new Dictionary<uint,bool>{{6878,false},{7065,true},{7785,false},{7830,false}};
        var camera=new CozmoCamera();var detector=new MarkerDetector();var seen=new HashSet<uint>();
        camera.FrameReceived+=frame=>
        {
            if(!expected.TryGetValue(frame.ImageId,out bool charger))return;
            Assert.Equal(9,frame.Encoding);Assert.True(frame.IsColor);
            Assert.Equal((160,240),(frame.JpegWidth,frame.Height));
            Assert.True(frame.TryDecodeRgb(out var rgb,out var error),error);
            var gray=ImageCache.FillGray(rgb!,frame.Width,frame.Height); // 0x0087465C / 0x008729CA
            Assert.Equal((320,240),(gray.Width,gray.Height));
            Assert.Equal(charger,detector.Detect(VisionSystem.SelectMarkerImage(gray),frame.Timestamp).Any(m=>m.Code==MarkerType.Charger));
            seen.Add(frame.ImageId);
        };
        foreach(var (_,message) in RecordedRobotInput.ReadInbound(bundle,t=>t<103000,103000,[0xF2]))
            if(message is ImageChunk chunk)camera.Handle(chunk);
        Assert.Equal(expected.Keys.Order(),seen.Order());
        var settings=RecordedRobotInput.ReadOutbound(bundle,t=>t is >=32000 and <=52500,52500,[0x57])
            .Select(p=>(p.At,Params:Assert.IsType<SetCameraParams>(p.Message))).ToArray();
        var still=settings.Where(p=>p.At<42000).ToArray();
        Assert.InRange(still.Length,8,12);
        Assert.All(still,p=>{Assert.InRange(p.Params.ExposureMs,(ushort)42,(ushort)43);Assert.Equal(3.984375f,p.Params.Gain);Assert.False(p.Params.AutoExposureEnabled);});
        Assert.Contains(settings,p=>p.At>49000 && p.Params.ExposureMs==25);
    }

    [Fact]
    public void GenuineGrayDockingWindowPublishesNativeChargerReports()
    {
        if(Environment.GetEnvironmentVariable("COZMO_SESSION10_GRAY_BUNDLE") is not {Length:>0} bundle)return;
        // Session10 actual 320x240 grayscale F2 frames. As in the session12
        // replay, use captured F0/F4 and calibration; never invent a marker.
        uint[] ids=Enumerable.Range(7608,26).Select(i=>(uint)i).ToArray();
        var chunks=ids.ToDictionary(id=>id,_=>new List<ImageChunk>());
        var delivered=new Dictionary<uint,(uint Timestamp,double At)>();
        var states=new SortedDictionary<uint,RobotState>();
        var imus=new List<(double At,ImageImuData Sample)>();
        byte[]? calibration=null;uint? body=null;
        var camera=new CozmoCamera();double now=0;
        camera.FrameReceived+=frame=>
        {
            if(chunks.ContainsKey(frame.ImageId))
            {
                Assert.False(frame.IsColor);delivered.Add(frame.ImageId,(frame.Timestamp,now));
            }
        };
        foreach(var (at,message) in RecordedRobotInput.ReadInbound(bundle,t=>t<=10000 || t is >=354000 and <=359000,359000,[0xCD,0xED,0xF0,0xF2,0xF4]))
        {
            now=at;
            switch(message)
            {
                case NVOpResult {Tag:CameraCalibration.NvEntryTag,Result:0} nv:calibration=nv.Data;break;
                case ManufacturingID info:body=info.BodyHwVersion;break;
                case RobotState state:states[state.Timestamp]=state;break;
                case ImageImuData imu:imus.Add((at,imu));break;
                case ImageChunk chunk:
                    if(chunks.TryGetValue(chunk.ImageId,out var selected))selected.Add(chunk);
                    camera.Handle(chunk);break;
            }
        }
        Assert.Equal(ids.Length,delivered.Count);Assert.NotNull(calibration);Assert.NotNull(body);
        using var f=new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true,bodyHwVersion:body!.Value,
            sourceNvRaw:tag=>tag==CameraCalibration.NvEntryTag?calibration:null);
        var rig=f.Rig;var robot=f.Robot;var vision=f.M.Vision;
        rig.Robot.SetEnableFreeplayActivity(false);
        vision.ModeEnableMask=1<<(int)VisionMode.DetectingMarkers;vision.Schedules=AllVisionModesSchedule.InitDefaultSchedules();
        var reports=new ConcurrentQueue<NativeObservedObject>();
        using var subscription=rig.Engine.AnimationMessages.SubscribeMessage(0x44,true,message=>reports.Enqueue(Assert.IsType<NativeObservedObject>(message)));
        int decoded=0;
        foreach(uint id in ids)
        {
            var (ts,at)=delivered[id];
            robot.PoseHistory.Clear();
            var around=states.Values.Where(s=>s.Timestamp>=ts-120 && s.Timestamp<=ts+35).ToArray();Assert.NotEmpty(around);
            foreach(var state in around)
            {
                state.PoseOriginId=robot.CurrentOriginId;
                using var pose=new Pose3d(Rotation3d.FromAngleAxis(state.Pose.Angle,new Vec3(0,0,1)),
                    new Vec3(state.Pose.X,state.Pose.Y,state.Pose.Z),parent:robot.GetNativeOrigin(robot.CurrentOriginId));
                Assert.Equal(0u,robot.PoseHistory.AddRawOdomState(state.Timestamp,pose,state));
            }
            using var context=new HistRobotState();uint resolved=0;
            Assert.Equal(0u,robot.PoseHistory.GetRawStateAt(ts,ref resolved,context,true));robot.SetPose(context.Pose);
            // Captured samples through explicitly controlled +100ms result
            // delivery (not a claimed original host scheduling timestamp).
            foreach(var (_,sample) in imus.Where(s=>s.At>at-300 && s.At<=at+100))rig.Data(sample);
            foreach(var chunk in chunks[id])rig.Data(chunk);
            rig.Tick();vision.WaitForProcessorIdle();
            using(rig.Engine.EnterSynchronousOwner())Assert.False(rig.Engine.VisionUpdateAllResultsFailed!());
            Assert.Equal(ts,vision.LastResult?.Timestamp);
            bool found=vision.LastResult!.Markers.Any(m=>m.Code==MarkerType.Charger);
            if(found)decoded++;
            // Only these exact checkpoints were independently checked on the
            // native ARM detector. Adjacent images are observations, not forced passes.
            if(id is 7608 or 7632)Assert.True(found,$"expected source-positive {id}/{ts}");

        }
        Assert.True(reports.Any(o=>o.Type==(uint)ObjectType.Charger_Basic && delivered.Values.Any(t=>t.Timestamp==o.Timestamp)),
            $"No native charger reports from {decoded}/{ids.Length} decoded frames: {string.Join(" | ",rig.Log.TakeLast(30))}");
    }

    [Fact]
    public void RecordedFullWidthGrayChargerQuadsSurviveWhereHorizontalHalfSamplingLosesThem()
    {
        if(Environment.GetEnvironmentVariable("COZMO_SESSION10_GRAY_BUNDLE") is not {Length:>0} bundle)return;
        // Same desk charger, comparable size/orientation, but not an exact lighting
        // and pose match to session 12. Shipped ARM detector: full-width 7/7,
        // bilinear half-width sampling/upsampling counterfactual 3/7. No claim the
        // camera firmware itself uses our counterfactual downsampling filter.
        var expected=new Dictionary<uint,bool>{{7472,false},{7608,false},{7632,false},{7656,true},{7696,true},{7712,false},{7768,true}};
        var camera=new CozmoCamera();var detector=new MarkerDetector();var seen=new HashSet<uint>();
        camera.FrameReceived+=frame=>
        {
            if(!expected.TryGetValue(frame.ImageId,out bool halfDetects))return;
            Assert.Equal(8,frame.Encoding);Assert.False(frame.IsColor);
            Assert.Equal((320,240),(frame.JpegWidth,frame.Height));
            Assert.True(frame.TryDecodeGray(out var gray,out var error),error);
            Assert.Contains(detector.Detect(VisionSystem.SelectMarkerImage(gray!),frame.Timestamp),m=>m.Code==MarkerType.Charger);
            var mat=new CvMat(240,320,1,gray!.Pixels);
            var half=OpenCvResize.ResizeLinear(OpenCvResize.ResizeLinear(mat,160,240),320,240);
            var degraded=new GrayImage(320,240,half.Data);
            Assert.Equal(halfDetects,detector.Detect(VisionSystem.SelectMarkerImage(degraded),frame.Timestamp).Any(m=>m.Code==MarkerType.Charger));
            seen.Add(frame.ImageId);
        };
        foreach(var (_,message) in RecordedRobotInput.ReadInbound(bundle,t=>t is >=346000 and <=367000,367000,[0xF2]))
            if(message is ImageChunk chunk)camera.Handle(chunk);
        Assert.Equal(expected.Keys.Order(),seen.Order());
    }
}
