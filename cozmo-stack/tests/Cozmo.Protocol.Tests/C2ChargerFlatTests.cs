using System.Buffers.Binary;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ChargerFlatTests
{
    [Fact]
    public void EnabledInMcpDefaultsAndStartupButNotBaseline()
    {
        Assert.True(CozmoC2Settings.McpDefaults.ChargerFlat);
        Assert.True(CozmoC2Settings.McpStartup.ChargerFlat);
        Assert.Contains(CozmoC2Settings.ChargerFlatName,CozmoC2Settings.McpStartup.ActiveExtensions);
        Assert.False(CozmoC2Settings.Baseline.ChargerFlat);
        Assert.False(CozmoC2Settings.McpStartup.Without(["charger-flat"]).ChargerFlat);
        Assert.DoesNotContain(CozmoC2Settings.ChargerFlatName,CozmoC2Settings.StockResetOff);
    }

    [Fact]
    public void LargeTiltUsesProjectedOutwardMarkerNormalAndPreservesRoot()
    {
        using var root=new Pose3d("root"){Id=4};
        var yaw=Rotation3d.FromAngleAxis(.7f,new Vec3(0,0,1));
        var pitch=Rotation3d.FromAngleAxis(1.1f,new Vec3(0,1,0));
        var roll=Rotation3d.FromAngleAxis(.4f,new Vec3(1,0,0));
        using var input=new Pose3d(yaw*pitch*roll,new Vec3(50,-40,17),parent:root);
        using var flat=BlockWorld.C2FlatChargerPose(input,-3);
        Assert.NotNull(flat);Assert.Equal(new Vec3(50,-40,-3),flat.Translation);
        Assert.Equal(.7,flat.AngleAroundZ,5);Assert.Equal(0,flat.Quaternion.X);Assert.Equal(0,flat.Quaternion.Y);
        Assert.True(PoseTreeNode.HasSameRoot(flat.Node,root.Node));
        using var vertical=new Pose3d(Rotation3d.FromAngleAxis(MathF.PI/2,new Vec3(0,1,0)),new Vec3(0,0,0));
        Assert.Null(BlockWorld.C2FlatChargerPose(vertical,0));
    }

    [Theory]
    [InlineData(-.35f,-.20f,7,0)]
    [InlineData(.35f,.10f,-3,0)]
    [InlineData(0f,-.08f,0,0)]
    [InlineData(.15f,-.08f,7,-11)]
    public void GroundFitRecoversKnownPoseFromCalibratedCorners(float yawOffset,float head,float ground,float observedHeightOffset)
    {
        using var robot=new Pose3d(Rotation3d.Identity,new Vec3(0,0,ground));
        using var cameraPose=HeadGeometry.CameraPoseInWorld(robot,head);
        var camera=new CameraModel(CameraCalibration.Nominal(),cameraPose);
        const double x=150,y=12;
        double yaw=yawOffset;
        using var actual=new Pose3d(Rotation3d.FromAngleAxis((float)yaw,new Vec3(0,0,1)),new Vec3(x,y,ground+observedHeightOffset));
        var corners=ChargerGeometry.Markers[0].CornersOnObject();
        var pixels=corners.Select(p=>camera.Project(actual.Apply(p))!.Value).ToArray();
        var solved=PoseEstimation.Solve(camera,corners,pixels);
        Assert.NotNull(solved);
        using var relative=solved.ObjectInCamera;using var raw=cameraPose.Compose(relative);
        var fit=C2ChargerGroundFit.Solve(camera,raw,ground,corners,pixels);
        Assert.NotNull(fit);using var pose=fit.Pose;
        Assert.InRange(Math.Abs(pose.Translation.X-x),0,.03);
        Assert.InRange(Math.Abs(pose.Translation.Y-y),0,.03);
        Assert.Equal(ground,pose.Translation.Z,5);
        Assert.InRange(Math.Abs(Math.IEEERemainder(pose.AngleAroundZ-yaw,Math.Tau)),0,.0003);
        Assert.InRange(fit.Rms,0,.001);
        Assert.InRange(Math.Abs(fit.MarkerCentreZ-(ground+observedHeightOffset+ChargerGeometry.MarkerZMm)),0,.03);
        Assert.Equal(Math.Min(fit.RmsA,fit.RmsB),fit.Rms);
    }

    private static Fixture Create(bool enabled) => new(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.Baseline with {ChargerFlat=enabled}
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeMarkerPipelineStoresChargerAndDrivesDockSignal(bool enabled)
    {
        using var f=Create(enabled);f.Rig.Robot.SetEnableFreeplayActivity(false);
        const float chargerX=130;
        for(uint id=1;id<=3;id++){f.Motors();f.Image(id,true,chargerX,markerObjectType:ObjectType.Charger_Basic);}
        var obj=Assert.Single(f.M.World.LocatedObjects.Where(o=>o.Type==ObjectType.Charger_Basic));
        if(enabled){Assert.Equal(0,obj.Pose.Translation.Z,5);Assert.Equal(0,obj.Pose.Quaternion.X);Assert.Equal(0,obj.Pose.Quaternion.Y);}
        var marker=Assert.Single(obj.Markers);
        Assert.True(f.M.Docking.StartNativeDock(f.Robot,obj.ObjectId,unchecked((short)marker.Code),DockAction.Align,PathMotionProfile.Default));
        int mark=f.Rig.Mark();f.Motors();f.Image(4,true,chargerX,markerObjectType:ObjectType.Charger_Basic);
        var wire=Assert.Single(f.Rig.SentSince(mark).OfType<DockingErrorSignal>());
        if(enabled){Assert.Equal(22,wire.ZDist,3);Assert.Equal(0,obj.Pose.Translation.Z,5);Assert.Equal(f.M.Vision.LastResult!.Timestamp,marker.LastObservedTimestamp);}
        Assert.Equal(enabled,f.Rig.Log.Any(l=>l.Contains("C2:charger-flat: t=")));
    }
    // Same actual decoded still frames and calibration used by DOCK-SIGHTINGS-2.
    // Run the observation/confirmation production seam, not a calculation on the public report.
    internal static void ReplayStoredStillPoses((CameraFrame Frame,GrayImage Gray)[] frames,List<RobotState> states,CameraCalibration calibration)
    {
        // Independent OpenCV IPPE on native-detector corners; select minimum raw RMS.
        var uprightOracle = new Dictionary<uint,(double Yaw,double Rms)>
        {
            [75080]=(3.06971306,.106396),[75550]=(3.00990139,.118404),
            [75960]=(3.08527609,.087594),[78120]=(3.09984642,.158411),
            [129370]=(3.08917342,.012856),[129640]=(3.05330755,.008924),
            [130115]=(3.03009535,.047632),[133495]=(3.05236331,.040257),
            [134775]=(3.04222738,.061854),[134845]=(3.03710754,.081480),
            [134910]=(3.06272659,.062346),
        };
        // 3ce39377 introduced per-approach branch consensus. Independent
        // OpenCV IPPE on the same captured/native detector corners, followed
        // by the specified cumulative min circular-distance cost (candidate
        // labels are arbitrary, either initial tie converges at 75550).
        var consensusOracle = new Dictionary<uint,double>
        {
            [75550]=3.12440101,[75960]=3.08527609,[78120]=3.09984642,
            [129370]=3.08917342,[129640]=3.08948134,[130115]=3.11161698,
            [133495]=3.08834037,[134775]=3.09787199,[134845]=3.10256755,
            [134910]=3.07784247,
        };
        var flat=Replay(true); var stock=Replay(false);
        Assert.True(flat.Count>=9); Assert.True(stock.Count>=9);
        foreach(var observation in flat)
        {
            Assert.Equal(0,observation.Z,5);Assert.Equal(0,observation.Tilt,5);
            // The first pair has equal consensus cost, so either IPPE
            // branch is valid. Subsequent frames have a measured sequence.
            double error=observation.Ts==75080
                ?Math.Min(Math.Abs(Math.IEEERemainder(observation.Yaw-3.06971306,Math.Tau)),Math.Abs(Math.IEEERemainder(observation.Yaw-3.06644376,Math.Tau)))
                :Math.Abs(Math.IEEERemainder(observation.Yaw-consensusOracle[observation.Ts],Math.Tau));
            Assert.InRange(error,0,.001);
            Assert.Equal(observation.Ts,observation.MarkerStamp);
        }
        Assert.Contains(stock,p=>Math.Abs(p.Z)>5&&p.Tilt>5*Math.PI/180);
        // Translate the exposure frame; the keyed historical pose, not the fallback, sets ground.
        var elevated=Replay(true,7);
        Assert.Equal(flat.Count,elevated.Count);
        Assert.All(elevated,p=>Assert.Equal(7,p.Z,5));

        List<(uint Ts,double Z,double Tilt,double Yaw,uint? MarkerStamp)> Replay(bool enabled,float groundOffset=0)
        {
            using var f=Create(enabled);f.Rig.Robot.SetEnableFreeplayActivity(false);
            var world=f.M.World;var root=f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId);
            var detector=new MarkerDetector();var result=new List<(uint,double,double,double,uint?)>();
            foreach(var (frame,gray) in frames.OrderBy(x=>x.Frame.Timestamp))
            {
                uint ts=frame.Timestamp;var state=states.MinBy(s=>Math.Abs((long)s.Timestamp-ts))!;
                using var historic=new Pose3d(Rotation3d.FromAngleAxis(state.Pose.Angle,new Vec3(0,0,1)),new Vec3(state.Pose.X,state.Pose.Y,state.Pose.Z+groundOffset),parent:root);
                using var local=HeadGeometry.CameraPoseInRobot(state.HeadAngle);
                using var cameraPose=new Pose3d(local.Transform,parent:historic);
                var camera=new CameraModel(calibration,cameraPose);
                var markers=detector.Detect(VisionSystem.SelectMarkerImage(gray),ts).Where(m=>m.Code==MarkerType.Charger).ToArray();
                Assert.Single(markers);
                if(enabled&&groundOffset==0)
                {
                    var corners=ChargerGeometry.Markers[0].CornersOnObject();
                    var rawSolve=PoseEstimation.Solve(camera,corners,markers[0].Corners);
                    Assert.NotNull(rawSolve);
                    using var relative=rawSolve.ObjectInCamera;
                    using var cameraRoot=cameraPose.GetWithRespectToRoot();
                    using var raw=cameraRoot.Compose(relative);
                    var opt=C2ChargerGroundFit.Solve(camera,raw,0,corners,markers[0].Corners);
                    Assert.NotNull(opt);using var fit=opt.Pose;
                    var expect=uprightOracle[ts];
                    Assert.InRange(Math.Abs(Math.IEEERemainder(fit.AngleAroundZ-expect.Yaw,Math.Tau)),0,.001);
                    Assert.InRange(Math.Abs(opt.Rms-expect.Rms),0,.005);
                }
                using var fallback=new Pose3d(Rotation3d.FromAngleAxis(state.Pose.Angle,new Vec3(0,0,1)),new Vec3(state.Pose.X,state.Pose.Y,state.Pose.Z),parent:root);
                var pd=new VisionPoseData(ts,fallback,state.HeadAngle,state.LiftAngle,false,false);
                world.UpdateObservedMarkers(markers,camera,ts,pd,null,null,t=>t==ts?historic:null,_=>false);
                var located=world.LocatedObjects.SingleOrDefault(o=>o.Type==ObjectType.Charger_Basic);
                if(located is null)continue;
                using var pose=located.NativePose.GetWithRespectToRoot();var q=pose.Quaternion;
                double tilt=2*Math.Asin(Math.Min(1,Math.Sqrt(q.X*q.X+q.Y*q.Y)));
                result.Add((ts,pose.Translation.Z,tilt,pose.AngleAroundZ,located.Markers[0].LastObservedTimestamp));
            }
            return result;
        }
    }
    [Fact]
    public void RecordedHandheldLightElevatedPreDockGoalReturnsToNativeFloorOffset()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC8_HANDHELD_DOCK_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        byte[]? body=null;
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(row.GetProperty("kind").GetString()!="engine-to-game"||row.GetProperty("tag").GetString()!="0x44")continue;
            var data=Convert.FromHexString(row.GetProperty("bodyHex").GetString()!);
            if(BinaryPrimitives.ReadUInt32LittleEndian(data)==403210&&BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8))==13){body=data;break;}
        }
        Assert.NotNull(body);
        float F(int i)=>BitConverter.ToSingle(body,i);
        using var root=new Pose3d("Origin1"){Id=1};
        using var raw=new Pose3d(new Rotation3d(F(44),F(48),F(52),F(56)),new Vec3(F(32),F(36),F(40)),parent:root);
        using var robot=new Pose3d(Rotation3d.FromAngleAxis(-2.226567745f,new Vec3(0,0,1)),new Vec3(-119.004074f,-128.536636f,0),parent:root);
        using var flat=BlockWorld.C2FlatChargerPose(raw,robot.Translation.Z);
        Assert.NotNull(flat);
        var charger=new ObservableObject(0,ObjectType.Charger_Basic,ChargerGeometry.Markers){OriginId=1};
        var old=Goal(raw); var corrected=Goal(flat);
        using(old)using(corrected)
        {
            Assert.InRange(old.Translation.Z,76.4,76.6);
            // Native generator 22-15.5 is the intended clearance, not a new Z=0 goal clamp.
            Assert.Equal(6.5,corrected.Translation.Z,3);
            Assert.Equal(0,corrected.Quaternion.X);Assert.Equal(0,corrected.Quaternion.Y);
        }
        Pose3d Goal(Pose3d pose)
        {
            charger.SetPose(pose,100,PoseState.Known);
            var goals=new List<PreActionPose>();
            CubePreActionPoses.GetCurrentPreActionPoses(charger,[PreActionType.Docking],[],robot,0,[],goals);
            return Assert.Single(goals).WorldPose;
        }
    }
}
