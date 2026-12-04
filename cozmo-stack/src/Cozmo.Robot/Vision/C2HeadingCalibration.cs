using Cozmo.Protocol;

namespace Cozmo.Robot.Vision;

public readonly record struct HeadingMarkerSample(MarkerType Marker,uint Timestamp,double BearingRadians,double DistanceMm,double ReprojectionRmsPx);
public readonly record struct HeadingCalibrationFit(double Factor,double RawYawDegrees,double MarkerYawDegrees,double ResidualDegrees);

public static class C2HeadingCalibration
{
    // C2 calibration measures the marker centre in the robot frame rather
    // than relying on the map (localization may itself change that map).
    // Native corner geometry 0x004DD7D8 / 0x004E9636, charger ctor 0x004E9B6C,
    // cube LookupBlockInfo 0x004E4C8C; native ComputeObjectPoseHelper
    // 0x0085DF98..0x0085E0BD and head camera 0x00510FFC..0x00511064.
    public static HeadingMarkerSample? Measure(VisionFrameResult frame,CameraCalibration calibration,
        MarkerType? expected=null,double maxRms=3,bool? nativeRotatingTooFast=null)
    {
        if(frame.PoseData.CameraMoving||frame.PoseData.Moving||(nativeRotatingTooFast??frame.PoseData.RotatingTooFast))return null;
        using var cameraPose=new Pose3d();
        var camera=new CameraModel(calibration,cameraPose);
        using var cameraInRobot=HeadGeometry.CameraPoseInRobot(frame.PoseData.HeadAngleRad);
        HeadingMarkerSample? best=null;
        foreach(var marker in frame.Markers)
        {
            if(marker.Timestamp!=frame.Timestamp || expected.HasValue&&marker.Code!=expected.Value ||
                CubeGeometry.LookupMarker(marker.Code) is not { } known ||
                frame.Markers.Count(m=>m.Code==marker.Code)!=1)continue;
            var solution=PoseEstimation.Solve(camera,known.Marker.Corners3d(),marker.Corners);
            if(solution is null)continue;
            using var markerInCamera=solution.ObjectInCamera;
            if(!double.IsFinite(solution.RmsReprojectionPx)||solution.RmsReprojectionPx>maxRms||markerInCamera.Translation.Z<=0)continue;
            var p=cameraInRobot.Apply(markerInCamera.Translation);
            double bearing=Math.Atan2(p.Y,p.X),distance=Math.Sqrt(p.X*p.X+p.Y*p.Y);
            if(!double.IsFinite(bearing)||!double.IsFinite(distance)||p.X<=0)continue;
            var sample=new HeadingMarkerSample(marker.Code,frame.Timestamp,bearing,distance,solution.RmsReprojectionPx);
            if(best is null||Math.Abs(sample.BearingRadians)<Math.Abs(best.Value.BearingRadians))best=sample;
        }
        return best;
    }

    // Two positive native revolutions. If the same fixed marker finishes to
    // the right, the physical robot turned farther than its reported yaw.
    // Host guard: range must agree to 20 mm; a moved anchor or ambiguous
    // full-turn unwrap is not a calibration. Residual is measured physical
    // minus raw yaw BEFORE applying the new factor (not post-cal verification).
    public static HeadingCalibrationFit? Fit(HeadingMarkerSample before,HeadingMarkerSample after,double rawYaw)
    {
        if(before.Marker!=after.Marker||!double.IsFinite(rawYaw)||Math.Abs(rawYaw-4*Math.PI)>2*TurnInPlaceAction.MinToleranceRad+1e-5||
            Math.Abs(before.DistanceMm-after.DistanceMm)>20)return null;
        double markerYaw=4*Math.PI+Math.IEEERemainder(before.BearingRadians-after.BearingRadians,Math.Tau);
        double factor=markerYaw/rawYaw;
        if(!EngineRobot.C2ValidHeadingFactor(factor))return null;
        return new(factor,rawYaw*180/Math.PI,markerYaw*180/Math.PI,(markerYaw-rawYaw)*180/Math.PI);
    }
}
