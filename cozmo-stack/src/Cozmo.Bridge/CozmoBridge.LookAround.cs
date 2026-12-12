using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    internal sealed record LookAroundReply(JsonElement Metadata,BridgeCameraImage[] Images,Action? PublishImages=null);
    private sealed record ScanImage(BridgeCameraImage Image,ReturnedImagePose Pose,double RequestedHeading);
    private int lookAroundInFlight;

    // LLM-only composition over native actions: no artificial turn or settle
    // time. TurnInPlaceAction's completion and tolerance are native
    // (0x00545D50, 0x0054642C); image time/pose follows 0x0051879C.
    // Hold the normal command/Selection bracket across the scan, not any
    // reaction lock. Every cliff/pickup/unexpected movement remains live.
    internal async Task<LookAroundReply> LookAround(int headings,float? headRadians,bool returnToStart,CancellationToken token,bool waitForStill=false,Func<EngineRobot,bool>? stopAfterHeading=null,bool markLooked=true,uint? requiredProcessedMode=null,bool deferDelivery=false)
    {
        ThrowIfDisposed();
        if(requiredProcessedMode==(uint)VisionMode.DetectingFaces)
        {
            if(!waitForStill||headings is <4 or >36)throw new ArgumentException("face scan requires 4–36 verified still headings");
        }
        else if(headings is <4 or >8)throw new ArgumentException("headings must be 4 through 8");
        if(headRadians is { } angle && !float.IsFinite(angle))throw new ArgumentException("headRadians must be finite");
        var engine=Robot.Engine;
        EngineRobot? owner=null;
        NativeBehaviorRuntime? runtime=null;
        uint origin=0;
        double start=0;
        IDisposable? activity=null;
        var images=new List<ScanImage>(headings);
        uint? lastResult=null;
        C2CarryViewReport? carryView=null;
        bool returned=false,admitted=false,goalReached=false;
        string? interruption=null;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        void Halt(string reason) { if(Interlocked.CompareExchange(ref interruption,reason,null) is null)stop.Cancel(); }
        void Cliff(CliffReport report){if(report.Sensors!=CliffSensors.None)Halt("cliff detected");}
        void Stopped()=>Halt("cliff stop (RobotStopped)");
        void Unexpected(UnexpectedMovementReport _)=>Halt("unexpected movement");
        void Treads(OffTreadsState _,OffTreadsState to){if(to!=OffTreadsState.OnTreads)Halt("robot off treads");}
        string? Block()
        {
            if(Volatile.Read(ref interruption) is { } reason)return reason;
            if(token.IsCancellationRequested)return "caller cancelled";
            if(Volatile.Read(ref disposed))return "bridge session ended";
            if(engine.ConnectionState!=2 || owner is null || !ReferenceEquals(owner,engine.Robot) || owner.Lifetime.Destroying ||
                owner.CurrentOriginId!=origin || runtime is null || runtime.IsRetired)return "robot or map origin changed";
            if(Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow)return "cliff detected";
            if(!Robot.Sensors.CliffSensorEnabled || owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected)!=true)
                return "cliff protection disabled";
            if(Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads)return "robot off treads";
            if(Robot.Sensors.OnChargerContacts || Robot.Sensors.OnChargerPlatform)return "robot on charger";
            if(owner.ActionList.ExternalActionsDisabled)return "external actions disabled by a reaction";
            return null;
        }
        double? ScanImageAge(ScanImage item)
        {
            lock (cameraGate)
                return ReferenceEquals(motionOwner,item.Pose.Owner) && unchecked((int)(motionStateStamp-item.Pose.Timestamp))>=0
                    ? unchecked((int)(motionStateStamp-item.Pose.Timestamp)) + Math.Max(0,(timeProvider.GetUtcNow()-motionStateReceived).TotalMilliseconds)
                    : null;
        }
        LookAroundReply Finish(string? reason)
        {
            // All IDs become deliverable now, and thus receive the full 60 s
            // host window even for a long scan; don't re-resolve old history.
            void Publish()
            {
                lock(cameraGate)
                {
                    var now=timeProvider.GetUtcNow();
                    CullReturnedImages(now);
                    foreach(var item in images)
                        if(ReferenceEquals(item.Pose.Owner,engine.Robot)&&!item.Pose.Owner.Lifetime.Destroying)
                            returnedImages[item.Image.Metadata.GetProperty("imageId").GetUInt32()]=item.Pose with { DeliveredAt=now };
                }
                if(markLooked)foreach(var item in images)RecordLookedImage(item.Pose);
            }
            if(!deferDelivery)Publish();
            var metadata=JsonSerializer.SerializeToElement(new { status=reason is null?"completed":images.Count>0||admitted?"interrupted":"not-admitted",
                engineResult=lastResult, stopReason=reason, requestedHeadings=headings, capturedHeadings=images.Count,
                startHeadingRad=start,originId=origin,returnToStartRequested=returnToStart,returnedToStart=returned,
                goalReached=stopAfterHeading is null?(bool?)null:goalReached,
                images=images.Select((item,index)=>new { imageId=item.Image.Metadata.GetProperty("imageId").GetUInt32(),
                    robotTimestamp=item.Pose.Timestamp,captureRobotTimestamp=item.Pose.Timestamp,ageMs=ScanImageAge(item),movingAtCapture=item.Image.Metadata.GetProperty("movingAtCapture"),worldHeadingRad=item.Pose.Body,
                    relativeHeadingRad=Radians.Rescale((float)(item.Pose.Body-start)),requestedRelativeHeadingRad=item.RequestedHeading,
                    headAngleRad=item.Pose.Head,robotPose=new { xMm=item.Pose.Position!.Value.X,yMm=item.Pose.Position.Value.Y,
                        zMm=item.Pose.Position.Value.Z,headingRad=item.Pose.Body,originId=item.Pose.Origin },
                    contentIndex=index+1,width=EncodedImageDecoder.Columns,height=EncodedImageDecoder.Rows,
                    isColor=item.Image.Metadata.GetProperty("isColor").GetBoolean(),
                    visionProcessed=item.Image.Metadata.GetProperty("visionProcessed").GetBoolean(),
                    processedModes=item.Image.Metadata.GetProperty("processedModes"),
                    observationReportsAvailable=item.Image.Metadata.GetProperty("observationReportsAvailable").GetBoolean(),
                    hasObservations=item.Image.Metadata.GetProperty("hasObservations").GetBoolean() }) },Json);
            if(carryView is not null)
            {
                var node=System.Text.Json.Nodes.JsonNode.Parse(metadata.GetRawText())!.AsObject();
                node["carryView"]=JsonSerializer.SerializeToNode(carryView,Json);
                metadata=JsonSerializer.SerializeToElement(node,Json);
            }
            return new(metadata,images.Select(i=>i.Image).ToArray(),deferDelivery?Publish:null);
        }
        if(Interlocked.CompareExchange(ref lookAroundInFlight,1,0)!=0)return Finish("another look-around is in progress");
        Robot.Sensors.CliffDetectedInternal+=Cliff;
        Robot.Sensors.RobotStoppedInternal+=Stopped;
        Robot.Sensors.UnexpectedMovementDetectedInternal+=Unexpected;
        Robot.Sensors.OffTreadsStateChangedInternal+=Treads;
        try
        {
            Task<AiHeadActionResult>? head=null;
            using(engine.EnterSynchronousOwner())
            {
                owner=engine.Robot;
                if(owner is null || owner.Lifetime.Destroying || !engine.IsReadyDelivered || engine.ConnectionState!=2 ||
                    owner.NativeBehaviorRuntime is not { IsRetired:false } live)return Finish("robot is not ready");
                runtime=live;origin=owner.CurrentOriginId;
                start=owner.GetCheckedMainPose().AngleAroundZ;
                if(Block() is { } reason)return Finish(reason);
                activity=runtime.BeginAiCommand();
                if(Block() is { } after)return Finish(after);
                if(headRadians is { } tilt)head=Robot.Motion.QueueAiHeadAngleAsync(tilt,stop.Token);
            }
            if(head is not null)
            {
                var result=await head.ConfigureAwait(false);lastResult=result.EngineResult;admitted|=result.Admitted;carryView=result.CarryView;
                using(engine.EnterSynchronousOwner())
                    if(Block() is not null || result.EngineResult!=0 || result.OwnerRetired)
                        return Finish(Block()??result.Detail??"head move failed");
            }
            if(await EaseOutOfTurnSweep(stop.Token).ConfigureAwait(false) is { EngineResult: not 0 } eased)
                return Finish(eased.Detail??"easing out of a mapped obstacle before turning failed");
            for(int i=0;i<headings;i++)
            {
                double relative=Math.Tau*i/headings;
                // Even the start direction uses the queued native in-place
                // turn completion: a previously queued motion may still be
                // running, and a camera sample alone is not a settle signal.
                var failure=await Turn(start+relative).ConfigureAwait(false);
                if(failure is not null)return Finish(failure);
                uint stamp;CameraFrame? previous;
                using(engine.EnterSynchronousOwner())
                {
                    if(Block() is { } reason)return Finish(reason);
                    if(owner.StoredState is not { } state)return Finish("robot state unavailable after settle");
                    stamp=state.Timestamp;
                    lock(cameraGate)previous=receivedCamera?.Frame;
                }
                var sample=await CaptureSettled(stamp,previous,relative).ConfigureAwait(false);
                if(sample is null)return Finish(Block()??"no fresh stamped camera image after settle");
                images.Add(sample);
                if(stopAfterHeading is not null)
                {
                    using(engine.EnterSynchronousOwner())
                    {
                        if(Block() is { } stopped)return Finish(stopped);
                        if(stopAfterHeading(owner!)){goalReached=true;return Finish(null);}
                    }
                }
            }
            if(returnToStart)
            {
                var failure=await Turn(start).ConfigureAwait(false);
                if(failure is not null)return Finish(failure);
                returned=true;
            }
            using(engine.EnterSynchronousOwner())return Finish(Block());
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){return Finish(Block()??"cancelled");}
        finally
        {
            Robot.Sensors.CliffDetectedInternal-=Cliff;
            Robot.Sensors.RobotStoppedInternal-=Stopped;
            Robot.Sensors.UnexpectedMovementDetectedInternal-=Unexpected;
            Robot.Sensors.OffTreadsStateChangedInternal-=Treads;
            try{using(engine.EnterSynchronousOwner())activity?.Dispose();}
            finally{Volatile.Write(ref lookAroundInFlight,0);}
        }

        async Task<string?> Turn(double target)
        {
            Task<AiTurnActionResult> motion;
            WorldPose? from=null;double? turning=null;
            using(engine.EnterSynchronousOwner())
            {
                if(Block() is { } reason)return reason;
                // C2:map-guard: each step turns the way round that keeps clear of his map and of a turn that bumped
                // here, as turn-in-place does; with neither clear the scan stops and returns what it has (sim
                // 2026-12-11, round 4: unguarded look-around and face-scan turns hit the same wall a dozen times).
                (bool Known,double? Delta,bool Long) way=engine.Options.C2.MapGuard?TurnWay(Radians.Rescale((float)target),true):(false,null,false);
                if(way.Known&&way.Delta is null)
                {
                    engine.EmitStackLog($"{CozmoC2Settings.MapGuardName}: look-around stops: turning further either way would swing me into something on my map");
                    return "turning further either way would swing me into something on my map"+TurnLimitsText();
                }
                if(engine.Options.C2.MapGuard){from=ReadWorldPose();turning=way.Delta;}
                motion=way.Known&&way.Long
                    ?Robot.Motion.QueueAiTurnInPlaceAsync((float)way.Delta!.Value,TurnInPlaceAction.DefaultMaxSpeed,
                        TurnInPlaceAction.DefaultAccel,absolute:false,cancellationToken:stop.Token)
                    :Robot.Motion.QueueAiTurnInPlaceAsync(Radians.Rescale((float)target),TurnInPlaceAction.DefaultMaxSpeed,
                        TurnInPlaceAction.DefaultAccel,absolute:true,cancellationToken:stop.Token);
            }
            var result=await motion.ConfigureAwait(false);lastResult=result.EngineResult;admitted|=result.Admitted;
            using(engine.EnterSynchronousOwner())
            {
                if(Volatile.Read(ref interruption)=="unexpected movement"&&from is not null&&turning is { } turned)RecordTurnBump(from,turned);
                return Block()??(result.EngineResult==0&&!result.OwnerRetired?null:result.Detail??"turn failed");
            }
        }

        async Task<ScanImage?> CaptureSettled(uint stamp,CameraFrame? previous,double relative)
        {
            if (waitForStill)
            {
                try
                {
                    var selected = await WaitSettledCamera(owner!,origin,stamp,previous,stop.Token,preferReports:true,requiredMode:requiredProcessedMode).ConfigureAwait(false);
                    var image = GetCameraImageCore(false,false,out var pose,selected);
                    if(requiredProcessedMode is uint mode &&
                        (image.Metadata.GetProperty("processedModes").ValueKind!=JsonValueKind.Array ||
                         !image.Metadata.GetProperty("processedModes").EnumerateArray().Any(m=>m.GetUInt32()==mode)))
                    {Halt($"selected still image lost required processed vision mode {mode}");return null;}
                    using (engine.EnterSynchronousOwner())
                        return Block() is null && pose is { Failure:null, Position:not null } && ReferenceEquals(pose.Owner,owner) && pose.Origin==origin
                            ? new(image,pose,relative) : null;
                }
                catch (InvalidOperationException error) { Halt(error.Message); return null; }
            }
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var wait=CancellationTokenSource.CreateLinkedTokenSource(stop.Token,deadline.Token);
            while(!wait.IsCancellationRequested)
            {
                Task changed;CameraFrame? frame=null;bool valid=false;
                using(engine.EnterSynchronousOwner())
                {
                    if(Block() is not null)return null;
                    lock(cameraGate)
                    {
                        changed=cameraChanged.Task;
                        if(receivedCamera is { } capture && ReferenceEquals(capture.Owner,owner) &&
                            !ReferenceEquals(capture.Frame,previous) && unchecked((int)(capture.Frame.Timestamp-stamp))>0)
                            frame=capture.Frame;
                    }
                    valid=frame is not null && CaptureReturnedImagePose(owner!,frame) is { Failure:null,Position:not null };
                }
                if(valid)
                {
                    // Use the same newest unannotated frame encoder as
                    // get_camera_image, but don't register any undelivered ID.
                    BridgeCameraImage image;ReturnedImagePose? pose;
                    try{image=GetCameraImageCore(false,false,out pose);}
                    catch(InvalidOperationException error){Halt(error.Message);return null;}
                    using(engine.EnterSynchronousOwner())
                    {
                        if(Block() is not null)return null;
                        if(pose is { Failure:null,Position:not null } && ReferenceEquals(pose.Owner,owner)&&
                            pose.Origin==origin&&unchecked((int)(pose.Timestamp-stamp))>0)
                            return new(image,pose,relative);
                    }
                }
                try{await changed.WaitAsync(wait.Token).ConfigureAwait(false);}catch(OperationCanceledException){return null;}
            }
            return null;
        }
    }
}
