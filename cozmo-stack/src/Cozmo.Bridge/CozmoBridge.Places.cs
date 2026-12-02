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
        var point=new RoomPose(pose!.XMm,pose.YMm,pose.HeadingRad);
        int? x=args.OptionalInt("x"),y=args.OptionalInt("y");
        bool hasImage=args.OptionalUInt("imageId") is uint;
        if(hasImage || x.HasValue || y.HasValue)
        {
            if(args.OptionalUInt("imageId") is not uint image || x is not int px || y is not int py)
                return Task.FromResult(Refused("imageId, x and y must be supplied together to label a floor point"));
            var (estimate,failure)=ResolveGroundPixel(owner!,image,px,py);
            if(estimate is null)return Task.FromResult(Refused(failure??"floor projection failed"));
            point=new(estimate.Projection.Point.X,estimate.Projection.Point.Y,estimate.WorldHeadingRad);
        }
        var place=new RoomPlace(name,note,point,timeProvider.GetUtcNow());
        if(!place.Valid)return Task.FromResult(Refused("Place name must be nonempty, at most 32 characters/64 UTF-8 bytes and contain no control characters"));
        if(!Robot.Engine.RoomMap.TryLabelPlace(owner!,place))return Task.FromResult(Refused("A place with that name already exists; forget it explicitly before relabelling"));
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapPlacesName}: labelled {name} in origin {owner!.CurrentOriginId}");
        return Task.FromResult(CommandResult.Confirmed(new {place=Robot.Engine.RoomMap.Places(owner).Single(p=>p.Place.Name==name)}));
    }

    private Task<CommandResult> ListPlaces(int offset,int limit,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(PlaceOwner(out var owner,out _) is { } refused)return Task.FromResult(refused);
        var places=Robot.Engine.RoomMap.Places(owner);
        var page=places.Skip(offset).Take(limit).ToArray();
        return Task.FromResult(CommandResult.Confirmed(new {places=page,total=places.Length,offset,limit,nextOffset=offset+page.Length<places.Length?offset+page.Length:(int?)null}));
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

    private async Task<CommandResult> GoToPlace(string name,CancellationToken token)
    {
        name=name.Trim();var engine=Robot.Engine;EngineRobot? original=null;int attempts=0;
        CommandResult Finish(CommandResult result,string reason,MappedPlace? target)
        {
            using var gate=engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
            var here=ReferenceEquals(original,engine.Robot)?ReadWorldPose():null;
            string where=here is null?"at an unknown pose":FormattableString.Invariant($"at ({here.XMm:F0}, {here.YMm:F0}) mm in origin {here.OriginId}");
            string detail=$"Stopped {where}: {reason}.";
            engine.EmitStackLog($"{CozmoC2Settings.MapPlacesName}: {detail}");
            return result with {Detail=detail,Report=new {name,attempts,target,lastPose=here,reason}};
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
                if(PlaceOwner(out var owner,out _) is { } refused)return Finish(refused,refused.Detail??"robot unavailable",target);
                original??=owner;
                var matches=engine.RoomMap.Places(owner).Where(p=>string.Equals(p.Place.Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(matches.Length!=1)return Finish(Refused(matches.Length==0?"Place not found":"Place name is ambiguous"),matches.Length==0?"place not found":"place name is ambiguous",null);
                target=matches[0];origin=owner!.CurrentOriginId;
                if(target.CurrentPose is not { } destination)return Finish(Refused("Place origin is not anchored to the current map"),"place origin is not anchored to the current map",target);
                if(Block(owner) is { } blocked)return Finish(Refused(blocked),blocked,target);
                attempts++;
                drive=Robot.Motion.QueueAiGotoPoseAsync((float)destination.XMm,(float)destination.YMm,(float)destination.HeadingRad,token);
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
            var scan=await LookAround(4,null,true,token,waitForStill:true).ConfigureAwait(false);
            if(scan.Metadata.GetProperty("status").GetString()!="completed")
                return Finish(result,"fresh look-around stopped: "+scan.Metadata.GetProperty("stopReason").GetString(),target);
        }
        return Finish(Refused("Navigation exhausted"),"navigation exhausted",target);
    }
}
