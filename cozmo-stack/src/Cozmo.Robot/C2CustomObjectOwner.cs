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
            if(remembered.Missing||!settled||remembered.OriginId!=CurrentOriginId||
                timestamp<=remembered.LastSeenTimestamp||!TryGetNativeOriginOwner(CurrentOriginId,out var origin)||origin is null)
            {memory.VisibleSince=memory.LastVisible=null;continue;}
            var instance=ObservableObject.FromCustomDefinition(remembered.Definition);
            using var pose=new Pose3d(remembered.Orientation,new(remembered.Pose.XMm,remembered.Pose.YMm,remembered.ZMm),parent:origin);
            instance.SetPose(pose,-1,PoseState.Known);
            using var relative=new Pose3d();
            bool visible;
            try
            {
                visible=instance.NativePose.TryWithRespectTo(camera.Pose,relative)&&relative.Translation.Length<=500&&
                    instance.IsVisibleFrom(camera,BlockWorld.VisibilityNormalAngleRad,minMarkerPx,0,0,out _,requireSomethingBehind:false);
            }
            finally{instance.DisposeCustomTemporary();}
            if(!visible){memory.VisibleSince=memory.LastVisible=null;continue;}
            if(memory.LastVisible is not uint prior||timestamp<=prior||timestamp-prior>750)memory.VisibleSince=timestamp;
            memory.LastVisible=timestamp;
            if(timestamp-memory.VisibleSince!.Value<2000)continue;
            memory.Last=remembered with {Missing=true};
            CustomNotice("custom-object-missing",memory.Last,timestamp);
        }
    }

    // C2 host navigation adapter: native DriveToObject turns and verifies on
    // arrival (0x00559392, 0x0054AED8); the native verifier failure is 0x0300001D.
    // Do not erase another observation that arrived after verification began.
    internal void C2MarkNavigationMissing(uint id,uint origin,CustomObjectDefinition definition,uint lastSeen)
    {
        if(Lifetime.Destroying||!ReferenceEquals(this,Engine.Robot)||CurrentOriginId!=origin||
            !_customMemory.TryGetValue(id,out var memory)||memory.Last.Missing||
            memory.Last.OriginId!=origin||!ReferenceEquals(memory.Last.Definition,definition)||
            memory.Last.LastSeenTimestamp!=lastSeen)return;
        memory.Last=memory.Last with {Missing=true};
        memory.VisibleSince=memory.LastVisible=null;
        CustomNotice("custom-object-missing",memory.Last,StoredState?.Timestamp);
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
