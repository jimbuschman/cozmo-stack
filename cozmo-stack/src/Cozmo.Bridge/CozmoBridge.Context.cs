using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    public const int ContextByteLimit = 8192;
    private long contextSessionStart;
    private sealed record ContextSighting(string Kind, long Id, DateTimeOffset? TimestampUtc, uint? RobotTimestamp,
        double? AgeMs, bool Stale, bool? InCurrentMap, double? XMm, double? YMm,
        [property:JsonIgnore] bool CurrentSession=true,[property:JsonIgnore] string? Name=null);
    private sealed record ContextEvent(string Type, string? Subject, string? Detail, int Count,
        DateTimeOffset FirstTimestampUtc, DateTimeOffset TimestampUtc, long FirstCursor, long Cursor);

    public JsonElement GetContext(long since = 0,int limit=32) => GetContext(since, limit, null);

    internal JsonElement GetContext(long since,int limit,IReadOnlySet<long>? suppress,bool narrate=false,bool narrationDetail=false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(since);
        if(limit is < 1 or > 128)throw new ArgumentOutOfRangeException(nameof(limit));
        using var owner = Robot.Engine.EnterSynchronousOwner();
        var state = GetState();
        NearbyPlace[] places;
        using(Robot.LocalizationWorld.EnterPoseMutation())
            places = Robot.Engine.Options.C2.MapPlaces && Robot.Engine.Robot is { } mapOwner && ReadWorldPose() is { } mapPose
                ? NearbyPlaces(mapOwner,mapPose,1000,5) : [];
        int placeCount=places.Length;
        var customObjects=state.GetProperty("customObjects").EnumerateArray().Take(5).ToArray();
        int customCount=customObjects.Length;
        var worldFacts=WorldFactsEnabled?WorldFactSnapshot():null;
        lock (eventGate)
        {
            var now = timeProvider.GetUtcNow();
            var pose = state.GetProperty("pose");
            uint? origin = UIntField(pose, "originId");
            uint? clock = UIntField(state.GetProperty("physical"), "robotTimestamp");
            double? ClockAge(uint stamp)
            {
                if (clock is not { } latest || latest < stamp) return null;
                double? readingAge = outcomeState?.Timestamp == latest
                    ? Math.Max(0, (now - outcomeStateTime).TotalMilliseconds)
                    : UIntField(pose, "robotTimestamp") == latest ? NumberField(pose, "ageMs") : null;
                return readingAge + (latest - stamp);
            }
            var sightings = new Dictionary<(string, long), ContextSighting>();
            var lostFaces = new HashSet<long>();
            var lostObjects = new HashSet<long>();
            // E2G RobotObservedFace (0x46) and RobotObservedObject (pack 0x007131E2)
            // carry observation time and origin. A new session can reuse native IDs.
            foreach (var entry in events.Reverse().Select(e => e.Full))
            {
                if (entry.Type == "face-lost") lostFaces.Add(entry.Payload.GetProperty("faceId").GetInt64());
                if (entry.Type == "face-id-changed") lostFaces.Add(entry.Payload.GetProperty("oldId").GetInt64());
                if (entry.Type == "object-pose-lost") lostObjects.Add(entry.Payload.GetProperty("objectId").GetInt64());
                string? kind = entry.Type switch { "face-seen" => "face", "cube-seen" => "cube", "charger-seen" => "charger", _ => null };
                if (kind is null) continue;
                var data = entry.Payload;
                long id = data.GetProperty(kind == "face" ? "faceId" : "objectId").GetInt64();
                if (sightings.ContainsKey((kind, id))) continue;
                var point = data.GetProperty("pose");
                bool sameSession = entry.Cursor > contextSessionStart;
                bool lost = kind == "face" ? lostFaces.Contains(id) : lostObjects.Contains(id);
                bool current = !lost && sameSession && origin.HasValue && UIntField(point, "originId") == origin;
                double age = Math.Max(0, (now - entry.TimestampUtc).TotalMilliseconds);
                if (sameSession && entry.RobotTimestamp is { } t && ClockAge(t) is { } robotAge)
                    age = Math.Max(age, robotAge);
                sightings[(kind, id)] = new(kind, id, now.AddMilliseconds(-age), entry.RobotTimestamp, age,
                    lost || !sameSession || age > ContextFreshMs, current, current ? NumberField(point, "x") : null,
                    current ? NumberField(point, "y") : null,sameSession,kind=="face"?TextField(data,"name"):null);
            }
            // Retained world observations can predate the event ring (or the bridge).
            foreach (var (kind, field) in new[] { ("face", "knownFaces"), ("cube", "knownCubes"), ("charger", "knownChargers") })
            foreach (var item in state.GetProperty(field).EnumerateArray())
            {
                if (!item.TryGetProperty(kind == "face" ? "faceId" : "worldObjectId", out var idField) ||
                    idField.ValueKind != JsonValueKind.Number || !idField.TryGetInt64(out long id) || UIntField(item, "lastObservedTimestamp") is not { } stamp) continue;
                if (sightings.TryGetValue((kind, id), out var seen) && seen.RobotTimestamp >= stamp) continue;
                bool current = origin.HasValue && item.TryGetProperty("relative", out var rel) && rel.ValueKind == JsonValueKind.Object;
                double? age = ClockAge(stamp);
                sightings[(kind, id)] = new(kind, id, age is { } ms ? now.AddMilliseconds(-ms) : null, stamp, age,
                    age is null || age > ContextFreshMs, current, null, null,true,kind=="face"?TextField(item,"name"):null);
            }

            var memory = state.GetProperty("chargerMemory");
            if (UIntField(memory, "worldObjectId") is { } chargerId && UIntField(memory, "lastObservedTimestamp") is { } observed &&
                !sightings.ContainsKey(("charger", chargerId)))
            {
                bool anchored = memory.GetProperty("anchored").GetBoolean() && origin.HasValue && UIntField(memory, "originId") == origin;
                double? age = ClockAge(observed);
                sightings[("charger", chargerId)] = new("charger", chargerId, age is { } ms ? now.AddMilliseconds(-ms) : null,
                    observed, age, age is null || age > ContextFreshMs, anchored,
                    anchored ? NumberField(memory, "xMm") : null, anchored ? NumberField(memory, "yMm") : null);
            }

            var actions = pendingIntents.Select(ticket => (Ticket: ticket, Tag: (uint?)null))
                .Concat(trackingIntents.Select(item => (Ticket: item.Value, Tag: (uint?)item.Key)))
                .GroupBy(item => item.Ticket.Id).Select(g => g.OrderByDescending(i => i.Tag.HasValue).First())
                .OrderByDescending(i => i.Ticket.Started).Select(i => new
                {
                    intentId = i.Ticket.Id, actionTag = i.Tag, command = i.Ticket.Command, timestampUtc = i.Ticket.Started,
                    status = i.Ticket.Closed.Task.IsCompleted ? "unknown" : i.Tag.HasValue ? "admitted" : "pending",
                }).ToArray();
            int actionCount=actions.Length;
            actions=actions.Take(Math.Min(8,limit)).ToArray();
            var recent = sightings.Values.GroupBy(s => s.Kind)
                .SelectMany(group => group.OrderBy(s => s.AgeMs ?? double.MaxValue).Take(3)).Take(limit).ToArray();
            NarrationFacts? narrationFacts=narrate?CaptureNarrationFacts(state,sightings.Values.ToArray(),now):null;
            string? narration=narrationFacts is null?null:RenderNarration(narrationFacts);
            if(narration is not null&&narration.Length==0)narration="I have no recorded observations to narrate.";
            if(narrate&&!narrationDetail)
            {
                var first=CaptureEventPage(since,1,null,null,significantOnly:true,suppress:suppress);
                // A prose snapshot is not an event page; do not advance over
                // unseen event evidence. The detailed reply keeps normal paging.
                return AttachWorldFacts(JsonSerializer.SerializeToElement(new {success=true,reason="rendered from available recorded observations",
                    narration,timestampUtc=now,sessionId=outcomeSession,cursor=since,asOfCursor=lastCursor,first.Gap,freeplay=state.GetProperty("freeplay"),mood=state.GetProperty("mood")},Json),worldFacts);
            }
            int eventCount=CaptureEventPage(since,int.MaxValue,null,null,significantOnly:true, suppress: suppress).Events.Count;
            int eventLimit = Math.Min(32,limit);
            bool trimmed = false;
            while (true)
            {
                var page = CaptureEventPage(since, eventLimit, null, null, significantOnly: true, suppress: suppress);
                var grouped = page.Events.GroupBy(e => (e.Type, Subject: Identify(e.Payload), Detail: EventDetail(e.Payload)))
                    .Select(g => new ContextEvent(g.Key.Type, g.Key.Subject, g.Key.Detail, g.Count(), g.First().TimestampUtc,
                        g.Last().TimestampUtc, g.First().Cursor, g.Last().Cursor)).ToArray();
                var snapshot = JsonSerializer.SerializeToElement(new
                {
                    timestampUtc = now, sessionId = outcomeSession, cursor = page.Cursor, page.Gap,
                    truncated = trimmed || page.Cursor < lastCursor || sightings.Count > recent.Length || actionCount > actions.Length || placeCount > places.Length || customCount > customObjects.Length,
                    limit, omitted=new { outstanding=actionCount-actions.Length,sightings=sightings.Count-recent.Length,events=eventCount-page.Events.Count,places=placeCount-places.Length,customObjects=customCount-customObjects.Length },
                    hasMoreEvents = page.Cursor < lastCursor, originId = origin,
                    current = new { timestampUtc = now, activity = state.GetProperty("activity"), behavior = state.GetProperty("behavior"), freeplay = state.GetProperty("freeplay"),
                        reaction = state.GetProperty("reaction"), needs = state.GetProperty("needs"), mood=state.GetProperty("mood"), connection = state.GetProperty("connection"), camera = state.GetProperty("camera"),
                        isCarrying = state.GetProperty("isCarrying"), carriedObjectId = state.GetProperty("carriedObjectId"), carryGuard = state.GetProperty("carryGuard") },
                    outstanding = actions, sightings = recent, events = grouped, places, customObjects,
                }, Json);
                if(narrationFacts is not null)
                {
                    var additional=JsonNode.Parse(snapshot.GetRawText())!.AsObject();
                    additional["success"]=true;additional["reason"]="rendered from available recorded observations";
                    additional["narration"]=narration;additional["narrationFacts"]=JsonSerializer.SerializeToNode(narrationFacts,Json);
                    snapshot=JsonSerializer.SerializeToElement(additional,Json);
                }
                snapshot=AttachWorldFacts(snapshot,worldFacts);
                if (Encoding.UTF8.GetByteCount(snapshot.GetRawText()) <= ContextByteLimit) return snapshot;
                // Rebuild a shorter prefix so the cursor never skips an undisplayed event.
                trimmed = true;
                if (eventLimit > 1) eventLimit /= 2;
                else if (recent.Length > 0) recent = recent[..^1];
                else if (actions.Length > 0) actions = actions[..^1];
                else if (places.Length > 0) places = places[..^1];
                else if (customObjects.Length > 0) customObjects = customObjects[..^1];
                else if(worldFacts is {Facts.Length:>0} notes)worldFacts=notes with {Omitted=notes.Omitted+1,Facts=notes.Facts[..^1]};
                else throw new InvalidOperationException("Context exceeds its fixed response budget.");
            }
        }
    }

    // This is the host context freshness label, independent of native tracking/admission.
    private const double ContextFreshMs = 3000;
    private static uint? UIntField(JsonElement data, string name) => data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var n) ? n : null;
    private static double? NumberField(JsonElement data, string name) => data.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) && double.IsFinite(n) ? n : null;
    private static string? Identify(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        if (data.TryGetProperty("completion", out var action)) return Identify(action);
        if(data.TryGetProperty("placeId",out var placeId)&&placeId.ValueKind==JsonValueKind.String)return "placeId="+placeId.GetString();
        foreach (string name in new[] { "faceId", "objectId", "worldObjectId", "factoryId", "tag", "actionTag" })
            if (data.TryGetProperty(name, out var id) && id.ValueKind == JsonValueKind.Number) return name + "=" + id.GetRawText();
        return null;
    }
    private static string? EventDetail(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        foreach (string name in new[] { "resultName", "reason", "to", "stage", "behavior", "name" })
            if (data.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String && val.GetString() is { } text)
                return text.Length <= 80 ? text : text[..80];
        return null;
    }
}
