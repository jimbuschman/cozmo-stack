using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;

namespace Cozmo.Robot.Vision;

// C2 host policy, not native map semantics: accepted F0 travel with clear
// cliff flags can certify a local crossing or directly covered fragment.
// Native UFRS 0x00512C5A..0x00512F22 admits pose/frame and movement state;
// native robot footprint 0x00514DB0 supplies the clearance scale. No proof
// is stitched across a localization frame, pickup, telemetry gap or surface.
internal sealed class C2EdgeTravel
{
    private readonly object _gate=new();
    private readonly List<(Vec2 Start,Vec2 End)> _spans=new();
    // Only actual accepted moving telemetry, never extrapolated swept space.
    // Native main-pose quad at 0x00514DB0, inset by the native planner's
    // 7 mm body padding (0x004FD4EE) rather than claiming the overhang.
    // Host policy, bounded local proof; losing an old sample is conservative.
    private readonly record struct FootprintSample(uint Stamp,Vec2 Point,double Cos,double Sin);
    private readonly List<(FootprintSample Prior,FootprintSample Current)> _covered=new();
    private const int FootprintSampleCap=2048;
    private (uint Origin,uint Frame,uint Stamp,Vec2 Point,float Angle)? _last;
    private Vec2? _start;
    private Vec2 _end;
    private uint? _origin,_frame;
    private const double Clearance=70; // host: ceil(sqrt(55.9²+27.1²)+7 mm native padding)
    private const double HalfWidth=27.1; // 0x00514DB0
    private static double Dot(Vec2 a,Vec2 b)=>a.X*b.X+a.Y*b.Y;
    private static double Cross(Vec2 a,Vec2 b)=>a.X*b.Y-a.Y*b.X;
    private void Finish()
    {
        if(_start is {} start && (_end-start).Length>=2*Clearance)
        {
            _spans.Add((start,_end));
            if(_spans.Count>256)_spans.RemoveAt(0);
        }
        _start=null;
    }
    internal void Observe(RobotState state,bool safe)
    {
        lock(_gate)
        {
            if(_origin!=state.PoseOriginId||_frame!=state.PoseFrameId)
            {_origin=state.PoseOriginId;_frame=state.PoseFrameId;_spans.Clear();_covered.Clear();_start=null;_last=null;}
            Vec2 p=new(state.Pose.X,state.Pose.Y);
            if(state.Has(RobotStatusFlag.IsPickedUp)||state.Has(RobotStatusFlag.IsFalling))
            {_spans.Clear();_covered.Clear();_start=null;_last=null;return;}
            if(!safe||!double.IsFinite(p.X)||!double.IsFinite(p.Y)||!float.IsFinite(state.Pose.Angle))
            {Finish();_covered.Clear();_last=null;return;}
            var prior=_last;_last=(state.PoseOriginId,state.PoseFrameId,state.Timestamp,p,state.Pose.Angle);
            if(prior is not {} old || !state.Has(RobotStatusFlag.AreWheelsMoving))
            {Finish();return;}
            uint dt=unchecked(state.Timestamp-old.Stamp);var delta=p-old.Point;
            if(dt==0||dt>250||delta.Length>20){Finish();return;}
            _covered.Add((new(old.Stamp,old.Point,Math.Cos(old.Angle),Math.Sin(old.Angle)),
                new(state.Timestamp,p,Math.Cos(state.Pose.Angle),Math.Sin(state.Pose.Angle))));
            if(_covered.Count>FootprintSampleCap)_covered.RemoveAt(0);
            if(delta.Length<.2)return;
            if(_start is {} first)
            {
                var direction=_end-first;
                if(direction.Length>2 && (Dot(direction,delta)/(direction.Length*delta.Length)<Math.Cos(Math.PI/12)||
                    Math.Abs(Cross(direction,p-first))/direction.Length>5))Finish();
            }
            _start??=old.Point;_end=p;
        }
    }
    internal bool Verifies(Vec2[] line)
    {
        if(line.Length!=2 || (line[1]-line[0]).Length<.001)return false;
        lock(_gate)
        {
            if(_spans.Any(span=>Crosses(span.Start,span.End,line)))return true;
            return _start is {} start && Crosses(start,_end,line);
        }
    }
    // C2-DESK-EDGE-2: a fragment fully within two consecutive actual
    // cliff-free body footprints AFTER its observation is local evidence.
    // Both endpoints must fit both real samples; never extrapolate from
    // samples or infer that the continuation of the edge is safe.
    internal bool CoveredSince(RoomOrigin origin,uint? observedAt,Vec2[] line)
    {
        if(origin.ArchiveId!=Guid.Empty || observedAt is not uint stamp || line.Length!=2)return false;
        lock(_gate)
        {
            if(origin.Id!=_origin)return false;
            for(int i=_covered.Count-1;i>=0;i--)
            {
                var sample=_covered[i];
                if(unchecked((int)(sample.Prior.Stamp-stamp))<=0)continue;
                static bool Contains(FootprintSample sample,Vec2 v)
                {
                    var d=v-sample.Point;
                    double x=d.X*sample.Cos+d.Y*sample.Sin,y=-d.X*sample.Sin+d.Y*sample.Cos;
                    return x>=LatticeEnvironment.RobotBackMm+LatticeEnvironment.RobotPaddingMm &&
                        x<=LatticeEnvironment.RobotFrontMm-LatticeEnvironment.RobotPaddingMm &&
                        Math.Abs(y)<=LatticeEnvironment.RobotHalfWidthMm-LatticeEnvironment.RobotPaddingMm;
                }
                if(Contains(sample.Prior,line[0])&&Contains(sample.Prior,line[1])&&
                    Contains(sample.Current,line[0])&&Contains(sample.Current,line[1]))return true;
            }
            return false;
        }
    }

    private static bool Crosses(Vec2 start,Vec2 end,Vec2[] line)
    {
        var d=end-start;var edge=line[1]-line[0];double len=d.Length,edgeLen=edge.Length;
        if(len<2*Clearance)return false;
        // Both ends of the physical run must lie on opposite sides of the
        // edge by a full body extent. A turn/approach alone is not a crossing.
        double a=Cross(edge,start-line[0])/edgeLen,b=Cross(edge,end-line[0])/edgeLen;
        if(a*b>=0||Math.Min(Math.Abs(a),Math.Abs(b))<Clearance)return false;
        // Certify only this footprint fragment, never the continuation of a
        // long edge beyond the width of the actual traversal.
        return line.All(v=>Math.Abs(Cross(d,v-start))/len<=HalfWidth &&
            Dot(d,v-start)/len>=Clearance && Dot(d,end-v)/len>=Clearance);
    }
}

public sealed partial class MemoryMap
{
    private readonly C2EdgeTravel _c2EdgeTravel=new();
    internal void ObserveC2EdgeTravel(RobotState state,bool safe)
    {if(ReadC2Hazards is not null)_c2EdgeTravel.Observe(state,safe);}
    internal IEnumerable<MappedHazard> PlanningHazards()
    {
        foreach(var hazard in ReadC2Hazards?.Invoke()??[])
        {
            if(!C2RoomMap.IsVisualEdge(hazard.Type)||hazard.Crossable||hazard.CurrentPolygon is not {Length:2} line)
            {yield return hazard;continue;}
            // Host split into local native 10 mm map-cell-sized fragments. A
            // safe crossing must not certify a whole long floor/desk edge.
            int n=Math.Max(1,(int)Math.Ceiling((line[1]-line[0]).Length/ContentPrecisionMm));
            for(int i=0;i<n;i++)
            {
                Vec2[] fragment=[line[0]+(line[1]-line[0])*(i/(double)n),line[0]+(line[1]-line[0])*((i+1)/(double)n)];
                yield return hazard with { CurrentPolygon=fragment,Crossable=_c2EdgeTravel.Verifies(fragment)||_c2EdgeTravel.CoveredSince(hazard.Origin,hazard.ObservedTimestamp,fragment) };
            }
        }
    }
    internal bool C2UnverifiedEdgeBlocksRay(Vec2 from,Vec2 to)=>PlanningHazards().Any(h=>
        C2RoomMap.IsVisualEdge(h.Type)&&!h.Crossable&&h.CurrentPolygon is {} p&&SegmentTouchesPolygon(from,to,p));
}
