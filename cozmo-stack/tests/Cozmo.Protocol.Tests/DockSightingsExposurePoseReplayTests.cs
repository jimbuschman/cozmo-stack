using System.Buffers.Binary;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class DockSightingsExposurePoseReplayTests(ITestOutputHelper output)
{
    [Fact]
    public void DecemberEightRawFramesExplainMeterAndChargerPose()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC8_DOCK_SIGHTINGS_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var reports=new Dictionary<uint,(double At,uint[] Modes)>();
        var objects=new Dictionary<uint,byte[]>();
        var settings=new List<(double At,int Exposure,float Gain)>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(row.GetProperty("kind").GetString()!="engine-to-game")continue;
            var tag=row.GetProperty("tag").GetString();if(tag is not ("0x43" or "0x44" or "0x2F"))continue;
            var bytes=Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);double at=row.GetProperty("atMs").GetDouble();
            uint ts=BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if(tag=="0x43")reports[ts]=(at,Enumerable.Range(0,bytes[4]).Select(i=>BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(5+i*4))).ToArray());
            if(tag=="0x44"&&BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8))==13)objects[ts]=bytes;
            if(tag=="0x2F")settings.Add((at, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)),BitConverter.UInt32BitsToSingle(ts)));
        }
        uint[] poses=[75080,75550,75960,78120,129370,129640,130115,133495,134775,134845,134910];
        var qualityStamps=reports.Where(p=>p.Value.Modes.Contains(7u)&&p.Key>=72000&&p.Key<=136000).Select(p=>p.Key).ToHashSet();
        var images=new Dictionary<uint,List<ImageChunk>>();var states=new List<RobotState>();
        CameraCalibration? cal=null;DefaultCameraParams? limits=null;int complete=0, metered=0, dockFrames=0;
        var detector=new MarkerDetector();var pipeline=new ExposurePipeline((_,_,_,_)=>{});
        Assert.Equal(0u,pipeline.SetExposureParameters(115,.5f,.8f,2));
        var processor=new ImageQualityProcessor{Pipeline=pipeline,Settings=new ImageQualitySettings{TooDark=20}};
                // Native detector 0x008753B6 + ApplyCLAHE 0x006B44E0, and shipped cv::solvePnP
        // via emu_marker_detector / emu_solvepnp on the private decoded frames.
        var nativePoses=new Dictionary<uint,(double Z,double Tilt)>{
            [75080]=(-2.285,5.849),[75550]=(6.695,11.605),[75960]=(-5.070,4.029),[78120]=(.104,7.414),
            [129370]=(9.098,12.829),[129640]=(12.017,14.595),[130115]=(12.244,14.698),[133495]=(13.534,15.494),
            [134775]=(10.784,13.782),[134845]=(11.847,14.409),[134910]=(12.240,14.667)};
        var selected=new List<(CameraFrame Frame,GrayImage Gray)>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;double at=row.GetProperty("atMs").GetDouble();
            if(at>137500)break;if(row.GetProperty("outbound").GetBoolean())continue;
            string? tag=row.GetProperty("tag").GetString();if(tag is not ("0xCD" or "0xC8" or "0xF0" or "0xF2"))continue;
            var msg=RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!));
            if(msg is NVOpResult nv && nv.Tag==CameraCalibration.NvEntryTag&&nv.Result==0&&nv.Data.Length==CameraCalibration.WireSize)
                cal=CameraCalibration.Unpack(nv.Data) with {DistortionCoefficients=new double[8]}; // body hardware <=6 (0x0065AD5A)
            else if(msg is DefaultCameraParams dp)limits=dp;
            else if(msg is RobotState state)states.Add(state);
            else if(msg is ImageChunk chunk && at>70000)
            {
                if(!images.TryGetValue(chunk.ImageId,out var list))images[chunk.ImageId]=list=[];list.Add(chunk);
                if(chunk.ImageChunkCount==0)continue;images.Remove(chunk.ImageId);
                uint ts=chunk.FrameTimestamp;
                if(!poses.Contains(ts)&&!qualityStamps.Contains(ts)&&!(ts>=134775&&ts<=136100))continue;
                if(list.Count!=chunk.ImageChunkCount||!list.Select(c=>(int)c.ChunkId).SequenceEqual(Enumerable.Range(0,list.Count)))continue;
                var first=list[0];var (w,h)=CameraResolutions.Size(first.ImageResolution);int jw=first.ImageEncoding==9?w/2:w;
                byte[] payload=list.SelectMany(c=>c.Data).ToArray();var frame=new CameraFrame{ImageId=first.ImageId,Timestamp=ts,Width=w,Height=h,Encoding=first.ImageEncoding,JpegWidth=jw,RawPayload=payload,Jpeg=MiniJpeg.ToJpeg(payload,jw,h,first.ImageEncoding)};
                if(frame.TryDecodeGray(out var gray,out _))selected.Add((frame,gray!));
            }
        }
        Assert.NotNull(cal);Assert.NotNull(limits);
        output.WriteLine($"camera {cal}; limits e={limits.Field2}/{limits.Field3} maxGain={limits.Field0}");
        foreach(var (frame,gray) in selected)
        {
            uint ts=frame.Timestamp;var markers=detector.Detect(VisionSystem.SelectMarkerImage(gray),ts);
            var rects=markers.Select(NativeQualityRectangles.Marker).ToArray();
            var stats=reports.GetValueOrDefault(ts);bool quality=stats.Modes?.Contains(7u)==true;
            if(quality)
            {
                var setting=settings.LastOrDefault(x=>x.At<stats.At-1);var next=settings.LastOrDefault(x=>x.At<=stats.At);
                // Report the assumed preceding proposal and the actual same-result setting, not a claim about other raw face/pet rectangles.
                var cameraState=new CameraSettings.QualityCameraState(setting.Exposure,setting.Gain,Math.Max(1,(int)limits.Field2),limits.Field3,.1f,limits.Field0);
                Assert.True(processor.TryCheck(gray,rects,cameraState,0,out var status,out var proposal)); Assert.Equal(0u,status); Assert.Equal(next.Exposure,proposal.Exposure); Assert.Equal(next.Gain,proposal.Gain); metered++;
                uint weighted=pipeline.ComputePercentile(.5f);float wholeFactor=1;pipeline.ComputeExposureAdjustment(gray,ref wholeFactor);uint whole=pipeline.ComputePercentile(.5f);
                output.WriteLine($"t={ts} quality markers={rects.Length} wholeMedian={whole} markerMedian={weighted} proposal={proposal.Exposure}/{proposal.Gain} logged={next.Exposure}/{next.Gain} prior={setting.Exposure}/{setting.Gain}");
            }
                        if(ts>=134775&&ts<=136100)
            {
                dockFrames++;
                Assert.NotNull(stats.Modes);
                bool found=ts<=134910;
                Assert.Equal(found,markers.Any(m=>m.Code==MarkerType.Charger));
                Assert.Equal(found,objects.ContainsKey(ts));
                Assert.Equal(ts>=135315,VisionSystem.IsDarkForClahe(gray));
            }
            if(ts>=134775&&ts<=136100)output.WriteLine($"dock t={ts} processed={stats.Modes is not null} observed={objects.ContainsKey(ts)} rawMarker={string.Join(',',markers.Select(m=>m.Code))} CLAHE={VisionSystem.IsDarkForClahe(gray)} {detector.Quads.LastStats} reasons={string.Join(';',detector.LastQuads.Select(q=>q.Reason))}");
            if(poses.Contains(ts))
            {
                var state=states.MinBy(s=>Math.Abs((long)s.Timestamp-ts))!;
                using var rob=HeadGeometry.RobotPose(state.Pose);using var camera=HeadGeometry.CameraPoseInWorld(rob,state.HeadAngle);
                var marker=markers.FirstOrDefault(m=>m.Code==MarkerType.Charger);if(marker is null)continue;
                var res=PoseEstimation.Solve(new CameraModel(cal,camera),ChargerGeometry.Markers[0].CornersOnObject(),marker.Corners);Assert.NotNull(res);
                using var relative=res.ObjectInCamera;using var world=camera.Compose(relative);
                var q=world.Quaternion;double tilt=2*Math.Asin(Math.Min(1,Math.Sqrt(q.X*q.X+q.Y*q.Y)))*180/Math.PI;
                output.WriteLine($"pose t={ts} head={state.HeadAngle} z={world.Translation.Z:F2} tilt={tilt:F2} rms={res.RmsReprojectionPx:F3} raw={string.Join(';',marker.Corners)} reportedZ={(objects.TryGetValue(ts,out var body)?BitConverter.ToSingle(body,40):float.NaN):F2}");
                                var expected=nativePoses[ts];
                Assert.InRange(world.Translation.Z,expected.Z-.05,expected.Z+.05);
                Assert.InRange(tilt,expected.Tilt-.05,expected.Tilt+.05);
                // At 75080 the public report is zero; the raw solver and other samples are not.
                if(ts!=75080)Assert.InRange(Math.Abs(world.Translation.Z-BitConverter.ToSingle(objects[ts],40)),0,.05);
                complete++;
            }

        }
        Assert.Equal(nativePoses.Count,complete); Assert.Equal(62,metered); Assert.Equal(20,dockFrames);
        C2ChargerFlatTests.ReplayStoredStillPoses(selected.Where(x=>poses.Contains(x.Frame.Timestamp)).ToArray(),states,cal);
    }
}
