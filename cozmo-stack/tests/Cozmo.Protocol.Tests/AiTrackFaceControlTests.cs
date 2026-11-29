using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class AiTrackFaceControlTests
{
    private sealed class Camera : IFaceDetector
    {
        public bool IsAvailable=>true;
        public string Description=>"supplied tracking face";
        public IReadOnlyList<DetectedFace> Detect(GrayImage image,uint timestamp)=>
            new[]{new DetectedFace(-7,new FaceRect(100,70,90,90),new Vec2(75,140),new Vec2(115,140),RollRad:0)
                {NativeNewEntryRotatingTooFast=false}};
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicTrackingUsesCurrentCameraAndMatchingMode(bool headOnly)
    {
        using var f=new PickupPyramidNativeExecutionTests.Fixture(preloadAnimations:true,sourceNvEmpty:true);
        f.M.Vision.FaceDetector=new Camera();f.Head=.1f;f.Motors();f.Image(500,modes:1<<2);
        Assert.NotNull(f.M.Vision.Faces.GetNativeFace(f.Robot,-7)?.NativeTrackingTranslation);
        using var cancel=new CancellationTokenSource();int mark=f.Rig.Mark();
        var task=f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-7,headOnly,cancel.Token);
        var runner=Assert.IsType<NativeTrackFaceRunner>(f.Robot.ActionList.GetCurrentAction());
        Assert.Equal(headOnly?1u:5u,runner.RequiredTrackMask);
        f.Rig.Tick();
        Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadAngle>());
        Assert.Equal(headOnly?0:1,f.Rig.SentSince(mark).OfType<SetBodyAngle>().Count());
        mark=f.Rig.Mark();f.Rig.Tick();
        Assert.DoesNotContain(f.Rig.SentSince(mark),m=>m is SetHeadAngle or SetBodyAngle);
        Assert.True(f.M.Vision.Faces.ChangeFaceID(-7,-22));
        Assert.Equal(-7,f.Robot.NativeTrackingFaceId);
        mark=f.Rig.Mark();f.Rig.Tick();
        Assert.DoesNotContain(f.Rig.SentSince(mark),m=>m is SetHeadAngle or SetBodyAngle);
        cancel.Cancel();f.Rig.Tick();
        var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Admitted);Assert.Equal(0x02000000u,result.EngineResult);Assert.Equal(-22,result.FaceId);
        Assert.False(f.Robot.ActionList.ContainsRunner(runner));
    }

    [Fact]
    public async Task AFaceRemappedBeforeInitIsNotSilentlyRetargeted()
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(preloadAnimations: true, sourceNvEmpty: true);
        f.M.Vision.FaceDetector = new Camera();
        f.Head = .1f; f.Motors(); f.Image(500, modes: 1 << 2);
        Assert.NotNull(f.M.Vision.Faces.GetNativeFace(f.Robot, -7));
        using var cancel = new CancellationTokenSource();
        var task = f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-7, false, cancel.Token);
        var runner = Assert.IsType<NativeTrackFaceRunner>(f.Robot.ActionList.GetCurrentAction());
        // Init 0x00565C24..0x00565C64 subscribes to future ID changes; no
        // lookup/remap occurs at Init. Update 0x00565DD6 exact-looks up the old key.
        Assert.False(runner.Initialized);
        Assert.True(f.M.Vision.Faces.ChangeFaceID(-7, 1));
        int mark = f.Rig.Mark();
        f.Rig.Tick(5);
        Assert.Null(f.M.Vision.Faces.GetNativeFace(f.Robot, -7));
        Assert.NotNull(f.M.Vision.Faces.GetNativeFace(f.Robot, 1));
        Assert.False(task.IsCompleted);
        Assert.DoesNotContain(f.Rig.SentSince(mark), m => m is SetHeadAngle or SetBodyAngle);
        cancel.Cancel();
        f.Rig.Tick();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(-7, result.FaceId);
        Assert.Equal(0x02000000u, result.EngineResult);
    }

    [Fact]
    public async Task C2CarriesAnIdChangeFromBeforeTheFirstActionTick()
    {
        using var f = FollowFixture();
        ObserveFollowFace(f, -7, f.Robot.StoredState!.Timestamp, new Vec3(300, 25, 100));
        using var cancel = new CancellationTokenSource();
        var task = f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-7, false, cancel.Token);
        Assert.True(f.M.Vision.Faces.ChangeFaceID(-7, 1));
        f.Rig.Tick();
        Assert.Equal(1, f.Robot.NativeTrackingFaceId);
        cancel.Cancel(); f.Rig.Tick();
        Assert.Equal(1, (await task).FaceId);
    }

    private static PickupPyramidNativeExecutionTests.Fixture FollowFixture() => new(sourceNvEmpty: true,
        engineOptions: new CozmoEngineOptions { ResourcesPath = PickupPyramidNativeExecutionTests.Resources(),
            BlockPoolPath = "", C2 = new CozmoC2Settings { PersonFollow = true } });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionSixTrackSevenUsesOnlyAnUnambiguousNearbyObservation(bool competitor)
    {
        // The same private session 6 bundle supplies both charger and face captures.
        var bundle = Environment.GetEnvironmentVariable("COZMO_SESSION6_CHARGER_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var path = Path.Combine(bundle, "events.jsonl");
        var points = new Dictionary<int,(uint Time, Vec3 Point)>();
        foreach (var line in File.ReadLines(path))
        {
            if (!line.Contains("\"faceId\":-10") && !line.Contains("\"requestedFaceId\":-10")) continue;
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("structuredContent", out var content)) continue;
            if (content.TryGetProperty("during", out var during)) content = during;
            if (!content.TryGetProperty("events", out var events)) continue;
            foreach (var e in events.EnumerateArray())
            {
                if (e.GetProperty("type").GetString() is not ("face-seen" or "face-recognised")) continue;
                var payload = e.GetProperty("payload");
                int id = payload.GetProperty("faceId").GetInt32();
                uint stamp = e.GetProperty("robotTimestamp").GetUInt32();
                if (!((stamp == 695470 && id == -10) || (stamp == 697995 && id == 1))) continue;
                double range = payload.GetProperty("distanceMm").GetDouble();
                double bearing = payload.GetProperty("bearingDeg").GetDouble() * Math.PI / 180;
                points[id] = (stamp, new(range * Math.Cos(bearing), range * Math.Sin(bearing), 0));
            }
            if (points.Count == 2) break;
        }
        Assert.Equal(2, points.Count);
        using var f = FollowFixture();
        ObserveFollowFace(f, -10, points[-10].Time, points[-10].Point);
        using var cancel = new CancellationTokenSource();
        var task = f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-10, true, cancel.Token);
        f.Rig.Tick();
        Assert.Equal(-10, f.Robot.NativeTrackingFaceId);
        ObserveFollowFace(f, 1, points[1].Time, points[1].Point);
        if (competitor) ObserveFollowFace(f, 2, points[1].Time, points[1].Point + new Vec3(5,0,0));
        f.Rig.Tick();
        int expected = competitor ? -10 : 1;
        Assert.Equal(expected, f.Robot.NativeTrackingFaceId);
        cancel.Cancel(); f.Rig.Tick();
        Assert.Equal(expected, (await task).FaceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionEightNamedTargetWinsAfterTemporaryTrackAndSessionIdChanges(bool initiallyNamed)
    {
        using var f = FollowFixture();
        var faces = f.M.Vision.Faces;
        uint stamp = f.Robot.StoredState!.Timestamp;
        Vec3 point = new(300, 25, 100);
        ObserveFollowFace(f, -1, stamp, point);
        if (initiallyNamed) Assert.True(faces.ChangeFaceID(-1, 1, "Jim"));
        using var cancel = new CancellationTokenSource();
        var task = f.Rig.Robot.Motion.QueueAiTrackFaceAsync(initiallyNamed ? 1 : -1, true, cancel.Token);
        f.Rig.Tick();
        if (initiallyNamed) Assert.True(faces.ChangeFaceID(1, -1, ""));
        ObserveFollowFace(f, -2, stamp + 300, point);
        ObserveFollowFace(f, -2, stamp + 350, point + new Vec3(33, 0, 0));
        f.Rig.Tick();
        Assert.Equal(-2, f.Robot.NativeTrackingFaceId);
        Assert.True(faces.ChangeFaceID(-2, 5));
        f.Rig.Tick();
        Assert.Equal(5, f.Robot.NativeTrackingFaceId);
        // A previously named target can be identified outside the positional
        // window. An initially unknown one still requires a unique nearby face.
        ObserveFollowFace(f, -3, stamp + 700, point + new Vec3(initiallyNamed ? 180 : 35, 0, 0));
        Assert.True(faces.ChangeFaceID(-3, 1, "Jim"));
        f.Rig.Tick();
        Assert.Equal(1, f.Robot.NativeTrackingFaceId);
        cancel.Cancel();
        f.Rig.Tick();
        Assert.Equal(1, (await task).FaceId);
    }

    private static void ObserveFollowFace(PickupPyramidNativeExecutionTests.Fixture f, int id, uint stamp, Vec3 point)
    {
        var world = f.M.Vision.Faces;
        var origin = f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId);
        var entry = new TrackedFace(new DetectedFace(id, new FaceRect(100,70,90,90),
            new Vec2(75,140), new Vec2(115,140)), stamp)
        {
            HeadPose = new Pose3d(Rotation3d.Identity, point),
            NativeTrackingTranslation = point, NativeTrackingRotation = Rotation3d.Identity,
        };
        Assert.NotNull(world.AddOrUpdateNativeFace(entry, Pose3d.Identity, false, origin.Node!,
            requireNativePose: true, expectedOwner: f.Robot));
    }

    private sealed class EmptyCamera : IFaceDetector
    {
        public bool IsAvailable => true;
        public string Description => "supplied frames without a target";
        public IReadOnlyList<DetectedFace> Detect(GrayImage image, uint timestamp) => Array.Empty<DetectedFace>();
    }

    [Fact]
    public async Task TrackingKeepsProcessingFacesAndTurnsOnlyForANewObservation()
    {
        using var f = new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty: true);
        f.Head = 0.37213933f;
        f.X = 2.1375399f;
        f.Y = -3.0828571f;
        f.Yaw = 0.54574f;
        f.Motors();
        f.M.Vision.FaceDetector = new EmptyCamera();
        f.M.Vision.Enabled = true;
        var world = f.M.Vision.Faces;
        var origin = f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId);
        var point = new Vec3(569.53925f, 96.93907f, 282.94302f);
        uint timestamp = f.Robot.StoredState!.Timestamp;
        var first = new TrackedFace(new DetectedFace(-1, new FaceRect(202, 53, 82, 82),
            new Vec2(264, 82), new Vec2(252, 98)), timestamp)
        {
            HeadPose = new Pose3d(Rotation3d.Identity, point),
            NativeTrackingTranslation = point,
            NativeTrackingRotation = Rotation3d.Identity,
        };
        Assert.NotNull(world.AddOrUpdateNativeFace(first, Pose3d.Identity, false, origin.Node!,
            requireNativePose: true, expectedOwner: f.Robot));
        var processed = new List<ProcessedImageReport>();
        using var subscription = f.Rig.Engine.AnimationMessages.SubscribeMessage(0x43, true,
            p => processed.Add(Assert.IsType<ProcessedImageReport>(p)));
        using var cancel = new CancellationTokenSource();
        int mark = f.Rig.Mark();
        var task = f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-1, headOnly: false, cancel.Token);
        f.Rig.Tick();

        // 0x00565EA0..0x00565ECE uses the signed bearing of the current observation.
        // The run's 0x39 commanded 0.1744879 rad, and the tilt was within 2 degrees.
        var move = Assert.Single(f.Rig.SentSince(mark).OfType<SetBodyAngle>());
        Assert.InRange(move.AngleRad, .1744f, .1746f);
        Assert.True(move.IsAbsolute);
        Assert.DoesNotContain(f.Rig.SentSince(mark), m => m is SetHeadAngle);
        mark = f.Rig.Mark();

        for (uint id = 501; id <= 503; id++)
        {
            f.Motors();
            f.NativeCameraFrame(id, 128);
            f.Rig.Engine.VisionUpdateAllResultsFailed!();
            f.Rig.Tick();
        }
        Assert.Equal(3, processed.Count(p => p.Modes.Contains(2u)));
        Assert.DoesNotContain(f.Rig.SentSince(mark), m => m is SetHeadAngle or SetBodyAngle);
        Assert.False(task.IsCompleted);
        cancel.Cancel();
        f.Rig.Tick();
        Assert.Equal(0x02000000u, (await task.WaitAsync(TimeSpan.FromSeconds(2))).EngineResult);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-19)]
    public async Task AbsentSignedTargetWaitsAndReturnsItsVariantThreeId(int id)
    {
        using var f=new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true);
        var reports=new List<RobotCompletedAction>();f.Robot.ActionList.RegisterActionEndedCallback(reports.Add);
        var raw=new List<byte[]>();f.Rig.Engine.EngineToGameMessage+=(tag,body)=>{if(tag==0x5A)raw.Add(body.ToArray());};
        var typed=new List<ActionCompletionReport>();f.Rig.Engine.ActionCompleted+=typed.Add;
        using var cancel=new CancellationTokenSource();int mark=f.Rig.Mark();
        var task=f.Rig.Robot.Motion.QueueAiTrackFaceAsync(id,false,cancel.Token);
        var runner=Assert.IsType<NativeTrackFaceRunner>(f.Robot.ActionList.GetCurrentAction());
        for(int i=0;i<3;i++)f.Rig.Tick();
        Assert.False(task.IsCompleted);
        Assert.DoesNotContain(f.Rig.SentSince(mark),m=>m is SetHeadAngle or SetBodyAngle);
        cancel.Cancel();f.Rig.Tick();
        var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(id,result.FaceId);Assert.Equal(0x02000000u,result.EngineResult);
        var report=Assert.Single(reports.Where(r=>r.Tag==runner.Tag));
        Assert.Equal((byte)3,report.CompletionVariant);Assert.Equal(unchecked((uint)id),report.CompletionUnion);
        Assert.Equal(new[]{(byte)3}.Concat(BitConverter.GetBytes(id)),report.PackBody()[^5..]);
        f.Rig.Engine.DrainAppDelivery();Assert.Contains(raw,body=>body.SequenceEqual(report.PackBody()));
        var app=Assert.Single(typed.Where(value=>value.Tag==runner.Tag));
        Assert.Equal((byte)3,app.CompletionVariant);Assert.Equal(unchecked((uint)id),app.NativeCompletionCache);
    }

    [Fact]
    public async Task MatchingRemapChangesCompletionButNotPublishedMovementId()
    {
        using var f=new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true);
        using var cancel=new CancellationTokenSource();
        var task=f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-7,true,cancel.Token);
        var runner=Assert.IsType<NativeTrackFaceRunner>(f.Robot.ActionList.GetCurrentAction());
        f.Rig.Tick();Assert.Equal(-7,f.Robot.NativeTrackingFaceId);
        f.Rig.Engine.AnimationMessages.Deliver(0x47,true,new NativeChangedFace(-8,11));
        f.Rig.Engine.AnimationMessages.Deliver(0x47,true,new NativeChangedFace(-7,-22));
        Assert.Equal(-7,f.Robot.NativeTrackingFaceId);
        cancel.Cancel();f.Rig.Tick();
        var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(-22,result.FaceId);Assert.Equal(0x02000000u,result.EngineResult);
        Assert.False(f.Robot.ActionList.ContainsRunner(runner));
    }

    [Fact]
    public async Task PendingExactCancellationLeavesPredecessorRunning()
    {
        using var f=new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true);
        var head=f.Rig.Robot.Motion.SetHeadAngleAsync(.5f);f.Rig.Tick();
        using var cancel=new CancellationTokenSource();
        var task=f.Rig.Robot.Motion.QueueAiTrackFaceAsync(0,false,cancel.Token);
        cancel.Cancel();f.Rig.Tick();
        var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Admitted);Assert.Equal(0x02000001u,result.EngineResult);Assert.Equal(0,result.FaceId);
        Assert.False(head.IsCompleted);
        f.Robot.ActionList.Cancel(-1);f.Rig.Tick();
    }

    [Fact]
    public async Task AdmissionHonorsCancellationAndReactionGate()
    {
        using var f=new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true);
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        Assert.False((await f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-1,false,cancel.Token)).Admitted);
        f.Robot.ActionList.ExternalActionsDisabled=true;
        Assert.False((await f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-1,false)).Admitted);
    }

    [Fact]
    public async Task MissingInterfaceUsesNativeInitFailureAfterAdmission()
    {
        bool previous=EngineErrorState.ErrorFlagSet;
        try
        {
            using var f=new PickupPyramidNativeExecutionTests.Fixture(sourceNvEmpty:true);
            f.Robot.HasExternalInterface=false;EngineErrorState.ErrorFlagSet=false;
            var task=f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-7,false);f.Rig.Tick();
            var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(result.Admitted);Assert.Equal(0x03000000u,result.EngineResult);
            Assert.Equal(-7,result.FaceId);Assert.True(EngineErrorState.ErrorFlagSet);
        }
        finally {EngineErrorState.ErrorFlagSet=previous;}
    }

    [Fact]
    public async Task OwnerReplacementDuringHeadSendDoesNotDriveSuccessor()
    {
        using var f=new PickupPyramidNativeExecutionTests.Fixture(preloadAnimations:true,sourceNvEmpty:true);
        f.M.Vision.FaceDetector=new Camera();f.Head=.1f;f.Motors();f.Image(500,modes:1<<2);
        var owner=f.Robot;bool replaced=false;int mark=-1;
        owner.SendFault=message=>
        {
            if(!replaced && message is SetHeadAngle)
            {
                replaced=true;f.Rig.Engine.Robots.RemoveRobot(1,false);f.Rig.Engine.Robots.AddRobot(1,withRic:false);
                mark=f.Rig.Mark();
            }
            return null;
        };
        try
        {
            var task=f.Rig.Robot.Motion.QueueAiTrackFaceAsync(-7,false);f.Rig.Tick();
            Assert.True(replaced);
            var result=await task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(result.Admitted);Assert.True(result.OwnerRetired);
            Assert.DoesNotContain(f.Rig.SentSince(mark),m=>m is SetHeadAngle or SetBodyAngle);
        }
        finally {owner.SendFault=null;}
    }
}
