namespace Cozmo.Room.Vision;

/// <summary>A remembered view: where he was in the room (and how sure), his head angle, and the features he saw.</summary>
public sealed record Keyframe(int Id, Pose2 RoomPose, double SigmaPosMm, double SigmaYawRad, double HeadAngle, DateTimeOffset CreatedUtc, Feature[] Features);

/// <summary>The keyframe map. Thread-safe. Persisted next to the room file.</summary>
public sealed class KeyframeStore
{
    public const int MaxKeyframes = 600;
    public const double NewSpotMm = 150, NewTurnRad = 20 * Math.PI / 180, SameHeadRad = 0.15;
    public const int MinFeatures = 60;

    private readonly object _gate = new();
    private readonly List<Keyframe> _all = new();
    private int _nextId = 1;

    public int Count { get { lock (_gate) return _all.Count; } }
    public IReadOnlyList<Keyframe> All() { lock (_gate) return _all.ToArray(); }

    /// <summary>Is there already a keyframe close enough to this pose and head angle?</summary>
    public bool Covered(Pose2 pose, double head, Func<Keyframe, bool>? among = null)
    {
        lock (_gate)
            return _all.Any(k => (among is null || among(k)) && Math.Abs(k.HeadAngle - head) <= SameHeadRad && k.RoomPose.DistanceTo(pose) < NewSpotMm &&
                                  k.RoomPose.HeadingTo(pose) < NewTurnRad);
    }

    public Keyframe? TryAdd(Pose2 pose, double sigmaPos, double sigmaYaw, double head, DateTimeOffset at, Feature[] features,
        Func<Keyframe, bool>? among = null)
    {
        if (features.Length < MinFeatures) return null;
        Keyframe k; int? gone = null;
        lock (_gate)
        {
            if (Covered(pose, head, among)) return null;
            k = new Keyframe(_nextId++, pose, sigmaPos, sigmaYaw, head, at, features);
            _all.Add(k);
            if (_all.Count > MaxKeyframes) gone = Thin();
        }
        if (gone is { } g) Removed?.Invoke(g); // outside the lock: the handler takes the localizer's
        return k;
    }

    /// <summary>Raised (outside the store's lock) when thinning drops a keyframe, so its graph node can go too.</summary>
    public event Action<int>? Removed;

    /// <summary>Move keyframes to the pose graph's new estimates, with their new uncertainty.</summary>
    public void Update(IReadOnlyDictionary<int, Pose2> poses, IReadOnlyDictionary<int, (double SigmaPosMm, double SigmaYawRad)> sigmas)
    {
        lock (_gate)
            for (int i = 0; i < _all.Count; i++)
            {
                var k = _all[i];
                if (!poses.TryGetValue(k.Id, out var p)) continue;
                var (sp, sy) = sigmas.TryGetValue(k.Id, out var s) ? s : (double.PositiveInfinity, double.PositiveInfinity);
                _all[i] = k with { RoomPose = p, SigmaPosMm = sp, SigmaYawRad = sy };
            }
    }

    /// <summary>Drop keyframes (a floating segment that never joined the room).</summary>
    public void RemoveAll(Func<Keyframe, bool> which) { lock (_gate) _all.RemoveAll(k => which(k)); }

    public Keyframe? Get(int id) { lock (_gate) return _all.FirstOrDefault(k => k.Id == id); }

    /// <summary>Over the cap: drop the oldest keyframe that has a near neighbour (keeps coverage, loses redundancy).</summary>
    private int? Thin()
    {
        foreach (var k in _all.OrderBy(k => k.CreatedUtc))
        {
            if (_all.Any(o => o.Id != k.Id && o.RoomPose.DistanceTo(k.RoomPose) < NewSpotMm && o.RoomPose.HeadingTo(k.RoomPose) < NewTurnRad * 1.5))
            { _all.Remove(k); return k.Id; }
        }
        int id = _all[0].Id;
        _all.RemoveAt(0);
        return id;
    }

    /// <summary>Keyframes whose view should overlap a view from this pose: nearby, facing within half a field of view, similar head angle.</summary>
    public IReadOnlyList<Keyframe> Near(Pose2 pose, double head, double radiusMm = 400, double maxTurnRad = 35 * Math.PI / 180, int max = 4,
        Func<Keyframe, bool>? among = null)
    {
        lock (_gate)
            return _all.Where(k => (among is null || among(k)) && k.RoomPose.DistanceTo(pose) <= radiusMm && k.RoomPose.HeadingTo(pose) <= maxTurnRad &&
                                   Math.Abs(k.HeadAngle - head) <= 0.3)
                .OrderBy(k => k.RoomPose.DistanceTo(pose) + 300 * k.RoomPose.HeadingTo(pose))
                .Take(max).ToArray();
    }

    public void Clear() { lock (_gate) { _all.Clear(); _nextId = 1; } }

    public static string PathFor(string filesPath, uint serial) => Path.Combine(filesPath, "room", $"{serial:X8}.keyframes.bin");

    private const int Magic = 0x4B465231; // "KFR1"

    public void Save(string path)
    {
        Keyframe[] all; int next;
        lock (_gate) { all = _all.ToArray(); next = _nextId; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var w = new BinaryWriter(File.Create(temp)))
            {
                w.Write(Magic); w.Write(next); w.Write(all.Length);
                foreach (var k in all)
                {
                    w.Write(k.Id); w.Write(k.RoomPose.X); w.Write(k.RoomPose.Y); w.Write(k.RoomPose.Theta);
                    w.Write(k.SigmaPosMm); w.Write(k.SigmaYawRad); w.Write(k.HeadAngle); w.Write(k.CreatedUtc.UtcTicks);
                    w.Write(k.Features.Length);
                    foreach (var f in k.Features)
                    { w.Write(f.Px); w.Write(f.Py); w.Write(f.Xn); w.Write(f.Yn); w.Write(f.D0); w.Write(f.D1); w.Write(f.D2); w.Write(f.D3); }
                }
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Load(string path)
    {
        var list = new List<Keyframe>(); int next;
        using (var r = new BinaryReader(File.OpenRead(path)))
        {
            if (r.ReadInt32() != Magic) throw new InvalidDataException($"{path} is not a keyframe file");
            next = r.ReadInt32();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int id = r.ReadInt32();
                var pose = new Pose2(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
                double sp = r.ReadDouble(), sy = r.ReadDouble(), head = r.ReadDouble();
                var at = new DateTimeOffset(r.ReadInt64(), TimeSpan.Zero);
                var feats = new Feature[r.ReadInt32()];
                for (int j = 0; j < feats.Length; j++)
                    feats[j] = new(r.ReadSingle(), r.ReadSingle(), r.ReadDouble(), r.ReadDouble(), r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt64());
                list.Add(new(id, pose, sp, sy, head, at, feats));
            }
        }
        lock (_gate) { _all.Clear(); _all.AddRange(list); _nextId = next; }
    }
}
