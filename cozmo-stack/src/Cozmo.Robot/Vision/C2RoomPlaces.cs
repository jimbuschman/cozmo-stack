using System.Text;

namespace Cozmo.Robot.Vision;

// Host labels are never native object IDs or localization landmarks. Their
// local coordinates stay immutable; only the existing origin graph projects them.
internal sealed record RoomPlace(string Name,string? Note,RoomPose Pose,DateTimeOffset LabelledAt)
{
    internal const int NameBytes=64,NoteBytes=240;
    internal bool Valid => !string.IsNullOrWhiteSpace(Name) && Name==Name.Trim() && Name.Length<=32 &&
        !Name.Any(char.IsControl) && Encoding.UTF8.GetByteCount(Name)<=NameBytes &&
        (Note is null || Encoding.UTF8.GetByteCount(Note)<=NoteBytes) &&
        double.IsFinite(Pose.XMm) && double.IsFinite(Pose.YMm) && double.IsFinite(Pose.HeadingRad);
}
internal sealed record MappedPlace(RoomOrigin Origin,RoomPlace Place,RoomPose? CurrentPose,bool HintAnchored=false)
{
    public bool Anchored => CurrentPose.HasValue;
}

internal sealed partial class C2RoomMap
{
    // Explicit label names are unique within a live robot epoch; old disconnected
    // layers are kept, not silently replaced. Concurrent archive copies can yield
    // multiple matches and navigation must refuse ambiguity.
    internal bool TryLabelPlace(EngineRobot owner,RoomPlace place)
    {
        if(!place.Valid || owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner))return false;
        lock(_gate)
        {
            long epoch=owner.C2MapOwnerEpoch;
            if(_layers.Any(p=>p.Key.Epoch==epoch && p.Value.Places.ContainsKey(place.Name)))return false;
            GetLayer(new(epoch,owner.CurrentOriginId)).Places.Add(place.Name,place);
            return true;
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
