using Cozmo.Protocol;

namespace Cozmo.Robot.Vision;

internal sealed record CubeMemoryNotice(EngineRobot Owner,RoomOrigin PreviousOrigin,RoomOrigin CurrentOrigin,
    RoomLandmark Previous,RoomLandmark Current,RoomPose PreviousInCurrent,double DistanceMm,double HeadingChangeRad,
    string IdentityBasis,bool HintAnchored);

internal sealed partial class C2RoomMap
{
    private const double CubeMovedDistanceMm=100, CubeMovedHeadingRad=Math.PI/9;

    // Host novelty policy on accepted camera observations (0x00621146..0x006211DC).
    // Never compare detached coordinate frames, or claim a cube moved using
    // the transform only that same cube supplied. Current-origin repeated
    // sightings are handled by native cube events, not this cross-origin signal.
    private static void MarkMemoryCubeChecked(Layer layer,RoomLandmark sighting)
    {
        if(sighting.FactoryId!=0)layer.CheckedMemoryFactories.Add(sighting.FactoryId);
    }

    // Session 13: radio disconnect at 41434 ms, accepted marker 42425
    // (host 44437 ms), same factory reconnect 47962 ms. The native
    // 0x006243A0 removal clears factory ID, then AddConnectedActiveObject
    // 0x0062302C re-associates a located cube. Use only that actual association,
    // not a past radio slot or marker type. A <=5s accepted marker can be
    // compared at connection time, with its original timestamp/coordinates.
    internal void ConfirmCubeFactory(EngineRobot owner,ObservableObject located,uint factoryId)
    {
        if(owner.Engine.Options.C2.MapFreshOrigin || !owner.Engine.Options.C2.MapReanchor || factoryId==0 || located.FactoryId!=factoryId ||
            !located.IsLocated || !CubeGeometry.IsCube(located.Type) || located.OriginId!=owner.CurrentOriginId ||
            owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot,owner) || owner.StoredState is not {} state)return;
        var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
        CubeMemoryNotice? novelty=null;string? diagnostic=null;
        lock(_gate)
        {
            if(!_layers.TryGetValue(current,out var layer) || !layer.Objects.TryGetValue(new(located.ObjectId),out var prior) ||
                !prior.IsNativeMarker || prior.Type!=located.Type || prior.FactoryId!=0 ||
                prior.Timestamp!=located.LastObservedTimestamp || prior.SurfaceId!=owner.C2RoomSurfaceId ||
                unchecked(state.Timestamp-prior.Timestamp)>5000)return;
            var identified=prior with {FactoryId=factoryId};
            novelty=CompareMemoryCube(owner,current,layer,identified,PathsTo(current),out diagnostic);
            layer.Objects[prior.Key]=identified;
        }
        if(diagnostic is not null)owner.Engine.EmitStackLog(CozmoC2Settings.MapReanchorName+": cube-memory radio-confirmed "+diagnostic);
        if(novelty is not null)owner.Engine.EmitCubeMemoryNotice(novelty);
    }

    private CubeMemoryNotice? CompareMemoryCube(EngineRobot owner,RoomOrigin current,Layer layer,RoomLandmark sighting,
        Dictionary<RoomOrigin,RoomPath> connected,out string? diagnostic)
    {
        diagnostic=null;
        if(!owner.Engine.Options.C2.MapReanchor||!CubeGeometry.IsCube(sighting.Type)||!sighting.IsNativeMarker)return null;
        string prefix=$"id={sighting.WorldObjectId} factory={sighting.FactoryId} origin={current.Id}: ";
        if(sighting.FactoryId==0){diagnostic=prefix+"reject: no radio factory identity";return null;}
        if(layer.CheckedMemoryFactories.Contains(sighting.FactoryId))
        {diagnostic=prefix+"reject: already compared or used as localization anchor in this origin";return null;}
        var matching=_layers.Where(p=>p.Key.Epoch==current.Epoch&&p.Key!=current)
            .SelectMany(p=>p.Value.Objects.Values.Where(old=>old.IsNativeMarker&&old.Type==sighting.Type&&old.FactoryId==sighting.FactoryId)
                .Select(old=>(Origin:p.Key,Old:old))).ToArray();
        if(matching.Length==0){diagnostic=prefix+"reject: no prior factory-matching marker memory";return null;}
        var verified=matching.Where(c=>connected.TryGetValue(c.Origin,out var path)&&path.Verified&&!path.Hint).ToArray();
        if(verified.Length==0){diagnostic=prefix+"reject: no verified non-hint path";return null;}
        // Session 13 archived factory 605720300 (4c754a6b) had empty
        // SurfaceId and timestamp, yet the charger-relative coordinates
        // were verified by the fresh two-sighting charger rejoin. A
        // restart cannot prove absolute surface identity. Only report
        // displacement relative to that charger, never enable hazards or
        // accept a new pickup/changed surface on this exception.
        var candidates=verified.Select(c=>
        {
            var path=connected[c.Origin];
            bool same=SameSurface(owner,c.Old.SurfaceId,path);
            bool relative=!same && c.Origin.ArchiveId!=Guid.Empty && path.ChargerRelative&&!owner.C2RoomPickedUpSinceConnect;
            return (c.Origin,c.Old,InCurrent:path.Pose.Apply(c.Old.Pose),Same:same,Relative:relative);
        }).Where(c=>c.Same||c.Relative).ToArray();
        if(candidates.Length==0){diagnostic=prefix+"reject: no same-surface proof or fresh charger-relative archive path";return null;}
        var ordered=candidates.OrderByDescending(c=>c.Same).ThenByDescending(c=>c.Old.ObservedAt).ToArray();
        var prior=ordered[0];
        if(ordered.Skip(1).Where(c=>c.Same==prior.Same&&c.Old.ObservedAt==prior.Old.ObservedAt).Any(c=>
            Math.Sqrt(Math.Pow(c.InCurrent.XMm-prior.InCurrent.XMm,2)+Math.Pow(c.InCurrent.YMm-prior.InCurrent.YMm,2))>10||
            Math.Abs(Math.IEEERemainder(c.InCurrent.HeadingRad-prior.InCurrent.HeadingRad,Math.Tau))>Math.PI/36))
        {diagnostic=prefix+"reject: ambiguous tied/legacy prior positions";return null;}
        MarkMemoryCubeChecked(layer,sighting);
        double dx=sighting.Pose.XMm-prior.InCurrent.XMm,dy=sighting.Pose.YMm-prior.InCurrent.YMm;
        double distance=Math.Sqrt(dx*dx+dy*dy);
        double yaw=Math.IEEERemainder(sighting.Pose.HeadingRad-prior.InCurrent.HeadingRad,Math.Tau);
        string basis=prior.Relative?"factory-id/charger-relative":"factory-id";
        diagnostic=prefix+FormattableString.Invariant($"{basis} distance={distance:F1}mm yaw={yaw:F3}; ")+
            (distance<=CubeMovedDistanceMm&&Math.Abs(yaw)<=CubeMovedHeadingRad?"reject: below movement threshold":"emit cube-moved-from-memory");
        if(distance<=CubeMovedDistanceMm&&Math.Abs(yaw)<=CubeMovedHeadingRad)return null;
        return new(owner,prior.Origin,current,prior.Old,sighting,prior.InCurrent,distance,yaw,basis,false);
    }
}
