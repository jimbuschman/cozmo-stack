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

    private CubeMemoryNotice? CompareMemoryCube(EngineRobot owner,RoomOrigin current,Layer layer,RoomLandmark sighting,
        Dictionary<RoomOrigin,RoomPath> connected)
    {
        if(!owner.Engine.Options.C2.MapReanchor||!CubeGeometry.IsCube(sighting.Type)||!sighting.IsNativeMarker||sighting.FactoryId==0||
            layer.CheckedMemoryFactories.Contains(sighting.FactoryId))return null;
        var candidates=connected.Where(p=>p.Key!=current&&p.Value.Verified&&!p.Value.Hint&&_layers.ContainsKey(p.Key))
            .SelectMany(p=>_layers[p.Key].Objects.Values.Where(old=>old.IsNativeMarker&&old.Type==sighting.Type&&
                old.FactoryId==sighting.FactoryId&&SameSurface(owner,old.SurfaceId,p.Value))
                .Select(old=>(Origin:p.Key,Old:old,InCurrent:p.Value.Pose.Apply(old.Pose),Hint:p.Value.Hint))).ToArray();
        if(candidates.Length==0)return null; // wait for verified same-surface identity
        var ordered=candidates.OrderByDescending(c=>c.Old.ObservedAt).ToArray();
        var prior=ordered[0];
        // Robot timestamps restart at reconnect. For legacy archive entries with
        // no host observation time (or tied observation times), accept agreeing locations only.
        if(ordered.Length>1&&ordered.Skip(1).Where(c=>c.Old.ObservedAt==prior.Old.ObservedAt).Any(c=>
            Math.Sqrt(Math.Pow(c.InCurrent.XMm-prior.InCurrent.XMm,2)+Math.Pow(c.InCurrent.YMm-prior.InCurrent.YMm,2))>10||
            Math.Abs(Math.IEEERemainder(c.InCurrent.HeadingRad-prior.InCurrent.HeadingRad,Math.Tau))>Math.PI/36))
            return null;
        MarkMemoryCubeChecked(layer,sighting);
        double dx=sighting.Pose.XMm-prior.InCurrent.XMm,dy=sighting.Pose.YMm-prior.InCurrent.YMm;
        double distance=Math.Sqrt(dx*dx+dy*dy);
        double yaw=Math.IEEERemainder(sighting.Pose.HeadingRad-prior.InCurrent.HeadingRad,Math.Tau);
        if(distance<=CubeMovedDistanceMm&&Math.Abs(yaw)<=CubeMovedHeadingRad)return null;
        return new(owner,prior.Origin,current,prior.Old,sighting,prior.InCurrent,distance,yaw,
            "factory-id",prior.Hint);
    }
}
