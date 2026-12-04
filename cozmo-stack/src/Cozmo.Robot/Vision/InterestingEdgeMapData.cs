using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Behavior;
namespace Cozmo.Robot.Vision;

// fidelity: M11-089
public sealed partial class MemoryMap
{
    internal Action<Vec2[],SourceMapData>? InterestingEdgeInsertObserved; // observation, not a substitute recipient
    // C2 only: repeated long parallel ground-plane visual segments are likely
    // floor seams. Native 0x0067E6B0 marks visual regions NotInterestingEdge;
    // use its type, but transform only type-9 leaves (native polygon transform
    // 0x0068147C), never cliff or obstacle content. No native threshold changes.
    private readonly List<(Vec2 A,Vec2 B,uint Stamp)> _c2SeamCandidates=new();
    internal static bool C2ParallelSeam(Vec2 a,Vec2 b,IReadOnlyList<(Vec2 A,Vec2 B,uint Stamp)> candidates)
    {
        var d=b-a;
        double length=d.Length;
        if(length<80)return false;
        var u=d*(1/length);var n=new Vec2(-u.Y,u.X);
        double Dot(Vec2 x,Vec2 y)=>x.X*y.X+x.Y*y.Y;
        var offsets=new List<double>{0};
        foreach(var line in candidates)
        {
            var v=line.B-line.A;
            if(v.Length<80 || Math.Abs(Dot(u,v)*(1/v.Length))<Math.Cos(5*Math.PI/180))continue;
            double lo=Math.Min(Dot(line.A-a,u),Dot(line.B-a,u)),hi=Math.Max(Dot(line.A-a,u),Dot(line.B-a,u));
            if(Math.Min(length,hi)-Math.Max(0,lo)<60)continue;
            double offset=Dot((line.A+line.B)*.5-a,n);
            if(Math.Abs(offset)>150 || offsets.Any(o=>Math.Abs(o-offset)<20))continue;
            offsets.Add(offset);
            if(offsets.Count>=3)return true;
        }
        return false;
    }
    private void C2SuppressParallelSeams(uint stamp)
    {
        _c2SeamCandidates.RemoveAll(x=>unchecked(stamp-x.Stamp)>120000);
        if(_c2SeamCandidates.Count>256)_c2SeamCandidates.RemoveRange(0,_c2SeamCandidates.Count-256);
        int suppressed=0;
        foreach(var line in _c2SeamCandidates)
        {
            if(!C2ParallelSeam(line.A,line.B,_c2SeamCandidates))continue;
            var d=line.B-line.A;var n=new Vec2(-d.Y,d.X)*(5/d.Length);
            Vec2[] band=[line.A+n,line.B+n,line.B-n,line.A-n];
            Tree.TransformPolygonContent(band,data=>
            {
                if(data.Type!=MemoryMapContentType.InterestingEdge)return data;
                suppressed++;
                return new SourceMapData(MemoryMapContentType.NotInterestingEdge,data.First,data.Last);
            });
        }
        if(suppressed>0)C2HazardDecision?.Invoke($"suppressed repeated parallel floor seam visual cells: {suppressed}");
    }

    internal void InsertPreparedInterestingEdges(IReadOnlyList<(Point2f A,Point2f B)> segments,uint frameTimestamp)
    {
        foreach(var segment in segments)
        {
            var data=new SourceMapData(MemoryMapContentType.InterestingEdge,frameTimestamp,frameTimestamp);
            Vec2[] polygon=[new(segment.A.X,segment.A.Y),new(segment.B.X,segment.B.Y)];
            InterestingEdgeInsertObserved?.Invoke(polygon,data);
            Tree.Insert(polygon,data,1);
            RememberC2Hazard?.Invoke(polygon,data);
            if(ReadC2Hazards is not null && (polygon[1]-polygon[0]).Length>=80)
                _c2SeamCandidates.Add((polygon[0],polygon[1],frameTimestamp));
        }
        if(ReadC2Hazards is not null && _c2SeamCandidates.Count>=3)C2SuppressParallelSeams(frameTimestamp);
    }
}
