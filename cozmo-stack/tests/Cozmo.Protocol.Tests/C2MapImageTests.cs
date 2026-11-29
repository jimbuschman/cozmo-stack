using System.Buffers.Binary;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

/// <summary>C2:map-image: get_map's render draws the existing map state for the LLM. Host-only; nothing measured.</summary>
[Collection("SteppedBehavior missing-report statics")]
public sealed class C2MapImageTests
{
    private static JsonElement Data(JsonElement reply) => reply.GetProperty("result").GetProperty("structuredContent");

    private static (byte[] Png, int Width, int Height, byte[] Pixels) Image(JsonElement reply)
    {
        var image = reply.GetProperty("result").GetProperty("content")[1];
        Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
        byte[] png = Convert.FromBase64String(image.GetProperty("data").GetString()!);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        return (png, width, height, StbImageSharp.ImageResult.FromMemory(png, StbImageSharp.ColorComponents.RedGreenBlue).Data);
    }

    private static byte[] At(byte[] pixels, int width, int x, int y) => pixels.AsSpan((y * width + x) * 3, 3).ToArray();

    [Fact]
    public async Task BaselineKeepsTheOriginalRenderAndListsNoMapImage()
    {
        Assert.Contains(CozmoC2Settings.MapImageName, CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.DoesNotContain(CozmoC2Settings.MapImageName, CozmoC2Settings.Baseline.ActiveExtensions);
        using var f = new Fixture(sourceNvEmpty: true);
        f.Motors();
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        var reply = await client.Tool("get_map", new { render = true });
        var (_, width, height, _) = Image(reply);
        Assert.Equal((192, 192), (width, height));
        Assert.Equal(JsonValueKind.Null, Data(reply).GetProperty("image").ValueKind);
        Assert.DoesNotContain(CozmoC2Settings.MapImageName,
            Data(await client.Tool("get_state", new { })).GetProperty("c2Extensions").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task MapImageDrawsRobotObjectsFacesHazardsScaleAndUnanchoredLayersFaded()
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: new CozmoEngineOptions
        {
            ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
            C2 = new CozmoC2Settings { MapImage = true, MapReanchor = true, ObstacleMemory = true, ChargerMemory = true },
        });
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        f.Rig.Engine.StackLogLine += line => { if (line.StartsWith(CozmoC2Settings.MapImageName, StringComparison.Ordinal)) log.Enqueue(line); };
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await using var client = new McpServerTests.Client(bridge);
        await client.Initialize();
        Assert.Contains(CozmoC2Settings.MapImageName,
            Data(await client.Tool("get_state", new { })).GetProperty("c2Extensions").EnumerateArray().Select(e => e.GetString()));

        uint frame = 800;
        for (int i = 0; i < 4; i++) { f.Motors(); f.Image(++frame, cube: true, cubeX: 150, markerObjectType: ObjectType.Charger_Basic); }
        var face = new TrackedFace(new DetectedFace(-7, new(100, 50, 50, 50)), f.Robot.StoredState!.Timestamp)
        {
            HeadPose = new Pose3d(Rotation3d.Identity, new Vec3(-120, 100, 60), parent: f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId)),
        };
        Assert.NotNull(f.M.Vision.Faces.AddOrUpdateFace(face, f.Robot.GetCheckedMainPose(), false));
        var map = f.M.World.Maps.Current!;
        map.InsertCliff([new(300, 0), new(320, 0), new(320, 20), new(300, 20)], new CliffMapData(new(1, 0), f.Robot.StoredState!.Timestamp));

        var reply = await client.Tool("get_map", new { render = true, radiusMm = 500 });
        var (_, width, height, pixels) = Image(reply);
        Assert.Equal((384, 384), (width, height));
        var data = Data(reply);
        var info = data.GetProperty("image");
        Assert.Equal(CozmoC2Settings.MapImageName, info.GetProperty("extension").GetString());
        Assert.Equal(250, info.GetProperty("scaleBarMm").GetDouble());
        double mmPerPixel = info.GetProperty("map").GetProperty("mmPerPixel").GetDouble();
        Assert.Equal(1000.0 / 384, mmPerPixel, 9);
        Assert.Empty(info.GetProperty("unanchoredLayers").EnumerateArray());
        var pose = data.GetProperty("pose");
        double poseX = pose.GetProperty("xMm").GetDouble(), poseY = pose.GetProperty("yMm").GetDouble();
        (int, int) Px(double x, double y) => ((int)Math.Floor(192 + (x - poseX) / mmPerPixel), (int)Math.Floor(192 - (y - poseY) / mmPerPixel));

        var (rx, ry) = Px(poseX, poseY);
        Assert.Equal(new byte[] { 255, 255, 255 }, At(pixels, width, rx, ry)); // robot
        var drawnFace = Assert.Single(info.GetProperty("faces").EnumerateArray());
        Assert.Equal(-120, drawnFace.GetProperty("xMm").GetDouble(), 3);
        var (fx, fy) = Px(-120, 100);
        Assert.Equal(new byte[] { 0xFF, 0xA6, 0x40 }, At(pixels, width, fx, fy)); // face
        var charger = Assert.Single(data.GetProperty("objects").EnumerateArray(), o => o.GetProperty("charger").GetBoolean());
        Assert.False(charger.GetProperty("memoryOnly").GetBoolean());
        var (cx, cy) = Px(charger.GetProperty("xMm").GetDouble(), charger.GetProperty("yMm").GetDouble());
        Assert.Equal(new byte[] { 0x56, 0xE8, 0xFF }, At(pixels, width, cx, cy)); // charger
        var hazard = At(pixels, width, Px(310, 10).Item1, Px(310, 10).Item2);
        Assert.True(hazard[0] > hazard[1] + 60 && hazard[0] > hazard[2] + 60, $"hazard pixel {Convert.ToHexString(hazard)}");
        Assert.Equal(new byte[] { 0xFF, 0x5A, 0x5A }, At(pixels, width, 30, 384 - 14)); // +X axis
        Assert.Contains(log, line => line.Contains("rendered 384x384", StringComparison.Ordinal));

        // The robot is picked up: the charger layer and the cliff lose their offset to the new map.
        f.Robot.Delocalize(false);
        f.Motors();
        var detached = await client.Tool("get_map", new { render = true });
        var after = Image(detached);
        Assert.Equal((384, 512), (after.Width, after.Height));
        var layer = Assert.Single(Data(detached).GetProperty("image").GetProperty("unanchoredLayers").EnumerateArray());
        Assert.True(layer.GetProperty("offsetUnknown").GetBoolean());
        Assert.True(layer.GetProperty("hazards").GetInt32() >= 1);
        Assert.True(layer.GetProperty("landmarks").GetInt32() >= 1 || layer.GetProperty("chargerEstimate").GetBoolean());
        Assert.Equal(384, layer.GetProperty("yPx").GetInt32());
        // Faded: nothing in the panel is drawn at full hazard-edge brightness.
        bool fullEdge = false;
        for (int y = 384; y < 512; y++)
            for (int x = 0; x < 128; x++)
                if (At(after.Pixels, 384, x, y).SequenceEqual(new byte[] { 0xFF, 0x4D, 0x3D })) fullEdge = true;
        Assert.False(fullEdge);
        Assert.Contains(log, line => line.Contains("1 unanchored layers drawn faded", StringComparison.Ordinal));
    }
}
