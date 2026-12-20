using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;
using StbImageWriteSharp;

namespace Cozmo.Bridge;

public sealed record BridgeCameraImage(byte[] Png, JsonElement Metadata);

public sealed partial class CozmoBridge
{
    private readonly object cameraGate = new();
    private TaskCompletionSource cameraChanged = NewEventSignal();
    private sealed record ReceivedCameraFrame(EngineRobot? Owner, CameraFrame Frame, double? Head,
        ProcessedCameraCapture? MatchingReports = null);
    private ReceivedCameraFrame? receivedCamera;
    private readonly Queue<ReceivedCameraFrame> recentCameraFrames = new();
    private EngineRobot? motionOwner;
    private uint? motionEndStamp;
    private uint motionStateStamp;
    private bool? motionMoving;
    private DateTimeOffset motionStateReceived;
    private const int SettledCameraTimeoutMs = 2000;
    // Host presentation only: a processed still exposure may lag the newest
    // received exposure by up to 500 ms. Never pair observations from one
    // frame with pixels from another or use an older/moving exposure.
    private const int ProcessedStillLagMs=500;
    private readonly Dictionary<CameraFrame,ProcessedCameraCapture> cameraCommits = new();

    // M11-004 WasCameraMoving (0x00642802) uses HeadInPos and AreWheelsMoving.
    // MovementComponent::Update 0x0063E30A..31A stores IsMoving; add LiftInPos
    // for the host's all-three-track still-image policy (RobotState CLAD flags).
    private static bool CaptureMoving(RobotState state) =>
        state.Has(RobotStatusFlag.IsMoving) || state.Has(RobotStatusFlag.AreWheelsMoving) ||
        !state.Has(RobotStatusFlag.HeadInPos) || !state.Has(RobotStatusFlag.LiftInPos);

    private void CaptureMotionState(RobotState state)
    {
        var owner = Robot.Engine.Robot;
        lock (cameraGate)
        {
            if (!ReferenceEquals(motionOwner, owner))
            {
                motionOwner = owner;
                motionEndStamp = null;
                motionMoving = null;
                recentCameraFrames.Clear();
                cameraCommits.Clear();
            }
            bool moving = CaptureMoving(state);
            if (!moving && motionMoving != false) motionEndStamp = state.Timestamp;
            motionMoving = moving;
            motionStateStamp = state.Timestamp;
            motionStateReceived = timeProvider.GetUtcNow();
            SignalCameraChange();
        }
    }

    // Caller holds cameraGate, signal state changes as well as frame arrivals.
    private void SignalCameraChange()
    {
        var changed = cameraChanged;
        cameraChanged = NewEventSignal();
        changed.TrySetResult();
    }

    private bool? MovingAtCapture(EngineRobot? owner, uint timestamp)
    {
        if (owner is null || timestamp < owner.PoseHistory.OldestTimeStamp ||
            timestamp > owner.PoseHistory.NewestTimeStamp) return null;
        uint resolved = 0;
        using var history = new HistRobotState();
        return owner.PoseHistory.ComputeStateAt(timestamp, ref resolved, history, false) == 0
            ? CaptureMoving(history.State) : null;
    }

    // Wait on actual delivered camera and state observations, never a synthetic sleep.
    private async Task<ReceivedCameraFrame> WaitSettledCamera(EngineRobot owner, uint origin, uint? after,
        CameraFrame? previous, CancellationToken token, bool preferReports = false, bool requireColor = false, bool firstFresh = false, uint? requiredMode = null)
    {
        using var deadline = new CancellationTokenSource(SettledCameraTimeoutMs);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        while (true)
        {
            Task changed;
            using (Robot.Engine.EnterSynchronousOwner())
            lock (cameraGate)
            {
                if (disposed || !ReferenceEquals(owner, Robot.Engine.Robot) || owner.Lifetime.Destroying ||
                    owner.CurrentOriginId != origin) throw new InvalidOperationException("Robot or origin changed while waiting for a still image.");
                changed = cameraChanged.Task;
                if (ReferenceEquals(motionOwner, owner) && motionMoving == false && motionEndStamp is { } end)
                {
                    // Host still-image selection: prefer the newest verifiably still exposure,
                    // not the oldest entry of the 24-frame retention queue. Keep the native
                    // exposure-state query (WasCameraMoving 0x00642802).
                    ReceivedCameraFrame? newest = null;
                    foreach (var frame in firstFresh ? recentCameraFrames : recentCameraFrames.Reverse())
                    {
                        uint stamp = frame.Frame.Timestamp;
                        if (!ReferenceEquals(frame.Owner, owner) || ReferenceEquals(frame.Frame, previous) ||
                            (requireColor && !frame.Frame.IsColor) ||
                            unchecked((int)(stamp-end)) <= 0 || after is { } floor && unchecked((int)(stamp-floor)) <= 0 ||
                            unchecked((int)(motionStateStamp-stamp)) < 0) continue;
                        if (MovingAtCapture(owner, stamp) != false) continue;
                        // The engine emits the real per-frame commit at 0x006549A2..0x00654A1C.
                        // MCP's newest received frame is often one or several exposures
                        // ahead of that commit. Prefer the newest matching processed
                        // still frame within the bounded lag; never relabel raw pixels.
                        // A required mode proves this stop, not general image
                        // freshness: any retained verified still exposure
                        // AFTER the turn is valid, even if vision lags raw frames.
                        if(requiredMode is null && newest is not null && unchecked((int)(newest.Frame.Timestamp-stamp))>ProcessedStillLagMs)break;
                        if(cameraCommits.TryGetValue(frame.Frame,out var reports) && (requiredMode is null || reports.Modes?.Contains(requiredMode.Value)==true))
                            return frame with { MatchingReports=reports };
                        if (requiredMode is null && (!preferReports || firstFresh)) return frame;
                        newest ??= frame;
                    }
                    if (newest is not null && requiredMode is null) return newest;
                }
            }
            try { await changed.WaitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new InvalidOperationException(requiredMode is uint mode?$"No verified still camera image with processed vision mode {mode} within {SettledCameraTimeoutMs} ms.":$"No verified still camera image within {SettledCameraTimeoutMs} ms (wheel/head/lift motion or capture-time state unavailable).");
            }
        }
    }

    internal async Task<BridgeCameraImage> GetCameraImageAsync(bool annotate, bool waitForStill, CancellationToken token, bool color = false)
    {
        if(color) return await GetOneShotColorImage(annotate,token).ConfigureAwait(false);
        if (!waitForStill) return GetCameraImage(annotate);
        EngineRobot owner;
        uint origin;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            owner = Robot.Engine.Robot ?? throw new InvalidOperationException("Robot is not connected.");
            origin = owner.CurrentOriginId;
        }
        var frame = await WaitSettledCamera(owner, origin, null, null, token, preferReports: true).ConfigureAwait(false);
        return GetCameraImageCore(annotate, true, out _, frame);
    }
    // One-shot color requests are MCP-session host policy. We don't use
    // the last received frame or merely the last sent mode as a color ACK.
    // 0x006582CC sends the mode byte; decoding determines color per frame
    // (0x004F2184, 0x00870486). Wait for a newer exposure, same owner/origin,
    // and the native capture-motion check plus the host lift-still check.
    private async Task<BridgeCameraImage> GetOneShotColorImage(bool annotate,CancellationToken token)
    {
        var engine=Robot.Engine;
        EngineRobot owner;uint origin,stamp;CameraFrame? previous;
        CameraSettings.OneShotColorLease lease;
        token.ThrowIfCancellationRequested();
        using(engine.EnterSynchronousOwner())
        {
            if(!cameraSessionEnabled)throw new InvalidOperationException("One-shot color is disabled in baseline; use set_camera_color to choose the stream mode.");
            owner=engine.Robot??throw new InvalidOperationException("Robot is not connected.");
            if(owner.StoredState is not {} state)throw new InvalidOperationException("No robot state for a fresh color exposure.");
            origin=owner.CurrentOriginId;stamp=state.Timestamp;
            lock(cameraGate)previous=receivedCamera?.Frame;
            lease=Robot.CameraSettings.BeginOneShotColor(owner,out var reason)??
                throw new InvalidOperationException(reason??"Color capture refused.");
        }
        BridgeCameraImage image;ReturnedImagePose? aim;
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lease.Token);
            var selected=await WaitSettledCamera(owner,origin,stamp,previous,linked.Token,
                preferReports:annotate,requireColor:true,firstFresh:true).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            image=GetCameraImageCore(annotate,false,out aim,selected);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested && lease.Reason is {} reason)
        {
            throw new InvalidOperationException(reason);
        }
        catch(InvalidOperationException error) when(lease.Reason is null && error.Message.StartsWith("No verified still camera image",StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"No fresh verified color frame within {SettledCameraTimeoutMs} ms; restoring prior camera mode.",error);
        }
        finally{lease.Dispose();}
        if(!lease.Restored)throw new InvalidOperationException(lease.Reason??"Color frame captured but prior camera mode could not be restored.");
        using(engine.EnterSynchronousOwner())
        {
            if(disposed||owner.Lifetime.Destroying||!ReferenceEquals(engine.Robot,owner)||owner.CurrentOriginId!=origin)
                throw new InvalidOperationException("Robot or origin changed during color capture.");
            lock(cameraGate)
            {
                var now=timeProvider.GetUtcNow();CullReturnedImages(now);
                if(aim is not null)returnedImages[image.Metadata.GetProperty("imageId").GetUInt32()]=aim with {DeliveredAt=now};
            }
        }
        if(aim is not null)RecordLookedImage(aim);
        var metadata=System.Text.Json.Nodes.JsonNode.Parse(image.Metadata.GetRawText())!.AsObject();
        metadata["colorRequested"]=true;metadata["oneShotColorCapture"]=lease.Temporary;
        metadata["restoredGrayscale"]=lease.Temporary;metadata["colorTimeoutMs"]=SettledCameraTimeoutMs;
        return image with {Metadata=JsonSerializer.SerializeToElement(metadata,Json)};
    }
    // Host-side delivery cache, not an extension to RobotStateHistory (native
    // 3000 ms: ctor 0x005308BE, cull 0x00530A02..0x00530A0E). Only retain
    // immutable angular aim data, never the decoded images or pose-tree nodes.
    internal static readonly TimeSpan ReturnedImagePoseLifetime = TimeSpan.FromSeconds(60);
    private sealed record ImageCameraPose(Vec3 Position,Rotation3d Rotation);
    private sealed record ReturnedImagePose(EngineRobot Owner, uint Timestamp, uint Origin,
        DateTimeOffset DeliveredAt, double Body, double Head, Vec3? Position, ImageCameraPose? CameraPose,
        CameraCalibration? Calibration, string? Failure, double? DriftEstimateMm=null);
    private readonly Dictionary<uint, ReturnedImagePose> returnedImages = new();

    // Caller owns cameraGate. Retain each delivered ID for the full host interval.
    private void CullReturnedImages(DateTimeOffset now)
    {
        foreach (uint id in returnedImages.Where(pair => now - pair.Value.DeliveredAt > ReturnedImagePoseLifetime)
            .Select(pair => pair.Key).ToArray()) returnedImages.Remove(id);
    }

    // Caller owns the engine; stamp from the same native exposure pose used by
    // ComputeTurnTowardsImagePointAngles (0x0051879C). Capture before decoding/return.
    private ReturnedImagePose CaptureReturnedImagePose(EngineRobot owner, CameraFrame frame)
    {
        var now=timeProvider.GetUtcNow();
        uint origin=owner.CurrentOriginId;
        lock(cameraGate)
        {
            CullReturnedImages(now);
            if(owner.C2HintTimestamp is uint hint && unchecked((int)(frame.Timestamp-hint))<=0)
                return new(owner,frame.Timestamp,origin,now,0,0,null,null,null,"Exposure predates the explicit map hint. Read a fresh camera image.");
            if(returnedImages.TryGetValue(frame.ImageId,out var prior) && ReferenceEquals(prior.Owner,owner) &&
                prior.Timestamp==frame.Timestamp && prior.Failure is null)
                return prior with { DeliveredAt=now };
        }
        ReturnedImagePose RefusedPose(string detail) => new(owner,frame.Timestamp,origin,now,0,0,null,null,null,detail);
        if(frame.Timestamp<owner.PoseHistory.OldestTimeStamp || frame.Timestamp>owner.PoseHistory.NewestTimeStamp)
            return RefusedPose("No exposure pose in the native history window when image was returned. Read get_camera_image again.");
        var cal=Robot.Vision.NativeOuterCalibrationFor(owner); // NV callback 0x0065AB68, installed 0x0065ADE0.
        if(cal is null || cal.Columns==0 || cal.Rows==0 || !(cal.FocalLengthX>0 && cal.FocalLengthY>0))
            return RefusedPose("Camera calibration unavailable.");
        using var history=new HistRobotState();
        uint resolved=0;
        if(owner.PoseHistory.ComputeStateAt(frame.Timestamp,ref resolved,history,false)!=0 || history.State.PoseOriginId!=origin)
            return RefusedPose("No exposure pose in the current origin. Read get_camera_image again.");
        // Robot::GetCameraPose 0x00510FFC..0x00511050 and the historical
        // head/neck join 0x00513AB8..0x00513B16. Copy values, not parent
        // nodes; the host's 60s image window must not retain native history.
        using var camera=owner.CopyHistoricalCameraPose(history);
        using var inOrigin=new Pose3d();
        var cameraPose=Pose3d.GetWithRespectTo(camera,owner.GetNativeOrigin(origin),inOrigin)
            ? new ImageCameraPose(inOrigin.Translation,inOrigin.Quaternion) : null;
        var scaled=cal.Scaled(EncodedImageDecoder.Columns,EncodedImageDecoder.Rows) with
            { DistortionCoefficients=cal.DistortionCoefficients.ToArray() };
        return new(owner,frame.Timestamp,origin,now,history.Pose.AngleAroundZ,history.State.HeadAngle,history.Pose.Translation,
            cameraPose,scaled,null,owner.Engine.Options.C2.MapReanchor?owner.C2Drift.EstimateAt(origin,frame.Timestamp):null);
    }
    private ProcessedCameraCapture? processedCamera;
    private double? processedCameraHead;
    private readonly Dictionary<byte, string> clipNames = new();
    private readonly Dictionary<byte, string?> sentClipNames = new();
    private readonly Dictionary<byte, string?> playingNames = new();
    private readonly Dictionary<byte, string?> lastPlayingNames = new();
    private AnimationPlaybackMonitor? playbackMonitor;
    private sealed record RelativePose(double XMm, double YMm, double ZMm, double DistanceMm, double BearingDeg);

    // Caller holds World's pose gate, shared with MAIN/world writers.
    private RelativePose? Relative(Pose3d pose)
    {
        var owner = Robot.Engine.Robot;
        if (owner is null) return null;
        using var relative = new Pose3d();
        if (!Pose3d.GetWithRespectTo(pose, owner.GetCheckedMainPose(), relative)) return null;
        var t = relative.Translation;
        return new(t.X, t.Y, t.Z, Math.Sqrt(t.X*t.X+t.Y*t.Y), Math.Atan2(t.Y,t.X)*180/Math.PI);
    }

    /// <summary>Where he stands in this charger's own frame (the room frame's axes): docked is x=30 y=0 heading 180;
    /// square in front of the ramp is y=0 heading 0 with x negative. Lets the mind line him up itself (2026-12-14).</summary>
    // Robot session 2026-12-14 night: in a dark room (frames averaging 18-19 of 255) he could not register his charger's
    // marker and the rest goal only said "lost sight"; with a room light on he saw it at once.
    internal const int DarkBrightness = 35;
    internal static int MeanBrightness(byte[] rgb)
    {
        long sum = 0; int n = rgb.Length / 3;
        for (int i = 0; i + 2 < rgb.Length; i += 3) sum += (299 * rgb[i] + 587 * rgb[i + 1] + 114 * rgb[i + 2]) / 1000;
        return n == 0 ? 0 : (int)(sum / n);
    }
    // Robot session 2026-12-15 (living-room floor): the light box at ~10 cm was detected with the headlight off (mean 94)
    // and not with it on (mean 127): its white card bloomed and the symbol washed out. Same on the table 2026-12-14
    // (charger 3/3 off, 0/3 on). The headlight shows shapes in the dark, never markers up close.
    internal static string? LightNote(int brightness, bool headlightOn = false, CurrentCameraParams? manual = null) => headlightOn
        ? "headlight on: white surfaces bloom and printed symbols (charger, cubes, light box) usually can't be read up close; turn it off to find or check markers" +
          (brightness < DarkBrightness ? "; still very dark even with it" : "")
        : brightness < DarkBrightness && manual is { } m
        // Robot sessions 2026-12-19: camera-settings 20 ms / gain 2 was left on for whole sessions; the charger view
        // read 30-55 there and about 120 under auto-exposure (48-67 ms). A dark frame at a hand-set exposure is not a dark room.
        ? FormattableString.Invariant($"very dark at a hand-set exposure ({m.ExposureMs} ms, gain {m.Gain:0.##}); auto-exposure is off. camera-settings auto=true (or a longer exposure, up to about 67 ms) brightens it before deciding the room needs a light")
        : brightness < DarkBrightness
        ? "very dark: he cannot make out markers (charger, cubes) or much else; a room light is needed (his infrared headlight shows nearby shapes but washes out printed symbols)"
        : null;

    // True while a camera-settings call's hand-set exposure is in force (go-home leaves those as set and says so).
    private bool exposureSetByCaller;

    /// <summary>
    /// go-home's camera: auto-exposure on for the looks unless a caller hand-set the exposure (then it is left as set),
    /// and the stage says which (operator 2026-12-19). Robot sessions that day ran whole trips at a hand-set 20 ms where
    /// auto-exposure would have reached 48-67 ms: frames 30-55 against about 120.
    /// </summary>
    internal string GoHomeCameraSetup()
    {
        var cs = Robot.CameraSettings;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            if (cs.AutoExposureEnabled)
                return FormattableString.Invariant($"camera: auto-exposure on (now {cs.CurrentExposureMs} ms, gain {cs.CurrentGain:0.##})");
            if (Volatile.Read(ref exposureSetByCaller))
                return FormattableString.Invariant($"camera: exposure hand-set by camera-settings ({cs.CurrentExposureMs} ms, gain {cs.CurrentGain:0.##}); left as set (camera-settings auto=true hands it back)");
            cs.EnableAutoExposure(true);
            return FormattableString.Invariant($"camera: auto-exposure was off ({cs.CurrentExposureMs} ms, gain {cs.CurrentGain:0.##}) without a camera-settings call; turned it on for the looks");
        }
    }

    /// <summary>
    /// Mood reactions held off for the trip home (docking already holds them, robot trial 2026-12-19 (4)): a hiccup or
    /// frustration animation takes his actions and moves his lift and head mid-look. Safety reactions (cliff, pickup,
    /// bumps) stay on; whatever a bump's animation moves is put back before each look.
    /// </summary>
    internal IDisposable? GoHomeReactionLock(EngineRobot owner)
    {
        var engine = Robot.Engine;
        using (engine.EnterSynchronousOwner())
        {
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying || owner.BehaviorManagerOwner is not { } manager) return null;
            string id = CozmoC2Settings.GoHomeName + ":" + Guid.NewGuid().ToString("N");
            var mask = new bool[BehaviorManager.TriggerCount];
            mask[(int)ReactionTrigger.Hiccup] = true; mask[(int)ReactionTrigger.Frustration] = true;
            manager.DisableReactionsWithLock(id, mask, stopCurrent: false);
            return new ReactionLease(() =>
            {
                using (engine.EnterSynchronousOwner())
                    if (ReferenceEquals(engine.Robot, owner) && !owner.Lifetime.Destroying && ReferenceEquals(owner.BehaviorManagerOwner, manager))
                        manager.RemoveDisableReactionsLock(id);
            });
        }
    }

    private sealed class ReactionLease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>Whether the lift is in the camera's view now: the same projection get_camera_image reports as liftInView,
    /// at his latest state. Null when it cannot be worked out (no calibration yet, no pose history).</summary>
    internal bool? LiftInViewNow()
    {
        var owner = Robot.Engine.Robot;
        if (owner?.StoredState?.Timestamp is not { } stamp) return null;
        return Robot.Vision.GetLiftImageCoverage(owner, stamp).InView;
    }

    // The exposure and gain the camera was last told, and whether auto-exposure is choosing them.
    private (bool Auto, int ExposureMs, double Gain, int MaxExposureMs, double MaxGain) CameraState()
    {
        var cs = Robot.CameraSettings;
        return (cs.AutoExposureEnabled, cs.CurrentExposureMs, Math.Round(cs.CurrentGain, 3), cs.MaxExposureMs, Math.Round(cs.MaxGain, 3));
    }

    private object? DockFrame(Pose3d charger)
    {
        var owner = Robot.Engine.Robot;
        if (owner is null) return null;
        using var rel = new Pose3d();
        if (!Pose3d.GetWithRespectTo(owner.GetCheckedMainPose(), charger, rel)) return null;
        var t = rel.Translation;
        return new { xMm = Math.Round(t.X, 1), yMm = Math.Round(t.Y, 1), headingDeg = Math.Round(rel.AngleAroundZ * 180 / Math.PI, 1) };
    }

    private void AttachSenses()
    {
        playbackMonitor = new AnimationPlaybackMonitor(Robot);
        playbackMonitor.Issue += PlaybackIssue;
        Robot.Camera.FrameReceived += CameraReceived;
        Robot.Vision.FrameProcessed += VisionProcessed;
        Robot.Animations.Scheduler.Diagnostic += AnimationDiagnostic;
        Robot.Message += RobotMessage;
        Robot.Engine.AnimationAbortObserved += AnimationAbort;
        Robot.Sensors.OffTreadsStateChanged += OffTreads;
        Robot.Sensors.CliffDetected += CliffDetected;
        Robot.Sensors.UnexpectedMovementDetected += UnexpectedMovement;
        Robot.Sensors.RobotHiccupsStarted += OnHiccupsStarted;
        Robot.State.StateUpdated += PowerState;
        Robot.State.StateUpdated += CaptureMotionState;
        if (Robot.State.Latest is { } initial) CaptureMotionState(initial);
    }
    private void DetachSenses()
    {
        if (playbackMonitor is {} monitor) { monitor.Issue -= PlaybackIssue; monitor.Dispose(); }
        Robot.Camera.FrameReceived -= CameraReceived;
        Robot.Vision.FrameProcessed -= VisionProcessed;
        Robot.Animations.Scheduler.Diagnostic -= AnimationDiagnostic;
        Robot.Message -= RobotMessage;
        Robot.Engine.AnimationAbortObserved -= AnimationAbort;
        Robot.Sensors.OffTreadsStateChanged -= OffTreads;
        Robot.Sensors.CliffDetected -= CliffDetected;
        Robot.Sensors.UnexpectedMovementDetected -= UnexpectedMovement;
        Robot.Sensors.RobotHiccupsStarted -= OnHiccupsStarted;
        Robot.State.StateUpdated -= PowerState;
        Robot.State.StateUpdated -= CaptureMotionState;
        lock (cameraGate) { receivedCamera = null; processedCamera = null; returnedImages.Clear(); recentCameraFrames.Clear(); cameraCommits.Clear(); cameraChanged.TrySetResult(); }
    }
    private void CameraReceived(CameraFrame frame)
    {
        var owner = Robot.Engine.Robot;
        // History supplies the exposure-time head angle; current head can be newer.
        var state = Robot.Vision.History.At(frame.Timestamp);
        double? head = state?.HeadAngleRad;
        state?.RobotPose.Dispose();
        lock (cameraGate)
        {
            if (!ReferenceEquals(owner, Robot.Engine.Robot) || owner?.Lifetime.Destroying == true) return;
            if (receivedCamera is { } previous && (!ReferenceEquals(previous.Owner, owner) ||
                frame.Timestamp < previous.Frame.Timestamp))
            {
                processedCamera=null;recentCameraFrames.Clear();cameraCommits.Clear();
            }
            receivedCamera = new(owner, frame, head);
            recentCameraFrames.Enqueue(receivedCamera);
            while (recentCameraFrames.Count > 24) cameraCommits.Remove(recentCameraFrames.Dequeue().Frame);
            SignalCameraChange();
        }
    }

    internal void VisionProcessed(VisionFrameResult result)
    {
        if (result.CameraCapture is not { } capture) return;
        capture=capture with {Markers=result.Markers.ToArray()};
        lock (cameraGate)
        {
            if (receivedCamera is not { } received || capture.Owner.Lifetime.Destroying ||
                !ReferenceEquals(capture.Owner, Robot.Engine.Robot) || !ReferenceEquals(capture.Owner, received.Owner) ||
                capture.Frame.Timestamp > received.Frame.Timestamp)
                return;
            if(recentCameraFrames.Any(item=>ReferenceEquals(item.Frame,capture.Frame)))
                cameraCommits[capture.Frame]=capture;
            if(processedCamera is null || capture.Frame.Timestamp>=processedCamera.Frame.Timestamp)
            {
                processedCamera=capture;processedCameraHead=result.PoseData.HeadAngleRad;
            }
            SignalCameraChange();
        }
    }

    // MCP host policy only. A native VisionComponent reset still starts in monochrome.
    private readonly bool cameraSessionEnabled;
    private bool? desiredColor, desiredHeadlight;
    private EngineRobot? restoredCameraOwner;
    private void RestoreCameraSession(RobotState? _)
    {
        using var ownerScope = Robot.Engine.EnterSynchronousOwner();
        var engine = Robot.Engine;
        if (!cameraSessionEnabled || disposed || engine.ConnectionState != 2 || !engine.IsReadyDelivered ||
            engine.RobotValidated != true || engine.Robot is not { } owner || owner.Lifetime.Destroying || !owner.FirstFullStateHandled ||
            ReferenceEquals(restoredCameraOwner, owner)) return;
        restoredCameraOwner = owner;
        // EnableColorImages 0x006582CC..0x00658314 and SetHeadlight 0x00632344..0x00632380.
        // Restore only session choices once per newly admitted owner; no image-request/vision stream change.
        if (desiredColor is { } color) Robot.CameraSettings.EnableColorImages(color);
        if (desiredHeadlight is { } headlight) Robot.Lights.SetHeadlight(headlight);
    }

    private Task<CommandResult> SetCameraColor(bool enabled, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var ownerScope = Robot.Engine.EnterSynchronousOwner();
        // G2E handler 0x0065835C..0x00658378 uses the same byte store and reliable
        // EnableColorImages robot message as 0x006582CC..0x00658314.
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (engine.ConnectionState != 2 || !engine.IsReadyDelivered || engine.RobotValidated != true ||
            owner is null || owner.Lifetime.Destroying || !owner.FirstFullStateHandled)
            return Task.FromResult(CommandResult.NotReady());

        if (cameraSessionEnabled) desiredColor = enabled;
        Robot.CameraSettings.EnableColorImages(enabled);
        if (owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot, owner))
            return Task.FromResult(CommandResult.Action(false, null, "Robot owner retired during the camera request", true));
        return Task.FromResult(Robot.CameraSettings.IsMarkerGrayHeld(owner)&&enabled
            ? CommandResult.Confirmed(new {enabled,deferred=true,effectiveColor=false,reason="C2:marker-gray holds grayscale until marker-critical step ends"})
            : CommandResult.Confirmed(new { enabled }));
    }

    private Task<CommandResult> SetHeadlight(bool enabled, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var ownerScope = Robot.Engine.EnterSynchronousOwner();
        // The app's G2E SetHeadlight (Unity Robot.cs:2136) is handled at 0x00632456..0x00632458, which passes the
        // bool to BodyLightComponent::SetHeadlight 0x00632344..0x00632380 (M4-017: vision mode 14, then the
        // reliable robot SetHeadlight message), the path Lights.SetHeadlight builds.
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (engine.ConnectionState != 2 || !engine.IsReadyDelivered || engine.RobotValidated != true ||
            owner is null || owner.Lifetime.Destroying || !owner.FirstFullStateHandled)
            return Task.FromResult(CommandResult.NotReady());

        if (cameraSessionEnabled) desiredHeadlight = enabled;
        Robot.Lights.SetHeadlight(enabled);
        if (owner.Lifetime.Destroying || !ReferenceEquals(engine.Robot, owner))
            return Task.FromResult(CommandResult.Action(false, null, "Robot owner retired during the headlight request", true));
        return Task.FromResult(CommandResult.Confirmed(new { enabled }));
    }

    // Robot session 2026-12-15: at night his pictures average 10-16 of 255 with auto-exposure pinned at its limits, and
    // a gain change from 2 to 4 left the picture unchanged. This lets the gain and exposure be set by hand to check.
    internal Task<CommandResult> CameraSettingsCommand(float? exposureMs, float? gain, bool auto, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = Robot.Engine;
        var owner = engine.Robot;
        if (engine.ConnectionState != 2 || !engine.IsReadyDelivered || engine.RobotValidated != true ||
            owner is null || owner.Lifetime.Destroying || !owner.FirstFullStateHandled)
            return Task.FromResult(CommandResult.NotReady());
        var cs = Robot.CameraSettings;
        var limits = new { minExposureMs = cs.MinExposureMs, maxExposureMs = cs.MaxExposureMs, minGain = cs.MinGain, maxGain = cs.MaxGain };
        if (auto || (exposureMs is null && gain is null))
        {
            Volatile.Write(ref exposureSetByCaller, false);
            using (engine.EnterSynchronousOwner()) cs.EnableAutoExposure(true);
            return Task.FromResult(CommandResult.Confirmed(new { auto = true, limits }));
        }
        int e = (int)Math.Round(exposureMs ?? cs.CurrentExposureMs);
        float g = gain ?? cs.CurrentGain;
        if (e < cs.MinExposureMs || e > cs.MaxExposureMs || !(g >= cs.MinGain && g <= cs.MaxGain))
            return Task.FromResult(new CommandResult("not-admitted", false, null, null, $"outside the robot's limits: exposure {cs.MinExposureMs}..{cs.MaxExposureMs} ms, gain {cs.MinGain}..{cs.MaxGain}"));
        cs.SetAndDisableAutoExposure((ushort)e, g);
        Volatile.Write(ref exposureSetByCaller, true);
        return Task.FromResult(CommandResult.Confirmed(new { auto = false, exposureMs = e, gain = g, limits }));
    }

    private async Task<uint?> WaitForFreshImageId(EngineRobot owner, uint origin, uint oldId, uint completedStamp,
        CameraFrame? frameAtCompletion, CancellationToken token)
    {
        // Bridge-only bound: no camera mode changes or fabricated image ids.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        while (!wait.IsCancellationRequested)
        {
            Task signal;
            lock (cameraGate)
            {
                if (Volatile.Read(ref disposed) || !ReferenceEquals(Robot.Engine.Robot, owner) ||
                    owner.Lifetime.Destroying || owner.CurrentOriginId != origin) return null;
                if (receivedCamera is { } received && ReferenceEquals(received.Owner, owner) &&
                    !ReferenceEquals(received.Frame, frameAtCompletion) && received.Frame.ImageId != oldId && unchecked((int)(received.Frame.Timestamp - completedStamp)) > 0)
                    return received.Frame.ImageId;
                signal = cameraChanged.Task;
            }
            try { await signal.WaitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }
        }
        return null;
    }

    /// <summary>Decodes a snapshot without requesting frames or changing vision modes.</summary>
    public BridgeCameraImage GetCameraImage(bool annotate = false) => GetCameraImageCore(annotate,true,out _);

    // The scan returns its images as one response. Do not admit their IDs
    // into the returned-image cache until that response is assembled.
    private BridgeCameraImage GetCameraImageCore(bool annotate,bool register,out ReturnedImagePose? aim, ReceivedCameraFrame? selected = null, bool markLooked=true)
    {
        ThrowIfDisposed();
        CameraFrame frame;
        EngineRobot? owner;
        double? head;
        CameraFrame newest;
        ProcessedCameraCapture? reports;
        bool? movingAtCapture;
        double? captureAgeMs;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            lock (cameraGate)
            {
                owner = Robot.Engine.Robot;
                if (receivedCamera is not { } received || !ReferenceEquals(owner, received.Owner) ||
                    owner?.Lifetime.Destroying == true)
                    throw new InvalidOperationException("No camera frame has arrived.");

                newest = received.Frame;
                reports = processedCamera;
                if (selected is not null)
                {
                    if (!ReferenceEquals(selected.Owner, owner)) throw new InvalidOperationException("Camera owner changed.");
                    if (!ReferenceEquals(motionOwner,owner) || motionMoving != false || motionEndStamp is not { } end ||
                        unchecked((int)(selected.Frame.Timestamp-end)) <= 0 || MovingAtCapture(owner,selected.Frame.Timestamp) != false)
                        throw new InvalidOperationException("Motion resumed before the still frame could be returned.");
                    // Preserve the exact report that satisfied the selected
                    // settled-frame requirement, even after mailbox eviction.
                    reports = (ReferenceEquals(selected.MatchingReports?.Frame,selected.Frame)?selected.MatchingReports:null)
                        ?? cameraCommits.GetValueOrDefault(selected.Frame)
                        ?? (ReferenceEquals(reports?.Frame,selected.Frame)?reports:null);
                    frame = selected.Frame;
                    head = selected.Head;
                }
                else
                {
                    if(!annotate)reports=cameraCommits.GetValueOrDefault(newest)
                        ?? (ReferenceEquals(reports?.Frame,newest)?reports:null);
                    frame = reports?.Frame ?? newest;
                    head = reports is null ? received.Head : processedCameraHead;
                }
                movingAtCapture = MovingAtCapture(owner, frame.Timestamp);
                captureAgeMs = ReferenceEquals(motionOwner,owner) && motionMoving.HasValue &&
                    unchecked((int)(motionStateStamp-frame.Timestamp)) >= 0
                    ? unchecked((int)(motionStateStamp-frame.Timestamp)) + Math.Max(0,(timeProvider.GetUtcNow()-motionStateReceived).TotalMilliseconds)
                    : null;
            }
            aim=owner is null ? null : CaptureReturnedImagePose(owner,frame);
        }
        var (liftInView, liftRegion) = Robot.Vision.GetLiftImageCoverage(owner, frame.Timestamp);
        var faces = reports?.Faces ?? [];
        var objects=reports?.Objects.ToArray()??[];
        if (!frame.TryDecodeRgb(out var decoded, out var error))
            throw new InvalidOperationException("Camera frame could not be decoded: " + error);
        byte[] rgb = (byte[])decoded!.Clone();
        const int width = EncodedImageDecoder.Columns, height = EncodedImageDecoder.Rows;
        int brightness = MeanBrightness(rgb);
        var cameraState = CameraState();
        CurrentCameraParams? manual = cameraState.Auto ? null : new((float)cameraState.Gain, (ushort)cameraState.ExposureMs, false);
        if (annotate)
        {
            foreach (var face in faces) Box(face.Rect, 0, 255, 0);
            foreach (var obj in objects) Box(new(obj.ImageX,obj.ImageY,obj.ImageWidth,obj.ImageHeight),255,180,0);
        }
        using var output = new MemoryStream();
        new ImageWriter().WritePng(rgb, width, height, ColorComponents.RedGreenBlue, output);
        var metadata = JsonSerializer.SerializeToElement(new
        {
            frame.ImageId, robotTimestamp = frame.Timestamp, captureRobotTimestamp = frame.Timestamp, ageMs = captureAgeMs, movingAtCapture, frame.ReceivedUtc, width, height,
            frame.IsColor, frame.Encoding,
            headAngleRad = head, annotated = annotate && reports is not null,
            visionProcessed = reports is not null, latestReceivedImageId = newest.ImageId,
            faces = faces.Select(f => new { f.FaceId, f.Name, f.Rect }),
            objects = objects.Select(o => new { worldObjectId = o.ObjectId, type = ((ObjectType)o.Type).ToString(),
                rect = new FaceRect(o.ImageX,o.ImageY,o.ImageWidth,o.ImageHeight) }),
            observationReportsAvailable = reports is not null,
            hasObservations = faces.Count != 0 || objects.Length != 0,
            processedModes=reports?.Modes,
            visionReportReason=reports is null?"no matching vision commit for returned exposure":null,
            liftInView, liftRegion,
            brightness, light = LightNote(brightness, Robot.Lights.HeadlightOn, manual),
            camera = new { autoExposure = cameraState.Auto, exposureMs = cameraState.ExposureMs, gain = cameraState.Gain,
                maxExposureMs = cameraState.MaxExposureMs, maxGain = cameraState.MaxGain },
        }, Json);
        lock (cameraGate)
        {
            var now=timeProvider.GetUtcNow();
            CullReturnedImages(now);
            if (register && aim is not null && ReferenceEquals(aim.Owner, Robot.Engine.Robot) && !aim.Owner.Lifetime.Destroying)
                returnedImages[frame.ImageId]=aim with { DeliveredAt=now };
        }
        if(register&&markLooked&&aim is not null)RecordLookedImage(aim);
        return new(output.ToArray(), metadata);

        void Box(FaceRect rect, byte r, byte g, byte b)
        {
            if (!double.IsFinite(rect.X) || !double.IsFinite(rect.Y) || !double.IsFinite(rect.Width) ||
                !double.IsFinite(rect.Height) || rect.Width <= 0 || rect.Height <= 0) return;
            int x0=(int)Math.Clamp(rect.X,0,width-1), y0=(int)Math.Clamp(rect.Y,0,height-1);
            int x1=(int)Math.Clamp(rect.X+rect.Width,0,width-1), y1=(int)Math.Clamp(rect.Y+rect.Height,0,height-1);
            for(int x=x0;x<=x1;x++) { Pixel(x,y0);Pixel(x,y1); }
            for(int y=y0;y<=y1;y++) { Pixel(x0,y);Pixel(x1,y); }
            void Pixel(int x,int y) { int i=(y*width+x)*3;rgb[i]=r;rgb[i+1]=g;rgb[i+2]=b; }
        }
    }

    private void PlaybackIssue(AnimationPlaybackIssue issue) => Add("animation-cut-off-by-robot", issue);

    private void AnimationDiagnostic(AnimationDiagnostic diagnostic)
    {
        // InitStream identity 0x0057B674 is selection, not robot playback.
        if (diagnostic is not (AnimationClipInitializedObservation or AnimationStartSentObservation)) return;
        lock (eventGate)
        {
            if (diagnostic is AnimationClipInitializedObservation clip)
                clipNames[clip.Tag] = clip.Name;
            else if (diagnostic is AnimationStartSentObservation start)
                sentClipNames[start.Tag] = start.Name;
        }
    }
    private void AnimationEvent(string type, byte tag, string? observedName = null)
    {
        lock(eventGate)
        {
            string? name;
            if (type == "animation-started")
                playingNames[tag] = lastPlayingNames[tag] = name = sentClipNames.TryGetValue(tag, out var sent)
                    ? sent : clipNames.GetValueOrDefault(tag);
            else if (playingNames.Remove(tag, out var playing))
                name = playing;
            else if (lastPlayingNames.TryGetValue(tag, out var previous))
                name = previous;
            else name = clipNames.GetValueOrDefault(tag);
            Append(type, null, JsonSerializer.SerializeToElement(new { tag, name = observedName ?? name }, Json));
        }
    }

    private void RobotMessage(RobotMessage message)
    {
        // Existing CA/CB report semantics; do not infer start from initialization.
        if (message is AnimationStarted start) AnimationEvent("animation-started",start.AnimId);
        else if (message is AnimationEnded end) AnimationEvent("animation-ended",end.AnimId);
    }
    private void AnimationAbort((byte Tag, string? Name) observation) =>
        AnimationEvent("animation-aborted", observation.Tag, observation.Name);
    private void OffTreads(OffTreadsState from, OffTreadsState to)
    {
        bool pickedUp = to == OffTreadsState.InAir;
        bool putDown = from == OffTreadsState.InAir && to == OffTreadsState.OnTreads;
        Add("off-treads-changed", new { from = from.ToString(), to = to.ToString(), pickedUp, putDown },
            eligible: pickedUp || putDown || to == OffTreadsState.OnBack,
            compactEligible: pickedUp || putDown || to == OffTreadsState.OnBack ||
                (from, to) is (OffTreadsState.InAir, OffTreadsState.Falling) or
                              (OffTreadsState.Falling, OffTreadsState.OnTreads));
    }
}
