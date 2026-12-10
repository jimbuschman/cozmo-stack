using System.Collections.Concurrent;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

// EXPLORE-STOCK-1, C2:explore-hiking. Cozmo's own way to explore is the
// ordinary Freeplay Hiking activity (shipped activities/freeplay/hiking.json):
// LookInPlaceMemoryMap turns in place toward unknown sectors, and
// VisitInterestingEdge drives only to vantage points 105..110 mm from ground
// edges the camera has already seen, at 50 mm/s (Hiking_visitInterestingEdge.json),
// so it never drives into ground it has not seen; ReactToCliff stays the backstop.
// This tool only turns Freeplay on if needed, asks the native picker for Hiking
// with the requested time (FreeplaySystem.RequestHostActivity, C2:activity-request),
// watches, and restores the Freeplay setting. It issues no motion of its own.
// Vector's Exploring (victor behaviorExploring.cpp: 0.5 m goals into unknown
// ground at 120 mm/s, remembered-cliff rejection 100..600 mm) is not used: it
// samples goals in unseen ground and relies on Vector's four cliff sensors;
// Cozmo has one, which is how the retired frontier legs drove him off a desk.
public sealed partial class CozmoBridge
{
    internal const int ExploreHikingPollMs = 100;
    internal const int ExploreFreeplayStartMs = 3000;

    private async Task<CommandResult> ExploreHikingRun(int maxSeconds, int limit, CancellationToken token)
    {
        var engine = Robot.Engine;
        void Log(string detail) => engine.EmitStackLog($"{CozmoC2Settings.ExploreHikingName}: {detail}");
        CommandResult Refuse(string reason) { Log(reason); return new("not-admitted", false, null, null, reason); }
        var owner = engine.Robot;
        if (owner?.NativeBehaviorRuntime is not { IsRetired: false } runtime || !engine.IsReadyDelivered)
            return CommandResult.NotReady();
        if (!engine.Options.C2.ActivityRequest) return Refuse("C2:activity-request is disabled; Hiking cannot be requested");
        if (Interlocked.Exchange(ref exploring, 1) != 0) return Refuse("explore already running");
        bool? freeplayBefore = null;
        bool freeplayChanged = false;
        string? stopReason = null;
        var events = new List<object>();
        int omittedEvents = 0;
        var behaviors = new Dictionary<string, int>(StringComparer.Ordinal);
        var chargers = new ConcurrentDictionary<uint, byte>();
        var cubes = new ConcurrentDictionary<uint, byte>();
        var customs = new ConcurrentDictionary<uint, byte>();
        var faces = new ConcurrentDictionary<int, byte>();
        int cliffs = 0;
        double pathMm = 0;
        WorldPose? start = null, last = null;
        string? hikingSeenAt = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Note(string type, object detail)
        {
            lock (events)
            {
                if (events.Count < limit) events.Add(new { atS = Math.Round(clock.Elapsed.TotalSeconds, 1), type, detail });
                else omittedEvents++;
            }
        }
        void Cliff(CliffReport report) { if (report.Sensors != CliffSensors.None) { Interlocked.Increment(ref cliffs); Note("cliff", report.Sensors.ToString()); } }
        void Treads(OffTreadsState from, OffTreadsState to) { if (to != OffTreadsState.OnTreads) Volatile.Write(ref stopReason, "picked up or off treads"); }
        void ObjectSeen(RobotObservedObjectReport o)
        {
            if (o.Type == (uint)ObjectType.Charger_Basic) chargers.TryAdd(o.ObjectId, 0);
            else if (o.Family == (uint)ObjectFamily.LightCube) cubes.TryAdd(o.ObjectId, 0);
            else if (o.Family == (uint)ObjectFamily.CustomObject) customs.TryAdd(o.ObjectId, 0);
        }
        void FaceSeen(RobotObservedFaceReport f) => faces.TryAdd(f.FaceId, 0);
        WorldPose? Pose()
        {
            using (Robot.LocalizationWorld.EnterPoseMutation()) return ReadWorldPose();
        }
        // At the start, cliff and pickup protection must be on. During the run a
        // native reaction (for example ReactToMotorCalibration on Freeplay start)
        // may hold the cliff trigger for its own duration; that is the engine's
        // choice inside stock Freeplay, so only a pickup or a robot change ends it.
        string? Unsafe(bool starting = false)
        {
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying || runtime.IsRetired) return "robot changed";
            if (Robot.Sensors.OffTreadsState != OffTreadsState.OnTreads) return "picked up or off treads";
            if (!starting) return null;
            if (!Robot.Sensors.CliffSensorEnabled || owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected) != true)
                return "cliff protection is disabled";
            if (owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp) != true) return "pickup protection is disabled";
            return null;
        }
        Robot.Sensors.CliffDetectedInternal += Cliff;
        Robot.Sensors.OffTreadsStateChangedInternal += Treads;
        engine.RobotObservedObject += ObjectSeen;
        engine.RobotObservedFace += FaceSeen;
        try
        {
            if (Unsafe(starting: true) is { } refusal) { stopReason = refusal; return Refuse(refusal); }
            freeplayBefore = Robot.GetFreeplayObservation()?.Enabled;
            if (freeplayBefore != true)
            {
                if (!Robot.TryApplyHostFreeplaySetting(true)) return Refuse("Freeplay could not be turned on");
                freeplayChanged = true;
                Log("Freeplay turned on for the exploration");
            }
            // The Freeplay input is posted to the engine owner; wait for the
            // native high-level activity to become Freeplay before requesting.
            var startWait = System.Diagnostics.Stopwatch.StartNew();
            while (Robot.GetFreeplayObservation() is not { Active: true })
            {
                if (startWait.ElapsedMilliseconds > ExploreFreeplayStartMs) { stopReason = "Freeplay did not start"; return Refuse(stopReason); }
                await Task.Delay(ExploreHikingPollMs, token).ConfigureAwait(false);
            }
            string reason = "";
            bool requested = engine.InvokeEngineRequest(() =>
                ReferenceEquals(engine.Robot, owner) && !runtime.IsRetired && runtime.RequestHostActivity("Hiking", maxSeconds, out reason));
            if (!requested && reason.StartsWith("duration", StringComparison.Ordinal))
                requested = engine.InvokeEngineRequest(() =>
                    ReferenceEquals(engine.Robot, owner) && !runtime.IsRetired && runtime.RequestHostActivity("Hiking", null, out reason));
            if (!requested && reason != "activity is already selected")
            { stopReason = "Hiking not admitted: " + reason; return Refuse(stopReason); }
            Log($"Hiking requested for {maxSeconds} s ({(requested ? reason : "already selected")})");
            start = last = Pose();
            string? activity = null, behavior = null, reaction = null;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(maxSeconds), timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            while (Volatile.Read(ref stopReason) is null)
            {
                if (Unsafe() is { } halt) { stopReason = halt; break; }
                var seen = Robot.GetActivityObservation();
                if (seen.Activity != activity)
                {
                    activity = seen.Activity; Note("activity", activity ?? "none");
                    if (activity == "Hiking") hikingSeenAt ??= Math.Round(clock.Elapsed.TotalSeconds, 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                if (seen.Behavior != behavior)
                {
                    behavior = seen.Behavior; Note("behavior", behavior ?? "none");
                    if (behavior is not null) behaviors[behavior] = behaviors.GetValueOrDefault(behavior) + 1;
                }
                if (seen.Reaction != reaction) { reaction = seen.Reaction; if (reaction is not null) Note("reaction", reaction); }
                if (Pose() is { } here)
                {
                    if (last is { } prior && prior.OriginId == here.OriginId)
                    {
                        double step = Math.Sqrt(Math.Pow(here.XMm - prior.XMm, 2) + Math.Pow(here.YMm - prior.YMm, 2));
                        if (step >= 2) { pathMm += step; last = here; }
                    }
                    else { if (last is not null) Note("origin-changed", here.OriginId); last = here; }
                }
                try { await Task.Delay(ExploreHikingPollMs, linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    stopReason = token.IsCancellationRequested ? "cancelled" : "time limit reached";
                    break;
                }
            }
            var end = Pose();
            double? displacement = start is { } s && end is { } e && s.OriginId == e.OriginId
                ? Math.Round(Math.Sqrt(Math.Pow(e.XMm - s.XMm, 2) + Math.Pow(e.YMm - s.YMm, 2))) : null;
            Log($"ended: {stopReason}; path {pathMm:F0} mm, cliffs {cliffs}");
            object[] eventList; int omitted;
            lock (events) { eventList = events.ToArray(); omitted = omittedEvents; }
            return CommandResult.Confirmed(new
            {
                mode = CozmoC2Settings.ExploreHikingName,
                stopReason,
                seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
                hikingStartedAtS = hikingSeenAt,
                behaviors = behaviors.Select(b => new { behavior = b.Key, starts = b.Value }).ToArray(),
                pathMm = Math.Round(pathMm),
                displacementMm = displacement,
                cliffs,
                seen = new { chargers = chargers.Keys.ToArray(), cubes = cubes.Keys.ToArray(), customObjects = customs.Keys.ToArray(), faces = faces.Keys.ToArray() },
                events = eventList,
                omittedEvents = omitted,
                freeplayRestoredTo = freeplayChanged ? (bool?)false : null,
            });
        }
        finally
        {
            Robot.Sensors.CliffDetectedInternal -= Cliff;
            Robot.Sensors.OffTreadsStateChangedInternal -= Treads;
            engine.RobotObservedObject -= ObjectSeen;
            engine.RobotObservedFace -= FaceSeen;
            // Turning Freeplay back off selects Selection and requests Wait
            // (Unity Robot.SetEnableFreeplayActivity, 0x005A4FA2 / 0x0060AAAE),
            // which ends Hiking the way the app's Freeplay switch does.
            if (freeplayChanged && !Robot.TryApplyHostFreeplaySetting(false)) Log("Freeplay could not be turned back off");
            Volatile.Write(ref exploring, 0);
        }
    }
}
