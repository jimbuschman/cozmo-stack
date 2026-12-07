using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Driver judgment, not a visual match or a fabricated pair of misses.
    // Native GetLastVisuallyMatchedTime 0x00507824..0x0050783A.
    private Task<CommandResult> MarkObjectGone(uint id,string reason,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine=Robot.Engine;
        using var lease=engine.EnterSynchronousOwner();
        if(!engine.Options.C2.MarkGone)return Task.FromResult(Refused("C2:mark-gone disabled"));
        if(string.IsNullOrWhiteSpace(reason)||reason.Any(char.IsControl))
            return Task.FromResult(Refused("A nonempty, single-line driver reason is required"));
        if(!engine.IsReadyDelivered||engine.Robot is not {Lifetime.Destroying:false,HasExternalInterface:true,StoredState:not null,CarryingOwner:not null} owner)
            return Task.FromResult(CommandResult.NotReady());
        var world=Robot.LocalizationWorld;
        using var mutation=world.EnterPoseMutation();
        var target=world.GetLocatedObjectByIdHelper(id);
        if(target is null||target.OriginId!=owner.CurrentOriginId)
            return Task.FromResult(Refused("Object is not located in the current origin"));
        if(target.Family==ObjectFamily.Charger)return Task.FromResult(Refused("Cannot mark a charger gone"));
        if(target.Family is not (ObjectFamily.LightCube or ObjectFamily.CustomObject))
            return Task.FromResult(Refused("Only a located light cube or custom marker object is supported"));
        string? Block()
        {
            if(token.IsCancellationRequested)return "cancelled";
            if(!ReferenceEquals(engine.Robot,owner)||owner.Lifetime.Destroying||
               owner.CurrentOriginId!=target.OriginId||!ReferenceEquals(world.GetLocatedObjectByIdHelper(id),target))
                return "robot, origin or object changed";
            if(owner.CarryingOwner?.IsCarryingObjectId(id)!=false)return "object is carried";
            if(world.DockingObjectId?.Invoke()==id)return "object is the docking target";
            if(target.CustomDefinition is {} def&&customNavigation.Contains((owner,def.Type)))return "custom object has active navigation or pickup";
            if(owner.StoredState is not {} state)return "robot timestamp unavailable";
            // The native candidate gate reads the confirmer entry, not a
            // driver-facing remembered object's report. Refuse future stamps
            // too. No fake timestamp, miss count, or vision update.
            uint seen=world.EntryFor(id)?.LastVisuallyMatchedTime??target.LastObservedTimestamp;
            if(unchecked((int)(state.Timestamp-seen))<=1000||unchecked((int)(state.Timestamp-target.LastObservedTimestamp))<=1000)return "object was visually matched within the last second";
            return null;
        }
        if(Block() is {} denied)return Task.FromResult(Refused(denied));
        // Native MarkObjectUnknown 0x00507128, called on a second miss at
        // 0x0050702E. This explicit judgement names one object: use the native
        // propagate=false branch (0x00507162); don't assert other stacked
        // objects are absent. Native 0x52 broadcast 0x005073AA..0x005073B8
        // and DeleteLocatedObjects 0x005073F4 own map/pose/reaction cleanup.
        var removed=world.MarkObjectUnknown(target,false,owner,()=>Block() is null,driverReason:reason.Trim());
        if(!removed.Any(o=>o.ObjectId==id))return Task.FromResult(Refused("Native unknown path did not remove the current object"));
        engine.EmitStackLog($"C2:mark-gone object={id} reason={reason.Trim()}");
        return Task.FromResult(CommandResult.Confirmed(new {objectId=id,source="driver-judgement",reason=reason.Trim(),located=false}));
    }
}
