using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

public sealed partial class CozmoEngine
{
    internal event Action<CubeMemoryNotice>? C2CubeMemoryMoved;
    internal void EmitCubeMemoryNotice(CubeMemoryNotice notice)
    {
        EmitStackLog($"{CozmoC2Settings.MapReanchorName}: cube-moved-from-memory {notice.Current.Type} distance {notice.DistanceMm:F1} mm");
        QueueAppEvent(C2CubeMemoryMoved,notice);
    }
}
