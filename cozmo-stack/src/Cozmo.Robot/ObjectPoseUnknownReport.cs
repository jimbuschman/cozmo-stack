using System.Buffers.Binary;

namespace Cozmo.Robot;

/// <summary>A native report that an object's pose became unknown.</summary>
public sealed record ObjectPoseUnknownReport(uint ObjectId);

public sealed partial class CozmoEngine
{
    /// <summary>Raised for each native object-pose-unknown report.</summary>
    public event Action<ObjectPoseUnknownReport>? ObjectPoseUnknown;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ObjectPoseUnknownReport,string> driverPoseUnknownReasons=new();
    internal string? DriverPoseUnknownReason(ObjectPoseUnknownReport report)=>driverPoseUnknownReasons.TryGetValue(report,out var reason)?reason:null;
    internal void PublishObjectPoseUnknown(uint id,string? driverReason=null)
    {
        byte[] body = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, id);
        var report = new ObjectPoseUnknownReport(id);
        if(driverReason is not null)driverPoseUnknownReasons.Add(report,driverReason); // host receipt metadata only, native 0x52 bytes unchanged
        DeliverAnimationReportToApp(0x52, body, CaptureAppEvent(ObjectPoseUnknown, report));
        AnimationMessages.Deliver(0x52, true, report);
    }
}
