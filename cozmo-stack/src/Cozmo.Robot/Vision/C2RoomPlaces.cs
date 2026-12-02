using System.Text;

namespace Cozmo.Robot.Vision;

// Host labels are never native object IDs or localization landmarks. Their
// coordinates belong to one origin; relabelling is explicit host evidence.
internal sealed record RoomPlace(string Name,string? Note,RoomPose Pose,DateTimeOffset LabelledAt,
    Guid PlaceId=default,string Source="llm",double Confidence=0.5,DateTimeOffset CreatedAt=default,
    DateTimeOffset LastConfirmedAt=default,int ConfirmCount=1,int MissingCount=0,double? UncertaintyMm=null)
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
        ConfirmCount>=0 && MissingCount>=0 && (UncertaintyMm is null || double.IsFinite(UncertaintyMm.Value)&&UncertaintyMm>=0);
}
internal sealed record MappedPlace(RoomOrigin Origin,RoomPlace Place,RoomPose? CurrentPose,bool HintAnchored=false)
{
    public bool Anchored => CurrentPose.HasValue;
}

internal sealed partial class C2RoomMap
{
    // Host policy: <=100 mm confirms, >150 mm moves; the ambiguous band and
    // detached frames require explicit confirmation rather than guessing.
    internal (MappedPlace? Place,string? Change,string? Failure) LabelPlace(EngineRobot owner,RoomPlace candidate)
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
                    CreatedAt=old.Place.CreatedAt,ConfirmCount=old.Place.ConfirmCount+1,MissingCount=old.Place.MissingCount};
                _layers[old.Origin].Places.Remove(old.Place.Name);
            }
            candidate=candidate.NormalizeLegacy();
            GetLayer(current).Places[candidate.Name]=candidate;
            return (new MappedPlace(current,candidate,candidate.Pose),change,null);
        }
    }

    internal (MappedPlace? Place,string? Failure) ConfirmPlace(EngineRobot owner,Guid? id,string? name,bool present,DateTimeOffset now)
    {
        lock(_gate)
        {
            var matches=Places(owner).Where(p=>id.HasValue?p.Place.PlaceId==id:string.Equals(p.Place.Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(matches.Length!=1)return (null,matches.Length==0?"Place not found":"Place name or id is ambiguous");
            var match=matches[0];var old=match.Place;
            var updated=present?old with {LastConfirmedAt=now,ConfirmCount=old.ConfirmCount+1}:old with {MissingCount=old.MissingCount+1};
            _layers[match.Origin].Places[old.Name]=updated;
            return (match with {Place=updated},null);
        }
    }

    internal int ForgetPlace(EngineRobot owner,string name)
    {
        if(owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner))return 0;
        lock(_gate)
            return _layers.Where(p=>p.Key.Epoch==owner.C2MapOwnerEpoch).Count(p=>p.Value.Places.Remove(name));
    }

    internal MappedPlace[] Places(EngineRobot? owner)
    {
        if(owner is null || owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner))return [];
        lock(_gate)
        {
            var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
            var paths=PathsTo(current);
            return _layers.Where(p=>p.Key.Epoch==current.Epoch).SelectMany(pair=>pair.Value.Places.Values.Select(place=>
                new MappedPlace(pair.Key,place,paths.TryGetValue(pair.Key,out var path)?path.Pose.Apply(place.Pose):null,path.Hint)))
                .OrderBy(p=>p.Place.Name,StringComparer.OrdinalIgnoreCase).ThenBy(p=>p.Origin.Id).ThenBy(p=>p.Origin.ArchiveId).ToArray();
        }
    }
}
