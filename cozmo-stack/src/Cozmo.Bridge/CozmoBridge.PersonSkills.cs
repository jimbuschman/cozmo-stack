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
    internal const float PersonRaisedScanRadians=40f*MathF.PI/180f;
    internal const int PersonRecognitionWaitMs=20000;
    internal const float PersonDefaultStopShortMm=300f;
    private const int PersonFaceWaitMs=2000;
    // Native camera NV calibration (ReadCameraCalibration 0x0065AB68);
    // overlap each side by using at most the smaller optical half-angle.
    // Host coverage policy, not the inherited FindFaces random turn rule.
    internal static int PersonScanHeadings(CameraCalibration cal)
    {
        double left=Math.Atan2(cal.CenterX,cal.FocalLengthX),right=Math.Atan2(cal.Columns-cal.CenterX,cal.FocalLengthX);
        double step=Math.Min(left,right);
        if(!double.IsFinite(step)||step<=0||cal.FocalLengthX<=0||Math.Tau/step>36)
            throw new InvalidOperationException("camera calibration cannot provide bounded overlapping person scan");
        return Math.Max(4,(int)Math.Ceiling(Math.Tau/step));
    }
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

    private static PersonFace? RecentUnnamedPerson(EngineRobot owner,FaceWorld faces,uint since)
    {
        if(owner.StoredState is not {} state)return null;
        return faces.GetNativeFaceIds(owner).Select(id=>faces.GetNativeFace(owner,id)).Where(f=>f is
            {NativeTrackingTranslation:not null,NativeTrackingRotation:not null}&&f.Id!=0&&
            f.HeadPose.Node is not null&&string.IsNullOrWhiteSpace(f.Name)&&
            unchecked((int)(f.LastObservedTimestamp-since))>=0&&unchecked(state.Timestamp-f.LastObservedTimestamp)<=2000)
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
        long since=CurrentEventCursor();LookAroundReply? scan=null,raisedScan=null;AiTurnToFaceActionResult? turn=null;PersonFace? selected=null;
        SmartFaceID? identity=null; EngineRobot? confirmationOwner=null; uint confirmationStart=0;
        PersonSkillReply Finish(string status,string reason,bool success,bool error)
        {
            string summary=success?$"Cozmo found {(string.IsNullOrWhiteSpace(selected?.Name)?"a face":selected.Name)} and turned toward the face.":
                status=="not-found"?"Cozmo has no fresh matching face pose; select a floor pixel at the person's feet in the scan images.":$"Cozmo stopped looking for a person: {reason}.";
            var returned=success?Array.Empty<BridgeCameraImage>(): (scan?.Images??[]).Concat(raisedScan?.Images??[]).ToArray();
            var imageMetadata=new JsonArray();
            if(!success)
            {
                foreach(var (phase,part) in new[]{("neutral",scan),("raised",raisedScan)})
                {
                    part?.PublishImages?.Invoke();
                    if(part is null)continue;
                    foreach(var entry in part.Metadata.GetProperty("images").EnumerateArray())
                    {
                        var item=JsonNode.Parse(entry.GetRawText())!.AsObject();
                        item["scanPhase"]=phase;item["contentIndex"]=imageMetadata.Count+1;imageMetadata.Add(item);
                    }
                }
                foreach(var delivered in returned)RecordLookedImageId(delivered.Metadata.GetProperty("imageId").GetUInt32());
            }
            var metadata=JsonSerializer.SerializeToNode(new {status,success,summary,reason,faceId=name is null?turn?.FaceId??selected?.Id:selected?.Id??turn?.FaceId,
                name=selected?.Name,engineResult=turn?.EngineResult,images=success?null:imageMetadata,
                imageIds=returned.Select(i=>i.Metadata.GetProperty("imageId").GetUInt32()).ToArray()},Json)!.AsObject();
            if(Robot.Engine.Options.C2.OutcomeConfirm)
            {
                Confirmation evidence=new("engine result only",null,null,null);
                using(Robot.Engine.EnterSynchronousOwner())
                    if(success&&selected is {} found&&confirmationOwner is {} original&&ReferenceEquals(Robot.Engine.Robot,original))
                        evidence=FaceConfirmation(original,found.Id,confirmationStart);
                metadata["confirmed"]=JsonSerializer.SerializeToNode(evidence,Json);
                if(evidence.How=="engine result only")metadata["summary"]=summary+" Engine result only.";
            }
            if(detail)
            {
                metadata["report"]=JsonSerializer.SerializeToNode(new {requestedName=name,scan=scan?.Metadata,raisedScan=raisedScan?.Metadata,recognitionWaitMs=PersonRecognitionWaitMs,turn},Json);
                if(!disposed)AttachDuring(metadata,since,true,null);
            }
            return new(JsonSerializer.SerializeToElement(metadata,Json),returned,error);
        }
        using var scope=BeginPersonSkill(token,out var blocked);
        if(scope is null)return Finish("not-admitted",blocked??"robot unavailable",false,true);
        using var exposure=Robot.CameraSettings.BeginC2Exposure(scope.Owner);
        var engine=Robot.Engine;uint start;
        using(engine.EnterSynchronousOwner()){start=scope.Owner.StoredState?.Timestamp??0;confirmationOwner=scope.Owner;confirmationStart=start;}
        try
        {
            // Neutral scan supplies floor images for approach-person. If no
            // matching or unnamed fresh face is found, repeat at the top of
            // the native FindFaces look-up range (0x005C1A9A..0x005C1AC2).
            // Host policy, not a new face detector or native movement rule.
            var faces=scope.Runtime.Manipulation!.Vision.Faces;
            PersonFace? Candidate(EngineRobot owner) =>
                RecentPerson(owner,faces,name,start) ??
                (name is not null?RecentUnnamedPerson(owner,faces,start):null);
            int headings;
            using(engine.EnterSynchronousOwner())
            {
                if(Robot.CameraSettings.Calibration is not {} calibration)
                    return Finish("interrupted","camera calibration unavailable for overlapping person scan",false,true);
                try{headings=PersonScanHeadings(calibration);}catch(InvalidOperationException e){return Finish("interrupted",e.Message,false,true);}
            }
            scan=await LookAround(headings,0f,true,scope.Token,waitForStill:true,
                stopAfterHeading:owner=>Candidate(owner) is not null,markLooked:false,requiredProcessedMode:(uint)VisionMode.DetectingFaces,deferDelivery:true).ConfigureAwait(false);
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                if(scan.Metadata.GetProperty("status").GetString()!="completed")
                    return Finish("interrupted",scan.Metadata.GetProperty("stopReason").GetString()??"scan interrupted",false,true);
                selected=Candidate(scope.Owner);
            }
            // Robot session 2026-12-15 (operator): carrying his light box he can see straight ahead past it, but with the
            // head raised the load fills the camera; the raised scan was spent looking at the box.
            bool carrying=Robot.State.Latest?.Has(RobotStatusFlag.IsCarryingBlock)==true;
            if(selected is null && !carrying)
            {
                raisedScan=await LookAround(headings,PersonRaisedScanRadians,true,scope.Token,waitForStill:true,
                    stopAfterHeading:owner=>Candidate(owner) is not null,markLooked:false,requiredProcessedMode:(uint)VisionMode.DetectingFaces,deferDelivery:true).ConfigureAwait(false);
                using(engine.EnterSynchronousOwner())
                {
                    if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                    if(raisedScan.Metadata.GetProperty("status").GetString()!="completed")
                        return Finish("interrupted",raisedScan.Metadata.GetProperty("stopReason").GetString()??"raised scan interrupted",false,true);
                    selected=Candidate(scope.Owner);
                }
            }
            Task<AiTurnToFaceActionResult>? pending=null;
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                if(selected is not null)
                {
                    // Follow native FaceWorld id remaps while the engine recognizes
                    // this specific tracking identity (0x004F597E/SmartFaceID).
                    identity=faces.GetSmartFaceID(selected.Id);
                    pending=Robot.Motion.QueueAiTurnToFaceAsync(selected.Id,MathF.PI,scope.Token);
                }
            }
            if(pending is null)return Finish("not-found",carrying
                ?"no fresh matching native face detected at head level; the raised scan was skipped because the load he is carrying covers the camera when he looks up (set it down to look higher)"
                :"no fresh matching native face detected during neutral and raised scans",false,false);
            turn=await pending.ConfigureAwait(false);
            using(engine.EnterSynchronousOwner())
            {
                if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                if(!turn.Admitted||turn.OwnerRetired||turn.EngineResult!=0||turn.FacePoseAvailable!=true)
                    return Finish("interrupted",turn.Detail??"native face turn failed",false,true);
            }
            if(name is not null)
            {
                // The December 6 capture took 18s to remap the face to the
                // enrolled identity. A host 20s bounded recognition window
                // holds the selected face; no scan through a different person.
                long began=timeProvider.GetTimestamp();
                while(true)
                {
                    Task signal;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(scope.Block() is { } stop)return Finish("interrupted",stop,false,true);
                        lock(eventGate)signal=eventAvailable.Task;
                        var observed=identity is null?null:faces.GetNativeFace(scope.Owner,identity.Id);
                        uint now=scope.Owner.StoredState?.Timestamp??0;
                        if(observed is not null&&unchecked(now-observed.LastObservedTimestamp)<=2000&&
                            observed.NativeTrackingTranslation is not null&&observed.NativeTrackingRotation is not null)
                        {
                            if(string.Equals(observed.Name,name,StringComparison.OrdinalIgnoreCase))
                            {selected=new(observed.Id,observed.Name,observed.LastObservedTimestamp);break;}
                            if(!string.IsNullOrWhiteSpace(observed.Name))
                                return Finish("not-found","held face recognized as a different person",false,false);
                        }
                    }
                    var remaining=TimeSpan.FromMilliseconds(PersonRecognitionWaitMs)-timeProvider.GetElapsedTime(began);
                    if(remaining<=TimeSpan.Zero)return Finish("not-found","selected face was not recognized within 20 seconds",false,false);
                    try{await signal.WaitAsync(remaining,timeProvider,scope.Token).ConfigureAwait(false);}
                    catch(TimeoutException){return Finish("not-found","selected face was not recognized within 20 seconds",false,false);}
                }
            }
            return Finish("completed","fresh native face pose and successful native face turn",true,false);
        }
        catch(OperationCanceledException) when(scope.Token.IsCancellationRequested)
        {using(engine.EnterSynchronousOwner())return Finish("interrupted",scope.Block()??"cancelled",false,true);}
        finally{identity?.Dispose();}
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
