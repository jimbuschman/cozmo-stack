using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("ObjectID process statics")]
public sealed class C2CarryGuardTests
{
    private static CozmoEngineOptions Options(bool enabled) => new()
    {
        ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
        C2 = CozmoC2Settings.Baseline with { CarryGuard = enabled }
    };

    [Fact]
    public async Task OffInBaselineAndNoNativeAdmissionTrackReserved()
    {
        Assert.DoesNotContain(CozmoC2Settings.CarryGuardName, CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.CarryGuardName, CozmoC2Settings.McpDefaults.ActiveExtensions);
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: Options(false));
        using var bridge = new CozmoBridge(f.Rig.Robot);
        int mark = f.Rig.Mark();
        var response = await BridgeCommandTests.Invoke(bridge, "set-carrying", """{"enabled":true}""");
        Assert.Equal("not-admitted", response.GetProperty("status").GetString());
        Assert.False(f.Robot.C2CarryGuardActive);
        Assert.Empty(f.Rig.SentSince(mark).OfType<DisableAnimTracks>());
        Assert.False(f.Rig.Robot.Motion.AreAnyTracksLocked(CozmoMotion.LiftTrack));
    }

    [Fact]
    public async Task DeclarationReportsStateContextAndCoalescesNativeLiftLocks()
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: Options(true));
        using var bridge = new CozmoBridge(f.Rig.Robot);
        var motion = f.Rig.Robot.Motion;
        var stream = f.Rig.Robot.Animations.Scheduler.Stream;
        int bufferedLift = 0, bufferedHead = 0;
        stream.Buffer(new object(), 5, false, () => { bufferedLift++; return true; }, "animLiftHeight");
        stream.Buffer(new object(), 5, false, () => { bufferedHead++; return true; }, "animHeadAngle");
        motion.LockTracks(CozmoMotion.LiftTrack, "native-test");
        int mark = f.Rig.Mark();
        var response = await BridgeCommandTests.Invoke(bridge, "set-carrying", """{"enabled":true,"note":"unmarked print"}""");
        Assert.Equal("submitted", response.GetProperty("status").GetString());
        var state = bridge.GetState();
        Assert.True(state.GetProperty("carryGuard").GetProperty("carrying").GetBoolean());
        Assert.Equal("unmarked print", state.GetProperty("carryGuard").GetProperty("note").GetString());
        Assert.False(state.GetProperty("isCarrying").GetBoolean());
        Assert.True(bridge.GetContext().GetProperty("current").GetProperty("carryGuard").GetProperty("carrying").GetBoolean());
        Assert.DoesNotContain(f.Rig.SentSince(mark).OfType<DisableAnimTracks>(), m => (m.Field0 & CozmoMotion.LiftTrack) != 0);
        motion.UnlockTracks(CozmoMotion.LiftTrack, "native-test");
        Assert.False(motion.AreAnyTracksLocked(CozmoMotion.LiftTrack));
        Assert.DoesNotContain(f.Rig.SentSince(mark).OfType<EnableAnimTracks>(), m => (m.Field0 & CozmoMotion.LiftTrack) != 0);
        motion.LockTracks(CozmoMotion.BodyTrack, "native-body");
        motion.CompletelyUnlockAllTracks(); // native index 2 overlaps the held lift firmware bit
        Assert.False(motion.AreAnyTracksLocked(CozmoMotion.BodyTrack));
        Assert.DoesNotContain(f.Rig.SentSince(mark).OfType<EnableAnimTracks>(), m => (m.Field0 & CozmoMotion.LiftTrack) != 0);
        stream.Unlimited(); // isolated FIFO fixture: grant budget for its retained head message
        stream.Drain();
        Assert.Equal(0, bufferedLift);
        Assert.Equal(1, bufferedHead);
        mark = f.Rig.Mark();
        await BridgeCommandTests.Invoke(bridge, "set-carrying", """{"enabled":false}""");
        Assert.False(f.Robot.C2CarryGuardActive);
        Assert.Contains(f.Rig.SentSince(mark).OfType<EnableAnimTracks>(), m => m.Field0 == CozmoMotion.LiftTrack);
    }

    [Fact]
    public async Task PickupDetectionAndPutDownRequestClearOnlyHostDeclaration()
    {
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: Options(true));
        using var bridge = new CozmoBridge(f.Rig.Robot);
        await BridgeCommandTests.Invoke(bridge, "set-carrying", """{"enabled":true}""");
        Assert.True(f.Robot.C2CarryGuardActive);
        // Native derived in-air event, not a raw flag or a fake carrying object.
        f.Rig.Robot.Sensors.DispatchOffTreadsStateChanged(OffTreadsState.OnTreads, OffTreadsState.InAir);
        Assert.False(f.Robot.C2CarryGuardActive);
        await BridgeCommandTests.Invoke(bridge, "set-carrying", """{"enabled":true}""");
        Assert.True(f.Robot.C2CarryGuardActive);
        using var cancel = new CancellationTokenSource();
        var putDown = BridgeCommandTests.Invoke(bridge, "put-down", "{}", cancel.Token);
        Assert.False(f.Robot.C2CarryGuardActive);
        cancel.Cancel();
        for (int i = 0; i < 20 && !putDown.IsCompleted; i++) f.Rig.Tick();
        await putDown.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(f.Robot.CarryingOwner!.CarriedObjectId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnimationsKeepBodyAndLiftStillWhileCarrying(bool enabled)
    {
        // LLM session 20261210-205453: holding the light raised, anim_reacttocliff_wheely_03 (CodeLabExcited) drove
        // him backwards and he went over. With C2:carry-guard a trigger animation locks body and lift while carrying.
        using var f = new Fixture(sourceNvEmpty: true, engineOptions: Options(enabled));
        var robot = f.Rig.Robot;
        var request = new Cozmo.Robot.Animation.DrivingAnimationRequest(Cozmo.Robot.Behavior.AnimationTrigger.CodeLabExcited, 1, true, 0, 60f, false);
        Assert.Equal(0u, new Cozmo.Robot.Animation.TriggerAnimationAction(robot, request).RequiredTrackMask & 6u);
        var cube = new Cozmo.Robot.Vision.ObservableObject(7, Cozmo.Protocol.ObjectType.Block_LIGHTCUBE1,
            Cozmo.Robot.Vision.CubeGeometry.MarkersFor(Cozmo.Protocol.ObjectType.Block_LIGHTCUBE1))
            { Pose = new Cozmo.Robot.Vision.Pose3d(Cozmo.Robot.Vision.Rotation3d.Identity, new Cozmo.Robot.Vision.Vec3(2, 3, 4), parent: f.Robot.LiftPose),
              PoseState = Cozmo.Robot.Vision.PoseState.Known, OriginId = f.Robot.CurrentOriginId, NativeCarryingTree = true };
        f.M.Vision.World.AddLocatedObject(cube);
        f.M.Docking.Carrying.AttachToLift(cube.ObjectId, cube.Markers[0], new Cozmo.Robot.Vision.Pose3d(""), null, null);
        Assert.Same(f.M.Docking.Carrying, f.Robot.CarryingOwner);
        var mask = new Cozmo.Robot.Animation.TriggerAnimationAction(robot, request).RequiredTrackMask;
        Assert.Equal(enabled ? 6u : 0u, mask & 6u);
    }
}
