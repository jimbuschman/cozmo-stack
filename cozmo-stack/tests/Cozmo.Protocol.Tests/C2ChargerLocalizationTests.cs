using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ChargerLocalizationTests
{
    private sealed class Scene:IDisposable
    {
        internal readonly Fixture F;
        internal EngineRobot Owner=>F.Robot;
        internal BlockWorld World=>F.M.World;
        internal uint T;
        internal ObservableObject Anchor,Observed;
        internal HistRobotState Hist;
        internal Scene(CozmoC2Settings settings,double dx=20,double yawDeg=6)
        {
            F=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions {
                ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=settings });
            F.Motors();F.Rig.Tick();T=Owner.StoredState!.Timestamp;
            using var output=new HistRobotState();
            Assert.Equal(0u,Owner.PoseHistory.ComputeAndInsertKeyedState(T,output,out _,out _));
            HistRobotState? hist=null;uint key=0;
            Assert.Equal(0u,Owner.PoseHistory.GetComputedNative(T,ref hist,true,ref key));
            Hist=hist!;
            Anchor=Charger(150,0,0,Owner.CurrentOriginId);
            Anchor.InitializeNativeMarkerTimes();World.AddLocatedObject(Anchor);
            Observed=Charger(150-dx,0,yawDeg,Owner.CurrentOriginId);
            World.DelocalizeRobotFields();
        }
        internal ObservableObject Charger(double x,double y,double yaw,uint origin)
        {
            using var p=new Pose3d(Rotation3d.FromAngleAxis((float)(yaw*Math.PI/180),new Vec3(0,0,1)),
                new Vec3(x,y,0),parent:Owner.GetNativeOrigin(origin));
            return new ObservableObject(4,ObjectType.Charger_Basic,ChargerGeometry.Markers) {
                Pose=p,OriginId=origin,PoseState=PoseState.Known,LastObservedTimestamp=T,FromDistance=100 };
        }
        internal bool Process(params ObservableObject[] instances) =>
            World.C2LocalizeChargerFrame(Owner,instances.Length==0?[Observed]:instances,false,_=>false);
        public void Dispose()=>F.Dispose();
    }

    [Theory]
    [InlineData(0,0,true)]
    [InlineData(10,0,false)]
    [InlineData(0,8,false)]
    public void FlatChargerLocalizerDoesNotReintroduceTiltOrWrongPlane(double tilt,double z,bool accepted)
    {
        using var s=new Scene(new(){ChargerLocalize=true,ChargerFlat=true});
        using var pose=new Pose3d(Rotation3d.FromAngleAxis((float)(tilt*Math.PI/180),new Vec3(0,1,0)),
            new Vec3(150,0,z),parent:s.Owner.GetNativeOrigin(s.Owner.CurrentOriginId));
        s.Anchor.SetPose(pose,100,PoseState.Known);
        Assert.Equal(accepted,s.Process());
        Assert.Equal(0,s.Observed.Pose.Translation.Z,4);
        Assert.Equal(0,s.Observed.Pose.Quaternion.X);Assert.Equal(0,s.Observed.Pose.Quaternion.Y);
    }
    [Fact]
    public void SameOriginOffsetCorrectsNativeHistoryAndSendsAbsoluteLocalization()
    {
        using var s=new Scene(new(){ChargerLocalize=true});
        // Prior history at fixture x/y/yaw zero, observed charger at (130,0),
        // yaw +6; stationary anchor (150,0), yaw 0. R(-6) rotates robot
        // relative to inferred charger into the known anchor's frame.
        double a=6*Math.PI/180,c=Math.Cos(a),sin=Math.Sin(a);
        double expectedX=150-130*c,expectedY=130*sin;
        var cube=new ObservableObject(9,ObjectType.Block_LIGHTCUBE1,CubeGeometry.MarkersFor(ObjectType.Block_LIGHTCUBE1))
        { OriginId=s.Owner.CurrentOriginId,LastObservedTimestamp=s.T,PoseState=PoseState.Known };
        using(var p=new Pose3d(Rotation3d.Identity,new Vec3(100,30,22),parent:s.Owner.GetNativeOrigin(s.Owner.CurrentOriginId)))cube.Pose=p;
        uint frame=s.Owner.PoseFrameId;int mark=s.F.Rig.Mark();
        Assert.False(s.World.CanBeUsedForLocalization(s.Anchor)); // original 0x004EA66E remains false
        using var cameraParent=new Pose3d(s.Hist.Pose);
        using var frameCamera=new Pose3d(Rotation3d.Identity,new Vec3(4,0,8),parent:cameraParent);
        var camera=new CameraModel(s.F.M.Vision.Calibration!,frameCamera);
        Assert.True(s.World.C2LocalizeChargerFrame(s.Owner,[s.Observed,cube],false,_=>false,camera));
        Assert.Equal(s.Hist.Pose.Transform,cameraParent.Transform);
        Assert.Equal(frame+1,s.Owner.PoseFrameId);
        Assert.Equal(expectedX,s.Owner.MainPose.Translation.X,3);
        Assert.Equal(expectedY,s.Owner.MainPose.Translation.Y,3);
        Assert.Equal(-a,s.Owner.MainPose.AngleAroundZ,4);
        Assert.Equal(150,s.Observed.NativePose.Translation.X,3);
        Assert.Equal(0,s.Observed.NativePose.Translation.Y,3);
        Assert.Equal(0,s.Observed.NativePose.AngleAroundZ,4);
        Assert.Equal(150-30*c+30*sin,cube.NativePose.Translation.X,3);
        Assert.Equal(30*sin+30*c,cube.NativePose.Translation.Y,3);
        Assert.Equal(4u,s.World.LocalizedToObjectId);
        var report=Assert.IsType<ChargerLocalizationReport>(s.Owner.LastC2ChargerLocalization);
        Assert.Equal(s.T,report.TimestampMs);Assert.Equal(-6,report.CorrectionDegrees,3);
        Assert.Equal(Math.Sqrt(expectedX*expectedX+expectedY*expectedY),report.CorrectionMm,3);
        Assert.Contains(s.F.Rig.Log,l=>l.Contains("C2:charger-localize:")&&l.Contains("correctionDeg=-6.00")&&l.Contains("sightingDistanceMm=")&&l.Contains("headDeg="));
        Assert.False(s.Process()); // stationary; no repeated native frame
        s.F.Rig.Tick();
        var msg=Assert.Single(s.F.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        Assert.Equal(s.T,msg.Timestamp);Assert.Equal(frame+1,msg.PoseFrameId);
        Assert.Equal(s.Owner.CurrentOriginId,msg.PoseOriginId);
        Assert.Equal(expectedX,msg.PoseX,3);Assert.Equal(expectedY,msg.PoseY,3);Assert.Equal(-a,msg.PoseAngleRad,4);
        using var bridge=new CozmoBridge(s.F.Rig.Robot);
        var state=bridge.GetState();
        Assert.Equal(System.Text.Json.JsonValueKind.Object,state.GetProperty("chargerLocalization").ValueKind);
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("off")]
    [InlineData("far")]
    [InlineData("wide")]
    [InlineData("high")]
    [InlineData("angle")]
    [InlineData("camera-moving-frame")]
    [InlineData("moving-now")]
    [InlineData("moving-at-frame")]
    [InlineData("head-moving")]
    [InlineData("off-treads")]
    [InlineData("other-origin")]
    [InlineData("stationary")]
    public void BadGateDoesNotChangePoseOrSendLocalization(string reason)
    {
        var settings=reason=="baseline"?CozmoC2Settings.Baseline:
            reason=="off"?CozmoC2Settings.McpDefaults.Without(["charger-localize"]):new(){ChargerLocalize=true};
        using var s=new Scene(settings,reason=="far"?60:20);
        if(reason is "wide" or "high" or "angle")
        {
            using var pose=new Pose3d(Rotation3d.FromAngleAxis(reason=="angle"?MathF.PI/2:0,new Vec3(0,0,1)),
                new Vec3(130,reason=="wide"?41:0,reason=="high"?16:0),parent:s.Owner.GetNativeOrigin(s.Owner.CurrentOriginId));
            s.Observed.Pose=pose;
        }
        if(reason=="moving-now")s.World.MovementBytes=()=>(false,true);
        if(reason=="head-moving")s.World.MovementBytes=()=>(true,false);
        if(reason=="off-treads")s.World.OnTreads=()=>false;
        if(reason=="other-origin")
        {
            uint other=s.Owner.CurrentOriginId;
            s.Owner.Delocalize(false);s.F.Motors();s.F.Rig.Tick();
            Assert.NotEqual(other,s.Owner.CurrentOriginId);
            s.Observed=s.Charger(130,0,6,s.Owner.CurrentOriginId);
        }
        if(reason=="stationary")Assert.True(s.World.SetLocalizedTo(s.Anchor));
        uint frame=s.Owner.PoseFrameId;int mark=s.F.Rig.Mark();
        var before=s.Owner.MainPose.Transform;
        Assert.False(s.World.C2LocalizeChargerFrame(s.Owner,[s.Observed],reason=="camera-moving-frame",_=>reason=="moving-at-frame"));
        Assert.Equal(frame,s.Owner.PoseFrameId);Assert.Equal(before,s.Owner.MainPose.Transform);
        Assert.Null(s.Owner.LastC2ChargerLocalization);
        Assert.False(s.World.CanBeUsedForLocalization(s.Anchor));
        s.F.Rig.Tick();Assert.Empty(s.F.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
    }

    [Fact]
    public void OlderChargerObservationCannotSupersedeAnAcknowledgedNewerHeadingFrame()
    {
        using var s=new Scene(new(){ChargerLocalize=true,HeadingScale=true});
        uint initial=s.Owner.PoseFrameId;
        s.F.Motors();s.F.Rig.Tick();
        uint newer=s.Owner.StoredState!.Timestamp;
        Assert.True(newer>s.T);
        using var pose=new Pose3d(s.Owner.MainPose);
        Assert.Equal(0u,s.Owner.C2AddVisionOnlyState(newer,pose,0,0));
        Assert.Equal(initial+1,s.Owner.PoseFrameId);
        Assert.False(s.Process()); // pending flag
        s.Owner.SendPendingVisionLocalization();
        Assert.False(s.Process()); // unacknowledged frame
        s.F.Motors();s.F.Rig.Tick();
        Assert.Equal(initial+1,s.Owner.StoredState!.PoseFrameId);
        Assert.False(s.Process()); // older vision timestamp, even after ack
        Assert.Equal(initial+1,s.Owner.PoseFrameId);
        Assert.Null(s.Owner.LastC2ChargerLocalization);
    }

    [Fact]
    public void NativeRenderedSightingsUseTheSameOriginExtension()
    {
        using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=new(){ChargerLocalize=true}});
        uint image=3000;
        for(int i=0;i<6;i++){f.Motors();f.Image(++image,true,150,markerObjectType:ObjectType.Charger_Basic);}
        var anchor=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==ObjectType.Charger_Basic));
        var origin=f.Robot.CurrentOriginId;
        Assert.Equal(anchor.ObjectId,f.M.World.LocalizedToObjectId);
        Assert.Null(f.Robot.LastC2ChargerLocalization);
        f.M.World.NoteRobotState(true,false);
        int mark=f.Rig.Mark();
        for(int i=0;i<6&&!f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>().Any();i++)
        {f.Motors();f.Image(++image,true,130,markerObjectType:ObjectType.Charger_Basic);f.Rig.Tick();}
        var msg=Assert.Single(f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        Assert.Equal(origin,msg.PoseOriginId);
        Assert.Equal(anchor.ObjectId,f.Robot.LastC2ChargerLocalization!.ObjectId);
        Assert.InRange(f.Robot.LastC2ChargerLocalization.CorrectionMm,5,45);
    }
}
