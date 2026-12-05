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
