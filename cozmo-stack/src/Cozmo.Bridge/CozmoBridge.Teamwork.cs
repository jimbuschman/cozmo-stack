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
        float body;
        float? head;
        CameraCalibration scaled;
        Task<CommandResult> turn;
        using (engine.EnterSynchronousOwner())
        {
            (EngineRobot Owner, CameraFrame Frame, uint Origin)? snapshot;
            lock (cameraGate) snapshot = returnedImage;
            if (snapshot is not { } image || image.Frame.ImageId != id ||
                !ReferenceEquals(image.Owner, engine.Robot) || image.Owner.Lifetime.Destroying ||
                image.Owner.CurrentOriginId != image.Origin)
                return Refused("Unknown or stale imageId. Read get_camera_image again.");
            owner = image.Owner;
            origin = image.Origin;
            uint timestamp = image.Frame.Timestamp;
            if (timestamp < owner.PoseHistory.OldestTimeStamp || timestamp > owner.PoseHistory.NewestTimeStamp ||
                timeProvider.GetUtcNow() - image.Frame.ReceivedUtc > TimeSpan.FromMilliseconds(owner.PoseHistory.WindowMs))
                return Refused("Image is outside the pose history window. Read get_camera_image again.");
            // Calibration from the robot NV callback 0x0065AB68, installed at 0x0065ADE0.
            var cal = Robot.Vision.NativeOuterCalibrationFor(owner);
            if (cal is null || cal.Columns == 0 || cal.Rows == 0 || !(cal.FocalLengthX > 0 && cal.FocalLengthY > 0))
                return Refused("Camera calibration unavailable.");
            using var history = new HistRobotState();
            uint resolved = 0;
            if (owner.PoseHistory.ComputeStateAt(timestamp, ref resolved, history, false) != 0 ||
                history.State.PoseOriginId != origin)
                return Refused("No exposure pose in the current origin. Read get_camera_image again.");
            scaled = cal.Scaled(EncodedImageDecoder.Columns, EncodedImageDecoder.Rows);
            // ComputeTurnTowardsImagePointAngles 0x0051879C uses the exposure pose.
            var angles = TurnTowardsImagePoint.Angles(scaled, x, y ?? scaled.CenterY, history.Pose.AngleAroundZ, history.State.HeadAngle);
            body = (float)angles.BodyRad;
            head = y is null ? null : (float)angles.HeadRad;
            turn = FromAction(Robot.Motion.QueueAiTurnInPlaceAsync(body, TurnInPlaceAction.DefaultMaxSpeed,
                TurnInPlaceAction.DefaultAccel, absolute: true, cancellationToken: token));
        }
        var result = await turn.ConfigureAwait(false);
        if (result.EngineResult == 0 && head is { } tilt)
        {
            Task<CommandResult> move;
            using (engine.EnterSynchronousOwner())
            {
                if (Volatile.Read(ref disposed) || !ReferenceEquals(owner, engine.Robot) || owner.Lifetime.Destroying || owner.CurrentOriginId != origin)
                    return Refused("Bridge, owner or origin changed during turn.") with { Report = new { imageId = id, bodyRadians = body } };
                move = FromAction(Robot.Motion.QueueAiHeadAngleAsync(tilt, token));
            }
            result = await move.ConfigureAwait(false);
        }
        PixelPrediction? expectedPixel = null;
        using (engine.EnterSynchronousOwner())
        {
            if (result.EngineResult == 0 && ReferenceEquals(owner, engine.Robot) &&
                !owner.Lifetime.Destroying && owner.CurrentOriginId == origin && owner.StoredState is { } state)
            {
                // Host diagnostic only: invert the native angular aim model at
                // 0x0051879C using the measured final heading and head angle.
                // Without a depth observation, translation/parallax is not known.
                expectedPixel = ExpectedPixel(scaled, body, head, owner.GetCheckedMainPose().AngleAroundZ, state.HeadAngle);
            }
        }
        return result with { Report = new { imageId = id, bodyRadians = body, headRadians = head, expectedPixel } };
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

    private async Task<CommandResult> ApproachPixel(uint id, int x, int? y, float requestedDistance, CancellationToken token)
    {
        var engine = Robot.Engine;
        EngineRobot? owner;
        uint origin;
        float distance = Math.Min(requestedDistance, ApproachMaximumDistanceMm);
        using (engine.EnterSynchronousOwner())
        {
            owner = engine.Robot;
            if (owner is null || owner.Lifetime.Destroying || !engine.IsReadyDelivered || engine.ConnectionState != 2)
                return CommandResult.NotReady();
            origin = owner.CurrentOriginId;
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
            if (!ReferenceEquals(owner, engine.Robot) || owner.Lifetime.Destroying || owner.CurrentOriginId != origin)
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
                turning = blocked is null ? TurnToPixel(id, x, y, stop.Token) : null;
            }
            if (turning is null) return Refused(blocked!) with { Report = Report(blocked, null) };
            turn = await turning.ConfigureAwait(false);
            Task<CommandResult>? driving;
            using (engine.EnterSynchronousOwner())
            {
                blocked = Block(); // observes the complete native D4 dispatch before admitting the next action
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
            uint? fresh = completedStamp is { } timestamp
                ? await WaitForFreshImageId(owner, origin, id, timestamp, frameAtCompletion, token).ConfigureAwait(false) : null;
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
            distanceCapMm = ApproachMaximumDistanceMm, speedMmps = ApproachSpeedMmps,
            turn = turn?.Report, turnEngineResult = turn?.EngineResult, driveEngineResult = drive?.EngineResult,
            stopReason = reason, freshImageId, freshImageAvailable = freshImageId.HasValue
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
