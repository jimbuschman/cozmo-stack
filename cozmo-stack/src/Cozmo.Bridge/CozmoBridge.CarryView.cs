using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private int carryLookInFlight;

    private async Task<CommandResult> PickupWithCarryView(uint objectId,bool driveToObject,CancellationToken token)
    {
        var engine=Robot.Engine;
        var owner=engine.Robot;
        (EngineRobot Owner,ObjectType Type)? reservation=null;
        Task<AiPickupActionResult> pending;
        using(engine.EnterSynchronousOwner())
        {
            if(owner is not null&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(objectId) is {} target&&target.C2Pickable(owner))
            {
                reservation=(owner,target.Type);
                if(!customNavigation.Add(reservation.Value))return Refused("Custom object already has an active navigation or pickup");
            }
            pending=Robot.Motion.QueueAiPickupCubeAsync(objectId,driveToObject,token);
        }
        try
        {
        var pickup=await FromAction(pending).ConfigureAwait(false);
        bool custom=owner is not null&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(objectId)?.C2Pickable(owner)==true;
        if((!engine.Options.C2.CarryGuard&&!custom) || pickup.EngineResult!=0 || pickup.OwnerRetired==true ||
            owner is null || !ReferenceEquals(engine.Robot,owner) || owner.CarryingOwner?.CarriedObjectId!=objectId)
            return pickup;
        return await SettleCarryHeight(owner,pickup,token).ConfigureAwait(false);
        }
        finally
        {
            if(reservation is {} item)using(engine.EnterSynchronousOwner())customNavigation.Remove(item);
        }
    }

    private async Task<CommandResult> SettleCarryHeight(EngineRobot owner,CommandResult result,CancellationToken token)
    {
        var engine=Robot.Engine;
        Task<AiLiftActionResult>? motion=null;
        float carryHeight=C2CarryView.CarryHeightMm;
        bool custom=false;
        using(engine.EnterSynchronousOwner())
        {
            if(!ReferenceEquals(engine.Robot,owner)||owner.Lifetime.Destroying||
                owner.StoredState is not {} state || !owner.C2CarryGuardActive && owner.CarryingOwner?.IsCarryingObject!=true)
                return result with {Detail="Carry-height not changed: original load/state unavailable"};
            if(owner.CarryingOwner?.CarriedObjectId is uint id&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is {} load&&load.C2Pickable(owner))
            {custom=true;carryHeight=load.CustomDefinition!.CarryLiftMm;}
            if(custom?Math.Abs(state.LiftHeightMm-carryHeight)<=1:state.LiftHeightMm<=carryHeight+1)
                return custom?result with {Report=new {carriedObjectId=owner.CarryingOwner?.CarriedObjectId,carryHeightMm=carryHeight,holdConfirmed=true,verification="engine pickup; no radio/accelerometer"}}:result;
            if(Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||Robot.Sensors.CliffDetectedNow||
                Robot.Sensors.CliffDetectedByEvent||!Robot.Sensors.CliffSensorEnabled||
                owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected)!=true||owner.ActionList.ExternalActionsDisabled||
                Robot.Sensors.OnChargerContacts||Robot.Sensors.OnChargerPlatform)
                return result with {Detail="Carry-height not changed: safety state prevents lowering"};
            // Use native MoveLiftToHeightAction, 0x0054905E..0x00549140.
            // Never replace the native low dock/put-down command or reactively
            // override a safety behavior. An arbitrary load's retention is not known.
            motion=Robot.Motion.QueueAiLiftHeightAsync(carryHeight,token);
        }
        var lift=await motion.ConfigureAwait(false);
        return result with {Detail=lift.EngineResult==0?$"Load moved to C2 carry height {carryHeight} mm; load retention must be observed":
            "Carry-height move did not complete: "+lift.Detail,
            Report=new {carrying=owner.C2CarryGuard.Carrying,carriedObjectId=owner.CarryingOwner?.CarriedObjectId,note=owner.C2CarryGuard.Note,carryHeightMm=carryHeight,holdConfirmed=custom?(bool?)true:null,verification=custom?"engine pickup; no radio/accelerometer":null,
                carryHeightEngineResult=lift.EngineResult,carryHeightOwnerRetired=lift.OwnerRetired}};
    }

    internal async Task<PersonSkillReply> LookWhileCarrying(float headRadians,int imageCount,CancellationToken token)
    {
        var engine=Robot.Engine;
        var images=new List<BridgeCameraImage>();
        var stages=new List<object>();
        uint? objectId=null;bool declared=false,lowered=false,restored=false;
        C2CarryViewReport? clamp=null;
        PersonSkillReply Finish(string? reason)
        {
            bool? loadConfirmed=declared && objectId is null?null:restored;
            string summary=reason is null?"Look while carrying completed.":"Look while carrying stopped: "+reason+".";
            if(declared && objectId is null)summary+=" The stack cannot confirm that the unmarked load is still held.";
            var report=JsonSerializer.SerializeToElement(new {status=reason is null?"completed":"interrupted",
                success=reason is null,reason,summary,objectId,unmarked=declared&&objectId is null,lowered,restored,
                loadConfirmed,carryHeightMm=C2CarryView.CarryHeightMm,headClamp=clamp,stages,
                images=images.Select(i=>i.Metadata)},Json);
            return new(report,images.ToArray(),reason is not null);
        }
        if(!engine.Options.C2.CarryGuard)return Finish("C2:carry-guard is disabled");
        if(!float.IsFinite(headRadians)||imageCount is <1 or >4)return Finish("head angle must be finite and imageCount 1 through 4");
        if(Interlocked.CompareExchange(ref carryLookInFlight,1,0)!=0)return Finish("another carry look is in progress");
        try
        {
            using var scope=BeginPersonSkill(token,out var failure);
            if(scope is null)return Finish(failure);
            var owner=scope.Owner;
            uint origin=owner.CurrentOriginId;
            Task<CommandResult> down;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} blocked)return Finish(blocked);
                objectId=owner.CarryingOwner?.CarriedObjectId;declared=owner.C2CarryGuardActive;
                if(objectId is null&&!declared)return Finish("not carrying a known or declared load");
                if(objectId is uint customId&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(customId)?.C2Pickable(owner)==true)
                    return Finish("custom grip load must stay at configured carry height; use clamped head movement");
                // Known load: native PlaceObjectOnGround; unmarked load:
                // native LowDock height 32 mm (0x0054905E). No turn or drive
                // when unmarked, so the lift stays under the declared load.
                down=objectId is not null?PutDown(scope.Token):
                    FromAction(Robot.Motion.QueueAiLiftHeightAsync(CozmoMotion.LowDockHeightMm,scope.Token));
            }
            var placed=await down.ConfigureAwait(false);stages.Add(new {stage="set-down",result=placed});
            Task<AiHeadActionResult> head;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} blocked)return Finish(blocked);
                lowered=placed.EngineResult==0&&placed.OwnerRetired!=true;
                if(!lowered)return Finish("set-down failed: "+placed.Detail);
                if(objectId is not null && owner.CarryingOwner?.IsCarryingObject==true)
                    return Finish("native carrying still set after placement");
                head=Robot.Motion.QueueAiHeadAngleAsync(headRadians,scope.Token);
            }
            var looked=await head.ConfigureAwait(false);clamp=looked.CarryView;stages.Add(new {stage="head",result=looked});
            if(looked.EngineResult!=0||looked.OwnerRetired)return Finish("head move failed: "+looked.Detail);
            for(int i=0;i<imageCount;i++)
            {
                uint stamp;CameraFrame? previous;
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} blocked)return Finish(blocked);
                    if(owner.StoredState is not {} state)return Finish("no state after head move");
                    stamp=state.Timestamp;lock(cameraGate)previous=receivedCamera?.Frame;
                }
                var selected=await WaitSettledCamera(owner,origin,stamp,previous,scope.Token,preferReports:true).ConfigureAwait(false);
                var image=GetCameraImageCore(false,true,out var pose,selected);
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} blocked)return Finish(blocked);
                    if(pose is not {Failure:null,Position:not null}||!ReferenceEquals(pose.Owner,owner)||pose.Origin!=origin)
                        return Finish("fresh frame has no matching pose");
                }
                images.Add(image);
            }
            // Lower head before lifting so the camera does not enter the
            // lift's occluded upper range while lifting. No automatic retry.
            Task<AiHeadActionResult> neutral;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} blocked)return Finish(blocked);
                neutral=Robot.Motion.QueueAiHeadAngleAsync(0,scope.Token);
            }
            var neutralResult=await neutral.ConfigureAwait(false);
            stages.Add(new {stage="lower-head",result=neutralResult});
            if(neutralResult.EngineResult!=0||neutralResult.OwnerRetired)return Finish("head return failed: "+neutralResult.Detail);
            Task<CommandResult> raise;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} blocked)return Finish(blocked);
                if(objectId is null && !owner.C2CarryGuardActive)return Finish("unmarked carry declaration cleared");
                raise=objectId is {} id?PickupWithCarryView(id,true,scope.Token):
                    FromAction(Robot.Motion.QueueAiLiftHeightAsync(C2CarryView.CarryHeightMm,scope.Token));
            }
            var picked=await raise.ConfigureAwait(false);stages.Add(new {stage="restore-load",result=picked});
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} blocked)return Finish(blocked);
                restored=picked.EngineResult==0&&picked.OwnerRetired!=true&&
                    (objectId is {} id?owner.CarryingOwner?.CarriedObjectId==id:owner.C2CarryGuardActive);
            }
            if(restored&&picked.Report is not null)
            {
                var report=JsonSerializer.SerializeToElement(picked.Report,Json);
                if(report.TryGetProperty("carryHeightEngineResult",out var liftResult) &&
                    (liftResult.ValueKind!=JsonValueKind.Number || liftResult.GetUInt32()!=0))
                    return Finish("load restored but carry-height move failed: "+picked.Detail);
            }
            return Finish(restored?null:"load restore failed: "+picked.Detail);
        }
        catch(OperationCanceledException){return Finish("cancelled; load may remain set down");}
        catch(InvalidOperationException error){return Finish(error.Message);}
        finally{Volatile.Write(ref carryLookInFlight,0);}
    }
}
