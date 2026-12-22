namespace Cozmo.Robot;

public sealed partial class CameraSettings
{
    private readonly object _exposureScopeGate=new();
    private EngineRobot? _exposureScopeOwner;
    private int _criticalExposureDepth,_dockExposureDepth;

    internal IDisposable? BeginC2Exposure(EngineRobot owner,bool docking=false)
    {
        if(!_robot.Engine.Options.C2.ExposureMarkers || !ReferenceEquals(_robot.Engine.Robot,owner) || owner.Lifetime.Destroying)return null;
        lock(_exposureScopeGate)
        {
            if(!ReferenceEquals(_robot.Engine.Robot,owner) || owner.Lifetime.Destroying)return null;
            if(!ReferenceEquals(_exposureScopeOwner,owner))
            {_exposureScopeOwner=owner;_criticalExposureDepth=_dockExposureDepth=0;}
            ++_criticalExposureDepth;
            if(docking)++_dockExposureDepth;
        }
        return new ExposureLease(this,owner,docking);
    }

    internal (bool Critical,bool Docking) C2ExposureScope(EngineRobot? owner)
    {
        lock(_exposureScopeGate)
            return owner is not null && ReferenceEquals(_exposureScopeOwner,owner) && !owner.Lifetime.Destroying
                ?(_criticalExposureDepth>0,_dockExposureDepth>0):(false,false);
    }

    private sealed class ExposureLease(CameraSettings settings,EngineRobot owner,bool docking):IDisposable
    {
        private CameraSettings? _settings=settings;
        public void Dispose()
        {
            var s=Interlocked.Exchange(ref _settings,null);
            if(s is null)return;
            lock(s._exposureScopeGate)
            {
                if(!ReferenceEquals(s._exposureScopeOwner,owner))return;
                if(docking)--s._dockExposureDepth;
                if(--s._criticalExposureDepth==0)s._exposureScopeOwner=null;
            }
        }
    }
}

public sealed partial class CameraSettings
{
    private EngineRobot? _markerHoldOwner;
    private int _markerHoldDepth;

    /// <summary>Go-home S3: while held, exposure follows the charger marker's bright side (Vision.C2MarkerHold) instead
    /// of the native whole-frame / weighted-median meter. Auto exposure must be on for it to act.</summary>
    internal IDisposable? BeginC2MarkerHold(EngineRobot owner)
    {
        if(!ReferenceEquals(_robot.Engine.Robot,owner) || owner.Lifetime.Destroying)return null;
        lock(_exposureScopeGate)
        {
            if(!ReferenceEquals(_markerHoldOwner,owner)){_markerHoldOwner=owner;_markerHoldDepth=0;}
            ++_markerHoldDepth;
        }
        return new MarkerHoldLease(this,owner);
    }

    internal bool C2MarkerHoldActive(EngineRobot? owner)
    {
        lock(_exposureScopeGate)
            return owner is not null && ReferenceEquals(_markerHoldOwner,owner) && !owner.Lifetime.Destroying && _markerHoldDepth>0;
    }

    private sealed class MarkerHoldLease(CameraSettings settings,EngineRobot owner):IDisposable
    {
        private CameraSettings? _settings=settings;
        public void Dispose()
        {
            var s=Interlocked.Exchange(ref _settings,null);
            if(s is null)return;
            lock(s._exposureScopeGate)
            {
                if(!ReferenceEquals(s._markerHoldOwner,owner))return;
                if(--s._markerHoldDepth<=0){s._markerHoldDepth=0;s._markerHoldOwner=null;}
            }
        }
    }
}
