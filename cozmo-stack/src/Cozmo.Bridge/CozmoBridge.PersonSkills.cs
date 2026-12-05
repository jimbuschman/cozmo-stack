using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Host skill composed from existing native actions. FaceWorld current-origin
    // query 0x004F59EE..0x004F5A6E, turn-to-face pose 0x0054BD7C..0x0054BEAE.
    // The fixed look-up angle is a host choice within FindFaces' native 20..40
    // degree look-up range (0x005C1A9A..0x005C1AC2), not a measured face height.
    internal const float PersonLookUpRadians=30f*MathF.PI/180f;
    internal const float PersonDefaultStopShortMm=300f;
    private const int PersonFaceWaitMs=2000;
    private sealed record PersonFace(int Id,string? Name,uint Timestamp);
    internal sealed record PersonSkillReply(JsonElement Metadata,BridgeCameraImage[] Images,bool IsError);

    private static PersonFace? RecentPerson(EngineRobot owner,FaceWorld faces,string? name,uint since)
    {
        if(owner.StoredState is not { } state)return null;
        return faces.GetNativeFaceIds(owner).Select(id=>faces.GetNativeFace(owner,id)).Where(f=>f is
                {NativeTrackingTranslation:not null,NativeTrackingRotation:not null} && f.Id!=0 && f.HeadPose.Node is not null &&
                unchecked((int)(f.LastObservedTimestamp-since))>=0 && unchecked(state.Timestamp-f.LastObservedTimestamp)<=2000 &&
                (name is null||string.Equals(name,f.Name,StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f=>unchecked(state.Timestamp-f!.LastObservedTimestamp)).ThenBy(f=>f!.Id)
            .Select(f=>new PersonFace(f!.Id,f.Name,f.LastObservedTimestamp)).FirstOrDefault();
    }

    private sealed class PersonSkillScope:IDisposable
    {
        private readonly CozmoBridge _bridge;
        private readonly CozmoEngine _engine;
        private readonly CancellationTokenSource _stop;
        private readonly uint _origin;
        private readonly uint? _hint;
        private IDisposable? _activity;
        private string? _interruption;
        internal EngineRobot Owner{get;}
        internal NativeBehaviorRuntime Runtime{get;}
        internal CancellationToken Token=>_stop.Token;
        internal PersonSkillScope(CozmoBridge bridge,EngineRobot owner,NativeBehaviorRuntime runtime,CancellationToken token)
        {
            _bridge=bridge;_engine=owner.Engine;Owner=owner;Runtime=runtime;_origin=owner.CurrentOriginId;_hint=owner.C2HintTimestamp;
            _stop=CancellationTokenSource.CreateLinkedTokenSource(token);
            var sensors=bridge.Robot.Sensors;
            sensors.CliffDetectedInternal+=Cliff;sensors.RobotStoppedInternal+=Stopped;
            sensors.UnexpectedMovementDetectedInternal+=Unexpected;sensors.OffTreadsStateChangedInternal+=Treads;
        }
        internal bool Crossing {get;set;}
        internal void Begin()=>_activity=Runtime.BeginAiCommand();
        private void Halt(string reason){if(Interlocked.CompareExchange(ref _interruption,reason,null) is null)_stop.Cancel();}
        private void Cliff(CliffReport report){if(report.Sensors!=CliffSensors.None)Halt("cliff detected");}
        private void Stopped()=>Halt("cliff stop (RobotStopped)");
        private void Unexpected(UnexpectedMovementReport _){if(!Crossing)Halt("unexpected movement");}
        private void Treads(OffTreadsState _,OffTreadsState to){if(to!=OffTreadsState.OnTreads)Halt("robot off treads");}
        // Caller holds the engine owner; reactions stay enabled and keep native priority.
        internal string? Block()
        {
            if(Volatile.Read(ref _interruption) is {} reason)return reason;
            if(Token.IsCancellationRequested)return "caller cancelled";
            if(Volatile.Read(ref _bridge.disposed)||_engine.ConnectionState!=2||Owner.Lifetime.Destroying||
                !ReferenceEquals(Owner,_engine.Robot)||Runtime.IsRetired||Owner.CurrentOriginId!=_origin||Owner.C2HintTimestamp!=_hint)
                return "robot owner or map origin changed";
            var sensors=_bridge.Robot.Sensors;
            if(sensors.CliffDetectedByEvent||sensors.CliffDetectedNow)return "cliff detected";
            if(!sensors.CliffSensorEnabled||Owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected)!=true)return "cliff protection disabled";
            if(sensors.OffTreadsState!=OffTreadsState.OnTreads)return "robot off treads";
            if(sensors.OnChargerContacts||sensors.OnChargerPlatform)return "robot on charger";
            if(Owner.ActionList.ExternalActionsDisabled)return "external actions disabled by a reaction";
            return null;
        }
        public void Dispose()
        {
            using var gate=_engine.EnterSynchronousOwner();var sensors=_bridge.Robot.Sensors;
            sensors.CliffDetectedInternal-=Cliff;sensors.RobotStoppedInternal-=Stopped;
            sensors.UnexpectedMovementDetectedInternal-=Unexpected;sensors.OffTreadsStateChangedInternal-=Treads;
            try{_activity?.Dispose();}finally{_stop.Dispose();}
        }
    }

    private PersonSkillScope? BeginPersonSkill(CancellationToken token,out string? failure)
    {
        var engine=Robot.Engine;using var gate=engine.EnterSynchronousOwner();
        if(Volatile.Read(ref disposed)||!engine.IsReadyDelivered||engine.ConnectionState!=2||
            engine.Robot is not {Lifetime.Destroying:false,NativeBehaviorRuntime:{IsRetired:false,Manipulation:not null} runtime} owner)
        {failure="robot not ready";return null;}
        var scope=new PersonSkillScope(this,owner,runtime,token);
        try
        {
            if((failure=scope.Block()) is not null){scope.Dispose();return null;}
            scope.Begin();
            if((failure=scope.Block()) is not null){scope.Dispose();return null;}
            return scope;
        }
        catch{scope.Dispose();throw;}
    }

    internal async Task<PersonSkillReply> FindPerson(string? name,bool detail,CancellationToken token)
    {
        ThrowIfDisposed();name=string.IsNullOrWhiteSpace(name)?null:name.Trim();
        long since=CurrentEventCursor();LookAroundReply? scan=null;AiTurnToFaceActionResult? turn=null;PersonFace? selected=null;
        PersonSkillReply Finish(string status,string reason,bool success,bool error)
        {
            string summary=success?$"Cozmo found {(string.IsNullOrWhiteSpace(selected?.Name)?"a face":selected.Name)} and turned toward the face.":
                status=="not-found"?"Cozmo has no fresh matching face pose; select a floor pixel at the person's feet in the scan images.":$"Cozmo stopped looking for a person: {reason}.";
            var returned=success?Array.Empty<BridgeCameraImage>():scan?.Images??[];
            foreach(var delivered in returned)RecordLookedImageId(delivered.Metadata.GetProperty("imageId").GetUInt32());
            var metadata=JsonSerializer.SerializeToNode(new {status,success,summary,reason,faceId=turn?.FaceId??selected?.Id,
                name=selected?.Name,engineResult=turn?.EngineResult,images=success?null:scan?.Metadata.GetProperty("images"),
                imageIds=returned.Select(i=>i.Metadata.GetProperty("imageId").GetUInt32()).ToArray()},Json)!.AsObject();
            if(detail)
            {
                metadata["report"]=JsonSerializer.SerializeToNode(new {requestedName=name,scan=scan?.Metadata,turn},Json);
                if(!disposed)AttachDuring(metadata,since,true,null);
            }
            return new(JsonSerializer.SerializeToElement(metadata,Json),returned,error);
        }
        using var scope=BeginPersonSkill(token,out var blocked);
        if(scope is null)return Finish("not-admitted",blocked??"robot unavailable",false,true);
        using var exposure=Robot.CameraSettings.BeginC2Exposure(scope.Owner);
        var engine=Robot.Engine;uint start;
        using(engine.EnterSynchronousOwner())start=scope.Owner.StoredState?.Timestamp??0;
        try
        {
            // Neutral head scan keeps some floor in view so undetected people can
            // be approached from a floor pixel. Stop early only for a fresh native pose.
            scan=await LookAround(6,0f,true,scope.Token,waitForStill:true,stopAfterHeading:owner=>
                RecentPerson(owner,scope.Runtime.Manipulation!.Vision.Faces,name,start) is not null,markLooked:false).ConfigureAwait(false);
            Task<AiTurnToFaceActionResult>? pending=null;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                if(scan.Metadata.GetProperty("status").GetString()!="completed")
                    return Finish("interrupted",scan.Metadata.GetProperty("stopReason").GetString()??"scan interrupted",false,true);
                selected=RecentPerson(scope.Owner,scope.Runtime.Manipulation!.Vision.Faces,name,start);
                if(selected is not null)pending=Robot.Motion.QueueAiTurnToFaceAsync(selected.Id,MathF.PI,scope.Token);
            }
            if(pending is null)return Finish("not-found",scan.Metadata.GetProperty("goalReached").ValueKind==JsonValueKind.True
                ?"a matching face was seen, but its fresh native pose was lost before turning":"no fresh matching native face detected during the scan",false,false);
            turn=await pending.ConfigureAwait(false);
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                if(!turn.Admitted||turn.OwnerRetired||turn.EngineResult!=0||turn.FacePoseAvailable!=true)
                    return Finish("interrupted",turn.Detail??"native face turn failed",false,true);
                if(name is not null)
                {
                    var observed=turn.FaceId is int id?scope.Runtime.Manipulation!.Vision.Faces.GetNativeFace(scope.Owner,id):null;
                    if(observed is null||!string.Equals(observed.Name,name,StringComparison.OrdinalIgnoreCase))
                        return Finish("interrupted","matching face identity unavailable after the turn",false,true);
                }
            }
            return Finish("completed","fresh native face pose and successful native face turn",true,false);
        }
        catch(OperationCanceledException) when(scope.Token.IsCancellationRequested)
        {using(engine.EnterSynchronousOwner())return Finish("interrupted",scope.Block()??"cancelled",false,true);}
    }

    private async Task<CommandResult> ApproachPerson(uint id,int x,int y,float stopShort,CancellationToken token)
    {
        CommandResult? approach=null,head=null;PersonFace? face=null;
        CommandResult Finish(CommandResult basis,bool success,string reason)
        {
            string sentence=success?face is null?"Cozmo approached the selected floor point and looked up, but no fresh face was detected.":
                $"Cozmo approached the selected floor point, looked up and detected {(face.Name??"a face") }.":$"Cozmo stopped the person approach: {reason}.";
            return basis with {Detail=sentence,Report=new {success,reason,faceDetected=face is not null,faceId=face?.Id,name=face?.Name,
                imageId=id,stopShortMm=stopShort,headRadians=PersonLookUpRadians,approach=approach?.Report,headEngineResult=head?.EngineResult}};
        }
        using var scope=BeginPersonSkill(token,out var blocked);
        if(scope is null)return Finish(Refused(blocked??"robot unavailable"),false,blocked??"robot unavailable");
        var engine=Robot.Engine;
        try
        {
            approach=await ApproachPixel(id,x,y,null,stopShort,true,scope.Token,facePointWithinMargin:true).ConfigureAwait(false);
            Task<CommandResult> raising;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish(approach with {Status="interrupted"},false,stop);
                if(approach.Status is not ("completed" or "confirmed")||approach.Admitted==false||approach.EngineResult is >0)
                    return Finish(approach,false,approach.Detail??"floor approach failed");
                raising=FromAction(Robot.Motion.QueueAiHeadAngleAsync(PersonLookUpRadians,scope.Token));
            }
            head=await raising.ConfigureAwait(false);
            uint start;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish(head with {Status="interrupted"},false,stop);
                if(head.EngineResult!=0||head.Admitted==false||head.OwnerRetired==true)return Finish(head,false,head.Detail??"look-up failed");
                start=scope.Owner.StoredState?.Timestamp??0;
            }
            var clock=Stopwatch.StartNew();
            while(true)
            {
                Task signal;
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is { } stop)return Finish(head with {Status="interrupted"},false,stop);
                    lock(eventGate)signal=eventAvailable.Task;
                    face=RecentPerson(scope.Owner,scope.Runtime.Manipulation!.Vision.Faces,null,start);
                    if(face is not null)return Finish(head,true,"approached and looked up; fresh native face detected");
                }
                var remaining=TimeSpan.FromMilliseconds(PersonFaceWaitMs)-clock.Elapsed;
                if(remaining<=TimeSpan.Zero)return Finish(head,true,"approached and looked up; no fresh face within two seconds");
                try{await signal.WaitAsync(remaining,scope.Token).ConfigureAwait(false);}catch(TimeoutException){}
            }
        }
        catch(OperationCanceledException) when(scope.Token.IsCancellationRequested)
        {using(engine.EnterSynchronousOwner())return Finish((head??approach??Refused("cancelled")) with {Status="interrupted"},false,scope.Block()??"cancelled");}
    }
}
