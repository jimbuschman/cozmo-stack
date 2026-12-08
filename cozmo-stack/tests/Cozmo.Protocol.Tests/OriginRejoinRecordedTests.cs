using System.Buffers.Binary;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

[Collection("M5 process statics")]
public sealed class OriginRejoinRecordedTests
{
    private static ObservableObject Located(uint id, ObjectType type, Pose3d root) =>
        new(id, type, type == ObjectType.Charger_Basic ? ChargerGeometry.Markers : Array.Empty<KnownMarker>())
        {
            OriginId = root.Id, Pose = new Pose3d(Rotation3d.Identity, new(100, id == 0 ? 0 : 150, 0), parent: root),
            PoseState = PoseState.Known, ActiveId = 0, FromDistance = 100
        };

    [Fact]
    public void StockChargerAndCustomLightCannotKeepAnOldOriginOrRejoinIt()
    {
        using var old = new Pose3d("Origin1") { Id = 1 };
        using var next = new Pose3d("Origin3") { Id = 3 };
        var world = new BlockWorld { CurrentOriginId = 1, NativeOrigin = id => id == 1 ? old : next };
        var charger = Located(0, ObjectType.Charger_Basic, old);
        var light = Located(1, ObjectType.CustomType00, old);
        world.AddLocatedObject(charger); world.AddLocatedObject(light);
        // Native Charger slot vptr+0x18 (0x0101E1DC -> 0x004EA66E) returns false even for Known/steady/near.
        Assert.False(world.CanBeUsedForLocalization(charger));
        Assert.False(world.CanBeUsedForLocalization(light));
        Assert.False(world.AnyRemainingLocalizableObjects(1));
        var observed = Located(0, ObjectType.Charger_Basic, next);
        world.CurrentOriginId = 3;
        var potentials = new PotentialObjectsForLocalizingTo(world);
        Assert.True(potentials.Gate);
        Assert.Equal(0, potentials.Insert(observed, charger, 100, true, false)); // 0x0050CE64..0x0050CE8E
        Assert.Empty(potentials.Pairs);
        Assert.Equal(0u, potentials.LocalizeRobot());
        Assert.Null(world.LocalizedToObjectId);
        var deleted = world.FinishDelocalization(3); // 0x00620948..0x0062095E: no retained localizable object.
        Assert.Equal(new uint[] { 0, 1 }, deleted.Select(o => o.ObjectId).Order().ToArray());
        world.AddLocatedObject(observed);
        Assert.Equal(3u, Assert.Single(world.Objects).OriginId);
        Assert.Null(world.LocalizedToObjectId);
    }

    [Fact]
    public void DecemberEightCaptureShowsOldOriginDeletedBeforeChargerResighting()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_DEC8_DOCK_SIGHTINGS_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var counts = new Dictionary<(uint Type, uint Id, uint Origin), int>();
        double oldDeletion = 0, firstResight = 0; bool odometry = false, finalState = false;
        foreach (string line in File.ReadLines(Path.Combine(bundle, "events.jsonl")))
        {
            using var doc = JsonDocument.Parse(line); var row = doc.RootElement;
            var kind = row.GetProperty("kind").GetString(); double at = row.GetProperty("atMs").GetDouble();
            if (kind == "engine-log")
            {
                string? name = row.GetProperty("name").GetString();
                Assert.NotEqual("Robot.LocalizeToObject.RejiggeringOrigins", name);
                if (name == "BlockWorld.DeleteObjectsFromZombieOrigins.DeletingOrigin" && row.GetProperty("text").GetString()!.Contains("Origin 1")) oldDeletion = at;
                if (name == "Robot.UpdateOfftreadsState.NoMoreRemainingLocalizableObjects") odometry = true;
            }
            if (kind == "engine-to-game" && row.GetProperty("tag").GetString() == "0x44")
            {
                var bytes = Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);
                var key = (Type: BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)), Id: BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)), Origin: BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(60)));
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (key == (13u, 0u, 3u) && firstResight == 0) firstResight = at;
            }
            if (kind == "mcp-output" && at > 330000 && row.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("structuredContent", out var content) && content.ValueKind == JsonValueKind.Object && content.TryGetProperty("pose", out var pose) && pose.ValueKind == JsonValueKind.Object && content.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array && content.TryGetProperty("localized", out var localized))
            {
                Assert.False(localized.GetBoolean()); Assert.Equal(3u, pose.GetProperty("originId").GetUInt32());
                Assert.Equal(JsonValueKind.Null, pose.GetProperty("localizedToObjectId").ValueKind);
                var light = Assert.Single(objects.EnumerateArray().Where(o => o.TryGetProperty("kind", out var k) && k.GetString() == "custom"));
                Assert.False(light.GetProperty("located").GetBoolean()); finalState = true;
            }
        }
        Assert.Equal(695, counts[(13, 0, 1)]); Assert.Equal(462, counts[(17, 1, 1)]); Assert.Equal(204, counts[(13, 0, 3)]);
        Assert.DoesNotContain((17u, 1u, 3u), counts.Keys);
        Assert.InRange(oldDeletion, 319660, 319670); Assert.InRange(firstResight, 328295, 328310);
        Assert.True(odometry && finalState);
    }
}
