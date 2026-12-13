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
    internal const double ExploreScanShare=.25;
    internal const int ExploreImageLimit=4;
    internal readonly record struct ExploreBlockedDirection(Vec2 At,double Heading);
    private const int ExploreScanViewMs=250,ExploreLegViewMs=750;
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

    // C2 host policy: sample radial frontier candidates, favor the nearest to
    // the configured preferred distance (default 600mm) within 400..1000mm.
    // Unknown/unlooked is not safe floor; native collision rays 0x0068176E
    // and footprint 0x008515F8 prefilter, then native DriveToPose plans.
    internal static RoomPose? ChooseExploreLeg(MemoryMap map, Vec2 start, double heading, List<Vec2> visited,
        LatticeEnvironment? obstacles = null,double minimum=150,double preferred=600,HashSet<LookedCell>? looked=null,IReadOnlyList<ExploreBlockedDirection>? blockedDirections=null)
    {
        if(!double.IsFinite(minimum)||minimum<90||minimum>400||!double.IsFinite(preferred)||preferred<400||preferred>1000)
            return null;
        var cells=map.Tree.CaptureCells(start.X,start.Y,1000).Cells;
        var lengths=Enumerable.Range(4,7).Select(i=>i*100d).Append(preferred)
            .Distinct().OrderBy(d=>Math.Abs(d-preferred)).Concat(new[]{300d,200d,minimum}).Where(d=>d>=minimum).Distinct().ToArray();
        RoomPose? clear=null;
        var boundary=map.ReadC2SurfaceBoundary?.Invoke();
        foreach(double length in lengths)
        foreach(int degrees in new[]{0,45,-45,90,-90,135,-135,180})
        {
            double direction=heading+degrees*Math.PI/180;
            var forward=new Vec2(Math.Cos(direction),Math.Sin(direction));
            var left=new Vec2(-forward.Y,forward.X);
            var end=start+forward*length;
            if(boundary is not null && (!boundary.Allows(start)||!boundary.Allows(end)))continue;
            // C2: avoid the failed heading sector near its last obstruction; the
            // native collision obstacle remains the actual planning safety input.
            if(blockedDirections?.Any(b=>(b.At-start).Length<minimum&&
                Math.Abs(Math.IEEERemainder(direction-b.Heading,Math.Tau))<Math.PI/8)==true)continue;
            // Failed or visited frontier neighborhoods are skipped for this call.
            if(visited.Any(v=>(v-end).Length<minimum/2))continue;
            if(obstacles is not null)
            {
                int steps=(int)Math.Ceiling(length/obstacles.Primitives.ResolutionMm);
                bool blocked=false;
                for(int step=0;step<=steps&&!blocked;step++)
                {
                    var point=start+forward*(step*length/steps);
                    blocked=obstacles.IsInCollision((float)point.X,(float)point.Y,(float)direction);
                }
                if(blocked)continue;
            }
            if(new[]{0,-30,30}.Any(side=>map.HasPlanningCollisionRay(start+left*side,end+left*side)))continue;
            var goal=new RoomPose(end.X,end.Y,Math.Atan2(forward.Y,forward.X));
            bool unknown=!cells.Any(c=>c.Type!=MemoryMapContentType.Unknown&&c.Bounds.MinX<=end.X&&c.Bounds.MaxX>=end.X&&c.Bounds.MinY<=end.Y&&c.Bounds.MaxY>=end.Y);
            bool unlooked=looked is null||!looked.Contains(LookedCell.At(end.X,end.Y));
            if(unknown&&unlooked)return goal;
            clear??=goal;
        }
        return clear;
    }

    internal static bool ExploreReactionRefusal(AiDriveActionResult result)=>
        !result.Admitted&&!result.OwnerRetired&&result.EngineResult is null&&result.Detail=="External actions are disabled by a reaction";

    internal static bool ExploreLegReached(uint? result,double remainingMm)=>
        result==0||result==0x04000002u&&double.IsFinite(remainingMm)&&remainingMm<=50;

    private async Task<CommandResult> Explore(int maxSeconds,int limit,CancellationToken token)
    {
        var engine = Robot.Engine;
        if (!engine.Options.C2.MapExplore)
            return engine.Options.C2.ExploreRoam
                ? await ExploreRoamRun(maxSeconds, limit, token).ConfigureAwait(false)
                : engine.Options.C2.ExploreHiking
                ? await ExploreHikingRun(maxSeconds, limit, token).ConfigureAwait(false)
                : new("not-admitted", false, null, null, "C2:explore-roam, C2:explore-hiking and C2:map-explore are disabled");
        void Log(string detail) => engine.EmitStackLog($"{CozmoC2Settings.MapExploreName}: {detail}");
        CommandResult Refuse(string reason)
        {
            Log(reason);
            return new("not-admitted", false, null, null, reason);
        }
        var owner = engine.Robot;
        if (owner?.NativeBehaviorRuntime is not { IsRetired: false } runtime || !engine.IsReadyDelivered)
            return CommandResult.NotReady();
        if (!engine.Options.C2.ObstacleMemory) return Refuse("remembered hazard overlay is disabled");
        var initialHazards = engine.RoomMap.Hazards(owner);
        var chargers = new ConcurrentDictionary<uint, byte>();
        var cubes = new ConcurrentDictionary<uint, byte>();
        var faces = new ConcurrentDictionary<int, byte>();
        var visited = new List<Vec2>();
        var blockedLegs = new List<object>();
        var blockedDirections=new List<ExploreBlockedDirection>();
        int reactionRefusals=0,reactionWaits=0;
        var images=new List<ExploreImage>();var delivery=exploreDelivery.Value;
        var scanBudget=TimeSpan.FromSeconds(maxSeconds*ExploreScanShare);
        TimeSpan scanSpent=TimeSpan.Zero,scanCleanup=TimeSpan.Zero;
        int scans=0,scanSteps=0,imagesSkipped=0;
        bool scanBudgetReached=false,needScan=true;
        IDisposable? activity=null;
        UnexpectedMovementReport? movement = null;
        void Unexpected(UnexpectedMovementReport report) => Volatile.Write(ref movement, report);
        int legs=0,attemptedLegs=0,drivenLegs=0,failedLegs=0,consecutiveFailures=0,nearArrivals=0;
        double distanceCoveredMm=0;
        double minimum=engine.Options.C2.ExploreMinimumLegMm,preferred=engine.Options.C2.ExplorePreferredFrontierMm;
        if(!double.IsFinite(minimum)||minimum<90||minimum>400||!double.IsFinite(preferred)||preferred<400||preferred>1000)
            return Refuse("Invalid exploration settings: minimum 90–400mm, preferred 400–1000mm");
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
        async Task<string?> ScanWithFaceLock()
        {
            var remaining=scanBudget-scanSpent;
            if(remaining<=TimeSpan.Zero){scanBudgetReached=true;return null;}
            var started=timeProvider.GetTimestamp();
            using var window=new CancellationTokenSource(remaining,timeProvider);
            using var scanStop=CancellationTokenSource.CreateLinkedTokenSource(stop.Token,window.Token);
            // C2-MAP-EXPLORE-3: retain the sole face-ack reaction lock only
            // over scan motion. Manager 0x005A27F6/0x005A3A52.
            var manager=owner.BehaviorManagerOwner;
            if(manager is null)return "native reaction manager unavailable";
            string id=CozmoC2Settings.MapExploreName+":scan:"+Guid.NewGuid().ToString("N");
            bool acquired=false;
            bool Current()=>ReferenceEquals(engine.Robot,owner)&&!owner.Lifetime.Destroying&&!runtime.IsRetired&&
                ReferenceEquals(owner.BehaviorManagerOwner,manager);
            string? Check(CommandResult? result=null)
            {
                stop.Token.ThrowIfCancellationRequested();
                if(Block() is {} blocked)return blocked;
                if(window.IsCancellationRequested)return null;
                return result is null||result is {Admitted:true,EngineResult:0,OwnerRetired:false}?null:result.Detail??"native scan action failed";
            }
            try
            {
                Task<CommandResult> head;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return "scan owner retired";
                    scanStop.Token.ThrowIfCancellationRequested();
                    var mask=new bool[BehaviorManager.TriggerCount];mask[(int)ReactionTrigger.FacePositionUpdated]=true;
                    acquired=true;manager.DisableReactionsWithLock(id,mask,stopCurrent:false);
                    Log("low-head scan FacePositionUpdated lock held; safety reactions unchanged");
                    if(!Current())return "scan owner retired while acquiring face lock";
                    // Native charger-align child uses zero head (0x0054E1C4..0x0054E270);
                    // same low-head search as C2-GO-HOME-2; no face-search animation.
                    scans++;head=FromAction(Robot.Motion.QueueAiHeadAngleAsync(0,scanStop.Token));
                }
                var lowered=await head.ConfigureAwait(false);
                using(engine.EnterSynchronousOwner())
                {
                    if(Check(lowered) is {} failure)return failure;
                    if(window.IsCancellationRequested)return null;
                }
                for(int step=0;step<8;step++)
                {
                    Task<CommandResult> turn;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(Check() is {} failure)return failure;
                        if(window.IsCancellationRequested)return null;
                        // Native turn G2E 0x0052AE74..0x0052AEBA, default speed/accel.
                        turn=FromAction(Robot.Motion.QueueAiTurnInPlaceAsync(MathF.PI/4,TurnInPlaceAction.DefaultMaxSpeed,
                            TurnInPlaceAction.DefaultAccel,absolute:false,cancellationToken:scanStop.Token));
                    }
                    var ended=await turn.ConfigureAwait(false);
                    uint? stamp;CameraFrame? previous;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(Check(ended) is {} failure)return failure;
                        if(window.IsCancellationRequested)return null;
                        scanSteps++;stamp=owner.StoredState?.Timestamp;lock(cameraGate)previous=receivedCamera?.Frame;
                    }
                    // Allow a fresh normal camera view without letting an image
                    // delay consume the whole exploration budget. No image is
                    // returned or marked as looked during an internal sweep.
                    using var view=new CancellationTokenSource(TimeSpan.FromMilliseconds(ExploreScanViewMs),timeProvider);
                    using var viewStop=CancellationTokenSource.CreateLinkedTokenSource(view.Token,scanStop.Token);
                    try{await WaitSettledCamera(owner,origin,stamp,previous,viewStop.Token).ConfigureAwait(false);}
                    catch(OperationCanceledException) when(view.IsCancellationRequested&&!scanStop.IsCancellationRequested){}
                    catch(InvalidOperationException) when(Current()){}
                }
                using(engine.EnterSynchronousOwner())return Check();
            }
            catch(OperationCanceledException) when(window.IsCancellationRequested&&!stop.IsCancellationRequested)
            {return null;}
            finally
            {
                if(acquired)
                {
                    using(engine.EnterSynchronousOwner())if(Current())manager.RemoveDisableReactionsLock(id);
                    Log("low-head scan ended; own face reaction lock released or owner retired");
                }
                var elapsed=timeProvider.GetElapsedTime(started);
                var allotted=elapsed>remaining?remaining:elapsed;
                scanSpent+=allotted;
                if(elapsed>allotted)scanCleanup+=elapsed-allotted;
                if(window.IsCancellationRequested||scanSpent>=scanBudget)scanBudgetReached=true;
            }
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
                report=JsonSerializer.SerializeToElement(new { reason,completedLegs=legs,legsAttempted=attemptedLegs,legsDriven=drivenLegs,failedLegs,consecutiveFailures,reactionRefusals,reactionWaits,nearArrivals,distanceCoveredMm,minimumLegMm=minimum,preferredFrontierMm=preferred,limit,detailLimit=detail,
                    scanShare=ExploreScanShare,scanBudgetMs=scanBudget.TotalMilliseconds,
                    scanActiveMs=scanSpent.TotalMilliseconds,scanCleanupMs=scanCleanup.TotalMilliseconds,scanBudgetReached,
                    scans,scanSteps,imageIds,images=imageReports,imageLimit=ExploreImageLimit,imagesSkipped,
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
            Log($"starting exploration with {maxSeconds} second limit, {ExploreScanShare:P0} scan share");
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
                    Log("looking around in place with head low");
                    string? failure=await ScanWithFaceLock().ConfigureAwait(false);
                    stop.Token.ThrowIfCancellationRequested();
                    if(failure=="External actions are disabled by a reaction")continue;
                    if(failure is not null)return Finish(failure,false);
                    needScan=false;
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
                    visited.Add(start);
                    var manipulation = runtime.Manipulation;
                    if (manipulation?.Planner is not { } planner || owner.CarryingOwner is not { } carrying)
                        return Finish("native planner or carrying state unavailable", false);
                    // ComputePath imports the current world before validating goals
                    // at 0x004FD2B0..0x004FD382. Isolate the chooser's buckets
                    // from the native planner worker while using the same inputs.
                    var obstacles = new LatticeEnvironment(planner.Env.Primitives);
                    if (!obstacles.ImportBlockWorldObstaclesWithCarrying(manipulation.World,
                        () => LatticeCarryingState.FromRaw(carrying.CarriedObjectId), false))
                        return Finish("native obstacle import failed", false);
                    if (ChooseExploreLeg(map,start,pose.HeadingRad,visited,obstacles,minimum,preferred,CurrentLooked(engine.RoomMap.LookedLayers(owner)),blockedDirections) is not { } next)
                    {
                        if(scanBudgetReached)return Finish("no clear unexplored leg; scan budget exhausted",legs>0);
                        Log("no clear unexplored leg; using remaining scan budget");
                        needScan=true;continue;
                    }
                    goal = next;
                    attemptedLegs++;
                    Log(FormattableString.Invariant($"driving leg {attemptedLegs} to ({goal.XMm:F0}, {goal.YMm:F0}) mm"));
                    Add("explore-leg", new { leg = attemptedLegs, goal.XMm, goal.YMm, goal.HeadingRad, state = "started" });
                    Volatile.Write(ref movement, null);
                    drive = Robot.Motion.QueueAiGotoPoseAsync((float)goal.XMm, (float)goal.YMm, (float)goal.HeadingRad, stop.Token);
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
                    // A rejected action has no physical leg or failed frontier.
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
                visited.Add(new(goal.XMm,goal.YMm));
                bool reached=result.Admitted&&ExploreLegReached(result.EngineResult,remaining);
                if(reached&&result.EngineResult!=0)nearArrivals++;
                if(!reached)
                {
                    var obstruction = Volatile.Read(ref movement);
                    if(obstruction is not null)
                    {
                        using(engine.EnterSynchronousOwner())
                        using(Robot.LocalizationWorld.EnterPoseMutation())
                            if(ReadWorldPose() is {} stoppedAt)blockedDirections.Add(new(new(stoppedAt.XMm,stoppedAt.YMm),Math.Atan2(goal.YMm-legStart.Y,goal.XMm-legStart.X)));
                    }
                    failedLegs++;consecutiveFailures++;
                    Log($"leg {attemptedLegs} failed: {result.EngineResult:X8} {result.Detail}; skipping frontier ({consecutiveFailures}/3)");
                    // Native UnexpectedMovement places its side-specific obstacle
                    // (0x0063E6D4..0x0063EAF0) and runs the lift-safe reaction
                    // (0x00609B12..0x00609B92). A refusal before motion has no
                    // physical obstacle location. Exclude its goal in this run.
                    var blocker = new { goal, result.EngineResult, movement = obstruction };
                    blockedLegs.Add(blocker);
                    Add("explore-leg", new { state = "blocked", blocker });
                    if(consecutiveFailures>=3)return Finish("three failed legs in a row",false);
                    Task<AiDriveActionResult>? retreat = null;
                    using (engine.EnterSynchronousOwner())
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        if (Block() is { } blocked) return Finish(blocked, false);
                        // C2 only selects a retreat for a measured front obstruction.
                        // Use the native backing action and its distance/speed from
                        // 0x00605332..0x0060536C, with the engine reaction retaining priority.
                        if (obstruction?.Side == UnexpectedMovementSide.Front && !owner.ActionList.ExternalActionsDisabled &&
                            runtime.Manipulation is { Planner: { } backend } m && owner.CarryingOwner is { } carried)
                        {
                            using var mutation = m.World.EnterPoseMutation();
                            if (ReadWorldPose() is { } here)
                            {
                                var rear = new LatticeEnvironment(backend.Env.Primitives);
                                bool clear = rear.ImportBlockWorldObstaclesWithCarrying(m.World,
                                    () => LatticeCarryingState.FromRaw(carried.CarriedObjectId), false);
                                for (double d = 0; clear && d < -ReactToCliffBehavior.BackUpDistanceMm + rear.Primitives.ResolutionMm;
                                    d += rear.Primitives.ResolutionMm)
                                {
                                    double distance = Math.Min(d, -ReactToCliffBehavior.BackUpDistanceMm);
                                    clear = !rear.IsInCollision((float)(here.XMm-distance*Math.Cos(here.HeadingRad)),
                                        (float)(here.YMm-distance*Math.Sin(here.HeadingRad)), (float)here.HeadingRad);
                                }
                                if (clear) retreat = Robot.Motion.QueueAiDriveStraightAsync(ReactToCliffBehavior.BackUpDistanceMm,
                                    ReactToCliffBehavior.BackUpSpeedMmps, true, stop.Token);
                            }
                        }
                    }
                    if (retreat is not null)
                    {
                        var backed = await retreat.ConfigureAwait(false);
                        Add("explore-leg", new { state = "back-off", backed.Admitted, backed.EngineResult, backed.Detail });
                        if (backed.OwnerRetired) return Finish("owner retired during back-off", false);
                    }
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
