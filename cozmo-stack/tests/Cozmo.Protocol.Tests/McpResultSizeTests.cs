using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cozmo.Bridge;
using Cozmo.Mcp;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;
using Client = Cozmo.Protocol.Tests.McpServerTests.Client;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class McpResultSizeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LargeRoomMapKeepsNearestHazardsAndCountsWithoutTruncatingPng()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.McpDefaults });
        f.Motors();
        var owner=f.Robot;
        uint oldOrigin=owner.CurrentOriginId;
        void AddLayer()
        {
            for(int i=0;i<1200;i++)
            {
                double x=20+(i%40)*14,y=20+(i/40)*14;
                Vec2[] footprint=[new(x,y),new(x+3,y),new(x+3,y+3),new(x,y+3)];
                owner.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,footprint,
                    new CliffMapData(new(1,0),(uint)(i+1)));
            }
        }
        AddLayer();
        owner.Delocalize(false);f.Motors();
        Assert.NotEqual(oldOrigin,owner.CurrentOriginId);
        AddLayer();
        int actual=owner.Engine.RoomMap.Hazards(owner).Length;
        Assert.Equal(2400,actual);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);
        await client.Initialize();
        var response=await client.Tool("get_map",new {render=true,limit=3});
        var map=Data(response);
        Assert.True(map.GetProperty("available").GetBoolean());
        var hazards=map.GetProperty("rememberedHazards").EnumerateArray().ToArray();
        Assert.Equal(3,hazards.Length);
        Assert.All(hazards,h=>Assert.Equal(owner.CurrentOriginId,h.GetProperty("origin").GetProperty("id").GetUInt32()));
        Assert.Equal(actual-hazards.Length,map.GetProperty("omitted").GetProperty("rememberedHazards").GetInt32());
        Assert.Equal(actual,map.GetProperty("roomMaps").EnumerateArray().Sum(l=>l.GetProperty("hazardCount").GetInt32()));
        Assert.True(map.GetProperty("truncated").GetBoolean());
        Assert.InRange(Encoding.UTF8.GetByteCount(map.GetRawText()),1,CozmoBridge.MapMetadataByteLimit);
        Assert.Contains(response.GetProperty("result").GetProperty("content").EnumerateArray(),c=>
            c.GetProperty("type").GetString()=="image"&&c.GetProperty("mimeType").GetString()=="image/png");
        output.WriteLine($"2400 hazards: metadata {Encoding.UTF8.GetByteCount(map.GetRawText())} bytes; wire {WireBytes(response)} bytes");
        var defaultMap=Data(await client.Tool("get_map",new { }));
        Assert.InRange(defaultMap.GetProperty("rememberedHazards").GetArrayLength(),1,CozmoBridge.MapDetailLimit);
        Assert.InRange(Encoding.UTF8.GetByteCount(defaultMap.GetRawText()),1,CozmoBridge.MapMetadataByteLimit);
        Assert.Equal(actual,owner.Engine.RoomMap.Hazards(owner).Length);
    }

    [Theory]
    [InlineData("mount-charger",false)]
    [InlineData("go-home",false)]
    [InlineData("go-home",true)]
    public async Task PlannerFailureRepliesSummarizeThousandsOfMapCells(string tool,bool rememberedOnly)
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.McpDefaults });
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Motors();
        var owner=f.Robot;
        uint origin=owner.CurrentOriginId,stamp=owner.StoredState!.Timestamp;
        var root=owner.GetNativeOrigin(origin);
        using var chargerPose=new Pose3d(Rotation3d.Identity,new Vec3(360,0,0),parent:root);
        var charger=new ObservableObject(4,ObjectType.Charger_Basic,ChargerGeometry.Markers)
            { OriginId=origin,PoseState=PoseState.Known,Pose=chargerPose,LastObservedTimestamp=stamp };
        f.M.World.AddLocatedObject(charger);
        owner.Engine.C2ChargerMemory.Observe(owner,charger,charger.ObjectId,owner.GetCheckedMainPose());
        if(rememberedOnly)
        {
            var filter=new BlockWorldFilter();filter.AllowedIds.Add(charger.ObjectId);
            f.M.World.DeleteLocatedObjects(filter);
        }
        var map=f.M.World.Maps.Current!;
        for(int ix=-22;ix<23;ix++)for(int iy=-22;iy<23;iy++)
        {
            double x=ix*10+3,y=iy*10+3;
            Vec2[] footprint=[new(x,y),new(x+4,y),new(x+4,y+4),new(x,y+4)];
            map.InsertObject(footprint,(ix+iy)%2==0 ? new CliffMapData(new(1,0),stamp) :
                new SourceMapData(MemoryMapContentType.ClearOfObstacle,stamp,stamp));
        }
        // Make the C2 hard start collision deterministic, independent of the
        // stock planner's observable-obstacle import (0x004FD4B8).
        owner.Engine.RoomMap.RememberHazard(owner,origin,[new(-80,-80),new(80,-80),new(80,80),new(-80,80)],
            new CliffMapData(new(1,0),stamp));
        int fullCells=map.Tree.CaptureCells(0,0,400).Cells.Length;
        Assert.True(fullCells>1000,$"expected thousands of cells, got {fullCells}");
        using var bridge=new CozmoBridge(f.Rig.Robot);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending=BridgeCommandTests.Invoke(bridge,tool,tool=="mount-charger"?$"{{\"chargerId\":{charger.ObjectId}}}":"{}",cancel.Token);
        for(int tick=0;tick<100&&!pending.IsCompleted;tick++)
        {
            f.Motors();
            await Task.Delay(10);
        }
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange(Encoding.UTF8.GetByteCount(result.GetRawText()),1,16*1024);
        object wire=ToolResult.Invoke(null,[result,true])!;
        Assert.InRange(WireBytes(JsonSerializer.SerializeToElement(wire)),1,20_000);
        var report=result.GetProperty("report");
        if(tool=="go-home")
        {
            // docs/go-home-plan.md: a refused drive to the staging spot is a try; three, then the report.
            Assert.Equal("tries-used",report.GetProperty("outcome").GetString());
            Assert.All(report.GetProperty("tries").EnumerateArray(),t=>Assert.Contains("0x03000013",t.GetString()));
        }
        else Assert.Equal(0x03000013u,report.GetProperty("viewingEngineResult").GetUInt32());
        var context=report.GetProperty("plannerContext");
        Assert.True(context.GetProperty("available").GetBoolean(),result.GetRawText());
        Assert.InRange(Encoding.UTF8.GetByteCount(context.GetRawText()),1,CozmoBridge.PlannerContextByteLimit);
        var points=context.GetProperty("points").EnumerateArray().ToArray();
        Assert.Contains(points,p=>p.GetProperty("label").GetString()=="start");
        Assert.Contains(points,p=>p.GetProperty("label").GetString()=="requested approach");
        int shown=0,omitted=0;
        foreach(var point in points)
        {
            var cells=point.GetProperty("nativeCells").EnumerateArray().ToArray();
            var hazards=point.GetProperty("rememberedHazards").EnumerateArray().ToArray();
            var counts=point.GetProperty("countsByType").EnumerateObject().Sum(v=>v.Value.GetInt32());
            var hazardCounts=point.GetProperty("rememberedCountsByType").EnumerateObject().Sum(v=>v.Value.GetInt32());
            int omittedCells=point.GetProperty("omitted").GetProperty("nativeCells").GetInt32();
            int omittedHazards=point.GetProperty("omitted").GetProperty("rememberedHazards").GetInt32();
            Assert.Equal(counts,cells.Length+omittedCells);
            Assert.Equal(hazardCounts,hazards.Length+omittedHazards);
            int blockers=point.GetProperty("countsByType").EnumerateObject().Concat(point.GetProperty("rememberedCountsByType").EnumerateObject())
                .Where(v=>MemoryMapTypes.BlocksTheRobot(Enum.Parse<MemoryMapContentType>(v.Name))).Sum(v=>v.Value.GetInt32());
            int selectedBlockers=cells.Concat(hazards).Count(c=>MemoryMapTypes.BlocksTheRobot(Enum.Parse<MemoryMapContentType>(c.GetProperty("type").GetString()!)));
            Assert.Equal(Math.Min(blockers,cells.Length+hazards.Length),selectedBlockers);
            shown+=cells.Length+hazards.Length;omitted+=omittedCells+omittedHazards;
        }
        Assert.InRange(shown,1,CozmoBridge.PlannerDetailLimit);
        Assert.True(omitted>100);
        Assert.Equal(fullCells,map.Tree.CaptureCells(0,0,400).Cells.Length);
        output.WriteLine($"{tool} remembered-only={rememberedOnly}: {fullCells} cells, {shown} details, {omitted} omitted, {Encoding.UTF8.GetByteCount(result.GetRawText())} bytes");
    }

    [Fact]
    public async Task ExploreLimitBoundsNewHazardsAndSightingsWithoutChangingMemory()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.McpDefaults });
        using var bridge=new CozmoBridge(f.Rig.Robot);
        using var cancel=new CancellationTokenSource();
        var pending=BridgeCommandTests.Invoke(bridge,"explore","""{"maxSeconds":30,"limit":2}""",cancel.Token);
        var owner=f.Robot;
        uint stamp=owner.StoredState!.Timestamp;
        var position=new EngineGamePose(100,0,0,1,0,0,0,owner.CurrentOriginId);
        for(int i=0;i<32;i++)
        {
            double x=30+14*i;
            Vec2[] polygon=[new(x,0),new(x+3,0),new(x+3,3),new(x,3)];
            owner.Engine.RoomMap.RememberHazard(owner,owner.CurrentOriginId,polygon,new CliffMapData(new(1,0),stamp));
            f.Rig.Engine.DeliverObservedObjectToApp(new(stamp,(uint)ObjectFamily.LightCube,(uint)ObjectType.Block_LIGHTCUBE1,
                (uint)(100+i),0,0,20,20,position,0,true));
        }
        f.Rig.Engine.DrainAppDelivery();
        cancel.Cancel();
        // Low-head scanning now owns queued native head/turn actions;
        // the offline fixture must pump their terminal cancellation.
        for(int i=0;i<50&&!pending.IsCompleted;i++){f.Rig.Tick();await Task.Delay(5);}
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(3));
        var report=result.GetProperty("report");
        Assert.Equal(2,report.GetProperty("newHazards").GetArrayLength());
        Assert.Equal(2,report.GetProperty("cubeIds").GetArrayLength());
        Assert.Equal(30,report.GetProperty("omitted").GetProperty("newHazards").GetInt32());
        Assert.Equal(30,report.GetProperty("omitted").GetProperty("cubeIds").GetInt32());
        Assert.Equal(32,owner.Engine.RoomMap.Hazards(owner).Length);
        Assert.InRange(Encoding.UTF8.GetByteCount(report.GetRawText()),1,CozmoBridge.ContextByteLimit);
    }

    [Fact]
    public async Task ContextLimitCountsOmittedEventsAndCursorCanResume()
    {
        using var f=new Fixture();
        using var bridge=new CozmoBridge(f.Rig.Robot,64,["notice"]);
        await using var client=new Client(bridge);await client.Initialize();
        for(int i=0;i<10;i++)bridge.ReportLinkRecovery("notice","notice "+i);
        var first=Data(await client.Tool("get_context",new {limit=2}));
        Assert.Equal(2,first.GetProperty("events").GetArrayLength());
        Assert.Equal(8,first.GetProperty("omitted").GetProperty("events").GetInt32());
        Assert.True(first.GetProperty("hasMoreEvents").GetBoolean());
        var next=Data(await client.Tool("get_context",new {limit=2,since=first.GetProperty("cursor").GetInt64()}));
        Assert.Equal(2,next.GetProperty("events").GetArrayLength());
        Assert.Equal(6,next.GetProperty("omitted").GetProperty("events").GetInt32());
        Assert.InRange(Encoding.UTF8.GetByteCount(next.GetRawText()),1,CozmoBridge.ContextByteLimit);
    }

    [Fact]
    public async Task ReadEventsLimitsMatchingInputsBeforeCollapsingAndContinuesWithoutSkipping()
    {
        using var rig = new M4ControlTests.Rig();
        using var bridge = new CozmoBridge(rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        for (uint i = 1; i <= 105; i++)
        {
            Append(bridge, "face-seen", JsonSerializer.SerializeToElement(new { observation = i }), i);
            Append(bridge, "behavior-changed", JsonSerializer.SerializeToElement(new { transition = i }));
        }
        var first = Data(await client.Tool("read_events", new { types = new[] { "face-seen", "behavior-changed" },
            excludeTypes = new[] { "behavior-changed" } }));
        Assert.Empty(first.GetProperty("events").EnumerateArray());
        var summary = Assert.Single(first.GetProperty("sightings").EnumerateArray());
        Assert.Equal(100, summary.GetProperty("count").GetInt32());
        Assert.Equal(1u, summary.GetProperty("firstRobotTimestamp").GetUInt32());
        Assert.Equal(100u, summary.GetProperty("lastRobotTimestamp").GetUInt32());
        Assert.Equal(100u, summary.GetProperty("lastPayload").GetProperty("observation").GetUInt32());
        Assert.Equal(200, first.GetProperty("cursor").GetInt64());

        var tail = Data(await client.Tool("read_events", new { since = 200, types = new[] { "face-seen" }, detail = "full" }));
        Assert.Equal(5, tail.GetProperty("events").GetArrayLength());
        Assert.Equal(101u, tail.GetProperty("events")[0].GetProperty("robotTimestamp").GetUInt32());
        Assert.Equal(210, tail.GetProperty("cursor").GetInt64());
        Assert.False(tail.TryGetProperty("sightings", out _));

        var full = Data(await client.Tool("read_events", new { detail = "full", limit = 1024 }));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(bridge.ReadEvents().GetRawText()), JsonNode.Parse(full.GetRawText())));
    }

    [Fact]
    public async Task CompactReadGroupsOnlyRepeatedRecognitionsOfTheSameIdentity()
    {
        using var rig = new M4ControlTests.Rig();
        using var bridge = new CozmoBridge(rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        void See(int id, string name, uint stamp) =>
            Append(bridge, "face-recognised", JsonSerializer.SerializeToElement(new { faceId = id, name, stamp }), stamp);

        See(1, "Jim", 10);
        See(1, "Jim", 20);
        See(2, "Jim", 30);
        See(2, "Jim", 40);
        See(1, "James", 50);
        See(1, "James", 60);
        See(1, "Jim", 70);
        See(1, "Jim", 80);
        foreach (string type in new[] { "face-id-changed", "face-lost", "face-enrollment-completed", "face-renamed", "face-erased" })
            Append(bridge, type, JsonSerializer.SerializeToElement(new { faceId = 1 }));

        var reply = Data(await client.Tool("read_events", new { }));
        Assert.Equal(new long[] { 1, 3, 5, 7, 9, 10, 11, 12, 13 },
            reply.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("cursor").GetInt64()));
        var rows = reply.GetProperty("sightings").EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        Check(rows[0], 1, "Jim", 2, 20, 80);
        Check(rows[1], 2, "Jim", 1, 40, 40);
        Check(rows[2], 1, "James", 1, 60, 60);

        static void Check(JsonElement row, int id, string name, int count, uint first, uint last)
        {
            Assert.Equal("face-recognised", row.GetProperty("type").GetString());
            Assert.Equal(id, row.GetProperty("faceId").GetInt32());
            Assert.Equal(name, row.GetProperty("name").GetString());
            Assert.Equal(count, row.GetProperty("count").GetInt32());
            Assert.Equal(first, row.GetProperty("firstRobotTimestamp").GetUInt32());
            Assert.Equal(last, row.GetProperty("lastRobotTimestamp").GetUInt32());
            Assert.Equal(last, row.GetProperty("lastPayload").GetProperty("stamp").GetUInt32());
        }
    }

    [Fact]
    public async Task FilteredWaitOnlyWakesForMatchingEventsAndRespectsItsCursor()
    {
        using var rig = new M4ControlTests.Rig();
        using var bridge = new CozmoBridge(rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int request = await client.Send("tools/call", new
        {
            name = "read_events", arguments = new { types = new[] { "action-completed" }, waitMs = 5000 },
        });
        Append(bridge, "face-seen", JsonSerializer.SerializeToElement(new { faceId = 7 }));
        await client.Request("ping", new { });
        Append(bridge, "action-completed", JsonSerializer.SerializeToElement(new { completion = new { tag = 1 } }));
        var page = Data(await client.Receive(request));
        Assert.Equal("action-completed", Assert.Single(page.GetProperty("events").EnumerateArray()).GetProperty("type").GetString());
        Assert.Equal(2, page.GetProperty("cursor").GetInt64());
    }

    [Fact]
    public async Task PutDownWaitsForItsOwnCompletionAndKeepsItInAnOversizedWindow()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int call = await client.Send("tools/call", new { name = "put-down", arguments = new { } });
        uint tag = f.Robot.ActionList.GetCurrentAction()!.Tag;
        var rawCompletionTags = new List<uint>();
        var publicCompletionTags = new List<uint>();
        f.Rig.Engine.ActionCompleted += report => publicCompletionTags.Add(report.Tag);
        f.Rig.Engine.EngineToGameMessage += (kind, body) =>
        {
            if (kind == 0x5A) rawCompletionTags.Add(new CladReader(body.ToArray()).U32());
        };
        Append(bridge, "face-recognised", JsonSerializer.SerializeToElement(new { faceId = 0, name = "Jim" }));
        Append(bridge, "face-recognised", JsonSerializer.SerializeToElement(new { faceId = 0, name = "Jim" }));
        for (int i = 1; i <= 40; i++)
            Append(bridge, "face-recognised", JsonSerializer.SerializeToElement(new { faceId = i, name = $"Name {i}", points = new string('x', 1200) }));
        f.Rig.Tick();
        var result = await client.Receive(call);
        Assert.True(WireBytes(result) < 20000, WireBytes(result).ToString());
        var action = Data(result);
        Assert.True(action.GetProperty("admitted").GetBoolean());
        Assert.False(action.GetProperty("ownerRetired").GetBoolean());
        Assert.Equal("Native placement action ended", action.GetProperty("detail").GetString());
        Assert.Equal(0x03000011u, action.GetProperty("engineResult").GetUInt32());
        var during = action.GetProperty("during");
        Assert.Contains(during.GetProperty("events").EnumerateArray(),
            e => e.GetProperty("type").GetString() == "action-completed" &&
                e.GetProperty("payload").GetProperty("completion").GetProperty("tag").GetUInt32() == tag);
        var continuation = during.GetProperty("continuation");
        Assert.DoesNotContain(continuation.GetProperty("excludeTypes").EnumerateArray(),
            type => type.GetString() == "face-recognised");
        var sighting = Assert.Single(during.GetProperty("sightings").EnumerateArray());
        Assert.Equal(1, sighting.GetProperty("count").GetInt32());
        var later = Data(await client.Tool("read_events", new { since = continuation.GetProperty("since"),
            excludeTypes = continuation.GetProperty("excludeTypes"), detail = "full" }));
        Assert.Contains(later.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "face-recognised" &&
            e.GetProperty("payload").GetProperty("faceId").GetInt32() == 40);
        Assert.Single(rawCompletionTags, completionTag => completionTag == tag);
        Assert.Single(publicCompletionTags, completionTag => completionTag == tag);
    }

    [Fact]
    public async Task SentAndAbortedNamesSurviveABridgeAttachingAfterClipSelection()
    {
        using var f = new Fixture(preloadAnimations: true, pumpAnimations: true, sourceNvEmpty: true);
        var animations = f.Rig.Robot.Animations;
        var clip = animations.Library!.GetClip("anim_reacttocliff_pickup_03");
        var ticket = animations.PlayTracked(clip)!;
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();

        int mark = f.Rig.Mark();
        for (int i = 0; i < 20 && !f.Rig.SentSince(mark).OfType<StartOfAnimation>().Any(); i++) f.Rig.Tick();
        Assert.Contains(f.Rig.SentSince(mark).OfType<StartOfAnimation>(), start => start.AnimId == ticket.Tag);
        f.Rig.Data(new AnimationStarted { AnimId = ticket.Tag });
        f.Rig.Tick();
        animations.Stop();
        f.Rig.Engine.DrainAppDelivery();

        var events = Data(await client.Tool("read_events", new { types = new[] { "animation-started", "animation-aborted" } }))
            .GetProperty("events").EnumerateArray().ToArray();
        foreach (string type in new[] { "animation-started", "animation-aborted" })
        {
            var item = Assert.Single(events, e => e.GetProperty("type").GetString() == type);
            Assert.Equal(ticket.Tag, item.GetProperty("payload").GetProperty("tag").GetByte());
            Assert.Equal(clip.Name, item.GetProperty("payload").GetProperty("name").GetString());
        }
    }

    private static JsonElement Data(JsonElement reply) => reply.GetProperty("result").GetProperty("structuredContent");
    private static int WireBytes(JsonElement reply) => Encoding.UTF8.GetByteCount(reply.GetRawText());

    // Recorded event tapes start where the engine's typed reports have already
    // become MCP feed entries. Feed replay exercises presentation, not synthesis.
    private static readonly MethodInfo AppendFeed = typeof(CozmoBridge).GetMethod("Append", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly FieldInfo FeedGate = typeof(CozmoBridge).GetField("eventGate", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static void Append(CozmoBridge bridge, string type, JsonElement payload, uint? timestamp = null)
    {
        lock (FeedGate.GetValue(bridge)!)
            AppendFeed.Invoke(bridge, [type, timestamp, payload, false, null, null, null]);
    }

    [Fact]
    public void CompactDuringPairsAnimationEndsAndAbortsWithoutLosingUnmatchedEvents()
    {
        using var rig = new M4ControlTests.Rig();
        using var bridge = new CozmoBridge(rig.Robot);
        void Animation(string type, byte tag, string name) =>
            Append(bridge, type, JsonSerializer.SerializeToElement(new { tag, name }));

        Animation("animation-ended", 9, "older");
        Animation("animation-started", 5, "first");
        Animation("animation-started", 6, "second");
        Animation("animation-aborted", 6, "second");
        Animation("animation-ended", 5, "first");
        Animation("animation-started", 5, "still playing");
        var result = new JsonObject();
        AttachDuring.Invoke(bridge, [result, 0L, false, null]);
        var during = JsonSerializer.SerializeToElement(result).GetProperty("during");
        var summaries = during.GetProperty("animations").EnumerateArray().ToArray();
        Assert.Equal(new[] { "first", "second" }, summaries.Select(a => a.GetProperty("name").GetString()));
        Assert.Equal(new[] { "ended", "aborted" }, summaries.Select(a => a.GetProperty("result").GetString()));
        Assert.Equal(new long[] { 1, 6 }, during.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("cursor").GetInt64()));

        AttachDuring.Invoke(bridge, [result, 0L, true, null]);
        var full = JsonSerializer.SerializeToElement(result).GetProperty("during");
        Assert.Equal(6, full.GetProperty("events").GetArrayLength());
        Assert.False(full.TryGetProperty("animations", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturedEnrollmentCallKeepsRecognitionsAndFitsTheCompactReply(bool full)
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_REACTION_LOCK_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var messages = File.ReadLines(Path.Combine(bundle, "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(row => row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 11)
            .Take(2).ToArray();
        var request = messages.Single(row => row.GetProperty("kind").GetString() == "mcp-input").GetProperty("params");
        var response = messages.Single(row => row.GetProperty("kind").GetString() == "mcp-output")
            .GetProperty("result").GetProperty("structuredContent");
        var captured = response.GetProperty("during").GetProperty("events").EnumerateArray().ToArray();
        var terminal = response.GetProperty("report");
        var arguments = JsonNode.Parse(request.GetProperty("arguments").GetRawText())!.AsObject();
        if (full) arguments["duringDetail"] = "full";
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int id = await client.Send("tools/call", new { name = request.GetProperty("name").GetString(), arguments });
        foreach (var e in captured)
            Append(bridge, e.GetProperty("type").GetString()!, e.GetProperty("payload"),
                e.GetProperty("robotTimestamp") is { ValueKind: JsonValueKind.Number } stamp ? stamp.GetUInt32() : null);
        f.Robot.PublishEnrollmentResult(terminal.GetProperty("result").GetByte(), terminal.GetProperty("id").GetInt32(),
            terminal.GetProperty("name").GetString()!);
        f.Rig.Engine.DrainAppDelivery();
        var reply = await client.Receive(id);
        var during = Data(reply).GetProperty("during");
        var all = during.GetProperty("events").EnumerateArray().ToList();
        if (full)
        {
            Assert.Equal(19750,during.GetProperty("budgetBytes").GetInt32());
            var groups=during.GetProperty("sightings").EnumerateArray().ToArray();output.WriteLine("SIGHT "+during.GetProperty("sightings").GetRawText());
            Assert.Equal(captured.Length,all.Count+groups.Sum(g=>g.GetProperty("count").GetInt32())+during.GetProperty("omittedCount").GetInt32());
            if(!during.GetProperty("budgetExceeded").GetBoolean())Assert.True(WireBytes(reply)<20000,WireBytes(reply).ToString());
            Assert.Single(all,e=>e.GetProperty("type").GetString()=="face-recognised");
        }
        else
        {
            int size = WireBytes(reply);
            Assert.True(size < 20000, size.ToString());
            Assert.False(during.TryGetProperty("continuation", out _));
            var text = JsonSerializer.Deserialize<JsonElement>(reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
            var textWindow = text.GetProperty("during");
            Assert.True(textWindow.GetProperty("detailsInStructuredContent").GetBoolean());
            Assert.Equal(during.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString()!.StartsWith("face-", StringComparison.Ordinal))
                    .Select(e => e.GetRawText()),
                textWindow.GetProperty("events").EnumerateArray().Select(e => e.GetRawText()));
            Assert.Equal(Data(reply).GetProperty("report").GetRawText(), text.GetProperty("report").GetRawText());
            var groups = during.GetProperty("sightings").EnumerateArray().ToArray();
            Assert.Equal(185, Assert.Single(groups, e => e.GetProperty("type").GetString() == "face-seen").GetProperty("count").GetInt32());
            var repeats = Assert.Single(groups, e => e.GetProperty("type").GetString() == "face-recognised");
            Assert.Equal(1, repeats.GetProperty("faceId").GetInt32());
            Assert.Equal("Jim", repeats.GetProperty("name").GetString());
            Assert.Equal(70, repeats.GetProperty("count").GetInt32());
            Assert.Equal(100595u, repeats.GetProperty("firstRobotTimestamp").GetUInt32());
            Assert.Equal(113485u, repeats.GetProperty("lastRobotTimestamp").GetUInt32());
            Assert.Equal(113485u, repeats.GetProperty("lastPayload").GetProperty("timestamp").GetUInt32());
            var paired = during.GetProperty("animations").EnumerateArray().SelectMany(a =>
                new[] { a.GetProperty("startCursor").GetInt64(), a.GetProperty("endCursor").GetInt64() }).ToHashSet();
            Assert.Equal(captured.Where((e, i) => !paired.Contains(i + 1) && !MayCollapse(e.GetProperty("type").GetString()))
                    .Select(e => (e.GetProperty("type").GetString(), e.GetProperty("payload").GetRawText())),
                all.Where(e => !MayCollapse(e.GetProperty("type").GetString()))
                    .Select(e => (e.GetProperty("type").GetString(), e.GetProperty("payload").GetRawText())));
            output.WriteLine($"Captured enrollment compact response {size} bytes, without a continuation.");
        }

        var expected = captured.Where(e => e.GetProperty("type").GetString() == "face-recognised").ToArray();
        var recognitions = all.Where(e => e.GetProperty("type").GetString() == "face-recognised").ToArray();
        Assert.Single(recognitions);
        Assert.Equal(expected[..1].Select(e => e.GetProperty("payload").GetRawText()),
            recognitions.Select(e => e.GetProperty("payload").GetRawText()));
    }

    [Fact]
    public async Task GoHomeDetailGroupsHundredsOfSightingsByObjectAndPreservesReaction()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions
        {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.McpDefaults
        });
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);await client.Initialize();
        int call=await client.Send("tools/call",new {name="go-home",arguments=new {detail=true}});
        // go-home raises the lift to look (robot session 2026-12-19): run the motors until the search starts.
        for(int i=0;i<100&&!f.Rig.Log.Any(l=>l.Contains("one look round for the charger"));i++){f.Motors();await Task.Delay(10);}
        Assert.Contains(f.Rig.Log,l=>l.Contains("one look round for the charger"));
        var reaction=JsonSerializer.SerializeToElement(new {oldTrigger=22,newTrigger=4,behavior="ReactToCliff",detail="preserve me"});
        var landmarks=Enumerable.Range(0,25).Select(i=>new {x=i*1.25,y=i*2.5}).ToArray();
        long before=bridge.CurrentEventCursor();
        for(int i=0;i<400;i++)
        {
            Append(bridge,"face-seen",JsonSerializer.SerializeToElement(new {faceId=i%2+1,timestamp=i,landmarks}),(uint)i);
            Append(bridge,"charger-seen",JsonSerializer.SerializeToElement(new {objectId=42,timestamp=i,landmarks}),(uint)i);
            if(i==200)Append(bridge,"reaction-changed",reaction,200);
        }
        var runner=f.Robot.ActionList.GetCurrentAction()!;
        Assert.NotNull(runner);f.Robot.ActionList.Cancel(runner.Tag);f.Rig.Tick();
        // docs/go-home-plan.md step 3: one look all the way round (eight 1.1 s still looks); cancel each turn until he reports lost.
        for(int i=0;i<6000&&!f.Rig.Log.Any(l=>l.Contains("looked all the way round once"));i++)
        {
            if(f.Robot.ActionList.GetCurrentAction() is { } next)f.Robot.ActionList.Cancel(next.Tag);
            f.Rig.Tick();await Task.Delay(5);
        }
        var reply=await client.Receive(call);var during=Data(reply).GetProperty("during");
        Assert.True(WireBytes(reply)<20000,WireBytes(reply).ToString());
        Assert.False(during.GetProperty("budgetExceeded").GetBoolean());
        var groups=during.GetProperty("sightings").EnumerateArray().ToArray();
        // The one-look go-home (docs/go-home-plan.md step 3) leaves more required events in the window, so the older
        // face groups may be left out under the reply budget; what is left out is counted, never silently dropped.
        Assert.InRange(groups.Length,1,3);
        var faces=groups.Where(g=>g.GetProperty("type").GetString()=="face-seen").ToArray();
        Assert.All(faces,g=>Assert.Equal(200,g.GetProperty("count").GetInt32()));
        Assert.True(groups.Sum(g=>g.GetProperty("count").GetInt32())+during.GetProperty("omittedCount").GetInt32()>=800);
        var charger=Assert.Single(groups,g=>g.GetProperty("type").GetString()=="charger-seen");
        Assert.Equal(42u,charger.GetProperty("objectId").GetUInt32());
        Assert.Equal(400,charger.GetProperty("count").GetInt32());
        Assert.Equal(0u,charger.GetProperty("firstRobotTimestamp").GetUInt32());
        Assert.Equal(399u,charger.GetProperty("lastRobotTimestamp").GetUInt32());
        Assert.Equal(399,charger.GetProperty("lastPayload").GetProperty("timestamp").GetInt32());
        var kept=Assert.Single(during.GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="reaction-changed");
        Assert.Equal(reaction.GetRawText(),kept.GetProperty("payload").GetRawText());
        var raw=await bridge.ReadEventPageAsync(before,0,1024,new[]{"face-seen","charger-seen"},null,true);
        Assert.Equal(800,raw.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public void DetailedBudgetCountsOmittedRawSightingsAndKeepsLateFailuresAndSafety()
    {
        using var rig=new M4ControlTests.Rig();using var bridge=new CozmoBridge(rig.Robot);
        for(int i=0;i<80;i++)for(int repeat=0;repeat<2;repeat++)
            Append(bridge,"cube-seen",JsonSerializer.SerializeToElement(new {objectId=i,landmarks=new string('x',900)}));
        var cliff=JsonSerializer.SerializeToElement(new {sensors=3,timestamp=123});
        var failure=JsonSerializer.SerializeToElement(new {completion=new {tag=17,result=0x03000013u}});
        Append(bridge,"cliff-detected",cliff);Append(bridge,"action-completed",failure);
        var action=new JsonObject();AttachDuring.Invoke(bridge,[action,0L,true,17u]);
        var data=JsonSerializer.SerializeToElement(action);var during=data.GetProperty("during");
        int omitted=during.GetProperty("omittedCount").GetInt32();Assert.True(omitted>0);
        Assert.Equal(160,omitted+during.GetProperty("sightings").EnumerateArray().Sum(g=>g.GetProperty("count").GetInt32()));
        Assert.False(during.GetProperty("budgetExceeded").GetBoolean());
        var events=during.GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(new[]{cliff.GetRawText(),failure.GetRawText()},events.Select(e=>e.GetProperty("payload").GetRawText()));
        Assert.Equal(0L,during.GetProperty("continuation").GetProperty("since").GetInt64());
        Assert.Equal(162L,during.GetProperty("continuation").GetProperty("through").GetInt64());
        Assert.True(WireBytes(JsonSerializer.SerializeToElement(ToolResult.Invoke(null,[data,false])))<20000);
    }

    [Fact]
    public void DetailedBudgetExplicitlyReportsMandatoryOverflowWithoutLosingEvidence()
    {
        using var rig=new M4ControlTests.Rig();using var bridge=new CozmoBridge(rig.Robot);
        var failures=Enumerable.Range(0,30).Select(i=>JsonSerializer.SerializeToElement(new
        {completion=new {tag=i,result=0x03000013u},detail=new string('x',400)})).ToArray();
        foreach(var failure in failures)Append(bridge,"action-completed",failure);
        Append(bridge,"face-seen",JsonSerializer.SerializeToElement(new {faceId=7}));
        var action=new JsonObject();AttachDuring.Invoke(bridge,[action,0L,true,null]);
        var during=JsonSerializer.SerializeToElement(action).GetProperty("during");
        Assert.True(during.GetProperty("budgetExceeded").GetBoolean());
        Assert.Equal(1,during.GetProperty("omittedCount").GetInt32());
        Assert.Equal(failures.Select(f=>f.GetRawText()),during.GetProperty("events").EnumerateArray().Select(e=>e.GetProperty("payload").GetRawText()));
    }

    [Theory]
    [InlineData("COZMO_CHARGER_SLEEP_BUNDLE")]
    [InlineData("COZMO_REACTION_LOCK_BUNDLE")]
    public async Task SessionEventTapesPassThroughTheMcpClientWithoutDroppingNonSightings(string variable)
    {
        string? bundle = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(bundle)) return;
        using var rig = new M4ControlTests.Rig();
        var calls = new Dictionary<int, (string Name, JsonElement Args)>();
        int pages = 0, maxWire = 0, maxActionWire = 0, continuationPages = 0;
        foreach (string line in File.ReadLines(Path.Combine(bundle, "events.jsonl")))
        {
            using var source = JsonDocument.Parse(line);
            var row = source.RootElement;
            string? kind = row.GetProperty("kind").GetString();
            if (!row.TryGetProperty("id", out var requestId) || !requestId.TryGetInt32(out int id)) continue;
            if (kind == "mcp-input" && row.GetProperty("method").GetString() == "tools/call")
            {
                var call = row.GetProperty("params");
                calls[id] = (call.GetProperty("name").GetString()!, call.GetProperty("arguments").Clone());
                continue;
            }
            if (kind != "mcp-output" || !calls.TryGetValue(id, out var request) ||
                !row.TryGetProperty("result", out var result) || !result.TryGetProperty("structuredContent", out var response)) continue;
            var captured = request.Name == "read_events" ? response :
                response.TryGetProperty("during", out var during) ? during : default;
            if (captured.ValueKind != JsonValueKind.Object || !captured.TryGetProperty("events", out var original)) continue;
            var tape = original.EnumerateArray().ToArray();
            using var bridge = new CozmoBridge(rig.Robot);
            await using var client = new Client(bridge);
            await client.Initialize();
            foreach (var e in tape)
                Append(bridge, e.GetProperty("type").GetString()!, e.GetProperty("payload"),
                    e.GetProperty("robotTimestamp") is { ValueKind: JsonValueKind.Number } ts ? ts.GetUInt32() : null);
            if (request.Name != "read_events")
            {
                var action = JsonNode.Parse(response.GetRawText())!.AsObject();
                action.Remove("during");
                AttachDuring.Invoke(bridge, [action, 0L, false, null]);
                object wire = ToolResult.Invoke(null, [JsonSerializer.SerializeToElement(action), result.GetProperty("isError").GetBoolean()])!;
                int size = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result = wire }).Length;
                maxActionWire = Math.Max(maxActionWire, size);
                Assert.True(size < 20000, $"{request.Name} #{id}: action reply was {size} bytes");
            }
            long since = 0;
            var delivered = new List<JsonElement>();
            while (true)
            {
                var reply = await client.Tool("read_events", new { since });
                maxWire = Math.Max(maxWire, WireBytes(reply));
                Assert.True(WireBytes(reply) < 20000, $"{request.Name} #{id}: {WireBytes(reply)} bytes");
                var page = Data(reply);
                delivered.AddRange(page.GetProperty("events").EnumerateArray().Select(e => e.Clone()));
                long next = page.GetProperty("cursor").GetInt64();
                if (next == tape.Length) break;
                Assert.True(since < next);
                since = next;
                continuationPages++;
            }
            var originals = tape.Where(e => !MayCollapse(e.GetProperty("type").GetString())).ToArray();
            var actual = delivered.Where(e => !MayCollapse(e.GetProperty("type").GetString())).ToArray();
            Assert.Equal(originals.Select(e => e.GetProperty("payload").GetRawText()), actual.Select(e => e.GetProperty("payload").GetRawText()));
            AssertRequiredRecognitions(tape, delivered);
            pages++;
        }
        Assert.True(pages > 0);
        Assert.True(continuationPages > 0);
        output.WriteLine($"{pages} recorded tool windows, {continuationPages} continuation pages, largest read reply {maxWire} bytes, largest action reply {maxActionWire} bytes.");
    }

    private static readonly MethodInfo AttachDuring = typeof(CozmoBridge).GetMethod("AttachDuring", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo ToolResult = typeof(CozmoMcpServer).GetMethod("ToolResult", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static void AssertRequiredRecognitions(JsonElement[] tape, List<JsonElement> delivered)
    {
        var visible = delivered.ToDictionary(e => e.GetProperty("cursor").GetInt64());
        var previous = new Dictionary<int, string>();
        for (int i = 0; i < tape.Length; i++)
        {
            var item = tape[i];
            if (item.GetProperty("type").GetString() != "face-recognised") continue;
            var payload = item.GetProperty("payload");
            int id = payload.GetProperty("faceId").GetInt32();
            string name = payload.GetProperty("name").GetString()!;
            if (previous.GetValueOrDefault(id) != name)
                Assert.Equal(payload.GetRawText(), visible[i + 1].GetProperty("payload").GetRawText());
            previous[id] = name;
        }
    }

    private static bool MayCollapse(string? type) =>
        type is "face-seen" or "cube-seen" or "charger-seen" or "robot-state" or "face-recognised";
}
