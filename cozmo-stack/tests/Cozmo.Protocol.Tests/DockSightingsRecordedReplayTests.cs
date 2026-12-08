using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

/// <summary>Private recorded approaches: correlate capture, 0x43, 0x44 and 0x48 and replay the actual
/// pixels through 0x006B44E0/0x008753B6. The native oracle results in the two decisive windows
/// were obtained independently with emu_marker_detector.py, not from the C# detector.</summary>
[Collection("SteppedBehavior missing-report statics")]
public sealed class DockSightingsRecordedReplayTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("COZMO_DEC4_DOCK_SIGHTINGS_BUNDLE","737810:742580,752630:754546,941982:947318,1514673:1519677")]
    [InlineData("COZMO_DEC6_DESK_EDGE_BUNDLE","30177:36588,80793:83937,116261:120332,521332:525863,550945:553285,774312:777417,853982:856098")]
    [InlineData("COZMO_DEC7_HEADING_BUNDLE","43078:48577")]
    [InlineData("COZMO_DEC7_DOCK_SIGHTINGS_BUNDLE","50963:54659,67007:73331,165067:170686,179911:182638,192835:197677,429700:432601,453308:457612,1091015:1096798,1104998:1108763")]
    [InlineData("COZMO_DEC7_BASELINE_DOCK_BUNDLE","22365:23310")]
    public void RecordedApproachesTraceEachImageAndNativeDetectorOutcome(string env,string intervals)
    {
        string? bundle=Environment.GetEnvironmentVariable(env);
        if(string.IsNullOrEmpty(bundle))return;
        var windows=intervals.Split(',').Select(s=>s.Split(':').Select(int.Parse).ToArray()).ToArray();
        int Window(double at)=>Array.FindIndex(windows,w=>at>=w[0]&&at<=w[1]);
        var reports=new Dictionary<uint,uint[]>();
        var observed=new Dictionary<uint,List<(uint Type,uint Id)>>();
        var loggedRejections=new Dictionary<uint,List<string>>();
        double oldSuccess=0,newInit=0,appCharger=0,failed=0;
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(env=="COZMO_DEC7_BASELINE_DOCK_BUNDLE"&&row.TryGetProperty("text",out var logText)&&logText.GetString() is string logLine)
            {
                double t=row.GetProperty("atMs").GetDouble();
                if(logLine.Contains("VisuallyVerifyObject [3000017] succeeded"))oldSuccess=t;
                if(logLine.Contains("Preconditions for VisuallyVerifyObject [3000031]"))newInit=t;
                if(logLine.Contains("VisuallyVerifyObject [3000031] failed"))failed=t;
            }
            if(row.GetProperty("kind").GetString()!="engine-to-game")
            {
                if(row.TryGetProperty("name",out var name)&&row.TryGetProperty("text",out var text)
                    && name.GetString() is string key && text.GetString() is string detail
                    && (key.Contains("SetNextImage")||key.Contains("RotatingTooFast")||key.Contains("HistoricalPoseNotFound")||key.Contains("HandleImageChunk")))
                {
                    // Only an explicit source timestamp can attribute a rejection to a frame. Minute-level
                    // rotation totals and messages without a timestamp cannot establish an individual cause.
                    var match=Regex.Match(detail,@"(?:\bt\s*=\s*|\btimestamp\s+|\btime\s+|\bTime:\s*)(\d+)\b");
                    if(match.Success&&uint.TryParse(match.Groups[1].Value,out uint rejectedAt))
                    {
                        if(!loggedRejections.TryGetValue(rejectedAt,out var list))loggedRejections[rejectedAt]=list=[];
                        list.Add(key+": "+detail);
                    }
                }
                continue;
            }
            string? tag=row.GetProperty("tag").GetString();
            if(tag is not ("0x43" or "0x44"))continue;
            byte[] body=Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);
            uint ts=BinaryPrimitives.ReadUInt32LittleEndian(body);
            if(tag=="0x43")reports[ts]=Enumerable.Range(0,body[4]).Select(i=>BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(5+4*i))).ToArray();
            else
            {
                if(!observed.TryGetValue(ts,out var list))observed[ts]=list=[];
                list.Add((BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8)),BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(12))));
                if(env=="COZMO_DEC7_BASELINE_DOCK_BUNDLE"&&ts==21290&&list[^1]==(13u,0u))appCharger=row.GetProperty("atMs").GetDouble();
            }
        }
        var detector=new MarkerDetector();
        var byId=new Dictionary<uint,(double Last,List<ImageChunk> Chunks)>();
        var signalStamps=new HashSet<uint>();
        var states=new List<RobotState>();
        var imageImu=new Dictionary<uint,List<ImageImuData>>();
        var decoded=new List<(int Window,uint Timestamp,bool Charger,bool Processed,bool Markers,int Quads,string Reject)>();
        var diagnostics=new List<(uint Timestamp,uint Id,string Text)>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            double at=row.GetProperty("atMs").GetDouble();
            if(at>windows[^1][1]+1000)break;
            if(!windows.Any(w=>at>=w[0]-1000&&at<=w[1]+1000))continue;
            bool outbound=row.GetProperty("outbound").GetBoolean();string? tag=row.GetProperty("tag").GetString();
            if(outbound&&tag=="0x48")
            {signalStamps.Add(BinaryPrimitives.ReadUInt32LittleEndian(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!).AsSpan(1)));continue;}
            if(!outbound&&tag=="0xF0")
            {states.Add((RobotState)RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!)));continue;}
            if(!outbound&&tag=="0xF4")
            {
                var imu=(ImageImuData)RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!));
                if(!imageImu.TryGetValue(imu.ImageId,out var samples))imageImu[imu.ImageId]=samples=[];
                samples.Add(imu);continue;
            }
            if(outbound||tag!="0xF2")continue;
            var chunk=(ImageChunk)RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!));
            if(!byId.TryGetValue(chunk.ImageId,out var entry))entry=(at,[]);
            entry.Chunks.Add(chunk);entry.Last=at;byId[chunk.ImageId]=entry;
            if(chunk.ImageChunkCount==0)continue;
            byId.Remove(chunk.ImageId);
            int window=Window(at);if(window<0)continue;
            var chunks=entry.Chunks;
            if(chunks.Count!=chunk.ImageChunkCount||!chunks.Select(c=>(int)c.ChunkId).SequenceEqual(Enumerable.Range(0,chunks.Count)))
            {output.WriteLine($"dock={window+1} id={chunk.ImageId} t={chunk.FrameTimestamp} incomplete chunks {chunks.Count}/{chunk.ImageChunkCount}");continue;}
            var payload=chunks.SelectMany(c=>c.Data).ToArray();
            var first=chunks[0];var (width,height)=CameraResolutions.Size(first.ImageResolution);
            int jpegWidth=first.ImageEncoding==9?width/2:width;
            var frame=new CameraFrame{ImageId=first.ImageId,Timestamp=chunk.FrameTimestamp,Width=width,Height=height,
                Encoding=first.ImageEncoding,JpegWidth=jpegWidth,RawPayload=payload,Jpeg=MiniJpeg.ToJpeg(payload,jpegWidth,height,first.ImageEncoding)};
            uint ts=frame.Timestamp;
            bool processed=reports.TryGetValue(ts,out var modes), markerMode=modes?.Contains(1u)==true;
            if(!frame.TryDecodeGray(out var gray,out var reason))
            {output.WriteLine($"dock={window+1} t={ts} decode failed: {reason}");continue;}
            var markers=detector.Detect(VisionSystem.SelectMarkerImage(gray!),ts);
            bool charger=markers.Any(m=>m.Code==MarkerType.Charger);
            string reject=charger?"":detector.LastQuadList.Count==0?"no retained fitted quad":string.Join("; ",detector.LastQuads.Select(q=>q.Reason));
            decoded.Add((window,ts,charger,processed,markerMode,detector.LastQuadList.Count,reject));
            diagnostics.Add((ts,frame.ImageId,$"dock={window+1} id={frame.ImageId} t={ts} processed={processed} modes={string.Join(',',modes??[])} rawCharger={charger} rawCodes={string.Join(',',markers.Select(m=>m.Code))} observed={string.Join(',',observed.GetValueOrDefault(ts)??[])} CLAHE={VisionSystem.IsDarkForClahe(gray!)} {detector.Quads.LastStats} rejection={reject} logged={string.Join("; ",loggedRejections.GetValueOrDefault(ts)??[])}"));
        }
        foreach(var (ts,id,detail) in diagnostics)
        {
            var state=states.MinBy(x=>Math.Abs((long)x.Timestamp-ts));
            string rawState=state is null?"none":FormattableString.Invariant($"t={state.Timestamp} wheel={state.LwheelSpeedMmps:F1}/{state.RwheelSpeedMmps:F1} head={state.HeadAngle:F3} lift={state.LiftAngle:F3} status=0x{state.Status:X}");
            string rawImu=string.Join(";",(imageImu.GetValueOrDefault(id)??[]).Select(i=>FormattableString.Invariant($"{i.RateY:F3}/{i.RateZ:F3}")));
            // Raw exposure-associated measurements are diagnostic only; the native rotation gate uses computed brackets.
            output.WriteLine($"{detail} signal={signalStamps.Contains(ts)} nearestF0={rawState} rawF4YZ={rawImu}");
        }
        foreach(var (id,entry) in byId.Where(x=>Window(x.Value.Last)>=0))
            output.WriteLine($"dock={Window(entry.Last)+1} id={id} no final chunk; {entry.Chunks.Count} chunks captured, timestamp unknown");
        foreach(var g in decoded.GroupBy(x=>x.Window))
            output.WriteLine($"dock={g.Key+1} complete={g.Count()} processed={g.Count(x=>x.Processed)} markerMode={g.Count(x=>x.Markers)} rawCharger={g.Count(x=>x.Charger)} signals={g.Count(x=>signalStamps.Contains(x.Timestamp))} signalStamps={string.Join(',',g.Where(x=>signalStamps.Contains(x.Timestamp)).Select(x=>x.Timestamp))}");
        Assert.True(decoded.Count>=10);
        Assert.All(decoded.Where(x=>x.Processed),x=>Assert.True(x.Markers)); // all captured approach processed reports include mode 1
        if(env=="COZMO_DEC7_DOCK_SIGHTINGS_BUNDLE")
        {
            var clean=decoded.Where(x=>x.Window==7).ToArray();
            Assert.Equal(53,clean.Length);
            Assert.Equal(new uint[]{1095435,1095840,1096385,1096650,1097735,1097800,1098005},clean.Where(x=>x.Charger).Select(x=>x.Timestamp));
            Assert.False(clean.Single(x=>x.Timestamp==1095840).Processed); // detector would see it, but no committed frame
            Assert.Equal(6,clean.Count(x=>signalStamps.Contains(x.Timestamp)));
        }
        if(env=="COZMO_DEC7_BASELINE_DOCK_BUNDLE")
        {
            Assert.Equal(11,decoded.Count);Assert.All(decoded,x=>Assert.True(x.Processed&&x.Markers));
            Assert.Equal(new uint[]{21290},decoded.Where(x=>x.Charger).Select(x=>x.Timestamp));
            Assert.True(oldSuccess>0&&oldSuccess<newInit&&newInit<appCharger&&appCharger<failed);
            Assert.Equal(1,decoded.Single(x=>x.Timestamp==21895).Quads); // native validity 2, insufficient contrast
            Assert.All(decoded.Where(x=>x.Timestamp!=21895&&x.Timestamp!=21290),x=>Assert.Equal(0,x.Quads));
        }
    }
}
