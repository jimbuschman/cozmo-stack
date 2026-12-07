using System.Text.Json;
using Cozmo.Robot.Manipulation;

namespace Cozmo.Robot.Vision;

// Native ComputeCliffPose 0x00634980 returns the historical robot pose, not
// a sensor offset or the physical desk outline. A stop line is a conservative
// C2 limit on the robot centre from the unambiguous sensor side (0x007D292C).
// Mixed front/rear flags only justify a local hard exclusion, not a normal.
internal sealed record DeskCliffStop(RoomPose Pose,byte Flags,uint Timestamp,bool LocalOnly=false)
{
    internal double? Outward => LocalOnly?null:(Flags&3)!=0 && (Flags&12)==0 ? Pose.HeadingRad :
        (Flags&12)!=0&&(Flags&3)==0 ? Pose.HeadingRad+Math.PI:null;
    private Vec2 Point=>new(Pose.XMm,Pose.YMm);
    internal bool Valid=>(Flags!=0||LocalOnly)&&(Flags&~15)==0&&double.IsFinite(Pose.XMm)&&double.IsFinite(Pose.YMm)&&double.IsFinite(Pose.HeadingRad)&&Math.Abs(Pose.XMm)<=10000&&Math.Abs(Pose.YMm)<=10000;
    internal bool Allows(Vec2 p)
    {
        var d=p-Point;
        // The recorded limit is a robot centre at the actual detection,
        // not an extrapolated sensor position. Seven mm native padding
        // plus the 20 mm drive-centre shift is a conservative host inset;
        // no full-body padding twice.
        if(Outward is double a)return d.X*Math.Cos(a)+d.Y*Math.Sin(a)<=-(LatticeEnvironment.RobotPaddingMm+20); // native drive-centre offset 0x00517F90
        return d.Length>=SurfacePolygon.Clearance;
    }
    // C2-DESK-EDGE-4: the stop is a historical main-pose observation, not
    // a known sensor position. Use it as a conservative limit on the swept
    // native body quad (0x00514DB2..DE2) plus the 7 mm planner pad (0x004FD4EE).
    // Path coordinates are drive-centre (0x005477A0); main pose is either
    // 20 mm ahead when unloaded or coincident carrying (0x0051508C/0x00517F90).
    // Take the union envelope of those two body rectangles, not a guessed sensor setback.
    private static readonly double Back = LatticeEnvironment.RobotBackMm;
    private static readonly double Front = LatticeEnvironment.RobotFrontMm + 20;
    private static readonly double HalfWidth = LatticeEnvironment.RobotHalfWidthMm;
    private static readonly double TurnRadius = Math.Sqrt(Math.Max(Back*Back,Front*Front)+HalfWidth*HalfWidth);
    private double SignedDistance(Vec2 p,double normal) => (p.X-Point.X)*Math.Cos(normal)+(p.Y-Point.Y)*Math.Sin(normal);
    internal bool AllowsFootprint(Vec2 centre,double heading)
    {
        if(!Allows(centre)||!double.IsFinite(heading))return false;
        if(Outward is not double normal)return true; // Allows already checks the complete padded radial exclusion.
        double c=Math.Cos(heading-normal),s=Math.Sin(heading-normal);
        double support=Math.Max(Back*c,Front*c)+HalfWidth*Math.Abs(s);
        return SignedDistance(centre,normal)+support+LatticeEnvironment.RobotPaddingMm<0;
    }
    // A complete rotational envelope is conservative for partial or multiple
    // half-turns, and requires no unverified firmware turn interpolation.
    internal bool AllowsTurn(Vec2 centre) => Allows(centre) &&
        (Outward is not double normal || SignedDistance(centre,normal)+TurnRadius+LatticeEnvironment.RobotPaddingMm<0);
    private static bool Traverses(double start,double sweep,double angle)
    {
        double progress=sweep>=0?((angle-start)%Math.Tau+Math.Tau)%Math.Tau:((start-angle)%Math.Tau+Math.Tau)%Math.Tau;
        return progress<=Math.Abs(sweep);
    }
    internal bool AllowsSweptFootprint(PathSegment segment,NativePlanDependencies.Geometry g)
    {
        if(!AllowsSegment(g))return false;
        Vec2 from=new(g.Start.X,g.Start.Y),to=new(g.End.X,g.End.Y);
        if(segment is PathSegment.PointTurn)return AllowsTurn(from);
        if(segment is PathSegment.Line)return AllowsFootprint(from,g.End.Theta)&&AllowsFootprint(to,g.End.Theta);
        if(segment is not PathSegment.Arc arc)return false;
        if(Outward is not double normal)return true; // centre arc already checked against the padded disk.
        // Every swept corner travels a circular arc about the planned arc's
        // centre. Its support maximum is either one endpoint or the radial
        // extremum on that sweep, including reverse travel.
        double tangent=(arc.SweepRad>=0?Math.PI/2:-Math.PI/2)+(arc.SpeedMmps<0?Math.PI:0);
        double ct=Math.Cos(tangent),st=Math.Sin(tangent),limit=SignedDistance(new(arc.CenterX,arc.CenterY),normal)+LatticeEnvironment.RobotPaddingMm;
        foreach(double x in new[]{Back,Front})foreach(double y in new[]{-HalfWidth,HalfWidth})
        {
            double a=arc.RadiusMm+x*ct-y*st,b=x*st+y*ct;
            double Projection(double angle)=>a*Math.Cos(angle-normal)-b*Math.Sin(angle-normal);
            double maximum=Math.Max(Projection(arc.StartAngleRad),Projection(arc.StartAngleRad+arc.SweepRad));
            if(Traverses(arc.StartAngleRad,arc.SweepRad,normal-Math.Atan2(b,a)))maximum=Math.Sqrt(a*a+b*b);
            if(!(limit+maximum<0))return false;
        }
        return true;
    }

    // Strictly straight retreat only: every pre-existing violation must
    // recede monotonically; the final whole body must clear the learned limit.
    internal bool AllowsRetreat(PathSegment.Line line)
    {
        var g=NativePlanDependencies.Describe(line);
        Vec2 from=new(g.Start.X,g.Start.Y),to=new(g.End.X,g.End.Y);
        if(!AllowsFootprint(to,g.End.Theta))return false;
        if(Outward is double normal)return SignedDistance(to,normal)<SignedDistance(from,normal);
        var delta=to-from;var radial=from-Point;
        return delta.X*radial.X+delta.Y*radial.Y>=0&&delta.LengthSq>0;
    }

    internal bool AllowsSegment(NativePlanDependencies.Geometry g)
    {
        Vec2 start=new(g.Start.X,g.Start.Y),end=new(g.End.X,g.End.Y);
        if(!Allows(start)||!Allows(end))return false;
        if(Outward is double outward)
        {
            if(g.Kind!=2)return true;
            double progress=g.Raw14>=0?((outward-g.StartRad)%Math.Tau+Math.Tau)%Math.Tau:((g.StartRad-outward)%Math.Tau+Math.Tau)%Math.Tau;
            return progress>Math.Abs(g.Raw14)||Allows(new(g.CenterX+g.Radius*Math.Cos(outward),g.CenterY+g.Radius*Math.Sin(outward)));
        }
        if(g.Kind==2)
        {
            double angle=Math.Atan2(Point.Y-g.CenterY,Point.X-g.CenterX);
            double progress=g.Raw14>=0?((angle-g.StartRad)%Math.Tau+Math.Tau)%Math.Tau:((g.StartRad-angle)%Math.Tau+Math.Tau)%Math.Tau;
            return progress>Math.Abs(g.Raw14)||Allows(new(g.CenterX+g.Radius*Math.Cos(angle),g.CenterY+g.Radius*Math.Sin(angle)));
        }
        return AllowsRay(start,end);
    }
    internal bool AllowsRay(Vec2 start,Vec2 end)
    {
        if(!Allows(start)||!Allows(end))return false;
        if(Outward is not null)return true;
        var delta=end-start;var d=Point-start;
        double t=delta.LengthSq==0?0:Math.Clamp((d.X*delta.X+d.Y*delta.Y)/delta.LengthSq,0,1);
        return Allows(start+delta*t);
    }
}

internal sealed partial class C2SurfaceBoundary
{
    private sealed record LearnedFile(int Version,uint Serial,DeskCliffStop[] Stops);
    private readonly List<DeskCliffStop> _learnedCliffs=new();
    private readonly List<DeskCliffStop> _pendingCliffs=new();
    private (long Epoch,uint Origin,Guid Surface)? _pendingOrigin;
    private static string LearnedPath(CozmoEngine engine,uint serial)=>Path.Combine(engine.Options.FilesPath,"surface-boundaries",$"{serial:X8}-learned.json");
    private void LoadLearned(EngineRobot owner,uint serial)
    {
        _learnedCliffs.Clear();_pendingCliffs.Clear();_pendingOrigin=null;
        if(serial==0)return;
        try
        {
            string path=LearnedPath(owner.Engine,serial);
            if(!File.Exists(path))return;
            _learnedCliffs.AddRange(ReadLearned(path,serial));
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException)
        {owner.Engine.EmitStackLog($"{CozmoC2Settings.SurfaceBoundaryName}: learned cliff load failed: {e.Message}");}
    }
    private static DeskCliffStop[] ReadLearned(string path,uint serial)
    {
        var file=JsonSerializer.Deserialize<LearnedFile>(File.ReadAllText(path));
        if(file is not {Version:1}||file.Serial!=serial||file.Stops is null||file.Stops.Any(s=>s is null||!s.Valid))
            throw new InvalidDataException("invalid learned cliff stops");
        return file.Stops;
    }
    private void PrunePending(EngineRobot owner)
    {
        var current=(owner.C2MapOwnerEpoch,owner.CurrentOriginId,owner.C2RoomSurfaceId);
        if(_pendingOrigin==current)return;
        if(_pendingCliffs.Count>0)owner.Engine.EmitStackLog($"{CozmoC2Settings.SurfaceBoundaryName}: {_pendingCliffs.Count} local cliff stops had no charger anchor before origin change; not projecting them");
        _pendingCliffs.Clear();_pendingOrigin=current;
    }
    internal bool ObserveCliff(EngineRobot owner,BlockWorld world,Pose3d historical,byte flags,uint stamp,bool localOnly=false)
    {
        if(!owner.Engine.Options.C2.SurfaceBoundary||owner.Lifetime.Destroying||!ReferenceEquals(owner.Engine.Robot,owner))return false;
        using var local=new Pose3d();
        if(!Pose3d.GetWithRespectTo(historical,owner.GetNativeOrigin(owner.CurrentOriginId),local))return false;
        var p=local.Translation;
        var stop=new DeskCliffStop(new(p.X,p.Y,local.AngleAroundZ),flags,stamp,localOnly);
        if(!stop.Valid)return false;
        Load(owner);PrunePending(owner);
        if(_pendingCliffs.Contains(stop))return true;
        _pendingCliffs.Add(stop);
        owner.Engine.EmitStackLog($"{CozmoC2Settings.SurfaceBoundaryName}: learned native cliff stop ({p.X:F1},{p.Y:F1}), flags={flags:X2}, origin {owner.CurrentOriginId}");
        // Status obtains the existing fresh visual charger anchor; it will
        // also flush a pending local stop when the charger is next seen.
        Status(owner,world);
        return true;
    }
    internal void ObserveChargerForLearning(EngineRobot owner,BlockWorld world)
    {
        // 0x00621146..DC accepted visual observation (not contacts).
        if(_pendingCliffs.Count>0)Status(owner,world);
    }
    private void FlushLearned(EngineRobot owner,RoomPose charger)
    {
        if(_serial==0||_pendingCliffs.Count==0)return;
        var inverse=charger.Inverse();
        var fresh=_pendingCliffs.Select(stop=>stop with {Pose=inverse.Apply(stop.Pose),LocalOnly=stop.LocalOnly||!stop.Allows(new(charger.XMm,charger.YMm))}).ToArray();
        string path=LearnedPath(owner.Engine,_serial),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // As with C2 map-save, a reconnecting MCP owner must not erase
            // independently saved cliff evidence. Do not wait on the motor
            // event path: keep the pending current-origin limit and retry.
            using var mutex=new Mutex(false,$"Local\\CozmoStackLearnedCliffs-{_serial:X8}");
            try {if(!mutex.WaitOne(0))return;} catch(AbandonedMutexException){}
            try
            {
                var saved=File.Exists(path)?ReadLearned(path,_serial):[];
                var next=_learnedCliffs.Concat(saved).Concat(fresh).Distinct().ToArray();
                using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {JsonSerializer.Serialize(stream,new LearnedFile(1,_serial,next));stream.Flush(true);}
                File.Move(temp,path,true);
                _learnedCliffs.Clear();_learnedCliffs.AddRange(next);_pendingCliffs.Clear();
            }
            finally{mutex.ReleaseMutex();}
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException)
        {owner.Engine.EmitStackLog($"{CozmoC2Settings.SurfaceBoundaryName}: learned cliff save failed: {e.Message}");}
        finally{try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
