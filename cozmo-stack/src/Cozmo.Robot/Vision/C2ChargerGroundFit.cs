namespace Cozmo.Robot.Vision;

// C2:charger-flat (operator/manager 2026-12-08). The shipped Camera solver
// (0x0085D89E..0x0085D8A2) has one unconstrained iterative solution, not a
// prior-aware ambiguity selector. This is an explicitly non-stock fit of the
// same known 3D corners and measured 2D corners with tilt fixed and height free.
// Only after minimizing reprojection error is stored Z set to the historical ground.
internal static class C2ChargerGroundFit
{
    internal sealed record Result(Pose3d Pose,Vec3 RawA,double YawA,double RmsA,
        Vec3 RawB,double YawB,double RmsB,double FitRmsA,double FitRmsB,double Rms,double FittedMarkerCentreZ);

    // Object-centred translation is ill-conditioned with yaw for a small
    // marker 86 mm from the origin. Optimize marker-centre XYZ and yaw instead;
    // this is a change of variables, not a pose prior.
    internal static Result? Solve(CameraModel camera,Pose3d rawRoot,double groundZ,
        IReadOnlyList<Vec3> corners,IReadOnlyList<Vec2> pixels)
    {
        if(corners.Count!=4||pixels.Count!=4||!double.IsFinite(groundZ))return null;
        using var camRoot=camera.Pose.GetWithRespectToRoot();
        var rootToCam=camRoot.Rotation.Transposed();
        var cameraCentre=camRoot.Translation;
        var centre=corners.Aggregate(Vec3.Zero,(sum,p)=>sum+p)/4;
        var scale=Math.Sqrt(corners.Sum(p=>(p-centre).Dot(p-centre))/4);
        if(!(scale>0))return null;
        // Compute both IPPE-style planar candidates from the measured homography.
        // Unlike the native one-solution iterative solver, the two signs of the
        // out-of-plane row are retained even if subsequent unconstrained LM
        // would converge to the same local minimum.
        var candidates=PlanarCandidates(camera,corners,pixels,centre);
        if(candidates is null)return null;
        var (a,b)=candidates.Value;
        var aRot=camRoot.Quaternion*a.Rotation;
        var bRot=camRoot.Quaternion*b.Rotation;
        var aPos=cameraCentre+camRoot.Quaternion.Rotate(a.Position);
        var bPos=cameraCentre+camRoot.Quaternion.Rotate(b.Position);
        var aCentre=aPos+aRot.Rotate(centre);
        var bCentre=bPos+bRot.Rotate(centre);
        double Yaw(Rotation3d r)
        {
            var x=r.Rotate(new Vec3(1,0,0));
            return Math.Atan2(x.Y,x.X);
        }
        double RawCost(Rotation3d r,Vec3 t)
        {
            double sum=0;
            for(int i=0;i<4;i++)
            {
                var p=camera.ProjectCameraPoint(rootToCam*(t+r.Rotate(corners[i])-cameraCentre));
                if(p is null)return double.PositiveInfinity;
                sum+=(p.Value-pixels[i]).LengthSq;
            }
            return Math.Sqrt(sum/4);
        }
        double yawA=Yaw(aRot),yawB=Yaw(bRot);
        var fitA=Fit(aCentre,yawA);
        var fitB=Fit(bCentre,yawB);
        var best=!double.IsFinite(fitB.Cost)||fitA.Cost<=fitB.Cost?fitA:fitB;
        if(!double.IsFinite(best.Cost))return null;
        double yaw=Math.IEEERemainder(best.Parameters[3]/scale,Math.Tau);
        var rotation=Rotation3d.FromAngleAxis((float)yaw,new Vec3(0,0,1));
        var position=new Vec3(best.Parameters[0],best.Parameters[1],best.Parameters[2])-RotateZ(centre,yaw);
        var pose=new Pose3d(rotation,new Vec3(position.X,position.Y,groundZ),rawRoot.Name){Id=rawRoot.Id};
        pose.KeepInputFrameContextOf(rawRoot);
        Pose3d parent=null!;
        if(rawRoot.HasParent&&rawRoot.TryGetParent(ref parent))using(parent)pose.SetParent(parent);
        return new(pose,aPos,yawA,RawCost(aRot,aPos),bPos,yawB,RawCost(bRot,bPos),
            Math.Sqrt(fitA.Cost/4),Math.Sqrt(fitB.Cost/4),Math.Sqrt(best.Cost/4),best.Parameters[2]);

        (double[] Parameters,double Cost) Fit(Vec3 seed,double heading)
        {
            double[] p=[seed.X,seed.Y,seed.Z,heading*scale];
            double[] error=new double[8];
            double cost=Residual(p,error);
            double damping=.001;
            for(int iteration=0;iteration<40&&double.IsFinite(cost);iteration++)
            {
                var jac=new double[8,4];
                // Central differences in scaled physical coordinates, double precision;
                // derivative step/convergence are numerical tolerances, not a detection threshold.
                const double h=1e-4;
                bool valid=true;
                for(int j=0;j<4;j++)
                {
                    var plus=(double[])p.Clone();var minus=(double[])p.Clone();
                    plus[j]+=h;minus[j]-=h;
                    double[] ep=new double[8],em=new double[8];
                    if(!double.IsFinite(Residual(plus,ep))||!double.IsFinite(Residual(minus,em))){valid=false;break;}
                    for(int i=0;i<8;i++)jac[i,j]=(ep[i]-em[i])/(2*h);
                }
                if(!valid)break;
                var normalMatrix=new double[4,4];var gradient=new double[4];
                for(int j=0;j<4;j++)for(int i=0;i<8;i++)
                {
                    gradient[j]+=jac[i,j]*error[i];
                    for(int k2=0;k2<4;k2++)normalMatrix[j,k2]+=jac[i,j]*jac[i,k2];
                }
                bool improved=false;
                for(int attempt=0;attempt<12;attempt++)
                {
                    var m=(double[,])normalMatrix.Clone();
                    for(int j=0;j<4;j++)m[j,j]+=damping*Math.Max(normalMatrix[j,j],1e-12);
                    var step=SolveLinear(m,gradient);
                    if(step is null)break;
                    double[] trial=[p[0]-step[0],p[1]-step[1],p[2]-step[2],p[3]-step[3]];
                    var e=new double[8];double next=Residual(trial,e);
                    if(next<cost)
                    {
                        double decrease=cost-next;p=trial;error=e;cost=next;damping=Math.Max(damping/10,1e-12);improved=true;
                        if(decrease<1e-10||step.Sum(x=>x*x)<1e-14)return(p,cost);
                        break;
                    }
                    damping*=10;
                }
                if(!improved)break;
            }
            return(p,cost);
        }
        double Residual(double[] p,double[] residual)
        {
            double heading=p[3]/scale,sum=0;
            var markerCentre=new Vec3(p[0],p[1],p[2]);
            for(int i=0;i<4;i++)
            {
                var world=markerCentre+RotateZ(corners[i]-centre,heading);
                var projected=camera.ProjectCameraPoint(rootToCam*(world-cameraCentre));
                if(projected is null)return double.PositiveInfinity;
                var e=projected.Value-pixels[i];residual[2*i]=e.X;residual[2*i+1]=e.Y;sum+=e.LengthSq;
            }
            return sum;
        }
    }

    private readonly record struct Candidate(Rotation3d Rotation,Vec3 Position);

    // Plane coordinates are object Y and Z (charger marker on object X=86).
    // Compute the homography in undistorted normalized image coordinates with
    // h33=1. Rotate the view to put its centroid ray on +Z, then take the
    // Jacobian there. If J is the 2x2 Jacobian, sigma_max(J) is inverse depth:
    // A=J/sigma_max has one singular value 1. The missing row z satisfies
    // z^T z=I-A^T A, giving the two signs (the planar pose ambiguity).
    private static (Candidate A,Candidate B)? PlanarCandidates(CameraModel camera,
        IReadOnlyList<Vec3> corners,IReadOnlyList<Vec2> pixels,Vec3 centre)
    {
        var rays=pixels.Select(camera.Undistort).ToArray();
        var m=new double[8,8];var rhs=new double[8];
        for(int i=0;i<4;i++)
        {
            double u=corners[i].Y-centre.Y,v=corners[i].Z-centre.Z,x=rays[i].X,y=rays[i].Y;
            int row=2*i;
            m[row,0]=u;m[row,1]=v;m[row,2]=1;m[row,6]=-x*u;m[row,7]=-x*v;rhs[row]=x;
            m[row+1,3]=u;m[row+1,4]=v;m[row+1,5]=1;m[row+1,6]=-y*u;m[row+1,7]=-y*v;rhs[row+1]=y;
        }
        var h=SolveLinear(m,rhs);
        if(h is null)return null;
        var ray=new Vec3(h[2],h[5],1);
        var axis=ray.Normalized();
        var e1=(new Vec3(1,0,0)-axis*axis.X).Normalized();
        var e2=axis.Cross(e1);
        var du=new Vec3(h[0],h[3],h[6]);var dv=new Vec3(h[1],h[4],h[7]);
        double j00=e1.Dot(du)/ray.Length,j01=e1.Dot(dv)/ray.Length;
        double j10=e2.Dot(du)/ray.Length,j11=e2.Dot(dv)/ray.Length;
        double aa=j00*j00+j10*j10,bb=j01*j01+j11*j11,ab=j00*j01+j10*j11;
        double sigma=Math.Sqrt((aa+bb+Math.Sqrt((aa-bb)*(aa-bb)+4*ab*ab))/2);
        if(!(sigma>0)||!double.IsFinite(sigma))return null;
        double a00=j00/sigma,a01=j01/sigma,a10=j10/sigma,a11=j11/sigma;
        double z0=Math.Sqrt(Math.Max(0,1-a00*a00-a10*a10)),z1=Math.Sqrt(Math.Max(0,1-a01*a01-a11*a11));
        if(a00*a01+a10*a11>0)z1=-z1;
        var a=Build(1);var b=Build(-1);
        return a is {} first&&b is {} second?(first,second):null;

        Candidate? Build(int sign)
        {
            var ry=(e1*a00+e2*a10+axis*(sign*z0)).Normalized();
            var rz=(e1*a01+e2*a11+axis*(sign*z1)).Normalized();
            var rx=ry.Cross(rz).Normalized();
            rz=rx.Cross(ry);
            var rotation=Rotation3d.FromMatrix(new Mat3(rx.X,ry.X,rz.X,rx.Y,ry.Y,rz.Y,rx.Z,ry.Z,rz.Z));
            // Translation least-squares in normalized projection equations for
            // the rotated marker-centred 3D points. All four rays participate.
            var mtm=new double[3,3];var mtb=new double[3];
            for(int i=0;i<4;i++)
            {
                var p=rotation.Rotate(corners[i]-centre);var r=rays[i];
                Add([1,0,-r.X],r.X*p.Z-p.X);
                Add([0,1,-r.Y],r.Y*p.Z-p.Y);
            }
            var t=SolveLinear(mtm,mtb);if(t is null)return null;
            var markerCentre=new Vec3(t[0],t[1],t[2]);
            if(markerCentre.Z<=0)return null;
            return new Candidate(rotation,markerCentre-rotation.Rotate(centre));

            void Add(double[] row,double value)
            {
                for(int j=0;j<3;j++)
                {
                    mtb[j]+=row[j]*value;
                    for(int k=0;k<3;k++)mtm[j,k]+=row[j]*row[k];
                }
            }
        }
    }

    private static Vec3 RotateZ(Vec3 p,double yaw)
    {double c=Math.Cos(yaw),s=Math.Sin(yaw);return new(c*p.X-s*p.Y,s*p.X+c*p.Y,p.Z);}

    private static double[]? SolveLinear(double[,] m,double[] b)
    {
        int n=b.Length;var x=(double[])b.Clone();
        for(int i=0;i<n;i++)
        {
            int pivot=i;for(int j=i+1;j<n;j++)if(Math.Abs(m[j,i])>Math.Abs(m[pivot,i]))pivot=j;
            if(!double.IsFinite(m[pivot,i])||Math.Abs(m[pivot,i])<1e-20)return null;
            if(pivot!=i){for(int j=0;j<n;j++)(m[i,j],m[pivot,j])=(m[pivot,j],m[i,j]);(x[i],x[pivot])=(x[pivot],x[i]);}
            for(int j=i+1;j<n;j++)
            {
                double f=m[j,i]/m[i,i];for(int k=i;k<n;k++)m[j,k]-=f*m[i,k];x[j]-=f*x[i];
            }
        }
        for(int i=n-1;i>=0;i--){for(int j=i+1;j<n;j++)x[i]-=m[i,j]*x[j];x[i]/=m[i,i];}
        return x.All(double.IsFinite)?x:null;
    }
}
