using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class DockPoseAmbiguityLateRecordedTests(ITestOutputHelper output)
{
    [Fact]
    public void LateSessionRawChargerSightingsAndVerifyWindow()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC8_LATE_DOCK_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var logged=new HashSet<uint>();
        var processed=new HashSet<uint>();var reported=new HashSet<uint>();
        uint[] verify=[111980,112045,112115,112180,112250,112315,112385,112450,112520,112590];
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            string? kind=row.GetProperty("kind").GetString();
            if(kind=="stack-log"&&row.TryGetProperty("line",out var raw))
            {
                var match=Regex.Match(raw.GetString()??"",@"C2:charger-flat: t=(\d+)");
                if(match.Success)logged.Add(uint.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture));
            }
            if(kind!="engine-to-game")continue;
            string? tag=row.GetProperty("tag").GetString();if(tag is not ("0x43" or "0x44"))continue;
            var bytes=Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);uint ts=BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if(tag=="0x43"&&Enumerable.Range(0,bytes[4]).Any(i=>BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(5+4*i))==1))processed.Add(ts);
            else if(tag=="0x44"&&BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8))==13)reported.Add(ts);
        }
        Assert.True(logged.Count>=270);
        Assert.All(verify,t=>{Assert.Contains(t,processed);Assert.DoesNotContain(t,reported);});
        var wanted=logged.Concat(verify).ToHashSet();
        var chunks=new Dictionary<uint,List<ImageChunk>>();var states=new List<RobotState>();
        CameraCalibration? calibration=null;var detector=new MarkerDetector();int positives=0,verifiedMisses=0;
        string? dump=Environment.GetEnvironmentVariable("COZMO_LATE_DOCK_CORNERS_OUT");
        using var writer=dump is null?null:new StreamWriter(dump);
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(row.GetProperty("outbound").GetBoolean())continue;
            string? tag=row.GetProperty("tag").GetString();if(tag is not ("0xF0" or "0xF2" or "0xCD"))continue;
            var msg=RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!));
            if(msg is NVOpResult nv&&nv.Tag==CameraCalibration.NvEntryTag&&nv.Result==0&&nv.Data.Length==CameraCalibration.WireSize)
                calibration=CameraCalibration.Unpack(nv.Data) with {DistortionCoefficients=new double[8]};
            if(msg is RobotState state){states.Add(state);continue;}
            if(msg is not ImageChunk c)continue;
            if(!chunks.TryGetValue(c.ImageId,out var list))chunks[c.ImageId]=list=[];
            list.Add(c);if(c.ImageChunkCount==0)continue;chunks.Remove(c.ImageId);
            uint ts=c.FrameTimestamp;if(!wanted.Contains(ts))continue;
            if(list.Count!=c.ImageChunkCount||!list.Select(x=>(int)x.ChunkId).SequenceEqual(Enumerable.Range(0,list.Count)))continue;
            var first=list[0];var (w,h)=CameraResolutions.Size(first.ImageResolution);int jw=first.ImageEncoding==9?w/2:w;
            var bytes=list.SelectMany(x=>x.Data).ToArray();
            var frame=new CameraFrame{ImageId=first.ImageId,Timestamp=ts,Width=w,Height=h,Encoding=first.ImageEncoding,JpegWidth=jw,RawPayload=bytes,Jpeg=MiniJpeg.ToJpeg(bytes,jw,h,first.ImageEncoding)};
            if(!frame.TryDecodeGray(out var gray,out _))continue;
            var markers=detector.Detect(VisionSystem.SelectMarkerImage(gray!),ts);
            var marker=markers.FirstOrDefault(x=>x.Code==MarkerType.Charger);
            if(verify.Contains(ts))
            {
                output.WriteLine($"verify t={ts} raw={marker is not null} dark={VisionSystem.IsDarkForClahe(gray!)} quads={detector.LastQuadList.Count} {string.Join(';',detector.LastQuads.Select(x=>x.Reason))}");
                if(marker is null)verifiedMisses++;
            }
            if(marker is null)continue;positives++;
            var s=states.MinBy(x=>Math.Abs((long)x.Timestamp-ts))!;
            if(writer is not null)
            {
                writer.WriteLine(string.Join(",",new double[]{ts,s.Timestamp,s.PoseOriginId,s.PoseFrameId,s.Pose.X,s.Pose.Y,s.Pose.Z,s.Pose.Angle,s.Pose.Pitch,s.HeadAngle,s.LiftAngle,s.LwheelSpeedMmps,s.RwheelSpeedMmps,s.Status}
                    .Concat(marker.Corners.SelectMany(p=>new[]{p.X,p.Y})).Select(x=>x.ToString("R",CultureInfo.InvariantCulture))));
            }
        }
        Assert.NotNull(calibration);
        output.WriteLine($"logged={logged.Count} recovered={positives} verifier raw misses={verifiedMisses}/{verify.Length}");
        Assert.Equal(logged.Count,positives);
        Assert.Equal(verify.Length,verifiedMisses);
    }
}

