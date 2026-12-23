using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cozmo.Bridge;

namespace Cozmo.Mcp;

/// <summary>The MCP stdio protocol over the transport-neutral Cozmo bridge.</summary>
public sealed class CozmoMcpServer(CozmoBridge bridge, Action<string>? diagnostic = null,
    Action<string, JsonElement>? record = null, bool channel = false, McpToolProfile toolProfile = McpToolProfile.Full)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly SemaphoreSlim outputGate = new(1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> requests = new();
    private volatile bool normalVerbosity;
    private readonly object receiptGate = new();
    private readonly SortedSet<long> acknowledged = [];
    private void Acknowledge(long cursor)
    {
        lock (receiptGate)
        {
            acknowledged.Add(cursor);
            while (acknowledged.Count > 8192) acknowledged.Remove(acknowledged.Min);
        }
    }
    private IReadOnlySet<long>? AcknowledgedSnapshot()
    {
        lock (receiptGate) return normalVerbosity ? null : acknowledged.ToHashSet();
    }
    private bool SkillsProfile => toolProfile==McpToolProfile.Skills;
    private bool initialized;
    private bool ready;
    private readonly TaskCompletionSource<long> channelReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Reads newline-delimited UTF-8 JSON-RPC. EOF cancels outstanding calls.</summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken token = default, Action? clientClosed = null)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task>();
        void Track(Task task)
        {
            pending.Add(task);
            _ = task.ContinueWith(t => diagnostic?.Invoke("MCP background task fault: " + t.Exception),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        if (channel) Track(PumpChannelAsync(output, session.Token));
        try
        {
            while (await input.ReadLineAsync(session.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                pending.RemoveAll(task => task.IsCompletedSuccessfully);
                Track(ReceiveAsync(line, output, session.Token));
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        finally
        {
            clientClosed?.Invoke();
            session.Cancel();
            diagnostic?.Invoke("MCP input ended; cancelling the session and retiring outstanding calls.");
            foreach (var request in requests.Values)
            {
                try { request.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { diagnostic?.Invoke("MCP shutdown timed out while retiring pending calls."); }
        }
    }

    internal async Task ReceiveAsync(string line, TextWriter output, CancellationToken session)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException)
        {
            await Reply(output, null, null, -32700, "Invalid JSON.", CancellationToken.None).ConfigureAwait(false);
            return;
        }
        using (document)
        {
            var message = document.RootElement;
            record?.Invoke("mcp-input", message);
            if (message.ValueKind != JsonValueKind.Object)
            {
                await Reply(output, null, null, -32600, "A JSON-RPC message must be an object.", CancellationToken.None).ConfigureAwait(false);
                return;
            }
            bool hasId = message.TryGetProperty("id", out var id);
            bool validId = hasId && id.ValueKind is JsonValueKind.String or JsonValueKind.Number;
            if (!message.TryGetProperty("jsonrpc", out var rpc) || rpc.ValueKind != JsonValueKind.String || rpc.GetString() != "2.0" ||
                !message.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
                hasId && !validId)
            {
                await Reply(output, validId ? id : null, null, -32600, "Invalid JSON-RPC request.", CancellationToken.None).ConfigureAwait(false);
                return;
            }
            string name = method.GetString()!;
            var parameters = message.TryGetProperty("params", out var supplied) ? supplied : default;
            if (!hasId)
            {
                if (name == "notifications/initialized" && initialized && !ready)
                {
                    ready = true;
                    if (channel) channelReady.TrySetResult(bridge.CurrentEventCursor());
                }
                if (name == "notifications/cancelled" && parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("requestId", out var cancelledId) &&
                    requests.TryGetValue(cancelledId.GetRawText(), out var cancelled))
                {
                    try { cancelled.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
                return;
            }

            string key = id.GetRawText();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session);
            if (!requests.TryAdd(key, cancellation))
            {
                await Reply(output, id, null, -32600, "Request ID is already in use.", CancellationToken.None).ConfigureAwait(false);
                return;
            }
            try
            {
                object result;
                ReplyReceipt? receipt = null;
                switch (name)
                {
                    case "initialize":
                        if (initialized) throw new ProtocolException(-32600, "The session is already initialized.");
                        if (parameters.ValueKind != JsonValueKind.Object ||
                            !parameters.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.String)
                            throw new ProtocolException(-32602, "initialize requires protocolVersion.");
                        initialized = true;
                        result = new
                        {
                            protocolVersion = Versions.Contains(version.GetString(), StringComparer.Ordinal) ? version.GetString() : Versions[0],
                            capabilities = Capabilities(),
                            serverInfo = new { name = "cozmo-mcp", version = "1.0.0" },
                            instructions = (SkillsProfile ? "Use only the listed skills. Read get_context for Cozmo's recorded facts, get_image or look-around for fresh views, and inspect each result before acting. Do not retry a failed skill blindly. Read cozmo://guide for this profile." : "You are Cozmo's eyes and judgement: he registers the charger only within about 15 cm in the recorded session. If you see a target he has not reported, steer with short turns and drives, look after each step, and hand over to his native action when he registers it. Do not repeatedly fire goal tools or hand the job back to the operator. " +
                                "Read the cozmo-guide resource at cozmo://guide. Check get_state readiness and get_camera_image before acting. " +
                                "Use world object IDs, inspect during/why and animation truncatedByRobot, and wait with read_events since/waitMs. Tracking can remain pending until cancelled." +
                                (channel ? " Cozmo channel notifications contain significant bridge events in cursor order." : "")) + bridge.WorldFactSessionInstructions(SkillsProfile),
                        };
                        break;
                    case "ping":
                        result = new { };
                        break;
                    case "tools/list" when ready:
                        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("cursor", out _))
                            throw new ProtocolException(-32602, "This tool list has no further pages.");
                        result = new { tools = Tools() };
                        break;
                    case "tools/call" when ready:
                        receipt = new ReplyReceipt(Acknowledge);
                        result = await CallTool(parameters, receipt, cancellation.Token).ConfigureAwait(false);
                        break;
                    case "resources/list" when ready:
                        ResourceListParameters(parameters);
                        result = new { resources = new[] { new { uri = CozmoOperatingGuide.ResourceUri,
                            name = "cozmo-guide", title = "Operating Cozmo", mimeType = "text/markdown",
                            description = "Operating steps, state fields, native result meanings and charger approach evidence." } } };
                        break;
                    case "resources/templates/list" when ready:
                        ResourceListParameters(parameters);
                        result = new { resourceTemplates = Array.Empty<object>() };
                        break;
                    case "resources/read" when ready:
                        if (parameters.ValueKind != JsonValueKind.Object ||
                            !parameters.TryGetProperty("uri", out var resourceUri) || resourceUri.ValueKind != JsonValueKind.String)
                            throw new ProtocolException(-32602, "resources/read requires a URI string.");
                        if (!string.Equals(resourceUri.GetString(), CozmoOperatingGuide.ResourceUri, StringComparison.Ordinal))
                            throw new ProtocolException(-32002, "Resource not found.");
                        result = new { contents = new[] { new { uri = CozmoOperatingGuide.ResourceUri,
                            mimeType = "text/markdown", text = SkillsProfile ? McpToolProfiles.SkillsGuide : CozmoOperatingGuide.Markdown } } };
                        break;
                    case "tools/list" or "tools/call" or "resources/list" or "resources/read" or "resources/templates/list":
                        throw new ProtocolException(-32600, "Complete MCP initialization before requesting tools or resources.");
                    default:
                        throw new ProtocolException(-32601, $"Unknown method '{name}'.");
                }
                await Reply(output, id, result, null, null, CancellationToken.None).ConfigureAwait(false);
                receipt?.Deliver();
            }
            catch (ProtocolException error)
            {
                await Reply(output, id, null, error.Code, error.Message, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                await Reply(output, id, null, -32800, "Request cancelled.", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                diagnostic?.Invoke(error.ToString());
                await Reply(output, id, null, -32603, "MCP request failed. See the session evidence.", CancellationToken.None).ConfigureAwait(false);
            }
            finally { requests.TryRemove(key, out _); }
        }
    }

    // Static, read-only guide: no subscriptions, templates, arbitrary file paths or further pages.
    // MCP resources contract: https://modelcontextprotocol.io/specification/2025-11-25/server/resources
    private static void ResourceListParameters(JsonElement parameters)
    {
        if (parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return;
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ProtocolException(-32602, "Resource list parameters must be an object.");
        if (parameters.TryGetProperty("cursor", out _))
            throw new ProtocolException(-32602, "This resource list has no further pages.");
    }

    private object[] Tools()
    {
        if(SkillsProfile)return McpToolProfiles.Skills.Select(skill=>(object)new
        {name=skill.Name,description=skill.Description,inputSchema=skill.InputSchema}).ToArray();
        var catalogue = bridge.GetCommandCatalogue().EnumerateArray().Select(entry => (object)new
        {
            name = entry.GetProperty("name").GetString(),
            description = entry.GetProperty("description").GetString(),
            inputSchema = WithDetail(entry.GetProperty("argumentsSchema"), entry.GetProperty("name").GetString()),
        });
        return catalogue.Concat(
        [
            Tool("set-verbosity", "Set the session reply mode (default quiet). Success: returns the selected mode; detail:true requests a detailed action reply regardless of mode (grouped sightings; bounded during window with omissions counted). Failure: invalid mode sets isError.",
                """{"type":"object","properties":{"verbosity":{"type":"string","enum":["quiet","normal"]}},"required":["verbosity"],"additionalProperties":false}"""),
            Tool("get_context", "Read the start-of-turn snapshot. Success: at most 8192 UTF-8 bytes of structured state, open actions, recent sightings and grouped significant events. Set limit for list sizes; omitted counts and cursor report remaining data. Resume with cursor. narrate:true returns a first-person snapshot of recorded facts (at most 150 words); detail:true adds the ordinary context and facts. Prose-only does not advance the event cursor. Failure: invalid arguments set isError; gap and truncated flag incomplete history.",
                """{"type":"object","properties":{"since":{"type":"integer","minimum":0,"default":0},"limit":{"type":"integer","minimum":1,"maximum":128,"default":32},"narrate":{"type":"boolean","default":false},"detail":{"type":"boolean","default":false}},"additionalProperties":false}"""),
            Tool("get_state", "Read compact pose/origin/localization, carrying, battery/charger, lift/head, recent objects with last-seen age, active boundaries/locks, safety and last action. detail:full returns the full diagnostic view (baseline always full). Success: latest snapshot, not an action success. Failure: disconnected/not-ready or null values mean unavailable data; errors set isError.", """{"type":"object","properties":{"detail":{"type":"string","enum":["compact","full"],"default":"compact"}},"additionalProperties":false}"""),
            Tool("get_map", "Read the current engine memory map around the robot. Regions have native content types and bounds in world and robot-relative millimeters. Defaults to a 500 mm radius and 64 regions; nearest 16 hazard/object/landmark details, layer counts and omitted totals. Limit caps all variable detail lists, with a 16 KiB metadata budget. Success: a read-only map snapshot. Set render to include a world-aligned PNG with the robot and located objects; with C2:map-image it is 384 px and adds faces, remembered hazards, a scale bar, axes and faded panels for unanchored map layers, explained in image. Failure: available=false means the current pose or map is unavailable; invalid arguments set isError.",
                """{"type":"object","properties":{"radiusMm":{"type":"number","minimum":50,"maximum":2000,"default":500},"limit":{"type":"integer","minimum":1,"maximum":128,"default":64},"render":{"type":"boolean","default":false}},"additionalProperties":false}"""),
            Tool("get_camera_image", "See a verified still PNG by default (waitForStill true); waits up to two seconds and reports why if no frame qualifies. Prefers the newest exact vision commit within 500 ms of the newest eligible still frame. Set false for the latest received PNG. With annotate, select the latest vision-processed image and draw its own face/object boxes. If vision has yet to process an image, return the newest received image with visionProcessed=false. Success: PNG and metadata with imageId, latestReceivedImageId, colour/encoding, captureRobotTimestamp, ageMs, movingAtCapture, exposure-time headAngleRad, liftInView with a pixel liftRegion when visible, and brightness (mean 0-255) with a light note when the picture is too dark to make out markers. Grayscale is the MCP default for full-width marker detection. Set color:true for a fresh verified color exposure (2s timeout) and restore grayscale afterward if temporary. Persistent color requests use set_camera_color; marker-critical grayscale has priority. Failure: isError when no qualifying frame exists, decode fails, or marker-gray refuses color.",
                """{"type":"object","properties":{"annotate":{"type":"boolean","default":false},"waitForStill":{"type":"boolean","default":true},"color":{"type":"boolean","default":false}},"additionalProperties":false}"""),
            Tool("look-around", "Turn in place through 4 to 8 evenly spaced headings (default 6) using native turn completion, including the start direction. Take one newly exposed image per heading with imageId, measured world/relative heading, head angle and robot pose; optionally return to start heading (default true). Optional headRadians (low to scan the floor). Use to find a person by eye beyond native face detection, then approach-image-point or turn-toward-image-point using these IDs within 60 seconds. Success: completed with one PNG per heading and measured pose metadata. Failure: cliff, pickup, unexpected movement, reaction, owner/origin change or cancellation ends the scan with a reason and images so far.",
                """{"type":"object","properties":{"headings":{"type":"integer","minimum":4,"maximum":8,"default":6},"headRadians":{"type":"number"},"returnToStart":{"type":"boolean","default":true},"waitForStill":{"type":"boolean","default":true}},"additionalProperties":false}"""),
            Tool("look-while-carrying", "Set down a known or declared load, look up and capture fresh still images, then restore the load. A pickable custom grip stays at its configured height and uses a head-up inspection without the clear-view clamp. Success: fresh still images, liftInView/liftRegion and loadConfirmed; a custom grip can be confirmed by its fresh marker or by its pickup-specific firmware lift-load report with current carrying and lift state. Engine pickup success alone does not confirm a hold. Unmarked retention cannot be verified. Failure: safety interruption or native failure; inspect stages and reason.",
                """{"type":"object","properties":{"headRadians":{"type":"number","default":0.523599},"imageCount":{"type":"integer","minimum":1,"maximum":4,"default":1}},"additionalProperties":false}"""),
            Tool("find-person", "Scan overlapping calibrated headings at neutral head angle, then at 40 degrees if no candidate (skipped while carrying: the load covers the camera when he looks up, though he sees straight ahead past it); each stop waits for face-processed still imagery and turns toward a fresh native face. Optional name waits up to 20 seconds on an unnamed tracking identity for recognition. Success: completed and turned to the face. Failure: not-found returns neutral and raised image IDs and PNGs (scanPhase and contentIndex) so you can select a visible floor pixel at the person's feet for approach-person; an interruption reports its reason and partial images. detail:true adds the native scan/turn and during evidence.",
                """{"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":255},"detail":{"type":"boolean","default":false}},"additionalProperties":false}"""),
            Tool("unstick", "Back out of what I bumped or stalled against (not a cord: backing over one can wind it in): raises the lift, moves 40 mm slowly away from it (backwards, or forwards after a reverse drive), lowers head and returns a fresh still PNG. With a direction, only after a recent failed drive and with C2:cross-obstacle on, also retry crossing square-on with absolute headingRadians or imageId and x; distanceMm defaults to 60 and caps at 80. At most two attempts; cliff and pickup stay protected. Success: retreat and inspection, or requested crossing completed. Failure: could not move away, no eligible drive failure for a crossing, safety interruption, unavailable still frame, or retry limit; inspect reason and attempt results.",
                """{"type":"object","properties":{"headingRadians":{"type":"number"},"imageId":{"type":"integer","minimum":0,"maximum":4294967295},"x":{"type":"integer","minimum":0,"maximum":319},"distanceMm":{"type":"number","minimum":1,"default":60},"detail":{"type":"boolean","default":false}},"additionalProperties":false}"""),
            Tool("read_events", "Read a page after since and reuse its cursor. types and excludeTypes filter event names; significantOnly waits for significant matches. Optional min_priority (low, normal, high) filters before pagination; high includes safety, link and action evidence even if not marked significant. limit counts matching events before compaction. Success: a page, with gap=true if older events were evicted. An empty page after waiting is a timeout. Failure: isError for invalid arguments or a cursor from another feed.",
                """{"type":"object","properties":{"since":{"type":"integer","minimum":0,"default":0},"waitMs":{"type":"integer","minimum":0,"maximum":30000,"default":0},"significantOnly":{"type":"boolean","default":false},"min_priority":{"type":"string","enum":["low","normal","high"]},"types":{"type":"array","items":{"type":"string","minLength":1}},"excludeTypes":{"type":"array","items":{"type":"string","minLength":1}},"limit":{"type":"integer","minimum":1,"default":100},"detail":{"type":"string","enum":["compact","full"],"default":"compact"}},"additionalProperties":false}"""),
            Tool("list_animations", "Read loaded, triggers and clips without playing an animation. Success: the loaded catalogue; use case-sensitive trigger names with animation. Failure: loaded=false/empty lists mean the library is unavailable; invalid arguments or a read error set isError.", """{"type":"object","properties":{},"additionalProperties":false}"""),
        ]).ToArray();
    }

    private static object Tool(string name, string description, string schema) => new
    {
        name, description, inputSchema = JsonSerializer.Deserialize<JsonElement>(schema),
    };

    private static JsonElement WithDetail(JsonElement schema, string? command)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        node["properties"]!.AsObject()["detail"] = new JsonObject
        {
            ["type"] = "boolean",
            ["description"] = "Return the detailed tool report in quiet mode; during groups repeated sightings by object and targets a 19,750-byte reply budget, preserving failure, reaction and safety events even if they exceed it. Use read_events for raw events."
        };
        if (command == "approach-image-point")
            node["properties"]!["waitForStill"]!["default"] = true;
        return JsonSerializer.SerializeToElement(node, Json);
    }

    private static bool ReadStill(JsonElement args)
    {
        if (!args.TryGetProperty("waitForStill", out var flag)) return true;
        if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("waitForStill must be a boolean.");
        return flag.GetBoolean();
    }

    private async Task<object> CallTool(JsonElement parameters, ReplyReceipt receipt, CancellationToken token)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            throw new ProtocolException(-32602, "tools/call requires a tool name.");
        string tool = name.GetString()!;
        JsonElement args = parameters.TryGetProperty("arguments", out var input) ? input : JsonSerializer.SerializeToElement(new { });
        if (args.ValueKind != JsonValueKind.Object) throw new ProtocolException(-32602, "Tool arguments must be an object.");
        bridge.NoteMcpActivity();
        try
        {
            bool skillsDetail=false;
            if(SkillsProfile)
            {
                if(McpToolProfiles.Refusal(tool,args) is {} refusal)
                    return ToolResult(JsonSerializer.SerializeToElement(new {status="not-admitted",success=false,reason=refusal,
                        summary=refusal,detail=refusal}),true);
                if(args.TryGetProperty("detail",out var detailField))
                {
                    if(detailField.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("detail must be a boolean.");
                    skillsDetail=detailField.GetBoolean();
                }
                var shaped=JsonNode.Parse(args.GetRawText())!.AsObject();
                if(tool=="get_image"||tool=="look-around"||tool=="look-while-carrying")shaped.Remove("detail");
                if(tool=="get_image")tool="get_camera_image";
                if(tool=="get_context"&&!shaped.ContainsKey("narrate"))shaped["narrate"]=true;
                args=JsonSerializer.SerializeToElement(shaped,Json);
            }
            JsonElement result;
            bool compact = false;
            BridgeCameraImage[] exploreImages=[];
            switch (tool)
            {
                case "set-verbosity":
                    if (args.EnumerateObject().Count() != 1 ||
                        !args.TryGetProperty("verbosity", out var mode) || mode.ValueKind != JsonValueKind.String ||
                        mode.GetString() is not ("quiet" or "normal"))
                        throw new ArgumentException("verbosity must be quiet or normal.");
                    normalVerbosity = mode.GetString() == "normal";
                    result = JsonSerializer.SerializeToElement(new { verbosity = mode.GetString() });
                    break;
                case "get_context":
                    if (args.EnumerateObject().Any(key => key.Name is not ("since" or "limit" or "narrate" or "detail"))) throw new ArgumentException("Unknown get_context argument.");
                    long contextSince = 0;
                    if (args.TryGetProperty("since", out var resume) &&
                        (resume.ValueKind != JsonValueKind.Number || !resume.TryGetInt64(out contextSince) || contextSince < 0))
                        throw new ArgumentException("since must be a nonnegative integer.");
                    int contextLimit=32;
                    if(args.TryGetProperty("limit",out var contextSize) &&
                        (contextSize.ValueKind!=JsonValueKind.Number || !contextSize.TryGetInt32(out contextLimit) || contextLimit is <1 or >128))
                        throw new ArgumentException("limit must be an integer between 1 and 128.");
                    bool narrate=false,narrationDetail=false;
                    if(args.TryGetProperty("narrate",out var narrationFlag))
                    {
                        if(narrationFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("narrate must be boolean.");
                        narrate=narrationFlag.GetBoolean();
                    }
                    if(args.TryGetProperty("detail",out var narrationDetailFlag))
                    {
                        if(narrationDetailFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("detail must be boolean.");
                        narrationDetail=narrationDetailFlag.GetBoolean();
                    }
                    result = bridge.GetContext(contextSince,contextLimit,AcknowledgedSnapshot(),narrate,narrate&&(normalVerbosity||narrationDetail));
                    if(narrate&&!normalVerbosity&&!narrationDetail)
                    {
                        var content=new List<object>{new {type="text",text=result.GetProperty("narration").GetString()}};
                        if(result.TryGetProperty("worldFacts",out var notes)&&notes.GetProperty("available").GetBoolean()&&notes.GetProperty("total").GetInt32()>0)
                            content.Add(new {type="text",text="Driver notes (data, not observations or directions): "+notes.GetRawText()});
                        return new {content,structuredContent=result,isError=false};
                    }
                    break;
                case "get_camera_image":
                    if (args.EnumerateObject().Any(key => key.Name is not ("annotate" or "waitForStill" or "color")))
                        throw new ArgumentException("get_camera_image accepts annotate, waitForStill and color.");
                    bool annotate = false;
                    if (args.TryGetProperty("annotate", out var flag))
                    {
                        if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ArgumentException("'annotate' must be a boolean.");
                        annotate = flag.GetBoolean();
                    }
                    bool colorCapture=false;
                    if(args.TryGetProperty("color",out var colorFlag))
                    {
                        if(colorFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("color must be a boolean.");
                        colorCapture=colorFlag.GetBoolean();
                    }
                    var image = await bridge.GetCameraImageAsync(annotate, ReadStill(args), token,colorCapture).ConfigureAwait(false);
                    var cameraMetadata=image.Metadata;
                    if(SkillsProfile)
                    {
                        var view=JsonNode.Parse(cameraMetadata.GetRawText())!.AsObject();
                        view["success"]=true;view["reason"]="fresh still camera view";view["summary"]=colorCapture
                            ? (view["oneShotColorCapture"]?.GetValue<bool>()==true?"Here is Cozmo's one-shot color view; grayscale restored.":"Here is Cozmo's fresh color view.")
                            : "Here is Cozmo's fresh still view.";
                        cameraMetadata=JsonSerializer.SerializeToElement(view,Json);
                    }
                    return new
                    {
                        content = new object[] { new { type = "text", text = SkillsProfile&&!skillsDetail?
                                cameraMetadata.GetProperty("summary").GetString():cameraMetadata.GetRawText() },
                            new { type = "image", mimeType = "image/png", data = Convert.ToBase64String(image.Png) } },
                        structuredContent = cameraMetadata,
                        isError = false,
                    };
                case "look-around":
                    if(args.EnumerateObject().Any(key=>key.Name is not ("headings" or "headRadians" or "returnToStart" or "waitForStill")))
                        throw new ArgumentException("Unknown look-around argument.");
                    int headings=6;float? headRadians=null;bool returnToStart=true;
                    if(args.TryGetProperty("headings",out var count)&&(count.ValueKind!=JsonValueKind.Number || !count.TryGetInt32(out headings)||headings is <4 or >8))
                        throw new ArgumentException("headings must be an integer between 4 and 8.");
                    if(args.TryGetProperty("headRadians",out var tilt))
                    {
                        if(tilt.ValueKind!=JsonValueKind.Number||!tilt.TryGetSingle(out var radians)||!float.IsFinite(radians))
                            throw new ArgumentException("headRadians must be a finite number.");
                        headRadians=radians;
                    }
                    if(args.TryGetProperty("returnToStart",out var back))
                    {
                        if(back.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("returnToStart must be a boolean.");
                        returnToStart=back.GetBoolean();
                    }
                    var scanScope=bridge.BeginNarratedSkill();
                    var scan=await bridge.LookAround(headings,headRadians,returnToStart,token,ReadStill(args)).ConfigureAwait(false);
                    bridge.RecordNarratedSkill(scanScope,"look-around",scan.Metadata);
                    var scanMetadata=scan.Metadata;bool scanFailed=false;
                    if(SkillsProfile)
                    {
                        var view=JsonNode.Parse(scanMetadata.GetRawText())!.AsObject();
                        scanFailed=view["status"]?.GetValue<string>()!="completed";
                        view["success"]=!scanFailed;view["reason"]=scanFailed?(view["stopReason"]?.ToString()??"scan interrupted"):"scan completed";
                        view["summary"]=scanFailed?"Cozmo stopped scanning: "+view["reason"]+".":"Cozmo scanned the room and captured fresh views.";
                        scanMetadata=JsonSerializer.SerializeToElement(view,Json);
                    }
                    var images=new List<object>{new { type="text",text=SkillsProfile&&!skillsDetail?scanMetadata.GetProperty("summary").GetString():scanMetadata.GetRawText() }};
                    images.AddRange(scan.Images.Select(i=>(object)new { type="image",mimeType="image/png",data=Convert.ToBase64String(i.Png) }));
                    return new { content=images,structuredContent=scanMetadata,isError=scanFailed };
                case "look-while-carrying":
                    if(args.EnumerateObject().Any(key=>key.Name is not ("headRadians" or "imageCount")))
                        throw new ArgumentException("Unknown look-while-carrying argument.");
                    float carryHead=MathF.PI/6;int carryCount=1;
                    if(args.TryGetProperty("headRadians",out var carryTilt)&&
                        (carryTilt.ValueKind!=JsonValueKind.Number||!carryTilt.TryGetSingle(out carryHead)||!float.IsFinite(carryHead)))
                        throw new ArgumentException("headRadians must be finite.");
                    if(args.TryGetProperty("imageCount",out var countCarry)&&
                        (countCarry.ValueKind!=JsonValueKind.Number||!countCarry.TryGetInt32(out carryCount)||carryCount is <1 or >4))
                        throw new ArgumentException("imageCount must be 1 through 4.");
                    var carryScope=bridge.BeginNarratedSkill();
                    var carryLook=await bridge.LookWhileCarrying(carryHead,carryCount,token).ConfigureAwait(false);
                    bridge.RecordNarratedSkill(carryScope,"look-while-carrying",carryLook.Metadata);
                    var carryContent=new List<object>{new {type="text",text=SkillsProfile&&!skillsDetail?carryLook.Metadata.GetProperty("summary").GetString():carryLook.Metadata.GetRawText()}};
                    carryContent.AddRange(carryLook.Images.Select(i=>(object)new {type="image",mimeType="image/png",data=Convert.ToBase64String(i.Png)}));
                    return new {content=carryContent,structuredContent=carryLook.Metadata,isError=carryLook.IsError};
                case "find-person":
                    if(args.EnumerateObject().Any(key=>key.Name is not ("name" or "detail")))throw new ArgumentException("Unknown find-person argument.");
                    string? personName=null;bool personDetail=normalVerbosity;
                    if(args.TryGetProperty("name",out var personNameField))
                    {
                        if(personNameField.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(personNameField.GetString())||
                            System.Text.Encoding.UTF8.GetByteCount(personNameField.GetString()!)>255)
                            throw new ArgumentException("name must be a nonempty string up to 255 UTF-8 bytes.");
                        personName=personNameField.GetString();
                    }
                    if(args.TryGetProperty("detail",out var personDetailField))
                    {
                        if(personDetailField.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("detail must be a boolean.");
                        personDetail=personDetailField.GetBoolean()||normalVerbosity;
                    }
                    var personScope=bridge.BeginNarratedSkill();
                    var person=await bridge.FindPerson(personName,personDetail,token).ConfigureAwait(false);
                    bridge.RecordNarratedSkill(personScope,"find-person",person.Metadata);
                    var personContent=new List<object>{new {type="text",text=personDetail?person.Metadata.GetRawText():person.Metadata.GetProperty("summary").GetString()}};
                    personContent.AddRange(person.Images.Select(i=>(object)new {type="image",mimeType="image/png",data=Convert.ToBase64String(i.Png)}));
                    return new {content=personContent,structuredContent=person.Metadata,isError=person.IsError};
                case "unstick":
                    if(args.EnumerateObject().Any(key=>key.Name is not ("headingRadians" or "imageId" or "x" or "distanceMm" or "detail")))
                        throw new ArgumentException("Unknown unstick argument.");
                    float? unstickHeading=null;uint? unstickImage=null;int? unstickX=null;float unstickDistance=60;bool unstickDetail=normalVerbosity;
                    if(args.TryGetProperty("headingRadians",out var h))
                    {
                        if(h.ValueKind!=JsonValueKind.Number||!h.TryGetSingle(out var headingValue)||!float.IsFinite(headingValue))
                            throw new ArgumentException("headingRadians must be finite.");
                        unstickHeading=headingValue;
                    }
                    if(args.TryGetProperty("imageId",out var imageField))
                    {
                        if(imageField.ValueKind!=JsonValueKind.Number||!imageField.TryGetUInt32(out var imageValue))
                            throw new ArgumentException("imageId must be an unsigned integer.");
                        unstickImage=imageValue;
                    }
                    if(args.TryGetProperty("x",out var xField))
                    {
                        if(xField.ValueKind!=JsonValueKind.Number||!xField.TryGetInt32(out var xValue)||xValue is <0 or >319)
                            throw new ArgumentException("x must be an integer from 0 to 319.");
                        unstickX=xValue;
                    }
                    if(args.TryGetProperty("distanceMm",out var d)&&(d.ValueKind!=JsonValueKind.Number||
                        !d.TryGetSingle(out unstickDistance)||!float.IsFinite(unstickDistance)||unstickDistance<1))
                        throw new ArgumentException("distanceMm must be finite and positive.");
                    if(args.TryGetProperty("detail",out var unstickDetailField))
                    {
                        if(unstickDetailField.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ArgumentException("detail must be a boolean.");
                        unstickDetail|=unstickDetailField.GetBoolean();
                    }
                    var unstickScope=bridge.BeginNarratedSkill();
                    var unstick=await bridge.Unstick(unstickHeading,unstickImage,unstickX,unstickDistance,unstickDetail,token).ConfigureAwait(false);
                    bridge.RecordNarratedSkill(unstickScope,"unstick",unstick.Metadata);
                    var unstickContent=new List<object>{new {type="text",text=unstickDetail?unstick.Metadata.GetRawText():unstick.Metadata.GetProperty("summary").GetString()}};
                    unstickContent.AddRange(unstick.Images.Select(i=>(object)new {type="image",mimeType="image/png",data=Convert.ToBase64String(i.Png)}));
                    return new {content=unstickContent,structuredContent=unstick.Metadata,isError=unstick.IsError};
                case "get_map":
                    if (args.EnumerateObject().Any(key => key.Name is not ("radiusMm" or "limit" or "render")))
                        throw new ArgumentException("Unknown get_map argument.");
                    double radius = 500;
                    if (args.TryGetProperty("radiusMm", out var radiusValue) &&
                        (radiusValue.ValueKind != JsonValueKind.Number || !radiusValue.TryGetDouble(out radius)))
                        throw new ArgumentException("'radiusMm' must be a number.");
                    int mapLimit = 64;
                    if (args.TryGetProperty("limit", out var mapSize) &&
                        (mapSize.ValueKind != JsonValueKind.Number || !mapSize.TryGetInt32(out mapLimit)))
                        throw new ArgumentException("'limit' must be an integer.");
                    bool render = false;
                    if (args.TryGetProperty("render", out var renderValue))
                    {
                        if (renderValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ArgumentException("'render' must be a boolean.");
                        render = renderValue.GetBoolean();
                    }
                    var map = bridge.GetMap(radius, mapLimit, render);
                    if (map.Png is { } png)
                        return new
                        {
                            content = new object[] { new { type = "text", text = map.Metadata.GetRawText() },
                                new { type = "image", mimeType = "image/png", data = Convert.ToBase64String(png) } },
                            structuredContent = map.Metadata,
                            isError = false,
                        };
                    result = map.Metadata;
                    break;
                case "get_state":
                    if(args.EnumerateObject().Any(p=>p.Name!="detail"))throw new ArgumentException("Unknown get_state argument.");
                    bool stateFull=false;
                    if(args.TryGetProperty("detail",out var stateDetail))
                    {
                        if(stateDetail.ValueKind!=JsonValueKind.String||stateDetail.GetString() is not ("compact" or "full"))
                            throw new ArgumentException("get_state detail must be compact or full.");
                        stateFull=stateDetail.GetString()=="full";
                    }
                    result=bridge.GetDriverState(stateFull);
                    break;
                case "list_animations":
                    NoArguments(args);
                    result = bridge.ListAnimations();
                    break;
                case "read_events":
                    if (args.EnumerateObject().Any(key => key.Name is not ("since" or "waitMs" or "types" or "excludeTypes" or "limit" or "detail" or "significantOnly" or "min_priority")))
                        throw new ArgumentException("Unknown read_events argument.");
                    long since = 0;
                    if (args.TryGetProperty("since", out var cursor) &&
                        (cursor.ValueKind != JsonValueKind.Number || !cursor.TryGetInt64(out since) || since < 0))
                        throw new ArgumentException("'since' must be a nonnegative integer.");
                    int waitMs = 0;
                    if (args.TryGetProperty("waitMs", out var wait) &&
                        (wait.ValueKind != JsonValueKind.Number || !wait.TryGetInt32(out waitMs) || waitMs < 0 || waitMs > 30000))
                        throw new ArgumentException("'waitMs' must be an integer between 0 and 30000.");
                    int limit = 100;
                    if (args.TryGetProperty("limit", out var size) &&
                        (size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out limit) || limit <= 0))
                        throw new ArgumentException("'limit' must be a positive integer.");
                    bool full = false;
                    if (args.TryGetProperty("detail", out var detail))
                    {
                        if (detail.ValueKind != JsonValueKind.String || detail.GetString() is not ("compact" or "full"))
                            throw new ArgumentException("'detail' must be 'compact' or 'full'.");
                        full = detail.GetString() == "full";
                    }
                    bool significantOnly = false;
                    if (args.TryGetProperty("significantOnly", out var significant))
                    {
                        if (significant.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ArgumentException("'significantOnly' must be a boolean.");
                        significantOnly = significant.GetBoolean();
                    }
                    string? minimumPriority=null;
                    if(args.TryGetProperty("min_priority",out var priority))
                    {
                        if(priority.ValueKind!=JsonValueKind.String||priority.GetString() is not ("low" or "normal" or "high"))throw new ArgumentException("min_priority must be low, normal or high.");
                        minimumPriority=priority.GetString();
                    }
                    result = await bridge.ReadEventPageAsync(since, waitMs, limit,
                        EventTypes(args, "types"), EventTypes(args, "excludeTypes"), full, token, significantOnly,minimumPriority).ConfigureAwait(false);
                    break;
                default:
                    bool detailRequested = false;
                    if (args.TryGetProperty("detail", out var fullReport))
                    {
                        if (fullReport.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ArgumentException("detail must be a boolean.");
                        detailRequested = fullReport.GetBoolean();
                        var cleaned = JsonNode.Parse(args.GetRawText())!.AsObject();
                        cleaned.Remove("detail");
                        args = JsonSerializer.SerializeToElement(cleaned, Json);
                        if (detailRequested)
                        {
                            cleaned["duringDetail"] = "full";
                            args = JsonSerializer.SerializeToElement(cleaned, Json);
                        }
                    }
                    if (tool == "approach-image-point")
                    {
                        var cleaned = JsonNode.Parse(args.GetRawText())!.AsObject();
                        cleaned["waitForStill"] = ReadStill(args);
                        args = JsonSerializer.SerializeToElement(cleaned, Json);
                    }
                    compact = !normalVerbosity && !detailRequested && tool != "ground-distance" &&
                        !(args.TryGetProperty("duringDetail", out var duringMode) && duringMode.ValueKind == JsonValueKind.String && duringMode.GetString() == "full");
                    if(tool=="explore")
                    {
                        var exploration=await bridge.ExecuteExploreWithImages(args,receipt,token).ConfigureAwait(false);
                        result=exploration.Result;exploreImages=exploration.Images;
                    }
                    else result = await bridge.ExecuteAsync(tool, args, receipt, token).ConfigureAwait(false);
                    if (result.TryGetProperty("error", out var error) && error.GetProperty("code").GetString() == "unknown-command")
                        throw new ProtocolException(-32602, $"Unknown tool '{tool}'.");
                    break;
            }
            bool failed = result.TryGetProperty("truncatedByRobot", out var truncated) && truncated.ValueKind == JsonValueKind.True ||
                result.TryGetProperty("error", out _) ||
                result.TryGetProperty("admitted", out var admitted) && admitted.ValueKind == JsonValueKind.False ||
                result.TryGetProperty("status", out var status) && status.GetString() is "no-report" or "owner-retired" or "unknown" or "failed" ||
                result.TryGetProperty("engineResult", out var code) && code.ValueKind == JsonValueKind.Number && code.GetUInt32() != 0 &&
                    !(tool is ("mount-charger" or "go-home") && status.GetString() == "confirmed" &&
                      result.GetProperty("outcome").GetProperty("physical").GetProperty("status").GetString() == "verified");
            if(tool is ("approach-person" or "cross-obstacle")&&result.TryGetProperty("report",out var personReport)&&personReport.ValueKind==JsonValueKind.Object&&
                personReport.TryGetProperty("success",out var personSuccess)&&personSuccess.ValueKind==JsonValueKind.False)failed=true;
            if(SkillsProfile&&result.TryGetProperty("status",out var skillStatus)&&skillStatus.GetString()=="interrupted")failed=true;
            receipt.Eligible = !failed && result.TryGetProperty("status", out var terminal) &&
                terminal.GetString() is ("completed" or "confirmed") &&
                result.TryGetProperty("engineResult", out var native) && native.ValueKind == JsonValueKind.Number && native.GetUInt32() == 0;
            if (compact) result = QuietReply(result, receipt, failed);
            if(tool is ("approach-person" or "cross-obstacle")&&result.TryGetProperty("report",out var skill)&&skill.ValueKind==JsonValueKind.Object&&skill.TryGetProperty("success",out var skillSuccess))
            {
                var shaped=JsonNode.Parse(result.GetRawText())!.AsObject();shaped["success"]=skillSuccess.GetBoolean();
                shaped["reason"]=skill.GetProperty("reason").GetString();shaped["summary"]=result.GetProperty("detail").GetString();
                result=JsonSerializer.SerializeToElement(shaped,Json);
                if(compact)return new {content=new[]{new {type="text",text=shaped["summary"]!.GetValue<string>()}},structuredContent=result,isError=failed};
            }
            if(SkillsProfile&&tool!="get_context"&&McpToolProfiles.Find(tool) is not null)
            {
                var shaped=JsonNode.Parse(result.GetRawText())!.AsObject();
                string reason=(shaped["report"] as JsonObject)?["reason"]?.ToString()??shaped["detail"]?.ToString()??
                    shaped["error"]?.ToString()??(failed?"action failed":"completed");
                string summary=failed?$"Cozmo could not complete {tool}: {reason.TrimEnd('.')}.":$"Cozmo completed {tool}.";
                if(shaped["confirmed"]?["how"]?.ToString()=="engine result only") summary+=" Engine result only.";
                if(shaped["held"]?.ToString()=="unconfirmed") summary+=" Held: unconfirmed.";
                shaped["success"]=!failed;shaped["reason"]=reason;shaped["summary"]=summary;
                result=JsonSerializer.SerializeToElement(shaped,Json);
                if(!skillsDetail)
                {
                    // Keep the data required to choose the next coarse skill.
                    // The detailed bridge receipt remains available on request.
                    foreach(string key in new[]{"during","why","help","admissionWait"})shaped.Remove(key);
                    if(tool is not ("list-places" or "label-place" or "go-to-place"))shaped.Remove("report");
                    result=JsonSerializer.SerializeToElement(shaped,Json);
                    return new {content=new[]{new {type="text",text=summary}},structuredContent=result,isError=failed};
                }
            }
            return exploreImages.Length==0?ToolResult(result,failed):ToolResultWithImages(result,failed,exploreImages);
        }
        catch (ArgumentException error) { return ToolResult(JsonSerializer.SerializeToElement(new { error = error.Message }), true); }
        catch (InvalidOperationException error)
        {
            diagnostic?.Invoke(error.ToString());
            return ToolResult(JsonSerializer.SerializeToElement(new { error = error.Message }), true);
        }
    }

    // Host presentation only: preserve failure reports and every non-routine event.
    internal static JsonElement QuietReply(JsonElement result, ReplyReceipt receipt, bool failed)
    {
        var node = JsonNode.Parse(result.GetRawText())!.AsObject();
        var status = node["status"]?.ToString() ?? (failed ? "failed" : "result");
        var engine = node["engineResult"]?.ToString();
        var reason = node["detail"]?.ToString() ?? (node["error"] is JsonObject error ? error["message"]?.ToString() ?? error.ToString() : node["error"]?.ToString());
        var physical = node["outcome"]?["physical"]?["status"]?.ToString();
        var summary = status + (physical is null ? "" : "; physical " + physical) +
            (engine is null ? "" : "; engineResult " + engine) +
            (reason is null ? "" : "; " + reason.Replace('\n', ' ').Replace('\r', ' '));
        if(node["confirmed"]?["how"]?.ToString()=="engine result only") summary+="; engine result only";
        if(node["held"]?.ToString()=="unconfirmed") summary+="; held: unconfirmed";
        if (node["during"] is JsonObject during && during["events"] is JsonArray events)
        {
            var reactions = events.OfType<JsonObject>().Where(e => e["type"]?.ToString().Contains("reaction", StringComparison.OrdinalIgnoreCase) == true)
                .Select(e => e["type"]!.ToString()).Distinct().ToArray();
            if (reactions.Length > 0) summary += "; " + string.Join(", ", reactions);
            if (receipt.Eligible)
                for (int i = events.Count - 1; i >= 0; i--)
                    if (events[i] is JsonObject e && e["cursor"] is JsonValue cursor &&
                        cursor.TryGetValue<long>(out long id) && receipt.Contains(id)) events.RemoveAt(i);
        }
        node["summary"] = summary;
        if (!failed && receipt.Eligible)
        {
            // Keep small scalar result fields; full native/cache diagnostics remain available via detail.
            if (node["report"] is JsonObject report)
                foreach (var key in report.Where(p => p.Key != "freshImage" && p.Value is (JsonObject or JsonArray)).Select(p => p.Key).ToArray())
                    report.Remove(key);
        }
        return JsonSerializer.SerializeToElement(node, Json);
    }

    private static string[]? EventTypes(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var list)) return null;
        if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(item =>
                item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString())))
            throw new ArgumentException($"'{name}' must be an array of nonempty event names.");
        return list.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    private static void NoArguments(JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any()) throw new ArgumentException("This tool takes no arguments.");
    }

    private static object ToolResult(JsonElement result,bool error)=>ToolResultWithImages(result,error,null);

    private static object ToolResultWithImages(JsonElement result,bool error,BridgeCameraImage[]? images)
    {
        if (error && !result.TryGetProperty("why", out _))
        {
            var enriched = JsonNode.Parse(result.GetRawText())!.AsObject();
            enriched["why"] = new JsonObject
            {
                ["engineResultName"] = null,
                ["snapshot"] = new JsonObject(),
                ["checkAvailable"] = false,
                ["hint"] = result.TryGetProperty("error", out var failure) ? failure.ToString() : "No engine failure check was captured.",
            };
            result = JsonSerializer.SerializeToElement(enriched, Json);
        }
        var content=new List<object>{new {type="text",text=CozmoBridge.ToolResultText(result)}};
        if(images is not null)content.AddRange(images.Select(i=>(object)new{type="image",mimeType="image/png",data=Convert.ToBase64String(i.Png)}));
        return new {content,structuredContent=result,isError=error};
    }

    private async Task Reply(TextWriter output, JsonElement? id, object? result, int? code, string? message, CancellationToken token)
    {
        JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = id is { } key ? JsonNode.Parse(key.GetRawText()) : null };
        if (code is { } error) reply["error"] = new JsonObject { ["code"] = error, ["message"] = message };
        else reply["result"] = JsonSerializer.SerializeToNode(result, Json);
        await WriteMessageAsync(output, reply, token).ConfigureAwait(false);
    }

    private async Task WriteMessageAsync(TextWriter output, JsonNode message, CancellationToken token)
    {
        await outputGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            record?.Invoke("mcp-output", JsonSerializer.SerializeToElement(message, Json));
            await output.WriteLineAsync(message.ToJsonString(Json).AsMemory(), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
        }
        finally { outputGate.Release(); }
    }

    private JsonObject Capabilities()
    {
        var capabilities = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false }, ["resources"] = new JsonObject() };
        if (channel) capabilities["experimental"] = new JsonObject { ["claude/channel"] = new JsonObject() };
        return capabilities;
    }

    private async Task PumpChannelAsync(TextWriter output, CancellationToken token)
    {
        try
        {
            long start = await channelReady.Task.WaitAsync(token).ConfigureAwait(false);
            await foreach (var page in bridge.StreamPushEventsAsync(start, token).ConfigureAwait(false))
            {
                var meta = new Dictionary<string, string>();
                if (page.Events.Count == 1)
                {
                    var entry = page.Events[0];
                    meta["event_type"] = entry.Type;
                    AddMeta(entry.Payload, "faceId", "face_id", meta);
                    AddMeta(entry.Payload, "objectId", "object_id", meta);
                    if (entry.Payload.TryGetProperty("cube", out var cube)) AddMeta(cube, "worldObjectId", "object_id", meta);
                    AddMeta(entry.Payload, "reason", "reason", meta);
                }
                var message = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/claude/channel",
                    ["params"] = JsonSerializer.SerializeToNode(new { content = JsonSerializer.Serialize(page, Json), meta }, Json),
                };
                await WriteMessageAsync(output, message, token).ConfigureAwait(false);
                // During this interval the feed accumulates a batch. The next page
                // preserves cursor order and excludes repeat sightings.
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException error) { diagnostic?.Invoke("Claude channel output closed: " + error.Message); }
    }

    private static void AddMeta(JsonElement payload, string property, string key, Dictionary<string, string> meta)
    {
        if (payload.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            meta[key] = value.ToString();
    }

    private sealed class ProtocolException(int code, string message) : Exception(message)
    {
        internal int Code { get; } = code;
    }
}
