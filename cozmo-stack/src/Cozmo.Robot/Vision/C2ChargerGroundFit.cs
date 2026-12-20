namespace Cozmo.Robot.Vision;

// C2:charger-flat (operator/manager 2026-12-08). The shipped Camera solver
// (0x0085D89E..0x0085D8A2) has one unconstrained iterative solution, not a
// prior-aware ambiguity selector. This is an explicitly non-stock fit of the
// same known 3D corners and measured 2D corners using both planar branches.
// Branch choice: with a C2ChargerBranchConsensus (2026-12-09), the branch
// nearer the running multi-view consensus yaw; without one, lower raw RMS.
internal static class C2ChargerGroundFit
{
    internal sealed record Result(Pose3d Pose,Vec3 RawA,double YawA,double RmsA,
        Vec3 RawB,double YawB,double RmsB,double Rms,double MarkerCentreZ,string Choice="rms",double? ConsensusYaw=null)
    {
        /// <summary>Each branch's full rotation (diagnostics: tilt and lean of the marker; DockBranchReplayTests).</summary>
        internal Rotation3d RotA{get;init;}
        internal Rotation3d RotB{get;init;}
    }

    internal static Result? Solve(CameraModel camera,Pose3d rawRoot,double groundZ,
        IReadOnlyList<Vec3> corners,IReadOnlyList<Vec2> pixels,C2ChargerBranchConsensus? consensus=null,uint originId=0)
    {
        if(corners.Count!=4||pixels.Count!=4||!double.IsFinite(groundZ))return null;
        using var camRoot=camera.Pose.GetWithRespectToRoot();
        var rootToCam=camRoot.Rotation.Transposed();
        var cameraCentre=camRoot.Translation;
        var centre=corners.Aggregate(Vec3.Zero,(sum,p)=>sum+p)/4;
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
        double rmsA=RawCost(aRot,aPos),rmsB=RawCost(bRot,bPos);
        bool chooseA=rmsA<=rmsB;
        string choice="rms";double? consensusYaw=null;
        if(consensus is not null&&double.IsFinite(rmsA)&&double.IsFinite(rmsB)&&double.IsFinite(yawA)&&double.IsFinite(yawB))
        {
            consensusYaw=consensus.Add(originId,yawA,yawB);
            if(consensusYaw is {} cy)
            {
                double da=C2ChargerBranchConsensus.AngleDistance(yawA,cy),db=C2ChargerBranchConsensus.AngleDistance(yawB,cy);
                if(da!=db){chooseA=da<db;choice="consensus";}
            }
        }
        double rms=chooseA?rmsA:rmsB;
        if(!double.IsFinite(rms))return null;
        var yaw=chooseA?yawA:yawB;
        var position=chooseA?aPos:bPos;
        var rotation=Rotation3d.FromAngleAxis((float)yaw,new Vec3(0,0,1));
        var pose=new Pose3d(rotation,new Vec3(position.X,position.Y,groundZ),rawRoot.Name){Id=rawRoot.Id};
        pose.KeepInputFrameContextOf(rawRoot);
        Pose3d parent=null!;
        if(rawRoot.HasParent&&rawRoot.TryGetParent(ref parent))using(parent)pose.SetParent(parent);
        return new(pose,aPos,yawA,rmsA,bPos,yawB,rmsB,rms,(chooseA?aCentre:bCentre).Z,choice,consensusYaw)
            {RotA=aRot,RotB=bRot};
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

// C2:charger-flat multi-view branch consensus (manager 2026-12-09; our design, no
// engine counterpart: the shipped solver keeps one solution with no prior,
// 0x0085D89E). A planar marker gives two pose branches. The charger does not
// move while the robot does, so across sightings from different viewpoints the
// true branch keeps the same world yaw while the mirrored branch swings with the
// viewing direction. The consensus yaw is the value that best agrees with every
// sighting in this origin: argmin over candidates v of sum_i min(|v-yawA_i|,
// |v-yawB_i|). Candidates are the current estimate and the new sighting's two
// branches, so the estimate only moves when a new value fits the whole history
// better. No thresholds or tuned weights. History resets when the origin changes
// (a new origin is a new map; the charger is re-seen from scratch).
internal sealed class C2ChargerBranchConsensus
{
    private readonly List<(double A,double B)> _history=[];
    private uint _origin;
    private double? _estimate;

    internal double? Estimate=>_estimate;
    internal int Count=>_history.Count;
    /// <summary>Forget all views. Called when a charger mount starts, so only views from the current approach count:
    /// views taken before odometry drifted would otherwise outvote the current ones (robot session 2026-12-09, dock D).</summary>
    internal void Reset(){_history.Clear();_estimate=null;}

    /// <summary>Adds one view and returns the consensus yaw, or null while there is only one view: a single view fits
    /// both branches exactly, so it cannot choose, and the caller keeps the lower-RMS branch (robot session 2026-12-09,
    /// dock 2: right after the mount reset the first view's branch A became the estimate and stuck).</summary>
    internal double? Add(uint originId,double yawA,double yawB)
    {
        if(originId!=_origin||_history.Count==0){_history.Clear();_estimate=null;_origin=originId;}
        _history.Add((yawA,yawB));
        if(_history.Count==1)return null;
        double best=double.NaN,bestCost=double.PositiveInfinity;
        foreach(var v in _estimate is {} e?new[]{e,yawA,yawB}:new[]{yawA,yawB})
        {
            double cost=0;
            foreach(var (a,b) in _history)cost+=Math.Min(AngleDistance(v,a),AngleDistance(v,b));
            if(cost<bestCost){bestCost=cost;best=v;}
        }
        _estimate=best;
        return best;
    }

    internal static double AngleDistance(double a,double b)=>Math.Abs(Math.IEEERemainder(a-b,2*Math.PI));
}
