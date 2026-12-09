using System.Collections.Concurrent;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private int exploring;
    internal const int ExploreImageLimit=4;
    private const int ExploreLegViewMs=750;
    private sealed record ExploreImage(BridgeCameraImage Image,ReturnedImagePose Pose,int Leg);
    private sealed class ExploreDelivery { internal ExploreImage[] Images=[]; }
    private readonly AsyncLocal<ExploreDelivery?> exploreDelivery=new();
    internal sealed record ExploreReply(JsonElement Result,BridgeCameraImage[] Images);

    internal async Task<ExploreReply> ExecuteExploreWithImages(JsonElement args,ReplyReceipt receipt,CancellationToken token)
    {
        var delivery=new ExploreDelivery();var prior=exploreDelivery.Value;exploreDelivery.Value=delivery;
        try
        {
            var reply=await ExecuteAsync("explore",args,receipt,token).ConfigureAwait(false);
            // A closed intent can return before native cleanup. Never deliver
            // an image from that retired/unreported response.
            if(!reply.TryGetProperty("report",out var report)||report.ValueKind!=JsonValueKind.Object||
                !report.TryGetProperty("imageIds",out var ids))return new(reply,[]);
            var selected=delivery.Images.Where(i=>ids.EnumerateArray().Any(id=>id.GetUInt32()==i.Image.Metadata.GetProperty("imageId").GetUInt32())).ToArray();
            foreach(var image in selected)RecordLookedImage(image.Pose);
            return new(reply,selected.Select(i=>i.Image).ToArray());
        }
        finally { exploreDelivery.Value=prior; }
    }

    internal static bool ExploreReactionRefusal(AiDriveActionResult result)=>
        !result.Admitted&&!result.OwnerRetired&&result.EngineResult is null&&result.Detail=="External actions are disabled by a reaction";

    private async Task<CommandResult> Explore(int maxSeconds,int limit,CancellationToken token)
    {
        var engine = Robot.Engine;
        if (!engine.Options.C2.ExploreStock) return new("not-admitted", false, null, null, "C2:explore-stock disabled; C2:map-explore retired");
        void Log(string detail) => engine.EmitStackLog($"{CozmoC2Settings.ExploreStockName}: {detail}");
        CommandResult Refuse(string reason)
        {
            Log(reason);
            return new("not-admitted", false, null, null, reason);
        }
        var owner = engine.Robot;
        if (owner?.NativeBehaviorRuntime is not { IsRetired: false } runtime || !engine.IsReadyDelivered)
            return CommandResult.NotReady();
        // Native planner/reactions remain active regardless of the retired C2 map overlay.
        bool floor = owner.C2ExploreFloorConfirmed;
        StockRoamingDestinations? roaming = null;
        var initialHazards = engine.RoomMap.Hazards(owner);
        var chargers = new ConcurrentDictionary<uint, byte>();
        var cubes = new ConcurrentDictionary<uint, byte>();
        var faces = new ConcurrentDictionary<int, byte>();
        var blockedLegs = new List<object>();
        int reactionRefusals=0,reactionWaits=0;
        var images=new List<ExploreImage>();var delivery=exploreDelivery.Value;
        TimeSpan scanSpent=TimeSpan.Zero;
        int scans=0,imagesSkipped=0;
        bool needScan=true;
        IDisposable? activity=null;
        UnexpectedMovementReport? movement = null;
        void Unexpected(UnexpectedMovementReport report) => Volatile.Write(ref movement, report);
        int legs=0,attemptedLegs=0,drivenLegs=0,failedLegs=0,consecutiveFailures=0;
        double distanceCoveredMm=0;
        uint origin = owner.CurrentOriginId;
        uint? hintAtStart=owner.C2HintTimestamp;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(maxSeconds),timeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        string? interruption = null;
        void Halt(string reason)
        {
            if (Interlocked.CompareExchange(ref interruption, reason, null) == null) stop.Cancel();
        }
        void Cliff(CliffReport report) { if (report.Sensors != CliffSensors.None) Halt("cliff detected"); }
        void Stopped()=>Halt("cliff stop (RobotStopped)");
        void Treads(OffTreadsState from, OffTreadsState to) { if (to != OffTreadsState.OnTreads) Halt("picked up or off treads"); }
        void ObjectSeen(RobotObservedObjectReport observation)
        {
            if (observation.Type == (uint)ObjectType.Charger_Basic) chargers.TryAdd(observation.ObjectId, 0);
            if (observation.Family == (uint)ObjectFamily.LightCube) cubes.TryAdd(observation.ObjectId, 0);
        }
        void FaceSeen(RobotObservedFaceReport observation) => faces.TryAdd(observation.FaceId, 0);
        string? Block()
        {
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying || runtime.IsRetired ||
                owner.CurrentOriginId != origin||owner.C2HintTimestamp!=hintAtStart) return "robot or map origin changed";
            if (floor && !owner.C2ExploreFloorConfirmed) return "operator floor confirmation was revoked";
            if (Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) return "picked up or off treads";
            if (Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow) return "cliff detected";
            if (!Robot.Sensors.CliffSensorEnabled || owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected) != true)
                return "cliff protection is disabled";
            if(owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true)return "pickup protection is disabled";
            if (Robot.Sensors.OnChargerPlatform || Robot.Sensors.OnChargerContacts) return "on charger";
            // Native current-reaction query 0x005A19EC. Physical safety
            // reactions end the host exploration; ordinary social reactions
            // or UnexpectedMovement (bounded obstacle recovery) do not.
            if(owner.BehaviorManagerOwner?.CurrentReactionTrigger is ReactionTrigger.CliffDetected or
                ReactionTrigger.RobotFalling or ReactionTrigger.RobotPickedUp or ReactionTrigger.RobotPlacedOnSlope or
                ReactionTrigger.RobotOnBack or ReactionTrigger.RobotOnFace or ReactionTrigger.RobotOnSide or
                ReactionTrigger.RobotShaken or ReactionTrigger.PlacedOnCharger)
                return "native safety reaction active";
            return null;
        }
        // Native external admission gate 0x0053D94C..0x0053D970;
        // reaction writer at 0x005A2110. Wait on the existing event signal
        // (same owner-bound contract as waitAdmittedMs), limited by explore's
        // linked deadline and safety cancellation. No action is fabricated.
        async Task<string?> WaitForExternalActions()
        {
            bool logged=false;
            while(true)
            {
                stop.Token.ThrowIfCancellationRequested();
                Task signal;
                lock(eventGate)signal=eventAvailable.Task;
                using(engine.EnterSynchronousOwner())
                {
                    if(Block() is {} blocked)return blocked;
                    if(!owner.ActionList.ExternalActionsDisabled)
                    {
                        if(logged)Log("external actions enabled; resuming exploration");
                        return null;
                    }
                    if(!logged)
                    {
                        logged=true;reactionWaits++;
                        Log($"waiting for native reaction {owner.BehaviorManagerOwner?.CurrentReactionTrigger} to release external actions");
                    }
                }
                await signal.WaitAsync(stop.Token).ConfigureAwait(false);
            }
        }
        async Task<string?> ScanStock()
        {
            // Shipped Hiking_LookInPlace360.json / native ExploreLookAroundInPlace
            // 0x005E1D80..0x005E3A10. Request one native Selection run, not eight
            // independently invented turns or a FacePositionUpdated reaction lock.
            scans++;
            var started = timeProvider.GetTimestamp();
            try { return await runtime.ScanForC2Goal("Hiking_LookInPlace360", null, stop.Token).ConfigureAwait(false); }
            finally { scanSpent += timeProvider.GetElapsedTime(started); }
        }

        async Task CaptureLegImage()
        {
            if(images.Count>=ExploreImageLimit){imagesSkipped++;return;}
            uint? stamp;CameraFrame? previous;
            using(engine.EnterSynchronousOwner())
            {
                if(Block() is not null||stop.IsCancellationRequested)return;
                stamp=owner.StoredState?.Timestamp;lock(cameraGate)previous=receivedCamera?.Frame;
            }
            using var view=new CancellationTokenSource(TimeSpan.FromMilliseconds(ExploreLegViewMs),timeProvider);
            using var capture=CancellationTokenSource.CreateLinkedTokenSource(view.Token,stop.Token);
            try
            {
                var frame=await WaitSettledCamera(owner,origin,stamp,previous,capture.Token).ConfigureAwait(false);
                using(engine.EnterSynchronousOwner())
                {
                    if(Block() is not null||stop.IsCancellationRequested)return;
                    // Returned image pose uses native exposure history, camera
                    // pose 0x00510FFC and WasCameraMoving 0x00642802.
                    var image=GetCameraImageCore(false,false,out var aim,frame);
                    if(aim is {Failure:null,Position:not null}&&aim.Origin==origin&&ReferenceEquals(aim.Owner,owner))
                        images.Add(new(image,aim,legs));
                    else imagesSkipped++;
                }
            }
            catch(OperationCanceledException) when(view.IsCancellationRequested&&!stop.IsCancellationRequested){imagesSkipped++;}
            catch(InvalidOperationException){imagesSkipped++;}
        }

        CommandResult Finish(string reason, bool success)
        {
            Log(reason);
            // Register only the bounded leg-end image IDs included in this
            // reply, using the captured exposure pose rather than today's pose.
            var now=timeProvider.GetUtcNow();
            lock(cameraGate)
            {
                CullReturnedImages(now);
                foreach(var image in images)
                    if(ReferenceEquals(image.Pose.Owner,engine.Robot)&&!image.Pose.Owner.Lifetime.Destroying)
                        returnedImages[image.Image.Metadata.GetProperty("imageId").GetUInt32()]=image.Pose with {DeliveredAt=now};
            }
            if(delivery is not null)delivery.Images=images.ToArray();
            var imageIds=images.Select(i=>i.Image.Metadata.GetProperty("imageId").GetUInt32()).ToArray();
            var imageReports=images.Select((i,index)=>new {imageId=imageIds[index],i.Leg,originId=i.Pose.Origin,
                robotTimestamp=i.Pose.Timestamp,worldHeadingRad=i.Pose.Body,headAngleRad=i.Pose.Head,
                movingAtCapture=i.Image.Metadata.GetProperty("movingAtCapture"),contentIndex=index+1}).ToArray();
            var newHazards = engine.RoomMap.Hazards(owner).Where(h => !initialHazards.Any(old =>
                old.Origin == h.Origin && old.Type == h.Type && old.ObjectId == h.ObjectId &&
                old.LocalPolygon.SequenceEqual(h.LocalPolygon))).ToArray();
            // Host report only: the complete hazard overlay and visited set
            // still feed exploration/planning. Keep the nearest current-map
            // hazards, report omissions, and bound the serialized result.
            WorldPose? pose;
            using(engine.EnterSynchronousOwner())
            using(Robot.LocalizationWorld.EnterPoseMutation()) pose=ReadWorldPose();
            var orderedHazards=newHazards.OrderBy(h=>HazardDistance(h,pose)).ThenBy(h=>h.AgeMs).ToArray();
            int detail=Math.Min(limit,MapDetailLimit);
            JsonElement report;
            while(true)
            {
                var selected=orderedHazards.Where(h=>h.LocalPolygon.Length<=MapMaximumPolygonVertices &&
                    (h.CurrentPolygon?.Length??0)<=MapMaximumPolygonVertices).Take(detail).ToArray();
                var shownChargers=chargers.Keys.Order().Take(detail).ToArray();
                var shownCubes=cubes.Keys.Order().Take(detail).ToArray();
                var shownFaces=faces.Keys.Order().Take(detail).ToArray();
                var shownBlocked=blockedLegs.Take(detail).ToArray();
                var layers=orderedHazards.GroupBy(h=>h.Origin).Take(detail).Select(g=>new {
                    origin=g.Key,hazardCount=g.Count(),hazardsOmitted=g.Count()-selected.Count(h=>h.Origin==g.Key) }).ToArray();
                report=JsonSerializer.SerializeToElement(new { reason,completedLegs=legs,legsAttempted=attemptedLegs,legsDriven=drivenLegs,failedLegs,consecutiveFailures,reactionRefusals,reactionWaits,distanceCoveredMm,roamingRadiusMm=StockRoamingDestinations.RadiusMm,floorConfirmed=floor,limit,detailLimit=detail,
                    scanActiveMs=scanSpent.TotalMilliseconds,scans,imageIds,images=imageReports,imageLimit=ExploreImageLimit,imagesSkipped,
                    chargerIds=shownChargers,cubeIds=shownCubes,faceIds=shownFaces,newHazards=selected,blockedLegs=shownBlocked,
                    hazardLayers=layers,omitted=new { chargerIds=chargers.Count-shownChargers.Length,
                        cubeIds=cubes.Count-shownCubes.Length,faceIds=faces.Count-shownFaces.Length,
                        newHazards=newHazards.Length-selected.Length,blockedLegs=blockedLegs.Count-shownBlocked.Length,
                        hazardLayers=orderedHazards.Select(h=>h.Origin).Distinct().Count()-layers.Length } },Json);
                if(System.Text.Encoding.UTF8.GetByteCount(report.GetRawText())<=ContextByteLimit)break;
                if(detail==0)throw new InvalidOperationException("Explore report exceeds its fixed response budget.");
                detail/=2;
            }
            return success ? CommandResult.Confirmed(report) : new("interrupted", false, null, null, reason, Report: report);
        }
        if (Interlocked.CompareExchange(ref exploring, 1, 0) != 0) return Refuse("explore already running");
        Robot.Sensors.CliffDetectedInternal += Cliff;
        Robot.Sensors.RobotStoppedInternal += Stopped;
        Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
        Robot.Sensors.OffTreadsStateChangedInternal += Treads;
        engine.RobotObservedObject += ObjectSeen;
        engine.RobotObservedFace += FaceSeen;
        try
        {
            Log($"starting stock exploration with {maxSeconds} second limit; operator floor opt-in: {floor}");
            using(engine.EnterSynchronousOwner())
            {
                if(Block() is {} blocked)return Finish(blocked,false);
                activity=runtime.BeginAiCommand();
            }
            while (true)
            {
                if(await WaitForExternalActions().ConfigureAwait(false) is {} initialWaitFailure)return Finish(initialWaitFailure,false);
                if(needScan)
                {
                    Log("requesting native Hiking_LookInPlace360");
                    string? failure=await ScanStock().ConfigureAwait(false);
                    stop.Token.ThrowIfCancellationRequested();
                    if(failure=="External actions are disabled by a reaction")continue;
                    if(failure is not null)return Finish(failure,false);
                    needScan=false;
                    if (!floor)
                    {
                        await CaptureLegImage().ConfigureAwait(false);
                        return Finish("operator floor not confirmed; native in-place scan only",true);
                    }
                }
                if(await WaitForExternalActions().ConfigureAwait(false) is {} waitingFailure)return Finish(waitingFailure,false);
                Task<AiDriveActionResult> drive;
                RoomPose goal;
                Vec2 legStart;
                using (engine.EnterSynchronousOwner())
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (Block() is { } blocked) return Finish(blocked, false);
                    using var mutation = Robot.LocalizationWorld.EnterPoseMutation();
                    if (ReadWorldPose() is not { } pose || Robot.LocalizationWorld.Maps.Current is not { } map)
                        return Finish("current map unavailable", false);
                    var start=legStart=new Vec2(pose.XMm,pose.YMm);
                    var manipulation = runtime.Manipulation;
                    if (manipulation?.Planner is not { } planner || owner.CarryingOwner is not { } carrying)
                        return Finish("native planner or carrying state unavailable", false);
                    // Native BehaviorLookAround selects points in a 150mm region,
                    // not a frontier from unknown map cells. C2 repeats this native
                    // geometry only on the operator-confirmed floor.
                    roaming ??= new StockRoamingDestinations(new RoomPose(pose.XMm, pose.YMm, pose.HeadingRad), engine.ContextRandom);
                    RoomPose? next = null;
                    while (roaming.Next() is { } candidate)
                    {
                        if (!owner.TryGetNativeOriginOwner(origin, out var root) || root is null)
                            return Finish("native origin unavailable", false);
                        using var goalPose = new Pose3d(Rotation3d.FromAngleAxis((float)candidate.HeadingRad, new Vec3(0,0,1)),
                            new Vec3(candidate.XMm,candidate.YMm,0), parent: root);
                        // 0x005C486A / 0x005C48D4: unpadded robot quad; pad the
                        // located object's slot-50 quad by 10mm in the predicate.
                        var footprint = ObjectFootprint.RobotBoundingQuadXY(goalPose, 0);
                        bool collision = false;
                        foreach (var obj in manipulation.World.LocatedObjects.Where(o => o.OriginId == origin))
                        {
                            if (!obj.TryObservableBoundingQuad50(obj.NativePose, 10, out var quad))
                                return Finish("MISSING: stock roaming located-object footprint unavailable", false);
                            if (footprint.Intersects(quad!)) { collision = true; break; }
                        }
                        if (collision) continue;
                        if (map.ReadC2SurfaceBoundary?.Invoke() is { } boundary && !boundary.Allows(new(candidate.XMm,candidate.YMm))) continue;
                        next = candidate;
                        break;
                    }
                    if (next is null)
                    {
                        roaming = null;
                        needScan = true;
                        continue;
                    }
                    goal = next.Value;
                    attemptedLegs++;
                    Log(FormattableString.Invariant($"driving leg {attemptedLegs} to ({goal.XMm:F0}, {goal.YMm:F0}) mm"));
                    Add("explore-leg", new { leg = attemptedLegs, goal.XMm, goal.YMm, goal.HeadingRad, state = "started" });
                    Volatile.Write(ref movement, null);
                    drive = Robot.Motion.QueueAiStockRoamAsync((float)goal.XMm, (float)goal.YMm, (float)goal.HeadingRad, stop.Token);
                }
                var result = await drive.ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                double remaining=double.PositiveInfinity;
                using(engine.EnterSynchronousOwner())
                {
                    if(Block() is {} safety)return Finish(safety,false);
                    if(result.OwnerRetired)return Finish("owner retired during exploration leg",false);
                    using var mutation=Robot.LocalizationWorld.EnterPoseMutation();
                    if(ReadWorldPose() is {} here)
                    {
                        var now=new Vec2(here.XMm,here.YMm);
                        if(result.Admitted)distanceCoveredMm+=(now-legStart).Length;
                        remaining=(now-new Vec2(goal.XMm,goal.YMm)).Length;
                    }
                }
                if(!result.Admitted)
                {
                    // A rejected action has no physical leg.
                    // Recompute the goal after the reaction has retired.
                    if(ExploreReactionRefusal(result))
                    {
                        reactionRefusals++;
                        Add("explore-leg",new {leg=attemptedLegs,state="reaction-refused"});
                        Log("leg admission refused by native reaction; waiting without counting a failed leg");
                        if(await WaitForExternalActions().ConfigureAwait(false) is {} refusedFailure)return Finish(refusedFailure,false);
                        continue;
                    }
                    return Finish("leg not admitted: "+result.Detail,false);
                }
                drivenLegs++;
                bool reached=result.Admitted&&result.EngineResult==0;
                if(!reached)
                {
                    var obstruction = Volatile.Read(ref movement);
                    failedLegs++;consecutiveFailures++;
                    Log($"leg {attemptedLegs} failed: {result.EngineResult:X8} {result.Detail}; skipping stock destination");
                    // Native UnexpectedMovement places its side-specific obstacle
                    // (0x0063E6D4..0x0063EAF0) and runs the lift-safe reaction
                    // (0x00609B12..0x00609B92). A refusal before motion has no
                    // physical obstacle location. Exclude its goal in this run.
                    var blocker = new { goal, result.EngineResult, movement = obstruction };
                    blockedLegs.Add(blocker);
                    Add("explore-leg", new { state = "blocked", blocker });
                    continue;
                }
                legs++;consecutiveFailures=0;
                Add("explore-leg", new { leg = attemptedLegs, state = "completed",nativeResult=result.EngineResult,remainingMm=remaining });
                await CaptureLegImage().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            string reason = interruption ?? (token.IsCancellationRequested ? "cancelled" : "time limit reached");
            return Finish(reason, reason == "time limit reached");
        }
        finally
        {
            using (engine.EnterSynchronousOwner())
            {
                Robot.Sensors.CliffDetectedInternal -= Cliff;
                Robot.Sensors.RobotStoppedInternal -= Stopped;
                activity?.Dispose();
                Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
                Robot.Sensors.OffTreadsStateChangedInternal -= Treads;
            }
            engine.RobotObservedObject -= ObjectSeen;
            engine.RobotObservedFace -= FaceSeen;
            Volatile.Write(ref exploring, 0);
        }
    }
}
