using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;

namespace Cozmo.Robot.Vision;

// Explicit convex surface in the fixed charger's coordinate frame. Host policy,
// not a native map content type. Inscribed surface only: never hull concave points.
internal sealed record SurfacePolygon(Vec2[] Points,DeskCliffStop[]? LearnedStops=null)
{
    internal const int MaximumVertices=32;
    internal static readonly double Clearance=Math.Sqrt(Math.Pow(Math.Max(Math.Abs(LatticeEnvironment.RobotBackMm),
        Math.Abs(LatticeEnvironment.RobotFrontMm))+LatticeEnvironment.RobotPaddingMm,2)+
        Math.Pow(LatticeEnvironment.RobotHalfWidthMm+LatticeEnvironment.RobotPaddingMm,2))+LatticeEnvironment.ObstaclePaddingMm;
    private static double Cross(Vec2 a,Vec2 b)=>a.X*b.Y-a.Y*b.X;
    internal static SurfacePolygon? Create(IEnumerable<Vec2> points)
    {
        var p=points.ToArray();
        if(p.Length is <3 or >MaximumVertices || p.Any(v=>!double.IsFinite(v.X)||!double.IsFinite(v.Y)||Math.Abs(v.X)>10000||Math.Abs(v.Y)>10000))return null;
        double area=Enumerable.Range(0,p.Length).Sum(i=>Cross(p[i],p[(i+1)%p.Length]));
        if(Math.Abs(area)<1)return null;
        if(area<0)Array.Reverse(p);
        // Every edge must support the entire polygon; rejects concave and self-intersecting input.
        for(int i=0;i<p.Length;i++)
        {
            var a=p[i];var edge=p[(i+1)%p.Length]-a;
            if(edge.Length<1 || p.Any(v=>Cross(edge,v-a)<-1e-6))return null;
        }
        return new(p);
    }
    internal bool Contains(Vec2 point,double clearance=0)
    {
        if(!double.IsFinite(point.X)||!double.IsFinite(point.Y))return false;
        for(int i=0;i<Points.Length;i++)
        {
            var a=Points[i];var edge=Points[(i+1)%Points.Length]-a;
            if(Cross(edge,point-a)<clearance*edge.Length)return false;
        }
        return true;
    }
    internal bool Allows(Vec2 point)=>(Points.Length==0||Contains(point,Clearance))&&(LearnedStops?.All(stop=>stop.Allows(point))??true);
    internal bool AllowsPose(Vec2 point,double heading)=>Allows(point)&&(LearnedStops?.All(stop=>stop.AllowsFootprint(point,heading))??true);
    internal bool AllowsTurn(Vec2 point)=>Allows(point)&&(LearnedStops?.All(stop=>stop.AllowsTurn(point))??true);
    internal bool AllowsRay(Vec2 from,Vec2 to)=>Allows(from)&&Allows(to)&&(LearnedStops?.All(stop=>stop.AllowsRay(from,to))??true);
    internal SurfacePolygon Transform(RoomPose transform)=>new(Points.Select(p=>
    {var moved=transform.Apply(new(p.X,p.Y,0));return new Vec2(moved.XMm,moved.YMm);}).ToArray());

    // Cliffs can only trim the driver's boundary. Keep the side of the
    // closest observed cliff point containing the current robot centre.
    internal SurfacePolygon? ClipCliff(Vec2 robot,Vec2 cliff)
    {
        var normal=cliff-robot;
        if(normal.Length<1)return null;
        double Side(Vec2 p)=>(p.X-cliff.X)*normal.X+(p.Y-cliff.Y)*normal.Y;
        var output=new List<Vec2>();
        for(int i=0;i<Points.Length;i++)
        {
            var a=Points[i];var b=Points[(i+1)%Points.Length];double sa=Side(a),sb=Side(b);
            if(sa<=0)output.Add(a);
            if((sa<0&&sb>0)||(sa>0&&sb<0))output.Add(a+(b-a)*(sa/(sa-sb)));
        }
        return Create(output);
    }
    internal bool AllowsCliffRetreat(IReadOnlyList<PathSegment> path)
    {
        if(path.Count!=1||path[0] is not PathSegment.Line {SpeedMmps:<0} line||LearnedStops is not {Length:>0} stops)return false;
        var from=new Vec2(line.FromX,line.FromY);var to=new Vec2(line.ToX,line.ToY);
        if(Points.Length!=0&&(!Contains(from,Clearance)||!Contains(to,Clearance)))return false;
        var g=NativePlanDependencies.Describe(line);
        return stops.All(stop=>stop.AllowsSweptFootprint(line,g)||stop.AllowsRetreat(line));
    }

    internal bool AllowsPath(IEnumerable<PathSegment> path)
    {
        foreach(var segment in path)
        {
            var g=NativePlanDependencies.Describe(segment); // native 0x0085BF5C
            if(!Allows(new(g.Start.X,g.Start.Y))||!Allows(new(g.End.X,g.End.Y)))return false;
            if(LearnedStops is {} stops && stops.Any(stop=>!stop.AllowsSweptFootprint(segment,g)))return false;
            if(g.Kind!=2)continue;
            // Analytic extreme of every inward half-plane over the arc.
            // Endpoints already checked; if the farthest outward direction is
            // traversed, that exact point must also clear the edge.
            for(int i=0;i<Points.Length;i++)
            {
                var edge=Points[(i+1)%Points.Length]-Points[i];
                double angle=Math.Atan2(-edge.X,edge.Y);
                double sweep=g.Raw14,start=g.StartRad;
                double progress=sweep>=0?((angle-start)%Math.Tau+Math.Tau)%Math.Tau:((start-angle)%Math.Tau+Math.Tau)%Math.Tau;
                if(progress<=Math.Abs(sweep)&&!Allows(new(g.CenterX+g.Radius*Math.Cos(angle),g.CenterY+g.Radius*Math.Sin(angle))))return false;
            }
        }
        return true;
    }
}

internal sealed record SurfaceBoundaryStatus(bool Active,bool Anchored,string Reason,Vec2[]? Points=null,uint? OriginId=null,int CliffConstraints=0,DeskCliffStop[]? LearnedStops=null,bool LearnedChargerAnchored=false) { public bool Applied=>Active&&Anchored; }
internal sealed partial class C2SurfaceBoundary
{
    private sealed record Stored(int Version,uint Serial,Vec2[] Points,int CliffConstraints);
    private uint _serial;
    private bool _loaded;
    private Stored? _stored;
    private (long Epoch,uint Origin,Guid Surface,RoomPose Pose)? _anchor;
    private string? _error;
    private static string PathFor(CozmoEngine engine,uint serial)=>Path.Combine(engine.Options.FilesPath,"surface-boundaries",$"{serial:X8}.json");
    private void Load(EngineRobot owner)
    {
        uint serial=owner.Engine.AcquiredSerialNumber??0;
        if(_loaded&&serial==_serial)return;
        _loaded=true;_serial=serial;_stored=null;_anchor=null;_error=null;LoadLearned(owner,serial);
        if(serial==0)return;
        try
        {
            var path=PathFor(owner.Engine,serial);
            if(!File.Exists(path))return;
            var stored=JsonSerializer.Deserialize<Stored>(File.ReadAllText(path));
            if(stored is not {Version:1}||stored.Serial!=serial||stored.Points is null||SurfacePolygon.Create(stored.Points) is null)
                throw new InvalidDataException("invalid saved surface boundary");
            _stored=stored;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {_error=e.Message;owner.Engine.EmitStackLog(CozmoC2Settings.SurfaceBoundaryName+": could not load: "+e.Message);}
    }
    private static RoomPose? FreshCharger(EngineRobot owner,BlockWorld world)
    {
        if(owner.StoredState is not {} state)return null;
        var chargers=world.LocatedObjects.Where(o=>o.Type==ObjectType.Charger_Basic&&o.OriginId==owner.CurrentOriginId&&o.PoseState==PoseState.Known).ToArray();
        if(chargers.Length!=1)return null;
        var charger=chargers[0];
        // Native accepted observed pose 0x00621146..0x006211DC;
        // use confirmer visual timestamp 0x00507824, not remembered Known alone.
        if(world.EntryFor(charger.ObjectId)?.LastVisuallyMatchedTime is not uint stamp || stamp==0 ||
            stamp!=charger.LastObservedTimestamp || (owner.C2RoomSurfaceChangedAt is uint changed&&unchecked((int)(stamp-changed))<=0) || unchecked((int)(state.Timestamp-stamp)) is <0 or >2000)return null;
        using var relative=new Pose3d();
        if(!Pose3d.GetWithRespectTo(charger.NativePose,owner.GetNativeOrigin(owner.CurrentOriginId),relative))return null;
        var p=relative.Translation;
        return double.IsFinite(p.X)&&double.IsFinite(p.Y)&&double.IsFinite(relative.AngleAroundZ)?new(p.X,p.Y,relative.AngleAroundZ):null;
    }
    internal SurfaceBoundaryStatus Status(EngineRobot? owner,BlockWorld world)
    {
        if(owner is null||owner.Lifetime.Destroying||!ReferenceEquals(owner.Engine.Robot,owner))return new(false,false,"robot unavailable");
        if(!owner.Engine.Options.C2.SurfaceBoundary)return new(false,false,"disabled");
        Load(owner);
        PrunePending(owner);
        if(_anchor is not {} a||a.Epoch!=owner.C2MapOwnerEpoch||a.Origin!=owner.CurrentOriginId||a.Surface!=owner.C2RoomSurfaceId)
        {
            _anchor=null;
            if(FreshCharger(owner,world) is {} charger)_anchor=(owner.C2MapOwnerEpoch,owner.CurrentOriginId,owner.C2RoomSurfaceId,charger);
        }
        if(_anchor is not {} anchored)
        {
            var pending=_pendingCliffs.ToArray();
            if(pending.Length>0)return new(true,true,"local confirmed cliff stops; see charger to persist",[],owner.CurrentOriginId,pending.Length,pending);
            if(_stored is null && _learnedCliffs.Count==0)return new(false,false,_error??"no saved boundary");
            return new(true,false,"saved boundary unanchored: see the fixed charger in this origin",CliffConstraints:(_stored?.CliffConstraints??0)+_learnedCliffs.Count);
        }
        FlushLearned(owner,anchored.Pose);
        var limits=_learnedCliffs.Select(stop=>stop with {Pose=anchored.Pose.Apply(stop.Pose)}).Concat(_pendingCliffs).ToArray();
        if(_stored is null&&limits.Length==0)return new(false,false,_error??"no saved boundary");
        var points=_stored is not null?new SurfacePolygon(_stored.Points).Transform(anchored.Pose).Points:[];
        return new(true,true,"active charger-anchored boundary",points,owner.CurrentOriginId,(_stored?.CliffConstraints??0)+limits.Length,limits,true);
    }
    internal SurfacePolygon? Current(EngineRobot? owner,BlockWorld world)
        => Status(owner,world) is {Anchored:true,Points:{} points} status?new(points,status.LearnedStops):null;

    internal string? Define(EngineRobot owner,BlockWorld world,IEnumerable<Vec2> points,Vec2 robot,bool includeCliffs)
    {
        Load(owner);
        if(_serial==0)return "robot serial unavailable";
        if(FreshCharger(owner,world) is not {} charger)return "fresh current-origin charger observation required";
        if(SurfacePolygon.Create(points) is not {} polygon)return "provide 3–32 ordered convex surface vertices in current-origin mm";
        if(!polygon.Allows(robot))return "surface must contain the robot with footprint clearance";
        int constraints=0;
        if(includeCliffs)
        {
            foreach(var h in owner.Engine.RoomMap.Hazards(owner).Where(h=>h.Type==MemoryMapContentType.Cliff&&h.CurrentPolygon is {Length:>0} && h.Origin.Epoch==owner.C2MapOwnerEpoch && h.Origin.Id==owner.CurrentOriginId && h.Origin.ArchiveId==Guid.Empty))
            {
                var closest=h.CurrentPolygon!.MinBy(p=>(p-robot).LengthSq);
                if(!polygon.Contains(closest))continue;
                if(polygon.ClipCliff(robot,closest) is not {} trimmed||!trimmed.Allows(robot))
                    return "cliff evidence leaves insufficient clearance; redefine from a safe location";
                polygon=trimmed;constraints++;
            }
        }
        var stored=new Stored(1,_serial,polygon.Transform(charger.Inverse()).Points,constraints);
        if(Write(owner,stored) is {} error)return error;
        _stored=stored;_anchor=(owner.C2MapOwnerEpoch,owner.CurrentOriginId,owner.C2RoomSurfaceId,charger);_error=null;
        return null;
    }
    internal string? Clear(EngineRobot owner)
    {
        Load(owner);
        if(_serial==0)return "robot serial unavailable";
        // A durable empty file is not a new coordinate claim.
        try {File.Delete(PathFor(owner.Engine,_serial));}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return e.Message;}
        _stored=null;_anchor=null;_error=null;return null;
    }
    private string? Write(EngineRobot owner,Stored stored)
    {
        var path=PathFor(owner.Engine,_serial);string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {JsonSerializer.Serialize(stream,stored);stream.Flush(flushToDisk:true);}
            File.Move(temporary,path,true);return null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){return e.Message;}
        finally{try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
