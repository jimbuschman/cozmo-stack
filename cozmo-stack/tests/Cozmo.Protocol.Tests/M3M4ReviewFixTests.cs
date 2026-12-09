using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;

namespace Cozmo.Protocol.Tests;

[Collection("M5 process statics")]
public sealed class M3M4ReviewFixTests
{
    private const ObjectType Type=ObjectType.Block_LIGHTCUBE1;
    private static string Shipped()
    {
        for(var d=new DirectoryInfo(AppContext.BaseDirectory);d!=null;d=d.Parent)
        {var p=Path.Combine(d.FullName,"re-analysis/obb/assets/cozmo_resources");if(Directory.Exists(p))return p;}
        throw new DirectoryNotFoundException();
    }
    private sealed class Live:IDisposable
    {
        internal readonly CozmoRobot Robot;
        internal readonly VisionSystem Vision;
        internal readonly ConcurrentQueue<CubeLights> Wire=new();
        internal readonly ConcurrentQueue<EngineLogEntry> Logs=new();
        private ushort _seq=1;
        internal Live(bool state=true)
        {
            Robot=CozmoRobot.Create(engineOptions:new CozmoEngineOptions{ResourcesPath=Shipped(),BlockPoolPath="",BeforeStart=e=>e.LogEntry+=Logs.Enqueue});
            Assert.True(SpinWait.SpinUntil(()=>Robot.Engine.IsReadyDelivered,TimeSpan.FromSeconds(15)));
            // Setup waits ride the engine tick; under full-suite load on a slower PC 5 s timed out (B-M13-18 runs), so they match the 15 s readiness wait.
            Robot.ConnectToRobot(IPAddress.Loopback,isSimulated:true);
            Assert.True(SpinWait.SpinUntil(()=>Robot.Engine.ConnectionState==1,TimeSpan.FromSeconds(15)));
            // The transport opens its connection asynchronously; a ConnectionResponse injected before that is dropped.
            Assert.True(SpinWait.SpinUntil(()=>Robot.Transport.Connection is not null,TimeSpan.FromSeconds(15)));
            In(ReliableMessageType.ConnectionResponse,Array.Empty<byte>());
            Assert.True(SpinWait.SpinUntil(()=>Robot.Engine.ConnectionState==2,TimeSpan.FromSeconds(15)));
            Data(new RobotAvailable{SerialNumberHead=1,HwVersion=5});
            Data(new FirmwareVersion{RobotId=1,Signature=Encoding.UTF8.GetBytes("{\"sim\":true}")});
            Assert.True(SpinWait.SpinUntil(()=>Robot.Engine.RobotValidated==true,TimeSpan.FromSeconds(15)));
            Data(new ManufacturingID{SerialNumber=2,BodyHwVersion=7,BodyColor=2});
            Assert.True(SpinWait.SpinUntil(()=>Logs.Any(log=>log.Name=="RobotEventHandler.HandleRobotConnectionResponse.SendingSyncTime"),TimeSpan.FromSeconds(15)));
            Data(new SyncTimeAck());
            Assert.True(SpinWait.SpinUntil(()=>Robot.Engine.Robot!.TimeSynced,TimeSpan.FromSeconds(15)));
            Vision=Robot.Vision; Vision.ModeEnableMask=1<<VisionSystem.DetectingMarkers;
            Robot.Engine.InvokeEngineRequest(()=>{Robot.Engine.Robot!.SendFault=m=>{if(m is CubeLights lights)Wire.Enqueue(lights);return null;};return true;});
            if(state)
            {
                State(100);Assert.True(Robot.Engine.Robot!.FirstFullStateHandled);Assert.Equal(0u,Robot.Engine.Robot.LastFullStateResult);
                InstallCalibrationThroughActualNvQueue();
            }
            else
            {
                // Explicit host calibration input for empty-history rejection ONLY. No raw state,
                // native calibration readiness, worker result or drain success is claimed.
                Vision.Calibration=CameraCalibration.Nominal();Vision.Enabled=true;
            }
        }
        private void InstallCalibrationThroughActualNvQueue()
        {
            var nv=Robot.Engine.NvStorage!;
            for(int count=0;count<20&&Robot.CameraSettings.Calibration is null;count++)
            {
                Assert.True(SpinWait.SpinUntil(()=>nv.InFlightTag.HasValue,TimeSpan.FromSeconds(15)));
                uint tag=nv.InFlightTag!.Value;
                var writer=new CladWriter();
                if(tag==CameraCalibration.NvEntryTag)
                {
                    foreach(float value in new[]{290f,291f,160f,120f,0f})writer.F32(value);
                    writer.U16(240);writer.U16(320);for(int k=0;k<8;k++)writer.F32(.01f*(k+1));
                }
                Data(new NVOpResult{Tag=tag,Op=0,Result=tag==CameraCalibration.NvEntryTag?(sbyte)0:(sbyte)1,Length=0,Data=writer.ToArray()});
                Assert.True(SpinWait.SpinUntil(()=>nv.InFlightTag!=tag||Robot.CameraSettings.Calibration is not null,TimeSpan.FromSeconds(15)));
            }
            Assert.NotNull(Robot.CameraSettings.Calibration);
            Assert.True(SpinWait.SpinUntil(()=>Robot.CameraSettings.VisionEnabled && Vision.Enabled,TimeSpan.FromSeconds(15)),
                $"Calibration callback tail did not enable vision: camera={Robot.CameraSettings.VisionEnabled}, vision={Vision.Enabled}; logs={string.Join(" | ",Logs.Select(e=>e.Name))}");
            Assert.Same(Robot.CameraSettings.Calibration,Vision.Calibration);
            Assert.True(Vision.Enabled);
        }
        private void In(ReliableMessageType type,byte[] body)=>Robot.Transport.ProcessIncoming(FrameCodec.Encode(Frame.Single(new SubMessage(type,body,_seq++),1)));
        internal void Data(RobotMessage message)=>In(ReliableMessageType.SingleReliableMessage,message.ToBytes());
        internal void State(uint ts,float x=0,float head=-0.15f)
        {
            var native=Robot.Engine.Robot!;
            Data(new RobotState{Timestamp=ts,PoseOriginId=native.CurrentOriginId,PoseFrameId=native.PoseFrameId,Pose=new RobotPose{X=x},HeadAngle=head,
                BatteryVoltage=4,Status=(uint)(RobotStatusFlag.IsBodyAccMode|RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos),
                Accel=new AccelData{Z=9800},Gyro=new GyroData(),CliffDataRaw=new ushort[]{500,500,500,500}});
            Assert.True(SpinWait.SpinUntil(()=>native.PoseHistory.NewestTimeStamp==ts,TimeSpan.FromSeconds(5)));
        }
        internal GrayImage Render(ObjectType type = Type)
        {
            var cal=Vision.Calibration!;var image=new GrayImage(cal.Columns,cal.Rows);image.Fill(150);
            var pd=new VisionPoseData(100,Pose3d.Identity,-0.15f,0,false,false);
            using var obj = new Pose3d(Mat3.Identity, type == ObjectType.Charger_Basic ? new Vec3(85, 0, 0) : new Vec3(150, 0, 22));
            MarkerRenderer.DrawObject(image,MarkerLibrary.EmbeddedOrNull??throw new InvalidOperationException("marker assets required"),new CameraModel(cal,pd.CameraPose),type,obj);
            return image;
        }
        internal void Image(GrayImage image,uint id,uint timestamp)
        {
            Data(new ImageImuData{ImageId=id,Line2Number=239});
            Data(new ImageImuData{ImageId=id+10000,Line2Number=239});
            const int chunkSize=1200;int count=(image.Pixels.Length+chunkSize-1)/chunkSize;
            for(int i=0;i<count;i++)Data(new ImageChunk{ImageId=id,FrameTimestamp=timestamp,ImageEncoding=1,ImageResolution=4,
                ImageChunkCount=(byte)count,ChunkId=(byte)i,Data=image.Pixels.Skip(i*chunkSize).Take(chunkSize).ToArray()});
        }
        public void Dispose(){Vision.Dispose();Robot.Dispose();}
    }

    [Fact]
    public void CameraFramesPublishChargerToTheAppBeforeLocalRecipients()
    {
        using var f = new Live();
        var engine = f.Robot.Engine;
        var raw = new ConcurrentQueue<byte[]>();
        var reports = new ConcurrentQueue<RobotObservedObjectReport>();
        var locals = new ConcurrentQueue<(NativeObservedObject Prefix, uint AppCount)>();
        uint before = engine.NativeUiDeliveryCount;
        engine.EngineToGameMessage += (tag, body) => { if (tag == 0x44) raw.Enqueue(body.ToArray()); };
        engine.RobotObservedObject += reports.Enqueue;
        using var local = engine.AnimationMessages.SubscribeMessage(0x44, true, payload =>
        {
            if (payload is NativeObservedObject prefix) locals.Enqueue((prefix, engine.NativeUiDeliveryCount));
        });

        var image = f.Render(ObjectType.Charger_Basic);
        f.Image(image, 1, 100);
        Assert.True(SpinWait.SpinUntil(() => f.Vision.FramesProcessed >= 1, TimeSpan.FromSeconds(10)));
        f.State(133);
        f.Image(image, 2, 133);
        Assert.True(SpinWait.SpinUntil(() => !reports.IsEmpty && !locals.IsEmpty && !raw.IsEmpty, TimeSpan.FromSeconds(10)));

        var report = Assert.Single(reports);
        Assert.Equal((133u, 4u, 13u), (report.Timestamp, report.Family, report.Type));
        Assert.True(report.IsActive);
        Assert.InRange(report.ImageWidth, 1f, float.MaxValue);
        Assert.InRange(report.ImageHeight, 1f, float.MaxValue);
        Assert.Equal(0u, BitConverter.SingleToUInt32Bits(report.TopOrientationRad));
        Assert.Equal(69, Assert.Single(raw).Length);
        Assert.Equal(report.PackBody(), Assert.Single(raw));
        var delivery = Assert.Single(locals);
        Assert.Equal(new NativeObservedObject(report.Timestamp, report.Family, report.Type, report.ObjectId) { Pose = report.Pose }, delivery.Prefix);
        Assert.True(delivery.AppCount > before);
    }

    // reach: production - rendered raw camera packets and RobotState dispatch; nominal calibration is a host input.
    // The host event calls real PlayLightAnim against a running engine; SendFault is a transparent observer (returns null).
    [Fact]
    public void CameraHandoffReachesObjectObservedAndItsHostLightCommandDoesNotHoldFrameGate()
    {
        using var f=new Live();
        f.Data(new ObjectConnectionState{ObjectID=0,FactoryID=0x1234,ObjectType=Type,Connected=true});
        Assert.True(SpinWait.SpinUntil(()=>f.Robot.LocalizationWorld.ConnectedObjects.Count==1,TimeSpan.FromSeconds(5)));
        int callbacks=0,insideGate=0,played=0;var errors=new ConcurrentQueue<Exception>();
        var raw=new ConcurrentQueue<byte[]>();var typed=new ConcurrentQueue<RobotObservedObjectReport>();
        int locals=0,queuedBeforeLocal=0,hostInsideGate=0;
        float historicalImageY=float.NaN;
        uint beforeUi=f.Robot.Engine.NativeUiDeliveryCount;
        f.Robot.Engine.EngineToGameMessage+=(tag,body)=>{if(tag==0x44){if(Monitor.IsEntered(f.Vision.World.FrameGate))Interlocked.Increment(ref hostInsideGate);raw.Enqueue(body.ToArray());}};
        f.Robot.Engine.RobotObservedObject+=typed.Enqueue;
        using var local=f.Robot.Engine.AnimationMessages.SubscribeMessage(0x44,true,p=>
        {
            if(p is NativeObservedObject observed)
            {
                if(f.Robot.Engine.NativeUiDeliveryCount>beforeUi)Interlocked.Increment(ref queuedBeforeLocal);
                if(locals==0)
                {
                    var obj=f.Vision.World.GetLocatedObjectByIdHelper(observed.ObjectId)!;
                    using var neck=new Pose3d(Rotation3d.Identity,HeadGeometry.NeckPositionMm,"RobotNeck",f.Robot.Engine.Robot!.GetCheckedMainPose());
                    using var nominal=new Pose3d(HeadGeometry.DefaultHeadCamRotation,HeadGeometry.EngineHeadCamPositionMm);nominal.SetParent(neck);
                    using var historicCamera=HeadGeometry.GetCameraPose(nominal,-0.15f);
                    using var relative=new Pose3d();Assert.True(obj.NativePose.TryWithRespectTo(historicCamera,relative));
                    historicalImageY=NativeObjectObservation.Rectangle(Type,relative,f.Vision.Calibration).Y;
                }
                Interlocked.Increment(ref locals);
            }
        });
        f.Vision.World.ObjectObserved+=_=>
        {
            try
            {
                if(Monitor.IsEntered(f.Vision.World.FrameGate))Interlocked.Increment(ref insideGate);
                if(f.Robot.Lights.Cubes.PlayLightAnim(Type,"Flash"))Interlocked.Increment(ref played);
            }
            catch(Exception ex){errors.Enqueue(ex);}
            finally{Interlocked.Increment(ref callbacks);}
        };
        var image=f.Render();f.Image(image,1,100);
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.FramesProcessed>=1,TimeSpan.FromSeconds(5)));
        f.State(133);int wire=f.Wire.Count;f.Image(image,2,133);
        Assert.True(SpinWait.SpinUntil(()=>Volatile.Read(ref callbacks)>0,TimeSpan.FromSeconds(5)));
        Assert.Empty(errors);Assert.Equal(0,insideGate);Assert.True(played>0);Assert.True(f.Wire.Count>wire);
        Assert.NotEmpty(f.Vision.LastResult!.Markers);
        Assert.True(SpinWait.SpinUntil(()=>!raw.IsEmpty&&!typed.IsEmpty,TimeSpan.FromSeconds(5)));
        Assert.Equal(1,locals);Assert.Equal(1,queuedBeforeLocal);Assert.Equal(0,hostInsideGate);
        var bytes=Assert.Single(raw);var report=Assert.Single(typed);Assert.Equal(69,bytes.Length);
        Assert.Equal(report.Timestamp,System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0,4)));
        Assert.Equal(report.ObjectId,System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12,4)));
        Assert.Equal((byte)1,bytes[68]);Assert.True(report.IsActive);
        Assert.NotEqual(-0.15f,f.Robot.Motion.HeadAngleRad);
        Assert.True(float.IsFinite(historicalImageY));
        Assert.True(float.IsFinite(report.ImageY));
        Assert.NotEqual(historicalImageY,report.ImageY); // Historical marker camera differs from the retained camera.
        f.State(166);f.Image(image,3,166);
        Assert.True(SpinWait.SpinUntil(()=>raw.Count==2 && typed.Count==2,TimeSpan.FromSeconds(5)));
        Assert.Equal(2,locals); // A second accepted sighting is not deduplicated.
        f.Robot.Engine.Robot!.HasExternalInterface=false;
        f.State(199);f.Image(image,4,199);
        Assert.True(SpinWait.SpinUntil(()=>Volatile.Read(ref callbacks)>=3,TimeSpan.FromSeconds(5)));
        Assert.Equal(2,raw.Count);Assert.Equal(2,typed.Count);Assert.Equal(2,locals);
    }

    // reach: production - camera packet framing with no raw state; native query failure diagnostic and no handoff.
    [Fact]
    public void CameraBeforeAnyRawStateDropsWithTheNativeHistorySummary()
    {
        using var f=new Live(state:false);f.Image(new GrayImage(320,240),1,100);
        Assert.True(SpinWait.SpinUntil(()=>f.Logs.Any(e=>e.Name=="VisionComponent.SetNextImage.StateHistoryFail"),TimeSpan.FromSeconds(5)));
        var log=Assert.Single(f.Logs.Where(e=>e.Name=="VisionComponent.SetNextImage.StateHistoryFail"));
        Assert.Contains("rawStates: have 0 from 0:0",log.Text);Assert.Contains("visionStates: have 0 from 0:0",log.Text);
        Assert.Equal(0,f.Vision.FramesProcessed);
    }

    // reach: unit (pauses worker scheduling to force a history change after actual Camera.FrameForVision ingress;
    // no substituted history/query state; this does not claim the native paused-mode writer).
    [Fact]
    public void CameraUsesTheRobotStateCapturedAtHandoffRatherThanRequeryingOnTheWorker()
    {
        using var f=new Live();f.Vision.SkipProcessorPass=true;
        uint consumedTime=0, consumedStatus=0; float consumedHead=0; float[]? consumedH=null;
        f.Vision.NativeGroundFrameConsumedForTest = ground =>
        {
            consumedTime=ground.Timestamp; consumedStatus=ground.State.Status;
            consumedHead=ground.State.HeadAngle; consumedH=ground.Homography;
            Assert.Same(ground.RobotPose.Node, ground.CameraPose.Node!.Parent);
            Assert.Null(ground.RobotPose.Node!.Parent);
        };
        using var handed=new ManualResetEventSlim();f.Robot.Camera.FrameForVision+=_=>handed.Set();
        f.Image(f.Render(),1,150);Assert.True(handed.Wait(TimeSpan.FromSeconds(5)));
        var pending=Assert.IsType<NativeGroundFrame>(f.Vision.PendingGroundForTest);
        Assert.Same(f.Robot.Engine.Robot,pending.Owner);
        Assert.Null(pending.RobotPose.Node!.Parent);
        uint status=pending.State.Status;float[] h=pending.Homography;bool valid=pending.GroundValid;
        Assert.Equal(100u,pending.Timestamp);Assert.Equal(-0.15f,pending.State.HeadAngle);
        if(!valid)Assert.All(h,value=>Assert.Equal(0f,value));
        try
        {
            f.State(200,10);
            var oldCalibration=f.Vision.Calibration!;
            var changed=oldCalibration with { FocalLengthX=oldCalibration.FocalLengthX+1 };
            int epoch=f.Vision.NativeGroundEpochForTest;
            // Inner-only unit input separates identities: native outer same-pointer must skip inner update.
            f.Vision.UpdateCameraCalibration(changed);
            f.Vision.SetNativeOuterCalibration(oldCalibration);
            Assert.Same(changed,f.Vision.Calibration);
            Assert.Equal(epoch,f.Vision.NativeGroundEpochForTest);
            f.Vision.SetNativeOuterCalibration(changed);
            Assert.True(f.Vision.NativeGroundEpochForTest>epoch);
            Assert.Equal(h,pending.Homography);Assert.Equal(valid,pending.GroundValid);
        }
        finally{f.Vision.SkipProcessorPass=false;}
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.FramesProcessed>0,TimeSpan.FromSeconds(5)));
        Assert.Equal(150u,f.Vision.LastResult!.Timestamp);
        Assert.Equal(0f,(float)f.Vision.LastResult.PoseData.RobotPose.Translation.X); // query at newest100, not later interpolated150/x5
        Assert.Equal(100u,consumedTime);Assert.Equal(status,consumedStatus);Assert.Equal(-0.15f,consumedHead);Assert.Equal(h,consumedH);
    }

    [Fact]
    public void MarkerWorkerUsesOuterCalibrationAndImageTimeCameraAfterCurrentStateChanges()
    {
        using var f=new Live();f.Vision.SkipProcessorPass=true;
        CameraCalibration? seen=null;Vec3 position=default;int calls=0;
        f.Vision.NativeMarkerCameraObservedForTest=(cal,camera)=>
        {
            seen=cal;using var flat=camera.GetWithRespectToRoot();position=flat.Translation;calls++;
        };
        using var handed=new ManualResetEventSlim();f.Robot.Camera.FrameForVision+=_=>handed.Set();
        var outer=f.Vision.Calibration!;f.Image(f.Render(),1,100);
        Assert.True(handed.Wait(TimeSpan.FromSeconds(5)));
        Assert.NotNull(f.Vision.PendingGroundForTest);
        try
        {
            f.State(200,20,0.4f);
            var inner=outer with {FocalLengthX=outer.FocalLengthX+20};
            f.Vision.UpdateCameraCalibration(inner);Assert.Same(inner,f.Vision.Calibration);
        }
        finally { f.Vision.SkipProcessorPass=false; }
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.FramesProcessed>0,TimeSpan.FromSeconds(5)));
        Assert.Equal(1,calls);Assert.Same(outer,seen);
        // Independent neck/camera translation at image-time head -0.15 and x=0;
        // the later current state (x=20, head=0.4) must not supply the marker camera.
        double x=-13+17.52*Math.Cos(.15)-8*Math.Sin(.15);
        double z=49-17.52*Math.Sin(.15)-8*Math.Cos(.15);
        Assert.InRange(position.X,x-.01,x+.01);Assert.InRange(position.Z,z-.01,z+.01);
    }

    [Fact]
    public void MarkerWorkerSilentlySkipsMismatchedHistoryButFinishesFrame()
    {
        using var f=new Live();f.Vision.SkipProcessorPass=true;
        using var handed=new ManualResetEventSlim();f.Robot.Camera.FrameForVision+=_=>handed.Set();
        int worldCalls=0;f.Vision.World.BlockConfigurationManagerUpdate=()=>worldCalls++;
        f.Image(f.Render(),1,150);Assert.True(handed.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            f.Robot.Engine.InvokeEngineRequest(()=>{using var p=new Pose3d(f.Robot.Engine.Robot!.MainPose);f.Robot.Engine.Robot.SetNewPose(p);return true;});
            f.State(200,10);
        }
        finally { f.Vision.SkipProcessorPass=false; }
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.FramesProcessed>0,TimeSpan.FromSeconds(5)));
        Assert.NotEmpty(f.Vision.LastResult!.Markers);Assert.Equal(0,worldCalls);
        Assert.Contains(f.Logs,e=>e.Name=="RobotStateHistory.GetRawStateAt.MisMatchedFrameIds");
        Assert.DoesNotContain(f.Logs,e=>e.Name=="VisionComponent.UpdateVisionMarkers.HistoricalPoseNotFound");
    }

    [Fact]
    public void MarkerWorkerRejectsDifferentRootWithSameNumericOrigin()
    {
        using var f=new Live();f.Vision.SkipProcessorPass=true;
        using var handed=new ManualResetEventSlim();f.Robot.Camera.FrameForVision+=_=>handed.Set();
        int worldCalls=0;f.Vision.World.BlockConfigurationManagerUpdate=()=>worldCalls++;
        f.Image(f.Render(),1,100);Assert.True(handed.Wait(TimeSpan.FromSeconds(5)));
        var owner=f.Robot.Engine.Robot!;
        using var otherRoot=new Pose3d("other allocation"){Id=owner.CurrentOriginId};
        using var otherPose=new Pose3d(Rotation3d.Identity,Vec3.Zero,parent:otherRoot);
        try
        {
            // Explicit history-owner unit input: the native result has the same numeric ID
            // but belongs to a different tree allocation from the owner's current origin.
            var raw=owner.StoredState!;owner.PoseHistory.Clear();
            Assert.Equal(0u,owner.PoseHistory.AddRawOdomState(100,otherPose,raw));
        }
        finally { f.Vision.SkipProcessorPass=false; }
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.FramesProcessed>0,TimeSpan.FromSeconds(5)));
        // FramesProcessed advances before the deferred marker source logs
        // dispatch (VisionSystem.Commit result tail). Wait for that actual
        // public diagnostic as well, rather than race the worker.
        Assert.True(SpinWait.SpinUntil(()=>f.Logs.Any(e=>e.Name=="VisionComponent.UpdateVisionMarkers.OldOrigin"),TimeSpan.FromSeconds(5)));
        Assert.NotEmpty(f.Vision.LastResult!.Markers);Assert.Equal(0,worldCalls);
        Assert.Contains(f.Logs,e=>e.Name=="VisionComponent.UpdateVisionMarkers.OldOrigin");
    }

    // The supplied observer pauses the worker only; camera packets and both handoffs use the real path.
    [Fact]
    public void WorkerCarrierSurvivesReplacementOfThePendingFrame()
    {
        using var f=new Live();
        using var entered=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
        NativeGroundFrame? worker=null;
        f.Vision.NativeGroundFrameConsumedForTest = ground => { worker=ground;entered.Set();release.Wait(); };
        var image=f.Render();f.Image(image,1,100);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            Assert.NotNull(worker);float[] original=worker!.Homography;
            f.State(133,10);f.Image(image,2,133);
            Assert.True(SpinWait.SpinUntil(()=>f.Vision.PendingGroundForTest is not null,TimeSpan.FromSeconds(5)));
            Assert.NotSame(worker,f.Vision.PendingGroundForTest);
            int drops=f.Vision.FramesDropped;
            f.State(166,20);f.Image(image,3,166);
            Assert.True(SpinWait.SpinUntil(()=>f.Vision.PendingGroundForTest?.Timestamp==166,TimeSpan.FromSeconds(5)));
            Assert.Equal(drops+1,f.Vision.FramesDropped);
            Assert.Equal(100u,worker.Timestamp);Assert.Equal(original,worker.Homography);
            Assert.Same(worker.RobotPose.Node,worker.CameraPose.Node!.Parent);
        }
        finally { release.Set(); }
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.FramesProcessed>0,TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void InnerOnlyCalibrationChangeDoesNotBecomeOuterInputOnTheNextRealFrame()
    {
        using var f=new Live(); f.Vision.SkipProcessorPass=true;
        var image=f.Render(); f.Image(image,1,100);
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.PendingGroundForTest is not null,TimeSpan.FromSeconds(5)));
        int epoch=f.Vision.NativeGroundEpochForTest;
        var original=f.Vision.Calibration!;
        var innerOnly=original with { FocalLengthX=original.FocalLengthX+1 };
        f.Vision.UpdateCameraCalibration(innerOnly);
        f.State(133); f.Image(image,2,133);
        Assert.True(SpinWait.SpinUntil(()=>f.Vision.PendingGroundForTest?.Timestamp==133,TimeSpan.FromSeconds(5)));
        Assert.Equal(epoch,f.Vision.NativeGroundEpochForTest);
        Assert.Same(innerOnly,f.Vision.Calibration);
        f.Vision.SkipProcessorPass=false;
    }

    [Fact]
    public void GroundUnavailableDiagnosticReplacementDoesNotHandOffTheOldPose()
    {
        // Real raw state and camera packets; the supplied host calibration is inner-only, so native LUT is unavailable.
        using var f=new Live(state:false);f.State(100);f.Vision.SkipProcessorPass=true;
        Cozmo.Robot.Behavior.SteppedBehavior.ResetMissingForTests();
        using var replaced=new ManualResetEventSlim();using var returned=new ManualResetEventSlim();var old=f.Robot.Engine.Robot!;
        int observed=0;
        f.Robot.Engine.RobotObservedObject+=_=>Interlocked.Increment(ref observed);
        f.Robot.Engine.EngineToGameMessage+=(tag,_)=>{if(tag==0x44)Interlocked.Increment(ref observed);};
        using var local=f.Robot.Engine.AnimationMessages.SubscribeMessage(0x44,true,_=>Interlocked.Increment(ref observed));
        f.Robot.Camera.FrameForVision+=_=>returned.Set();
        void OnMissing(string text)
        {
            if (!text.Contains("captured ground carrier: original owner or calibration lookup unavailable",StringComparison.Ordinal)) return;
            f.Robot.Engine.Robots.RemoveRobot(CozmoEngine.RobotId,wasConnecting:false);
            f.Robot.Engine.Robots.AddRobot(CozmoEngine.RobotId,withRic:false);
            replaced.Set();
        }
        Cozmo.Robot.Behavior.SteppedBehavior.MissingReported+=OnMissing;
        try
        {
            f.Image(f.Render(),1,100);Assert.True(replaced.Wait(TimeSpan.FromSeconds(5)));Assert.True(returned.Wait(TimeSpan.FromSeconds(5)));
            Assert.NotSame(old,f.Robot.Engine.Robot);
            Assert.Null(f.Vision.PendingGroundForTest);
            Assert.False(f.Vision.HasPendingFrameForTest);
            Assert.Equal(0,f.Vision.FramesProcessed);
            Assert.Equal(0,observed);
        }
        finally { Cozmo.Robot.Behavior.SteppedBehavior.MissingReported-=OnMissing;f.Vision.SkipProcessorPass=false; }
    }

    // reach: unit (native SetNewPose creates the frame boundary; real state and camera packet dispatch/query gates).
    [Fact]
    public void CameraFrameMismatchDropsWithNativeOriginMismatchLog()
    {
        using var f=new Live();f.Robot.Engine.InvokeEngineRequest(()=>{using var p=new Pose3d(f.Robot.Engine.Robot!.MainPose);f.Robot.Engine.Robot.SetNewPose(p);return true;});
        f.State(200);f.Image(f.Render(),1,150);
        Assert.True(SpinWait.SpinUntil(()=>f.Logs.Any(e=>e.Name=="VisionComponent.SetNextImage.OriginMismatch"),TimeSpan.FromSeconds(5)));
        Assert.Equal(0,f.Vision.FramesProcessed);Assert.Contains("t=150",f.Logs.First(e=>e.Name=="VisionComponent.SetNextImage.OriginMismatch").Text);
    }

    // reach: unit (worker calls native SetPoseStateHelper on a known located fixture object; no substituted light recipient).
    [Fact]
    public async Task PoseStateHostHandlerCanCommandLightsAndFrameGateMisuseFailsImmediately()
    {
        using var f=new Live();f.Data(new ObjectConnectionState{ObjectID=0,FactoryID=0x1234,ObjectType=Type,Connected=true});
        Assert.True(SpinWait.SpinUntil(()=>f.Robot.LocalizationWorld.ConnectedObjects.Count==1,TimeSpan.FromSeconds(5)));
        var world=f.Vision.World;var connected=world.ConnectedObjects.Single();
        var located=new ObservableObject(connected.ObjectId,Type,CubeGeometry.MarkersFor(Type)){OriginId=world.CurrentOriginId,Pose=Pose3d.Identity,PoseState=PoseState.Known};
        f.Robot.Engine.InvokeEngineRequest(()=>{world.AddLocatedObject(located);return true;});
        bool held=true,played=false;world.PoseStateChanged+=(_,_,_)=>{held=Monitor.IsEntered(world.FrameGate);played=f.Robot.Lights.Cubes.PlayLightAnim(Type,"Flash");};
        int count=f.Wire.Count;
        await Task.Run(()=>world.SetPoseStateHelper(located,PoseState.Dirty)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(held);Assert.True(played);Assert.True(f.Wire.Count>count);
        var error=await Task.Run(()=>{using var frame=world.EnterPoseMutation();return Assert.Throws<InvalidOperationException>(()=>f.Robot.Lights.Cubes.PlayLightAnim(Type,"Flash"));});
        Assert.Contains("FrameGate",error.Message);
    }

    // reach: production - shipped Dance_01/Flash, public play/enable commands and the stopped-entry loop.
    [Fact]
    public void StoppedLoopPopsDanceWithoutCallingItsCallbackAfterFlash()
    {
        using var rig=new M4ControlTests.Rig(Shipped());rig.ToSynced();rig.State();M4ControlTests.ConnectCube(rig);
        var lights=rig.Robot.Lights.Cubes;var calls=new List<string>();var logs=new List<string>();rig.Engine.StackLogLine+=logs.Add;
        Assert.True(lights.PlayLightAnim(Type,"Dance_01",1,completed:()=>calls.Add("X")));
        Assert.True(lights.PlayLightAnim(Type,"Flash",1,completed:()=>calls.Add("Y")));
        lights.SetEnableFreeplayLightStates(false);
        Assert.Equal(new[]{"Y"},calls);
        Assert.Single(logs.Where(s=>s.Contains("M1-034/M4-051")&&s.Contains("0x00637A06/0x00637A0C")));
    }

    // reach: production - connection dispatch on a previously located/known fixture cube; observes real native light inputs.
    [Fact]
    public void ReconnectedLocatedCubeMarkDirtyReachesTheLightRecipient()
    {
        using var rig=new M4ControlTests.Rig(Shipped());rig.ToSynced();rig.State();M4ControlTests.ConnectCube(rig);
        var world=rig.Robot.LocalizationWorld;var connected=world.ConnectedObjects.Single(o=>o.ActiveId==0);
        var located=new ObservableObject(connected.ObjectId,Type,CubeGeometry.MarkersFor(Type)){OriginId=world.CurrentOriginId,PoseState=PoseState.Known,Pose=Pose3d.Identity};
        world.AddLocatedObject(located);
        rig.Data(new ObjectConnectionState{ObjectID=0,FactoryID=0x1000,ObjectType=Type,Connected=false});rig.Tick();
        world.SetPoseStateHelper(located,PoseState.Known);
        var calls=new List<(uint Id,string Trigger,int Layer)>();rig.Robot.Lights.Cubes.PoseStatePlayObservedForTest=(id,trigger,layer,_,_,_)=>calls.Add((id,trigger,layer));
        rig.Data(new ObjectConnectionState{ObjectID=0,FactoryID=0x1000,ObjectType=Type,Connected=true});rig.Tick();
        Assert.Equal(PoseState.Dirty,located.PoseState);
        Assert.Contains((located.ObjectId,"Connected",2),calls);
    }

    // reach: unit (sets only PendingSend on an actual shipped playback entry; checks the native Update skip,0x00637964).
    [Fact]
    public void PendingSendSkipsAnOtherwiseDuePlaybackEntry()
    {
        using var rig=new M4ControlTests.Rig(Shipped());rig.ToSynced();rig.State();M4ControlTests.ConnectCube(rig);
        var lights=rig.Robot.Lights.Cubes;Assert.True(lights.PlayLightAnim(Type,"Flash",1));
        var flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
        var infos=(System.Collections.IDictionary)typeof(CubeLightComponent).GetField("_infos",flags)!.GetValue(lights)!;
        var info=infos[Type]!;var layers=(Array)info.GetType().GetField("Layers",flags)!.GetValue(info)!;
        var stack=(System.Collections.IList)layers.GetValue(1)!;var top=stack[stack.Count-1]!;
        var pending=top.GetType().GetField("PendingSend",flags)!;var timer=top.GetType().GetField("TimerMs",flags)!;var index=top.GetType().GetField("Index",flags)!;
        timer.SetValue(top,1u);pending.SetValue(top,true);int mark=rig.Mark();lights.Update();
        Assert.Equal(0,index.GetValue(top));Assert.Equal(1u,timer.GetValue(top));Assert.DoesNotContain(rig.SentSince(mark),m=>m is CubeLights);
        pending.SetValue(top,false);lights.Update();Assert.Equal(1,index.GetValue(top));
    }

    // reach: unit (known located object and explicit nested native frame scopes; native recipient remains real and synchronous).
    [Fact]
    public void PublicWorldEventsKeepTheirOrderAfterTheOutermostFrameScopeAndNativeRecipientsStaySynchronous()
    {
        using var rig=new M4ControlTests.Rig(Shipped());rig.ToSynced();rig.State();M4ControlTests.ConnectCube(rig);
        var world=rig.Robot.LocalizationWorld;var connected=world.ConnectedObjects.Single(o=>o.ActiveId==0);
        var obj=new ObservableObject(connected.ObjectId,Type,CubeGeometry.MarkersFor(Type)){OriginId=world.CurrentOriginId,Pose=Pose3d.Identity,PoseState=PoseState.Known};world.AddLocatedObject(obj);
        var publicEvents=new List<string>();var native=new List<PoseState>();bool publicHeld=false,nativeHeld=true;
        var prior=world.ActiveObjectPoseStateChanged;
        world.ActiveObjectPoseStateChanged=(id,old,state)=>{native.Add(state);nativeHeld&=Monitor.IsEntered(world.FrameGate);prior?.Invoke(id,old,state);};
        world.PoseStateChanged+=(_,_,state)=>{publicHeld|=Monitor.IsEntered(world.FrameGate);publicEvents.Add(state.ToString());};
        world.Log+=text=>{if(text=="boundary"){publicHeld|=Monitor.IsEntered(world.FrameGate);publicEvents.Add(text);}};
        world.LocatedObjectDeleted+=_=>{publicHeld|=Monitor.IsEntered(world.FrameGate);publicEvents.Add("deleted");};
        using(world.EnterPoseMutation())
        {
            world.SetPoseStateHelper(obj,PoseState.Dirty);world.LogLine("boundary");world.SetPoseStateHelper(obj,PoseState.Known);
            var filter=new BlockWorldFilter();filter.AllowedIds.Add(obj.ObjectId);world.DeleteLocatedObjects(filter);
            Assert.Empty(publicEvents);Assert.Equal(new[]{PoseState.Dirty,PoseState.Known,PoseState.Unknown},native);Assert.True(nativeHeld);
        }
        Assert.False(publicHeld);Assert.Equal(new[]{"Dirty","boundary","Known","Unknown","deleted"},publicEvents);
    }

    // reach: unit (constructs allowed root raw input and a decreasing frame sequence to isolate the checked H9 condition;
    // production OnRamp/root-input reachability is not claimed, no native parent helper is substituted).
    [Fact]
    public void CorrectionDoesNotAskForAnchorParentWhenItsFrameDiffersAndNoFrameIncreaseOccurs()
    {
        var history=new RobotStateHistory();byte gaps=RobotStateHistory.ConsecutiveGaps;
        using var origin=new Pose3d(){Id=1};using var rootRaw=new Pose3d("");
        using var child=new Pose3d(Rotation3d.Identity,new Vec3(10,0,0),parent:origin);
        using var vision=new Pose3d(Rotation3d.Identity,new Vec3(20,0,0),parent:origin);
        try
        {
            Assert.Equal(0u,history.AddRawOdomState(100,rootRaw,new RobotState{Timestamp=100,PoseFrameId=2}));
            Assert.Equal(0u,history.AddRawOdomState(200,child,new RobotState{Timestamp=200,PoseFrameId=1}));
            Assert.Equal(0u,history.AddVisionOnlyState(100,vision,3,0,0));
            using var output=new HistRobotState();uint time=0;
            Assert.Equal(0u,history.ComputeStateAt(200,ref time,output,false));
            Assert.Equal(20f,(float)output.Pose.Translation.X);Assert.Equal(1u,output.State.PoseFrameId);Assert.Equal(200u,time);
        }
        finally{history.Clear();RobotStateHistory.ConsecutiveGaps=gaps;}
    }

    // reach: production - public WakeUp relative modifier and normal engine tick pass its first duration;
    // real ComputeNormal and Update send, with a known located world input (vision producer not claimed).
    [Fact]
    public void RelativeUpdateSendsAfterNativeNormalInsteadOfReportingMissing()
    {
        using var rig=new M4ControlTests.Rig(Shipped());rig.ToSynced();rig.State();M4ControlTests.ConnectCube(rig);
        var world=rig.Robot.LocalizationWorld;var connected=world.ConnectedObjects.Single(o=>o.ActiveId==0);
        world.AddLocatedObject(new ObservableObject(connected.ObjectId,Type,CubeGeometry.MarkersFor(Type)){OriginId=world.CurrentOriginId,PoseState=PoseState.Known});
        var lights=rig.Robot.Lights.Cubes;
        Assert.True(lights.PlayLightAnim(Type,"WakeUp",modifier:true,lights:new(new LedPattern[4],0,1,System.Numerics.Vector2.Zero)));
        var source=new List<EngineLogEntry>();var log=new List<string>();rig.Engine.LogEntry+=source.Add;rig.Engine.StackLogLine+=log.Add;
        int mark=rig.Mark();rig.Tick(1290);
        Assert.Single(rig.SentSince(mark).OfType<CubeLights>());
        Assert.DoesNotContain(log,s=>s.Contains("RelativeSendSkipped"));
        Assert.DoesNotContain(source,e=>e.Name=="CubeLightComponent.Update.SetLightsFailed");
    }
}
