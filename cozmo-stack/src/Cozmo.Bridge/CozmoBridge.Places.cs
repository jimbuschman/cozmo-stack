using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // New LLM tool, not an engine landmark or a new path planner. Pose comes
    // from publication (0x005180E2..0x00518160), pixel floor estimates from the
    // stamped calibrated exposure; native GotoPose 0x0052A11C..0x0052A20C
    // and ctor 0x0055A3D4 remain the only driving path.
    private CommandResult? PlaceOwner(out EngineRobot? owner,out WorldPose? pose)
    {
        owner=Robot.Engine.Robot;pose=null;
        if(!Robot.Engine.Options.C2.MapPlaces)return Refused("C2:map-places disabled");
        if(owner is null || owner.Lifetime.Destroying || (pose=ReadWorldPose()) is null || pose.OriginId!=owner.CurrentOriginId)
            return CommandResult.NotReady();
        return null;
    }

    private Task<CommandResult> LabelPlace(BridgeArguments args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(PlaceOwner(out var owner,out var pose) is { } refused)return Task.FromResult(refused);
        string name=args.Text("name").Trim();string? note=args.OptionalText("note");
        bool? keepOut=args.OptionalFlag("keepOut");float? radius=args.OptionalNumber("radiusMm");
        if((keepOut==true)!=radius.HasValue)return Task.FromResult(Refused("Supply keepOut:true and radiusMm (10–1000) together; keepOut:false clears the zone"));
        if(keepOut==true&&!Robot.Engine.Options.C2.ObstacleMemory)return Task.FromResult(Refused("C2:map-obstacle-memory disabled"));
        var point=new RoomPose(pose!.XMm,pose.YMm,pose.HeadingRad);
        double? pixelError=0;
        double? drift=owner!.Engine.Options.C2.MapReanchor?owner.C2Drift.Snapshot().EstimateMm:null;
        int? x=args.OptionalInt("x"),y=args.OptionalInt("y");
        bool hasImage=args.OptionalUInt("imageId") is uint;
        if(hasImage || x.HasValue || y.HasValue)
        {
            if(args.OptionalUInt("imageId") is not uint image || x is not int px || y is not int py)
                return Task.FromResult(Refused("imageId, x and y must be supplied together to label a floor point"));
            var (estimate,failure)=ResolveGroundPixel(owner!,image,px,py);
            if(estimate is null)return Task.FromResult(Refused(failure??"floor projection failed"));
            point=new(estimate.Projection.Point.X,estimate.Projection.Point.Y,estimate.WorldHeadingRad);
            pixelError=estimate.Projection.OnePixelUncertaintyMm;
            drift=estimate.DriftEstimateMm;
        }
        var now=timeProvider.GetUtcNow();
        var uncertainty=pixelError+drift;
        var place=new RoomPlace(name,note,point,now,Source:"llm",Confidence:0.5,
            CreatedAt:now,LastConfirmedAt:now,UncertaintyMm:uncertainty,KeepOut:keepOut==true,KeepOutRadiusMm:radius);
        if(!place.Valid)return Task.FromResult(Refused("Place name must be nonempty, at most 32 characters/64 UTF-8 bytes and contain no control characters"));
        var (saved,change,labelFailure)=Robot.Engine.RoomMap.LabelPlace(owner!,place,updateKeepOut:keepOut.HasValue);
        if(saved is null)return Task.FromResult(Refused(labelFailure??"Place could not be labelled"));
        // Creation is not an encounter. Arm only if already outside the
        // leave radius; otherwise require an actual leave and return.
        if(!ReferenceEquals(nearbyPlaceOwner,owner)){nearbyPlaceState.Clear();nearbyPlaceOwner=owner;}
        if(change=="created")nearbyPlaceState[saved.Place.PlaceId]=(RelativePlace(saved,pose!) is {DistanceMm:>400},null);
        if(change=="moved")Add("place-moved",new { saved.Place.PlaceId,saved.Place.Name,saved.Place.Source,place=saved });
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapPlacesName}: {change} {name} in origin {owner.CurrentOriginId}");
        return Task.FromResult(CommandResult.Confirmed(new {place=saved,change}));
    }

    // Relative geometry from published engine pose and anchored host labels.
    private sealed record NearbyPlace(Guid PlaceId,string Name,string Source,double Confidence,double DistanceMm,
        double BearingRad,double? UncertaintyMm);
    private static NearbyPlace? RelativePlace(MappedPlace place,WorldPose here)
    {
        if(place.CurrentPose is not {} at)return null;
        var dx=at.XMm-here.XMm;var dy=at.YMm-here.YMm;
        double distance=Math.Sqrt(dx*dx+dy*dy);
        double bearing=Math.Atan2(dy,dx)-here.HeadingRad;
        return new(place.Place.PlaceId,place.Place.Name,place.Place.Source,place.Place.Confidence,distance,
            distance<1e-6?0:Math.Atan2(Math.Sin(bearing),Math.Cos(bearing)),place.Place.UncertaintyMm);
    }
    private NearbyPlace[] NearbyPlaces(EngineRobot owner,WorldPose here,double radius,int limit)=>
        Robot.Engine.RoomMap.Places(owner).Select(p=>RelativePlace(p,here)).OfType<NearbyPlace>()
            .Where(p=>p.DistanceMm<=radius).OrderBy(p=>p.DistanceMm).Take(limit).ToArray();

    private Task<CommandResult> ListPlaces(int offset,int limit,bool near,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(PlaceOwner(out var owner,out var pose) is { } refused)return Task.FromResult(refused);
        var places=Robot.Engine.RoomMap.Places(owner);
        if(near)places=places.Where(p=>RelativePlace(p,pose!) is {DistanceMm:<=1000})
            .OrderBy(p=>RelativePlace(p,pose!)!.DistanceMm).ToArray();
        var page=places.Skip(offset).Take(limit).ToArray();
        return Task.FromResult(CommandResult.Confirmed(new {places=page,total=places.Length,offset,limit,nextOffset=offset+page.Length<places.Length?offset+page.Length:(int?)null}));
    }

    private Task<CommandResult> ConfirmPlace(BridgeArguments args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(PlaceOwner(out var owner,out _) is { } refused)return Task.FromResult(refused);
        string? label=args.OptionalText("label")?.Trim(),idText=args.OptionalText("placeId");
        if((label is null)==(idText is null))return Task.FromResult(Refused("Supply exactly one of label or placeId"));
        Guid? id=null;
        if(idText is not null)
        {
            if(!Guid.TryParse(idText,out var parsed)||parsed==Guid.Empty)return Task.FromResult(Refused("placeId must be a valid saved GUID"));
            id=parsed;
        }
        uint? imageId=args.OptionalUInt("imageId");
        if(imageId is uint image)
        {
            lock(cameraGate)
            {
                CullReturnedImages(timeProvider.GetUtcNow());
                if(!returnedImages.TryGetValue(image,out var captured)||!ReferenceEquals(captured.Owner,owner)||captured.Origin!=owner!.CurrentOriginId)
                    return Task.FromResult(Refused("Image is unknown, expired or belongs to another origin"));
            }
        }
        bool present=args.Flag("present");var (place,failure)=Robot.Engine.RoomMap.ConfirmPlace(owner!,id,label,present,timeProvider.GetUtcNow());
        if(place is null)return Task.FromResult(Refused(failure??"Place not found"));
        if(!present)Add("place-missing",new {place.Place.PlaceId,place.Place.Name,source="llm",imageId,place.Place.MissingCount});
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapPlacesName}: LLM reported {place.Place.Name} present={present}");
        return Task.FromResult(CommandResult.Confirmed(new {place,present,source="llm",imageId}));
    }

    // Host novelty policy: 300 mm, +/-60 degrees, leave >400 mm to
    // re-arm, and at least two minutes between notifications for one place.
    private readonly Dictionary<Guid,(bool Armed,DateTimeOffset? Last)> nearbyPlaceState=new();
    private EngineRobot? nearbyPlaceOwner;
    private void OnPlaceState(EngineRobotState state)
    {
        MaybeScheduleFrontierForState(state);
        if(!Robot.Engine.Options.C2.MapPlaces)return;
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        // RobotStatePublished runs after Robot::Update (0x0052F6E4..0x0052F716).
        // Raw device StateUpdated precedes the pose-history update and could
        // announce the previous position. Ignore retired or superseded reports.
        if(PlaceOwner(out var owner,out var here) is not null||!ReferenceEquals(owner!.LastPublishedState,state)||
            state.Pose.OriginId!=here!.OriginId)return;
        if(!ReferenceEquals(nearbyPlaceOwner,owner)){nearbyPlaceState.Clear();nearbyPlaceOwner=owner;}
        var all=Robot.Engine.RoomMap.Places(owner);
        var ids=all.Select(p=>p.Place.PlaceId).ToHashSet();
        foreach(var old in nearbyPlaceState.Keys.Where(id=>!ids.Contains(id)).ToArray())nearbyPlaceState.Remove(old);
        var now=timeProvider.GetUtcNow();
        foreach(var place in all)
        {
            if(RelativePlace(place,here!) is not {} relative)continue;
            var id=relative.PlaceId;
            var visit=nearbyPlaceState.TryGetValue(id,out var prior)?prior:(Armed:true,Last:(DateTimeOffset?)null);
            if(relative.DistanceMm>400)visit.Armed=true;
            if(visit.Armed && relative.DistanceMm<=300 && Math.Abs(relative.BearingRad)<=Math.PI/3 &&
                (visit.Last is null||now-visit.Last.Value>=TimeSpan.FromMinutes(2)))
            {
                visit=(false,now);
                Add("place-nearby",relative,here!.RobotTimestamp);
            }
            nearbyPlaceState[id]=visit;
        }
    }

    private Task<CommandResult> ForgetPlace(string name,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();name=name.Trim();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(PlaceOwner(out var owner,out _) is { } refused)return Task.FromResult(refused);
        int count=Robot.Engine.RoomMap.ForgetPlace(owner!,name);
        if(count==0)return Task.FromResult(Refused("No place with that name"));
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapPlacesName}: forgot {name} ({count} labels)");
        return Task.FromResult(CommandResult.Confirmed(new {name,forgotten=count}));
    }

    private async Task<CommandResult> GoToPlace(string name,float stopShortMm,bool faceIt,CancellationToken token)
    {
        name=name.Trim();var engine=Robot.Engine;EngineRobot? original=null;int attempts=0;
        CommandResult Finish(CommandResult result,string reason,MappedPlace? target)
        {
            using var gate=engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
            var here=ReferenceEquals(original,engine.Robot)?ReadWorldPose():null;
            string where=here is null?"at an unknown pose":FormattableString.Invariant($"at ({here.XMm:F0}, {here.YMm:F0}) mm in origin {here.OriginId}");
            string detail=$"Stopped {where}: {reason}.";
            engine.EmitStackLog($"{CozmoC2Settings.MapPlacesName}: {detail}");
            return result with {Detail=detail,Report=new {name,attempts,target,lastPose=here,reason,stopShortMm,faceIt,uncertaintyMm=target?.Place.UncertaintyMm}};
        }
        string? Block(EngineRobot owner)
        {
            if(!ReferenceEquals(original,owner)||owner.Lifetime.Destroying)return "robot owner changed";
            if(Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads)return "robot is off treads";
            if(Robot.Sensors.CliffDetectedByEvent||Robot.Sensors.CliffDetectedNow)return "cliff detected";
            if(!Robot.Sensors.CliffSensorEnabled||owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.CliffDetected)!=true)
                return "cliff protection disabled";
            if(Robot.Sensors.OnChargerContacts||Robot.Sensors.OnChargerPlatform)return "robot on charger";
            if(owner.ActionList.ExternalActionsDisabled)return "external actions disabled by a reaction";
            return null;
        }
        MappedPlace? target=null;
        for(int attempt=0;attempt<2;attempt++)
        {
            Task<AiDriveActionResult> drive;
            uint origin;
            using(engine.EnterSynchronousOwner())
            using(Robot.LocalizationWorld.EnterPoseMutation())
            {
                token.ThrowIfCancellationRequested();
                if(PlaceOwner(out var owner,out var here) is { } refused)return Finish(refused,refused.Detail??"robot unavailable",target);
                original??=owner;
                var matches=engine.RoomMap.Places(owner).Where(p=>string.Equals(p.Place.Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(matches.Length!=1)return Finish(Refused(matches.Length==0?"Place not found":"Place name is ambiguous"),matches.Length==0?"place not found":"place name is ambiguous",null);
                target=matches[0];origin=owner!.CurrentOriginId;
                if(target.CurrentPose is not { } destination)return Finish(Refused("Place origin is not anchored to the current map"),"place origin is not anchored to the current map",target);
                if(Block(owner) is { } blocked)return Finish(Refused(blocked),blocked,target);
                // Stop on the near side, never back away just to attain the margin.
                double dx=destination.XMm-here!.XMm,dy=destination.YMm-here.YMm;
                double distance=Math.Sqrt(dx*dx+dy*dy);
                double heading=distance<1e-6?here.HeadingRad:Math.Atan2(dy,dx);
                double travel=Math.Max(0,distance-stopShortMm);
                double x=here.XMm+travel*Math.Cos(heading),y=here.YMm+travel*Math.Sin(heading);
                attempts++;
                drive=Robot.Motion.QueueAiGotoPoseAsync((float)x,(float)y,(float)(faceIt?heading:destination.HeadingRad),token);
            }
            var result=await FromAction(drive).ConfigureAwait(false);
            using(engine.EnterSynchronousOwner())
            {
                if(!ReferenceEquals(original,engine.Robot)||original!.Lifetime.Destroying)
                    return Finish(result with {Status="owner-retired",OwnerRetired=true},"robot owner changed during navigation",target);
                if(original.CurrentOriginId!=origin)
                    return Finish(result with {Status="unknown"},"pose origin changed during navigation",target);
                if(result.EngineResult==0)return Finish(result,"native pose drive completed",target);
                if(attempt>0||result.EngineResult!=(uint)ActionResult.PathPlanningFailedAbort||Block(original) is not null||token.IsCancellationRequested)
                    return Finish(result,result.Detail??"native pose drive failed",target);
            }
            // Host skill policy: one fresh, guarded native turn/camera sweep on a
            // planning refusal, then resolve the same label again against the current
            // origin graph. No blind retry after cancellation or a safety failure.
            var scan=await LookAround(4,null,true,token,waitForStill:true,markLooked:false).ConfigureAwait(false);
            if(scan.Metadata.GetProperty("status").GetString()!="completed")
                return Finish(result,"fresh look-around stopped: "+scan.Metadata.GetProperty("stopReason").GetString(),target);
        }
        return Finish(Refused("Navigation exhausted"),"navigation exhausted",target);
    }
}
