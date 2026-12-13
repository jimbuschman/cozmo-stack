using Cozmo.Robot.Vision;
using Cozmo.Protocol;

namespace Cozmo.Robot;

internal sealed record CustomObjectSighting(uint ObjectId,CustomObjectDefinition Definition,uint OriginId,
    RoomPose Pose,double ZMm,Rotation3d Orientation,uint LastSeenTimestamp,bool Missing);
internal sealed record CustomObjectNotice(EngineRobot Owner,string Type,CustomObjectSighting Sighting,double? DistanceMm,double? BearingRad,uint Timestamp);

public sealed partial class CozmoEngine
{
    internal event Action<CustomObjectNotice>? C2CustomObjectChanged;
    internal void EmitCustomObjectNotice(CustomObjectNotice notice)
    {
        EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: {notice.Type} {notice.Sighting.Definition.Label} id={notice.Sighting.ObjectId}");
        QueueAppEvent(C2CustomObjectChanged,notice);
    }
}

public sealed partial class EngineRobot
{
    // Native definitions are per-BlockWorld: the constructor (0x0061BD08)
    // defines only the shipped cubes/charger; bridge reloads host definitions.
    internal CustomObjectDefinition[] C2CustomObjectDefinitions {get;set;}=[];
    private sealed class CustomMemory(CustomObjectSighting initial)
    {
        internal CustomObjectSighting Last=initial;
        internal RoomPose ReportedPose=initial.Pose;
        internal uint? LastSeenNotice,VisibleSince,LastVisible;
    }
    private readonly Dictionary<uint,CustomMemory> _customMemory=new();
    internal CustomObjectSighting[] C2CustomSightings=>_customMemory.Values.Select(m=>m.Last).ToArray();

    // Definition removal is a host C2 single-type adapter around native
    // UndefineAllCustomMarkerObjects 0x0061DC8C (all custom definitions).
    // Native same-type DefineObject deletes located instances 0x0061C1BC..1DE.
    internal void C2RetireCustomType(ObjectType type,BlockWorld world)
    {
        foreach(var id in _customMemory.Where(p=>p.Value.Last.Definition.Type==type).Select(p=>p.Key).ToArray())
            _customMemory.Remove(id);
        world.C2RemoveCustomType(type);
    }

    // Called under the world pose gate on actual confirmed object observation
    // 0x006211DC. This novelty policy is host-only; no extra localization.
    internal void C2ObserveCustom(ObservableObject obj)
    {
        if(obj.CustomDefinition is not {} definition||!Engine.Options.C2.CustomObjects||Lifetime.Destroying||!C2CustomObjectDefinitions.Any(d=>ReferenceEquals(d,definition)))return;
        using var world=obj.NativePose.GetWithRespectToRoot();
        var p=world.Translation;uint timestamp=obj.LastObservedTimestamp;
        var sighting=new CustomObjectSighting(obj.ObjectId,definition,obj.OriginId,new(p.X,p.Y,world.AngleAroundZ),p.Z,world.Quaternion,timestamp,false);
        bool link=false;
        if(!_customMemory.TryGetValue(obj.ObjectId,out var memory))
        {
            // Bounded host history; native IDs remain the command authority.
            if(_customMemory.Count>=128)_customMemory.Remove(_customMemory.OrderBy(kv=>kv.Value.Last.LastSeenTimestamp).First().Key);
            _customMemory[obj.ObjectId]=memory=new(sighting);link=true;
        }
        else
        {
            if(timestamp<=memory.Last.LastSeenTimestamp)return;
            if(memory.Last.OriginId!=sighting.OriginId){memory.ReportedPose=sighting.Pose;link=true;}
            else
            {
                var old=memory.ReportedPose;
                double delta=Math.Sqrt(Math.Pow(old.XMm-p.X,2)+Math.Pow(old.YMm-p.Y,2));
                double period=definition.Kind switch {"cube"=>Math.PI/2,"wall"=>Math.PI,_=>2*Math.PI};
                double yaw=Math.Abs(Math.IEEERemainder(sighting.Pose.HeadingRad-old.HeadingRad,period));
                if(delta>50||yaw>Math.PI/12)
                {
                    memory.ReportedPose=sighting.Pose;link=true;
                    CustomNotice("custom-object-moved",sighting);
                }
            }
            memory.Last=sighting;
        }
        if(link&&definition.PlaceLabel is {} placeLabel&&Engine.Options.C2.MapPlaces&&sighting.OriginId==CurrentOriginId)
        {
            var now=DateTimeOffset.UtcNow;
            var (place,change,failure)=Engine.RoomMap.LabelPlace(this,new RoomPlace(placeLabel,"linked marker: "+definition.Label,
                sighting.Pose,now,Source:"marker",Confidence:definition.Confidence,CreatedAt:now,LastConfirmedAt:now));
            Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: place link {placeLabel}: {change??failure}");
        }
        memory.VisibleSince=memory.LastVisible=null;
        if(memory.LastSeenNotice is null||timestamp-memory.LastSeenNotice.Value>=120000)
        {
            memory.LastSeenNotice=timestamp;
            CustomNotice("custom-object-seen",sighting);
        }
    }

    // Called from the native CheckForUnobservedObjects (0x00621C6C)
    // marker-mode result path, even after its native two-miss removal. Host
    // missing requires 2 seconds of fresh, stationary, in-range frustum evidence.
    internal void C2CheckCustomVisibility(CameraModel camera,uint timestamp,bool settled,double minMarkerPx)
    {
        if(!Engine.Options.C2.CustomObjects||Lifetime.Destroying)return;
        foreach(var memory in _customMemory.Values)
        {
            var remembered=memory.Last;
            if(remembered.Missing)continue;
            string? skip=!settled?"not settled":remembered.OriginId!=CurrentOriginId?"other origin":
                timestamp<=remembered.LastSeenTimestamp?"seen this frame":null;
            Pose3d? origin=null;
            if(skip is null&&(!TryGetNativeOriginOwner(CurrentOriginId,out origin)||origin is null))skip="no origin owner";
            if(skip is not null){CustomVisibilityLog(remembered.ObjectId,timestamp,skip);memory.VisibleSince=memory.LastVisible=null;continue;}
            var instance=ObservableObject.FromCustomDefinition(remembered.Definition);
            using var pose=new Pose3d(remembered.Orientation,new(remembered.Pose.XMm,remembered.Pose.YMm,remembered.ZMm),parent:origin);
            instance.SetPose(pose,-1,PoseState.Known);
            using var relative=new Pose3d();
            bool visible;string why;
            try
            {
                bool related=instance.NativePose.TryWithRespectTo(camera.Pose,relative);
                double range=related?relative.Translation.Length:double.NaN;
                var reason=NotVisibleReason.PoseProblem;
                // The marker-to-camera relation goes through the pose tree, as the
                // native CheckForUnobservedObjects does on the owned-pose path
                // (KnownMarker::IsVisibleFrom 0x0087E4A8, marker pose wrt camera
                // 0x0087E504). NOTHING_BEHIND is the last test (0x0087E87A), so it
                // means every visibility test passed: our check needs nothing behind.
                if(related&&range<=500)
                {
                    // The engine's image-border pads (BlockWorld.ObservationPads, as CheckForUnobservedObjects 0x006220E2 uses): with
                    // no pads, a light at the picture's edge counted as readable and was marked missing while the
                    // engine's own check said OutsideFieldOfView (LLM session 20261210-203827).
                    var (xPad,yPad)=BlockWorld.ObservationPads(relative.Translation,camera.Calibration,instance.Markers[0]);
                    instance.IsVisibleFrom(camera,BlockWorld.VisibilityNormalAngleRad,minMarkerPx,xPad,yPad,out reason,out _,ownedMarkerPoses:true);
                    if(reason==NotVisibleReason.NothingBehind)reason=NotVisibleReason.IsVisible;
                }
                visible=related&&range<=500&&reason==NotVisibleReason.IsVisible;
                why=!related?"no camera relation":range>500?FormattableString.Invariant($"range {range:F0} mm"):
                    FormattableString.Invariant($"range {range:F0} mm, {reason}");
            }
            finally{instance.DisposeCustomTemporary();}
            CustomVisibilityLog(remembered.ObjectId,timestamp,why);
            if(!visible){memory.VisibleSince=memory.LastVisible=null;continue;}
            if(memory.LastVisible is not uint prior||timestamp<=prior||timestamp-prior>750)memory.VisibleSince=timestamp;
            memory.LastVisible=timestamp;
            if(timestamp-memory.VisibleSince!.Value<2000)continue;
            memory.Last=remembered with {Missing=true};
            CustomNotice("custom-object-missing",memory.Last,timestamp);
        }
    }

    // Host diagnostic only (CUSTOM-OBJECT-STALE-1 robot run): why the missing
    // check did or did not count a frame; logged when the reason changes.
    private readonly Dictionary<uint,string> _customVisibilityWhy=new();
    private void CustomVisibilityLog(uint id,uint timestamp,string why)
    {
        if(_customVisibilityWhy.TryGetValue(id,out var last)&&last==why)return;
        _customVisibilityWhy[id]=why;
        Engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.CustomObjectsName}: missing check id={id} t={timestamp}: {why}"));
    }

    private void CustomNotice(string type,CustomObjectSighting sighting,uint? eventTimestamp=null)
    {
        double? distance=null,bearing=null;
        if(sighting.OriginId==CurrentOriginId)
        {
            using var here=GetCheckedMainPose().GetWithRespectToRoot();
            double dx=sighting.Pose.XMm-here.Translation.X,dy=sighting.Pose.YMm-here.Translation.Y;
            distance=Math.Sqrt(dx*dx+dy*dy);
            double a=Math.Atan2(dy,dx)-here.AngleAroundZ;
            bearing=Math.Atan2(Math.Sin(a),Math.Cos(a));
        }
        Engine.EmitCustomObjectNotice(new(this,type,sighting,distance,bearing,eventTimestamp??sighting.LastSeenTimestamp));
    }
}
