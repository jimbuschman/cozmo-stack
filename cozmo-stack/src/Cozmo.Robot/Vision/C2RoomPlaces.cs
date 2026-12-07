using System.Text;

namespace Cozmo.Robot.Vision;

// Host labels are never native object IDs or localization landmarks. Their
// coordinates belong to one origin; relabelling is explicit host evidence.
internal sealed record RoomPlace(string Name,string? Note,RoomPose Pose,DateTimeOffset LabelledAt,
    Guid PlaceId=default,string Source="llm",double Confidence=0.5,DateTimeOffset CreatedAt=default,
    DateTimeOffset LastConfirmedAt=default,int ConfirmCount=1,int MissingCount=0,double? UncertaintyMm=null,bool KeepOut=false,double? KeepOutRadiusMm=null,Guid SurfaceId=default,double? LabelGeometryUncertaintyMm=null)
{
    internal const int NameBytes=64,NoteBytes=240;
    internal RoomPlace NormalizeLegacy() => this with
    {
        PlaceId=PlaceId==Guid.Empty?Guid.NewGuid():PlaceId,
        CreatedAt=CreatedAt==default?LabelledAt:CreatedAt,
        LastConfirmedAt=LastConfirmedAt==default?LabelledAt:LastConfirmedAt
    };
    internal bool Valid => !string.IsNullOrWhiteSpace(Name) && Name==Name.Trim() && Name.Length<=32 &&
        !Name.Any(char.IsControl) && Encoding.UTF8.GetByteCount(Name)<=NameBytes &&
        (Note is null || Encoding.UTF8.GetByteCount(Note)<=NoteBytes) &&
        double.IsFinite(Pose.XMm) && double.IsFinite(Pose.YMm) && double.IsFinite(Pose.HeadingRad) &&
        !string.IsNullOrWhiteSpace(Source) && double.IsFinite(Confidence) && Confidence is >=0 and <=1 &&
        (KeepOut ? KeepOutRadiusMm is >=10 and <=1000 : KeepOutRadiusMm is null) &&
        ConfirmCount>=0 && MissingCount>=0 && (UncertaintyMm is null || double.IsFinite(UncertaintyMm.Value)&&UncertaintyMm>=0) &&
        (LabelGeometryUncertaintyMm is null || double.IsFinite(LabelGeometryUncertaintyMm.Value)&&LabelGeometryUncertaintyMm>=0);
}
internal sealed record MappedPlace(RoomOrigin Origin,RoomPlace Place,RoomPose? CurrentPose,bool HintAnchored=false,bool KeepOutActive=false)
{
    public bool Anchored => CurrentPose.HasValue;
}

internal sealed partial class C2RoomMap
{
    // The persisted legacy total mixed label geometry with obsolete drift.
    // It cannot be decomposed; report unknown for those labels until relabelled,
    // rather than carry stale 291mm forward or invent their pixel geometry.
    private static RoomPlace ReportPlace(EngineRobot owner,RoomPlace place)
        => place with {UncertaintyMm=place.LabelGeometryUncertaintyMm is double geometry
            ?geometry+(owner.Engine.Options.C2.MapReanchor?owner.C2Drift.EstimateMm:0):null};

    // Host policy: <=100 mm confirms, >150 mm moves; the ambiguous band and
    // detached frames require explicit confirmation rather than guessing.
    internal (MappedPlace? Place,string? Change,string? Failure) LabelPlace(EngineRobot owner,RoomPlace candidate,bool updateKeepOut=false)
    {
        if(!candidate.Valid || owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner))
            return (null,null,"Invalid place or retired owner");
        lock(_gate)
        {
            var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
            var matches=Places(owner).Where(p=>string.Equals(p.Place.Name,candidate.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(matches.Length>1)return (null,null,"Place name is ambiguous");
            var change="created";
            if(matches.Length==1)
            {
                var old=matches[0];
                if(old.CurrentPose is not {} prior)return (null,null,"Existing place is not anchored; reanchor or forget before relabelling");
                double distance=Math.Sqrt(Math.Pow(prior.XMm-candidate.Pose.XMm,2)+Math.Pow(prior.YMm-candidate.Pose.YMm,2));
                if(distance>100&&distance<=150)return (null,null,"Relabel is between 100 and 150 mm; confirm or explicitly forget before replacing");
                change=distance>150?"moved":"confirmed";
                candidate=candidate with {PlaceId=old.Place.PlaceId,Name=old.Place.Name,Note=candidate.Note??old.Place.Note,
                    CreatedAt=old.Place.CreatedAt,ConfirmCount=old.Place.ConfirmCount+1,MissingCount=old.Place.MissingCount,
                    KeepOut=updateKeepOut?candidate.KeepOut:old.Place.KeepOut,KeepOutRadiusMm=updateKeepOut?candidate.KeepOutRadiusMm:old.Place.KeepOutRadiusMm};
                _layers[old.Origin].Places.Remove(old.Place.Name);
            }
            candidate=candidate.NormalizeLegacy() with {SurfaceId=owner.C2RoomSurfaceId};
            GetLayer(current).Places[candidate.Name]=candidate;
            return (new MappedPlace(current,ReportPlace(owner,candidate),candidate.Pose,KeepOutActive:candidate.KeepOut&&owner.Engine.Options.C2.ObstacleMemory),change,null);
        }
    }

    internal (MappedPlace? Place,string? Failure) ConfirmPlace(EngineRobot owner,Guid? id,string? name,bool present,DateTimeOffset now)
    {
        lock(_gate)
        {
            var matches=Places(owner).Where(p=>id.HasValue?p.Place.PlaceId==id:string.Equals(p.Place.Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(matches.Length!=1)return (null,matches.Length==0?"Place not found":"Place name or id is ambiguous");
            var match=matches[0];var old=_layers[match.Origin].Places[match.Place.Name];
            var updated=present?old with {LastConfirmedAt=now,ConfirmCount=old.ConfirmCount+1}:old with {MissingCount=old.MissingCount+1};
            _layers[match.Origin].Places[old.Name]=updated;
            return (match with {Place=ReportPlace(owner,updated)},null);
        }
    }

    internal int ForgetPlace(EngineRobot owner,string name)
    {
        if(owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner))return 0;
        lock(_gate)
            return _layers.Where(p=>p.Key.Epoch==owner.C2MapOwnerEpoch).Count(p=>p.Value.Places.Remove(name));
    }

    // Explicit host geometry; not a new native memory-map content enum.
    internal C2KeepOutZone[] KeepOutZones(EngineRobot? owner) => owner is null || !owner.Engine.Options.C2.MapPlaces || !owner.Engine.Options.C2.ObstacleMemory
        ? [] : Places(owner).Where(place=>place.KeepOutActive&&place.CurrentPose.HasValue)
            .Select(place=>new C2KeepOutZone(place.Place.PlaceId,place.Place.Name,
                new Vec2(place.CurrentPose!.Value.XMm,place.CurrentPose.Value.YMm),place.Place.KeepOutRadiusMm!.Value)).ToArray();

    internal MappedPlace[] Places(EngineRobot? owner)
    {
        if(owner is null || owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner))return [];
        lock(_gate)
        {
            var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
            var paths=PathsTo(current,freshOnly:owner.Engine.Options.C2.MapFreshOrigin);
            // Only label coordinates are carried in charger-relative space. Do not
            // create a map edge or project hazards, cubes or explored cells.
            if(owner.Engine.Options.C2.MapFreshOrigin && _layers.TryGetValue(current,out var live) &&
                live.Objects.Values.Where(o=>o.IsNativeMarker&&o.Type==Cozmo.Protocol.ObjectType.Charger_Basic).ToArray() is [var anchor])
                foreach(var (origin,layer) in _layers.Where(p=>p.Key.Epoch==current.Epoch&&p.Key!=current))
                {
                    var chargers=layer.Objects.Values.Where(o=>o.IsNativeMarker&&o.Type==Cozmo.Protocol.ObjectType.Charger_Basic).ToArray();
                    if(chargers.Length==1)
                        paths[origin]=new(anchor.Pose.Apply(chargers[0].Pose.Inverse()),null,null,false,true,false,default,true);
                }
            return _layers.Where(p=>p.Key.Epoch==current.Epoch).SelectMany(pair=>pair.Value.Places.Values.Select(place=>
                new MappedPlace(pair.Key,ReportPlace(owner,place),paths.TryGetValue(pair.Key,out var path)?path.Pose.Apply(place.Pose):null,path.Hint,
                    place.KeepOut&&owner.Engine.Options.C2.ObstacleMemory&&path.Verified&&(SameSurface(owner,place.SurfaceId,path)||owner.Engine.Options.C2.MapFreshOrigin&&path.ChargerRelative))))
                .OrderBy(p=>p.Place.Name,StringComparer.OrdinalIgnoreCase).ThenBy(p=>p.Origin.Id).ThenBy(p=>p.Origin.ArchiveId).ToArray();
        }
    }
}

// The 24-gon circumscribes the requested circle; the native C-space footprint
// expansion then protects the body, not merely the robot's centre.
internal sealed record C2KeepOutZone(Guid PlaceId,string Name,Vec2 Center,double RadiusMm)
{
    internal Vec2[] Polygon()
    {
        const int sides=24;
        double outer=RadiusMm/Math.Cos(Math.PI/sides);
        return Enumerable.Range(0,sides).Select(i=>Center+new Vec2(Math.Cos(i*Math.Tau/sides)*outer,Math.Sin(i*Math.Tau/sides)*outer)).ToArray();
    }
}
