using System.Text.Json;

namespace Cozmo.Robot.Behavior;

public sealed partial class MoodState
{
    // Host policy, not a recovered native behavior: 30 min exponential time
    // constant, a 60 s checkpoint, and a separate versioned file per body serial.
    // Native Emotion::Update 0x006795A4..0x00679608 remains the fast decay clock.
    public const double TemperamentTimeConstantSec = 1800;
    // Robot session 2026-12-15: the neutral followed the mood and the mood decayed to the neutral, so nothing ever pulled
    // either back to zero; a week of failed pickups left Happy at -0.87 for hours, and Socialize/hang-out were refused
    // ("mood score 0.00"). The learned neutral now also relaxes toward zero, with a 2 h time constant.
    public const double TemperamentRecoverySec = 7200;
    private const double TemperamentSaveIntervalSec = 60;
    private float[]? _temperament, _lastSavedTemperament;
    private EngineRobot? _temperamentOwner;
    private uint _temperamentSerial;
    private float _lastTemperamentSaveSec;
    private string? _temperamentPath;
    private bool _temperamentPersistence;
    private sealed record SavedTemperament(int Version,uint Serial,float[] Values);

    internal bool HasNamedEvent(string name)
    {
        lock(_lifetimeGate) return !_nativeRetired && _model.Event(name) is not null;
    }

    internal IReadOnlyDictionary<EmotionType,double>? TemperamentSnapshot()
    {
        lock(_lifetimeGate) return _temperament is { } values
            ? Enum.GetValues<EmotionType>().ToDictionary(e=>e,e=>(double)values[(int)e]) : null;
    }

    internal void BindC2Temperament(EngineRobot owner,bool persistenceAllowed)
    {
        if(!owner.Engine.Options.C2.Temperament) return;
        LogCallbackDeferral.RunGated(_lifetimeGate,() =>
        {
            if(_nativeRetired || !ReferenceEquals(_lifetimeOwner,owner) || _temperamentOwner is not null) return;
            _temperamentOwner=owner;
            _temperamentPersistence=persistenceAllowed;
            owner.Engine.SerialNumberAcquired+=LoadTemperament;
            if(owner.Engine.AcquiredSerialNumber is { } serial) LoadTemperament(serial);
        });
    }

    // The manufacturing-ID handler publishes the serial at 0x00537054 (body
    // serial) / RaiseSerialNumberAcquired; no head ID or unknown serial file.
    private void LoadTemperament(uint serial)
    {
        LogCallbackDeferral.RunGated(_lifetimeGate,() =>
        {
            if(_temperamentOwner is not { } owner || !ReferenceEquals(owner.Engine.Robot,owner) ||
                owner.Lifetime.Destroying || _nativeRetired || serial==0 || _temperamentSerial!=0) return;
            _temperamentSerial=serial;
            _temperamentPath=_temperamentPersistence ? Path.Combine(owner.Engine.Options.FilesPath,"temperament",$"{serial:X8}.json") : null;
            var initial=new float[_values.Length];
            try
            {
                if(_temperamentPath is { } path && File.Exists(path))
                {
                    using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                    var prior=JsonSerializer.Deserialize<SavedTemperament>(input);
                    if(prior is not {Version:1} || prior.Serial!=serial || prior.Values is null ||
                        prior.Values.Length!=initial.Length || prior.Values.Any(v=>!float.IsFinite(v)||v< -1f||v>1f))
                        throw new InvalidDataException("invalid temperament version, serial or axes");
                    initial=prior.Values;
                }
            }
            catch(Exception e) when(StorageFailure(e))
            { ReportTemperament($"could not load {serial:X8}: {e.Message}"); }
            _temperament=initial;
            _lastSavedTemperament=(float[])initial.Clone();
            // The retained neutral is the initial mood for a fresh robot lifetime.
            // Start a fresh native decay clock; prior transient events are not restored.
            Array.Copy(initial,_values,initial.Length);
            Array.Clear(_decaySec);
            _lastTemperamentSaveSec=owner.Engine.Timer.SecondsF;
            ReportTemperament($"initialized robot {serial:X8}, tau={TemperamentTimeConstantSec:F0}s");
        });
    }

    private static bool StorageFailure(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
    private void ReportTemperament(string message) =>
        LogCallbackDeferral.Run(() => Log?.Invoke($"{CozmoC2Settings.TemperamentName}: {message}"));

    private void SaveTemperamentPeriodically(float now)
    {
        if(_temperament is null || now-_lastTemperamentSaveSec<TemperamentSaveIntervalSec) return;
        _lastTemperamentSaveSec=now;
        SaveTemperament();
    }

    private void SaveTemperament()
    {
        if(_temperamentPath is not { } path || _temperament is not { } values ||
            _lastSavedTemperament is { } previous && values.SequenceEqual(previous)) return;
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(output,new SavedTemperament(1,_temperamentSerial,values));
                output.Flush(flushToDisk:true);
            }
            File.Move(temp,path,overwrite:true);
            _lastSavedTemperament=(float[])values.Clone();
        }
        catch(Exception e) when(StorageFailure(e)) { ReportTemperament($"could not save {_temperamentSerial:X8}: {e.Message}"); }
        finally
        {
            try { if(File.Exists(temp)) File.Delete(temp); }
            catch(Exception e) when(StorageFailure(e)) { ReportTemperament($"could not remove temporary file: {e.Message}"); }
        }
    }

    private void RetireTemperament()
    {
        if(_temperamentOwner is not { } owner) return;
        owner.Engine.SerialNumberAcquired-=LoadTemperament;
        SaveTemperament();
        _temperamentOwner=null;
    }
}
