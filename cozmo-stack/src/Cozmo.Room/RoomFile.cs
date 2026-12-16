using System.Text.Json;

namespace Cozmo.Room;

/// <summary>A named spot in the room.</summary>
public sealed record RoomPlace(string Name, Pose2 Pose, DateTimeOffset LabelledUtc);

/// <summary>The persistent room for one robot body; keyframes and the grid are saved beside it.</summary>
public sealed record RoomFile(int Version, uint Serial, DateTimeOffset CreatedUtc, Pose2 ChargerRoom, RoomPlace[]? Places = null)
{
    public const int CurrentVersion = 1;

    public static string PathFor(string filesPath, uint serial) => Path.Combine(filesPath, "room", $"{serial:X8}.json");

    public static RoomFile? Load(string path, uint serial)
    {
        if (!File.Exists(path)) return null;
        var file = JsonSerializer.Deserialize<RoomFile>(File.ReadAllText(path));
        if (file is null || file.Version != CurrentVersion || file.Serial != serial)
            throw new InvalidDataException($"room file {path} is not version {CurrentVersion} for robot {serial:X8}");
        return file;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
