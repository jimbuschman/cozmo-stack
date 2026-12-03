namespace Cozmo.Robot.Vision;

internal sealed record RememberedHazard(MemoryMapContentType Type, Vec2[] Polygon, uint? ObjectId,
    uint Timestamp, DateTimeOffset SeenAt, bool LowConfidence=false,Guid SurfaceId=default);
internal sealed record MappedHazard(RoomOrigin Origin, [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<MemoryMapContentType>))] MemoryMapContentType Type, uint? ObjectId,
    Vec2[] LocalPolygon, Vec2[]? CurrentPolygon, long AgeMs, bool LowConfidence=false,bool PlanningEligible=true);

internal sealed partial class C2RoomMap
{
    // C2 policy. SourceMapAging 0x006808F4 clears cliffs after 30 s and edges
    // after 120 s. Observable obstacles can instead disappear on object removal
    // (0x006810F2..0x00681172). Keep the original producer's footprint for 24 h.
    internal static readonly TimeSpan HazardLifetime = TimeSpan.FromHours(24);
    // C2: display retention remains 24 h. A rejoined footprint can enter the
    // planner for at most 120 s (native visual-edge lifetime 0x006808F4),
    // and only with verified same-surface provenance. Current-surface native
    // hazards and their C2 local memory are not relaxed by this policy.
    internal static readonly TimeSpan RejoinedPlanningLifetime = TimeSpan.FromSeconds(120);
    // Host planner policy: the native type-3 obstacle penalty is 0.1 at
    // 0x004FE0CE. A visual edge is a preference, never a measured cliff;
    // decay that small cost over the native 120 s edge age (0x006808F4).
    internal static bool IsVisualEdge(MemoryMapContentType type) =>
        type is MemoryMapContentType.InterestingEdge or MemoryMapContentType.NotInterestingEdge;
    internal static float VisualEdgePenalty(long ageMs) => 0.1f*Math.Clamp(1f-ageMs/120000f,0f,1f);

    // C2 docking policy. Session 8's four rejected starts were 87–194 mm
    // from the charger. Only omit an archived visual edge if its entire
    // footprint fits in the 250 mm approach area. Live native map processing
    // and all cliff footprints continue to use their original paths.
    internal static bool KeepDockAreaHazard(MemoryMapContentType type, Vec2[]? currentPolygon, Vec2? charger)
        => type != MemoryMapContentType.InterestingEdge || charger is not { } point ||
           currentPolygon is not { Length: > 0 } || currentPolygon.Any(vertex => (vertex - point).LengthSq > 250.0 * 250.0);

    internal void RememberHazard(EngineRobot owner, uint origin, Vec2[] polygon, SourceMapData data)
    {
        if (!ReferenceEquals(owner.Engine.Robot, owner) || owner.Lifetime.Destroying || origin != owner.CurrentOriginId ||
            !MemoryMapTypes.BlocksTheRobot(data.Type) || polygon.Length < 2 ||
            polygon.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return;
        uint? id = (data as ObservableMapData)?.ObjectId;
        var key = new RoomOrigin(owner.C2MapOwnerEpoch, origin);
        var now = DateTimeOffset.UtcNow;
        bool added;
        lock (_gate)
        {
            var records = GetLayer(key).Hazards;
            records.RemoveAll(h => now - h.SeenAt > HazardLifetime);
            // New observations of a movable object replace its old footprint.
            // For anonymous hazards, coalesce repeated observations of the same geometry.
            int index = records.FindIndex(h => h.Type == data.Type &&
                (id.HasValue ? id == h.ObjectId : !h.ObjectId.HasValue && SameFootprint(h.Polygon, polygon)));
            added = index < 0;
            var item = new RememberedHazard(data.Type, polygon.ToArray(), id, data.Last, now,SurfaceId:owner.C2RoomSurfaceId);
            if (added) records.Add(item);
            else if (unchecked((int)(data.Last - records[index].Timestamp)) > 0) records[index] = item;
        }
        if (added) owner.Engine.EmitStackLog($"{CozmoC2Settings.ObstacleMemoryName}: retained {data.Type} in origin {origin}");
    }

    // Hint confidence is metadata, never a relaxation of an actual obstacle or cliff.
    internal void MarkHazardsBeforeHint(EngineRobot owner)
    {
        lock(_gate)
            foreach(var layer in _layers.Where(p=>p.Key.Epoch==owner.C2MapOwnerEpoch).Select(p=>p.Value))
                for(int i=0;i<layer.Hazards.Count;i++)layer.Hazards[i]=layer.Hazards[i] with {LowConfidence=true};
    }

    private static bool SameFootprint(Vec2[] left, Vec2[] right) =>
        left.Length == right.Length && left.All(a => right.Any(b => (a-b).LengthSq <= 100)) &&
        right.All(b => left.Any(a => (a-b).LengthSq <= 100));

    internal MappedHazard[] Hazards(EngineRobot? owner,bool forPlanning=false)
    {
        if (owner is null || owner.Lifetime.Destroying) return [];
        var now = DateTimeOffset.UtcNow;
        var current = new RoomOrigin(owner.C2MapOwnerEpoch, owner.CurrentOriginId);
        Vec2? dock = owner.Engine.Options.C2.ChargerDock && owner.Engine.Options.C2.ChargerMemory &&
            owner.Engine.C2ChargerMemory.Get(owner) is { Anchored: true } charger && charger.OriginId == current.Id
            ? new(charger.XMm, charger.YMm) : null;
        // Native lattice imports ObservableMapData type3 only (0x004FDF18..0x004FDF8C).
        // Session 11 192550 reports repeated 11.6-hour-old ObstacleCharger ray blocks
        // after fallback planning. A unique *fresh* current-origin charger replaces
        // archived charger footprints for its scoped viewing approach only. The
        // current native map and all other hazards (including cliffs) remain intact.
        var live=owner.Engine.C2ChargerMemory.Get(owner);
        bool supersedeArchivedCharger=owner.C2DockInFlight &&
            owner.Engine.Options.C2.ChargerDock && owner.StoredState is { } state &&
            live is { Anchored:true } &&
            unchecked(state.Timestamp-live.LastObservedTimestamp)<=CozmoMotion.C2DockFreshnessMs;
        var result = new List<MappedHazard>();
        lock (_gate)
        {
            var paths = PathsTo(current);
            foreach (var (source, layer) in _layers)
            {
                if (source.Epoch != current.Epoch) continue;
                layer.Hazards.RemoveAll(h => now - h.SeenAt > HazardLifetime);
                var anchored = paths.TryGetValue(source, out var path);
                foreach (var h in layer.Hazards)
                {
                    Vec2[]? polygon = anchored ? h.Polygon.Select(p =>
                    {
                        var position = path.Pose.Apply(new(p.X, p.Y, 0));
                        return new Vec2(position.XMm, position.YMm);
                    }).ToArray() : null;
                    bool currentSurface = h.SurfaceId!=Guid.Empty && h.SurfaceId==owner.C2RoomSurfaceId;
                    bool eligible = anchored && path.Verified && (source==current ? currentSurface :
                        now-h.SeenAt<=RejoinedPlanningLifetime && SameSurface(owner,h.SurfaceId,path));
                    long ageMs=Math.Max(0,(long)(now-h.SeenAt).TotalMilliseconds);
                    eligible &= (!IsVisualEdge(h.Type)||VisualEdgePenalty(ageMs)>0) && KeepDockAreaHazard(h.Type, polygon, dock) &&
                        !(supersedeArchivedCharger && h.Type==MemoryMapContentType.ObstacleCharger &&
                            (source!=current || h.Timestamp!=live!.LastObservedTimestamp));
                    if (forPlanning && !eligible) continue;
                    result.Add(new(source, h.Type, h.ObjectId, h.Polygon.ToArray(), polygon,
                        ageMs,h.LowConfidence||!eligible||(anchored&&path.Hint),eligible));
                }
            }
        }
        return result.ToArray();
    }
}
