using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Leave room for the JSON-RPC wrapper, tool text echo, and the "during" member.
    private const int CompactToolReplyBytes = 19750;
    private sealed record Sightings(string Type, int Count, long FirstCursor, long LastCursor,
        DateTimeOffset FirstTimestampUtc, DateTimeOffset LastTimestampUtc,
        uint? FirstRobotTimestamp, uint? LastRobotTimestamp, JsonElement LastPayload,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FaceId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name);
    private sealed record AnimationWindow(byte Tag, string? Name, long StartCursor, long EndCursor,
        DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Result);

    private static (BridgeEvent[] Events, AnimationWindow[] Animations) CollapseAnimations(BridgeEvent[] events)
    {
        var starts = new Dictionary<byte, BridgeEvent>();
        var paired = new HashSet<long>();
        var summaries = new List<AnimationWindow>();
        foreach (var entry in events)
        {
            if (entry.Type is not ("animation-started" or "animation-ended" or "animation-aborted")) continue;
            byte tag = entry.Payload.GetProperty("tag").GetByte();
            if (entry.Type == "animation-started")
            {
                starts[tag] = entry;
                continue;
            }
            if (!starts.Remove(tag, out var start)) continue;

            paired.Add(start.Cursor);
            paired.Add(entry.Cursor);
            string? name = entry.Payload.GetProperty("name").GetString() ?? start.Payload.GetProperty("name").GetString();
            summaries.Add(new(tag, name, start.Cursor, entry.Cursor, start.TimestampUtc, entry.TimestampUtc,
                entry.Type == "animation-ended" ? "ended" : "aborted"));
        }
        return (events.Where(e => !paired.Contains(e.Cursor)).ToArray(),
            summaries.OrderBy(summary => summary.StartCursor).ToArray());
    }

    private readonly record struct SightingKey(string Type, int? FaceId = null, string? Name = null);

    internal long CurrentEventCursor()
    {
        lock (eventGate)
        {
            ThrowIfDisposed();
            return lastCursor;
        }
    }

    // Caller holds eventGate. A nonmatching event can advance the cursor but never
    // costs a slot in the requested page. Stop before a matching event beyond limit.
    private enum EventView { Full, Compact, Push }

    private BridgeEventPage CaptureEventPage(long since, int limit, HashSet<string>? include, HashSet<string>? exclude,
        bool significantOnly = false, EventView view = EventView.Full, IReadOnlySet<long>? suppress = null, EventPriority? minimumPriority = null)
    {
        ThrowIfDisposed();
        if (since > lastCursor)
            throw new ArgumentOutOfRangeException(nameof(since), "Cursor belongs to a different or newer event feed.");

        var selected = new List<BridgeEvent>();
        long next = since;
        foreach (var entry in events)
        {
            var item = entry.Full;
            if (item.Cursor <= since) continue;
            bool significant = view switch
            {
                EventView.Push => entry.PushSignificant,
                EventView.Compact => entry.CompactSignificant,
                _ => item.Significant,
            };
            var priority=PriorityOf(item.Type);
            if (suppress?.Contains(item.Cursor) != true && (!significantOnly || significant || (minimumPriority.HasValue&&priority==EventPriority.High)) &&
                (!minimumPriority.HasValue||priority>=minimumPriority.Value) &&
                (include is null || include.Contains(item.Type)) && exclude?.Contains(item.Type) != true)
            {
                if (selected.Count == limit) break;
                selected.Add(view == EventView.Full ? item : item with { Payload = entry.CompactPayload ?? item.Payload, Significant = significant });
            }
            next = item.Cursor;
        }
        long oldest = events.TryPeek(out var first) ? first.Full.Cursor : 1;
        return new(next, oldest, since < oldest - 1, selected.ToArray());
    }

    /// <summary>Reads a filtered, paginated event feed for MCP. Waiting observes the same filter.</summary>
    public async Task<JsonElement> ReadEventPageAsync(long since, int waitMs, int limit,
        IReadOnlyCollection<string>? types, IReadOnlyCollection<string>? excludeTypes, bool full,
        CancellationToken token = default, bool significantOnly = false, string? minPriority = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(since);
        ArgumentOutOfRangeException.ThrowIfNegative(waitMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(waitMs, 30000);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var include = types?.ToHashSet(StringComparer.Ordinal);
        var exclude = excludeTypes?.ToHashSet(StringComparer.Ordinal);
        EventPriority? minimum=minPriority switch {null=>null,"low"=>EventPriority.Low,"normal"=>EventPriority.Normal,"high"=>EventPriority.High,_=>throw new ArgumentException("min_priority must be low, normal or high")};
        var page = await WaitEventPageAsync(since, waitMs, limit, include, exclude, significantOnly, token,
            full ? EventView.Full : EventView.Compact,minimum).ConfigureAwait(false);
        return SerializeReadPage(page, full, significantOnly);
    }

    private async Task<BridgeEventPage> WaitEventPageAsync(long since, int waitMs, int limit,
        HashSet<string>? include, HashSet<string>? exclude, bool significantOnly, CancellationToken token,
        EventView view = EventView.Full, EventPriority? minimumPriority = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            BridgeEventPage page;
            Task signal;
            lock (eventGate)
            {
                page = CaptureEventPage(since, limit, include, exclude, significantOnly, view, minimumPriority:minimumPriority);
                signal = eventAvailable.Task;
            }
            var remaining = TimeSpan.FromMilliseconds(waitMs) - clock.Elapsed;
            if (page.Gap || page.Events.Count > 0 || remaining <= TimeSpan.Zero) return page;
            since = page.Cursor;
            try { await signal.WaitAsync(remaining, token).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private async Task WaitForOwnedCompletion(long since, uint tag)
    {
        // The action task can finish before the queued ActionCompleted reaches the event feed.
        while (true)
        {
            Task signal;
            lock (eventGate)
            {
                if (disposed) return;
                var page = CaptureEventPage(since, int.MaxValue, null, null);
                if (page.Gap || page.Events.Any(e => IsCompletionFor(e, tag))) return;
                since = page.Cursor;
                signal = eventAvailable.Task;
            }
            await signal.ConfigureAwait(false);
        }
    }

    private static bool IsCompletionFor(BridgeEvent entry, uint tag) => entry.Type == "action-completed" &&
        entry.Payload.GetProperty("completion").GetProperty("tag").GetUInt32() == tag;

    private void AttachDuring(JsonObject response, long since, bool full, uint? completionTag)
    {
        BridgeEventPage page;
        lock (eventGate) page = CaptureEventPage(since, int.MaxValue, null, null,
            view: full ? EventView.Full : EventView.Compact);
        int budget = CompactToolReplyBytes - EchoPayloadCost(JsonSerializer.SerializeToElement(response, Json));
        response["during"] = JsonNode.Parse(FormatDuring(page, since, full, budget, completionTag).GetRawText());
    }

    private static bool IsSighting(string type) =>
        type is "face-seen" or "cube-seen" or "charger-seen" or "robot-state";

    private static (BridgeEvent[] Remaining, Sightings[] Sightings) Collapse(BridgeEvent[] events)
    {
        var candidates = new Dictionary<SightingKey, List<BridgeEvent>>();
        var previousName = new Dictionary<int, string>();
        foreach (var item in events)
        {
            SightingKey key = new(item.Type);
            if (item.Type == "face-recognised")
            {
                if (item.Payload.ValueKind != JsonValueKind.Object ||
                    !item.Payload.TryGetProperty("faceId", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt32(out int faceId) ||
                    !item.Payload.TryGetProperty("name", out var field) || field.ValueKind != JsonValueKind.String ||
                    field.GetString() is not { Length: > 0 } name)
                    continue;

                // A first recognition or any name change stays in events, even if
                // the same face/name pair appeared earlier in the window.
                string? before = previousName.GetValueOrDefault(faceId);
                previousName[faceId] = name;
                if (!string.Equals(before, name, StringComparison.Ordinal)) continue;
                key = new(item.Type, faceId, name);
            }
            else if (!IsSighting(item.Type)) continue;

            if (!candidates.TryGetValue(key, out var group)) candidates.Add(key, group = []);
            group.Add(item);
        }

        var collapsed = new HashSet<long>();
        var sightings = new List<Sightings>();
        foreach (var (key, group) in candidates)
        {
            if (group.Count == 1 && key.FaceId is null) continue;
            var first = group[0];
            var last = group[^1];
            sightings.Add(new(key.Type, group.Count, first.Cursor, last.Cursor,
                first.TimestampUtc, last.TimestampUtc, first.RobotTimestamp, last.RobotTimestamp,
                last.Payload, key.FaceId, key.Name));
            foreach (var item in group) collapsed.Add(item.Cursor);
        }
        return (events.Where(e => !collapsed.Contains(e.Cursor)).ToArray(), sightings.ToArray());
    }

    private static int EchoPayloadCost(JsonElement data, JsonElement? text = null) =>
        Encoding.UTF8.GetByteCount(data.GetRawText()) +
        JsonEncodedText.Encode((text ?? data).GetRawText()).EncodedUtf8Bytes.Length;

    private static bool HasRecognitionSummaries(JsonElement during) =>
        during.TryGetProperty("sightings", out var sightings) &&
        sightings.EnumerateArray().Any(row => row.GetProperty("type").GetString() == "face-recognised");

    private static JsonElement RecognitionWindowText(JsonElement during) => JsonSerializer.SerializeToElement(new
    {
        cursor = during.GetProperty("cursor"),
        oldestCursor = during.GetProperty("oldestCursor"),
        gap = during.GetProperty("gap"),
        events = during.GetProperty("events").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString()!.StartsWith("face-", StringComparison.Ordinal)).ToArray(),
        sightings = during.GetProperty("sightings"),
        detailsInStructuredContent = true,
    }, Json);

    // Keep the full compact window in structuredContent. For a large recognition
    // window, the text echo still carries the action result and identity changes.
    internal static string ToolResultText(JsonElement result)
    {
        if (!result.TryGetProperty("during", out var during) || during.TryGetProperty("continuation", out _) ||
            !HasRecognitionSummaries(during) || EchoPayloadCost(result) <= CompactToolReplyBytes)
            return result.GetRawText();

        var text = JsonNode.Parse(result.GetRawText())!.AsObject();
        text["during"] = JsonNode.Parse(RecognitionWindowText(during).GetRawText());
        return text.ToJsonString(Json);
    }

    private static JsonElement SerializeReadPage(BridgeEventPage page, bool full, bool significantOnly)
    {
        if (full) return JsonSerializer.SerializeToElement(page, Json);
        var events = page.Events.ToArray();
        int keep = events.Length;
        while (true)
        {
            bool all = keep == events.Length;
            var prefix = all ? events : events[..keep];
            var (remaining, sightings) = significantOnly ? (prefix, Array.Empty<Sightings>()) : Collapse(prefix);
            long cursor = all ? page.Cursor : page.Events[keep - 1].Cursor;
            var result = JsonSerializer.SerializeToElement(new
            {
                cursor, page.OldestCursor, page.Gap, events = remaining, sightings,
            }, Json);
            if (keep <= 1 || EchoPayloadCost(result) <= CompactToolReplyBytes) return result;
            keep /= 2;
        }
    }

    // LLM-REPLY-BOUNDS-3: host presentation only. Raw read_events(detail:"full") remains unaltered.
    // Group only routine sightings and repeat recognitions of the same identity. Do not merge
    // different objects, or a first recognition/name change. Preserve original payloads in summaries.
    private readonly record struct DetailSightingKey(string Type, int? FaceId = null, uint? ObjectId = null, string? Name = null);
    private sealed record DetailSightings(string Type, int Count, long FirstCursor, long LastCursor,
        DateTimeOffset FirstTimestampUtc, DateTimeOffset LastTimestampUtc,
        uint? FirstRobotTimestamp, uint? LastRobotTimestamp, JsonElement LastPayload,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FaceId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? ObjectId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name);

    private static (BridgeEvent[] Events, DetailSightings[] Sightings) CollapseDetailed(BridgeEvent[] entries)
    {
        var groups = new Dictionary<DetailSightingKey,List<BridgeEvent>>();
        var previousName = new Dictionary<int,string>();
        foreach (var entry in entries)
        {
            var payload = entry.Payload;
            DetailSightingKey key;
            if (entry.Type is "face-seen" or "face-recognised")
            {
                if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("faceId", out var id) ||
                    id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int faceId)) continue;
                if (entry.Type == "face-recognised")
                {
                    if (!payload.TryGetProperty("name", out var nameField) || nameField.ValueKind != JsonValueKind.String ||
                        nameField.GetString() is not { Length: > 0 } name) continue;
                    string? prior = previousName.GetValueOrDefault(faceId);
                    previousName[faceId] = name;
                    if (prior != name) continue;
                    key = new(entry.Type, FaceId: faceId, Name: name);
                }
                else key = new(entry.Type, FaceId: faceId);
            }
            else if (entry.Type is "cube-seen" or "charger-seen" or "object-seen")
            {
                if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("objectId", out var id) ||
                    id.ValueKind != JsonValueKind.Number || !id.TryGetUInt32(out uint objectId)) continue;
                key = new(entry.Type, ObjectId: objectId);
            }
            else if (entry.Type == "robot-state") key = new(entry.Type);
            else continue;
            if (!groups.TryGetValue(key,out var group)) groups.Add(key,group=[]);
            group.Add(entry);
        }
        var collapsed = new HashSet<long>();
        var sightings = new List<DetailSightings>();
        foreach (var (key,group) in groups)
        {
            if (group.Count == 1) continue;
            var first=group[0];var last=group[^1];
            sightings.Add(new(key.Type,group.Count,first.Cursor,last.Cursor,first.TimestampUtc,last.TimestampUtc,
                first.RobotTimestamp,last.RobotTimestamp,last.Payload,key.FaceId,key.ObjectId,key.Name));
            foreach (var entry in group) collapsed.Add(entry.Cursor);
        }
        return (entries.Where(e=>!collapsed.Contains(e.Cursor)).ToArray(),sightings.ToArray());
    }

    // Only explicitly routine data may be omitted. Unknown event types are retained,
    // as are every failure, reaction, safety event, identity change and owned completion.
    private static bool OptionalDetailedEvent(BridgeEvent entry, uint? completionTag)
    {
        if (entry.Type == "action-completed")
            return !(completionTag is { } tag && IsCompletionFor(entry,tag)) &&
                entry.Payload.TryGetProperty("completion",out var completion) &&
                completion.TryGetProperty("result",out var result) && result.ValueKind==JsonValueKind.Number &&
                result.TryGetUInt32(out uint code) && code==0;
        return entry.Type is "face-seen" or "cube-seen" or "charger-seen" or "object-seen" or "robot-state" or
            "animation-started" or "animation-ended" or "needs-changed";
    }

    private static JsonElement FormatDetailedDuring(BridgeEventPage page,long since,int budget,uint? completionTag)
    {
        var (entries,sightings)=CollapseDetailed(page.Events.ToArray());
        var required=entries.Where(e=>!OptionalDetailedEvent(e,completionTag)).ToArray();
        // Prefer latest observations and summaries to older routine events, without
        // biasing the required list towards either end of the action window.
        var optional=entries.Where(e=>OptionalDetailedEvent(e,completionTag)).OrderByDescending(e=>e.Cursor).ToArray();
        var groups=sightings.OrderByDescending(g=>g.LastCursor).ToArray();
        int keepGroups=groups.Length,keepEvents=optional.Length;
        JsonElement Render(bool exceeded=false)
        {
            int omitted=optional.Length-keepEvents+groups.Skip(keepGroups).Sum(g=>g.Count);
            return JsonSerializer.SerializeToElement(new
            {
                page.Cursor,page.OldestCursor,page.Gap,
                events=required.Concat(optional.Take(keepEvents)).OrderBy(e=>e.Cursor).ToArray(),
                sightings=groups.Take(keepGroups).OrderBy(g=>g.FirstCursor).ToArray(),
                omittedCount=omitted,budgetBytes=CompactToolReplyBytes,budgetExceeded=exceeded,
                continuation=omitted==0 ? null : new { since, through=page.Cursor },
            },Json);
        }
        var complete=Render();
        if (EchoPayloadCost(complete)<=budget)return complete;
        // If mandatory evidence alone exceeds the ceiling, flag the exception instead
        // of truncating a failure or a safety report. read_events can still page the feed.
        keepEvents=0;keepGroups=0;
        if (EchoPayloadCost(Render())>budget)return Render(exceeded:true);
        int LargestFit(int upper,Action<int> set)
        {
            int low=0,high=upper;
            while(low<high)
            {
                int mid=low+(high-low+1)/2;set(mid);
                if(EchoPayloadCost(Render())<=budget)low=mid;else high=mid-1;
            }
            set(low);return low;
        }
        keepGroups=LargestFit(groups.Length,n=>keepGroups=n);
        keepEvents=LargestFit(optional.Length,n=>keepEvents=n);
        return Render();
    }

    private static JsonElement FormatDuring(BridgeEventPage page, long since, bool full, int budget, uint? completionTag)
    {
        if (full) return FormatDetailedDuring(page, since, budget, completionTag);
        var (ordinary, sightings) = Collapse(page.Events.ToArray());
        var (remaining, animations) = CollapseAnimations(ordinary);
        int keep = remaining.Length;
        var complete = JsonSerializer.SerializeToElement(new
        {
            page.Cursor, page.OldestCursor, page.Gap, events = remaining, sightings, animations,
        }, Json);
        if (keep == 0 || EchoPayloadCost(complete) <= budget ||
            HasRecognitionSummaries(complete) && EchoPayloadCost(complete, RecognitionWindowText(complete)) <= budget)
            return complete;

        var completion = completionTag is { } tag ? remaining.LastOrDefault(e => IsCompletionFor(e, tag)) : null;

        // The first reply covers the full action window for sighting counts. Other
        // events stay in their original shape and can be paged from the same feed.
        // Keep the requested action's completion in the reply even after slicing.
        // Recognition groups summarize individual repeats. Excluding that whole type
        // would hide identity changes in the continuation.
        string[] excludeTypes = sightings.Where(sighting => IsSighting(sighting.Type)).Select(sighting => sighting.Type).ToArray();
        while (true)
        {
            keep /= 2;
            var prefix = remaining[..keep];
            var visible = completion is not null && !prefix.Contains(completion) ? [..prefix, completion] : prefix;
            var result = JsonSerializer.SerializeToElement(new
            {
                page.Cursor, page.OldestCursor, page.Gap, events = visible, sightings, animations,
                continuation = new { since = keep == 0 ? since : prefix[^1].Cursor, through = page.Cursor, excludeTypes },
            }, Json);
            if (keep == 0 || EchoPayloadCost(result) <= budget) return result;
        }
    }
}
