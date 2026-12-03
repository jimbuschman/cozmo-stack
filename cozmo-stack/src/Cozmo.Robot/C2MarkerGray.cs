namespace Cozmo.Robot;

public sealed partial class CameraSettings
{
    private long _colorRequestGeneration;
    private EngineRobot? _markerGrayOwner;
    private int _markerGrayDepth;
    private bool _markerGrayWasColor;
    private long _markerGrayGeneration;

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
        _markerGrayWasColor=ColorImagesEnabled;
        _markerGrayGeneration=Interlocked.Read(ref _colorRequestGeneration);
        if(_markerGrayWasColor)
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
