using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private async Task<CommandResult> TurnToPixel(uint id, int x, int? y, CancellationToken token)
    {
        var engine = Robot.Engine;
        EngineRobot owner;
        uint origin;
        uint? hintAtAdmission;
        float body;
        float? head;
        CameraCalibration scaled;
        C2CarryViewReport? carryView=null;
        Task<CommandResult> turn;
        using (engine.EnterSynchronousOwner())
        {
            ReturnedImagePose? image;
            lock (cameraGate)
            {
                CullReturnedImages(timeProvider.GetUtcNow());
                returnedImages.TryGetValue(id,out image);
            }
            if (image is null || !ReferenceEquals(image.Owner,engine.Robot) || image.Owner.Lifetime.Destroying)
                return Refused("Unknown or expired imageId (60-second returned-image window). Read get_camera_image again.");
            owner=image.Owner;
            origin=image.Origin;hintAtAdmission=owner.C2HintTimestamp;
            if(hintAtAdmission is uint hint && unchecked((int)(image.Timestamp-hint))<=0)
                return Refused("Exposure predates the explicit map hint. Read a fresh camera image.");
            if(owner.CurrentOriginId!=origin)
                return Refused("Image pose origin changed. Read get_camera_image again.");
            if(image.Failure is not null || image.Calibration is null)
                return Refused(image.Failure ?? "No stamped exposure pose.");
            scaled=image.Calibration;
            // Same native angular model 0x0051879C, but based on the image's
            // stamped pose, not the current head/body or now-culled history.
            // The queued absolute turn uses the current native pose internally.
            var angles = TurnTowardsImagePoint.Angles(scaled,x,y??scaled.CenterY,image.Body,image.Head);
            body = (float)angles.BodyRad;
            head = y is null ? null : (float)angles.HeadRad;
            turn = FromAction(Robot.Motion.QueueAiTurnInPlaceAsync(body, TurnInPlaceAction.DefaultMaxSpeed,
                TurnInPlaceAction.DefaultAccel, absolute: true, cancellationToken: token));
        }
        var result = await turn.ConfigureAwait(false);
        if (result.EngineResult == 0 && head is { } tilt)
        {
            Task<AiHeadActionResult> move;
            using (engine.EnterSynchronousOwner())
            {
                if (Volatile.Read(ref disposed) || !ReferenceEquals(owner, engine.Robot) || owner.Lifetime.Destroying || owner.CurrentOriginId != origin || owner.C2HintTimestamp!=hintAtAdmission)
                    return Refused("Bridge, owner or origin changed during turn.") with { Report = new { imageId = id, bodyRadians = body } };
                move = Robot.Motion.QueueAiHeadAngleAsync(tilt, token);
            }
            var headResult=await move.ConfigureAwait(false);carryView=headResult.CarryView;
            result=await FromAction(Task.FromResult(headResult)).ConfigureAwait(false);
        }
        PixelPrediction? expectedPixel = null;
        using (engine.EnterSynchronousOwner())
        {
            if (result.EngineResult == 0 && ReferenceEquals(owner, engine.Robot) &&
                !owner.Lifetime.Destroying && owner.CurrentOriginId == origin && owner.C2HintTimestamp==hintAtAdmission && owner.StoredState is { } state)
            {
                // Host diagnostic only: invert the native angular aim model at
                // 0x0051879C using the measured final heading and head angle.
                // Without a depth observation, translation/parallax is not known.
                expectedPixel = ExpectedPixel(scaled, body, head, owner.GetCheckedMainPose().AngleAroundZ, state.HeadAngle);
            }
        }
        return result with { Report = carryView is null ? new { imageId = id, bodyRadians = body, headRadians = head, expectedPixel } :
            (object)new { imageId=id,bodyRadians=body,headRadians=head,expectedPixel,carryView.Clamped,carryView.AppliedRadians,carryView.MaximumRadians,carryView.LiftHeightMm,carryView.Reason } };
    }

    internal sealed record PixelPrediction(double X, double? Y, bool WithinFrame);

    internal static PixelPrediction? ExpectedPixel(CameraCalibration cal, double targetBody, double? targetHead,
        double observedBody, double observedHead)
    {
        double h = Math.IEEERemainder(targetBody - observedBody, Math.Tau);
        double? v = targetHead is { } tilt ? tilt - observedHead : null;
        if (!double.IsFinite(h) || Math.Abs(h) >= Math.PI / 2 ||
            v is { } pitch && (!double.IsFinite(pitch) || Math.Abs(pitch) >= Math.PI / 2)) return null;
        double x = cal.CenterX - cal.FocalLengthX * Math.Tan(h);
        double? y = v is { } p ? cal.CenterY - cal.FocalLengthY * Math.Tan(p) : null;
        return new(x, y, x >= 0 && x < cal.Columns && (y is null || y >= 0 && y < cal.Rows));
    }

    // Bounded bridge orchestration, not an engine action or navigation algorithm.
    // Uses the same native camera turn and DriveStraight factory (0x00529EF6..1A).
    internal const float ApproachMaximumDistanceMm = 200f;
    internal const float ApproachSpeedMmps = 50f;

    private async Task<CommandResult> ApproachPixel(uint id, int x, int? y, float? requestedDistance, float? stopShortMm, bool waitForStill, CancellationToken token,bool facePointWithinMargin=false)
    {
        var engine = Robot.Engine;
        EngineRobot? owner;
        uint origin;
        uint? hintAtAdmission;
        float cap=Math.Min(requestedDistance??ApproachMaximumDistanceMm,ApproachMaximumDistanceMm);
        float distance=cap;
        GroundEstimate? ground=null;
        bool withinMargin=false;
        JsonElement? freshImage = null;
        string? freshImageReason = null;
        float StopDistance(double range)=>Math.Min(cap,(float)Math.Max(0,range-(stopShortMm??0)));
        using (engine.EnterSynchronousOwner())
        {
            owner = engine.Robot;
            if (owner is null || owner.Lifetime.Destroying || !engine.IsReadyDelivered || engine.ConnectionState != 2)
                return CommandResult.NotReady();
            origin = owner.CurrentOriginId;hintAtAdmission=owner.C2HintTimestamp;
            if(stopShortMm.HasValue)
            {
                if(y is not int py)return Refused("stopShortMm requires a floor pixel y");
                var resolved=ResolveGroundPixel(owner,id,x,py);
                if(resolved.Estimate is not { } estimate)return Refused(resolved.Failure??"floor projection failed");
                ground=estimate;distance=StopDistance(estimate.DistanceMm);
            }
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        string? interruption = null;
        void Halt(string reason)
        {
            if (Interlocked.CompareExchange(ref interruption, reason, null) == null) stop.Cancel();
        }
        void Cliff(CliffReport report) { if (report.Sensors != CliffSensors.None) Halt("cliff detected"); }
        // The native D4 enabled-cliff path ends behavior, cancels actions and
        // broadcasts RobotStopped at 0x00535436..80, before this observer.
        void Stopped() => Halt("cliff stop (RobotStopped)");
        void Unexpected(UnexpectedMovementReport report) => Halt("unexpected movement");
        void Treads(OffTreadsState from, OffTreadsState to) { if (to != OffTreadsState.OnTreads) Halt("robot off treads"); }
        string? Block()
        {
            if (Volatile.Read(ref interruption) is { } reason) return reason;
            if (Volatile.Read(ref disposed)) return "bridge session ended";
            if (!ReferenceEquals(owner, engine.Robot) || owner.Lifetime.Destroying || owner.CurrentOriginId != origin || owner.C2HintTimestamp!=hintAtAdmission)
                return "robot or map origin changed";
            if (Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow) return "cliff detected";
            if (!Robot.Sensors.CliffSensorEnabled) return "cliff protection disabled";
            if (Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) return "robot off treads";
            if (Robot.Sensors.OnChargerPlatform || Robot.Sensors.OnChargerContacts) return "robot on charger";
            return token.IsCancellationRequested ? "caller cancelled" : null;
        }

        CommandResult? turn = null, drive = null;
        Robot.Sensors.CliffDetectedInternal += Cliff;
        Robot.Sensors.RobotStoppedInternal += Stopped;
        Robot.Sensors.UnexpectedMovementDetectedInternal += Unexpected;
        Robot.Sensors.OffTreadsStateChangedInternal += Treads;
        try
        {
            string? blocked;
            Task<CommandResult>? turning;
            using (engine.EnterSynchronousOwner())
            {
                blocked = Block();
                if(blocked is null && ground is not null && distance==0 && (!facePointWithinMargin||ground.DistanceMm<=1))
                {
                    withinMargin=true;return CommandResult.Confirmed(Report(null,null));
                }
                // In stop-short mode the point is in the stamped world origin;
                // the robot may have moved since exposure. Aim the body at
                // its actual world bearing, not the old image's optical angle.
                turning = blocked is not null ? null : ground is null ? TurnToPixel(id,x,y,stop.Token) :
                    FromAction(Robot.Motion.QueueAiTurnInPlaceAsync((float)ground.WorldHeadingRad,
                        TurnInPlaceAction.DefaultMaxSpeed,TurnInPlaceAction.DefaultAccel,absolute:true,cancellationToken:stop.Token));
            }
            if (turning is null) return Refused(blocked!) with { Report = Report(blocked, null) };
            turn = await turning.ConfigureAwait(false);
            Task<CommandResult>? driving;
            using (engine.EnterSynchronousOwner())
            {
                blocked = Block(); // observes the complete native D4 dispatch before admitting the next action
                if(blocked is null && turn.EngineResult==0 && ground is not null)
                {
                    // A turn can shift MAIN or relocalize. Re-read the current
                    // distance and bearing before the native straight action;
                    // never drive if the ground target is outside the native
                    // two-degree turn tolerance (0x00545D50) or range policy.
                    var (range,bearing,_)=GroundFromCurrent(owner,ground.Projection.Point);
                    if(!double.IsFinite(range)||range>GroundDistanceMaximumMm)blocked="floor target outside range after turn";
                    else
                    {
                        distance=StopDistance(range);
                        if(distance==0){withinMargin=true;return CommandResult.Confirmed(Report(null,null));}
                        if(Math.Abs(bearing)>TurnInPlaceAction.MinToleranceRad)blocked="floor target bearing changed during turn";
                    }
                }
                if(turn.EngineResult==0 && blocked is null)
                {
                    // the thing he is driving to (a cube, the light) is itself an obstacle on the map: leave out the target spot
                    var guard=MapGuard(distance,target:ground is not null?(ground.Projection.Point.X,ground.Projection.Point.Y):null);
                    distance=guard.Distance;blocked=guard.Blocked;
                }
                driving = turn.EngineResult == 0 && blocked is null
                    ? FromAction(Robot.Motion.QueueAiDriveStraightAsync(distance, ApproachSpeedMmps, false, stop.Token))
                    : null;
            }
            if (driving is null)
            {
                string reason = blocked ?? turn.Detail ?? "turn failed";
                return (blocked is null ? turn : turn with { Detail = reason, Status = "interrupted" })
                    with { Report = Report(reason, null) };
            }
            drive = await driving.ConfigureAwait(false);
            uint? completedStamp;
            CameraFrame? frameAtCompletion;
            using (engine.EnterSynchronousOwner())
            {
                blocked = Block();
                completedStamp = ReferenceEquals(owner, engine.Robot) && owner.CurrentOriginId == origin
                    ? owner.StoredState?.Timestamp : null;
                lock (cameraGate) frameAtCompletion = receivedCamera?.Frame;
            }
            uint? fresh = null;
            if (completedStamp is { } timestamp)
            {
                try
                {
                    if (waitForStill)
                    {
                        var selected = await WaitSettledCamera(owner, origin, timestamp, frameAtCompletion, token).ConfigureAwait(false);
                        freshImage = GetCameraImageCore(false, true, out _, selected,markLooked:false).Metadata;
                        fresh = freshImage.Value.GetProperty("imageId").GetUInt32();
                    }
                    else
                    {
                        fresh = await WaitForFreshImageId(owner, origin, id, timestamp, frameAtCompletion, token).ConfigureAwait(false);
                        if (fresh.HasValue)
                        {
                            var image = GetCameraImageCore(false,true,out _,markLooked:false);
                            if (image.Metadata.GetProperty("imageId").GetUInt32()==fresh.Value) freshImage=image.Metadata;
                        }
                    }
                }
                catch (InvalidOperationException error) { freshImageReason = error.Message; }
            }
            if (!fresh.HasValue) freshImageReason ??= "No fresh camera image after motion.";
            if (freshImage is null && fresh.HasValue) { fresh = null; freshImageReason = "Fresh frame was replaced before its capture metadata could be returned."; }
            string? endReason = blocked ?? (drive.EngineResult == 0 ? null : drive.Detail ?? "drive failed");
            // Never turn a native interruption into a success report.
            return (endReason is not null && drive.EngineResult == 0
                ? drive with { Status = "interrupted", Detail = endReason }
                : drive with { Detail = endReason ?? drive.Detail })
                with { Report = Report(endReason, fresh) };
        }
        finally
        {
            Robot.Sensors.CliffDetectedInternal -= Cliff;
            Robot.Sensors.RobotStoppedInternal -= Stopped;
            Robot.Sensors.UnexpectedMovementDetectedInternal -= Unexpected;
            Robot.Sensors.OffTreadsStateChangedInternal -= Treads;
        }

        object Report(string? reason, uint? freshImageId) => new
        {
            imageId = id, requestedDistanceMm = requestedDistance, commandedDistanceMm = distance,
            stopShortMm, withinStopShortMargin=withinMargin, groundEstimate=ground is null?null:GroundReport(ground),
            distanceCapMm = ApproachMaximumDistanceMm, speedMmps = ApproachSpeedMmps,
            turn = turn?.Report, turnEngineResult = turn?.EngineResult, driveEngineResult = drive?.EngineResult,
            stopReason = reason, freshImageId, freshImageAvailable = freshImageId.HasValue, freshImage, freshImageReason
        };
    }

    private static CommandResult Refused(string reason) => new("not-admitted", false, null, null, reason);

    private object FailureHelp(string command, BridgeArguments args)
    {
        using var read = Robot.Engine.EnterSynchronousOwner();
        using var poses = Robot.Vision.World.EnterPoseMutation();
        var owner = Robot.Engine.Robot;
        RelativePose? relative = null;
        uint? observed = null;
        bool? anchored = null;
        bool charger = command is "go-home" or "mount-charger";
        bool face = command is "come-here" or "search-for-face";
        if (owner is not null && !owner.Lifetime.Destroying && Robot.Engine.ConnectionState == 2)
        {
            if (charger)
            {
                uint? id = command == "mount-charger" ? args.UInt("chargerId") : null;
                var target = Robot.Vision.World.LocatedObjects.Where(o => o.Type == ObjectType.Charger_Basic &&
                    (id == null || o.ObjectId == id)).OrderByDescending(o => o.LastObservedTimestamp).FirstOrDefault();
                if (target is not null)
                {
                    relative = Relative(target.NativePose);
                    observed = target.LastObservedTimestamp;
                    anchored = relative is not null;
                }
                if (owner.Engine.C2ChargerMemory.Get(owner) is { } memory && (id == null || id == memory.WorldObjectId)
                    && (observed == null || memory.LastObservedTimestamp >= observed))
                {
                    using var pose = owner.Engine.C2ChargerMemory.CopyAnchoredPose(owner);
                    relative = pose is null ? null : Relative(pose);
                    observed = memory.LastObservedTimestamp;
                    anchored = memory.Anchored;
                }
            }
            else if (face && Robot.Vision.Faces.Faces.OrderByDescending(f => f.LastObservedTimestamp).FirstOrDefault() is { } seen)
            {
                relative = Relative(seen.HeadPose);
                observed = seen.LastObservedTimestamp;
                anchored = relative is not null;
            }
        }
        uint? now = Robot.State.Latest?.Timestamp;
        uint? ageMs = now >= observed ? now - observed : null;
        string next = relative is { } located
            ? FormattableString.Invariant($"Look with get_camera_image toward bearing {located.BearingDeg:F0} degrees and take a short clear step if you see the target.")
            : charger ? "Look for the charger with get_camera_image and centre it before driving closer."
            : face ? "Look for a person with get_camera_image and centre them before asking Cozmo to find their face."
            : "Look with get_camera_image and get_map before choosing a short clear drive.";
        return new { anchored, distanceMm = relative?.DistanceMm, bearingDeg = relative?.BearingDeg, ageMs, next };
    }
}
