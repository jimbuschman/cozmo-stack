using System.Security.Cryptography;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using StbImageSharp;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;
using Client = Cozmo.Protocol.Tests.McpServerTests.Client;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class ColorCameraMcpTests
{
    [Fact]
    public async Task ToggleOnlySendsTheNativeColorFlagAndRgbMarkerFrameKeepsItsAnnotation()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int mark = f.Rig.Mark();
        int modes = f.M.Vision.ModeEnableMask;
        Assert.True(Data(await client.Tool("set_camera_color", new { enabled = true })).GetProperty("report").GetProperty("enabled").GetBoolean());
        Assert.Equal(new byte[] { 0x66, 1 }, Assert.Single(f.Rig.SentSince(mark).OfType<EnableColorImages>()).ToBytes());
        Assert.DoesNotContain(f.Rig.SentSince(mark), message => message is ImageRequest);
        Assert.Equal(modes, f.M.Vision.ModeEnableMask);

        f.Add();
        var reports = new List<RobotObservedObjectReport>();
        f.Rig.Engine.RobotObservedObject += reports.Add;
        // The source pose confirmer needs repeated sightings before 0x44 publishes.
        for (uint frameId = 188; frameId < 198 && reports.Count == 0; frameId++)
        {
            f.Motors();
            f.Image(frameId, cube: true, color: true);
        }
        Assert.NotEmpty(f.M.Vision.LastResult!.Markers);
        var frame = await client.Tool("get_camera_image", new { annotate = true });
        var metadata = Data(frame);
        Assert.True(metadata.GetProperty("isColor").GetBoolean());
        Assert.Equal(2, metadata.GetProperty("encoding").GetInt32());
        Assert.Contains(reports, report => report.Timestamp == metadata.GetProperty("robotTimestamp").GetUInt32());
        Assert.NotEmpty(metadata.GetProperty("objects").EnumerateArray());
        Assert.True(f.M.Vision.EncodedFrameCache.RgbValid);
        var png = Png(frame);
        Assert.Equal((320, 240), (png.Width, png.Height));
        Assert.Equal(new byte[] { 200, 150, 150 }, png.Data[..3]);
        Assert.Contains(Enumerable.Range(0, png.Data.Length / 3), i =>
            png.Data[3 * i] == 255 && png.Data[3 * i + 1] == 180 && png.Data[3 * i + 2] == 0);

        mark = f.Rig.Mark();
        Assert.False(Data(await client.Tool("set_camera_color", new { enabled = false })).GetProperty("report").GetProperty("enabled").GetBoolean());
        Assert.Equal(new byte[] { 0x66, 0 }, Assert.Single(f.Rig.SentSince(mark).OfType<EnableColorImages>()).ToBytes());
        Assert.DoesNotContain(f.Rig.SentSince(mark), message => message is ImageRequest);
        f.Motors();
        f.Image(210, cube: true);
        Assert.False(Data(await client.Tool("get_camera_image", new { })).GetProperty("isColor").GetBoolean());
    }

    [Fact]
    public async Task HeadlightToolSendsTheRobotSetHeadlightMessage()
    {
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        int mark = f.Rig.Mark();
        Assert.True(Data(await client.Tool("set-headlight", new { enabled = true })).GetProperty("report").GetProperty("enabled").GetBoolean());
        Assert.True(Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadlight>()).Enable);
        Assert.True(f.Rig.Robot.Lights.HeadlightOn);

        mark = f.Rig.Mark();
        Assert.False(Data(await client.Tool("set-headlight", new { enabled = false })).GetProperty("report").GetProperty("enabled").GetBoolean());
        Assert.False(Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadlight>()).Enable);
        Assert.False(f.Rig.Robot.Lights.HeadlightOn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CameraStateAndReconnectRespectMcpSessionPolicy(bool mcp)
    {
        using var f = new Fixture(sourceNvEmpty: true);
        var rig = f.Rig;
        int mark = rig.Mark();
        using var bridge = new CozmoBridge(rig.Robot, mcpCameraSession: mcp);
        await using var client = new Client(bridge);
        await client.Initialize();
        if (mcp) Assert.False(Assert.Single(rig.SentSince(mark).OfType<EnableColorImages>()).Enable);
        else Assert.Empty(rig.SentSince(mark).OfType<EnableColorImages>());
        Assert.Equal(mcp ? "grayscale" : "engine-default",
            Data(await client.Tool("get_context", new { })).GetProperty("current").GetProperty("camera").GetProperty("colorMode").GetString());
        await client.Tool("set_camera_color", new { enabled = false });
        await client.Tool("set-headlight", new { enabled = true });
        var camera = Data(await client.Tool("get_state", new { })).GetProperty("camera");
        Assert.Equal("grayscale", camera.GetProperty("colorMode").GetString());
        Assert.True(camera.GetProperty("irHeadlightOn").GetBoolean());
        var original = rig.Engine.Robot;
        rig.Port.TimedOut = true;
        rig.Port.Raise(Cozmo.Transport.ReceiverMarker.OnDisconnected, M4ControlTests.Rig.RobotEp);
        rig.Tick();
        Assert.Equal("grayscale", Data(await client.Tool("get_state", new { })).GetProperty("camera").GetProperty("colorMode").GetString());
        rig.Port.TimedOut = false;
        mark = rig.Mark();
        rig.ToSynced();
        rig.State(origin: rig.Engine.Robot!.CurrentOriginId);
        Assert.NotSame(original, rig.Engine.Robot);
        if (mcp)
        {
            Assert.False(Assert.Single(rig.SentSince(mark).OfType<EnableColorImages>()).Enable);
            Assert.True(Assert.Single(rig.SentSince(mark).OfType<SetHeadlight>()).Enable);
            rig.State(origin: rig.Engine.Robot.CurrentOriginId);
            Assert.Single(rig.SentSince(mark).OfType<EnableColorImages>());
        }
        else
        {
            Assert.Empty(rig.SentSince(mark).OfType<EnableColorImages>());
            Assert.Empty(rig.SentSince(mark).OfType<SetHeadlight>());
        }
    }

    private static Fixture ColorFixture()=>new(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
        C2=CozmoC2Settings.Baseline with {MarkerGray=true}
    });

    [Fact]
    public async Task OneShotWaitsForFreshStillColorAndRestoresGray()
    {
        using var f=ColorFixture();f.Rig.Robot.SetEnableFreeplayActivity(false);
        using var bridge=new CozmoBridge(f.Rig.Robot,mcpCameraSession:true);
        await using var client=new Client(bridge);await client.Initialize();
        f.Motors();f.Image(600,color:true); // old color frame must not satisfy a new request
        int mark=f.Rig.Mark();
        int call=await client.Send("tools/call",new {name="get_camera_image",arguments=new {color=true,waitForStill=false}});
        var pending=client.Receive(call);
        Assert.True(Assert.Single(f.Rig.SentSince(mark).OfType<EnableColorImages>()).Enable);
        f.Motors();f.Image(601);await Task.Delay(10);
        Assert.False(pending.IsCompleted); // newer grayscale rejected
        f.Motors(RobotStatusFlag.AreWheelsMoving);f.Image(602,color:true);
        await Task.Delay(10);Assert.False(pending.IsCompleted); // moving colour rejected
        f.Motors();
        for(uint i=603;i<620&&!pending.IsCompleted;i++){f.Motors();f.Image(i,color:true);await Task.Delay(10);}
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));var data=Data(reply);
        Assert.True(data.GetProperty("isColor").GetBoolean());
        Assert.True(data.GetProperty("oneShotColorCapture").GetBoolean());
        Assert.True(data.GetProperty("restoredGrayscale").GetBoolean());
        Assert.Equal(2000,data.GetProperty("colorTimeoutMs").GetInt32());
        Assert.InRange(data.GetProperty("imageId").GetUInt32(),603u,619u);
        Assert.False(data.GetProperty("movingAtCapture").GetBoolean());
        Assert.Equal(new byte[]{200,150,150},Png(reply).Data[..3]);
        Assert.Equal(new[]{true,false},f.Rig.SentSince(mark).OfType<EnableColorImages>().Select(x=>x.Enable));
        Assert.False(f.Rig.Robot.CameraSettings.ColorImagesEnabled);
        Assert.Equal("grayscale",Data(await client.Tool("get_state",new {})).GetProperty("camera").GetProperty("colorMode").GetString());
        Assert.DoesNotContain(f.Rig.SentSince(mark),x=>x is ImageRequest);
    }

    [Fact]
    public async Task PersistentColorAndMarkerHoldHavePriorityOverOneShot()
    {
        using var f=ColorFixture();f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot,mcpCameraSession:true);
        await using var client=new Client(bridge);await client.Initialize();
        var camera=f.Rig.Robot.CameraSettings;
        var pending=bridge.GetCameraImageAsync(false,true,CancellationToken.None,color:true);
        Assert.True(camera.ColorImagesEnabled);
        using(var held=camera.BeginC2MarkerGray(f.Robot))
        {
            Assert.False(camera.ColorImagesEnabled);
            var preempt=await Assert.ThrowsAsync<InvalidOperationException>(async()=>await pending);
            Assert.Contains("marker-gray",preempt.Message);
            int mark=f.Rig.Mark();
            var refusal=await client.Tool("get_camera_image",new {color=true});
            Assert.True(refusal.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("marker-gray",refusal.GetRawText());
            var report=Data(await client.Tool("set_camera_color",new {enabled=true})).GetProperty("report");
            Assert.True(report.GetProperty("deferred").GetBoolean());
            Assert.False(camera.ColorImagesEnabled);
            Assert.Empty(f.Rig.SentSince(mark).OfType<EnableColorImages>());
        }
        Assert.True(camera.ColorImagesEnabled);
        int persistentMark=f.Rig.Mark();
        var persistent=bridge.GetCameraImageAsync(false,true,CancellationToken.None,color:true);
        for(uint id=700;id<725&&!persistent.IsCompleted;id++){f.Motors();f.Image(id,color:true);await Task.Delay(7);}
        var image=await persistent.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(image.Metadata.GetProperty("isColor").GetBoolean());
        Assert.False(image.Metadata.GetProperty("oneShotColorCapture").GetBoolean());
        Assert.True(camera.ColorImagesEnabled);
        Assert.Empty(f.Rig.SentSince(persistentMark).OfType<EnableColorImages>());
        using(var held=camera.BeginC2MarkerGray(f.Robot))Assert.False(camera.ColorImagesEnabled);
        Assert.True(camera.ColorImagesEnabled);
    }

    [Fact]
    public async Task CancellationAndTimeoutRestoreGrayAndExplicitModeSupersedesTemporary()
    {
        using var f=ColorFixture();f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot,mcpCameraSession:true);
        var camera=f.Rig.Robot.CameraSettings;
        using(var cancel=new CancellationTokenSource())
        {
            int mark=f.Rig.Mark();var pending=bridge.GetCameraImageAsync(false,true,cancel.Token,color:true);
            cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await pending);
            Assert.Equal(new[]{true,false},f.Rig.SentSince(mark).OfType<EnableColorImages>().Select(x=>x.Enable));
        }
        int timedMark=f.Rig.Mark();
        var timeout=await Assert.ThrowsAsync<InvalidOperationException>(async()=>await bridge.GetCameraImageAsync(false,true,CancellationToken.None,color:true));
        Assert.Contains("2000 ms",timeout.Message);
        Assert.Equal(new[]{true,false},f.Rig.SentSince(timedMark).OfType<EnableColorImages>().Select(x=>x.Enable));
        int explicitMark=f.Rig.Mark();
        var temporary=bridge.GetCameraImageAsync(false,true,CancellationToken.None,color:true);
        camera.EnableColorImages(true);
        var replaced=await Assert.ThrowsAsync<InvalidOperationException>(async()=>await temporary);
        Assert.Contains("persistent camera mode changed",replaced.Message);
        Assert.Equal(new[]{true,true},f.Rig.SentSince(explicitMark).OfType<EnableColorImages>().Select(x=>x.Enable));
        Assert.True(camera.ColorImagesEnabled);
    }

    [Fact]
    public async Task BaselineDoesNotStartOrTemporarilySwitchCameraMode()
    {
        using var f=new Fixture(sourceNvEmpty:true);using var bridge=new CozmoBridge(f.Rig.Robot);
        int mark=f.Rig.Mark();
        var error=await Assert.ThrowsAsync<InvalidOperationException>(async()=>await bridge.GetCameraImageAsync(false,true,CancellationToken.None,color:true));
        Assert.Contains("baseline",error.Message);
        Assert.Empty(f.Rig.SentSince(mark).OfType<EnableColorImages>());
    }

    [Fact]
    public async Task RecordedColorScanReassemblesAsEncodingNineAndReturnsAColorPng()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_COLOR_REPLAY_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        byte[] payload = File.ReadAllBytes(Path.Combine(bundle, "camera", "P1-enable-color-02350.raw.bin"));
        Assert.Equal("73D4721510600E6E664FBC1245AB35D8EDD6FF06F1EB5641A5DDB1159A00000D",
            Convert.ToHexString(SHA256.HashData(payload)));
        Assert.Equal(1, payload[0]);
        using var f = new Fixture(sourceNvEmpty: true);
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        await client.Tool("set_camera_color", new { enabled = true });
        f.Rig.CameraImageFrame(2350, f.Robot.StoredState!.Timestamp, 8, payload);
        var response = await client.Tool("get_camera_image", new { });
        var metadata = Data(response);
        Assert.Equal(9, metadata.GetProperty("encoding").GetInt32());
        Assert.True(metadata.GetProperty("isColor").GetBoolean());
        Assert.Equal(160, f.Rig.Robot.Camera.LastFrame!.JpegWidth);
        var png = Png(response);
        Assert.Equal((320, 240), (png.Width, png.Height));
        Assert.Contains(Enumerable.Range(0, png.Data.Length / 3),
            i => Math.Abs(png.Data[3 * i] - png.Data[3 * i + 2]) >= 12);
    }

    [Fact]
    public async Task StockFaceDetectorStillReportsAFaceFromTheGreyChannelOfRgbChunks()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_FACE_REPLAY_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var input = new CozmoCamera();
        byte[]? pixels = null, calibration = null;
        float head = 0;
        input.FrameReceived += frame =>
        {
            if (frame.Timestamp == 178770 && frame.TryDecodeGray(out var gray, out _))
                pixels = gray!.Pixels.ToArray();
        };
        foreach (string line in File.ReadLines(Path.Combine(bundle, "messages.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (row.GetProperty("outbound").GetBoolean()) continue;
            var message = RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!));
            if (message is NVOpResult { Tag: CameraCalibration.NvEntryTag, Result: 0 } nv)
                calibration ??= nv.Data;
            else if (message is RobotState state && state.Timestamp <= 178770)
                head = state.HeadAngle;
            else if (message is ImageChunk)
                input.Handle(message);
            if (pixels is not null) break;
        }
        Assert.NotNull(pixels);
        Assert.NotNull(calibration);

        using var f = new Fixture(sourceNvEmpty: true, sourceNvRaw: tag => tag == CameraCalibration.NvEntryTag ? calibration : null);
        Assert.IsType<OkaoFaceDetector>(f.M.Vision.FaceDetector);
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Rig.Tick();
        f.M.Vision.Enabled = true;
        f.Head = head;
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new Client(bridge);
        await client.Initialize();
        await client.Tool("set_camera_color", new { enabled = true });
        var reports = new List<RobotObservedFaceReport>();
        f.Rig.Engine.RobotObservedFace += reports.Add;
        for (uint i = 0; i < 12 && reports.Count == 0; i++)
        {
            f.Motors();
            f.NativeCameraFrame(800 + i, pixels, color: true);
            f.Rig.Tick();
        }

        Assert.NotEmpty(reports);
        var image = Data(await client.Tool("get_camera_image", new { annotate = true }));
        Assert.True(image.GetProperty("isColor").GetBoolean());
        uint frameTimestamp = image.GetProperty("robotTimestamp").GetUInt32();
        Assert.Contains(reports, report => report.Timestamp == frameTimestamp);
        Assert.NotEmpty(image.GetProperty("faces").EnumerateArray());
    }

    private static JsonElement Data(JsonElement reply)
    {
        var result = reply.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
        return result.GetProperty("structuredContent");
    }

    private static ImageResult Png(JsonElement reply) => ImageResult.FromMemory(
        Convert.FromBase64String(reply.GetProperty("result").GetProperty("content")[1].GetProperty("data").GetString()!),
        ColorComponents.RedGreenBlue);
}
