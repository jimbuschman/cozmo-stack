using System.Runtime.CompilerServices;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;

namespace Cozmo.Bridge;

public sealed record BridgeEvent(long Cursor, string Type, DateTimeOffset TimestampUtc,
    uint? RobotTimestamp, JsonElement Payload, bool Significant);

public sealed record BridgeEventPage(long Cursor, long OldestCursor, bool Gap, IReadOnlyList<BridgeEvent> Events);

public sealed partial class CozmoBridge
{
    private static readonly HashSet<string> DefaultSignificantTypes = new(StringComparer.Ordinal)
    {
        "face-recognised", "face-seen", "cube-seen", "charger-seen", "object-seen", "object-pose-lost",
        "cube-tapped", "cube-moved", "cube-connection", "cube-moved-from-memory", "off-treads-changed", "tilt-stop", "cliff-detected", "unexpected-movement",
        "reaction-changed", "behavior-request-not-runnable", "hiccups-started", "action-completed", "going-to-sleep", "sleep-cancelled", "robot-disconnected",
        "low-battery", "on-charger", "off-charger", "link-lost", "link-still-lost", "reconnected", "go-home-stage", "explore-leg", "frontier-nearby", "place-nearby", "place-moved", "place-missing", "custom-object-seen", "custom-object-moved", "custom-object-missing", "room-localization",
    };

    internal enum EventPriority { Low, Normal, High }
    internal static EventPriority PriorityOf(string type)
    {
        // Highest priority is independent of routine-significance coalescing.
        // Keep safety, link and native terminal action evidence even when
        // a client selected a narrower significant event set.
        if(type is "off-treads-changed" or "tilt-stop" or "cliff-detected" or "cliff-cleared" or "unexpected-movement" or
            "reaction-changed" or "behavior-request-not-runnable" or "action-completed" or "outcome-closed" or
            "animation-cut-off-by-robot" or "animation-aborted" or "robot-disconnected" or "link-lost" or "link-still-lost" or "reconnected" or
            "low-battery" or "on-charger" or "off-charger" or "going-to-sleep" or "sleep-cancelled" or
            "go-home-stage" or "explore-leg" or "robot-stopped")return EventPriority.High;
        if(type is "robot-state" or "frontier-nearby" or "place-nearby" or "animation-started" or "animation-ended")return EventPriority.Low;
        return DefaultSignificantTypes.Contains(type)||type is "face-lost" or "face-id-changed" or "needs-changed"?
            EventPriority.Normal:EventPriority.Low;
    }

    private volatile object eventCaller = new();
    private readonly TimeProvider timeProvider;
    private readonly HashSet<string> significantTypes;
    private readonly HashSet<int> locatedFaces = [];
    private readonly HashSet<uint> locatedObjects = [];
    private readonly Dictionary<int, DateTimeOffset> recognisedAt = [];
    private DateTimeOffset recognitionSweep;
    private bool batteryLow;
    private bool onCharger;
    // Robot session 2026-12-16: on the contacts the reading is the charger's (4.6-4.7 V) whatever the battery holds;
    // 4.7 was taken for "full" while he was really at 4.0 V, and a robot that was not charging looked charged. Keep his
    // last reading off the contacts, still, a few seconds after leaving them (4.71 fell to 4.01 within that).
    private DateTimeOffset offContactsSince = DateTimeOffset.MinValue;
    private (float Volts, DateTimeOffset At)? lastRestingVolts;
    internal static readonly TimeSpan RestingAfterContacts = TimeSpan.FromSeconds(3);
    // Robot session 2026-12-17: set on the charger by hand, his last "resting" reading was 4.68 V (he was at 3.86): the
    // voltage rises before the on-charger flag does, and he was held in the air. A reading counts only once it is this
    // old with no contacts since, and never while he is picked up.
    internal static readonly TimeSpan RestingConfirmAfter = TimeSpan.FromSeconds(5);
    private readonly Queue<(float Volts, DateTimeOffset At)> pendingResting = new();

    // Called with the feed lock so the sighting and its recognition stay adjacent.
    private bool FirstRecognitionThisMinute(int id)
    {
        var now = timeProvider.GetUtcNow();
        var minute = TimeSpan.FromMinutes(1);
        if (now - recognitionSweep >= minute)
        {
            foreach (var expired in recognisedAt.Where(pair => now - pair.Value >= minute).Select(pair => pair.Key).ToArray())
                recognisedAt.Remove(expired);
            recognitionSweep = now;
        }
        if (recognisedAt.TryGetValue(id, out var previous) && now - previous < minute) return false;
        recognisedAt[id] = now;
        return true;
    }

    /// <summary>What the battery reading means right now, and his last resting reading off the charger.</summary>
    internal object BatteryReading(bool connected, RobotState? raw)
    {
        (float Volts, DateTimeOffset At)? rest; lock (eventGate) rest = lastRestingVolts;
        var now = timeProvider.GetUtcNow();
        string? reading = !connected || raw is null ? null
            : raw.Has(RobotStatusFlag.IsOnCharger) ? "on the charger: this is the charger's voltage, not how full the battery is; see lastRestingOffCharger"
            : raw.Has(RobotStatusFlag.AreWheelsMoving) ? "driving: the battery sags under load; read it again when he is still"
            : "off the charger: the battery's own voltage";
        return new { reading, lastRestingOffCharger = rest is { } r ? new { volts = Math.Round(r.Volts, 3), ageSeconds = Math.Round((now - r.At).TotalSeconds) } : null };
    }

    private void CliffDetected(CliffReport report) =>
        Add(report.Sensors == CliffSensors.None ? "cliff-cleared" : "cliff-detected", report, report.Timestamp);
    private void UnexpectedMovement(UnexpectedMovementReport report) => Add("unexpected-movement", report, report.Timestamp);

    private void PowerState(RobotState state)
    {
        // Same off-charger threshold used by native charging lights (M4-017, 0x00631B94..0x00631BD8).
        bool contacts = state.Has(RobotStatusFlag.IsOnCharger);
        bool low = !contacts && float.IsFinite(state.BatteryVoltage) && state.BatteryVoltage < 3.5f;
        lock (eventGate)
        {
            outcomeState = state;
            outcomeStateTime = timeProvider.GetUtcNow();
            if (contacts != onCharger)
                Add(contacts ? "on-charger" : "off-charger", new { isOnCharger = contacts }, state.Timestamp);
            if (contacts) { offContactsSince = DateTimeOffset.MaxValue; pendingResting.Clear(); }
            else if (onCharger || offContactsSince == DateTimeOffset.MaxValue) offContactsSince = outcomeStateTime;
            if (!contacts && float.IsFinite(state.BatteryVoltage) && !state.Has(RobotStatusFlag.AreWheelsMoving) &&
                !state.Has(RobotStatusFlag.IsPickedUp) && outcomeStateTime - offContactsSince >= RestingAfterContacts)
                pendingResting.Enqueue((state.BatteryVoltage, outcomeStateTime));
            while (pendingResting.TryPeek(out var r) && outcomeStateTime - r.At >= RestingConfirmAfter)
                lastRestingVolts = pendingResting.Dequeue();
            while (pendingResting.Count > 400) pendingResting.Dequeue();
            onCharger = contacts;
            if (low && !batteryLow) Add("low-battery", new { batteryVolts = state.BatteryVoltage }, state.Timestamp);
            batteryLow = low;
        }
    }

    /// <summary>
    /// Follows retained and live events. A null cursor starts at the live edge. Use each page cursor to
    /// resume. Gap indicates that the ring has evicted part of the unscanned history.
    /// </summary>
    public IAsyncEnumerable<BridgeEventPage> StreamEventsAsync(long? since = null,
        IReadOnlyCollection<string>? types = null, bool significantOnly = false,
        CancellationToken token = default) =>
        StreamEventViewAsync(since, types, significantOnly, EventView.Full, token);

    internal IAsyncEnumerable<BridgeEventPage> StreamPushEventsAsync(long since, CancellationToken token) =>
        StreamEventViewAsync(since, null, true, EventView.Push, token);

    private async IAsyncEnumerable<BridgeEventPage> StreamEventViewAsync(long? since,
        IReadOnlyCollection<string>? types, bool significantOnly, EventView view,
        [EnumeratorCancellation] CancellationToken token)
    {
        long cursor = since ?? CurrentEventCursor();
        ArgumentOutOfRangeException.ThrowIfNegative(cursor);
        var include = types?.ToHashSet(StringComparer.Ordinal);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = await WaitEventPageAsync(cursor, 30000, 64, include, null, significantOnly, token, view).ConfigureAwait(false);
            cursor = page.Cursor;
            if (page.Gap || page.Events.Count != 0) yield return page;
        }
    }
}
