using System.Text.Json;
using System.Text.RegularExpressions;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

/// <summary>Offline check of the charger pose-branch choice against where he actually sat (2026-12-18). For each recorded
/// session (COZMO_DOCK_BRANCH_SESSIONS, ';'-separated session folders), every charger frame in the 90 s before he seated
/// backwards on the charger is re-detected and solved; the seated heading (odometry, first state with the charger
/// contacts closed) is the reference yaw. Skipped without the variable.</summary>
[Collection("SteppedBehavior missing-report statics")]
public sealed class DockBranchReplayTests(ITestOutputHelper output)
{
    private static double TiltOf(Rotation3d r)=>Math.Acos(Math.Clamp(r.Rotate(new Vec3(0,0,1)).Z,-1,1));
    private static readonly Regex FlatT=new(@"C2:charger-flat: t=(\d+) ",RegexOptions.Compiled);

    [Fact]
    public void BranchChoiceAgainstSeatedHeading()
    {
        var sessions=Environment.GetEnvironmentVariable("COZMO_DOCK_BRANCH_SESSIONS");
        if(string.IsNullOrEmpty(sessions))return;
        int elev7Ok=0,n=0,rmsOk=0,tiltOk=0,chosenOk=0;
        var errRms=new List<double>();var errLogged=new List<double>();
        var elevTrue=new List<double>();var rollTrue=new List<double>();var elevFalse=new List<double>();var errTilt=new List<double>();var errTrue=new List<double>();
        var byDist=new SortedDictionary<int,(int N,int Rms,int Up)>();
        using var csv=Environment.GetEnvironmentVariable("COZMO_DOCK_BRANCH_CSV") is {Length:>0} csvPath?new StreamWriter(csvPath):null;
        csv?.WriteLine("session,seatT,seatX,seatY,seatA,t,rx,ry,ra,head,yawA,yawB,rmsA,rmsB,elevA,elevB,xA,yA,xB,yB,dist,logged");
        foreach(var dir in sessions.Split(';',StringSplitOptions.RemoveEmptyEntries))
        {
            var wanted=new Dictionary<uint,double>();
            foreach(var line in File.ReadLines(Path.Combine(dir,"events.jsonl")))
            {
                if(!line.Contains("C2:charger-flat: t="))continue;
                using var doc=JsonDocument.Parse(line);
                var text=doc.RootElement.GetProperty("line").GetString()??"";
                var m=FlatT.Match(text);if(!m.Success)continue;
                var y=Regex.Match(text,@" yaw=([-\d.]+) rawMarkerZ");
                wanted[uint.Parse(m.Groups[1].Value)]=y.Success?double.Parse(y.Groups[1].Value,System.Globalization.CultureInfo.InvariantCulture):double.NaN;
            }
            if(wanted.Count==0)continue;
            var states=new List<RobotState>();
            var chunks=new Dictionary<uint,List<ImageChunk>>();
            CameraCalibration? cal=null;
            var fits=new List<(uint T,C2ChargerGroundFit.Result Fit,double Dist,double Logged)>();
            var detector=new MarkerDetector();
            var poseAt=new Dictionary<uint,(float X,float Y,float A,float H)>();
            foreach(var line in File.ReadLines(Path.Combine(dir,"messages.jsonl")))
            {
                if(!line.Contains("\"outbound\":false"))continue;
                bool f0=line.Contains("\"tag\":\"0xF0\"");
                if(!f0&&cal is not null)continue;
                using var doc=JsonDocument.Parse(line);var r=doc.RootElement;
                RobotMessage? msg;
                try{msg=RobotMessage.Parse(Convert.FromHexString(r.GetProperty("payloadHex").GetString()!));}catch{continue;}
                if(msg is NVOpResult op&&op.Tag==CameraCalibration.NvEntryTag&&op.Result==0&&op.Data.Length==CameraCalibration.WireSize)
                    cal=CameraCalibration.Unpack(op.Data) with {DistortionCoefficients=new double[8]};
                if(msg is RobotState s)states.Add(s);
            }
            if(cal is null){output.WriteLine($"{Path.GetFileName(dir)}: no calibration");continue;}
            var stamps=states.Select(x=>x.Timestamp).ToArray();
            foreach(var line in File.ReadLines(Path.Combine(dir,"frames.jsonl")))
            {
                if(!line.Contains("\"outbound\":false"))continue;
                using var doc=JsonDocument.Parse(line);
                if(!FrameCodec.TryDecode(Convert.FromBase64String(doc.RootElement.GetProperty("rawBase64").GetString()!),out var fr,out _)||fr is null)continue;
                foreach(var sub in fr.Messages)
                {
                    if(sub.Payload.Length==0||sub.Payload[0]!=0xF2)continue;
                    RobotMessage? msg;
                    try{msg=RobotMessage.Parse(sub.Payload);}catch{continue;}
                    if(msg is not ImageChunk c)continue;
                    if(!chunks.TryGetValue(c.ImageId,out var list))chunks[c.ImageId]=list=[];
                    list.Add(c);if(c.ImageChunkCount==0)continue;chunks.Remove(c.ImageId);
                    if(!wanted.TryGetValue(c.FrameTimestamp,out var logged)||list.Count!=c.ImageChunkCount)continue;
                    list.Sort((a,b)=>a.ChunkId.CompareTo(b.ChunkId));
                    var first=list[0];var (w,h)=CameraResolutions.Size(first.ImageResolution);int jw=first.ImageEncoding==9?w/2:w;
                    var bytes=list.SelectMany(x=>x.Data).ToArray();
                    var frame=new CameraFrame{ImageId=first.ImageId,Timestamp=c.FrameTimestamp,Width=w,Height=h,Encoding=first.ImageEncoding,JpegWidth=jw,RawPayload=bytes,Jpeg=MiniJpeg.ToJpeg(bytes,jw,h,first.ImageEncoding)};
                    if(!frame.TryDecodeGray(out var gray,out _))continue;
                    var charger=detector.Detect(VisionSystem.SelectMarkerImage(gray!),c.FrameTimestamp).FirstOrDefault(x=>x.Code==MarkerType.Charger)
                        ??detector.Detect(gray!,c.FrameTimestamp).FirstOrDefault(x=>x.Code==MarkerType.Charger);
                    if(charger is null)continue;
                    int k=Array.BinarySearch(stamps,c.FrameTimestamp);if(k<0)k=Math.Max(0,~k-1);
                    if(k>=states.Count)continue;
                    var state=states[k];
                    using var robot=HeadGeometry.RobotPose(state.Pose);using var camera=HeadGeometry.CameraPoseInWorld(robot,state.HeadAngle);
                    var model=new CameraModel(cal,camera);
                    var corners=ChargerGeometry.Markers[0].CornersOnObject();
                    var solved=PoseEstimation.Solve(model,corners,charger.Corners);if(solved is null)continue;
                    using var relative=solved.ObjectInCamera;using var raw=camera.Compose(relative);
                    var fit=C2ChargerGroundFit.Solve(model,raw,state.Pose.Z,corners,charger.Corners);if(fit is null)continue;
                    poseAt[c.FrameTimestamp]=(state.Pose.X,state.Pose.Y,state.Pose.Angle,state.HeadAngle);
                    fits.Add((c.FrameTimestamp,fit,Math.Sqrt(Math.Pow(fit.RawA.X-state.Pose.X,2)+Math.Pow(fit.RawA.Y-state.Pose.Y,2)),logged));
                }
            }
            output.WriteLine($"{Path.GetFileName(dir)}: {wanted.Count} logged sightings, {fits.Count} re-detected");
            if(Environment.GetEnvironmentVariable("COZMO_DOCK_BRANCH_DUMP") is {Length:>0} dump)
            {
                var span=dump.Split('-');uint from=uint.Parse(span[0]),to=uint.Parse(span[1]);
                foreach(var (t,fit,dist,logged) in fits.Where(x=>x.T>=from&&x.T<=to))
                {
                    double eA=Math.Asin(Math.Clamp(fit.RotA.Rotate(new Vec3(-1,0,0)).Z,-1,1))*180/Math.PI,eB=Math.Asin(Math.Clamp(fit.RotB.Rotate(new Vec3(-1,0,0)).Z,-1,1))*180/Math.PI;
                    output.WriteLine(FormattableString.Invariant($"t={t} dist={dist:F0} yawA={fit.YawA*180/Math.PI:F1} rmsA={fit.RmsA:F3} elevA={eA:F1} tiltA={TiltOf(fit.RotA)*180/Math.PI:F1} | yawB={fit.YawB*180/Math.PI:F1} rmsB={fit.RmsB:F3} elevB={eB:F1} tiltB={TiltOf(fit.RotB)*180/Math.PI:F1} logged={logged*180/Math.PI:F1}"));
                }
            }
            // Seats: contacts close while both treads run backwards.
            for(int i=1;i<states.Count;i++)
            {
                bool on=(states[i].Status&(1u<<12))!=0,was=(states[i-1].Status&(1u<<12))!=0;
                if(!on||was)continue;
                uint seatT=states[i].Timestamp;
                bool reversing=states.Skip(Math.Max(0,i-40)).Take(40).Any(x=>seatT-x.Timestamp<1500&&x.LwheelSpeedMmps<-5&&x.RwheelSpeedMmps<-5);
                if(!reversing)continue;
                double truth=states[i].Pose.Angle+Math.PI;
                int seatN=0;
                if(csv is not null)foreach(var (t,fit,dist,logged) in fits.Where(x=>x.T<seatT&&seatT-x.T<=120000))
                {
                    var pa=poseAt[t];
                    double eA=Math.Asin(Math.Clamp(fit.RotA.Rotate(new Vec3(-1,0,0)).Z,-1,1)),eB=Math.Asin(Math.Clamp(fit.RotB.Rotate(new Vec3(-1,0,0)).Z,-1,1));
                    csv.WriteLine(FormattableString.Invariant($"{Path.GetFileName(dir)},{seatT},{states[i].Pose.X},{states[i].Pose.Y},{states[i].Pose.Angle},{t},{pa.X},{pa.Y},{pa.A},{pa.H},{fit.YawA},{fit.YawB},{fit.RmsA},{fit.RmsB},{eA},{eB},{fit.RawA.X},{fit.RawA.Y},{fit.RawB.X},{fit.RawB.Y},{dist},{logged}"));
                }
                foreach(var (t,fit,dist,logged) in fits)
                {
                    if(t>=seatT||seatT-t>90000)continue;
                    double ab=D(fit.YawA,fit.YawB);
                    double rmsY=fit.RmsA<=fit.RmsB?fit.YawA:fit.YawB;
                    errRms.Add(D(rmsY,truth)*180/Math.PI);
                    if(double.IsFinite(logged))errLogged.Add(D(logged,truth)*180/Math.PI);
                    if(ab<10*Math.PI/180)continue;
                    seatN++;
                    bool aTrue=D(fit.YawA,truth)<D(fit.YawB,truth);
                    var tr=aTrue?fit.RotA:fit.RotB;var fa=aTrue?fit.RotB:fit.RotA;
                    elevTrue.Add(Math.Asin(Math.Clamp(tr.Rotate(new Vec3(-1,0,0)).Z,-1,1))*180/Math.PI);
                    rollTrue.Add(Math.Asin(Math.Clamp(tr.Rotate(new Vec3(0,1,0)).Z,-1,1))*180/Math.PI);
                    elevFalse.Add(Math.Asin(Math.Clamp(fa.Rotate(new Vec3(-1,0,0)).Z,-1,1))*180/Math.PI);
                    double eA=Math.Asin(Math.Clamp(fit.RotA.Rotate(new Vec3(-1,0,0)).Z,-1,1))*180/Math.PI,eB=Math.Asin(Math.Clamp(fit.RotB.Rotate(new Vec3(-1,0,0)).Z,-1,1))*180/Math.PI;
                    bool e7=(Math.Abs(eA-7)<=Math.Abs(eB-7))==aTrue;elev7Ok+=e7?1:0;
                    double tiltYaw=TiltOf(fit.RotA)<=TiltOf(fit.RotB)?fit.YawA:fit.YawB;errTilt.Add(D(tiltYaw,truth)*180/Math.PI);
                    errTrue.Add(Math.Min(D(fit.YawA,truth),D(fit.YawB,truth))*180/Math.PI);
                    n++;
                    bool rOk=(fit.RmsA<=fit.RmsB)==aTrue;
                    rmsOk+=rOk?1:0;tiltOk+=(TiltOf(fit.RotA)<=TiltOf(fit.RotB))==aTrue?1:0;
                    chosenOk+=double.IsFinite(logged)&&(D(logged,fit.YawA)<D(logged,fit.YawB))==aTrue?1:0;
                    int bin=(int)(dist/50)*50;byDist.TryGetValue(bin,out var b);byDist[bin]=(b.N+1,b.Rms+(rOk?1:0),b.Up+((TiltOf(fit.RotA)<=TiltOf(fit.RotB))==aTrue?1:0));
                }
                output.WriteLine($"{Path.GetFileName(dir)} seat t={seatT} heading={states[i].Pose.Angle*180/Math.PI:F1} ambiguousFrames={seatN}");
            }
        }
        static double D(double a,double b)=>Math.Abs(Math.IEEERemainder(a-b,2*Math.PI));
        static double Q(List<double> v,double q){if(v.Count==0)return double.NaN;var s=v.OrderBy(x=>x).ToList();return s[(int)(q*(s.Count-1))];}
        static double Med(List<double> v){if(v.Count==0)return double.NaN;var s=v.OrderBy(x=>x).ToList();return s[s.Count/2];}
        output.WriteLine($"ambiguous frames (branches >10 deg apart) n={n}: logged choice right {chosenOk}, lower raw RMS right {rmsOk}, smaller tilt right {tiltOk}, elevation nearer +7 deg right {elev7Ok}");
        output.WriteLine($"ambiguous frames: true branch marker-normal elevation median {Med(elevTrue):F1} deg (p10 {Q(elevTrue,.1):F1}, p90 {Q(elevTrue,.9):F1}), roll median {Med(rollTrue):F1}; false branch elevation median {Med(elevFalse):F1} (p10 {Q(elevFalse,.1):F1}, p90 {Q(elevFalse,.9):F1})");
        output.WriteLine($"ambiguous frames: median yaw error: smaller-tilt branch {Med(errTilt):F1} deg, better of the two {Med(errTrue):F1} deg");
        foreach(var (bin,v) in byDist)output.WriteLine($"  distance {bin}-{bin+50} mm: n={v.N} rms right {v.Rms} smaller tilt right {v.Up}");
        output.WriteLine($"all frames, median |yaw - seated|: logged {Med(errLogged):F1} deg, lower-RMS branch {Med(errRms):F1} deg (n={errRms.Count})");
    }
}
