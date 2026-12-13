using Cozmo.Transport;
using System.Globalization;
using Cozmo.Robot.Manipulation;
namespace Cozmo.Robot.Vision;

// fidelity: M13-030, M11-045, M11-089
internal class SourceMapData(MemoryMapContentType type, uint first, uint last)
{
    internal MemoryMapContentType Type = type;
    internal uint First = first, Last = last;
    internal virtual SourceMapData Clone() => new(Type, First, Last);
    // fidelity: M11-079 — base vt+0xC at 0x00680758..0x00680764; derived payload equality is separate.
    internal virtual bool Same(SourceMapData? other)
    {
        if (other is null)
        {
            StackDiagnostics.Write("M1-034 / M11-079: skip base data equality null RHS read at 0x0068075C; prior data retained");
            return false;
        }
        return Type == other.Type;
    }
}
// fidelity: M11-074, M14-007 -- 0x00684A38/0x00684A8C/0x00684AE8.
internal sealed class ObservableMapData : SourceMapData
{
    internal readonly uint ObjectId;
    internal readonly P2f[] Polygon;
    internal ObservableMapData(uint objectId,P2f[] polygon,uint timestamp)
        :base(MemoryMapContentType.ObstacleObservable,timestamp,timestamp)
    {ObjectId=objectId;Polygon=polygon.ToArray();}
    internal override SourceMapData Clone()=>new ObservableMapData(ObjectId,Polygon,First){Type=Type,Last=Last};
    internal override bool Same(SourceMapData? other)
    {
        if(other is null||other.Type!=Type)return false;
        if(other is ObservableMapData observable)return ObjectId==observable.ObjectId;
        StackDiagnostics.Write("M1-034 M11-074 skip forged type-3 equality layout read at 0x00684AFA; prior data retained");
        return false;
    }
}
// M13-030: ctor 0x00684B54, clone 0x00684B7C, equality 0x00684BAC.
internal sealed class ProxObstacleMapData(Vec2 direction, uint timestamp)
    : SourceMapData(MemoryMapContentType.ObstacleProx, timestamp, timestamp)
{
    internal Vec2 Direction { get; } = new((float)direction.X, (float)direction.Y);

    internal override SourceMapData Clone() => new ProxObstacleMapData(Direction, First) { Type = Type, Last = Last };

    internal override bool Same(SourceMapData? other)
    {
        if (other is not ProxObstacleMapData prox || prox.Type != Type) return false;
        float tolerance = BitConverter.UInt32BitsToSingle(0x35A00000);
        return MathF.Abs((float)Direction.X - (float)prox.Direction.X) < tolerance
            && MathF.Abs((float)Direction.Y - (float)prox.Direction.Y) < tolerance;
    }
}

internal sealed class CliffMapData(Vec2 normal, uint timestamp) : SourceMapData(MemoryMapContentType.Cliff, timestamp, timestamp)
{
    internal Vec2 Normal = new((float)normal.X, (float)normal.Y);
    internal override SourceMapData Clone() => new CliffMapData(Normal, First) { Type = Type, Last = Last };
    internal override bool Same(SourceMapData? other)
    {
        if (other is not CliffMapData cliff || cliff.Type != Type) return false;
        float tol = BitConverter.UInt32BitsToSingle(0x35A00000);
        return MathF.Abs((float)Normal.X-(float)cliff.Normal.X) < tol && MathF.Abs((float)Normal.Y-(float)cliff.Normal.Y) < tol;
    }
}
internal sealed class SourceNodeContent
{
    internal SourceMapData Data;
    internal SourceNodeContent(SourceMapData data) :this(data,true) { } // native constructor vt+8
    private SourceNodeContent(SourceMapData data,bool clone) { Data=clone?data.Clone():data; }
    internal static SourceNodeContent FromShared(SourceMapData data)=>new(data,false); // Transform's shared-pointer overload
    internal bool Same(SourceNodeContent other) => Data.Type == other.Data.Type && (ReferenceEquals(Data, other.Data) || Data.Same(other.Data));
}

// fidelity: M11-045 — checked P bookkeeping, including native parent's retained subdivision credit.
internal sealed partial class SourceQuadProcessor
{
    internal double ExploredArea, EdgeArea;
    internal readonly Dictionary<MemoryMapContentType, List<SourceQuadNode>> TypeSets = new();
    internal int BorderGeneration;
    private static double Area(SourceQuadNode n) { float m = n.Side * BitConverter.UInt32BitsToSingle(0x3A83126F); return m*m; }
    private void Erase(SourceQuadNode n, MemoryMapContentType t) { if (((1 << (int)t) & 0x7C8) != 0 && TypeSets.TryGetValue(t, out var set)) set.Remove(n); }
    internal void Changed(SourceQuadNode n, MemoryMapContentType old, bool oldNoArea)
    {
        var type = n.Content.Data.Type; bool noArea = type == 0 || n.Children.Count != 0;
        double area = Area(n);
        if (oldNoArea && !noArea) ExploredArea += area;
        else if (!oldNoArea && noArea) ExploredArea -= area;
        if (old == MemoryMapContentType.InterestingEdge && type != old) EdgeArea -= area;
        if (type == MemoryMapContentType.InterestingEdge && old != type) EdgeArea += area;
        Erase(n, old);
        if (((1 << (int)type) & 0x7C8) != 0)
        {
            if (!TypeSets.TryGetValue(type, out var set)) TypeSets[type] = set = new();
            if(!set.Contains(n))set.Add(n);
        }
        InvalidateBorders();
    }
    internal void Destroyed(SourceQuadNode n)
    {
        var type = n.Content.Data.Type;
        if (n.Children.Count == 0 && type != 0) ExploredArea -= Area(n);
        if (type == MemoryMapContentType.InterestingEdge) EdgeArea -= Area(n);
        Erase(n, type); InvalidateBorders();
    }
}

// fidelity: M11-047 -- OV11 a-g; approved seed insertion order, not pointer-hash order.
internal sealed class SourceBorderWaypoint(SourceQuadNode from,SourceQuadNode to,int direction)
{
    internal readonly SourceQuadNode From=from,To=to;
    internal readonly int Direction=direction;
    internal bool End,Start;
}
internal sealed class SourceBorderCombination
{
    internal bool Dirty=true;
    internal readonly List<SourceBorderWaypoint> Waypoints=new();
}
internal sealed partial class SourceQuadProcessor
{
    internal readonly SortedDictionary<ulong,SourceBorderCombination> Borders=new();
    internal SourceBorderCombination? ActiveBorder;
    internal bool BorderWalkStarted;
    internal void InvalidateBorders()
    {
        BorderGeneration++;
        foreach(var entry in Borders.Values){entry.Dirty=true;entry.Waypoints.Clear();}
    }
    private sealed class BorderFault(string address) : Exception(address);
    private sealed class CheckedDirection
    {
        internal bool[] Bits=Array.Empty<bool>();
        internal int Remaining=-1;
        internal void Init(int count){if(Bits.Length==0){Bits=new bool[count];Remaining=count;}}
        internal bool Mark(int i)
        {
            if((uint)i>=(uint)Bits.Length)throw new BorderFault("0x0068AF10 reverse contact/index");
            if(Bits[i])return false;Bits[i]=true;Remaining--;return true;
        }
    }
    private static readonly byte[] NeighborTable={2,0,1,1,2,1,1,0,3,0,0,0,3,1,0,1,0,1,3,1,0,0,3,0,1,1,2,0,1,0,2,1};
    private static SourceQuadNode? SingleNeighbor(SourceQuadNode node,int d)
    {
        if((uint)d>3)throw new BorderFault("0x00688190 direction");
        if(node.Parent is not {} parent)return null; // native root quadrant 4
        int q=parent.Children.IndexOf(node);
        if((uint)q>3)throw new BorderFault("0x006881E4 parent/quadrant");
        int child=NeighborTable[q*8+d*2];
        if(NeighborTable[q*8+d*2+1]!=0)return parent.Children.Count==0?null:parent.Children[child];
        var neighbor=SingleNeighbor(parent,d);
        return neighbor is {Children.Count:>0}?neighbor.Children[child]??neighbor:neighbor;
    }
    private static void Descendants(SourceQuadNode node,int d,bool clock,List<SourceQuadNode> result)
    {
        if(node.Children.Count==0){result.Add(node);return;}
        var pair=d switch {0=>(0,1),1=>(1,3),2=>(3,2),3=>(2,0),_=>throw new BorderFault("0x00688190 direction")};
        if(clock)pair=(pair.Item2,pair.Item1);
        foreach(int i in new[]{pair.Item1,pair.Item2})
            Descendants(node.Children[i]??throw new BorderFault("0x00688190 null child"),d,clock,result);
    }
    internal static List<SourceQuadNode> SmallestNeighbors(SourceQuadNode node,int d)
    {
        var result=new List<SourceQuadNode>();
        if(SingleNeighbor(node,d) is {} next)Descendants(next,(d+2)%4,true,result);
        return result;
    }
    internal SourceBorderCombination RefreshBorders(MemoryMapContentType seedType,uint flags)
    {
        ulong key=((ulong)(uint)seedType<<32)|flags;
        if(!Borders.TryGetValue(key,out var combination))Borders.Add(key,combination=new());
        if(!combination.Dirty)return combination;
        if(!TypeSets.TryGetValue(seedType,out var seeds))TypeSets.Add(seedType,seeds=new());
        var output=new List<SourceBorderWaypoint>();
        var checkedNodes=new Dictionary<SourceQuadNode,CheckedDirection[]>();
        int marks=0;
        CheckedDirection[] Info(SourceQuadNode n)
        {
            if(!checkedNodes.TryGetValue(n,out var value))checkedNodes.Add(n,value=Enumerable.Range(0,4).Select(_=>new CheckedDirection()).ToArray());
            return value;
        }
        List<SourceQuadNode> Side(SourceQuadNode n,int d)
        {var side=SmallestNeighbors(n,d);Info(n)[d].Init(side.Count);return side;}
        void Mark(SourceQuadNode n,int d,int i){if(Info(n)[d].Mark(i))marks++;}
        MemoryMapContentType Type(SourceQuadNode n)=>n.Content?.Data?.Type??throw new BorderFault("0x0068AD2C/0x0068AE4C/0x0068AE62/0x0068AF30 null content");
        bool Masked(SourceQuadNode n)=>(flags&(1u<<(int)Type(n)))!=0;
        void Finish(){if(output.Count!=0)output[^1].End=true;}
        ActiveBorder=combination;BorderWalkStarted=true;
        try
        {
            foreach(var seed in seeds)
            while(Info(seed).Any(x=>x.Remaining!=0))
            {
                int direction=0,index=0;List<SourceQuadNode> side=new();bool found=false;
                for(;direction<4 && !found;direction++)
                {
                    if(Info(seed)[direction].Remaining==0)continue;
                    side=Side(seed,direction);
                    for(index=0;index<side.Count;index++)
                    {
                        if(Info(seed)[direction].Bits[index])continue;
                        Mark(seed,direction,index); // mark BEFORE type test, no same-type check
                        if(Masked(side[index])){found=true;break;}
                    }
                }
                if(!found)continue;
                direction--;
                output.Add(new(seed,side[index],direction){Start=true});index++;
                var current=seed;
                // M1-034: detect an actual repeated unchanged traversal state, never an arbitrary step limit.
                var visited=new HashSet<(SourceQuadNode,int,int,int,int,bool)>();
                while(true)
                {
                    if(!visited.Add((current,direction,index,marks,output.Count,output.Count!=0&&output[^1].End)))
                        throw new BorderFault("0x0068ADC4..0x0068B03A non-progressing walk");
                    if(index>=side.Count){direction=(direction+1)&3;side=Side(current,direction);index=0;continue;}
                    var next=side[index];
                    if(Type(next)==seedType)
                    {
                        direction=(direction+2)%4;side=Side(next,direction);
                        index=side.FindIndex(n=>ReferenceEquals(n,current));
                        if(index<0)throw new BorderFault("0x0068AF10 reverse contact missing");
                        Mark(next,direction,index);current=next;index++;continue;
                    }
                    bool stop=false;
                    if(Masked(next))
                    {
                        if(Info(current)[direction].Bits[index])
                        {
                            if(output.Count!=0&&!output[^1].End)output.Add(new(current,next,direction));
                            Finish();stop=true;
                        }
                        else output.Add(new(current,next,direction));
                    }
                    else Finish();
                    Mark(current,direction,index);
                    if(stop)break;index++;
                }
            }
            combination.Waypoints.Clear();combination.Waypoints.AddRange(output);combination.Dirty=false;
        }
        catch(BorderFault error)
        {StackDiagnostics.Write("M1-034 M11-047 skip border refresh at "+error.Message+"; prior map/cache retained");}
        finally{ActiveBorder=null;}
        return combination;
    }
}

// fidelity: M11-045, M13-030
internal sealed class SourceQuadNode(float x, float y, float z, float side, byte depth)
{
    internal float X = x, Y = y, Z = z, Side = side;
    internal SourceQuadBounds Bounds = new(x, y, side);
    internal byte Depth = depth;
    internal SourceQuadNode? Parent;
    internal List<SourceQuadNode?> Children = new();
    internal SourceNodeContent Content = new(new SourceMapData(MemoryMapContentType.Unknown, 0, 0));
    internal void ForceSet(SourceNodeContent content, SourceQuadProcessor proc)
    {
        var old = Content.Data.Type; bool oldNoArea = old == 0 || Children.Count != 0;
        Content = content.Data.Type == MemoryMapContentType.ObstacleChargerRemoved
            ? new SourceNodeContent(new SourceMapData(MemoryMapContentType.ClearOfObstacle, content.Data.Last, content.Data.Last)) : content;
        if (old != Content.Data.Type) proc.Changed(this, old, oldNoArea);
    }
    internal void Subdivide(SourceQuadProcessor proc)
    {
        float q = Side*.25f, s = Side*.5f;
        foreach (var (dx,dy) in new[] { (q,q),(q,-q),(-q,q),(-q,-q) })
        {
            var child = new SourceQuadNode(X+dx,Y+dy,Z,s,unchecked((byte)(Depth-1))) { Parent = this };
            Children.Add(child); child.ForceSet(Content, proc);
        }
        uint ts = Content.Data.Last;
        ForceSet(new SourceNodeContent(new SourceMapData(MemoryMapContentType.Unknown, ts, ts)), proc);
    }
    internal void ClearDescendants(SourceQuadProcessor proc)
    {
        foreach (var child in Children) { child!.ClearDescendants(proc); proc.Destroyed(child); }
        while (Children.Count != 0) Children.RemoveAt(Children.Count-1); // callback pass precedes reverse free pass
    }
    internal void DestroyNodes(SourceQuadProcessor proc)
        =>DestroyNodes(Children,proc);
    internal static void DestroyNodes(List<SourceQuadNode?> nodes,SourceQuadProcessor proc)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var child = nodes[i]!; child.DestroyNodes(proc); proc.Destroyed(child); nodes[i] = null;
        } // vectors stay full of nulls, unlike ClearDescendants
    }
    internal void SwapChildrenAndContent(SourceQuadNode other, SourceQuadProcessor proc)
    {
        (Children,other.Children) = (other.Children,Children);
        foreach (var c in Children) c!.Parent = this;
        foreach (var c in other.Children) c!.Parent = other;
        var old = Content; ForceSet(other.Content, proc); other.ForceSet(old, proc);
    }
    internal void TryAutoMerge(SourceQuadProcessor proc)
    {
        if (Children.Count == 0 || Children.Any(c => c!.Children.Count != 0)) return;
        uint first = Children[^1]!.Content.Data.First, last = Children[^1]!.Content.Data.Last;
        bool equal = true;
        for (int i = 0; i < Children.Count-1; i++)
        {
            first = (uint)Math.Min((double)first, Children[i]!.Content.Data.First);
            last = (uint)Math.Max((double)last, Children[i]!.Content.Data.Last);
            equal &= Children[i]!.Content.Same(Children[i+1]!.Content);
        }
        if (!equal) return;
        var content = Children[0]!.Content;
        content.Data.First = first; content.Data.Last = last; // modifies shared child[0], not a new copy
        ClearDescendants(proc); ForceSet(content, proc);
    }
    internal bool CanOverride(SourceNodeContent incoming, int overlap)
    {
        int old = (int)Content.Data.Type, next = (int)incoming.Data.Type;
        if (next == 8) return true;
        if (old == 8) return next == 2 && overlap == 2;
        return next switch
        {
            10 => old == 9,
            9 => old is 0 or 1 or 2 or 5 or 6 or 9,
            1 => old is 0 or 1 or 5 or 6 || overlap == 2 && old is 3 or 4 or 7 or 9 or 10,
            5 => old == 4,
            _ => true,
        };
    }
    private bool CanOverrideAll(SourceNodeContent incoming, int overlap) => overlap == 2 && CanOverride(incoming, overlap) && Children.All(c => c!.CanOverrideAll(incoming, overlap));
    // fidelity: M11-074 -- 0x006884FC..0x00688754, physical children before own data.
    internal void FindIf(SourceFastPolygon polygon, Func<SourceMapData,int> predicate, List<SourceMapData> output)
    {
        if(polygon.GetOverlapType(this)==0)return;
        foreach(var child in Children)child!.FindIf(polygon,predicate,output);
        if(Content?.Data is not {} data || predicate(data)!=1)return;
        // The callback can replace the shared data; native reloads it after the call.
        var found=Content.Data;
        if(!output.Any(existing=>ReferenceEquals(existing,found)))output.Add(found);
    }
    // fidelity: M11-046 -- 0x00688378..0x00688474, children/merge precede own callback.
    internal bool TransformContent(SourceQuadTree tree,SourceFastPolygon polygon,Func<SourceMapData,SourceMapData> callback)
    {
        if(polygon.GetOverlapType(this)==0)return false;
        if(Children.Count!=0)
        {
            foreach(var child in Children)child!.TransformContent(tree,polygon,callback); // child results ignored
            TryAutoMerge(tree.Processor);
        }
        if(Content?.Data is not {} own)return false;
        var replacement=callback(own);
        if(replacement is null)
        {
            StackDiagnostics.Write("M1-034 M11-046 skip null Transform result equality read at 0x0068C4C4; prior cell retained");
            return false;
        }
        var result=SourceNodeContent.FromShared(replacement);
        if(Content.Same(result)||Children.Count!=0)return false;
        ForceSet(result,tree.Processor);return true;
    }
    internal bool InsertRecursive(SourceNodeContent incoming, SourceQuadTree tree, SourceFastPolygon polygon)
    {
        if (ReferenceEquals(Content.Data,incoming.Data)) return false;
        var saved = Content;
        int overlap = tree.OverlapForTest is { } substitute
            ? substitute(this, polygon.Points.Select(p => new Vec2(p.X, p.Y)).ToArray())
            : polygon.GetOverlapType(this);
        if (overlap == 0) return false;
        Content.Data.Last = incoming.Data.Last;
        if (Children.Count != 0 && CanOverrideAll(incoming,overlap)) { ClearDescendants(tree.Processor); ForceSet(incoming,tree.Processor); }
        else
        {
            if (overlap != 2 && Children.Count == 0 && Depth != 0) Subdivide(tree.Processor);
            bool changed = false;
            if (Children.Count != 0)
            {
                foreach (var child in Children) changed |= child!.InsertRecursive(incoming,tree,polygon);
                TryAutoMerge(tree.Processor);
            }
            else if (CanOverride(incoming,overlap)) ForceSet(incoming,tree.Processor); // result ignored
            return changed | !Content.Same(saved);
        }
        return !Content.Same(saved);
    }
}

// fidelity: M11-045, M13-030
internal sealed class SourceQuadTree
{
    private static readonly object MergeGate=new(); // serializes two-tree lock acquisition; normal writers take one geometry gate
    private readonly object _geometryGate = new();
    // fidelity: M11-079 -- MemoryMap vt+2C 0x00681734..0x0068176A -> GetBorders 0x006894E0, under the type-set lock.
    // Null: a walk fault skipped this refresh under M1-034 (RefreshBorders logged it); the caller appends nothing.
    internal List<Cozmo.Robot.Behavior.InterestingEdgeRegion>? CalculateBorders(MemoryMapContentType seed,uint flags)
    {
        lock(_geometryGate)
        {
            var combination=Processor.RefreshBorders(seed,flags);
            return combination.Dirty?null:SourceBorderRegions.Build(combination.Waypoints);
        }
    }
    // fidelity: M11-092 -- vt+0x20 0x006816F2, the f64 at map+0x48.
    // 0x006816E8 reads the cached f64 at processor+0x30; do not sum leaves again.
    internal double ExploredRegionAreaM2 { get { lock(_geometryGate)return Processor.ExploredArea; } }
    internal double InterestingEdgeAreaM2 { get { lock(_geometryGate)return Processor.EdgeArea; } }
    internal bool HasContentType(MemoryMapContentType type)
    {
        lock(_geometryGate)return Processor.TypeSets.TryGetValue(type,out var nodes)&&nodes.Count!=0;
    }
    // Host observation of the same leaves as AddQuadsToSendDebugViz 0x00687B80..0x00687BEA.
    // Bounds come from the existing native geometry (MakeQuadXY 0x00686AFC, padding 0).
    internal (SourceQuadBounds Bounds, MemoryMapCell[] Cells) CaptureCells(double x, double y, double radius)
    {
        lock (_geometryGate)
        {
            var cells = new List<MemoryMapCell>();
            void Visit(SourceQuadNode node)
            {
                var bounds = node.Bounds;
                if (bounds.MinX > x + radius || bounds.MaxX < x - radius ||
                    bounds.MinY > y + radius || bounds.MaxY < y - radius) return;
                if (node.Children.Count == 0)
                    cells.Add(new(node.Content.Data.Type, bounds));
                else
                    foreach (var child in node.Children) Visit(child!);
            }
            Visit(Root);
            return (Root.Bounds, cells.ToArray());
        }
    }

    // C2:explore-roam host read of the stock cliff records (AddCliff, Sensors SC5): one entry per cliff data
    // object, at the mean centre of its leaves, with the stored cliff normal. Vector's RejectIfWouldCrossCliff
    // reads each cliff's pose and direction the same way (robotPointSamplerHelper.cpp UpdateCliffs).
    internal (Vec2 Centre, Vec2 Normal)[] CaptureCliffs(double x, double y, double radius)
    {
        lock (_geometryGate)
        {
            var found = new Dictionary<CliffMapData, (double X, double Y, int N)>(ReferenceEqualityComparer.Instance);
            void Visit(SourceQuadNode node)
            {
                var b = node.Bounds;
                if (b.MinX > x + radius || b.MaxX < x - radius || b.MinY > y + radius || b.MaxY < y - radius) return;
                if (node.Children.Count == 0)
                {
                    if (node.Content.Data is CliffMapData cliff)
                    {
                        var c = found.GetValueOrDefault(cliff);
                        found[cliff] = (c.X + (b.MinX + b.MaxX) * .5, c.Y + (b.MinY + b.MaxY) * .5, c.N + 1);
                    }
                }
                else foreach (var child in node.Children) Visit(child!);
            }
            Visit(Root);
            return found.Select(kv => (new Vec2(kv.Value.X / kv.Value.N, kv.Value.Y / kv.Value.N), kv.Key.Normal)).ToArray();
        }
    }

    // Host diagnostic of the native leaf timestamp beside its actual bounds.
    internal (MemoryMapContentType Type, SourceQuadBounds Bounds, uint Last)[] CaptureTimedCells(double x,double y,double radius)
    {
        lock(_geometryGate)
        {
            var cells=new List<(MemoryMapContentType,SourceQuadBounds,uint)>();
            void Visit(SourceQuadNode node)
            {
                var b=node.Bounds;
                if(b.MinX>x+radius || b.MaxX<x-radius || b.MinY>y+radius || b.MaxY<y-radius)return;
                if(node.Children.Count==0)cells.Add((node.Content.Data.Type,b,node.Content.Data.Last));
                else foreach(var child in node.Children)Visit(child!);
            }
            Visit(Root);
            return cells.ToArray();
        }
    }

    // Host observation only. Take the same gate as Insert/ray and return detached counts.
    internal IReadOnlyDictionary<MemoryMapContentType,int> ContentCounts()
    {
        lock(_geometryGate)
        {
            var counts=new Dictionary<MemoryMapContentType,int>();
            void Visit(SourceQuadNode node)
            {
                if(node.Children.Count!=0){foreach(var child in node.Children)Visit(child!);return;}
                var type=node.Content.Data.Type;
                counts[type]=counts.GetValueOrDefault(type)+1;
            }
            Visit(Root);
            return new System.Collections.ObjectModel.ReadOnlyDictionary<MemoryMapContentType,int>(counts);
        }
    }
    internal readonly SourceQuadProcessor Processor = new();
    internal readonly SourceQuadNode Root;
    internal SourceQuadTree(uint robotTimestamp = 0)
    {
        Root = new(0,0,1,160,4) // 0x00684C28..48, with caller-supplied initial content.
        { Content = new(new SourceMapData(MemoryMapContentType.Unknown,robotTimestamp,robotTimestamp)) };
    }
    internal SourceLogSink? SourceLog;
    internal Action<string>? Missing;
    internal Func<SourceQuadNode,Vec2[],int>? OverlapForTest;
    internal bool Dirty;
    internal void Insert(Vec2[] polygon, SourceMapData data, int maxShifts)
    {
        LogCallbackDeferral.RunGated(_geometryGate,()=>InsertCore(polygon,data,maxShifts));
    }
    private void InsertCore(Vec2[] polygon, SourceMapData data, int maxShifts)
    {
        // MemoryMap::Insert constructs FastPolygon before the tree's NaN/containment gate.
        var native = new SourceFastPolygon(polygon);
        if (!native.Valid && OverlapForTest is null) return;
        bool nan = false;
        foreach (var p in polygon) { nan |= float.IsNaN((float)p.X); nan |= float.IsNaN((float)p.Y); }
        if (nan)
        {
            SourceLog?.Invoke(EngineLogLevel.Error,null,"QuadTree.Insert.NaNPoly","Poly is not valid, at least one coordinate is NaN.");
            EngineErrorState.StoreAndMaybeBreak();
            Missing?.Invoke("MISSING: M11-045 sDumpCallstack(QuadTree::Insert) 0x006850A6 host native callstack unavailable");
            return;
        }
        if (!Contains(native))
        {
            if (data.Type == MemoryMapContentType.ObstacleChargerRemoved)
                SourceLog?.Invoke(EngineLogLevel.Warning,null,"QuadTree.Insert.RemovalPolyNotContained","Poly is not fully contained in root, removal does not cause expansion.");
            else ExpandCore(native,maxShifts);
        }
        Dirty |= Root.InsertRecursive(new SourceNodeContent(data),this,native);
    }
    // fidelity: M11-074 -- 0x0068A5F8..0x0068A7D2; same root geometry as whole-map Transform.
    internal void FindContentIf(Func<SourceMapData,int> predicate,List<SourceMapData> output)
    {
        lock(_geometryGate)
        {
            if(Root is not {} root)return;
            float h=root.Side*.5f+0f;
            var quad=new[]{new P2f(root.X+h,root.Y+h),new P2f(root.X-h,root.Y+h),
                new P2f(root.X+h,root.Y-h),new P2f(root.X-h,root.Y-h)};
            var polygon=PolygonF.ImportQuad2d(quad);
            root.FindIf(new SourceFastPolygon(polygon.Select(p=>new Vec2(p.X,p.Y))),predicate,output);
        }
    }
    // fidelity: M11-046 -- whole-map overload 0x0068140C -> 0x0068A414.
    internal void TransformContent(Func<SourceMapData,SourceMapData> callback)
    {
        LogCallbackDeferral.RunGated(_geometryGate,()=>
        {
            if(Root is not {} root)return;
            float h=root.Side*.5f+0f; // MakeQuadXY padding zero; keep independent f32 operations
            var quad=new[]{new P2f(root.X+h,root.Y+h),new P2f(root.X-h,root.Y+h),
                new P2f(root.X+h,root.Y-h),new P2f(root.X-h,root.Y-h)};
            var polygon=PolygonF.ImportQuad2d(quad);
            root.TransformContent(this,new SourceFastPolygon(polygon.Select(p=>new Vec2(p.X,p.Y))),callback);
            // The whole-map wrapper does not write Dirty or OR any return into it.
        });
    }
    // fidelity: M11-092, M11-046 -- polygon overload vt+0x14 0x0068147C -> 0x006814F4; no dirty write in the wrapper.
    internal void TransformPolygonContent(Vec2[] polygon,Func<SourceMapData,SourceMapData> callback)
    {
        var fast=new SourceFastPolygon(polygon);
        LogCallbackDeferral.RunGated(_geometryGate,()=>Root.TransformContent(this,fast,callback));
    }
    // fidelity: M11-047 -- 0x00689FAC..0x0068A2D6, snapshot before direct node inserts.
    internal int FillBorder(MemoryMapContentType seed,uint flags,SourceMapData data)
    {
        long start=System.Diagnostics.Stopwatch.GetTimestamp();
        int count=0;
        LogCallbackDeferral.RunGated(_geometryGate,()=>
        {
            var combination=Processor.RefreshBorders(seed,flags);
            if(combination.Dirty)return; // M1-034 failed refresh cannot publish a partial fill
            var seen=new HashSet<SourceQuadNode>();var points=new List<Vec2>();
            foreach(var waypoint in combination.Waypoints)
                if(seen.Add(waypoint.From))points.Add(new(waypoint.From.X,waypoint.From.Y));
            foreach(var point in points)
            {
                var root=Root; // reload for every saved centre; Insert result intentionally ignored
                root.InsertRecursive(new SourceNodeContent(data),this,new SourceFastPolygon(new[]{point}));
                count++;
            }
            Dirty=true; // FillBorderInternal's map+8 write, even with no points
        });
        RecordBorderTiming(start);
        return count;
    }
    // Static Profiler timer (OV11 row22); reuse the existing PrintTimerData owner.
    private static readonly object FillProfilerGate=new();
    private static readonly LifetimeProfiler FillProfiler=new();
    private static readonly LifetimeProfiler.Timer FillTimer=FillProfiler.CreateTimer("QuadTreeProcessor.FillBorder");
    private static long LastFillPrint=System.Diagnostics.Stopwatch.GetTimestamp();
    private void RecordBorderTiming(long start)
    {
        long elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks/TimeSpan.TicksPerMillisecond;
        string? message=null;
        lock(FillProfilerGate)
        {
            FillTimer.Total=unchecked(FillTimer.Total+elapsed);FillTimer.Calls=unchecked(FillTimer.Calls+1);
            long now=System.Diagnostics.Stopwatch.GetTimestamp();
            if(System.Diagnostics.Stopwatch.GetElapsedTime(LastFillPrint,now).Ticks/TimeSpan.TicksPerMillisecond>5000)
            {
                LastFillPrint=now;
                FillProfiler.SourceLog=(_,_,_,text)=>message=text;
                FillProfiler.Print(FillTimer);
            }
        }
        if(message is not null)SourceLog?.Invoke(EngineLogLevel.Info,"Profiler","Profiler",message);
    }
    // 0x006876D8..0x00687A38: five ForceSets precede doubling/level and ResetBoundingBox.
    internal bool UpgradeRootLevel(Vec2 direction, byte limit)
    {
        bool result=false;
        LogCallbackDeferral.RunGated(_geometryGate,()=>result=UpgradeRootLevelCore(direction,limit));
        return result;
    }
    private bool UpgradeRootLevelCore(Vec2 direction,byte limit)
    {
        if (Root.Depth == 255 || Root.Depth >= limit) return false;
        var oldChildren=Root.Children;Root.Children=new();
        var oldContent=Root.Content;uint timestamp=oldContent.Data.Last;
        float side=Root.Side,hp=side*.5f,hn=side*-.5f;
        float negativeEpsilon=BitConverter.UInt32BitsToSingle(0xB727C5AC);
        bool px=(float)direction.X>=negativeEpsilon,py=(float)direction.Y>=negativeEpsilon;
        Root.X=Root.X+(px?hp:hn);Root.Y=(py?hp:hn)+Root.Y;
        CreateChildren(side,Root.Depth,timestamp);
        int recipient=(px?2:0)+(py?1:0);
        var unknown=new SourceNodeContent(new SourceMapData(MemoryMapContentType.Unknown,timestamp,timestamp));
        for(int i=0;i<4;i++)if(i!=recipient)Root.Children[i]!.ForceSet(unknown,Processor);
        var kept=Root.Children[recipient]!;
        foreach(var child in oldChildren)child!.Parent=kept;
        kept.Children=oldChildren;kept.ForceSet(oldContent,Processor);Root.ForceSet(unknown,Processor);
        Root.Side=side+side;Root.Depth=unchecked((byte)(Root.Depth+1));ResetRootBounds();
        SourceLog?.Invoke(EngineLogLevel.Info,"QuadTree","QuadTree.UpdgradeRootLevel",
            string.Format(CultureInfo.InvariantCulture,"Root expanded to level {0}. Allowing {1:F2}m",Root.Depth,(double)(Root.Side*BitConverter.UInt32BitsToSingle(0x3A83126F))));
        return true;
    }
    private void ResetRootBounds()=>Root.Bounds=new(Root.X,Root.Y,Root.Side);
    private void CreateChildren(float side,byte level,uint timestamp)
    {
        float h=side*.5f;
        foreach(var (x,y) in new[]{(h,h),(h,-h),(-h,h),(-h,-h)})
            Root.Children.Add(new SourceQuadNode(Root.X+x,Root.Y+y,Root.Z,side,level)
            {Parent=Root,Content=new SourceNodeContent(new SourceMapData(MemoryMapContentType.Unknown,timestamp,timestamp))});
    }
    // 0x00686DF8..0x006873FE: keep root identity; only children/content are swapped.
    internal bool ShiftRoot(Vec2[] polygon)
    {
        bool result=false;
        var points=polygon.Select(p=>new P2f((float)p.X,(float)p.Y)).ToArray();
        LogCallbackDeferral.RunGated(_geometryGate,()=>result=ShiftRootCore(points));
        return result;
    }
    private bool ShiftRootCore(IReadOnlyList<P2f> polygon)
    {
        float h=Root.Side*.5f,e=BitConverter.UInt32BitsToSingle(0x3727C5AC);
        bool px=false,nx=false,py=false,ny=false;
        foreach(var p in polygon)
        {
            px=px || (h+Root.X)-e<=p.X;nx=nx || p.X<=(Root.X-h)+e;
            py=py || (h+Root.Y)-e<=p.Y;ny=ny || p.Y<=(Root.Y-h)+e;
        }
        if(px&&nx || py&&ny)
        {
            SourceLog?.Invoke(EngineLogLevel.Warning,null,px&&nx?"QuadTreeNode.ShiftRoot.CantShiftPMx":"QuadTreeNode.ShiftRoot.CantShiftPMy","Current root size can't accomodate given points");
            return false;
        }
        if(!(px||nx||py||ny))
        {
            SourceLog?.Invoke(EngineLogLevel.Error,null,"QuadTreeNode.ShiftRoot.AllPointsIn","We don't need to shift");
            EngineErrorState.StoreAndMaybeBreak();return false;
        }
        Root.X=(px?h:nx?-h:0f)+Root.X;Root.Y=(py?h:ny?-h:0f)+Root.Y;ResetRootBounds();
        if(Root.Children.Count!=0)
        {
            var old=Root.Children;Root.Children=new();
            uint timestamp=Root.Content.Data.Last;
            CreateChildren(h,unchecked((byte)(Root.Depth-1)),timestamp);
            var unknown=new SourceNodeContent(new SourceMapData(MemoryMapContentType.Unknown,timestamp,timestamp));
            // Q3b's ordered new-index operations: -1 = ForceSet Unknown, otherwise Swap with old[j].
            int[] moves=px?(py?[-1,-1,-1,0]:ny?[-1,-1,1,-1]:[-1,-1,0,1]):
                nx?(py?[-1,2,-1,-1]:ny?[3,-1,-1,-1]:[2,3,-1,-1]):
                py?[-1,0,-1,2]:[1,-1,3,-1];
            for(int i=0;i<4;i++)
                if(moves[i]<0)Root.Children[i]!.ForceSet(unknown,Processor);
                else Root.Children[i]!.SwapChildrenAndContent(old[moves[i]]!,Processor);
            SourceQuadNode.DestroyNodes(old,Processor);
        }
        SourceLog?.Invoke(EngineLogLevel.Info,"QuadTree","QuadTree.ShiftRoot",
            string.Format(CultureInfo.InvariantCulture,"Root level is still {0}, root shifted. Allowing {1:F2}m",Root.Depth,(double)(Root.Side*BitConverter.UInt32BitsToSingle(0x3A83126F))));
        return true;
    }
    private bool Contains(SourceFastPolygon polygon)
    {
        foreach (var p in polygon.Points)
            if (!Root.Bounds.Contains(p)) return false;
        return true;
    }
    // fidelity: M11-046 — 0x00689D80..0x00689DBA, 0x00689F0A..0x00689F98.
    internal bool HasCollisionRayWithTypes(Vec2 from, Vec2 to, uint mask)
    {
        var polygon = new SourceFastPolygon(new[] { from, to });
        lock (_geometryGate) return HasCollisionRay(Root,polygon,mask);
    }
    private static bool HasCollisionRay(SourceQuadNode node, SourceFastPolygon polygon, uint mask)
    {
        bool selected = (mask & (1u << (int)node.Content.Data.Type)) != 0;
        if (!selected && node.Children.Count == 0) return false;
        int overlap = polygon.GetOverlapType(node);
        if (selected) return overlap != 0;
        if (overlap == 0) return false;
        foreach (var child in node.Children)
            if (HasCollisionRay(child!,polygon,mask)) return true;
        return false;
    }
    // 0x00685200..0x00685438: growth first, then budgeted shifts, then caller's sole insertion.
    internal void Expand(Vec2[] polygon,int limit)
    {
        LogCallbackDeferral.RunGated(_geometryGate,()=>ExpandCore(new SourceFastPolygon(polygon),limit));
    }
    private void ExpandCore(SourceFastPolygon polygon,int limit)
    {
        var centroid=new Vec2(polygon.CenterX,polygon.CenterY);
        bool upgraded;
        do { upgraded = UpgradeRootLevelCore(new Vec2((float)centroid.X-Root.X,(float)centroid.Y-Root.Y),8); } while (upgraded && !Contains(polygon));
        for (int i = 0; !Contains(polygon) && i < limit; i++)ShiftRootCore(polygon.Points); // ignore return
        if (!Contains(polygon)) SourceLog?.Invoke(EngineLogLevel.Warning,null,"QuadTree.Expand.InsufficientExpansion",
            string.Format(CultureInfo.InvariantCulture,"Quad caused expansion, but expansion was not enough PolyCenter({0:F2}, {1:F2}), Root({2:F2},{3:F2}) with sideLen({4:F2}).",centroid.X,centroid.Y,Root.X,Root.Y,Root.Side));
        Dirty = true;
    }

    // 0x00685504..0x00685720. Pose2d, raw 3D budget, DFS leaves, then the normal Insert owner.
    internal void Merge(SourceQuadTree source,Pose3d transform)
    {
        LogCallbackDeferral.RunGated(MergeGate,()=>
            LogCallbackDeferral.RunGated(source._geometryGate,()=>
                LogCallbackDeferral.RunGated(_geometryGate,()=>MergeCore(source,transform))));
    }
    private void MergeCore(SourceQuadTree source,Pose3d transform)
    {
        var planar=new Pose2d(transform);
        var leaves=new List<SourceQuadNode>();
        void Collect(SourceQuadNode node)
        {
            if(node.Children.Count==0){leaves.Add(node);return;}
            foreach(var child in node.Children)Collect(child!);
        }
        Collect(source.Root);
        var centre=transform.Apply(new Vec3(source.Root.X,source.Root.Y,source.Root.Z));
        float x=(float)centre.X-Root.X,y=(float)centre.Y-Root.Y,z=(float)centre.Z-Root.Z;
        float squared=x*x;squared+=y*y;squared+=z*z;
        float distance=MathF.Sqrt(squared); // native vsqrt, with sqrtf retry only for NaN; same host sqrt result
        if(float.IsNaN(distance))distance=MathF.Sqrt(squared);
        float ceiling=MathF.Ceiling(distance/BitConverter.UInt32BitsToSingle(0x44A00000));
        int budget=Animation.AnimationScheduler.VcvtS32(ceiling); // existing ARM conversion owner
        foreach(var leaf in leaves)
        {
            if(leaf.Content.Data.Type==MemoryMapContentType.Unknown)continue;
            float h=leaf.Side*.5f+0f;
            Point2f[] corners=[new(leaf.X+h,leaf.Y+h),new(leaf.X-h,leaf.Y+h),new(leaf.X+h,leaf.Y-h),new(leaf.X-h,leaf.Y-h)];
            foreach(int i in new[]{0,2,1,3})corners[i]=planar.Transform.Apply(corners[i]);
            // Use the checked strict __sort4 owner. PolygonF's general OrderBy import is not the tie owner.
            var quad=ObjectFootprint.SortQuadrilateral(corners);
            var polygon=new[]{quad[0],quad[1],quad[3],quad[2]}.Select(p=>new Vec2(p.X,p.Y)).ToArray();
            Insert(polygon,leaf.Content.Data,budget); // cloning/override/stamp refresh remain in normal insertion
        }
    }
}

// fidelity: M13-032, M11-045
public sealed partial class MemoryMap
{
    internal void Merge(MemoryMap? source,Pose3d transform)
    {
        if(source is null)
        {StackDiagnostics.Write("M1-034 M13-032 skip null source map merge invalid read at 0x00688254; destination retained");return;}
        Tree.Merge(source.Tree,transform);
    }
}

// fidelity: M13-032, M13-031
internal sealed partial class SourceMapComponent
{
    internal readonly SortedDictionary<uint,MemoryMap> Maps = new();
    internal uint CurrentOrigin; // Unknown=0; constructor +38=1,+3C=-1,+40=0
    internal byte Enabled = 1;
    internal float BroadcastInterval = -1; // +0x3C, raw f32
    internal float BroadcastDeadline; // +0x40, raw f32
    internal SourceLogSink? SourceLog;
    internal Action<string>? Missing;
    internal Func<uint,Pose3d?>? OriginPose;
    internal MemoryMap? Current => Maps.GetValueOrDefault(CurrentOrigin); // null only while the host defers reconstruction/teardown.
    internal Func<uint>? ConstructionRobotTimestamp;
    internal Action<uint,MemoryMap>? ConfigureHazardMemory;
    private MemoryMap ConstructMemoryMap(uint origin)
    {
        uint timestamp = 0;
        if (ConstructionRobotTimestamp is {} clock) timestamp = clock();
        else Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M13-030 MemoryMap constructor 0x00681384 Robot+0x2C RobotState timestamp owner is unbound on this standalone map component; zero is a fixture fallback, not the native clock");
        var map = new MemoryMap(timestamp) { SourceLog = SourceLog, Missing = Missing };
        ConfigureHazardMemory?.Invoke(origin, map);
        return map;
    }
    internal void CreateLocalizedMemoryMap(uint origin, Func<uint,bool> zombie)
    {
        foreach (var id in Maps.Keys.ToArray())
        {
            bool dead = zombie(id);
            SourceLog?.Invoke(EngineLogLevel.Event,null,dead ? "MapComponent.memory_map.deleting_zombie_map" : "MapComponent.memory_map.keeping_alive_map",unchecked((int)origin).ToString(CultureInfo.InvariantCulture));
            if (dead) Maps.Remove(id);
        }
        if (origin == 0) return;
        var map = ConstructMemoryMap(origin);
        Maps.TryAdd(origin,map); CurrentOrigin = origin;
    }
    internal void UpdateMapOrigins(uint old, uint next, Action updateObjects)
    {
        var oldOrigin=OriginPose?.Invoke(old);var newOrigin=OriginPose?.Invoke(next);
        updateObjects();
        Maps.TryGetValue(old,out var oldMap);
        if (!Maps.ContainsKey(old)) Maps[old] = null!; // native operator[]
        if (!Maps.TryGetValue(next,out var newMap) || newMap is null)
        {
            SourceLog?.Invoke(EngineLogLevel.Error,null,"MapComponent.UpdateObjectOrigins.NullMapFound",$"Origin '{PoseOriginNames.NameOf(next)}' did not have a memory map. Creating empty");
            EngineErrorState.StoreAndMaybeBreak();
            newMap = ConstructMemoryMap(next);Maps[next]=newMap;
        }
        using var transform=new Pose3d();
        if(oldMap is null)newMap.Merge(null,transform); // policy skip never consumes the transform
        else if(oldOrigin is null || newOrigin is null)
            Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M13-032 UpdateMapOrigins origin-pose input 0x0067DE52/0x0067DE64 is unbound; merge skipped");
        else
        {
            _=oldOrigin.TryWithRespectTo(newOrigin,transform); // 0x0067DF72: Boolean deliberately not tested
            newMap.Merge(oldMap,transform);
        }
        CurrentOrigin = next; Maps.Remove(old);
    }
}
