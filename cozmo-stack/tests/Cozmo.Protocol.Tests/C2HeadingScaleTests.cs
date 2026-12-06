using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2HeadingScaleTests
{
    private sealed class TempFiles:IDisposable
    {
        internal string Path {get;}=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"cozmo-heading-tests-"+Guid.NewGuid().ToString("N"));
        internal string ScaleFile(uint serial=2)=>System.IO.Path.Combine(Path,"heading-scale",$"{serial:X8}.json");
        internal void Seed(double factor,uint serial=2)
        {
            var path=ScaleFile(serial);Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path,System.Text.Json.JsonSerializer.Serialize(new{Version=1,Serial=serial,Factor=factor}));
        }
        internal Fixture Create(bool enabled,bool chargerLocalize=false)=>new(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=Path,C2=new(){HeadingScale=enabled,ChargerLocalize=chargerLocalize}});
        public void Dispose(){if(Directory.Exists(Path))Directory.Delete(Path,true);}
    }
    private static double Wrap(double a)=>Math.IEEERemainder(a,Math.Tau);
    private static RobotState Clone(RobotState state)=>Assert.IsType<RobotState>(RobotMessage.Parse(state.ToBytes()));

    [Theory]
    [InlineData(true,1.03)]
    [InlineData(true,1.0)]
    [InlineData(false,1.03)]
    public void RecordedDecemberFourRevolutionCorrectsPoseAndFirmwareFrameOnlyWhenScaled(bool enabled,double factor)
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC4_HEADING_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var samples=RecordedRobotInput.ReadInbound(bundle,t=>t>=104300,108800,[0xF0],discardRetries:true)
            .Select(row=>(RobotState)row.Message).ToArray();
        Assert.Equal(151,samples.Length);Assert.Equal(1,samples.Select(s=>(s.PoseOriginId,s.PoseFrameId)).Distinct().Count());
        double measured=0,turning=0;
        for(int i=1;i<samples.Length;i++)
        {
            double d=Wrap(samples[i].Pose.Angle-samples[i-1].Pose.Angle);
            measured+=d;
            if(samples[i].Has(RobotStatusFlag.AreWheelsMoving)||samples[i-1].Has(RobotStatusFlag.AreWheelsMoving))turning+=d;
        }
        Assert.InRange(measured*180/Math.PI,360.02,360.05);
        using var files=new TempFiles();files.Seed(factor);
        using var f=files.Create(enabled);f.Motors();f.Rig.Tick();
        var owner=f.Robot;uint timestamp=owner.StoredState!.Timestamp+33,origin=owner.CurrentOriginId,initialFrame=owner.PoseFrameId;
        uint wireFrame=initialFrame;double firmwareShift=0;
        int count=0,mark=f.Rig.Mark();
        foreach(var recorded in samples)
        {
            var state=Clone(recorded);
            double raw=Wrap(recorded.Pose.Angle-samples[0].Pose.Angle);
            state.Timestamp=timestamp+unchecked(recorded.Timestamp-samples[0].Timestamp);
            state.PoseOriginId=origin;state.PoseFrameId=wireFrame;
            state.Pose.X-=samples[0].Pose.X;state.Pose.Y-=samples[0].Pose.Y;
            state.Pose.Angle=(float)Wrap(raw+firmwareShift);
            float receivedYaw=state.Pose.Angle;
            f.Rig.Data(state);f.Rig.Tick(30);
            Assert.Equal(origin,owner.CurrentOriginId);
            Assert.Equal(receivedYaw,owner.StoredState!.Pose.Angle); // ingress packet never edited
            foreach(var message in f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>())
            {
                Assert.True(enabled&&factor!=1);
                Assert.Equal(state.Timestamp,message.Timestamp);Assert.Equal(origin,message.PoseOriginId);
                Assert.Equal(wireFrame+1,message.PoseFrameId);
                Assert.Equal(owner.MainPose.AngleAroundZ,message.PoseAngleRad,4);
                Assert.Equal(owner.MainPose.Translation.X,message.PoseX,4);
                Assert.Equal(owner.MainPose.Translation.Y,message.PoseY,4);
                // Firmware model acknowledges the native absolute pose and
                // continues the captured raw odometry relative to that frame.
                wireFrame=message.PoseFrameId;
                firmwareShift=Wrap(message.PoseAngleRad-raw);
                count++;
            }
            mark=f.Rig.Mark();
        }
        double wanted=Wrap(measured+(enabled?factor-1:0)*turning);
        Assert.InRange(Math.Abs(Wrap(owner.MainPose.AngleAroundZ-wanted)),0,.001);
        if(enabled&&factor!=1)
        {
            Assert.InRange(count,2,20);
            Assert.Equal(initialFrame,owner.C2TurnPoseFrameId); // C2 odometry corrections aren't landmark changes
            Assert.Equal((uint)count,owner.C2HeadingScaleSnapshot().Corrections);
            Assert.Contains(f.Rig.Log,l=>l.Contains("C2:heading-scale:")&&l.Contains("correctionDeg="));
        }
        else
        {
            Assert.Equal(0,count);Assert.Equal(initialFrame,owner.PoseFrameId);
        }
    }

    [Fact]
    public void DecemberSixFrame26AcknowledgedAndStaleFrame27WriteRejected()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC6_HEADING_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var samples=RecordedRobotInput.ReadInbound(bundle,t=>t>=150000,158000,[0xF0],discardRetries:true)
            .Select(row=>(RobotState)row.Message).Where(s=>s.Timestamp>=148000&&s.Timestamp<=154875).ToArray();
        Assert.Equal(189,samples.Length);
        Assert.Equal(new uint[]{25,26},samples.Select(s=>s.PoseFrameId).Distinct());
        using var files=new TempFiles();using var f=files.Create(true,true);f.Motors();f.Rig.Tick();
        var owner=f.Robot;uint origin=owner.CurrentOriginId,startFrame=owner.PoseFrameId;
        uint start=owner.StoredState!.Timestamp+30,first=samples[0].Timestamp;
        uint Translate(uint stamp)=>start+stamp-first;
        bool wrote=false,rejected=false;int mark=f.Rig.Mark();
        foreach(var recorded in samples)
        {
            var state=Clone(recorded);state.Timestamp=Translate(recorded.Timestamp);
            state.PoseOriginId=origin;state.PoseFrameId=startFrame+recorded.PoseFrameId-25;
            f.Rig.Data(state);f.Rig.Tick(30);
            if(recorded.Timestamp==151095)
            {
                using var pose=new Pose3d(owner.MainPose);
                Assert.Equal(0u,owner.C2AddVisionOnlyState(state.Timestamp,pose,state.HeadAngle,state.LiftAngle));
                owner.SendPendingVisionLocalization();wrote=true;
                Assert.False(owner.C2CanWritePose(Translate(151035)));
            }
            if(recorded.PoseFrameId==26&&!rejected)
            {
                using var pose=new Pose3d(owner.MainPose);
                Assert.True(owner.C2CanWritePose(state.Timestamp)); // the wire ack was observed
                Assert.NotEqual(0u,owner.C2AddVisionOnlyState(Translate(151035),pose,state.HeadAngle,state.LiftAngle));
                rejected=true;
            }
            Assert.Equal(origin,owner.CurrentOriginId);
        }
        Assert.True(wrote&&rejected);
        Assert.Equal(startFrame+1,owner.PoseFrameId);
        Assert.Single(f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        Assert.DoesNotContain(f.Rig.Log,l=>l.Contains("MismatchedFrameIDs"));
    }

    [Fact]
    public void SavedFactorIsPerSerialAndReopensWithoutMutatingBaseline()
    {
        using var files=new TempFiles();
        using(var f=files.Create(true))
        {
            Assert.Equal(1,f.Robot.C2HeadingScaleSnapshot().Factor);
            Assert.False(f.Robot.C2SaveHeadingFactor(1.11,out _));Assert.False(File.Exists(files.ScaleFile()));
            Assert.True(f.Robot.C2SaveHeadingFactor(1.03,out _));
            Assert.True(File.Exists(files.ScaleFile()));
        }
        using(var f=files.Create(true))
        {
            Assert.Equal(1.03,f.Robot.C2HeadingScaleSnapshot().Factor);
            f.Rig.Engine.RaiseSerialNumberAcquired(3);
            Assert.Equal(1,f.Robot.C2HeadingScaleSnapshot().Factor);
            Assert.False(File.Exists(files.ScaleFile(3)));
        }
        using(var f=files.Create(false))
            Assert.Equal(1,f.Robot.C2HeadingScaleSnapshot().Factor);
        Assert.True(CozmoC2Settings.McpDefaults.HeadingScale);
        Assert.False(CozmoC2Settings.McpDefaults.Without(["heading-scale"]).HeadingScale);
        Assert.False(CozmoC2Settings.Baseline.HeadingScale);
    }

    [Fact]
    public async Task CalibrateHeadingWithoutFreshMarkerRefusesWithoutMotorTrafficOrSave()
    {
        using var files=new TempFiles();using var f=files.Create(true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(bridge);await client.Initialize();
        int mark=f.Rig.Mark();
        var reply=await client.Tool("calibrate-heading",new{detail=true});
        var data=reply.GetProperty("result").GetProperty("structuredContent");
        Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("no fresh stationary",data.GetProperty("detail").GetString());
        Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.False(File.Exists(files.ScaleFile()));Assert.False(f.Robot.C2HeadingCalibrating);
    }

    private static void Render(Fixture f,uint id,double physicalYaw)
    {
        var owner=f.Robot;uint stamp=owner.StoredState!.Timestamp;
        owner.HandleFirmwareVersion(new FirmwareVersion{Signature=System.Text.Encoding.UTF8.GetBytes("{\"sim\":true}")});
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        f.M.Vision.Enabled=true;f.M.Vision.ModeEnableMask=1<<1;f.M.Vision.Schedules=AllVisionModesSchedule.InitDefaultSchedules();
        f.Rig.Data(new ImageImuData{ImageId=id,RateX=0,RateY=0,RateZ=0,Line2Number=239});
        f.Rig.Data(new ImageImuData{ImageId=id+10000,RateX=0,RateY=0,RateZ=0,Line2Number=239});f.Rig.Tick();
        var cal=f.M.Vision.Calibration!;var image=new GrayImage(cal.Columns,cal.Rows);image.Fill(150);
        using var physical=new Pose3d(Rotation3d.FromAngleAxis((float)physicalYaw,new Vec3(0,0,1)),new Vec3(0,0,0));
        using var camera=HeadGeometry.CameraPoseInWorld(physical,owner.StoredState.HeadAngle);
        using var charger=new Pose3d(Rotation3d.Identity,new Vec3(150,0,0));
        MarkerRenderer.DrawObject(image,MarkerLibrary.EmbeddedOrNull!,new CameraModel(cal,camera),ObjectType.Charger_Basic,charger);
        f.Rig.CameraGrayFrame(id,stamp,image.Pixels);f.M.Vision.WaitForProcessorIdle();f.Rig.Engine.VisionUpdateAllResultsFailed!();f.Rig.Tick();
    }

    [Fact]
    public async Task RenderedBeforeAndAfterTwoTurnsSaveTheMeasuredFactor()
    {
        using var files=new TempFiles();using var f=files.Create(true,chargerLocalize:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(bridge);await client.Initialize();
        int mark=f.Rig.Mark();uint image=4000;
        var frames=new System.Collections.Concurrent.ConcurrentQueue<string>();
        f.M.Vision.FrameProcessed+=frame=>
        {
            bool rotating=f.M.Vision.NativeWorldRotatingTooFast(f.Robot,frame.Timestamp);
            var sample=C2HeadingCalibration.Measure(frame,f.M.Vision.Calibration!,nativeRotatingTooFast:rotating);
            frames.Enqueue($"t={frame.Timestamp} head={frame.PoseData.HeadAngleRad} moving={frame.PoseData.Moving} cameraMoving={frame.PoseData.CameraMoving} legacyRotate={frame.PoseData.RotatingTooFast} nativeRotate={rotating} markers={string.Join(",",frame.Markers.Select(m=>$"{m.Code}@{m.Timestamp}"))} sample={sample}");
        };
        var pending=client.Tool("calibrate-heading",new{detail=true});
        for(int i=0;i<100&&!f.Robot.C2HeadingCalibrating;i++){f.Motors();await Task.Delay(5);}
        Assert.True(f.Robot.C2HeadingCalibrating);
        for(int i=0;i<60&&f.Rig.SentSince(mark).OfType<SetBodyAngle>().Count()==0&&!pending.IsCompleted;i++)
        {f.Motors();Render(f,++image,0);await Task.Delay(5);}
        double rawYaw=0;
        for(int turn=0;turn<2;turn++)
        {
            for(int i=0;i<100&&f.Rig.SentSince(mark).OfType<SetBodyAngle>().Count()<=turn&&!pending.IsCompleted;i++)
            {f.Rig.Tick(30);await Task.Delay(5);}
            var commands=f.Rig.SentSince(mark).OfType<SetBodyAngle>().ToArray();
            if(commands.Length<=turn)
            {
                string earlyReply=pending.IsCompletedSuccessfully?pending.Result.GetRawText():"pending";
                Assert.Fail($"turn {turn}: {earlyReply}\nframes: {string.Join(";",frames.TakeLast(12))}\n"+string.Join("\n",f.Rig.Log.Where(l=>l.Contains("heading-scale")||l.Contains("TurnInPlace")||l.Contains("marker",StringComparison.OrdinalIgnoreCase)).TakeLast(100)));
            }
            var command=commands[turn];
            Assert.Equal(.5f,Math.Abs(command.MaxSpeedRadPerSec),3);
            Assert.Equal((ushort)2,command.NumHalfRevolutions);
            f.Rig.Data(new MotorActionAck{ActionId=command.ActionId});
            for(int i=0;i<60;i++)
            {
                rawYaw+=Math.Tau/60;
                var state=f.Rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos|RobotStatusFlag.IsBodyAccMode|
                    RobotStatusFlag.IsMoving|RobotStatusFlag.AreWheelsMoving,origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,head:f.Head);
                state.Pose.Angle=(float)Wrap(rawYaw);state.LwheelSpeedMmps=-12;state.RwheelSpeedMmps=12;state.Gyro.Z=.5f;
                f.Rig.Data(state);f.Rig.Tick(30);
            }
            var stopped=f.Rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos|RobotStatusFlag.IsBodyAccMode,
                origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,head:f.Head);
            stopped.Pose.Angle=(float)Wrap(rawYaw);f.Rig.Data(stopped);f.Rig.Tick(30);
            await Task.Delay(20);
        }
        for(int i=0;i<30&&!pending.IsCompleted;i++)
        {
            var state=f.Rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos|RobotStatusFlag.IsBodyAccMode,
                origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,head:f.Head);
            state.Pose.Angle=(float)Wrap(rawYaw);f.Rig.Data(state);f.Rig.Tick(30);
            Render(f,++image,.03*4*Math.PI);await Task.Delay(5);
        }
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var data=reply.GetProperty("result").GetProperty("structuredContent");
        Assert.False(reply.GetProperty("result").GetProperty("isError").GetBoolean(),data.GetRawText());
        var report=data.GetProperty("report");Assert.InRange(report.GetProperty("factor").GetDouble(),1.025,1.035);
        Assert.InRange(report.GetProperty("residualDegrees").GetDouble(),18,25);
        Assert.InRange(report.GetProperty("rawYawDegrees").GetDouble(),718,722);
        Assert.Equal(report.GetProperty("factor").GetDouble(),f.Robot.C2HeadingScaleSnapshot().Factor);
        Assert.True(File.Exists(files.ScaleFile()));Assert.False(f.Robot.C2HeadingCalibrating);
    }

    [Theory]
    [InlineData(90,.5f,false)]
    [InlineData(90,.5f,true)]
    [InlineData(360,.5f,false)]
    [InlineData(-360,.5f,false)]
    [InlineData(360,1.5f,false)]
    [InlineData(-360,1.5f,false)]
    public async Task ScaledNativeTurnUsesRawEndpointAndDefersPoseWriteUntilCompletion(int degrees,float speed,bool absolute)
    {
        const double factor=1.028091;
        using var files=new TempFiles();files.Seed(factor);
        using var f=files.Create(true,true);f.Motors();f.Rig.Tick();
        var owner=f.Robot;uint initial=owner.PoseFrameId;
        double requested=degrees*Math.PI/180,rawTarget=requested/factor;
        int mark=f.Rig.Mark();
        var pending=f.Rig.Robot.Motion.QueueAiTurnInPlaceAsync((float)requested,speed,2,absolute:absolute);
        f.Rig.Tick();
        var turn=Assert.Single(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.Equal(Wrap(rawTarget),turn.AngleRad,4);
        Assert.Equal((ushort)(absolute?0:Math.Floor(Math.Abs(rawTarget)/Math.PI)),turn.NumHalfRevolutions);
        Assert.True(owner.C2HeadingTurnActive);
        f.Rig.Data(new MotorActionAck{ActionId=turn.ActionId});f.Rig.Tick();
        mark=f.Rig.Mark();
        // This is a raw-odometry input model, not a firmware control-loop oracle.
        // Ensure no 0x45 can alter the active 0x39 endpoint; the same native
        // completion checks operate in the uncorrected frame until the stop.
        for(int i=1;i<=60;i++)
        {
            var state=f.Rig.MakeState(RobotStatusFlag.IsBodyAccMode|RobotStatusFlag.IsMoving|RobotStatusFlag.AreWheelsMoving|
                RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos,origin:owner.CurrentOriginId,frame:initial,head:f.Head);
            state.Pose.Angle=(float)Wrap(rawTarget*i/60);state.LwheelSpeedMmps=-12;state.RwheelSpeedMmps=12;state.Gyro.Z=speed;
            f.Rig.Data(state);f.Rig.Tick(30);
            Assert.False(pending.IsCompleted);
        }
        Assert.Empty(f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        var stopped=f.Rig.MakeState(RobotStatusFlag.IsBodyAccMode|RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos,
            origin:owner.CurrentOriginId,frame:initial,head:f.Head);
        stopped.Pose.Angle=(float)Wrap(rawTarget);f.Rig.Data(stopped);f.Rig.Tick();
        var result=await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0u,result.EngineResult);Assert.False(owner.C2HeadingTurnActive);
        f.Rig.Tick();
        var msg=Assert.Single(f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        Assert.Equal(initial+1,msg.PoseFrameId);
        Assert.InRange(Math.Abs(Wrap(msg.PoseAngleRad-requested)),0,.002);
        Assert.Equal(initial,owner.C2TurnPoseFrameId);
        var ack=Clone(stopped);ack.Timestamp+=30;ack.PoseFrameId=msg.PoseFrameId;ack.Pose.Angle=msg.PoseAngleRad;
        f.Rig.Data(ack);f.Rig.Tick();
        Assert.True(owner.C2CanWritePose(ack.Timestamp));
        Assert.Equal(1u,owner.C2HeadingScaleSnapshot().Corrections);
    }

    [Fact]
    public async Task NewScaledTurnWaitsForPendingChargerLocalizationAcknowledgement()
    {
        using var files=new TempFiles();files.Seed(1.03);
        using var f=files.Create(true,true);f.Motors();f.Rig.Tick();
        var owner=f.Robot;uint original=owner.PoseFrameId;
        using var pose=new Pose3d(owner.MainPose);
        Assert.Equal(0u,owner.C2AddVisionOnlyState(owner.StoredState!.Timestamp,pose,0,0));
        int mark=f.Rig.Mark();
        using var cancel=new CancellationTokenSource();
        var pending=f.Rig.Robot.Motion.QueueAiTurnInPlaceAsync(MathF.PI/2,.5f,2,cancellationToken:cancel.Token);
        f.Rig.Tick(); // sends the previous localization; no matching F0 yet
        Assert.Equal(original+1,owner.PoseFrameId);
        Assert.Single(f.Rig.SentSince(mark).OfType<AbsoluteLocalizationUpdate>());
        Assert.Empty(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.False(pending.IsCompleted);
        f.Motors();f.Rig.Tick();
        Assert.Single(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.True(owner.C2HeadingTurnActive);
        cancel.Cancel();f.Rig.Tick();await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(owner.C2HeadingTurnActive);
    }

    [Fact]
    public void FitRejectsMovedMarkerAndAmbiguousRawRevolutions()
    {
        var before=new HeadingMarkerSample(MarkerType.Charger,10,0,200,0);
        var after=before with {Timestamp=20,BearingRadians=-.03*4*Math.PI};
        var fit=Assert.IsType<HeadingCalibrationFit>(C2HeadingCalibration.Fit(before,after,4*Math.PI));
        Assert.Equal(1.03,fit.Factor,5);
        Assert.Null(C2HeadingCalibration.Fit(before,after with {DistanceMm=221},4*Math.PI));
        Assert.Null(C2HeadingCalibration.Fit(before,after,Math.Tau));
        Assert.Null(C2HeadingCalibration.Fit(before,after with {BearingRadians=-1.4},4*Math.PI));
    }
}
