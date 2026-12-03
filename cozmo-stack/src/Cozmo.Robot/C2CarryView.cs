using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

// Host policy over native geometry; not a claim that an arbitrary load clears
// the view. The native lift occluder is a conservative vertical obstruction.
public sealed record C2CarryViewReport(float RequestedRadians,float AppliedRadians,float LiftHeightMm,
    float? MaximumRadians,bool Clamped,string Reason);

internal static class C2CarryView
{
    // 44 mm cube (0x004E382C), attached centre 12.5 mm below plate
    // (0x00632E82). At 45 mm the upright cube has 10.5 mm ground
    // clearance; 32 mm is the native put-down preset (0x0054905E).
    // 45 mm is the host's low carry preset, not an engine load-retention guarantee.
    internal const float CarryHeightMm=45f;

    internal static float? HighestClearHead(CameraCalibration calibration,IReadOnlyList<Vec3> points,float liftHeight)
    {
        if(points.Count!=8 || !float.IsFinite(liftHeight) || calibration.Rows<=0 || calibration.Columns<=0 ||
            !double.IsFinite(calibration.FocalLengthY) || calibration.FocalLengthY<=0 ||
            !double.IsFinite(calibration.FocalLengthX) || calibration.FocalLengthX<=0)return null;
        // Camera NV install at 0x0065AB68/0x0065ADE0. Use the calibrated
        // edge rays (including distortion), not a fixed field of view.
        using var identity=new Pose3d(Mat3.Identity,new Vec3(0,0,0));
        var model=new CameraModel(calibration,identity);
        double upper=double.PositiveInfinity,lower=double.NegativeInfinity;
        for(int i=0;i<=16;i++)
        {
            double x=(double)calibration.Columns*i/16;
            var a=model.Undistort(new Vec2(x,0));var b=model.Undistort(new Vec2(x,calibration.Rows));
            if(!double.IsFinite(a.Y)||!double.IsFinite(b.Y))return null;
            upper=Math.Min(upper,a.Y);lower=Math.Max(lower,b.Y);
        }
        if(upper>=lower)return null;
        // Robot::ComputeLiftPose 0x005151AC, height conversion 0x005170B0.
        // The eight vertices are VisionComponent::SetPhysicalRobot
        // 0x00657F3C..0x00658050; camera relative transform 0x0065652A.
        using var lift=LiftGeometry.LiftPoseInRobotFrame(RobotState.LiftAngleRadFromHeight(liftHeight));
        bool Clear(double angle)
        {
            using var cam=HeadGeometry.CameraPoseInRobot(angle); // 0x00510FFC
            using var inverse=cam.Inverse();using var relative=inverse.Compose(lift);
            bool behind=true,above=true,below=true;
            foreach(var corner in points)
            {
                var p=relative.Apply(corner);
                behind &= p.Z<=0;
                above &= p.Y<upper*p.Z;
                below &= p.Y>lower*p.Z;
            }
            // Separating planes of the vertical view wedge, conservative
            // even for corners straddling the near plane. Ignore horizontal
            // clearance: a centred lift must not intrude into the view.
            return behind||above||below;
        }
        double min=HeadGeometry.MinHeadAngleRad,max=HeadGeometry.MaxHeadAngleRad;
        if(Clear(max))return (float)max;
        // Host numerical search (1/4 degree bracketing then bisection).
        // Return the highest clear angle, or no result rather than invent
        // a view if every sampled angle is obstructed.
        const double step=Math.PI/720;
        for(double a=max-step;a>=min-step;a-=step)
        {
            double left=Math.Max(min,a);
            if(Clear(left))
            {
                double right=Math.Min(max,left+step);
                for(int i=0;i<18;i++){double mid=(left+right)/2;if(Clear(mid))left=mid;else right=mid;}
                return (float)(left-1e-5);
            }
            if(left==min)break;
        }
        return null;
    }
}
