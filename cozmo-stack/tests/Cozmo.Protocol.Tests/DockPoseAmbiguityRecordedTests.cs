using System.Buffers.Binary;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class DockPoseAmbiguityRecordedTests(ITestOutputHelper output)
{
    [Fact]
    public void EveningDockReplaysEmptyVerifyWindowAndAlternatingPlanarFit()
    {
        var bundle=Environment.GetEnvironmentVariable("COZMO_DEC8_DOCK_AMBIGUITY_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var reports=new Dictionary<uint,double>();
        var sightings=new HashSet<uint>();
        double enter=0,complete=0,failed=0;
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var r=doc.RootElement;
            double at=r.GetProperty("atMs").GetDouble();if(at<139000)continue;if(at>142000)break;
            if(r.GetProperty("kind").GetString()=="engine-log")
            {
                string text=r.GetProperty("text").GetString()??"";
                if(text.Contains("Preconditions for WaitForImages [3000020]"))enter=at;
                if(text.Contains("WaitForImages [3000020] succeeded"))complete=at;
                if(text.Contains("VisuallyVerifyObject [3000017] failed"))failed=at;
            }
            if(r.GetProperty("kind").GetString()!="engine-to-game")continue;
            string? tag=r.GetProperty("tag").GetString();if(tag is not ("0x43" or "0x44"))continue;
            byte[] b=Convert.FromHexString(r.GetProperty("bodyHex").GetString()!);
            uint t=BinaryPrimitives.ReadUInt32LittleEndian(b);
            if(tag=="0x43"&&Enumerable.Range(0,b[4]).Any(i=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(5+4*i))==1))reports[t]=at;
            if(tag=="0x44"&&BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(8))==13)sightings.Add(t);
        }
        Assert.True(enter>0&&complete>enter&&failed>=complete);
        // Public delivery can lag local subscription and action updates. Include both
        // boundary exposures: neither can satisfy VerifyObject.
        uint[] miss=[139275,139345,139410,139480,139545,139615,139680,139750,139815,139885,139950];
        uint[] fit=[140025,140090,140160,140225,140295,140360,140430,140495,140565,140630];
        Assert.Equal(10,reports.Count(x=>x.Value>enter&&x.Value<complete));
        Assert.All(miss,t=>{Assert.Contains(t,reports.Keys);Assert.DoesNotContain(t,sightings);});
        Assert.All(fit,t=>Assert.Contains(t,sightings));
        // Shipped detector + iterative solvePnP executed independently under Unicorn.
        // Z and projected yaw from native output transformed through the nearest captured
        // F0 head and robot pose (same exposure association for this comparison).
        var native=new Dictionary<uint,(double Z,double ProjectedYaw)>
        {
            [140025]=(-9.20978,3.034883),[140090]=(13.78434,3.019412),
            [140160]=(-9.04598,3.026939),[140225]=(-10.49098,3.068578),
            [140295]=(-10.01584,3.040737),[140360]=(12.78973,3.024270),
            [140430]=(8.70205,3.035148),[140495]=(-7.90312,3.024187),
            [140565]=(13.16646,3.025843),[140630]=(-8.40770,2.997653)
        };
        // Separate double-precision trust-region least-squares oracle from native corners.
        // The unconstrained raw branches above are NOT ground-consistent; stable does
        // not imply physically correct yaw. The upright fit frees height; these values are independently measured.
        var groundOracle=new Dictionary<uint,(double X,double Y,double Yaw,double Rms,double MarkerZ)>
        {
            [140025]=(32.504262,-5.127662,2.933414,0.319819,11.142547),
            [140090]=(33.708277,-3.255889,2.956410,0.458696,11.241813),
            [140160]=(32.533410,-5.129952,2.933409,0.312322,11.145318),
            [140225]=(33.137059,-4.212133,2.944932,0.395790,11.196214),
            [140295]=(32.522326,-4.696222,2.938503,0.316658,11.132718),
            [140360]=(33.784052,-3.669083,2.951496,0.444803,11.259527),
            [140430]=(33.213089,-4.081653,2.946375,0.374940,11.199801),
            [140495]=(32.462110,-5.215322,2.932548,0.306086,11.135748),
            [140565]=(33.919524,-3.786717,2.950076,0.462952,11.267340),
            [140630]=(31.989786,-5.861471,2.925004,0.246895,11.101520),
        };
        // OpenCV IPPE cross-check, sorted by height to avoid arbitrary branch labels.
        var pairOracle=new Dictionary<uint,(double LowZ,double LowYaw,double LowRms,double HighZ,double HighYaw,double HighRms)>
        {
            [140025]=(-10.36722,3.068754,.098436,10.45650,3.113679,.194490),
            [140090]=(-15.35390,-3.139226,.210292,16.15396,3.035776,.148557),
            [140160]=(-10.68715,3.064840,.117774,10.79764,3.117920,.204083),
            [140225]=(-13.28229,3.119009,.186162,13.74457,3.062356,.197389),
            [140295]=(-11.32112,3.069886,.096960,11.47762,3.112558,.194749),
            [140360]=(-14.96782,3.133675,.203339,15.74331,3.046598,.170252),
            [140430]=(-12.69560,3.110999,.170014,13.11591,3.070404,.162689),
            [140495]=(-10.21068,3.058960,.109229,10.26295,3.123951,.181394),
            [140565]=(-15.16334,3.135656,.195934,15.97789,3.044260,.161102),
            [140630]=(-9.06894,3.014706,.058425,8.98201,-3.113807,.208333)
        };
        var wanted=miss.Concat(fit).ToHashSet();
        var chunks=new Dictionary<uint,List<ImageChunk>>();var states=new List<RobotState>();
        var frames=new List<(CameraFrame Frame,GrayImage Gray)>();CameraCalibration? cal=null;
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var r=doc.RootElement;
            double at=r.GetProperty("atMs").GetDouble();if(at>142000)break;
            if(r.GetProperty("outbound").GetBoolean())continue;
            string? tag=r.GetProperty("tag").GetString();if(tag is not ("0xCD" or "0xF0" or "0xF2"))continue;
            if(tag!="0xCD"&&at<138000)continue;
            var m=RobotMessage.Parse(Convert.FromHexString(r.GetProperty("payloadHex").GetString()!));
            if(m is NVOpResult nv&&nv.Tag==CameraCalibration.NvEntryTag&&nv.Result==0&&nv.Data.Length==CameraCalibration.WireSize)
                cal=CameraCalibration.Unpack(nv.Data) with {DistortionCoefficients=new double[8]};
            if(m is RobotState s)states.Add(s);
            if(m is not ImageChunk c)continue;
            if(!chunks.TryGetValue(c.ImageId,out var list))chunks[c.ImageId]=list=[];
            list.Add(c);if(c.ImageChunkCount==0)continue;chunks.Remove(c.ImageId);
            if(!wanted.Contains(c.FrameTimestamp))continue;
            Assert.Equal(c.ImageChunkCount,list.Count);
            Assert.Equal(Enumerable.Range(0,list.Count),list.Select(x=>(int)x.ChunkId));
            var first=list[0];var (w,h)=CameraResolutions.Size(first.ImageResolution);int jw=first.ImageEncoding==9?w/2:w;
            var bytes=list.SelectMany(x=>x.Data).ToArray();var frame=new CameraFrame{ImageId=first.ImageId,Timestamp=c.FrameTimestamp,Width=w,Height=h,Encoding=first.ImageEncoding,JpegWidth=jw,RawPayload=bytes,Jpeg=MiniJpeg.ToJpeg(bytes,jw,h,first.ImageEncoding)};
            Assert.True(frame.TryDecodeGray(out var gray,out _));frames.Add((frame,gray!));
        }
        Assert.NotNull(cal);Assert.Equal(wanted.Count,frames.Count);
        output.WriteLine($"cal={cal}");
        var detector=new MarkerDetector();var fittedYaw=new List<double>();
        foreach(var (frame,gray) in frames)
        {
            uint t=frame.Timestamp;
            var markers=detector.Detect(VisionSystem.SelectMarkerImage(gray),t);
            var charger=markers.FirstOrDefault(x=>x.Code==MarkerType.Charger);
            output.WriteLine($"t={t} marker={charger is not null} CLAHE={VisionSystem.IsDarkForClahe(gray)} quads={detector.LastQuadList.Count} {string.Join(';',detector.LastQuads.Select(x=>x.Reason))}");
            if(miss.Contains(t))
            {
                // Native detector 0x008753B6 agrees: ten no retained quad,
                // one validity 6 (homography failure); no charger observations.
                Assert.Null(charger);Assert.True(VisionSystem.IsDarkForClahe(gray));
                Assert.Equal(t==139815?1:0,detector.LastQuadList.Count);
                if(t==139815)Assert.Contains(detector.LastQuads,x=>x.Reason.Contains("validity 6"));
                continue;
            }
            Assert.False(VisionSystem.IsDarkForClahe(gray));
            Assert.NotNull(charger);
            var state=states.MinBy(s=>Math.Abs((long)s.Timestamp-t))!;
            using var robot=HeadGeometry.RobotPose(state.Pose);using var camera=HeadGeometry.CameraPoseInWorld(robot,state.HeadAngle);
            var solved=PoseEstimation.Solve(new CameraModel(cal,camera),ChargerGeometry.Markers[0].CornersOnObject(),charger.Corners);
            Assert.NotNull(solved);using var relative=solved.ObjectInCamera;using var raw=camera.Compose(relative);
            var expected=native[t];
            Assert.InRange(raw.Translation.Z,expected.Z-.05,expected.Z+.05);
            using var flat=BlockWorld.C2FlatChargerPose(raw,state.Pose.Z);
            Assert.NotNull(flat);
            Assert.InRange(Math.Abs(Math.IEEERemainder(flat.AngleAroundZ-expected.ProjectedYaw,Math.Tau)),0,.001);
            Assert.Equal(state.Pose.Z,flat.Translation.Z,5);
            var constrained=C2ChargerGroundFit.Solve(new CameraModel(cal,camera),raw,state.Pose.Z,ChargerGeometry.Markers[0].CornersOnObject(),charger.Corners);
            Assert.NotNull(constrained);using var ground=constrained.Pose;
            Assert.Equal(state.Pose.Z,ground.Translation.Z,5);
            Assert.Equal(0,ground.Quaternion.X);Assert.Equal(0,ground.Quaternion.Y);
            Assert.Equal(Math.Min(constrained.FitRmsA,constrained.FitRmsB),constrained.Rms);
            var pairs=new[]{(Z:constrained.RawA.Z,Yaw:constrained.YawA,Rms:constrained.RmsA),
                            (Z:constrained.RawB.Z,Yaw:constrained.YawB,Rms:constrained.RmsB)}.OrderBy(p=>p.Z).ToArray();
            var pair=pairOracle[t];
            Assert.InRange(Math.Abs(pairs[0].Z-pair.LowZ),0,.05);
            Assert.InRange(Math.Abs(pairs[1].Z-pair.HighZ),0,.05);
            Assert.InRange(Math.Abs(Math.IEEERemainder(pairs[0].Yaw-pair.LowYaw,Math.Tau)),0,.001);
            Assert.InRange(Math.Abs(Math.IEEERemainder(pairs[1].Yaw-pair.HighYaw,Math.Tau)),0,.001);
            Assert.InRange(Math.Abs(pairs[0].Rms-pair.LowRms),0,.005);
            Assert.InRange(Math.Abs(pairs[1].Rms-pair.HighRms),0,.005);
            var want=groundOracle[t];
            Assert.InRange(Math.Abs(ground.Translation.X-want.X),0,.05);
            Assert.InRange(Math.Abs(ground.Translation.Y-want.Y),0,.05);
            Assert.InRange(Math.Abs(Math.IEEERemainder(ground.AngleAroundZ-want.Yaw,Math.Tau)),0,.001);
            Assert.InRange(Math.Abs(constrained.Rms-want.Rms),0,.005);
            Assert.InRange(Math.Abs(constrained.FittedMarkerCentreZ-want.MarkerZ),0,.05);
            fittedYaw.Add(ground.AngleAroundZ);
            output.WriteLine($"constrained t={t} rawA={constrained.RawA} yawA={constrained.YawA:F6} rmsA={constrained.RmsA:F6} rawB={constrained.RawB} yawB={constrained.YawB:F6} rmsB={constrained.RmsB:F6} final={ground.Translation} yaw={ground.AngleAroundZ:F6} markerZ={constrained.FittedMarkerCentreZ:F6} robotYaw={state.Pose.Angle:F6} rms={constrained.Rms:F6} seeds={constrained.FitRmsA:F6}/{constrained.FitRmsB:F6}");
            output.WriteLine($"fit t={t} robot={state.Pose} head={state.HeadAngle} z={raw.Translation.Z:F4} yaw={raw.AngleAroundZ:F5} rms={solved.RmsReprojectionPx:F4}");
        }
        Assert.InRange((fittedYaw.Max()-fittedYaw.Min())*180/Math.PI,0,2);
        output.WriteLine($"constrained yaw spread={(fittedYaw.Max()-fittedYaw.Min())*180/Math.PI:F6} deg");
    }
}
