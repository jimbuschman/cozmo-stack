using Cozmo.Protocol;

namespace Cozmo.Robot.Vision;

internal readonly record struct RoomOrigin(long Epoch, uint Id, Guid ArchiveId = default);
internal readonly record struct RoomPose(double XMm, double YMm, double HeadingRad)
{
    internal RoomPose Apply(RoomPose local)
    {
        double c = Math.Cos(HeadingRad), s = Math.Sin(HeadingRad);
        return new(XMm + c * local.XMm - s * local.YMm, YMm + s * local.XMm + c * local.YMm,
            Math.Atan2(Math.Sin(HeadingRad + local.HeadingRad), Math.Cos(HeadingRad + local.HeadingRad)));
    }

    internal RoomPose Inverse()
    {
        var rotation = new RoomPose(0, 0, -HeadingRad);
        return rotation.Apply(new(-XMm, -YMm, 0));
    }
}

// Native marker records retain the shipped identity. The optional external ID
// and label reserve host-only detector observations without manufacturing a
// native object ID. Confidence is a source indicator, not calibrated accuracy.
internal readonly record struct RoomObjectKey(uint NativeId,string? ExternalId=null);
internal sealed record RoomLandmark(uint WorldObjectId, ObjectType Type, uint FactoryId, RoomPose Pose, uint Timestamp,
    string Source="marker",double Confidence=1,DateTimeOffset? ObservedAt=null,string? ExternalId=null,string? Label=null,Guid SurfaceId=default)
{
    internal RoomObjectKey Key=>new(WorldObjectId,ExternalId);
    internal bool IsNativeMarker=>ExternalId is null&&Source=="marker"&&(CubeGeometry.IsCube(Type)||Type==ObjectType.Charger_Basic);
    internal bool Valid=>!string.IsNullOrWhiteSpace(Source)&&double.IsFinite(Confidence)&&Confidence is >=0 and <=1&&
        double.IsFinite(Pose.XMm)&&double.IsFinite(Pose.YMm)&&double.IsFinite(Pose.HeadingRad)&&
        (IsNativeMarker||WorldObjectId==0&&FactoryId==0&&Type==ObjectType.UnknownObject&&
            !string.IsNullOrWhiteSpace(ExternalId)&&ExternalId.Length<=128&&!string.IsNullOrWhiteSpace(Label)&&Label.Length<=128);
}
internal sealed record RoomLayer(RoomOrigin Origin, bool Anchored, RoomPose? ToCurrent, DateTimeOffset? RejoinedAt,
    RoomLandmark[] Landmarks,bool HintAnchored=false,bool Verified=false,bool TwoLandmarks=false);

// Our C2 overlay records accepted observations at 0x00621146..0x006211DC.
// Never give an archived object a native action ID in the new origin.
internal sealed partial class C2RoomMap
{
    private sealed record Join(RoomOrigin To, RoomPose Transform, DateTimeOffset At,bool Hint=false,bool Verified=false,bool TwoLandmarks=false,Guid SurfaceProof=default,bool ChargerRelative=false);
    private readonly record struct RoomPath(RoomPose Pose, DateTimeOffset? At, RoomOrigin? Parent,bool Hint,bool Verified,bool TwoLandmarks,Guid SurfaceProof,bool ChargerRelative=false);
    private readonly record struct AnchorIdentity(ObjectType Type,uint FactoryId,uint LocalId);
    private sealed record AnchorEvidence(RoomPose Transform,AnchorIdentity Key,uint Stamp,Guid SurfaceId,bool PhysicalIdentity);
    private readonly Dictionary<(RoomOrigin Source,RoomOrigin Current),AnchorEvidence> _pendingJoins = new();
    // Host archive policy: one origin can expose at most eight automatically
    // rejoined legacy layers, including transitive saved joins. Repeated frames
    // of the same landmark cannot inflate this budget. Explicit hints stay distinct.
    internal const int MaxAutomaticArchiveLayers=8;
    // C2 host agreement, not a native localization threshold: the same
    // 10 mm / 5 degree pose agreement used by historical cube comparisons.
    internal static bool Agree(RoomPose a,RoomPose b) =>
        Math.Pow(a.XMm-b.XMm,2)+Math.Pow(a.YMm-b.YMm,2)<=100 &&
        Math.Abs(Math.IEEERemainder(a.HeadingRad-b.HeadingRad,Math.Tau))<=Math.PI/36;
    private static AnchorIdentity AnchorKey(RoomLandmark item) => item.Type==ObjectType.Charger_Basic?new(item.Type,0,0):
        new(item.Type,item.FactoryId,item.FactoryId==0?item.WorldObjectId:0);
    private static bool SameSurface(EngineRobot owner, Guid surface, RoomPath path) =>
        surface!=Guid.Empty&&surface==owner.C2RoomSurfaceId || path.TwoLandmarks&&path.SurfaceProof==owner.C2RoomSurfaceId;
    private sealed class Layer
    {
        internal Guid PersistentId { get; set; } = Guid.NewGuid();
        internal List<RememberedHazard> Hazards { get; } = new();
        internal HashSet<LookedCell> Looked { get; } = new();
        internal Dictionary<RoomObjectKey, RoomLandmark> Objects { get; } = new();
        internal HashSet<uint> CheckedMemoryFactories { get; } = new();
        internal Dictionary<string, RoomPlace> Places { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<RoomOrigin, Join> Joins { get; } = new();
    }

    private readonly Dictionary<RoomOrigin, Layer> _layers = new();
    private readonly object _gate = new();
    private Layer GetLayer(RoomOrigin key)
    {
        if (!_layers.TryGetValue(key, out var layer)) _layers[key] = layer = new();
        return layer;
    }

    private static bool SameAnchor(RoomLandmark old, RoomLandmark sighting, bool sameOwner) =>
        old.IsNativeMarker && sighting.IsNativeMarker && old.Type == sighting.Type && (old.Type == ObjectType.Charger_Basic ||
        (old.FactoryId != 0 && sighting.FactoryId != 0 ? old.FactoryId == sighting.FactoryId :
            sameOwner && old.WorldObjectId == sighting.WorldObjectId));

    internal void Observe(EngineRobot owner, ObservableObject observed, ObservableObject located)
    {
        if (owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot, owner) ||
            observed.OriginId != owner.CurrentOriginId || observed.LastObservedTimestamp == 0 ||
            !(CubeGeometry.IsCube(observed.Type) || observed.Type == ObjectType.Charger_Basic)) return;
        using var relative = new Pose3d();
        if (!Pose3d.GetWithRespectTo(observed.NativePose, owner.GetNativeOrigin(owner.CurrentOriginId), relative)) return;
        var position = relative.Translation;
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(relative.AngleAroundZ)) return;
        var current = new RoomOrigin(owner.C2MapOwnerEpoch, owner.CurrentOriginId);
        var sighting = new RoomLandmark(located.ObjectId, observed.Type, located.FactoryId,
            new(position.X, position.Y, relative.AngleAroundZ), observed.LastObservedTimestamp,ObservedAt:DateTimeOffset.UtcNow,SurfaceId:owner.C2RoomSurfaceId);
        List<RoomOrigin> joined = new();
        CubeMemoryNotice? novelty=null;
        string? comparison=null;
        lock (_gate)
        {
            var layer = GetLayer(current);
            if (layer.Objects.TryGetValue(sighting.Key, out var previous) &&
                unchecked((int)(sighting.Timestamp - previous.Timestamp)) <= 0) return;
            var connected = PathsTo(current,freshOnly:owner.Engine.Options.C2.MapFreshOrigin);
            if(!owner.Engine.Options.C2.MapFreshOrigin)novelty=CompareMemoryCube(owner,current,layer,sighting,connected,out comparison);
            // A factory ID identifies the physical unit, not a reused world ID.
            if (sighting.FactoryId != 0)
                foreach (var duplicate in layer.Objects.Where(p=>p.Key!=sighting.Key && p.Value.IsNativeMarker &&
                    p.Value.FactoryId==sighting.FactoryId).Select(p=>p.Key).ToArray()) layer.Objects.Remove(duplicate);
            layer.Objects[sighting.Key] = sighting;
            if(owner.Engine.Options.C2.MapFreshOrigin)return; // historical layers remain detached
            // Prefer archive components with physical radio identities, then the
            // latest actual observations, not dictionary/old archive insertion order.
            var ranks=new Dictionary<RoomOrigin,int>();
            int Rank(RoomOrigin root)
            {
                if(root.ArchiveId==Guid.Empty)return 0;
                if(ranks.TryGetValue(root,out int found))return found;
                var component=PathsTo(root,limitAutomatic:false).Keys.Where(k=>k.ArchiveId!=Guid.Empty).ToArray();
                int rank=component.Count(k=>_layers[k].Objects.Values.Any(o=>o.IsNativeMarker&&o.FactoryId!=0));
                foreach(var node in component)ranks[node]=rank;
                return rank;
            }
            var ordered=_layers.Where(p=>p.Key.Epoch==current.Epoch&&p.Key!=current &&
                    p.Value.Objects.Values.Any(item=>SameAnchor(item,sighting,p.Key.ArchiveId==Guid.Empty)))
                .Select(p=>(p.Key,p.Value,Rank:Rank(p.Key),
                    Newest:p.Value.Objects.Values.Max(o=>o.ObservedAt)))
                .OrderByDescending(p=>p.Rank).ThenByDescending(p=>p.Newest).ThenBy(p=>p.Key.ArchiveId).ToArray();
            foreach (var (origin, other, _, _) in ordered)
            {
                if (origin.Epoch != current.Epoch || origin==current) continue;
                var alreadyAnchored = connected.TryGetValue(origin,out var path);
                if(!alreadyAnchored && origin.ArchiveId!=Guid.Empty && PathsTo(current,limitAutomatic:false).ContainsKey(origin))continue;
                if(!alreadyAnchored && origin.ArchiveId!=Guid.Empty &&
                    connected.Count(p=>p.Key.ArchiveId!=Guid.Empty&&!p.Value.Hint)>=MaxAutomaticArchiveLayers)continue;
                // A verified existing transform is never replaced by a movable cube.
                // It can gain independent surface evidence from another agreeing landmark.
                if (alreadyAnchored && path.Verified && path.TwoLandmarks && path.SurfaceProof==owner.C2RoomSurfaceId) continue;
                var matches = other.Objects.Values.Where(item => SameAnchor(item, sighting, origin.ArchiveId == Guid.Empty && origin.Epoch == current.Epoch))
                    .OrderByDescending(item=>item.ObservedAt).ToArray();
                if (matches.Length==0 || matches.Skip(1).Any(item=>!Agree(item.Pose,matches[0].Pose))) continue;
                var match=matches[0];
                var transform = sighting.Pose.Apply(match.Pose.Inverse());
                var key = (origin,current);
                // Reused world IDs can support a same-owner coordinate check, but
                // only a charger or matching nonzero radio factory ID can supply
                // independent physical-landmark evidence across surfaces.
                var candidate = new AnchorEvidence(transform,AnchorKey(sighting),sighting.Timestamp,owner.C2RoomSurfaceId,
                    sighting.Type==ObjectType.Charger_Basic || sighting.FactoryId!=0&&match.FactoryId==sighting.FactoryId);
                if (!_pendingJoins.TryGetValue(key,out var prior) || prior.SurfaceId!=candidate.SurfaceId)
                {
                    _pendingJoins[key]=candidate;
                    continue;
                }
                if (candidate.Key==prior.Key && unchecked((int)(candidate.Stamp-prior.Stamp))<=0) continue;
                if (!Agree(prior.Transform,transform))
                {
                    // On an established path do not turn a moved landmark into a new anchor.
                    if (!alreadyAnchored || !path.Verified) _pendingJoins[key]=candidate;
                    continue;
                }
                bool twoLandmarks = candidate.Key!=prior.Key && candidate.PhysicalIdentity && prior.PhysicalIdentity;
                if (alreadyAnchored && path.Verified)
                {
                    if (!twoLandmarks || !Agree(path.Pose,transform)) continue;
                    // Promote only an independently measured direct edge; a composed
                    // route cannot prove surface identity for its intermediate layers.
                    if (path.Parent!=current) continue;
                    var direct=other.Joins[current];
                    Link(origin,current,direct.Transform,direct.At,verified:true,twoLandmarks:true,surfaceProof:owner.C2RoomSurfaceId,chargerRelative:direct.ChargerRelative);
                    connected=PathsTo(current);
                    continue;
                }
                // Break the old coordinate-only path (hint/legacy archive edge) before
                // adding the independently verified measurement, preserving a tree.
                if(alreadyAnchored && path.Parent is { } parent)
                {
                    other.Joins.Remove(parent);
                    _layers[parent].Joins.Remove(origin);
                }
                // A cube cannot establish the very transform used to claim it moved.
                if(CubeGeometry.IsCube(sighting.Type))MarkMemoryCubeChecked(layer,sighting);
                if(prior.Key.FactoryId!=0)
                {
                    var self=layer.Objects.Values.FirstOrDefault(o=>o.FactoryId==prior.Key.FactoryId&&CubeGeometry.IsCube(o.Type));
                    if(self is not null)MarkMemoryCubeChecked(layer,self);
                }
                Link(origin, current, transform,verified:true,twoLandmarks:twoLandmarks,surfaceProof:twoLandmarks?owner.C2RoomSurfaceId:default,chargerRelative:sighting.Type==ObjectType.Charger_Basic||prior.Key.Type==ObjectType.Charger_Basic);
                joined.Add(origin);
                connected = PathsTo(current);
            }
        }
        if(comparison is not null)owner.Engine.EmitStackLog(CozmoC2Settings.MapReanchorName+": cube-memory "+comparison);
        if(novelty is not null)owner.Engine.EmitCubeMemoryNotice(novelty);
        if(joined.Count>0)owner.C2ResetDriftFromLandmark();
        foreach (var old in joined)
            owner.Engine.EmitStackLog($"{CozmoC2Settings.MapReanchorName}: rejoined {old} to {current} using {sighting.Type} {sighting.WorldObjectId}");
    }

    // Native LocalizeToObject joins the pose roots before flattening them
    // (0x00515992..0x005159B2). Its measured transform takes precedence.
    internal void NativeJoin(EngineRobot owner, uint from, uint to, Pose3d transform,uint anchorFactoryId=0)
    {
        if (from == to || owner.Engine.Options.C2.MapFreshOrigin) return;
        var a = new RoomOrigin(owner.C2MapOwnerEpoch, from);
        var b = new RoomOrigin(owner.C2MapOwnerEpoch, to);
        lock (_gate)
        {
            if (!_layers.ContainsKey(a)) return;
            // Keep a single path between frames. A native measurement supersedes
            // the inferred path, including when it traversed an intermediate frame.
            var prior = PathsTo(b,limitAutomatic:false);
            if (prior.TryGetValue(a, out var old) && old.Parent is { } parent)
            {
                _layers[a].Joins.Remove(parent);
                _layers[parent].Joins.Remove(a);
            }
            Link(a, b, new(transform.Translation.X, transform.Translation.Y, transform.AngleAroundZ),verified:true);
            // LocalizeToObject 0x00515854..0x005159B2 uses the selected existing
            // object as the anchor. Its own factory cannot prove that it moved.
            if(anchorFactoryId!=0)GetLayer(b).CheckedMemoryFactories.Add(anchorFactoryId);
        }
        owner.Engine.EmitStackLog($"{CozmoC2Settings.MapReanchorName}: native origin join {a} to {b}");
    }

    private void Link(RoomOrigin from, RoomOrigin to, RoomPose transform, DateTimeOffset? joinedAt = null,bool hint=false,bool verified=false,bool twoLandmarks=false,Guid surfaceProof=default,bool chargerRelative=false)
    {
        var at = joinedAt ?? DateTimeOffset.UtcNow;
        GetLayer(from).Joins[to] = new(to, transform, at,hint,verified,twoLandmarks,surfaceProof,chargerRelative);
        GetLayer(to).Joins[from] = new(from, transform.Inverse(), at,hint,verified,twoLandmarks,surfaceProof,chargerRelative);
    }

    private Dictionary<RoomOrigin, RoomPath> PathsTo(RoomOrigin current,bool limitAutomatic=true,bool freshOnly=false)
    {
        var result = new Dictionary<RoomOrigin, RoomPath> { [current] = new(default, null, null,false,true,true,default) };
        if(freshOnly)return result;
        var queue = new Queue<RoomOrigin>();
        int autoArchives=0;
        queue.Enqueue(current);
        while (queue.TryDequeue(out var key))
        {
            if (!_layers.TryGetValue(key, out var layer)) continue;
            foreach (var edge in layer.Joins.Values.OrderByDescending(e=>_layers[e.To].Objects.Values.Any(o=>o.IsNativeMarker&&o.FactoryId!=0))
                .ThenByDescending(e=>_layers[e.To].Objects.Values.Max(o=>o.ObservedAt)).ThenBy(e=>e.To.ArchiveId))
            {
                var parent = result[key];
                bool automatic=limitAutomatic && current.ArchiveId==Guid.Empty && edge.To.ArchiveId!=Guid.Empty && !parent.Hint && !edge.Hint;
                if(automatic && autoArchives>=MaxAutomaticArchiveLayers)continue;
                var at = parent.At > edge.At ? parent.At.Value : edge.At;
                if (result.TryAdd(edge.To, new RoomPath(parent.Pose.Apply(edge.Transform.Inverse()), at, key,parent.Hint||edge.Hint,parent.Verified&&edge.Verified,parent.TwoLandmarks&&edge.TwoLandmarks,
                    key==current || parent.SurfaceProof==edge.SurfaceProof ? edge.SurfaceProof : default,parent.ChargerRelative||edge.ChargerRelative)))
                {if(automatic)autoArchives++;queue.Enqueue(edge.To);}
            }
        }
        return result;
    }

    internal bool FreshChargerFound(EngineRobot owner)
    {
        lock(_gate)return _layers.TryGetValue(new(owner.C2MapOwnerEpoch,owner.CurrentOriginId),out var layer)&&
            layer.Objects.Values.Any(o=>o.IsNativeMarker&&o.Type==ObjectType.Charger_Basic);
    }

    internal RoomLayer[] Snapshot(EngineRobot? owner)
    {
        lock (_gate)
        {
            if (owner is null) return [];
            var paths = PathsTo(new(owner.C2MapOwnerEpoch, owner.CurrentOriginId),freshOnly:owner.Engine.Options.C2.MapFreshOrigin);
            return _layers.Where(pair => pair.Key.Epoch == owner.C2MapOwnerEpoch).Select(pair =>
            {
                bool anchored = paths.TryGetValue(pair.Key, out var path);
                return new RoomLayer(pair.Key, anchored, anchored ? path.Pose : null, path.At,
                    pair.Value.Objects.Values.ToArray(),anchored&&path.Hint,anchored&&path.Verified,anchored&&path.TwoLandmarks&&path.SurfaceProof==owner.C2RoomSurfaceId);
            }).ToArray();
        }
    }
}
