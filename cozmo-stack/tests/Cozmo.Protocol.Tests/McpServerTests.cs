using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Cozmo.Bridge;
using Cozmo.Mcp;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class McpServerTests
{
    [Fact]
    public async Task RestartedHttpWorkerRequiresNewSessionBeforeServingTools()
    {
        using var fixture = new Fixture();
        using var bridge = new CozmoBridge(fixture.Rig.Robot);
        using var client = new HttpClient();
        Task<HttpResponseMessage> Post(Uri uri, string body) => client.PostAsync(uri,
            new StringContent(body, Encoding.UTF8, "application/json"));
        const string init = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""";
        const string ready = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
        const string state = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_state","arguments":{}}}""";
        Uri address;
        await using (var first = new McpHttpHost(0, () => new(bridge)))
        {
            address = await first.StartAsync(default);
            using var hello = await Post(address, init);
            client.DefaultRequestHeaders.Add("Mcp-Session-Id", hello.Headers.GetValues("Mcp-Session-Id").Single());
            using var ack = await Post(address, ready);
            Assert.Equal(System.Net.HttpStatusCode.Accepted, ack.StatusCode);
            using var reply = await Post(address, state);
            Assert.Contains("structuredContent", await reply.Content.ReadAsStringAsync());
        }
        await using var second = new McpHttpHost(address.Port, () => new(bridge));
        Assert.Equal(address, await second.StartAsync(default));
        using var expired = await Post(address, state);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, expired.StatusCode);
        client.DefaultRequestHeaders.Remove("Mcp-Session-Id");
        using var fresh = await Post(address, init);
        client.DefaultRequestHeaders.Add("Mcp-Session-Id", fresh.Headers.GetValues("Mcp-Session-Id").Single());
        using var accepted = await Post(address, ready);
        using var after = await Post(address, state);
        Assert.Contains("structuredContent", await after.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("Origin", "https://unrelated.example");
        using var denied = await Post(address, state);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task ClientDiscoversEmbeddedGuideAndItsStateFieldReference()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        var init = await client.Request("initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
            clientInfo = new { name = "guide-reader", version = "1" } });
        var capabilities = init.GetProperty("result").GetProperty("capabilities");
        Assert.Empty(capabilities.GetProperty("resources").EnumerateObject());
        Assert.Contains("cozmo://guide", init.GetProperty("result").GetProperty("instructions").GetString());
        Assert.Contains("eyes and judgement", init.GetProperty("result").GetProperty("instructions").GetString());
        Assert.Contains("look after each step", init.GetProperty("result").GetProperty("instructions").GetString());
        await client.Notify("notifications/initialized", new { });
        var resources = (await client.Request("resources/list", new { })).GetProperty("result").GetProperty("resources");
        var guide = Assert.Single(resources.EnumerateArray());
        Assert.Equal("cozmo-guide", guide.GetProperty("name").GetString());
        Assert.Equal("cozmo://guide", guide.GetProperty("uri").GetString());
        Assert.Equal("text/markdown", guide.GetProperty("mimeType").GetString());
        var contents = (await client.Request("resources/read", new { uri = guide.GetProperty("uri").GetString() }))
            .GetProperty("result").GetProperty("contents");
        var content = Assert.Single(contents.EnumerateArray());
        Assert.Equal("cozmo://guide", content.GetProperty("uri").GetString());
        Assert.Equal("text/markdown", content.GetProperty("mimeType").GetString());
        string text = content.GetProperty("text").GetString()!;
        Assert.Contains("## Working together", text);
        Assert.Contains("turn-toward-image-point", text);
        Assert.Contains("sending freeplay false during the drive-off cancels that behavior", text);
        var state = Data(await client.Tool("get_state", new { }));
        foreach (var field in state.EnumerateObject()) Assert.Contains("`" + field.Name + "`", text);
        foreach (string term in new[] { "get_camera_image", "waitMs", "truncatedByRobot", "during", "why",
            "facePoseAvailable=false", "7.5", "21 mm", "geometry", "HANDOFF-MOUNT-CHARGER-LLM-1.md" })
            Assert.Contains(term, text);
        Assert.Empty((await client.Request("resources/templates/list", new { })).GetProperty("result")
            .GetProperty("resourceTemplates").EnumerateArray());
    }

    [Fact]
    public async Task GuideRequestsRespectInitializationAndRejectUnknownResources()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        Assert.Equal(-32600, (await client.Request("resources/read", new { uri = "cozmo://guide" }))
            .GetProperty("error").GetProperty("code").GetInt32());
        await client.Initialize();
        Assert.Equal(-32002, (await client.Request("resources/read", new { uri = "file:///unregistered" }))
            .GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, (await client.Request("resources/read", new { }))
            .GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, (await client.Request("resources/list", new { cursor = "next" }))
            .GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task EveryAdvertisedToolExplainsItsSuccessAndFailureResult()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        var tools = (await client.Request("tools/list", new { })).GetProperty("result").GetProperty("tools");
        Assert.NotEmpty(tools.EnumerateArray());
        foreach (var tool in tools.EnumerateArray())
        {
            string name = tool.GetProperty("name").GetString()!;
            string description = tool.GetProperty("description").GetString() ?? "";
            Assert.True(description.Contains("Success:", StringComparison.Ordinal), name + " lacks success result meaning");
            Assert.True(description.Contains("Failure:", StringComparison.Ordinal), name + " lacks failure result meaning");
            if (name is "go-home" or "mount-charger" or "explore" or "search-for-face" or "come-here" or "pickup")
            {
                Assert.Contains("Use when", description);
                Assert.Contains("Not for", description);
            }
        }
    }

    private static void AssertPlainSpeechSchema(JsonElement schema)
    {
        Assert.Equal("object",schema.GetProperty("type").GetString());
        Assert.False(schema.TryGetProperty("$schema",out _));
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("text",Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
        var properties=schema.GetProperty("properties");
        foreach(var name in new[]{"text","trigger","tracksToLock","waitAdmittedMs","duringDetail"})
        {
            var property=properties.GetProperty(name);
            Assert.Equal(name is "tracksToLock" or "waitAdmittedMs"?"integer":"string",property.GetProperty("type").GetString());
            Assert.Equal(new[]{"description","type"},property.EnumerateObject().Select(p=>p.Name).Order().ToArray());
        }
    }

    [Fact]
    public async Task LaunchedMcpExecutableAdvertisesPlainSpeechSchema()
    {
        // Real stdio program, not the in-memory Client fixture. Only the
        // robot address is changed to loopback, to avoid contacting hardware.
        var executable=Path.Combine(AppContext.BaseDirectory,OperatingSystem.IsWindows()?"cozmo-mcp.exe":"cozmo-mcp");
        Assert.True(File.Exists(executable),executable);
        var directory=Path.Combine(Path.GetTempPath(),"cozmo-mcp-schema-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var start=new System.Diagnostics.ProcessStartInfo(executable)
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
        };
        foreach(string arg in new[]{"--resources",PickupPyramidNativeExecutionTests.Resources(),"--channel","--robot-ip","127.0.0.1","--out",directory})
            start.ArgumentList.Add(arg);
        if(GraphRig.FindMeta() is { } banks){start.ArgumentList.Add("--banks");start.ArgumentList.Add(banks);}
        using var process=System.Diagnostics.Process.Start(start)!;
        try
        {
            var stdout=process.StandardOutput.ReadToEndAsync();
            var stderr=process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"schema-check","version":"1"}}}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            string errors=await stderr;
            Assert.True(process.ExitCode==0,errors);
            var reply=(await stdout).Split('\n',StringSplitOptions.RemoveEmptyEntries).Where(line=>line.TrimStart().StartsWith('{'))
                .Select(line=>JsonSerializer.Deserialize<JsonElement>(line)).Single(line=>line.TryGetProperty("id",out var id)&&id.GetInt32()==2);
            var speech=Assert.Single(reply.GetProperty("result").GetProperty("tools").EnumerateArray(),tool=>tool.GetProperty("name").GetString()=="say-text");
            AssertPlainSpeechSchema(speech.GetProperty("inputSchema"));
        }
        finally
        {
            if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}
            Directory.Delete(directory,recursive:true);
        }
    }

    [Fact]
    public async Task ClientListsSchemasRunsThreeToolsAndReadsRealReports()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        var tools = (await client.Request("tools/list", new { })).GetProperty("result").GetProperty("tools");
        Assert.Equal(78, tools.GetArrayLength());
        var markGone=Assert.Single(tools.EnumerateArray(),tool=>tool.GetProperty("name").GetString()=="mark-object-gone");
        Assert.Equal(new[]{"objectId","reason"},markGone.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(e=>e.GetString()));
        var speech=Assert.Single(tools.EnumerateArray(),t=>t.GetProperty("name").GetString()=="say-text").GetProperty("inputSchema");
        var speechProperties=speech.GetProperty("properties");
        Assert.Equal("string",speechProperties.GetProperty("text").GetProperty("type").GetString());
        Assert.Equal("string",speechProperties.GetProperty("trigger").GetProperty("type").GetString());
        Assert.Equal("integer",speechProperties.GetProperty("tracksToLock").GetProperty("type").GetString());
        AssertPlainSpeechSchema(speech);
        Assert.Equal("text",Assert.Single(speech.GetProperty("required").EnumerateArray()).GetString());
        var context = Data(await client.Tool("get_context", new { since = 0 }));
        Assert.True(context.GetProperty("current").GetProperty("connection").GetProperty("connected").GetBoolean());
        Assert.Empty(context.GetProperty("outstanding").EnumerateArray());
        var map = Assert.Single(tools.EnumerateArray(), tool => tool.GetProperty("name").GetString() == "get_map");
        Assert.Equal(500, map.GetProperty("inputSchema").GetProperty("properties")
            .GetProperty("radiusMm").GetProperty("default").GetInt32());
        foreach (var entry in bridge.GetCommandCatalogue().EnumerateArray())
        {
            var tool = Assert.Single(tools.EnumerateArray(), t => t.GetProperty("name").GetString() == entry.GetProperty("name").GetString());
            var actual = System.Text.Json.Nodes.JsonNode.Parse(tool.GetProperty("inputSchema").GetRawText())!.AsObject();
            Assert.Equal("boolean", actual["properties"]!["detail"]!["type"]!.ToString());
            actual["properties"]!.AsObject().Remove("detail");
            if (entry.GetProperty("name").GetString()=="approach-image-point")
                actual["properties"]!["waitForStill"]!["default"] = false;
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(entry.GetProperty("argumentsSchema").GetRawText()), actual));
        }
        var state = Data(await client.Tool("get_state", new { }));
        Assert.True(state.GetProperty("connection").GetProperty("connected").GetBoolean());

        int mark = f.Rig.Mark();
        int call = await client.Send("tools/call", new { name = "head", arguments = new { radians = 0.23 } });
        f.Rig.Engine.PublishRobotObservedFace(new(8, 1000,
            new EngineGamePose(200,15,60,1,0,0,0,f.Robot.CurrentOriginId), new FaceRect(100,50,50,50), "Ada", [],[],[],[]));
        f.Rig.Engine.DrainAppDelivery();
        f.Rig.Tick();
        var motor = Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadAngle>());
        Assert.Equal(0.23f, motor.AngleRad);
        f.Rig.Data(new MotorActionAck { ActionId = motor.ActionId });
        f.Rig.Tick();
        f.Rig.State(RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos, head: 0.23f);
        var reply = await client.Receive(call);
        Assert.False(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0u, Data(reply).GetProperty("engineResult").GetUInt32());
        Assert.Equal("SUCCESS", Data(reply).GetProperty("engineResultName").GetString());
        Assert.False(Data(reply).TryGetProperty("why", out _));
        Assert.Contains(Data(reply).GetProperty("during").GetProperty("events").EnumerateArray(),
            e => e.GetProperty("type").GetString() == "face-recognised");
        var freeplay = Data(await client.Tool("freeplay", new { enabled = false }));
        Assert.Equal("submitted", freeplay.GetProperty("status").GetString());
        f.Rig.Tick();

        // Actual public reports delivered by the offline engine, through the bridge feed.
        var pose = new EngineGamePose(200, 15, 60, 1, 0, 0, 0, f.Robot.CurrentOriginId);
        f.Rig.Engine.PublishRobotObservedFace(new(7, 1001, pose, new FaceRect(100, 50, 50, 50), "Ada", [], [], [], []));
        f.Rig.Engine.DrainAppDelivery();
        var page = Data(await client.Tool("read_events", new { since = 0 }));
        var seen = Assert.Single(page.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "face-recognised" && e.GetProperty("robotTimestamp").GetUInt32() == 1001);
        Assert.Equal("Ada", seen.GetProperty("payload").GetProperty("name").GetString());
        Assert.Equal(1001u, seen.GetProperty("robotTimestamp").GetUInt32());
        Assert.Empty(Data(await client.Tool("read_events", new { since = page.GetProperty("cursor").GetInt64() })).GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task TrackAdmissionReturnsImmediatelyAndCancellationPushesNativeCompletion()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        var admission = Data(await client.Tool("track-face", new { faceId = -7 }));
        Assert.Equal("submitted", admission.GetProperty("status").GetString());
        Assert.True(admission.GetProperty("admitted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, admission.GetProperty("engineResult").ValueKind);
        var runner = Assert.IsType<NativeTrackFaceRunner>(f.Robot.ActionList.GetCurrentAction());
        uint actionTag = admission.GetProperty("report").GetProperty("actionTag").GetUInt32();
        Assert.Equal(runner.Tag, actionTag);
        Assert.True((await client.Request("ping", new { })).TryGetProperty("result", out _));
        Assert.Equal(actionTag, Assert.Single(Data(await client.Tool("get_state", new { })).GetProperty("activeActions").EnumerateArray()).GetProperty("actionTag").GetUInt32());
        f.Rig.Tick(); // Missing face remains running as at 0x00565DE2 and 0x00565428.
        Assert.Same(runner, f.Robot.ActionList.GetCurrentAction());
        long cursor = bridge.ReadEvents().GetProperty("cursor").GetInt64();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal("submitted", Data(await client.Tool("cancel-action", new { actionTag })).GetProperty("status").GetString());
        f.Rig.Tick();
        f.Rig.Engine.DrainAppDelivery();
        Assert.Null(f.Robot.ActionList.GetCurrentAction());
        await foreach (var page in bridge.StreamPushEventsAsync(cursor, timeout.Token))
        {
            var ended = page.Events.SingleOrDefault(e => e.Type == "action-completed" &&
                e.Payload.GetProperty("completion").GetProperty("tag").GetUInt32() == actionTag);
            if (ended is null) continue;
            Assert.Equal(0x02000000u, ended.Payload.GetProperty("completion").GetProperty("result").GetUInt32());
            Assert.Equal(-7, ended.Payload.GetProperty("faceId").GetInt32());
            break;
        }
    }

    [Fact]
    public async Task ClientGetsProtocolErrorsSeparatelyFromToolErrors()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        Assert.Equal(-32600, (await client.Request("tools/list", new { })).GetProperty("error").GetProperty("code").GetInt32());
        await client.Initialize();
        Assert.Equal(-32601, (await client.Request("unavailable", new { })).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, (await client.Tool("invented", new { })).GetProperty("error").GetProperty("code").GetInt32());
        foreach (var reply in new[] { await client.Tool("head", new { radians = "bad" }), await client.Tool("read_events", new { since = -1 }), await client.Tool("get_state", new { extra = 2 }) })
            Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        await client.Input.Lines.Writer.WriteAsync("{");
        var malformed = await client.Next();
        Assert.Equal(JsonValueKind.Null, malformed.GetProperty("id").ValueKind);
        Assert.Equal(-32700, malformed.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task AnimationCatalogueReadsLoadedLibraryWithoutSelectingAnAnimation()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        f.Rig.Robot.Animations.LoadFrom(PickupPyramidNativeExecutionTests.Resources());
        await using var client = new Client(bridge);
        await client.Initialize();
        var data = Data(await client.Tool("list_animations", new { }));
        Assert.True(data.GetProperty("loaded").GetBoolean());
        Assert.Contains(data.GetProperty("triggers").EnumerateArray(), e => e.GetString() == "CodeLabHappy");
        Assert.Contains(data.GetProperty("clips").EnumerateArray(), e => e.GetString()!.StartsWith("anim_"));
        Assert.Null(f.Robot.ActionList.GetCurrentAction());
    }

    [Fact]
    public void EvidenceContainsProtocolEventsRawFramesDecodedMessagesAndCommit()
    {
        string path = Path.Combine(Path.GetTempPath(), "cozmo-mcp-test-" + Guid.NewGuid().ToString("N"));
        using var f = new Fixture();
        try
        {
            using (var evidence = new SessionEvidence(path, ["--resources", "offline-fixture"]))
            {
                evidence.Attach(f.Rig.Engine);
                f.Rig.Robot.Transport.FrameTrace += evidence.Frame;
                evidence.Record("mcp-input", JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 9, method = "tools/list" }));
                evidence.Log("offline evidence test");
                // The regular fixture's Data helper enters above the UDP/frame layer.
                // Exercise the real incoming-frame hook used by the console instead.
                f.Rig.Robot.Transport.ProcessIncoming(FrameCodec.Encode(Frame.Single(
                    new SubMessage(ReliableMessageType.SingleReliableMessage, new MotorActionAck { ActionId = 37 }.ToBytes(), 900), 1)));
                using (var live = new StreamReader(new FileStream(Path.Combine(path, "messages.jsonl"),
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                    Assert.Contains("payloadHex", live.ReadToEnd());
                evidence.Finish("closed");
            }
            using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "result.json")));
            Assert.Equal("LLM-SESSION", result.RootElement.GetProperty("testId").GetString());
            Assert.Equal("closed", result.RootElement.GetProperty("status").GetString());
            Assert.NotEmpty(result.RootElement.GetProperty("commit").GetString()!);
            Assert.Equal(64, result.RootElement.GetProperty("assemblySha256").GetString()!.Length);
            Assert.Contains("offline evidence test", File.ReadAllText(Path.Combine(path, "stack-log.txt")));
            var input = File.ReadLines(Path.Combine(path, "events.jsonl")).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .First(row => row.GetProperty("kind").GetString() == "mcp-input");
            Assert.Equal("tools/list", input.GetProperty("method").GetString());
            Assert.True(input.GetProperty("atMs").GetDouble() >= 0);
            Assert.NotEmpty(File.ReadLines(Path.Combine(path, "frames.jsonl")));
            Assert.Contains(File.ReadLines(Path.Combine(path, "messages.jsonl")), line => line.Contains("payloadHex"));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task SupervisorReapsOwnWorkerThatIgnoresClientEof()
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = Path.Combine(Path.GetTempPath(), "cozmo-mcp-supervisor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var child = new System.Diagnostics.ProcessStartInfo("powershell.exe") { WorkingDirectory = path };
            child.ArgumentList.Add("-NoProfile"); child.ArgumentList.Add("-NonInteractive"); child.ArgumentList.Add("-Command");
            child.ArgumentList.Add("Start-Sleep -Seconds 60");
            using var input = new MemoryStream();
            using var output = new MemoryStream();
            using var errors = new MemoryStream();
            int code = await SessionProcessSupervisor.RunAsync(path, [], child, input, output, errors,
                shutdownGrace: TimeSpan.FromMilliseconds(250)).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.NotEqual(0,code);
            using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(path,"result.json")));
            Assert.Contains("worker failed to exit",metadata.RootElement.GetProperty("supervisorError").GetString());
            int pid=metadata.RootElement.GetProperty("workerPid").GetInt32();
            try { using var process=System.Diagnostics.Process.GetProcessById(pid); Assert.True(process.HasExited); }
            catch(ArgumentException) { }
        }
        finally { Directory.Delete(path,true); }
    }

    private sealed class RetainedClientInput : Stream
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead=>true; public override bool CanSeek=>false; public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush()=>throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite,cancellationToken);
            return 0;
        }
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }

    [Fact]
    public async Task SameClientReplacementReapsOwnWorkerEvenIfOldInputNeverCloses()
    {
        if(!OperatingSystem.IsWindows())return;
        Assert.NotNull(McpClientReplacementLease.CurrentWindowsParentIdentity());
        string root=Path.Combine(Path.GetTempPath(),"cozmo-mcp-replacement-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string scope=Guid.NewGuid().ToString("N"), journal=Path.Combine(root,"old");
        using var oldStop=new CancellationTokenSource();
        using var input=new RetainedClientInput();using var output=new MemoryStream();using var errors=new MemoryStream();
        Task<int>? oldRun=null;
        try
        {
            var oldLease=await McpClientReplacementLease.AcquireWindowsAsync(root,scope,oldStop.Cancel,oldStop.Token);
            var child=new System.Diagnostics.ProcessStartInfo("powershell.exe");
            child.ArgumentList.Add("-NoProfile");child.ArgumentList.Add("-NonInteractive");child.ArgumentList.Add("-Command");
            child.ArgumentList.Add("Start-Sleep -Seconds 60");
            async Task<int> RunOld()
            {
                using(oldLease) return await SessionProcessSupervisor.RunAsync(journal,[],child,input,output,errors,oldStop.Token,
                    shutdownGrace:TimeSpan.FromMilliseconds(250),cancellationReason:()=>"same-client MCP replacement");
            }
            // Start the supervisor itself directly. Its dedicated stdin feeder starts the held
            // read; don't queue another pool work item before even starting the subprocess.
            oldRun=RunOld();
            var first=await Task.WhenAny(input.Started.Task,oldRun).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(input.Started.Task,first);
            using(var unrelated=await McpClientReplacementLease.AcquireWindowsAsync(root,scope+"-other-client",()=>{},CancellationToken.None))
                Assert.False(oldStop.IsCancellationRequested);
            var newStop=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var newLease=await McpClientReplacementLease.AcquireWindowsAsync(root,scope,()=>newStop.TrySetResult(),CancellationToken.None,TimeSpan.FromSeconds(8));
            // New lease not granted until the old worker's journal is finalized and its process reaped.
            Assert.NotEqual(0,await oldRun.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(oldStop.IsCancellationRequested);
            using var metadata=JsonDocument.Parse(File.ReadAllText(Path.Combine(journal,"result.json")));
            Assert.Equal("same-client MCP replacement",metadata.RootElement.GetProperty("supervisorCloseReason").GetString());
            Assert.Contains("closing: same-client MCP replacement",File.ReadAllText(Path.Combine(journal,SessionProcessSupervisor.SupervisorJournalName)));
            Assert.Contains("worker failed to exit",metadata.RootElement.GetProperty("supervisorError").GetString());
            int pid=metadata.RootElement.GetProperty("workerPid").GetInt32();
            try{using var worker=System.Diagnostics.Process.GetProcessById(pid);Assert.True(worker.HasExited);}
            catch(ArgumentException){}
            Assert.False(newStop.Task.IsCompleted); // old event was reset at ownership change
            var third=McpClientReplacementLease.AcquireWindowsAsync(root,scope,()=>{},CancellationToken.None,TimeSpan.FromSeconds(8));
            await newStop.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(third.IsCompleted); // successor is gated on its own predecessor's exclusive lease
            newLease.Dispose();
            using var thirdLease=await third.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            oldStop.Cancel();if(oldRun is not null)await oldRun.WaitAsync(TimeSpan.FromSeconds(8));
            Directory.Delete(root,true);
        }
    }

    [Fact]
    public async Task ClientEofCancelsOuterSessionBeforeRetiringChannel()
    {
        using var rig=new M4ControlTests.Rig();
        using var bridge=new CozmoBridge(rig.Robot);
        using var outer=new CancellationTokenSource();
        using var input=new StringReader("");
        using var output=new StringWriter();
        await new CozmoMcpServer(bridge,channel:true).RunAsync(input,output,outer.Token,outer.Cancel)
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(outer.IsCancellationRequested);
    }

    [Fact]
    public async Task SupervisorRecordsUnexpectedExitAndReconstructsDecodedJournal()
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = Path.Combine(Path.GetTempPath(), "cozmo-mcp-supervisor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var raw = FrameCodec.Encode(Frame.Single(new SubMessage(ReliableMessageType.SingleReliableMessage,
                new MotorActionAck { ActionId = 37 }.ToBytes(), 900), 1));
            var child = new System.Diagnostics.ProcessStartInfo("powershell.exe") { WorkingDirectory = path };
            child.ArgumentList.Add("-NoProfile"); child.ArgumentList.Add("-NonInteractive"); child.ArgumentList.Add("-Command");
            child.ArgumentList.Add("""[IO.File]::WriteAllText('result.json','{"status":"running"}'); [IO.File]::WriteAllText('frames.jsonl',$env:COZMO_TEST_RAW_FRAME + [Environment]::NewLine + '{'); [Console]::Out.WriteLine('protocol'); [Console]::Error.WriteLine('fatal test diagnostic'); exit 23""");
            child.Environment["COZMO_TEST_RAW_FRAME"] = JsonSerializer.Serialize(new { atMs = 1.0, outbound = false, rawBase64 = Convert.ToBase64String(raw) });
            using var input = new MemoryStream();
            using var output = new MemoryStream();
            using var errors = new MemoryStream();
            Assert.Equal(23, await SessionProcessSupervisor.RunAsync(path, [], child, input, output, errors));
            using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "result.json")));
            Assert.Equal("error", result.RootElement.GetProperty("status").GetString());
            Assert.Equal(23, result.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal(1, result.RootElement.GetProperty("invalidFrameRows").GetInt32());
            Assert.Contains("fatal test diagnostic", result.RootElement.GetProperty("stderrTail").GetString());
            Assert.Contains("fatal test diagnostic", File.ReadAllText(Path.Combine(path, SessionProcessSupervisor.StderrName)));
            Assert.Equal("protocol", Encoding.UTF8.GetString(output.ToArray()).Trim());
            Assert.DoesNotContain("fatal", Encoding.UTF8.GetString(output.ToArray()));
            Assert.Contains("fatal test diagnostic", Encoding.UTF8.GetString(errors.ToArray()));
            Assert.Contains(File.ReadLines(Path.Combine(path, "messages.jsonl")), line => line.Contains("payloadHex"));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task CameraAnnotatesTheProcessedCaptureEvenWhenANewerImageHasTheSameTimestamp()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        Assert.True((await client.Tool("get_camera_image", new {})).GetProperty("result").GetProperty("isError").GetBoolean());

        f.Add();
        f.Head = 0.02f;
        ProcessedCameraCapture? capture = null;
        for (uint id = 690; id <= 700; id++)
        {
            f.Motors();
            f.Image(id, cube: true);
            capture = Assert.IsType<ProcessedCameraCapture>(f.M.Vision.LastResult?.CameraCapture);
            if (capture?.Objects.Any(o => o.Family == (uint)ObjectFamily.LightCube) == true) break;
        }
        Assert.NotNull(capture);
        uint stamp = capture.Frame.Timestamp;
        var cube = Assert.Single(capture.Objects.Where(o => o.Family == (uint)ObjectFamily.LightCube));
        f.M.Vision.Enabled = false;
        f.Rig.CameraGrayFrame(701, stamp, Enumerable.Repeat((byte)130, 320*240).ToArray());

        // Same-timestamp app events with no provenance in the vision result must not attach.
        f.Rig.Engine.PublishRobotObservedFace(new(7,stamp,cube.Pose,new FaceRect(20,30,40,50),"Ada",[],[],[],[]));
        f.Rig.Engine.DrainAppDelivery();
        var plain = await client.Tool("get_camera_image", new {});
        var latest = Data(plain);
        Assert.Equal(701u, latest.GetProperty("imageId").GetUInt32());
        Assert.False(latest.GetProperty("visionProcessed").GetBoolean());
        Assert.Empty(latest.GetProperty("objects").EnumerateArray());

        var annotated = await client.Tool("get_camera_image", new { annotate = true });
        var metadata = Data(annotated);
        Assert.Equal(capture.Frame.ImageId, metadata.GetProperty("imageId").GetUInt32());
        Assert.Equal(701u, metadata.GetProperty("latestReceivedImageId").GetUInt32());
        Assert.Equal(stamp, metadata.GetProperty("robotTimestamp").GetUInt32());
        Assert.Equal(0.02, metadata.GetProperty("headAngleRad").GetDouble(), 5);
        Assert.True(metadata.GetProperty("visionProcessed").GetBoolean());
        Assert.Empty(metadata.GetProperty("faces").EnumerateArray());
        Assert.Equal(cube.ObjectId, Assert.Single(metadata.GetProperty("objects").EnumerateArray()).GetProperty("worldObjectId").GetUInt32());

        var png = annotated.GetProperty("result").GetProperty("content")[1];
        Assert.Equal("image", png.GetProperty("type").GetString());
        Assert.Equal("image/png", png.GetProperty("mimeType").GetString());
        var drawn = StbImageSharp.ImageResult.FromMemory(Convert.FromBase64String(png.GetProperty("data").GetString()!), StbImageSharp.ColorComponents.RedGreenBlue);
        Assert.Equal((320,240), (drawn.Width,drawn.Height));
        int at = (Math.Clamp((int)cube.ImageY,0,239)*320 + Math.Clamp((int)cube.ImageX,0,319))*3;
        Assert.Equal(new byte[]{255,180,0}, drawn.Data[at..(at+3)]);

        f.Motors();
        f.Image(702);
        metadata = Data(await client.Tool("get_camera_image", new { annotate = true }));
        Assert.Equal(702u, metadata.GetProperty("imageId").GetUInt32());
        Assert.True(metadata.GetProperty("visionProcessed").GetBoolean());
        Assert.Empty(metadata.GetProperty("objects").EnumerateArray());

        f.Rig.Engine.Robots.RemoveRobot(CozmoEngine.RobotId, wasConnecting: false);
        Assert.True((await client.Tool("get_camera_image", new {})).GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.True((await client.Tool("get_camera_image", new {annotate="yes"})).GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task LongPollWakesOnDeliverySupportsConcurrentReadersAndDoesNotLoseAlreadyArrivedEvents()
    {
        using var f=new Fixture();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);
        await client.Initialize();
        long cursor=bridge.ReadEvents().GetProperty("cursor").GetInt64();
        int first=await client.Send("tools/call",new {name="read_events",arguments=new {since=cursor,waitMs=30000}});
        int second=await client.Send("tools/call",new {name="read_events",arguments=new {since=cursor,waitMs=30000}});
        Assert.True((await client.Request("ping",new {})).TryGetProperty("result",out _));
        f.Rig.Engine.PublishFaceIdReport(0x4B,new NativeDeletedFace(7));
        f.Rig.Engine.DrainAppDelivery();
        Assert.Single(Data(await client.Receive(first)).GetProperty("events").EnumerateArray());
        Assert.Single(Data(await client.Receive(second)).GetProperty("events").EnumerateArray());
        Assert.Single(Data(await client.Tool("read_events",new {since=cursor,waitMs=30000})).GetProperty("events").EnumerateArray());
        long latest=bridge.ReadEvents().GetProperty("cursor").GetInt64();
        Assert.Empty(Data(await client.Tool("read_events",new {since=latest,waitMs=10})).GetProperty("events").EnumerateArray());
        int cancel=await client.Send("tools/call",new {name="read_events",arguments=new {since=latest,waitMs=30000}});
        await client.Notify("notifications/cancelled",new {requestId=cancel});
        Assert.Equal(-32800,(await client.Receive(cancel)).GetProperty("error").GetProperty("code").GetInt32());
        foreach(int invalid in new[]{-1,30001})
            Assert.True((await client.Tool("read_events",new {waitMs=invalid})).GetProperty("result").GetProperty("isError").GetBoolean());
        var pending=bridge.ReadEventsAsync(latest,30000);
        bridge.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(()=>pending);
    }

    [Fact]
    public async Task StateReportsChargingLocatedChargerAndRobotRelativeFaceAndCubePoses()
    {
        using var f=new Fixture();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);
        await client.Initialize();
        f.Rig.State(RobotStatusFlag.IsCharging | RobotStatusFlag.IsOnCharger | RobotStatusFlag.HeadInPos);
        using var main=new Pose3d(f.Robot.GetCheckedMainPose());
        var charger=new ObservableObject(27,ObjectType.Charger_Basic,ChargerGeometry.Markers)
        {
            Pose=new Pose3d(Cozmo.Robot.Vision.Rotation3d.Identity,new Vec3(300,40,0),parent:main),
            OriginId=f.Robot.CurrentOriginId,PoseState=PoseState.Known,
        };
        var cube=new ObservableObject(28,ObjectType.Block_LIGHTCUBE1,CubeGeometry.CubeMarkers(ObjectType.Block_LIGHTCUBE1))
        {
            Pose=new Pose3d(Rotation3d.Identity,new Vec3(30,40,22),parent:main),
            OriginId=f.Robot.CurrentOriginId,PoseState=PoseState.Known,
        };
        f.M.World.AddLocatedObject(charger);f.M.World.AddLocatedObject(cube);
        var face=new TrackedFace(new DetectedFace(-7,new(100,50,50,50)),f.Robot.StoredState!.Timestamp)
        { HeadPose=new Pose3d(Rotation3d.Identity,new Vec3(100,0,60),parent:main) };
        Assert.NotNull(f.M.Vision.Faces.AddOrUpdateFace(face,main,false));
        var state=Data(await client.Tool("get_state",new {}));
        Assert.True(state.GetProperty("isCharging").GetBoolean());
        Assert.Equal(27u,Assert.Single(state.GetProperty("knownChargers").EnumerateArray(), c => c.GetProperty("worldObjectId").GetUInt32()==27).GetProperty("worldObjectId").GetUInt32());
        var relative=Assert.Single(state.GetProperty("knownCubes").EnumerateArray()).GetProperty("relative");
        Assert.Equal(50,relative.GetProperty("distanceMm").GetDouble(),3);
        Assert.Equal(53.130102,relative.GetProperty("bearingDeg").GetDouble(),3);
        Assert.Equal(100,Assert.Single(state.GetProperty("knownFaces").EnumerateArray()).GetProperty("relative").GetProperty("distanceMm").GetDouble(),3);
    }

    [Theory]
    [InlineData("compact")]
    [InlineData("full")]
    public async Task ActionDuringContainsNamedRobotPlaybackReportsAndOffTreadsTransitions(string detail)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);
        await client.Initialize();
        int action=await client.Send("tools/call",new {name="head",arguments=new {radians=.4f,duringDetail=detail}});
        var clip=f.Rig.Robot.Animations.Library!.GetClip("anim_reacttocliff_pickup_03");
        var ticket=f.Rig.Robot.Animations.PlayTracked(clip)!;
        Assert.DoesNotContain(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="animation-started");
        // Feed the engine's public-delivery seam before retiring the action.
        f.Rig.Engine.PublicRoute!(new AnimationStarted{AnimId=ticket.Tag});
        f.Rig.Engine.PublicRoute!(new AnimationEnded{AnimId=ticket.Tag});
        f.Rig.Robot.Animations.Stop();
        f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.OnTreads,OffTreadsState.InAir);
        f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.InAir,OffTreadsState.OnTreads);
        f.Rig.Engine.DrainAppDelivery();
        await client.Notify("notifications/cancelled",new {requestId=action});
        f.Rig.Tick();
        var during = Data(await client.Receive(action)).GetProperty("during");
        var events = during.GetProperty("events").EnumerateArray().ToArray();
        if (detail == "full")
        {
            Assert.False(during.TryGetProperty("animations", out _));
            foreach (string type in new[] { "animation-started", "animation-ended", "animation-aborted" })
                Assert.Equal(clip.Name, Assert.Single(events, e => e.GetProperty("type").GetString() == type)
                    .GetProperty("payload").GetProperty("name").GetString());
        }
        else
        {
            var pair = Assert.Single(during.GetProperty("animations").EnumerateArray());
            Assert.Equal(clip.Name, pair.GetProperty("name").GetString());
            Assert.Equal("ended", pair.GetProperty("result").GetString());
            Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() is "animation-started" or "animation-ended");
            var abort = Assert.Single(events, e => e.GetProperty("type").GetString() == "animation-aborted");
            Assert.Equal(clip.Name, abort.GetProperty("payload").GetProperty("name").GetString());
        }
        Assert.Equal(2, events.Count(e => e.GetProperty("type").GetString() == "off-treads-changed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyRobotAnimationEndKeepsNativeSuccessButReportsCutoffToClientAndNarration(bool trace)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        var lines=new List<string>();
        using var narration=new Cozmo.Conformance.LiveNarration(lines.Add,()=>f.Rig.Engine.Timer.TimeStampMs,automaticFlush:false);
        narration.AttachEngine(f.Rig.Engine);narration.AttachRobot(f.Rig.Robot);
        await using var client=new Client(bridge);
        await client.Initialize();
        int mark=f.Rig.Mark();
        int call=await client.Send("tools/call",new {name="animation",arguments=new {trigger="CozmoSaysSpeakLoop",loops=1}});
        for(int i=0;i<20&&!f.Rig.SentSince(mark).OfType<StartOfAnimation>().Any();i++)f.Rig.Tick();
        byte tag=Assert.Single(f.Rig.SentSince(mark).OfType<StartOfAnimation>()).AnimId;
        f.Rig.Data(new AnimationStarted{AnimId=tag});f.Rig.Tick();
        if(trace) {f.Rig.Data(new PrintTrace{FormatId=6,NameId=379,Level=2,Args=[707,747]});f.Rig.Tick();}
        Assert.Empty(f.Rig.SentSince(mark).OfType<EndOfAnimation>());
        f.Rig.Data(new AnimationEnded{AnimId=tag});f.Rig.Tick();
        var reply=await client.Receive(call);
        var result=Data(reply);
        Assert.Equal(0u,result.GetProperty("engineResult").GetUInt32());
        Assert.Equal("SUCCESS",result.GetProperty("engineResultName").GetString());
        Assert.True(result.GetProperty("truncatedByRobot").GetBoolean());
        Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(tag,result.GetProperty("report").GetProperty("playbackTag").GetByte());
        var issue=Assert.Single(result.GetProperty("playbackIssues").EnumerateArray());
        Assert.Equal(tag,issue.GetProperty("tag").GetByte());
        Assert.True(issue.GetProperty("endedBeforeEndSent").GetBoolean());
        Assert.Equal(trace?1:0,issue.GetProperty("traces").GetArrayLength());
        f.Rig.Engine.DrainAppDelivery();narration.Flush();
        Assert.Contains(lines,line=>line.Contains("cut off by robot buffer"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectEndOutsideSchedulerCountsOnlyWhenItsSendSucceeds(bool succeeds)
    {
        using var f=new Fixture(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new Client(bridge);
        await client.Initialize();
        int mark=f.Rig.Mark();
        int call=await client.Send("tools/call",new {name="animation",arguments=new {trigger="CozmoSaysSpeakLoop",loops=1}});
        for(int i=0;i<20&&!f.Rig.SentSince(mark).OfType<StartOfAnimation>().Any();i++)f.Rig.Tick();
        byte tag=Assert.Single(f.Rig.SentSince(mark).OfType<StartOfAnimation>()).AnimId;
        f.Rig.Data(new AnimationStarted{AnimId=tag});f.Rig.Tick();
        if(!succeeds)f.Robot.SendFault=m=>m is EndOfAnimation?false:null;
        f.Rig.Robot.EndAnimation();
        Assert.Equal(succeeds?1:0,f.Rig.SentSince(mark).OfType<EndOfAnimation>().Count());
        f.Rig.Data(new AnimationEnded{AnimId=tag});f.Rig.Tick();
        var reply=await client.Receive(call);
        var result=Data(reply);
        Assert.Equal(0u,result.GetProperty("engineResult").GetUInt32());
        Assert.Equal(!succeeds,result.GetProperty("truncatedByRobot").GetBoolean());
        Assert.Equal(!succeeds,reply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(succeeds?0:1,result.GetProperty("playbackIssues").GetArrayLength());
    }

    [Fact]
    public async Task TurnToCubePublishesItsOwnInteractionCompletionInTheReply()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        f.Add(7);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int call = await client.Send("tools/call", new
        {
            name = "turn-to-cube",
            arguments = new { objectId = 7, maximumTurnRadians = 3.14 }
        });
        var action = Assert.IsType<Cozmo.Robot.Vision.NativeTurnTowardsObjectRunner>(f.Robot.ActionList.GetCurrentAction());
        for (int i = 0; i < 60 && !action.DestructionObserved; i++) f.Motors();
        var reply = Data(await client.Receive(call));
        Assert.Equal(0u, reply.GetProperty("engineResult").GetUInt32());
        var completion = Assert.Single(reply.GetProperty("during").GetProperty("events").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "action-completed" &&
                e.GetProperty("payload").GetProperty("completion").GetProperty("tag").GetUInt32() == action.Tag))
            .GetProperty("payload").GetProperty("completion");
        Assert.Equal(0x2C, completion.GetProperty("actionType").GetInt32());
        Assert.Equal(0, completion.GetProperty("completionVariant").GetInt32());
        var payload = completion.GetProperty("objectInteraction");
        Assert.Equal(7u, payload.GetProperty("word0").GetUInt32());
        for (int i = 1; i <= 4; i++) Assert.Equal(0u, payload.GetProperty($"word{i}").GetUInt32());
        Assert.Equal(1, payload.GetProperty("count").GetInt32());
        Assert.False(payload.GetProperty("flag").GetBoolean());
    }

    [Fact]
    public async Task RollAdvancingPastAnIgnoredApproachFailureMarksItsCheckHistorical()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        f.Add(x: 500);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int call = await client.Send("tools/call", new { name = "roll", arguments = new { objectId = 7 } });
        var root = Assert.IsType<Cozmo.Robot.Manipulation.NativeDriveToRollRunner>(f.Robot.ActionList.GetCurrentAction());
        root.Drive!.Initialized = true; // post-route final geometric comparison
        f.Rig.Tick();
        Assert.Equal(0x04000001u, root.Drive.State);
        Assert.NotNull(root.Drive.Action.LastPreActionCheckForDiagnostics);
        await client.Notify("notifications/cancelled", new { requestId = call });
        f.Rig.Tick();
        var data = Data(await client.Receive(call));
        var completion = Assert.Single(data.GetProperty("during").GetProperty("events").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "action-completed" &&
                e.GetProperty("payload").GetProperty("completion").GetProperty("tag").GetUInt32() == root.Tag))
            .GetProperty("payload").GetProperty("completion");
        Assert.Equal(0x1F, completion.GetProperty("actionType").GetInt32());
        Assert.Equal(7u, completion.GetProperty("objectInteraction").GetProperty("word0").GetUInt32());
        var why = data.GetProperty("why");
        Assert.True(why.GetProperty("snapshot").GetProperty("poseCheck").GetProperty("superseded").GetBoolean());
        Assert.Equal(data.GetProperty("detail").GetString(), why.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task FirmwareDockSignalIsReportedAsAnUntaggedObservationNotACancelCause()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int call = await client.Send("tools/call", new { name = "head", arguments = new { radians = .2 } });
        f.Rig.Tick();
        f.Rig.Data(new PickAndPlaceResult { Field0 = 123, Field1 = false, Field2 = -7, Field3 = 0 });
        f.Rig.Tick();
        await client.Notify("notifications/cancelled", new { requestId = call });
        f.Rig.Tick();
        var data = Data(await client.Receive(call));
        var why = data.GetProperty("why");
        var docking = why.GetProperty("snapshot").GetProperty("docking");
        Assert.Equal(-7, docking.GetProperty("dockingResult").GetSByte());
        Assert.False(docking.GetProperty("success").GetBoolean());
        Assert.Contains("not proof", docking.GetProperty("correlation").GetString());
        Assert.Equal(data.GetProperty("detail").GetString(), why.GetProperty("hint").GetString());
    }

    [Theory]
    [InlineData("pickup")]
    [InlineData("roll")]
    [InlineData("stack")]
    [InlineData("go-to-pose")]
    public async Task RefusedActionsExplainAdmissionWithoutInventingAnEngineCheck(string command)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        f.Robot.ActionList.ExternalActionsDisabled = true;
        object args = command == "go-to-pose" ? new { xMm = 100, yMm = 0, angleRadians = 0 } : new { objectId = 999 };
        var reply = await client.Tool(command, args);
        Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        var data = Data(reply);
        Assert.False(data.GetProperty("admitted").GetBoolean());
        Assert.False(data.GetProperty("why").GetProperty("checkAvailable").GetBoolean());
        Assert.Equal(data.GetProperty("detail").GetString(), data.GetProperty("why").GetProperty("hint").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("why").GetProperty("engineResultName").ValueKind);
    }

    private static JsonElement Data(JsonElement reply)
    {
        var result = reply.GetProperty("result");
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(result.GetProperty("structuredContent").GetRawText()),
            System.Text.Json.Nodes.JsonNode.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!)));
        return result.GetProperty("structuredContent");
    }

    [Fact]
    public async Task QuietDefaultRecordsOnlyDeliveredSuccessfulCompletions()
    {
        using var f = new Fixture();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize(normal: false);
        int mark = f.Rig.Mark();
        int call = await client.Send("tools/call", new { name = "head", arguments = new { radians = 0.23 } });
        f.Rig.Tick();
        var motor = Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadAngle>());
        f.Rig.Data(new MotorActionAck { ActionId = motor.ActionId });
        f.Rig.Tick();
        f.Rig.State(RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos, head: 0.23f);
        var reply = Data(await client.Receive(call));
        Assert.Equal(0u, reply.GetProperty("engineResult").GetUInt32());
        Assert.Contains("engineResult 0", reply.GetProperty("summary").GetString());
        Assert.True(Encoding.UTF8.GetByteCount(reply.GetRawText()) < 4096);
        var page = Data(await client.Tool("read_events", new { since = 0, types = new[] { "action-completed" } }));
        Assert.NotEmpty(page.GetProperty("events").EnumerateArray());
        var quiet = Data(await client.Tool("get_context", new { since = 0 }));
        await client.Tool("set-verbosity", new { verbosity = "normal" });
        var normal = Data(await client.Tool("get_context", new { since = 0 }));
        Assert.DoesNotContain(quiet.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "action-completed");
        Assert.Contains(normal.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "action-completed");
        var full = Data(await client.Tool("head", new { radians = "invalid", detail = true }));
        Assert.False(full.TryGetProperty("summary", out _));
        await client.Tool("set-verbosity", new { verbosity = "quiet" });
        var failure = Data(await client.Tool("head", new { radians = "invalid" }));
        Assert.Contains("radians", failure.GetProperty("summary").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StillImageDefaultWaitsForPostMotionCaptureAndReportsTimeout()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize(normal: false);
        f.Motors(RobotStatusFlag.IsMoving | RobotStatusFlag.AreWheelsMoving);
        f.Image(5000);
        var moving = Data(await client.Request("tools/call", new { name = "get_camera_image", arguments = new { waitForStill = false } }));
        Assert.True(moving.GetProperty("movingAtCapture").GetBoolean());
        int call = await client.Send("tools/call", new { name = "get_camera_image", arguments = new { } });
        var pending = client.Receive(call);
        Assert.False(pending.IsCompleted);
        f.Motors(RobotStatusFlag.IsMoving | RobotStatusFlag.AreWheelsMoving);
        f.Image(5001);
        Assert.False(pending.IsCompleted);
        f.Motors();
        f.Image(5002); // At the first observed still state, not strictly after it.
        Assert.False(pending.IsCompleted);
        f.Motors();
        f.Image(5003);
        uint stamp = f.Robot.StoredState!.Timestamp;
        var settled = Data(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(5003u, settled.GetProperty("imageId").GetUInt32());
        Assert.Equal(stamp, settled.GetProperty("captureRobotTimestamp").GetUInt32());
        Assert.False(settled.GetProperty("movingAtCapture").GetBoolean());
        Assert.True(settled.GetProperty("ageMs").GetDouble() >= 0);
        // A long still interval leaves many eligible frames in the retention queue.
        // An already-still request must use the newest capture, not the 24-frame-old one.
        for (uint image = 6000; image < 6026; ++image)
        {
            f.Motors();
            f.Image(image);
        }
        var latest = Data(await client.Request("tools/call", new { name = "get_camera_image", arguments = new { } }));
        Assert.Equal(6025u, latest.GetProperty("imageId").GetUInt32());
        Assert.Equal(6025u, latest.GetProperty("latestReceivedImageId").GetUInt32());
        Assert.False(latest.GetProperty("movingAtCapture").GetBoolean());
        // The immediately previous still frame has a matching vision commit;
        // a later unprocessed raw image must not lose its annotation or use a moving frame.
        f.M.Vision.Enabled = false;
        f.Motors();
        f.Rig.CameraGrayFrame(6026, f.Robot.StoredState!.Timestamp, Enumerable.Repeat((byte)150, 320*240).ToArray());
        var annotatedStill = Data(await client.Request("tools/call", new { name = "get_camera_image", arguments = new { annotate = true } }));
        Assert.Equal(6025u, annotatedStill.GetProperty("imageId").GetUInt32());
        Assert.Equal(6026u, annotatedStill.GetProperty("latestReceivedImageId").GetUInt32());
        Assert.True(annotatedStill.GetProperty("visionProcessed").GetBoolean());
        Assert.False(annotatedStill.GetProperty("movingAtCapture").GetBoolean());
        f.Motors(RobotStatusFlag.IsMoving | RobotStatusFlag.AreWheelsMoving);
        f.Image(5004);
        var timeout = (await client.Request("tools/call", new { name = "get_camera_image", arguments = new { } })).GetProperty("result");
        Assert.True(timeout.GetProperty("isError").GetBoolean());
        Assert.Contains("No verified still camera image", timeout.GetProperty("structuredContent").GetProperty("error").GetString());
    }

    // A duplex, line-oriented in-process MCP client. Every call crosses serialized JSON-RPC.
    // The channel readers remain open while awaiting replies, as a stdio client does.
    internal sealed class Client : IAsyncDisposable
    {
        internal readonly LineReader Input = new();
        private readonly LineWriter output = new();
        private readonly Task server;
        private readonly Dictionary<int, JsonElement> deferred = new();
        private int nextId;
        internal Client(CozmoBridge bridge, bool channel = false, McpToolProfile profile=McpToolProfile.Full) => server = new CozmoMcpServer(bridge, channel: channel,toolProfile:profile).RunAsync(Input, output);
        internal async Task Initialize(bool normal = true)
        {
            var reply = await Request("initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "offline-test", version = "1" } });
            Assert.Equal("2025-11-25", reply.GetProperty("result").GetProperty("protocolVersion").GetString());
            await Notify("notifications/initialized", new { });
            if (normal) await Tool("set-verbosity", new { verbosity = "normal" });
        }
        internal async Task<int> Send(string method, object parameters)
        {
            int id = ++nextId;
            await Input.Lines.Writer.WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
            // Sending and dispatch run inline up to the native task's first await.
            // Wait for the server to read this request before the fixture advances time.
            await Input.WaitRead();
            return id;
        }
        internal async Task Notify(string method, object parameters)
        {
            await Input.Lines.Writer.WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters }));
            await Input.WaitRead();
        }
        internal async Task<JsonElement> Request(string method, object parameters) => await Receive(await Send(method, parameters));
        internal Task<JsonElement> Tool(string name, object arguments)
        {
            if (name is "get_camera_image" or "look-around" or "approach-image-point")
            {
                var args = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(arguments))!.AsObject();
                if (!args.ContainsKey("waitForStill")) args["waitForStill"] = false;
                arguments = args;
            }
            return Request("tools/call", new { name, arguments });
        }
        internal async Task<JsonElement> NextAfterRequest(string method, object parameters)
        {
            await Send(method, parameters);
            return await Next();
        }
        internal async Task<JsonElement> Next() => JsonSerializer.Deserialize<JsonElement>(await output.Lines.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        internal async Task<JsonElement> Receive(int id)
        {
            if (deferred.Remove(id, out var saved)) return saved;
            while (true)
            {
                var reply = await Next();
                int replyId = reply.GetProperty("id").GetInt32();
                if (replyId == id) return reply;
                deferred.Add(replyId, reply);
            }
        }
        public async ValueTask DisposeAsync()
        {
            Input.Lines.Writer.TryComplete();
            await server.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    internal sealed class LineReader : TextReader
    {
        internal readonly Channel<string> Lines = Channel.CreateUnbounded<string>(new() { AllowSynchronousContinuations = true });
        private readonly Channel<bool> read = Channel.CreateUnbounded<bool>();
        public override async ValueTask<string?> ReadLineAsync(CancellationToken token)
        {
            // Reaching the next read proves dispatch of the preceding line has completed
            // or suspended on its pending native action.
            read.Writer.TryWrite(true);
            try { return await Lines.Reader.ReadAsync(token); }
            catch (ChannelClosedException) { return null; }
        }
        internal async Task WaitRead()
        {
            // Consume initial read first, then dispatch acknowledgement on next read.
            if (!started) { await read.Reader.ReadAsync(); started = true; }
            await read.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        private bool started;
    }

    private sealed class LineWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        internal readonly Channel<string> Lines = Channel.CreateUnbounded<string>();
        public override Task WriteLineAsync(ReadOnlyMemory<char> value, CancellationToken token = default) => Lines.Writer.WriteAsync(value.ToString(), token).AsTask();
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
    }
}
