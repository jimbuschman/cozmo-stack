using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private int carryLookInFlight;
    internal const string FirmwareLiftConfirmation = "firmware lift-load reported while carried";
    private (WeakReference<EngineRobot> Owner, PickupLoadEvidence Evidence)? customPickupLoad;

    // The DA byte reports load, not object identity. Correlate only with the
    // exact successful pickup's carry generation and a fresh settled F0
    // (RobotState M2-012; lift angle 0x0051295E..6A / height 0x00516F64).
    internal static bool CustomLoadConfirmed(PickupLoadEvidence? evidence,uint objectId,uint origin,
        (uint? Id,ulong Generation) identity,RobotState state,uint frameTimestamp,float carryHeight)
        => evidence is {HasLoad:true} load && load.ObjectId==objectId && load.Origin==origin &&
           identity.Id==objectId && identity.Generation==load.CarryGeneration && state.PoseOriginId==origin &&
           unchecked((int)(frameTimestamp-load.CompletionTimestamp))>0 &&
           unchecked((int)(state.Timestamp-frameTimestamp)) is >=0 and <=OutcomeConfirmationWindowMs &&
           state.Has(RobotStatusFlag.IsCarryingBlock) && state.Has(RobotStatusFlag.LiftInPos) &&
           !state.Has(RobotStatusFlag.IsPickingOrPlacing|RobotStatusFlag.IsPickedUp|RobotStatusFlag.IsFalling) && Math.Abs(state.LiftHeightMm-carryHeight)<=1;

    private async Task<CommandResult> PickupWithCarryView(uint objectId,bool driveToObject,CancellationToken token)
    {
        var engine=Robot.Engine;
        var owner=engine.Robot;
        (EngineRobot Owner,ObjectType Type)? reservation=null;
        CustomObjectDefinition? customDefinition=null;
        Task<AiPickupActionResult> pending;
        using(engine.EnterSynchronousOwner())
        {
            if(owner is not null&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(objectId) is {} target&&target.C2Pickable(owner))
            {
                reservation=(owner,target.Type);customDefinition=target.CustomDefinition;
                if(!customNavigation.Add(reservation.Value))return Refused("Custom object already has an active navigation or pickup");
            }
            pending=Robot.Motion.QueueAiPickupCubeAsync(objectId,driveToObject,token);
        }
        try
        {
        var native=await pending.ConfigureAwait(false);
        var pickup=await FromAction(Task.FromResult(native)).ConfigureAwait(false);
        using(engine.EnterSynchronousOwner())
        {
            if(customDefinition is not null && owner is not null && ReferenceEquals(engine.Robot,owner) &&
                !owner.Lifetime.Destroying && native.LoadEvidence is {} load && owner.CarryingOwner?.CarryIdentity is {} identity &&
                identity.Id==load.ObjectId && identity.Generation==load.CarryGeneration)
                customPickupLoad=(new WeakReference<EngineRobot>(owner),load);
        }
        bool custom=customDefinition is not null;
        if((!engine.Options.C2.CarryGuard&&!custom) || pickup.EngineResult!=0 || pickup.OwnerRetired==true ||
            owner is null || !ReferenceEquals(engine.Robot,owner))return pickup;
        if(owner.CarryingOwner?.CarriedObjectId==objectId)
            pickup=await SettleCarryHeight(owner,pickup,token,objectId).ConfigureAwait(false);
        if(!custom)return pickup;
        // Native ObjectPoseConfirmer (0x00505F5A..0x00505FBC) can unset
        // carrying after the native pickup result. Inspect a fresh still after
        // lift; preserve the engine result but never claim a held load from it.
        var inspection=await LookWhileCarrying(CozmoMotion.MaxHeadAngleRad,1,token,objectId,owner).ConfigureAwait(false);
        bool held;
        using(engine.EnterSynchronousOwner())
            held=ReferenceEquals(engine.Robot,owner)&&!owner.Lifetime.Destroying&&owner.CarryingOwner?.CarriedObjectId==objectId;
        bool confirmed=held&&inspection.Metadata.TryGetProperty("loadConfirmed",out var seen)&&seen.ValueKind==JsonValueKind.True;
        return pickup with {Report=new {carriedObjectId=held?(uint?)objectId:null,carryHeightMm=customDefinition!.CarryLiftMm,
            holdConfirmed=confirmed,held=held?(confirmed?"confirmed":"unconfirmed"):"not-held",
            verification=confirmed?inspection.Metadata.GetProperty("confirmationHow").GetString():held?"engine carrying only; hold unconfirmed":"engine carrying cleared",
            inspection=inspection.Metadata}};
        }
        finally
        {
            if(reservation is {} item)using(engine.EnterSynchronousOwner())customNavigation.Remove(item);
        }
    }

    private async Task<CommandResult> SettleCarryHeight(EngineRobot owner,CommandResult result,CancellationToken token,uint? expectedObject=null)
    {
        var engine=Robot.Engine;
        Task<AiLiftActionResult>? motion=null;
        float carryHeight=C2CarryView.CarryHeightMm;
        bool custom=false;
        using(engine.EnterSynchronousOwner())
        {
            if(!ReferenceEquals(engine.Robot,owner)||owner.Lifetime.Destroying||
                (expectedObject.HasValue&&owner.CarryingOwner?.CarriedObjectId!=expectedObject)||
                owner.StoredState is not {} state || !owner.C2CarryGuardActive && owner.CarryingOwner?.IsCarryingObject!=true)
                return result with {Detail="Carry-height not changed: original load/state unavailable"};
            if(owner.CarryingOwner?.CarriedObjectId is uint id&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is {} load&&load.C2Pickable(owner))
            {custom=true;carryHeight=load.CustomDefinition!.CarryLiftMm;}
            if(custom?Math.Abs(state.LiftHeightMm-carryHeight)<=1:state.LiftHeightMm<=carryHeight+1)
                return custom?result with {Report=new {carriedObjectId=owner.CarryingOwner?.CarriedObjectId,carryHeightMm=carryHeight,holdConfirmed=false,verification="engine pickup only; visual hold unconfirmed"}}:result;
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
            Report=new {carrying=owner.C2CarryGuard.Carrying,carriedObjectId=owner.CarryingOwner?.CarriedObjectId,note=owner.C2CarryGuard.Note,carryHeightMm=carryHeight,holdConfirmed=custom?(bool?)false:null,verification=custom?"engine pickup only; visual hold unconfirmed":null,
                carryHeightEngineResult=lift.EngineResult,carryHeightOwnerRetired=lift.OwnerRetired}};
    }

    // Inspection evidence is the exact committed exposure, not a located
    // object report (native carried-object filtering 0x00620D20..0x00620DE6).
    internal static bool MarkerInLift(ObservedMarker marker,FaceRect region)
    {
        if(marker.Corners.Length!=4)return false;
        double x=marker.Corners.Average(p=>p.X),y=marker.Corners.Average(p=>p.Y);
        return x>=region.X&&x<=region.X+region.Width&&y>=region.Y&&y<=region.Y+region.Height;
    }
    internal async Task<PersonSkillReply> LookWhileCarrying(float headRadians,int imageCount,CancellationToken token,uint? expectedCustom=null,EngineRobot? expectedOwner=null)
    {
        var engine=Robot.Engine;
        var images=new List<BridgeCameraImage>();
        var stages=new List<object>();
        uint? objectId=null;bool declared=false,lowered=false,restored=false;
        bool customInspection=false,customConfirmed=false;float? customHeight=null;
        C2CarryViewReport? clamp=null; uint? confirmedFrame=null,confirmedTimestamp=null; string? confirmationHow=null;
        PersonSkillReply Finish(string? reason)
        {
            bool? loadConfirmed=customInspection?customConfirmed&&reason is null:declared && objectId is null?null:restored;
            string summary=reason is null?"Look while carrying completed.":"Look while carrying stopped: "+reason+".";
            if(customInspection)summary+=loadConfirmed==true?" "+confirmationHow+".":" The load is not confirmed; inspect the returned image.";
            if(declared && objectId is null)summary+=" The stack cannot confirm that the unmarked load is still held.";
            var report=JsonSerializer.SerializeToNode(new {status=reason is null?"completed":"interrupted",
                success=reason is null,reason,summary,objectId,unmarked=declared&&objectId is null,lowered,restored,
                loadConfirmed,confirmationHow,carryHeightMm=customHeight??C2CarryView.CarryHeightMm,headClamp=clamp,stages,
                images=images.Select(i=>i.Metadata)},Json)!.AsObject();
            if(engine.Options.C2.OutcomeConfirm&&confirmedTimestamp.HasValue) {
                report["confirmedFrame"]=confirmedFrame; report["confirmedTimestamp"]=confirmedTimestamp;
            }
            return new(JsonSerializer.SerializeToElement(report,Json),images.ToArray(),reason is not null);
        }
        if(!engine.Options.C2.CarryGuard&&!engine.Options.C2.CustomPickup)return Finish("C2:carry-guard is disabled");
        if(!float.IsFinite(headRadians)||imageCount is <1 or >4)return Finish("head angle must be finite and imageCount 1 through 4");
        if(Interlocked.CompareExchange(ref carryLookInFlight,1,0)!=0)return Finish("another carry look is in progress");
        try
        {
            using var scope=BeginPersonSkill(token,out var failure);
            if(scope is null)return Finish(failure);
            var owner=scope.Owner;
            if(expectedOwner is not null&&!ReferenceEquals(expectedOwner,owner))return Finish("pickup owner retired");
            uint origin=owner.CurrentOriginId;
            Task<CommandResult>? down=null;
            CustomObjectDefinition? inspectionDefinition=null;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is {} blocked)return Finish(blocked);
                objectId=owner.CarryingOwner?.CarriedObjectId;declared=owner.C2CarryGuardActive;
                if(objectId is null&&!declared)return Finish("not carrying a known or declared load");
                if(objectId is uint customId&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(customId) is {} custom&&custom.C2Pickable(owner))
                    inspectionDefinition=custom.CustomDefinition;
                if(expectedCustom.HasValue&&(objectId!=expectedCustom||inspectionDefinition is null))return Finish("native carrying cleared or changed");
                if(inspectionDefinition is null&&!engine.Options.C2.CarryGuard)return Finish("C2:carry-guard is disabled");
                // Known load: native PlaceObjectOnGround; unmarked load:
                // native LowDock height 32 mm (0x0054905E). No turn or drive
                // when unmarked, so the lift stays under the declared load.
                if(inspectionDefinition is null)down=objectId is not null?PutDown(scope.Token):
                    FromAction(Robot.Motion.QueueAiLiftHeightAsync(CozmoMotion.LowDockHeightMm,scope.Token));
            }
            if(inspectionDefinition is not null&&objectId is uint inspectId)
            {
                customInspection=true;customHeight=inspectionDefinition.CarryLiftMm;
                Task<AiHeadActionResult> inspectionHead;
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is {} denied)return Finish(denied);
                    if(owner.CarryingOwner?.CarriedObjectId!=inspectId)return Finish("native carrying cleared");
                    if(owner.StoredState is not {} live||Math.Abs(live.LiftHeightMm-customHeight.Value)>1)
                        return Finish("custom load not at configured carry height");
                    inspectionHead=Robot.Motion.QueueAiInspectCustomLoadAsync(inspectId,headRadians,scope.Token);
                }
                var moved=await inspectionHead.ConfigureAwait(false);
                stages.Add(new {stage="inspect-head",result=moved});
                if(moved.EngineResult!=0||moved.OwnerRetired)return Finish("inspection head move failed: "+moved.Detail);
                for(int i=0;i<imageCount;i++)
                {
                    uint stamp;CameraFrame? previous;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(scope.Block() is {} denied)return Finish(denied);
                        if(owner.CarryingOwner?.CarriedObjectId!=inspectId)return Finish("native carrying cleared");
                        if(owner.StoredState is not {} live||Math.Abs(live.LiftHeightMm-customHeight.Value)>1)return Finish("carry height changed");
                        stamp=live.Timestamp;lock(cameraGate)previous=receivedCamera?.Frame;
                    }
                    var selected=await WaitSettledCamera(owner,origin,stamp,previous,scope.Token,preferReports:true).ConfigureAwait(false);
                    var image=GetCameraImageCore(false,true,out var pose,selected);
                    using(engine.EnterSynchronousOwner())
                    {
                        if(scope.Block() is {} denied)return Finish(denied);
                        if(owner.CarryingOwner?.CarriedObjectId!=inspectId)return Finish("native carrying cleared");
                        if(pose is not {Failure:null,Position:not null}||!ReferenceEquals(pose.Owner,owner)||pose.Origin!=origin)return Finish("fresh frame has no matching pose");
                        ProcessedCameraCapture? commit;
                        lock(cameraGate)commit=cameraCommits.GetValueOrDefault(selected.Frame)??selected.MatchingReports;
                        var (visible,region)=Robot.Vision.GetLiftImageCoverage(owner,selected.Frame.Timestamp);
                        bool frameConfirmed=inspectionDefinition.Unique&&visible==true&&region is {} lift&&commit is not null&&
                            ReferenceEquals(commit.Frame,selected.Frame)&&commit.Markers?.Any(m=>inspectionDefinition.Markers.Contains(m.Code)&&
                            m.Timestamp==selected.Frame.Timestamp&&MarkerInLift(m,lift))==true;
                        if(frameConfirmed)
                        {
                            customConfirmed=true; confirmedFrame=selected.Frame.ImageId; confirmedTimestamp=selected.Frame.Timestamp;
                            confirmationHow="lift-camera marker seen while carried";
                        }
                        else if(confirmationHow!="lift-camera marker seen while carried" && customPickupLoad is {} cached &&
                            cached.Owner.TryGetTarget(out var cachedOwner) && ReferenceEquals(cachedOwner,owner) && owner.CarryingOwner?.CarryIdentity is {} identity && owner.StoredState is {} live &&
                            inspectionDefinition.Unique && CustomLoadConfirmed(cached.Evidence,inspectId,origin,identity,live,selected.Frame.Timestamp,customHeight.Value))
                        {
                            customConfirmed=true; confirmedFrame=null; confirmedTimestamp=live.Timestamp;
                            confirmationHow=FirmwareLiftConfirmation;
                        }
                        else if(confirmationHow==FirmwareLiftConfirmation)
                        { customConfirmed=false; confirmedFrame=null; confirmedTimestamp=null; confirmationHow=null; }
                    }
                    images.Add(image);
                }
                return Finish(null);
            }
            var placed=await down!.ConfigureAwait(false);stages.Add(new {stage="set-down",result=placed});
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
