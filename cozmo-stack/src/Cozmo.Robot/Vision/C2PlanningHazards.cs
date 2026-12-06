using Cozmo.Robot.Manipulation;

namespace Cozmo.Robot.Vision;

// Host-only change detection over the same eligible C2 overlay imported by the
// lattice. Geometry keys ignore per-frame timestamp refresh, not actual edits.
internal sealed record C2PlanningFootprint(string Key,Vec2[] Polygon,bool VisualEdge,bool Hard)
{
    private static readonly double Padding = Math.Sqrt(Math.Pow(Math.Abs(LatticeEnvironment.RobotBackMm)+LatticeEnvironment.RobotPaddingMm,2)+
        Math.Pow(LatticeEnvironment.RobotHalfWidthMm+LatticeEnvironment.RobotPaddingMm,2))+LatticeEnvironment.ObstaclePaddingMm;
    internal bool Near(Vec2 point) => Touches(point,point);
    private bool Touches(Vec2 from,Vec2 to)
    {
        double minX=Polygon.Min(v=>v.X)-Padding,maxX=Polygon.Max(v=>v.X)+Padding;
        double minY=Polygon.Min(v=>v.Y)-Padding,maxY=Polygon.Max(v=>v.Y)+Padding;
        return MemoryMap.SegmentTouchesPolygon(from,to,[new(minX,minY),new(maxX,minY),new(maxX,maxY),new(minX,maxY)]);
    }
    internal bool Along(PathSegment segment)
    {
        // Geometry from PathSegment GetStartPoint/GetEndPose 0x0085BF5C.
        var g=NativePlanDependencies.Describe(segment);
        var start=new Vec2(g.Start.X,g.Start.Y);var end=new Vec2(g.End.X,g.End.Y);
        if(g.Kind!=2)return Touches(start,end);
        // Each arc chord is no longer than one native quad-tree cell (10 mm,
        // 0x00685000); the padded corridor is intentionally conservative.
        int count=Math.Max(1,(int)Math.Ceiling(g.Length/MemoryMap.ContentPrecisionMm));
        Vec2 previous=start;
        for(int i=1;i<=count;i++)
        {
            double a=g.StartRad+g.Raw14*(double)i/count;
            var next=new Vec2(g.CenterX+g.Radius*Math.Cos(a),g.CenterY+g.Radius*Math.Sin(a));
            if(Touches(previous,next))return true;previous=next;
        }
        return false;
    }
    internal static C2PlanningFootprint[] Capture(MemoryMap map)
    {
        var list=new List<C2PlanningFootprint>();
        foreach(var hazard in map.PlanningHazards())
        {
            if(hazard.CurrentPolygon is not {Length:>=2} polygon)continue;
            bool edge=C2RoomMap.IsVisualEdge(hazard.Type);
            // Quantize only verified soft visual jitter to one source map cell; hard
            // cliffs, unverified visual edges and other obstacles keep exact vertices.
            string vertices=string.Join(";",polygon.Select(v=>(X:edge&&hazard.Crossable?Math.Round(v.X/MemoryMap.ContentPrecisionMm):v.X,
                Y:edge&&hazard.Crossable?Math.Round(v.Y/MemoryMap.ContentPrecisionMm):v.Y)).OrderBy(v=>v.X).ThenBy(v=>v.Y)
                .Select(v=>FormattableString.Invariant($"{v.X:R},{v.Y:R}")));
            list.Add(new($"hazard:{hazard.Type}:{hazard.ObjectId}:{hazard.Crossable}:{vertices}",polygon,edge,hazard.Type==MemoryMapContentType.Cliff||(edge&&!hazard.Crossable)));
        }
        foreach(var zone in map.ReadC2KeepOutZones?.Invoke()??[])
            list.Add(new(FormattableString.Invariant($"zone:{zone.PlaceId}:{zone.Center.X:R},{zone.Center.Y:R},{zone.RadiusMm:R}"),zone.Polygon(),false,true));
        return list.DistinctBy(item=>item.Key).ToArray();
    }
    internal static bool ChangedAlong(C2PlanningFootprint[] previous,C2PlanningFootprint[] current,
        IReadOnlyList<PathSegment> path,int first,Vec2 robot)
    {
        var old=previous.Select(h=>h.Key).ToHashSet();var now=current.Select(h=>h.Key).ToHashSet();
        var changed=current.Where(h=>!old.Contains(h.Key)).Concat(previous.Where(h=>!h.VisualEdge&&!now.Contains(h.Key)));
        // Only verified visual seams stay soft. Newly observed unverified edges
        // invalidate the remaining path before any further segment is sent.
        return changed.Any(h=>(!h.VisualEdge||h.Hard) && path.Skip(Math.Max(0,first)).Any(h.Along));
    }
}
