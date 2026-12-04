namespace Cozmo.Robot;

public sealed partial class CameraSettings
{
    private long _colorRequestGeneration;
    private EngineRobot? _markerGrayOwner;
    private int _markerGrayDepth;
    private bool _markerGrayWasColor;
    private long _markerGrayGeneration;
    private OneShotColorLease? _oneShotColor;

    internal bool IsMarkerGrayHeld(EngineRobot owner)=>ReferenceEquals(_markerGrayOwner,owner)&&_markerGrayDepth>0;

    // All arbitration is under the synchronous engine owner. The temporary
    // capture never changes the persistent/manual request generation.
    internal OneShotColorLease? BeginOneShotColor(EngineRobot owner,out string? refusal)
    {
        using var execution=_robot.Engine.EnterSynchronousOwner();
        if(!MarkerGrayOwnerCurrent(owner)){refusal="robot is not ready for color capture";return null;}
        if(IsMarkerGrayHeld(owner)){refusal="C2:marker-gray holds grayscale for marker-critical search/dock";return null;}
        if(_oneShotColor is not null){refusal="another color capture is in progress";return null;}
        var lease=new OneShotColorLease(this,owner,!ColorImagesEnabled);
        _oneShotColor=lease;
        if(lease.Temporary&&!SendColorMode(true))
        {
            _oneShotColor=null;lease.Invalidate("color mode send failed");
            if(MarkerGrayOwnerCurrent(owner))SendColorMode(false);
            lease.Dispose();refusal="color mode send failed";return null;
        }
        if(!ReferenceEquals(_oneShotColor,lease)||!MarkerGrayOwnerCurrent(owner))
        {
            lease.Dispose();refusal="robot or camera mode changed during color request";return null;
        }
        refusal=null;return lease;
    }

    private void InvalidateOneShotColor(string reason)
    {
        var lease=_oneShotColor;_oneShotColor=null;
        lease?.Invalidate(reason);
    }

    private bool EndOneShotColor(OneShotColorLease lease)
    {
        using var execution=_robot.Engine.EnterSynchronousOwner();
        if(!ReferenceEquals(_oneShotColor,lease))return false;
        _oneShotColor=null;
        if(!MarkerGrayOwnerCurrent(lease.Owner))return false;
        // Use the existing native packet 0x006582CC..0x00658314; no
        // image-request or exposure change, and never redirect to a new owner.
        return !lease.Temporary||SendColorMode(false);
    }

    internal sealed class OneShotColorLease(CameraSettings settings,EngineRobot owner,bool temporary):IDisposable
    {
        private CameraSettings? _settings=settings;
        private readonly CancellationTokenSource _invalidated=new();
        internal EngineRobot Owner=>owner;
        internal bool Temporary=>temporary;
        internal string? Reason {get;private set;}
        internal CancellationToken Token=>_invalidated.Token;
        internal bool Restored {get;private set;}
        internal void Invalidate(string reason)
        {
            Reason=reason;_invalidated.Cancel();
        }
        public void Dispose()
        {
            var settings=Interlocked.Exchange(ref _settings,null);
            if(settings is null)return;
            try{Restored=settings.EndOneShotColor(this);}
            finally{_invalidated.Dispose();}
        }
    }


    // Host C2 policy: color MiniJPEG carries only 160 horizontal samples
    // (0x004F2184 decode helper, 0x00870486 resize). Use full-width monochrome
    // for the duration of charger search / mount. No detector thresholds change.
    internal IDisposable? BeginC2MarkerGray(EngineRobot owner)
    {
        var engine=_robot.Engine;
        using var execution=engine.EnterSynchronousOwner();
        if(!engine.Options.C2.MarkerGray || !MarkerGrayOwnerCurrent(owner))return null;
        if(ReferenceEquals(_markerGrayOwner,owner))
        {
            _markerGrayDepth++;
            return new MarkerGrayLease(this,owner);
        }
        _markerGrayOwner=owner;
        _markerGrayDepth=1;
        // Do not mistake a temporary colour exposure for the persistent
        // mode that the marker-critical lease must restore.
        bool temporary=_oneShotColor?.Temporary==true;
        _markerGrayWasColor=ColorImagesEnabled&&!temporary;
        InvalidateOneShotColor("C2:marker-gray preempted color capture");
        _markerGrayGeneration=Interlocked.Read(ref _colorRequestGeneration);
        if(ColorImagesEnabled)
        {
            bool sent=SendColorMode(false);
            engine.EmitStackLog($"{CozmoC2Settings.MarkerGrayName}: full-width grayscale requested for charger search/dock; packet {(sent?"accepted":"not accepted")}");
        }
        return new MarkerGrayLease(this,owner);
    }

    private bool MarkerGrayOwnerCurrent(EngineRobot owner)
    {
        var engine=_robot.Engine;
        return ReferenceEquals(engine.Robot,owner) && !owner.Lifetime.Destroying && engine.ConnectionState==2 &&
            engine.IsReadyDelivered && engine.RobotValidated==true && owner.FirstFullStateHandled;
    }

    private void EndC2MarkerGray(EngineRobot owner)
    {
        var engine=_robot.Engine;
        using var execution=engine.EnterSynchronousOwner();
        if(!ReferenceEquals(_markerGrayOwner,owner) || _markerGrayDepth<=0)return;
        if(--_markerGrayDepth!=0)return;
        bool restore=_markerGrayWasColor && _markerGrayGeneration==Interlocked.Read(ref _colorRequestGeneration);
        ResetMarkerGrayScope();
        // A newer explicit/native mode request takes priority; a retired owner
        // can never write to a replacement. The scope does not infer firmware acknowledgement.
        if(restore && MarkerGrayOwnerCurrent(owner))
        {
            bool sent=SendColorMode(true);
            engine.EmitStackLog($"{CozmoC2Settings.MarkerGrayName}: prior color mode restore {(sent?"accepted":"not accepted")}");
        }
    }

    // Persistent explicit/native requests supersede temporary requests, but
    // marker-gray still owns the effective mode until its last scope exits.
    private bool ApplyColorRequest(bool enable)
    {
        long generation=Interlocked.Increment(ref _colorRequestGeneration);
        InvalidateOneShotColor("persistent camera mode changed");
        if(_markerGrayOwner is {} owner && IsMarkerGrayHeld(owner))
        {
            _markerGrayWasColor=enable;_markerGrayGeneration=generation;
            if(enable)
            {
                _robot.Engine.EmitStackLog($"{CozmoC2Settings.MarkerGrayName}: persistent color deferred until marker-critical step ends");
                return true;
            }
        }
        return SendColorMode(enable);
    }

    private void ResetMarkerGrayScope()
    {
        _markerGrayOwner=null;
        _markerGrayDepth=0;
        _markerGrayWasColor=false;
        _markerGrayGeneration=0;
    }

    private sealed class MarkerGrayLease(CameraSettings settings,EngineRobot owner):IDisposable
    {
        private CameraSettings? _settings=settings;
        public void Dispose()=>Interlocked.Exchange(ref _settings,null)?.EndC2MarkerGray(owner);
    }
}
