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
    private static bool SameSeenCube(RoomLandmark a,RoomLandmark b)=>
        a.Type==b.Type&&(a.WorldObjectId==b.WorldObjectId||a.FactoryId==0||b.FactoryId==0||a.FactoryId==b.FactoryId);
    private static void MarkMemoryCubeChecked(Layer layer,RoomLandmark sighting)
    {
        if(!layer.CheckedMemoryCubes.Any(a=>SameSeenCube(a,sighting)))layer.CheckedMemoryCubes.Add(sighting);
    }

    private CubeMemoryNotice? CompareMemoryCube(EngineRobot owner,RoomOrigin current,Layer layer,RoomLandmark sighting,
        Dictionary<RoomOrigin,(RoomPose Pose,DateTimeOffset? At,RoomOrigin? Parent,bool Hint)> connected)
    {
        if(!owner.Engine.Options.C2.MapReanchor||!CubeGeometry.IsCube(sighting.Type)||!sighting.IsNativeMarker||
            layer.CheckedMemoryCubes.Any(a=>SameSeenCube(a,sighting)))return null;
        var candidates=connected.Where(p=>p.Key!=current&&_layers.ContainsKey(p.Key))
            .SelectMany(p=>_layers[p.Key].Objects.Values.Where(old=>old.IsNativeMarker&&old.Type==sighting.Type&&
                (old.FactoryId==0||sighting.FactoryId==0||old.FactoryId==sighting.FactoryId))
                .Select(old=>(Origin:p.Key,Old:old,InCurrent:p.Value.Pose.Apply(old.Pose),Hint:p.Value.Hint))).ToArray();
        if(candidates.Length==0)return null; // wait for an independently anchored layer
        bool exactFactory=sighting.FactoryId!=0&&candidates.Any(c=>c.Old.FactoryId==sighting.FactoryId);
        if(exactFactory)candidates=candidates.Where(c=>c.Old.FactoryId==sighting.FactoryId).ToArray();
        else
        {
            // The shipped visual marker ranges (CubeGeometry/Block::LookupBlockInfo
            // 0x004E4C8C) distinguish cube types, not duplicate physical units.
            // Only accept fallback if the observed type is not ambiguous.
            if(candidates.Where(c=>c.Old.FactoryId!=0).Select(c=>c.Old.FactoryId).Distinct().Count()>1||
                layer.Objects.Values.Any(o=>o.IsNativeMarker&&o.Type==sighting.Type&&o.WorldObjectId!=sighting.WorldObjectId))
                return null;
        }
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
            exactFactory?"factory-id":"unique shipped cube marker type",prior.Hint);
    }
}
