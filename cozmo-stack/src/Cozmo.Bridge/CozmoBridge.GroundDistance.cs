using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // Host geometric estimate, not a native ranging sensor. At 500 mm the
    // 41 mm camera height and nominal 290 px focal length imply ~20 mm
    // per vertical pixel; 1 degree of floor/head error can exceed 100 mm.
    // Reject farther estimates and report local one-pixel sensitivity.
    internal const double GroundDistanceMaximumMm=500;
    internal sealed record GroundPixelProjection(Vec3 Point,double ExposureDistanceMm,double ExposureBearingRad,
        double? OnePixelUncertaintyMm);
    private sealed record GroundEstimate(uint ImageId,uint OriginId,uint RobotTimestamp,GroundPixelProjection Projection,
        double DistanceMm,double BearingRad,double WorldHeadingRad,double? DriftEstimateMm);

    // Native calibration is read at 0x006583EE / 0x0065AB68, installed at
    // 0x0065ADE0. Camera geometry is Robot::GetCameraPose 0x00510FFC and
    // the ctor constants at 0x0050FF6A..0x0050FFBA / rotation 0x00C4A854.
    // Invert the existing calibrated optical projection and intersect the
    // horizontal origin plane z=0. The inverse ray/plane calculation is
    // host tooling; the native ground-plane LUT 0x00651998 stays unchanged.
    internal static (GroundPixelProjection? Projection,string? Failure) ProjectGroundPixel(CameraCalibration calibration,
        Vec3 cameraPosition,Rotation3d cameraRotation,Vec3 exposureRobot,double bodyYaw,int x,int y)
    {
        if(x<0||y<0||x>=calibration.Columns||y>=calibration.Rows)return (null,"pixel outside image");
        if(!double.IsFinite(cameraPosition.Z)||cameraPosition.Z<=0)return (null,"camera not above the flat floor plane");
        using var cameraPose=new Pose3d(cameraRotation,cameraPosition);
        var model=new CameraModel(calibration,cameraPose);
        (Vec3? Point,string? Failure) Intersect(int px,int py)
        {
            var pixel=new Vec2(px,py);
            var normalized=model.Undistort(pixel);
            var check=model.Distort(normalized);
            if(!double.IsFinite(normalized.X)||!double.IsFinite(normalized.Y)||!double.IsFinite(check.X)||!double.IsFinite(check.Y)||
                (check-pixel).Length>0.5)return (null,"camera calibration inversion failed");
            var ray=model.Ray(pixel);
            if(!double.IsFinite(ray.Direction.Z)||ray.Direction.Z>=-1e-9)return (null,"pixel is at or above the floor horizon");
            double t=-ray.Origin.Z/ray.Direction.Z;
            var p=ray.Origin+ray.Direction*t;
            if(t<=0||!double.IsFinite(p.X)||!double.IsFinite(p.Y))return (null,"invalid floor intersection");
            return (new Vec3(p.X,p.Y,0),null);
        }
        var (hit,failure)=Intersect(x,y);
        if(hit is not { } point)return (null,failure);
        var delta=point-exposureRobot;
        double distance=Math.Sqrt(delta.X*delta.X+delta.Y*delta.Y);
        if(!double.IsFinite(distance)||distance>GroundDistanceMaximumMm)return (null,$"floor estimate exceeds {GroundDistanceMaximumMm} mm range");
        double bearing=Radians.Rescale((float)(Math.Atan2(delta.Y,delta.X)-bodyYaw));
        double? uncertainty=0;
        foreach(var (px,py) in new[]{(x-1,y),(x+1,y),(x,y-1),(x,y+1)})
        {
            if(px<0||py<0||px>=calibration.Columns||py>=calibration.Rows)continue;
            if(Intersect(px,py).Point is not { } neighbor){uncertainty=null;break;}
            uncertainty=Math.Max(uncertainty!.Value,(neighbor-point).Length);
        }
        return (new(point,distance,bearing,uncertainty),null);
    }

    // Called under the synchronous engine owner. Image IDs are scoped to
    // the delivered owner and origin, even when native history has expired.
    private (GroundEstimate? Estimate,string? Failure) ResolveGroundPixel(EngineRobot owner,uint id,int x,int y)
    {
        ReturnedImagePose? image;
        lock(cameraGate)
        {
            CullReturnedImages(timeProvider.GetUtcNow());
            if(!returnedImages.TryGetValue(id,out image)||!ReferenceEquals(image.Owner,owner)||owner.Lifetime.Destroying)
                return (null,"Unknown or expired imageId (60-second returned-image window). Read get_camera_image again.");
        }
        if(owner.CurrentOriginId!=image.Origin)return (null,"Image pose origin changed. Read get_camera_image again.");
        if(owner.C2HintTimestamp is uint hint && unchecked((int)(image.Timestamp-hint))<=0)return (null,"Exposure predates the explicit map hint. Read a fresh camera image.");
        if(image.Failure is not null||image.CameraPose is not { } camera||image.Calibration is not { } cal||image.Position is not { } pose)
            return (null,image.Failure??"No stamped exposure camera pose.");
        var (projection,failure)=ProjectGroundPixel(cal,camera.Position,camera.Rotation,pose,image.Body,x,y);
        if(projection is null)return (null,failure);
        var (distance,bearing,heading)=GroundFromCurrent(owner,projection.Point);
        if(!double.IsFinite(distance)||distance>GroundDistanceMaximumMm)return (null,$"floor estimate exceeds {GroundDistanceMaximumMm} mm from current robot");
        return (new(id,image.Origin,image.Timestamp,projection,distance,bearing,heading,image.DriftEstimateMm),null);
    }

    private static (double Distance,double Bearing,double Heading) GroundFromCurrent(EngineRobot owner,Vec3 point)
    {
        var pose=owner.GetCheckedMainPose();
        var d=point-pose.Translation;
        double heading=Math.Atan2(d.Y,d.X);
        return (Math.Sqrt(d.X*d.X+d.Y*d.Y),Radians.Rescale((float)(heading-pose.AngleAroundZ)),heading);
    }

    private Task<CommandResult> GroundDistance(uint id,int x,int y,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var ownerGate=Robot.Engine.EnterSynchronousOwner();
        if(Robot.Engine.Robot is not { Lifetime.Destroying:false } owner||Robot.Engine.ConnectionState!=2)
            return Task.FromResult(CommandResult.NotReady());
        var (estimate,failure)=ResolveGroundPixel(owner,id,x,y);
        return Task.FromResult(estimate is null ? Refused(failure??"floor projection failed") : CommandResult.Confirmed(GroundReport(estimate)));
    }

    private static object GroundReport(GroundEstimate estimate)=>new
    {
        estimate.ImageId,estimate.OriginId,estimate.RobotTimestamp,estimate.DistanceMm,estimate.BearingRad,
        estimate.WorldHeadingRad,worldPoint=new { xMm=estimate.Projection.Point.X,yMm=estimate.Projection.Point.Y,zMm=0 },
        imageDistanceMm=estimate.Projection.ExposureDistanceMm,imageBearingRad=estimate.Projection.ExposureBearingRad,
        onePixelUncertaintyMm=estimate.Projection.OnePixelUncertaintyMm,maximumRangeMm=GroundDistanceMaximumMm,
        assumption="flat floor at origin z=0, pixel on floor; one-pixel sensitivity excludes calibration, pose and floor errors; not obstacle detection"
    };
}
