using System.Net;
using System.Text;
using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Cozmo.Transport;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// The M4 control batch (motion, sensors, lights, cubes; M4-001..M4-023, with M1-041 and M2-015). Every expected value
/// comes from a row of re-analysis/inventory/M4-control.md (Appendix A MA/LB/LC/SC/CD, Appendix B, Appendix C), named
/// in each test. The engine runs over a fake transport port on the production path (CozmoRobot.CreateForTest), ticked
/// by hand, so the per-tick order and the origin gate are the production ones.
/// </summary>
[Collection("M5 process statics")]
public class M4ControlTests
{
    // 0x0063429C, 0x00634534/57A, 0x0053564C and 0x00535948.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B9_CliffThresholdCountAndLiveUndetectedLogsKeepNativeOrder()
    {
        using var rig = new Rig(); rig.ToSynced(); rig.State();
        rig.Robot.Sensors.SendCliffDetectThresholdToRobot(400);
        var entries = new List<EngineLogEntry>(); rig.Engine.LogEntry += entries.Add;
        rig.Robot.Sensors.SendCliffDetectThresholdToRobot(50);
        rig.Robot.Sensors.SendCliffDetectThresholdToRobot(50);
        var changed = Assert.Single(entries.Where(e => e.Name!.EndsWith("CliffDetectThresholdUpdated")));
        Assert.Equal((EngineLogLevel.Info, "Unnamed", "New cliff detect threshold 50 (old threshold 400)"), (changed.Level, changed.Channel, changed.Text));
        rig.Robot.Sensors.SendCliffDetectThresholdToRobot(400); entries.Clear();
        rig.Robot.Sensors.IncrementSuspiciousCliffCount();
        Assert.Equal(new[] { "IncrementSuspiciousCliffCount.Count", "IncrementSuspiciousCliffCount.NewThreshold" }, entries.Select(e => e.Name));
        Assert.Equal(new[] { "1", "150" }, entries.Select(e => e.Text)); Assert.All(entries, e => Assert.Equal(EngineLogLevel.Event, e.Level));
        entries.Clear(); rig.Data(new CliffEvent { Timestamp = 123, DetectedFlags = 0 }); rig.Tick();
        var undetected = Assert.Single(entries.Where(e => e.Name == "RobotImplMessaging.HandleCliffEvent.Undetected"));
        Assert.Equal((EngineLogLevel.Info, "Unnamed", ""), (undetected.Level, undetected.Channel, undetected.Text));
        entries.Clear(); rig.Data(new PotentialCliff()); rig.Tick();
        Assert.Contains(entries, e => e.Name == "Robot.HandlePotentialCliffEvent" && e.Level == EngineLogLevel.Warning && e.Text.EndsWith("Got potential cliff message but not in drone mode"));
    }

    // 0x006324E4 and 0x00587460..0x0058749A; public SetBackpack routes the first locator.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B9_BackpackFirstLocatorAndUnknownNameUseSourceKeysAndErrorFlag()
    {
        using var rig = new Rig(); var entries = new List<EngineLogEntry>(); rig.Engine.LogEntry += entries.Add;
        rig.Robot.Lights.SetBackpack(LedColor.Red); rig.Robot.Lights.SetBackpack(LedColor.Green);
        var invalid = Assert.Single(entries);
        Assert.Equal((EngineLogLevel.Info, "BodyLightComponent", "BodyLightComponent::RemoveBackpackLightConfig.InvalidLocator", "Trying to remove an invalid locator."), (invalid.Level, invalid.Channel, invalid.Name, invalid.Text));
        EngineErrorState.ErrorFlagSet = false;
        rig.Robot.Lights.Body.Animations.Get("missing", sourceLog: (level, channel, key, text) => rig.Engine.EmitSourceLog(level, channel, key, text));
        Assert.True(EngineErrorState.ErrorFlagSet);
        Assert.Equal("BackpackLightAnimationContainer.GetAnimation_Const.InvalidName", entries[^1].Name);
        Assert.EndsWith("Animation requested for unknown animation 'missing'.", entries[^1].Text);
    }

    // 0x007B9BE4 >7 returns NULL; 0x00533BA2/0x00533C72 and data table 0x01020EF8/0x01020F00.
    // reach: production — message dispatch/tick or public command entry, with actual component wiring.
    [Fact]
    public void B9_CubeConnectionEventsAndInvalidUpAxisKeepNativeFields()
    {
        using var rig = new Rig(); var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced(); rig.State(); var entries = new List<EngineLogEntry>(); rig.Engine.LogEntry += entries.Add;
        ConnectCube(rig);
        var connection = Assert.Single(entries.Where(e => e.Name == "robot.accessory_connection"));
        Assert.Equal("connected", connection.Data["$data"]); Assert.Equal(EngineLogLevel.Event, connection.Level);
        Assert.Contains(entries, e => e.Name == "Robot.HandleActiveObjectConnectionState.Recvd" && e.Text.EndsWith("connected 1"));
        rig.Data(new ObjectUpAxisChanged { ObjectID = 0, UpAxis = (UpAxis)255 }); rig.Tick();
        Assert.Contains(entries, e => e.Name == "Robot.HandleActiveObjectUpAxisChanged.UpAxisChanged" && e.Text.EndsWith("UpAxis: (null)"));
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B9_CubeSleepEntryPrecedesTheStopLogs()
    {
        using var rig = new Rig(); var entries = new List<EngineLogEntry>(); rig.Engine.LogEntry += entries.Add;
        rig.Robot.Lights.Cubes.EnableCubeSleep(false);
        Assert.Equal(("CubeLightComponent.EnableCubeSleep", "Disabling cube sleep"), (entries[0].Name, entries[0].Text));
        Assert.Equal(new[] { "CubeLightComponent.StopLightAnim", "CubeLightComponent.StopLightAnim" }, entries.Where(e => e.Name == "CubeLightComponent.StopLightAnim").Select(e => e.Name));
        Assert.Equal("Stopping Sleep on object -1 on layer State.", entries[1].Text);
    }

    // 0x00637AA4 / 0x00637BD6 / 0x00637B34 and 0x00638150 through live light entries.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B9_CubeUpdatePreviousEmptyAndNullTransitionLogsFollowTheirGates()
    {
        string res = CubeLightResources();
        try
        {
            using var rig = new Rig(res); rig.ToSynced(); rig.State(); ConnectCube(rig);
            var world = rig.Robot.VisionModeRecipient!.World;
            uint id = world.ConnectedObjectIdForActiveId(0)!.Value;
            var lights = rig.Robot.Lights.Cubes; var entries = new List<EngineLogEntry>(); rig.Engine.LogEntry += entries.Add;
            Assert.True(lights.PlayLightAnim(ObjectType.Block_LIGHTCUBE1, "Sleep", 2));
            Assert.True(lights.PlayLightAnim(ObjectType.Block_LIGHTCUBE1, "Connected", 2));
            lights.StopLightAnim("Connected", 2);
            Assert.Contains(entries, e => e.Name == "CubeLightComponent.Update.PlayingPrevious" && e.Text == $"Have previous anim sleep on layer State id {id}");
            lights.StopAllAnimsOnLayer(2);
            Assert.Contains(entries, e => e.Name == "CubeLightComponent.StopAllAnimsOnLayer.AllObjects" && e.Text == "Stopping all anims for all objects on layer State");
            Assert.Contains(entries, e => e.Name == "CubeLightComponent.Update.NoAnimsLeftOnLayer" && e.Text == $"No more animations left on layer State for object {id} going to State layer");
            rig.Engine.Robot!.SendFault = _ => false;
            lights.EnableGameLayerOnly(true);
            Assert.Contains(entries, e => e.Name == "CubeLightComponent.Update.SetLightsFailed" && e.Level == EngineLogLevel.Warning && e.Text.EndsWith(": "));
            lights.EnableGameLayerOnly(false);
            rig.Engine.LogEntry += e => { if (e.Name == "CubeLightComponent.PlayLightAnim.SettingLights") world.RemoveConnectedActiveObject(0); };
            Assert.True(lights.PlayLightAnim(ObjectType.Block_LIGHTCUBE1, "Sleep", 2));
            Assert.DoesNotContain(entries, e => e.Name == "CubeLightComponent.SendTransitionMessage.NullObject");
        }
        finally { Directory.Delete(res, true); }
    }

    // P5 / 0x00637C02..06: Update's bool, not the occupied State stack, decides the default pick.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void B10_DefaultPickUsesUpdateArgumentWithOccupiedStateLayer(bool pick)
    {
        string res=CubeLightResources();
        try
        {
            using var rig=new Rig(res);rig.ToSynced();rig.State();ConnectCube(rig);
            var lights=rig.Robot.Lights.Cubes;
            Assert.True(lights.PlayLightAnim(ObjectType.Block_LIGHTCUBE1,"Sleep",1));
            var entries=new List<EngineLogEntry>();rig.Engine.LogEntry+=entries.Add;
            lights.StopLightAnim("Sleep",1,pickDefaultLayer:pick);
            Assert.Equal(pick,entries.Any(e=>e.Name=="CubeLightComponent.PlayLightAnim.SettingLights" && e.Text.Contains("Playing trigger Connected")));
        }
        finally {Directory.Delete(res,true);}
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B10_TransitionGateKeepsConstructorValueWithoutPhoneAppInput()
    {
        string res=CubeLightResources();
        try
        {
            using var rig=new Rig(res);rig.ToSynced();rig.State();
            var stack=new List<string>();var entries=new List<EngineLogEntry>();
            rig.Engine.StackLogLine+=stack.Add;rig.Engine.LogEntry+=entries.Add;ConnectCube(rig);
            var lights=rig.Robot.Lights.Cubes;
            lights.PlayLightAnim(ObjectType.Block_LIGHTCUBE1,"Sleep",2);
            lights.PlayLightAnim(ObjectType.Block_LIGHTCUBE1,"Connected",2);
            Assert.DoesNotContain(stack,l=>l.Contains("EnableCubeLightsStateTransitionMessages ingress"));
            Assert.DoesNotContain(stack,l=>l.Contains("SendTransitionMessage.NullObject") || l.Contains("game payload"));
            Assert.DoesNotContain(entries,e=>e.Name=="CubeLightComponent.SendTransitionMessage.NullObject");
        }
        finally {Directory.Delete(res,true);}
    }

    [Fact]
    public void DefaultCubeLightsUseKnownWorldPoseAndCleanupRetainsTheWorldId()
    {
        string resources = CubeLightResources();
        try
        {
            using var rig = new Rig(resources);
            rig.ToSynced();
            rig.State();
            const ObjectType type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 4, type: type);
            var world = rig.Robot.LocalizationWorld;
            uint id = world.ConnectedObjectIdForActiveId(4)!.Value;
            var owner = rig.Engine.Robot!;
            using var pose = new Pose3d(Rotation3d.Identity, new Vec3(150, 0, 22),
                parent: owner.GetNativeOrigin(owner.CurrentOriginId));
            var cube = new ObservableObject(type, CubeGeometry.MarkersFor(type))
                { ObjectId = id, OriginId = owner.CurrentOriginId, Pose = pose, PoseState = PoseState.Known };
            world.AddLocatedObject(cube);
            var lights = rig.Robot.Lights.Cubes;
            lights.PickNextAnimForDefaultLayer(type);
            Assert.Equal("visible", lights.TopPatternName(type)); // 0x00637DB4..0x00637DC4.
            cube.PoseState = PoseState.Dirty;
            lights.PickNextAnimForDefaultLayer(type);
            Assert.Equal("connected", lights.TopPatternName(type));

            rig.Data(new ObjectConnectionState { ObjectID = 4, FactoryID = 0x1004, ObjectType = type, Connected = false });
            rig.Tick();
            Assert.Null(world.ConnectedObjectIdForActiveId(4));
            var entries = new List<EngineLogEntry>();
            rig.Engine.LogEntry += entries.Add;
            lights.StopNativeDrivingTo(id);
            Assert.Contains(entries, e => e.Name == "CubeLightComponent.StopLightAnim" &&
                e.Text == $"Stopping DrivingTo on object {id} on layer Engine."); // 0x005589CC and 0x00638F9C.
        }
        finally { Directory.Delete(resources, true); }
    }

    [Fact]
    public void FreeplayLightStateSelectsWorldObjectIdRatherThanRadioSlot()
    {
        string resources=CubeLightResources();
        try
        {
            using var rig=new Rig(resources);
            rig.ToSynced();rig.State();
            const ObjectType type=ObjectType.Block_LIGHTCUBE1;
            uint expected=ObjectIdSpace.SetIdFor(type,true);
            uint slot=expected==4?3u:4u;
            ConnectCube(rig,slot,type);
            uint worldId=rig.Robot.LocalizationWorld.ConnectedObjectIdForActiveId(slot)!.Value;
            Assert.Equal(expected,worldId);
            Assert.NotEqual(slot,worldId);
            int mark=rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(false,unchecked((int)slot));
            Assert.Empty(rig.RawSince(mark)); // 0x006399D8: no ObjectInfo at the radio slot.
            rig.Robot.SetEnableFreeplayLightStates(false,unchecked((int)worldId));
            Assert.NotEmpty(rig.RawSince(mark)); // 0x006399F2: static off for this actual ObjectID.
            mark=rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(false,unchecked((int)worldId));
            Assert.Empty(rig.RawSince(mark)); // 0x006399DC..0x006399E0: already in requested state.
        }
        finally{Directory.Delete(resources,true);}
    }

    [Theory]
    [InlineData(99u, 0, PoseState.Dirty)]
    [InlineData(100u, 0, PoseState.Known)]
    [InlineData(99u, 300, PoseState.Known)]
    public void MarkerFrameCollisionUsesLastImageAgeAndNativeRobotFootprint(
        uint lastObserved, int cubeX, PoseState expected)
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        var owner = rig.Engine.Robot!;
        var world = rig.Robot.LocalizationWorld;
        world.LastImageTimestamp = () => 100;
        using var pose = new Pose3d(Rotation3d.Identity, new Vec3(cubeX, 0, 22),
            parent: owner.GetNativeOrigin(owner.CurrentOriginId));
        var cube = new ObservableObject(ObjectType.Block_LIGHTCUBE1, CubeGeometry.MarkersFor(ObjectType.Block_LIGHTCUBE1))
        {
            ObjectId = 7, OriginId = owner.CurrentOriginId, Pose = pose,
            PoseState = PoseState.Known, LastObservedTimestamp = lastObserved
        };
        world.AddLocatedObject(cube);
        // A moving frame skips unobserved-object handling. The collision predicate has its own gates.
        var frame = new VisionPoseData(101, owner.MainPose, 0, 0, true, false);
        var camera = new CameraModel(CameraCalibration.Nominal(), frame.CameraPose);
        world.UpdateObservedMarkers(Array.Empty<ObservedMarker>(), camera, 101, frame);
        Assert.Equal(expected, cube.PoseState);
    }

    // B-M3M4-6: world _gate must be released before the configuration subscriber takes _updateGate.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void B6_MovementPoseSubscriberAllowsConcurrentConfigurationBuild(bool moving)
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced(); rig.State(); ConnectCube(rig);
        var world = vision.World;
        uint id = world.ConnectedObjectIdForActiveId(0)!.Value;
        var located = new ObservableObject(id, ObjectType.Block_LIGHTCUBE1, CubeGeometry.MarkersFor(ObjectType.Block_LIGHTCUBE1))
        { Pose = Pose3d.Identity, PoseState = PoseState.Known, OriginId = world.CurrentOriginId };
        world.AddLocatedObject(located); world.SetLocalizedTo(located);
        var configs = new BlockConfigurationManager(world, () => 0);
        var updateGate = typeof(BlockConfigurationManager).GetField("_updateGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(configs)!;
        using var held = new ManualResetEventSlim(); using var buildNow = new ManualResetEventSlim();
        var build = Task.Run(() => {
            lock (updateGate) { held.Set(); if (buildNow.Wait(TimeSpan.FromSeconds(5))) configs.Update(); }
        });
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        bool completedInSubscriber = false; var changes = new List<(PoseState, PoseState)>();
        world.PoseStateChanged += (_, before, after) => {
            changes.Add((before, after)); buildNow.Set();
            // This thread now needs _updateGate; its holder is running BuildLocked and needs world._gate.
            completedInSubscriber = build.Wait(TimeSpan.FromSeconds(2));
            if (completedInSubscriber) configs.Update();
        };
        rig.Data(moving ? new ObjectMoved { ObjectID = 0 } : new ObjectStoppedMoving { ObjectID = 0 }); rig.Tick();
        buildNow.Set(); Assert.True(build.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(completedInSubscriber);
        Assert.Equal(new[] { (PoseState.Known, PoseState.Dirty) }, changes);
        Assert.Equal(moving, located.IsMoving); Assert.Null(world.LocalizedToObjectId);
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B6_LightAndCubeLogsAllowCrossThreadComponentReentry()
    {
        string res = CubeLightResources();
        try
        {
            using var rig = new Rig(res); rig.ToSynced(); rig.State();
            var reached = new List<bool>(); bool movedReentered = false, tapReentered = false;
            rig.Engine.LogEntry += e => {
                if (e.Name?.StartsWith("CubeLightComponent.") == true)
                    reached.Add(Task.Run(() => rig.Robot.Lights.Cubes.Update()).Wait(TimeSpan.FromSeconds(2)));
                if (e.Name?.StartsWith("Robot.ActiveObjectMoved.") == true)
                {
                    movedReentered = true;
                    reached.Add(Task.Run(() => rig.Robot.Cubes.ByObjectId(0)).Wait(TimeSpan.FromSeconds(2)));
                }
                // The unknown-tap warning is the engine's sWarningF 0x00630CA6 (inventory .scratch/cube-tap-localization-guards-census.md A "Identity"),
                // which replaced the stack-only "tap from unknown object" line.
                if (e.Name == "BlockTapFilterComponent.HandleActiveObjectTapped.UnknownActiveID")
                {
                    tapReentered = true;
                    reached.Add(Task.Run(() => rig.Robot.Cubes.ByObjectId(4)).Wait(TimeSpan.FromSeconds(2)));
                }
            };
            // Raw entry, no pre-registration: AddConnectedActiveObject must precede SettingLights.
            Assert.Empty(rig.Robot.VisionModeRecipient!.World.ConnectedObjects);
            int mark = rig.Mark(); ConnectCube(rig);
            Assert.Single(rig.Robot.VisionModeRecipient.World.ConnectedObjects);
            Assert.Contains(rig.SentSince(mark), m => m is CubeLights);
            rig.Data(new ObjectMoved { ObjectID = 0 });
            rig.Data(new ObjectTapped { ObjectID = 4, TapPos = 100, TapNeg = 0 }); rig.Tick();
            Assert.True(movedReentered); Assert.True(tapReentered); Assert.All(reached, Assert.True);
            Assert.DoesNotContain(rig.Log, l => l.Contains("PlayLightAnim requires the real connected"));
        }
        finally { Directory.Delete(res, true); }
    }

    // Manager-checked signed-byte subtract/cmp 0x00630B2E..0x00630B42 and sChanneledInfoF 0x00630B5C.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Theory]
    [InlineData(60, 0, true)] [InlineData(61, 0, false)] [InlineData(-68, -128, true)] [InlineData(-67, -128, false)] [InlineData(50, -100, false)]
    public void B7_TapIgnoredUsesTheSourceKeyChannelAndSignedDifference(sbyte positive, sbyte negative, bool ignored)
    {
        using var rig = new Rig(); rig.ToSynced(); rig.State(); ConnectCube(rig);
        var entries = new List<EngineLogEntry>(); rig.Engine.LogEntry += entries.Add;
        int taps = 0; rig.Robot.Cubes.CubeTapped += _ => taps++;
        rig.Robot.Cubes.SetBlockTapFilterEnabled(false);
        rig.Data(new ObjectTapped { ObjectID = 0, TapPos = positive, TapNeg = negative }); rig.Tick();
        var logs = entries.Where(e => e.Name == "BlockTapFilterComponent.HandleEnableTapFilter.Ignored").ToArray();
        if (ignored)
        {
            var e = Assert.Single(logs); Assert.Equal(EngineLogLevel.Info, e.Level); Assert.Equal("BlockPool", e.Channel);
            Assert.Equal("Tap ignored 60 <= 60", e.Text); Assert.Empty(e.Data); Assert.Equal(0, taps);
        }
        else { Assert.Empty(logs); Assert.Equal(1, taps); }
    }

    // B8: 0x005350AA..0x0053519C; live ProcessMessages -> Sensors.Handle.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Theory]
    [InlineData(2.5f, "3", false)] [InlineData(-2.5f, "-3", false)] [InlineData(1000.5f, "1001", true)]
    public void B8_FallingEventHasRoundfTextUnsignedDurationAndSourceOrder(float intensity, string text, bool needs)
    {
        using var rig = new Rig(); rig.ToSynced(); rig.State();
        var order = new List<string>(); var entries = new List<EngineLogEntry>();
        rig.Robot.Sensors.NeedsActionCompleted += id => { Assert.Equal(17, id); order.Add("needs"); };
        rig.Engine.LogEntry += e => { if (e.Name == "robot.falling_event") { entries.Add(e); order.Add("event"); } };
        rig.Robot.Sensors.FallingStopped += r => { Assert.Equal(1234u, r.DurationMs); order.Add("report"); };
        rig.Data(new FallingStopped { DurationMs = 1234, ImpactIntensity = intensity }); rig.Tick();
        var entry = Assert.Single(entries); Assert.Equal(EngineLogLevel.Event, entry.Level); Assert.Null(entry.Channel);
        Assert.Equal(text, entry.Text); Assert.Equal("1234", Assert.Single(entry.Data).Value); Assert.True(entry.Data.ContainsKey("$data"));
        Assert.Equal(needs ? new[] { "needs", "event", "report" } : new[] { "event", "report" }, order);
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B8_UnlockAllTracksLogsBeforeClearingAndSendingTheTrackIndex()
    {
        using var rig = new Rig(); rig.ToSynced(); rig.State();
        rig.Robot.Motion.LockTracks(1, "A", "A");
        int mark = rig.Mark(); var entries = new List<EngineLogEntry>(); bool lockedAtLog = false;
        rig.Engine.LogEntry += e => { if (e.Name == "MovementComponent.UnlockAllTracks") { entries.Add(e); lockedAtLog = rig.Robot.Motion.AreAnyTracksLocked(1); } };
        rig.Robot.Motion.CompletelyUnlockAllTracks();
        var entry = Assert.Single(entries); Assert.Equal(EngineLogLevel.Info, entry.Level); Assert.Equal("Unnamed", entry.Channel);
        Assert.Equal("Unlocking track HEAD_TRACK", entry.Text); Assert.Empty(entry.Data); Assert.True(lockedAtLog); // EnumToString(1) = 0x00C20053 via 0x007BC26C
        Assert.False(rig.Robot.Motion.AreAnyTracksLocked(1));
        Assert.Equal((byte)0, Assert.Single(rig.SentSince(mark).OfType<EnableAnimTracks>()).Field0);
    }

    // B-M3M4-5 checked Stopped body 0x534924..53494A and the shared Moved body.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Theory]
    [InlineData(false, false)] [InlineData(true, false)] [InlineData(false, true)] [InlineData(true, true)]
    public void B5_MovementDirtiesMatchedLocatedInstanceExceptWhenCarried(bool moving, bool carried)
    {
        using var rig = new Rig(); var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced(); rig.State(); ConnectCube(rig);
        uint id = vision.World.ConnectedObjectIdForActiveId(0)!.Value;
        var located = new ObservableObject(id, ObjectType.Block_LIGHTCUBE1, CubeGeometry.MarkersFor(ObjectType.Block_LIGHTCUBE1))
        { Pose = Pose3d.Identity, PoseState = PoseState.Known, OriginId = vision.World.CurrentOriginId, IsMoving = !moving };
        vision.World.AddLocatedObject(located); vision.World.IsCarryingObject = _ => carried;
        rig.Data(moving ? new ObjectMoved { ObjectID = 0, Timestamp = 44 } : new ObjectStoppedMoving { ObjectID = 0, Timestamp = 44 });
        rig.Tick();
        Assert.Equal(carried ? PoseState.Known : PoseState.Dirty, located.PoseState); Assert.Equal(moving, located.IsMoving);
        Assert.Equal(moving, Assert.Single(vision.World.ConnectedObjects, o => o.ObjectId == id).IsMoving);
        Assert.Contains(rig.Log, l => l.Contains($"ObjectMovedOrStopped: ObjectID: {id} (Active ID 0)"));
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B5_ChargerHookFiltersBothMovementReports()
    {
        using var rig = new Rig(); var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced(); rig.State(); ConnectCube(rig);
        uint id = vision.World.ConnectedObjectIdForActiveId(0)!.Value;
        rig.Robot.Cubes.SetChargerObjectIdFromMountInit(id);
        rig.Data(new ObjectMoved { ObjectID = 0 }); rig.Data(new ObjectStoppedMoving { ObjectID = 0 });
        rig.Tick();
        Assert.Contains("info: [Unnamed] Robot.ActiveObjectMoved.Charger: Charger sending garbage move messages", rig.Log);
        Assert.Contains("info: [Unnamed] Robot.ActiveObjectStopped.Charger: Charger sending garbage move messages", rig.Log);
        Assert.False(rig.Robot.Cubes.ByObjectId(0)!.Moving);
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B5_NoWorldIdSkipsMovementAndLightPlayWithVisibleMissing()
    {
        string res = CubeLightResources();
        try {
            using var rig = new Rig(res, attachWorld: false); rig.ToSynced(); rig.State(); ConnectCube(rig);
            rig.Data(new ObjectMoved { ObjectID = 0 });
            rig.Tick();
            Assert.False(rig.Robot.Cubes.ByObjectId(0)!.Moving);
            // Historical name retained for manifest references: no attached vision recipient is not no world.
            // Lights resolve the lifetime-owned BlockWorld; movement's separate M11 join remains missing.
            int mark=rig.Mark();
            Assert.True(rig.Robot.Lights.Cubes.PlayLightAnim(ObjectType.Block_LIGHTCUBE1, "WakeUp", CubeLightComponent.StateLayer));
            Assert.Single(rig.SentSince(mark).OfType<CubeLights>());
            Assert.Contains(rig.Log, l => l.Contains("MISSING: M4-009 / M11-004"));
        } finally { Directory.Delete(res, true); }
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B5_CliffRestoreLogsThenSendsThenClearsWithoutHoldingSensorLock()
    {
        using var rig = new Rig(); rig.ToSynced(); var sensor = rig.Robot.Sensors;
        sensor.SendCliffDetectThresholdToRobot(50);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var samples = (Queue<ushort>)typeof(CozmoSensors).GetField("_cliffSamples", flags)!.GetValue(sensor)!; samples.Enqueue(500);
        bool callback = false, lockReleased = false; int beforeSamples = -1, beforeSends = -1; int mark = rig.Mark();
        rig.Engine.LogEntry += e => {
            if (e.Name != "CliffSensorComponent.ClearCliffRunningStats.RestoringCliffDetectThreshold") return;
            callback = true; beforeSamples = samples.Count; beforeSends = rig.SentSince(mark).OfType<SetCliffDetectThreshold>().Count();
            lockReleased = Task.Run(() => sensor.CliffDetectThreshold).Wait(TimeSpan.FromSeconds(2));
        };
        sensor.ClearCliffRunningStats(); Assert.True(callback); Assert.Empty(samples);
        Assert.Equal(1, beforeSamples); Assert.Equal(0, beforeSends); Assert.True(lockReleased);
        Assert.Equal((ushort)400, Assert.Single(rig.SentSince(mark).OfType<SetCliffDetectThreshold>()).Field0);
    }

    // Opus M4-001: literal strings BEA11C/BEA169; getDegrees f32 0084CD40.
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void B5_LightNullActiveObjectClearsTimerAndUpdateCannotAdvancePendingPush()
    {
        string res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            var world = rig.Robot.VisionModeRecipient!.World;
            int id = world.AddConnectedActiveObject(0, 0x1000, ObjectType.Block_LIGHTCUBE1);
            var lights = rig.Robot.Lights.Cubes;
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            bool pendingSeen = false;Task? deferredUpdate=null;object? observedIndex = null;
            object Top()
            {
                var infos = (System.Collections.IDictionary)typeof(CubeLightComponent).GetField("_infos", flags)!.GetValue(lights)!;
                var info = infos[ObjectType.Block_LIGHTCUBE1]!;
                var layers = (Array)info.GetType().GetField("Layers", flags)!.GetValue(info)!;
                var stack = (System.Collections.IList)layers.GetValue(CubeLightComponent.StateLayer)!;
                return stack[stack.Count - 1]!;
            }
            rig.Engine.LogEntry += e =>
            {
                // Use the actual BlockWorld owner: a world-only connection is now correctly found by SetObjectLights.
                // Remove it after the play gate copied its ID, before the selected-object lookup.
                if(e.Name=="CubeLightComponent.PlayLightAnim.SettingLights"){world.RemoveConnectedActiveObject(0);return;}
                if (e.Name != "CubeLightController.SetObjectLights.NullActiveObject") return;
                var top = Top(); pendingSeen = (bool)top.GetType().GetField("PendingSend", flags)!.GetValue(top)!;
                // Source-log delivery now follows frame release. A real concurrent Update can finish here
                // while the initial push is still PendingSend; read its index after that Update completes.
                deferredUpdate=Task.Run(() => {lights.Update();observedIndex=top.GetType().GetField("Index",flags)!.GetValue(top);});
                Assert.True(deferredUpdate.Wait(TimeSpan.FromSeconds(2)));
            };
            lights.OnObjectConnectionState(new ObjectConnectionStateMessage(unchecked((uint)id), 0, ObjectType.Block_LIGHTCUBE1, 1));
            Assert.True(pendingSeen);
            Assert.NotNull(deferredUpdate);Assert.True(deferredUpdate!.Wait(TimeSpan.FromSeconds(2)));Assert.Equal(0, observedIndex);
            var final = Top(); Assert.Equal(0u, final.GetType().GetField("TimerMs", flags)!.GetValue(final));
            Assert.False((bool)final.GetType().GetField("PendingSend", flags)!.GetValue(final)!);
            Assert.Contains($"info: [CubeLightComponent] CubeLightComponent.PlayLightAnim.SettingLights: Playing trigger WakeUp on layer State for object {id}", rig.Log);
        }
        finally { Directory.Delete(res, true); }
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_001_CheckedClipWarningsUseRescaledDegreesAndInvariantOneDecimal()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            var commaCulture = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            commaCulture.NumberFormat.NumberDecimalSeparator = ",";
            System.Globalization.CultureInfo.CurrentCulture = commaCulture;
            _ = rig.Robot.Motion.SetHeadAngleAsync(-1f);
            Assert.True(rig.Logged("warning: MoveHeadToAngleAction.Constructor.AngleTooLow: Requested head angle (-57.3deg) less than min head angle (-25.0deg). Clipping."));
            _ = rig.Robot.Motion.SetHeadAngleAsync(1f);
            Assert.True(rig.Logged("warning: MoveHeadToAngleAction.Constructor.AngleTooHigh: Requested head angle (57.3deg) more than max head angle (44.5deg). Clipping."));
            _ = rig.Robot.Motion.SetHeadAngleAsync(4f); // rescaled into (-pi,pi]: -2.28318548 => -130.8deg
            Assert.True(rig.Logged("Requested head angle (-130.8deg) less than min head angle (-25.0deg). Clipping."), string.Join("\n", rig.Log));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    // ------------------------------------------------------------------ rig

    internal sealed class FakePort : IEngineTransport
    {
        public readonly List<byte[]> Sent = new();
        public bool TimedOut { get; set; }
        public event Action<ReceiverEvent>? Received;
        public void Start() { }
        public void Connect(IPAddress ip, bool isSimulated) { }
        public void Disconnect(IPEndPoint address) { }
        internal readonly Dictionary<byte[],AnimationScheduler.StartWireObservation> StartContexts=new();
        public void SendData(byte[] clad)
        {
            var context=AnimationScheduler.CurrentStartWireForTest;
            lock (Sent) { Sent.Add(clad); if(context is { } value)StartContexts.Add(clad,value); }
        }
        public void Raise(ReceiverMarker m, IPEndPoint? a, byte[]? d = null) => Received?.Invoke(new ReceiverEvent(m, a, d));
    }

    internal sealed class Rig : IDisposable
    {
        public long NowNs = 1_000_000_000;
        public readonly FakePort Port = new();
        public readonly CozmoRobot Robot;
        public CozmoEngine Engine => Robot.Engine;
        public readonly List<string> Log = new();
        public static readonly IPAddress RobotIp = IPAddress.Parse("172.31.1.1");
        public static readonly IPEndPoint RobotEp = new(RobotIp, 5551);
        private uint _ts = 100;
        internal void ContinueRobotTimestampAfterReplay(uint timestamp) => _ts = timestamp;

        public Rig(string? resources = null, bool attachWorld = true, CozmoEngineOptions? engineOptions = null,
                   Action<CozmoEngine>? engineCreated = null, bool keepNeedsFull = false)
        {
            // The test factory owns an isolated default animation cache until Robot.Dispose; explicit fixture paths are retained.
            // A rig with no files folder of its own writes to a temporary one, never the operator's real folder
            // (2026-12-14: the emulated robot's room files kept appearing beside the real robot's).
            var settings=engineOptions ?? new CozmoEngineOptions { BlockPoolPath = "", ResourcesPath = resources,
                FilesPath = Path.Combine(Path.GetTempPath(), "cozmo-rig-" + Guid.NewGuid().ToString("N")) };
            settings.OmitVisionForTest=!attachWorld; // Explicit world-less unit composition; production always builds it.
            Robot = CozmoRobot.CreateForTest(Port, () => NowNs, settings, engineCreated);
            // Source-behavior fixtures use native needs; host-policy replays explicitly opt into full mode.
            Engine.SetNeedsMode(keepNeedsFull);
            Engine.CaptureSourceLogs(l => { lock (Log) Log.Add(l); });
        }

        public double DefaultTickMs = 60;
        public void Tick() => Tick(DefaultTickMs);
        public void Tick(double ms) { NowNs += (long)(ms * 1_000_000); Engine.Tick(); }
        public void Data(RobotMessage m)
        {
            Port.Raise(ReceiverMarker.Data, RobotEp, m.ToBytes());
        }
        // Real F2 packet ingress; pixels and timestamp are supplied fixture inputs.
        internal void CameraGrayFrame(uint id,uint timestamp,byte[] pixels) => CameraImageFrame(id, timestamp, 1, pixels);

        internal void CameraImageFrame(uint id, uint timestamp, byte encoding, byte[] pixels)
        {
            const int size=1200;int count=(pixels.Length+size-1)/size;
            for(int i=0;i<count;i++)Data(new ImageChunk{ImageId=id,FrameTimestamp=timestamp,ImageEncoding=encoding,ImageResolution=4,
                ImageChunkCount=checked((byte)count),ChunkId=checked((byte)i),Data=pixels.Skip(i*size).Take(size).ToArray()});
            Tick();
        }

        /// <summary>Connected, validated, Success, SyncTimeAck: the robot is time synced (no state yet).</summary>
        public void ToSynced(uint bodyHwVersion=7)
        {
            Engine.ConnectToRobot(RobotIp); Tick();
            Port.Raise(ReceiverMarker.OnConnected, RobotEp); Tick();
            Data(new RobotAvailable { SerialNumberHead = 1, HwVersion = 5 });
            Data(new FirmwareVersion { RobotId = 1, Signature = Encoding.UTF8.GetBytes("{\"version\": 2381, \"time\": 1546972025, \"build\": \"DEVELOPMENT\"}") });
            Tick();
            Data(new ManufacturingID { SerialNumber = 2, BodyHwVersion = bodyHwVersion, BodyColor = 2 });
            Tick();
            Data(new SyncTimeAck());
            Tick();
        }

        /// <summary>Both motors calibrated (M4-004 policy gate), as MotorCalibration reports.</summary>
        public void Calibrate()
        {
            Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true });
            Data(new MotorCalibration { MotorID = MotorID.MOTOR_LIFT, CalibStarted = true });
            Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = false });
            Data(new MotorCalibration { MotorID = MotorID.MOTOR_LIFT, CalibStarted = false });
        }

        public RobotState MakeState(RobotStatusFlag flags = RobotStatusFlag.IsBodyAccMode, uint origin = 1, float x = 0, float y = 0,
                                    float head = 0, float liftAngle = 0, float battery = 4.0f, uint frame = 0) => new()
        {
            Timestamp = _ts += 33, PoseFrameId = frame, PoseOriginId = origin, Pose = new RobotPose { X = x, Y = y },
            HeadAngle = head, LiftAngle = liftAngle, BatteryVoltage = battery, Status = (uint)flags,
            Accel = new AccelData { Z = 9800 }, Gyro = new GyroData(), CliffDataRaw = new ushort[] { 500, 500, 500, 500 },
        };

        /// <summary>One RobotState, then a tick.</summary>
        public void State(RobotStatusFlag flags = RobotStatusFlag.IsBodyAccMode, uint origin = 1, float x = 0, float y = 0,
                          float head = 0, float liftAngle = 0, float battery = 4.0f, double tickMs = 60)
        {
            Data(MakeState(flags, origin, x, y, head, liftAngle, battery));
            Tick(tickMs);
        }

        public int Mark() { lock (Port.Sent) return Port.Sent.Count; }
        public List<byte[]> RawSince(int mark) { lock (Port.Sent) return Port.Sent.Skip(mark).ToList(); }
        public List<RobotMessage> SentSince(int mark) => RawSince(mark).Select(b => RobotMessage.Parse(b)).ToList();
        internal List<(RobotMessage Message,AnimationScheduler.StartWireObservation? Start)> TakeObservedSince(ref int mark) { lock(Port.Sent) { int from=mark;mark=Port.Sent.Count;return Port.Sent.Skip(from).Take(mark-from).Select(b=>(RobotMessage.Parse(b),Port.StartContexts.TryGetValue(b,out var value)?value:(AnimationScheduler.StartWireObservation?)null)).ToList(); } }
        public bool Logged(string part) { lock (Log) return Log.Any(l => l.Contains(part)); }
        public void Dispose() { Robot.Dispose(); }
    }

    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));
    private static byte[] Body(byte[] clad) => clad[1..];

    private static string? ObbResources()
    {
        var env = Environment.GetEnvironmentVariable("COZMO_RESOURCES");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "re-analysis", "obb", "assets", "cozmo_resources");
            if (File.Exists(Path.Combine(c, "config", "engine", "lights", "backpackLights", "backpackLightPatterns.json"))) return c;
        }
        return null;
    }

    /// <summary>
    /// A resources directory holding the WakeUp content exactly as LC3 states it (the trigger map's WakeUp → wakeUp,
    /// CubeAnimationTriggerMap.json:156-157, and cubeLights/wakeUp.json's two patterns), nothing else.
    /// </summary>
    private static string WakeUpResources()
    {
        var root = Path.Combine(Path.GetTempPath(), "m4-cube-lights-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "cubeAnimationGroupMaps"));
        Directory.CreateDirectory(Path.Combine(root, "config", "engine", "lights", "cubeLights"));
        File.WriteAllText(Path.Combine(root, "assets", "cubeAnimationGroupMaps", "CubeAnimationTriggerMap.json"),
            "{ \"Pairs\": [ { \"CladEvent\": \"WakeUp\", \"AnimName\": \"wakeUp\" } ] }");
        File.WriteAllText(Path.Combine(root, "config", "engine", "lights", "cubeLights", "wakeUp.json"), """
            { "wakeUp": [
              { "pattern": { "onColors": [[0,255,0,255],[0,255,0,255],[0,255,0,255],[0,255,0,255]],
                             "offColors": [[0,0,0,255],[0,0,0,255],[0,0,0,255],[0,0,0,255]],
                             "onPeriod_ms": [10,10,10,10], "offPeriod_ms": [380,380,380,380],
                             "transitionOnPeriod_ms": [200,200,200,200], "transitionOffPeriod_ms": [50,50,50,50],
                             "offset": [0,100,200,300], "rotationPeriod_ms": 0 },
                "duration_ms": 1280, "patternDebugName": "wakeUp_spin" },
              { "pattern": { "onColors": [[0,255,0,255],[0,255,0,255],[0,255,0,255],[0,255,0,255]],
                             "offColors": [[0,0,0,255],[0,0,0,255],[0,0,0,255],[0,0,0,255]],
                             "onPeriod_ms": [1000,1000,1000,1000], "offPeriod_ms": [3000,3000,3000,3000],
                             "transitionOnPeriod_ms": [100,100,100,100], "transitionOffPeriod_ms": [1000,1000,1000,1000],
                             "offset": [0,0,0,0], "rotationPeriod_ms": 0 },
                "duration_ms": 5100, "canBeOverridden": false, "patternDebugName": "wakeUp_fadeOut" } ] }
            """);
        return root;
    }

    /// <summary>
    /// A resources directory with one single-pattern animation per default-layer trigger (S1/S2) and the trigger map
    /// that names them, so PickNextAnimForDefaultLayer can be observed by the pattern's debug name.
    /// </summary>
    internal static string CubeLightResources()
    {
        var root = Path.Combine(Path.GetTempPath(), "m4-cube-sleep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "cubeAnimationGroupMaps"));
        Directory.CreateDirectory(Path.Combine(root, "config", "engine", "lights", "cubeLights"));
        File.WriteAllText(Path.Combine(root, "assets", "cubeAnimationGroupMaps", "CubeAnimationTriggerMap.json"),
            """
            { "Pairs": [
              { "CladEvent": "WakeUp", "AnimName": "wakeUp" },
              { "CladEvent": "Sleep", "AnimName": "sleep" },
              { "CladEvent": "SleepNoFade", "AnimName": "sleepNoFade" },
              { "CladEvent": "Connected", "AnimName": "connected" },
              { "CladEvent": "Carrying", "AnimName": "carrying" },
              { "CladEvent": "Visible", "AnimName": "visible" } ] }
            """);
        static string Anim(string name, string debug) => $$"""
              "{{name}}": [
                { "pattern": { "onColors": [[0,255,0,255],[0,255,0,255],[0,255,0,255],[0,255,0,255]],
                               "offColors": [[0,0,0,255],[0,0,0,255],[0,0,0,255],[0,0,0,255]],
                               "onPeriod_ms": [10,10,10,10], "offPeriod_ms": [10,10,10,10],
                               "transitionOnPeriod_ms": [0,0,0,0], "transitionOffPeriod_ms": [0,0,0,0],
                               "offset": [0,0,0,0], "rotationPeriod_ms": 0 },
                  "duration_ms": 100, "patternDebugName": "{{debug}}" }
              ]
            """;
        foreach (var (name, debug) in new[] { ("wakeUp", "wakeUp"), ("sleep", "sleep"), ("sleepNoFade", "sleepNoFade"),
            ("connected", "connected"), ("carrying", "carrying"), ("visible", "visible") })
            File.WriteAllText(Path.Combine(root, "config", "engine", "lights", "cubeLights", name + ".json"), "{" + Anim(name, debug) + "}");
        return root;
    }

    // ------------------------------------------------------------------ M4-020, M1-041

    /// <summary>
    /// M4-020 SC4f/SC4g: off a ramp, a state whose origin id is not in the pose-origin list gets the warning "Received
    /// RobotState with originID" and its later steps are skipped (0x00512C3E..0x00512C4A, 0x00512EC4..0x00512F12); the
    /// list starts with origin 1 from the constructor's Delocalize and 0 is never in it. C3: the first full state
    /// (+0x34E) is marked right after the time-sync gate, before the origin check (0x0051293C..0x00512948), so a
    /// rejected state marks it too.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_020_SC4f_SC4g_AStateWithAnUnknownOriginIsDroppedWithAWarning()
    {
        using var rig = new Rig();
        rig.ToSynced();
        Assert.Equal(new uint[] { 1 }, rig.Engine.Robot!.PoseOriginIds);
        Assert.False(rig.Engine.Robot.FirstFullStateHandled);
        var s0 = rig.MakeState(origin: 0);
        rig.Data(s0); rig.Tick();
        Assert.True(rig.Engine.Robot.FirstFullStateHandled);
        Assert.Null(rig.Engine.Robot.AcceptedState);                    // s0 was rejected at the origin check
        // 0x005132C8 key, 0xBE686C "Received RobotState with originID=%u, only %zu pose origins available" (the list holds origin 1)
        Assert.True(rig.Logged("warning: Robot.UpdateFullRobotState.BadOriginID: Received RobotState with originID=0, only 1 pose origins available"));
        var s2 = rig.MakeState(origin: 2);
        rig.Data(s2); rig.Tick();
        Assert.Null(rig.Engine.Robot.AcceptedState);                    // s2 was rejected at the origin check
        var s1 = rig.MakeState(origin: 1);
        rig.Data(s1); rig.Tick();
        Assert.Equal(s1.Timestamp, rig.Engine.Robot.AcceptedState?.Timestamp);
    }

    /// <summary>
    /// M4-020, M1 CD18 (MD5): SendSyncTime sends SyncTime, InitController, ImageRequest and then AbsoluteLocalizationUpdate
    /// {timestamp 0, frameId robot+0x2B0 = 0, originId the current origin = 1, identity pose 0, 0, 0}
    /// (0x0051526E..0x005153AE, 0x00512734..0x005127B6; SC4e, SC4g, SC4h); +0x520 is stamped once it is sent.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_020_CD18_SyncTimeSendsAbsoluteLocalizationUpdateAfterImageRequest()
    {
        using var rig = new Rig();
        rig.Engine.ConnectToRobot(Rig.RobotIp); rig.Tick();
        rig.Port.Raise(ReceiverMarker.OnConnected, Rig.RobotEp); rig.Tick();
        rig.Data(new RobotAvailable());
        rig.Data(new FirmwareVersion { RobotId = 1, Signature = Encoding.UTF8.GetBytes("{\"version\": 2381, \"time\": 1}") });
        rig.Tick();
        int mark = rig.Mark();
        rig.Data(new ManufacturingID { SerialNumber = 2, BodyColor = 2 });
        rig.Tick();
        var ids = rig.RawSince(mark).Select(b => (RobotMessageId)b[0]).ToList();
        int img = ids.IndexOf(RobotMessageId.ImageRequest), abs = ids.IndexOf(RobotMessageId.AbsLocalizationUpdate);
        Assert.True(img >= 0 && abs == img + 1, string.Join(",", ids));
        Assert.Equal(Hex("45 00000000 00000000 01000000 00000000 00000000 00000000"), rig.RawSince(mark)[abs]);
        Assert.True(rig.Engine.Robot!.SyncTimeSentAt > 0);
        Assert.False(rig.Logged("MISSING: AbsoluteLocalizationUpdate"));
    }

    /// <summary>M1-041 CD18: Robot::SyncTime runs RobotStateHistory::Clear before SendSyncTime (0x0051521E..).</summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M1_041_CD18_SyncTimeClearsTheRobotStateHistory()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced();
        rig.State(); rig.State();
        Assert.True(vision.History.Count > 0);
        rig.Engine.Robot!.SyncTime();
        Assert.Equal(0, vision.History.Count);
    }

    /// <summary>
    /// M4-020 / C3: an origin-rejected but synced state still has everything UpdateFullRobotState stores before the
    /// origin check applied - the status bits and the stored state, the RS6 head angle, the lift angle, the moving flags
    /// (MovementComponent::Update), the SC2 cliff data - and Robot::Update's components run (the backpack lights); only
    /// the later steps are skipped: the history and the cliff threshold schedule. The one SetCliffDetectThreshold {50}
    /// is SetOnCharger's (C8, before the origin check), not the schedule's.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_020_C3_AnOriginRejectedStateStillAppliesThePartBeforeTheOriginCheck()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced();
        rig.Calibrate();
        int mark = rig.Mark();
        var st = rig.MakeState(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsOnCharger | RobotStatusFlag.CliffDetected,
                               origin: 0, head: 0.3f, liftAngle: 0.6f);
        st.CliffDataRaw = new ushort[] { 7, 8, 9, 10 };
        rig.Data(st); rig.Tick();
        Assert.Equal(st.Timestamp, rig.Robot.State.Latest?.Timestamp);
        Assert.True(rig.Robot.Sensors.OnCharger);
        Assert.Equal(0.3f, rig.Robot.Motion.HeadAngleRad);
        Assert.True(rig.Robot.Motion.HeadMoving && rig.Robot.Motion.LiftMoving);   // HEAD_IN_POS and LIFT_IN_POS clear
        Assert.Equal(new ushort[] { 7, 8, 9, 10 }, rig.Robot.Sensors.CliffDataRawStored);
        Assert.True(rig.Robot.Sensors.CliffDetectedStored);
        Assert.Equal(2, rig.Robot.Lights.Body.ChargingState);                     // on the charger, not charging
        Assert.Contains(rig.RawSince(mark), b => b[0] == 0x03);                   // Robot::Update ran the body lights
        Assert.Equal(0, vision.History.Count);
        var thresholds = rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        Assert.Equal(Hex("3200"), Body(Assert.Single(thresholds)));
        Assert.True(rig.Robot.Sensors.OnChargerPlatform);
    }

    // ------------------------------------------------------------------ M4-022

    /// <summary>
    /// M4-022 SC10 / M1 CD25 / M2 App. B: a synced state without IS_BODY_ACC_MODE counts (+0x34D), and at 16 the engine
    /// sends SetBodyRadioMode {0x01, 0x00} and restarts the count; a state with the bit does not reset it. The count is
    /// before the origin check (0x00512AD0..0x00512B52), so a dropped state counts too.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_022_SC10_SetBodyRadioModeAfter16StatesWithoutTheBit()
    {
        using var rig = new Rig();
        rig.ToSynced();
        int mark = rig.Mark();
        for (int i = 0; i < 8; i++) rig.State(flags: 0, origin: 0);
        rig.State(flags: RobotStatusFlag.IsBodyAccMode);
        for (int i = 0; i < 7; i++) rig.State(flags: 0);
        Assert.DoesNotContain(rig.RawSince(mark), b => b[0] == (byte)RobotMessageId.SetBodyRadioMode);
        rig.State(flags: 0);                                         // the 16th without the bit
        var radio = rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetBodyRadioMode).ToList();
        Assert.Equal(Hex("01 00"), Body(Assert.Single(radio)));
        for (int i = 0; i < 15; i++) rig.State(flags: 0);
        Assert.Single(rig.RawSince(mark), b => b[0] == (byte)RobotMessageId.SetBodyRadioMode);
    }

    // ------------------------------------------------------------------ M4-019, M4-008

    /// <summary>
    /// M4-019 SC1, SC5, SC6: the cliff component starts enabled with a threshold cache of 400 and raw values 0xFFFF; the
    /// game EnableCliffSensor only stores +4; with the sensor disabled a CliffEvent with flags ≠ 0 is dropped with no
    /// broadcast, and one with flags 0 still goes out.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC1_SC5_SC6_CliffDefaultsAndTheDisabledDrop()
    {
        using var rig = new Rig();
        var s = rig.Robot.Sensors;
        Assert.True(s.CliffSensorEnabled);
        Assert.Equal(400, s.CliffDetectThreshold);
        Assert.Equal(new ushort[] { 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF }, s.CliffDataRawStored);
        rig.ToSynced();
        var seen = new List<CliffReport>();
        s.CliffDetected += seen.Add;
        int mark = rig.Mark();
        s.SetCliffSensorEnabled(false);
        Assert.Empty(rig.RawSince(mark));
        rig.Data(new CliffEvent { Timestamp = 5, DetectedFlags = 1 }); rig.Tick();
        Assert.Empty(seen);
        rig.Data(new CliffEvent { Timestamp = 6, DetectedFlags = 0 }); rig.Tick();
        Assert.Single(seen);
        s.SetCliffSensorEnabled(true);
        rig.Data(new CliffEvent { Timestamp = 7, DetectedFlags = 2 }); rig.Tick();
        Assert.Equal(2, seen.Count);
        Assert.True(s.CliffDetectedByEvent);
    }

    /// <summary>
    /// M4-008 SC2 / U1..U4: UpdateRobotData runs after the +0x29 time-sync gate and before the origin check, so the
    /// raw values (+0xE), CLIFF_DETECTED (+6) and the timestamp (+8) are stored for every time-synced state, including
    /// one the origin check later drops (origin 0 is never in the pose-origin list, SC4g).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_008_SC2_TheCliffDataOfAHandledStateIsStored()
    {
        using var rig = new Rig();
        rig.ToSynced();
        var st = rig.MakeState(RobotStatusFlag.CliffDetected, origin: 0);   // rejected at the origin check
        st.CliffDataRaw = new ushort[] { 11, 22, 33, 44 };
        rig.Data(st); rig.Tick();
        Assert.Null(rig.Engine.Robot!.AcceptedState);                       // the state was dropped at the origin check
        Assert.Equal(new ushort[] { 11, 22, 33, 44 }, rig.Robot.Sensors.CliffDataRawStored);
        Assert.True(rig.Robot.Sensors.CliffDetectedStored);
        Assert.Equal(st.Timestamp, rig.Robot.Sensors.CliffDataTimestamp);
    }

    /// <summary>
    /// M4-019 SC7: PotentialCliff off the charger platform, not in drone or SDK mode: StopAllMotors (0x3B) and
    /// EnableStopOnCliff {0} (0x0053582C..0x00535998).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC7_PotentialCliffStopsAllMotorsAndDisablesStopOnCliff()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        int mark = rig.Mark();
        rig.Data(new PotentialCliff()); rig.Tick();
        var ids = rig.RawSince(mark).Select(b => b[0]).Where(b => b is 0x3B or (byte)RobotMessageId.EnableStopOnCliff).ToList();
        Assert.Equal(new byte[] { 0x3B, (byte)RobotMessageId.EnableStopOnCliff }, ids);
        Assert.Equal(Hex("00"), Body(rig.RawSince(mark).First(b => b[0] == (byte)RobotMessageId.EnableStopOnCliff)));
    }

    /// <summary>
    /// M11-044 / M11-053 (0x00512B88..0x00512BA6, 0x00512FB4): a state that triggers Delocalize (a treads commit involving OnTreads) jumps over 0x00512D7A..0x00512EA6, so it sends no
    /// SetCliffDetectThreshold (0x00512DA2, 0x00512EA0); the next ordinary state does send the first {50}.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M11_044_ADelocalizingStateSendsNoCliffThresholdAndTheNextOrdinaryOneDoes()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        int mark = rig.Mark();
        List<byte[]> Thresholds() => rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        rig.State(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsPickedUp);          // OnTreads -> InAir: r7 = 1
        Assert.Equal(OffTreadsState.InAir, rig.Robot.Sensors.OffTreadsState);
        Assert.Empty(Thresholds());
        rig.State(RobotStatusFlag.IsBodyAccMode);                                        // InAir -> OnTreads: r7 = 1
        Assert.Equal(OffTreadsState.OnTreads, rig.Robot.Sensors.OffTreadsState);
        Assert.Empty(Thresholds());
        var ordinary=rig.MakeState(origin:rig.Engine.Robot!.CurrentOriginId,frame:rig.Engine.Robot.PoseFrameId);
        rig.Data(ordinary);rig.Tick(); // no treads commit; native current frame
        Assert.Equal(Hex("3200"), Body(Assert.Single(Thresholds())));
    }

    /// <summary>
    /// M11-044 (0x00512A62..0x00512A94): a commit where neither the old nor the new state is OnTreads (InAir to OnBack) gives r7 = 0: no Delocalize, the history takes the state and
    /// each accepted state reaches the threshold schedule's S1 entry. No {50} send is asserted: the earlier Delocalize's D2 ClearCliffRunningStats resets the cliff variance, so a
    /// threshold send is not guaranteed here.
    /// </summary>
    // reach: production — RobotState dispatch uses actual admission and query results.
    [Fact]
    public void M11_044_ACommitBetweenTwoOffTreadsStatesDoesNotDelocalize()
    {
        using var rig = new Rig();

        rig.ToSynced();
        rig.Calibrate();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal();
        int mark = rig.Mark();
        rig.State(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsPickedUp);          // OnTreads -> InAir (a Delocalize state)
        Assert.Equal(OffTreadsState.InAir, rig.Robot.Sensors.OffTreadsState);
        var o = new ObservableObject(42, ObjectType.Block_LIGHTCUBE1, CubeGeometry.MarkersFor(ObjectType.Block_LIGHTCUBE1));
        vision.World.SetLocalizedTo(o);
        int historyBefore = vision.History.Count;
        float back = (float)OffTreadsClassifier.OnBackCentrePhysicalRad;
        int fed = 0;
        int statsSteps=0;rig.Robot.Sensors.GyroDriftDetect=_=>statsSteps++; // S1 scheduling entry; D2 resets cliff variance, so a threshold send is not guaranteed.
        for (; fed < 200 && rig.Robot.Sensors.OffTreadsState != OffTreadsState.OnBack; fed++)
        {
            var st = rig.MakeState(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsPickedUp,origin:rig.Engine.Robot!.CurrentOriginId);
            st.Pose = new RobotPose { Pitch = back };
            st.PoseFrameId=rig.Engine.Robot!.PoseFrameId;
            rig.Data(st); rig.Tick(60);
            Assert.Equal(42u, vision.World.LocalizedToObjectId);                           // never delocalized on the way, nor at the commit
        }
        Assert.Equal(OffTreadsState.OnBack, rig.Robot.Sensors.OffTreadsState);
        Assert.Equal(historyBefore + fed, vision.History.Count);                            // every one of those states reached the history
        Assert.Equal(fed,statsSteps); // Each accepted non-delocalize state reaches the S1 schedule.
    }

    /// <summary>
    /// M4-019 SC4, SC4e, SC4f: the first accepted state of the current frame (robot+0x2B0 = 0) sends
    /// SetCliffDetectThreshold {50}; after more than 50 mm it sends {400} once. A dropped state reaches neither; SC8:
    /// nothing sends EnableStopOnCliff at connection.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC4_SC8_TheThresholdSchedule()
    {
        using var rig = new Rig();
        int all = rig.Mark();
        rig.ToSynced();
        int mark = rig.Mark();
        rig.State(origin: 0);
        Assert.DoesNotContain(rig.RawSince(mark), b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold);
        List<byte[]> Thresholds() => rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        rig.State(x: 0);
        Assert.Equal(Hex("3200"), Body(Assert.Single(Thresholds())));
        rig.State(x: 30);
        Assert.Single(Thresholds());
        rig.State(x: 60);                                             // 60 mm in all
        Assert.Equal(2, Thresholds().Count);
        Assert.Equal(Hex("9001"), Body(Thresholds()[1]));
        rig.State(x: 200); rig.State(x: 0);
        Assert.Equal(2, Thresholds().Count);
        Assert.Equal(400, rig.Robot.Sensors.CliffDetectThreshold);
        Assert.DoesNotContain(rig.RawSince(all), b => b[0] == (byte)RobotMessageId.EnableStopOnCliff);
    }

    /// <summary>
    /// M4-019 C7 (rows D1..D5): the distance behind the 400 threshold is the XY displacement of the drive centre,
    /// MoveRobotPoseForward(pose, −20 mm) = (x − 20 cosθ, y − 20 sinθ), between the pose before and after each matching
    /// state, counted from the first. A pure turn in place moves the drive centre: turning by π moves it 40 mm.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_C7_TheDistanceIsTheDriveCentreDisplacement()
    {
        var (x, y) = CozmoSensors.MoveRobotPoseForward(10f, 5f, MathF.PI / 2, -20f);
        Assert.Equal(10f, x, 4);
        Assert.Equal(-15f, y, 4);
        using var rig = new Rig();
        rig.ToSynced();
        int mark = rig.Mark();
        List<byte[]> Thresholds() => rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        var st = rig.MakeState(); st.Pose = new RobotPose { X = 0, Y = 0, Angle = 0 };
        rig.Data(st); rig.Tick();
        Assert.Equal(Hex("3200"), Body(Assert.Single(Thresholds())));
        st = rig.MakeState(); st.Pose = new RobotPose { X = 0, Y = 0, Angle = MathF.PI };      // 40 mm of drive centre
        rig.Data(st); rig.Tick();
        Assert.Single(Thresholds());
        st = rig.MakeState(); st.Pose = new RobotPose { X = 11, Y = 0, Angle = MathF.PI };     // 51 mm in all
        rig.Data(st); rig.Tick();
        Assert.Equal(Hex("9001"), Body(Thresholds()[1]));
    }

    /// <summary>
    /// M4-019 C8 (rows P1..P6) and SC7: the first state with IS_ON_CHARGER, the contacts flag being 0, sets the platform
    /// flag (RobotOnChargerPlatformEvent, SetCliffDetectThreshold 50); leaving the contacts does not clear it; a
    /// PotentialCliff on the platform is ignored; a committed off-treads change to anything but OnTreads clears it once
    /// the contacts flag is 0 (400).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_C8_SC7_TheChargerPlatform()
    {
        // reach: unit (explicit world-less composition isolates SC7 contact/InAir writers from the world footprint step).
        using var rig = new Rig(attachWorld:false);
        rig.ToSynced();
        rig.Calibrate();
        var events = new List<bool>();
        rig.Robot.Sensors.OnChargerPlatformChanged += events.Add;
        int mark = rig.Mark();
        List<string> Thresholds() => rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold)
                                        .Select(b => Convert.ToHexString(Body(b))).ToList();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsOnCharger);
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsOnCharger);
        Assert.Equal(new[] { true }, events);
        Assert.True(rig.Robot.Sensors.OnChargerPlatform);
        rig.State();                                                               // off the contacts: still on the platform
        Assert.True(rig.Robot.Sensors.OnChargerPlatform);
        int before = rig.Mark();
        rig.Data(new PotentialCliff()); rig.Tick();
        Assert.DoesNotContain(rig.RawSince(before), b => b[0] is 0x3B or (byte)RobotMessageId.EnableStopOnCliff);
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsPickedUp);   // committed InAir
        Assert.Equal(OffTreadsState.InAir, rig.Robot.Sensors.OffTreadsState);
        Assert.False(rig.Robot.Sensors.OnChargerPlatform);
        Assert.Equal(new[] { true, false }, events);
        Assert.Contains("3200", Thresholds());
        Assert.Equal("9001", Thresholds()[^1]);
    }

    // ------------------------------------------------------------------ M4-001, M4-002, M4-003

    /// <summary>
    /// M4-001 MA9 (2026-09-29 audit): the Radians ctor rescales a commanded angle into (−π, π] first
    /// (0x0084C832 → 0x0084C87C), then MoveHeadToAngleAction clips the rescaled angle against the engine's float
    /// limits, 0xBEDF66F3 min and 0x3F46D3F2 max (0x00547F44/0x00547FC2), with a warning. So 99 rad rescales to
    /// 99 − 16·2π = −1.5310 and clips to the min with AngleTooLow, and −99 rad rescales to +1.5310 and clips to
    /// the max with AngleTooHigh. M4-003 MD1/MA11: the defaults are head 10 rad/s, 20 rad/s², duration 0.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_001_M4_003_MA9_MA11_HeadIsClippedAndCarriesTheAppDefaults()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        // 0.3 rad with HEAD_IN_POS: not in position for either clipped target, so both moves send.
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f);
        int mark = rig.Mark();
        var first = rig.Robot.Motion.SetHeadAngleAsync(99f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();                                                    // M4-003/Q4: NOW is Init'd on the ActionList tick
        var h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(0xBEDF66F3u, BitConverter.SingleToUInt32Bits(h.AngleRad));   // 99 rad → −1.5310 → min, 0xBEDF66F3
        Assert.Equal(10f, h.MaxSpeedRadPerSec);
        Assert.Equal(20f, h.AccelRadPerSec2);
        Assert.Equal(0f, h.DurationSec);
        Assert.True(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooLow"));
        rig.Tick();                                                    // M4-016: the 1 ms timeout fires on the engine clock
        await first;
        mark = rig.Mark();
        var second = rig.Robot.Motion.SetHeadAngleAsync(-99f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(0x3F46D3F2u, BitConverter.SingleToUInt32Bits(h.AngleRad));   // −99 rad → +1.5310 → max, 0x3F46D3F2
        Assert.True(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooHigh"));
        rig.Tick();
        await second;
    }

    /// <summary>
    /// M4-001 (0x0084CD12, 0x0084CC90..0x0084CCD0, IsNear 0x0084CC0A): the clip is <c>operator&lt;</c>/<c>&gt;</c>,
    /// true only when a − b &gt; 0 and not IsNear(a, b, 1e-5 bits 0x3727C5AC). A target within 1e-5 past a limit is
    /// therefore sent unclipped and without a warning; past it, the limit is sent with the warning.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_001_M4_016_TheClipUsesTheOneEpsilonNearTest()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f);
        float min = CozmoMotion.MinHeadAngleRad, max = CozmoMotion.MaxHeadAngleRad;
        int mark = rig.Mark();
        var a = rig.Robot.Motion.SetHeadAngleAsync(min - 1e-6f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        var h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(BitConverter.SingleToUInt32Bits(min - 1e-6f), BitConverter.SingleToUInt32Bits(h.AngleRad));
        Assert.False(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooLow"));
        rig.Tick(); await a;
        mark = rig.Mark();
        var b = rig.Robot.Motion.SetHeadAngleAsync(max + 1e-6f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(BitConverter.SingleToUInt32Bits(max + 1e-6f), BitConverter.SingleToUInt32Bits(h.AngleRad));
        Assert.False(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooHigh"));
        rig.Tick(); await b;
        mark = rig.Mark();
        var c = rig.Robot.Motion.SetHeadAngleAsync(min - 1e-4f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(BitConverter.SingleToUInt32Bits(min), BitConverter.SingleToUInt32Bits(h.AngleRad));
        Assert.True(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooLow"));
        rig.Tick(); await c;
    }

    /// <summary>
    /// M4-001 (0x0084C91E..0x0084C922): the rescale shortcut's <c>vcvt.s32.f32</c>/<c>vcvt.f32.s32</c> round trip
    /// saturates the ceil turn count, so ±inf stays ±inf (not inf − inf = NaN) and a huge finite value keeps its
    /// magnitude; the clip then sends the limit with the warning instead of NaN.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_001_M4_016_InfinityAndHugeAnglesClipInsteadOfSendingNaN()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f);
        float min = CozmoMotion.MinHeadAngleRad, max = CozmoMotion.MaxHeadAngleRad;
        int mark = rig.Mark();
        var a = rig.Robot.Motion.SetHeadAngleAsync(float.PositiveInfinity, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        var h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(BitConverter.SingleToUInt32Bits(max), BitConverter.SingleToUInt32Bits(h.AngleRad));
        Assert.True(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooHigh"));
        rig.Tick(); await a;
        mark = rig.Mark();
        var b = rig.Robot.Motion.SetHeadAngleAsync(float.NegativeInfinity, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(BitConverter.SingleToUInt32Bits(min), BitConverter.SingleToUInt32Bits(h.AngleRad));
        Assert.True(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooLow"));
        rig.Tick(); await b;
        mark = rig.Mark();
        var c = rig.Robot.Motion.SetHeadAngleAsync(1e30f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        rig.Tick();
        h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(BitConverter.SingleToUInt32Bits(max), BitConverter.SingleToUInt32Bits(h.AngleRad));
        Assert.True(rig.Logged("MoveHeadToAngleAction.Constructor.AngleTooHigh"));
        rig.Tick(); await c;
    }

    /// <summary>
    /// M4-001 MA22/MA23 (RS6): robot+0x2FC is the engine float 0xBEDF66F3 (−25°) until the head is calibrated;
    /// then a report below 0xBEFA35DD (−28°) is stored as −25°, above 0x3F543B67 (47.5°) as 44.5°, anything else
    /// as reported.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_001_MA22_RS6_TheHeadAngleIsMinus25UntilCalibratedThenClamped()
    {
        using var rig = new Rig();
        float min = BitConverter.Int32BitsToSingle(unchecked((int)0xBEDF66F3));
        float max = BitConverter.Int32BitsToSingle(unchecked((int)0x3F46D3F2));
        rig.ToSynced();
        rig.State(head: 0.3f);
        Assert.Equal(min, rig.Robot.Motion.HeadAngleRad);
        rig.Calibrate();
        rig.State(head: 0.3f);
        Assert.Equal(0.3f, rig.Robot.Motion.HeadAngleRad);
        rig.State(head: 1.0f);
        Assert.Equal(max, rig.Robot.Motion.HeadAngleRad);
        rig.State(head: -0.47f);
        Assert.Equal(-0.47f, rig.Robot.Motion.HeadAngleRad);
        rig.State(head: -0.6f);
        Assert.Equal(min, rig.Robot.Motion.HeadAngleRad);
        Assert.True(rig.Logged("HeadAngleOOB"));
    }

    /// <summary>
    /// M4-002 MA13/MA14: the presets are 32, 76, 92 and −1; a height in [0, ∞) outside [32, 92] is clamped with a
    /// warning; a negative height goes to whichever of 32 and 92 is nearer the current height; defaults 10/20/0 (MA11).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_002_MA13_MA14_LiftClampAndTheNegativeHeightGoesToTheNearerPreset()
    {
        Assert.Equal((32f, 76f, 92f, -1f), (CozmoMotion.LowDockHeightMm, CozmoMotion.HighDockHeightMm,
                                             CozmoMotion.CarryHeightMm, CozmoMotion.OutOfFovHeightMm));
        using var rig = new Rig();
        rig.ToSynced();
        async Task<float> SentHeight(float ask, float liftAngle)
        {
            rig.State(liftAngle: liftAngle);
            int mark = rig.Mark();
            // M4-003: the action holds the LIFT track lock until it ends; M4-016: the 1 ms timeout is on the engine
            // clock, so tick to end it before the next move.
            var pending = rig.Robot.Motion.SetLiftHeightAsync(ask, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
            rig.Tick();
            var l = Assert.IsType<SetLiftHeight>(rig.SentSince(mark).Single(m => m is SetLiftHeight));
            Assert.Equal((10f, 20f, 0f), (l.MaxSpeedRadPerSec, l.AccelRadPerSec2, l.DurationSec));
            rig.Tick();
            await pending;
            return l.HeightMm;
        }
        // height = 66 sin(angle) + 45 (RS7): angle −0.1 is about 38.4 mm, angle 0.6 about 82.3 mm
        Assert.Equal(32f, await SentHeight(10f, 0.6f));
        Assert.True(rig.Logged("MoveLiftToHeightAction.Init.InvalidHeight"));
        Assert.Equal(92f, await SentHeight(150f, -0.1f));
        Assert.Equal(32f, await SentHeight(-1f, -0.1f));
        Assert.Equal(92f, await SentHeight(-1f, 0.6f));
        // C5 (0x00549104..0x0054913C): 32 only when strictly nearer; at 62 mm, halfway, it is 92
        Assert.Equal(92f, CozmoMotion.NegativeHeightTarget(62f));
        Assert.Equal(32f, CozmoMotion.NegativeHeightTarget(61.99f));
    }

    /// <summary>
    /// M4-002 / M4-016, MoveLiftToHeightAction::Init (0x0054903C..0x005491D2): the clamp, the InvalidHeight warning and the
    /// preset choice happen when the action starts, with the lift height read then; the warning is "%f mm. Clipping to be in
    /// range." (0x00549398) with the requested height; a NaN height is stored by the second clamp as 32.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_002_Init_TheLiftClampWarningAndPresetChoiceRunAtInitWithTheHeightReadThen()
    {
        using var rig = new Rig();
        rig.ToSynced();
        async Task<float> Sent(float ask, float liftAngleAtInit)
        {
            rig.State(liftAngle: 0.6f);                              // 82.3 mm when the action is queued
            int mark = rig.Mark();
            var pending = rig.Robot.Motion.SetLiftHeightAsync(ask, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
            rig.State(liftAngle: liftAngleAtInit);                   // the height Init reads, before the tick that runs Init
            rig.Tick();
            var l = Assert.IsType<SetLiftHeight>(rig.SentSince(mark).Single(m => m is SetLiftHeight));
            rig.Tick();
            await pending;
            return l.HeightMm;
        }
        // negative: the nearer preset to the height at Init (-0.1 rad = 38.4 mm: 32), not at queueing (82.3 mm: 92)
        Assert.Equal(32f, await Sent(-1f, -0.1f));
        Assert.False(rig.Logged("InvalidHeight"));
        // 0x00549398: "%f mm. Clipping to be in range." with the requested height
        Assert.Equal(32f, await Sent(10f, 0.6f));
        Assert.True(rig.Logged("warning: MoveLiftToHeightAction.Init.InvalidHeight: 10.000000 mm. Clipping to be in range."));
        Assert.Equal(92f, await Sent(150.5f, 0.6f));
        Assert.True(rig.Logged("warning: MoveLiftToHeightAction.Init.InvalidHeight: 150.500000 mm. Clipping to be in range."));
        // 0x0054918E..0x005491D2: the second clamp stores NaN as 32 (no warning: the first clamp's compares are unordered)
        int warnings = rig.Log.Count(l => l.Contains("InvalidHeight"));
        Assert.Equal(32f, await Sent(float.NaN, 0.6f));
        Assert.Equal(warnings, rig.Log.Count(l => l.Contains("InvalidHeight")));
        // in range is untouched
        Assert.Equal(60f, await Sent(60f, 0.6f));
    }

    /// <summary>
    /// M4-031: PrintLockState (0x006410D8) displays the owner and the supplied debug label.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_031_PrintLockStateIncludesTheOwnerWithOrWithoutADebugLabel()
    {
        using var rig = new Rig();
        rig.ToSynced();
        var m = rig.Robot.Motion;
        var entries = new List<EngineLogEntry>();
        rig.Engine.LogEntry += entries.Add;
        m.LockTracks(1, "A");
        m.LockTracks(1, "B", "named");
        m.PrintLockState();
        var state = Assert.Single(entries, entry => entry.Name == "MovementComponent.LockState");
        Assert.Contains("[A] named[B]", state.Text);
        m.UnlockTracks(1, "A");
        Assert.True(m.AreAllTracksLockedBy(1, "B"));
    }

    /// <summary>M2-015 (settled by M4 MD1): the MessageExtras defaults are the app's, head 10/20 and lift 10/20, duration 0.</summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M2_015_MD1_TheBuilderDefaultsAreTheAppsValues()
    {
        var h = new SetHeadAngle(0.1f);
        Assert.Equal((10f, 20f, 0f), (h.MaxSpeedRadPerSec, h.AccelRadPerSec2, h.DurationSec));
        var l = new SetLiftHeight(50f);
        Assert.Equal((10f, 20f, 0f), (l.MaxSpeedRadPerSec, l.AccelRadPerSec2, l.DurationSec));
    }

    // ------------------------------------------------------------------ M4-005, M4-016

    /// <summary>
    /// M4-005 MA8: one u8 counter shared by head and lift, 0 at construction and pre-incremented, so the ids run
    /// 1..255, 0, 1.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_005_MA8_ActionIdsRun1To255Then0AndAreShared()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        int mark = rig.Mark();
        for (int i = 0; i < 257; i++)
        {
            // before calibration the head reads −25° and the lift 45 mm, so neither target is in position.
            // M4-003: each move holds its track lock until it ends; M4-016: the 1 ms timeout is on the engine
            // clock, so tick to end it before the next. The counter still advances once per accepted action.
            Task<MotionOutcome> pending;
            if (i % 2 == 0) pending = rig.Robot.Motion.SetHeadAngleAsync(0.3f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
            else pending = rig.Robot.Motion.SetLiftHeightAsync(80f, timeout: TimeSpan.FromMilliseconds(1), requireCalibration: false);
            rig.Tick();                                     // the ActionList tick sends
            rig.Tick();                                     // the next tick fires the 1 ms timeout
            await pending;
        }
        var ids = rig.SentSince(mark).Select(m => m switch { SetHeadAngle h => (int?)h.ActionId, SetLiftHeight l => l.ActionId, _ => null })
                     .Where(x => x is not null).Select(x => x!.Value).ToList();
        var expected = Enumerable.Range(1, 255).Append(0).Append(1).ToList();
        Assert.Equal(expected, ids);
    }

    /// <summary>
    /// M4-003 (0x00540572..0x0054057C): IActionRunner::Update refuses a move whose required track is already
    /// locked and fails it with the engine result 0x03000019, sending nothing.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_003_MA_ALockedTrackFailsTheHeadMoveWith03000019()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f);
        rig.Robot.Motion.LockTracks(CozmoMotion.HeadTrack, "someone");   // DisableAnimTracks 0x9D {1}, before the mark
        int mark = rig.Mark();
        var r = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromMilliseconds(50));
        rig.Tick();                                       // L5: the locked required track fails 0x03000019
        Assert.Equal(MotionResult.Failed, (await r).Result);
        Assert.Equal(0x03000019u, (await r).EngineResult);
        Assert.DoesNotContain(rig.SentSince(mark), m => m is SetHeadAngle);
    }

    /// <summary>
    /// M4-003 (lock 0x0054058E, unlock inline in ~IActionRunner 0x0054121E..0x0054122A; 0x005408EC is
    /// IActionRunner::UnlockTracks from the IAction ctor/Reset): a head move that runs takes the HEAD track lock, which sends
    /// DisableAnimTracks 0x9D {1}, before its SetHeadAngle, and releases it at the action's end, which sends
    /// EnableAnimTracks 0x9E {1}. The in-position move takes and releases it too (M4-016 unresolved).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_003_MA_TheHeadMoveLocksThenUnlocksItsTrack()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f);
        int mark = rig.Mark();
        var pending = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();                                       // the ActionList tick takes the lock and sends
        var sent = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        byte setHead = (byte)sent.Id;
        var ids = rig.RawSince(mark).Select(b => b[0]).ToList();
        Assert.True(ids.IndexOf(0x9D) < ids.IndexOf(setHead), "DisableAnimTracks must precede SetHeadAngle");
        Assert.DoesNotContain((byte)0x9E, ids);                       // still locked while the move runs
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.5f);
        var r = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(r.Ok, r.Detail);
        ids = rig.RawSince(mark).Select(b => b[0]).ToList();
        Assert.Equal(1, ids.Count(b => b == 0x9D));
        Assert.Equal(1, ids.Count(b => b == 0x9E));
        Assert.True(ids.IndexOf(0x9D) < ids.IndexOf(setHead));
        Assert.True(ids.IndexOf(setHead) < ids.IndexOf(0x9E), "EnableAnimTracks must follow the completed SetHeadAngle");
        Assert.Equal(0, rig.Robot.Motion.LockedTracks);
    }

    /// <summary>
    /// M4-016 (0x0052B0C2): the IAction timeout slot's default is 30.0 s, used when the caller passes no timeout.
    /// The old 5 s is wrong.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_016_MA17_TheDefaultActionTimeoutIs30Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), CozmoMotion.DefaultActionTimeout);
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_CheckedStartStampUsesFirstUpdateRatherThanTheEnqueueClock()
    {
        // 00540D52..64 stamps +74 on first UpdateInternal. Enqueue while the timer still holds an old tick.
        using var rig = new Rig();
        rig.ToSynced(); rig.Calibrate(); rig.State();
        var move = rig.Robot.Motion.SetHeadAngleAsync(0.5f);
        rig.Tick(31_000); // the first action update: a pre-stamped action would already have timed out.
        Assert.False(move.IsCompleted);
        rig.Tick(29_000);
        Assert.False(move.IsCompleted);
        rig.Tick(1000); // inclusive start+30f comparison at 00540DA2..AA.
        Assert.True(move.IsCompleted);
        var outcome = await move;
        Assert.Equal(MotionResult.Failed, outcome.Result);
        Assert.Equal(0x03000018u, outcome.EngineResult);
    }

    /// <summary>
    /// M4-017 (manager decision, B-M3M4 fix round 1 item 3): the engine's NullVisionSystem branch (0x006527AC..
    /// 0x00652808) is unreachable (VisionComponent ctor 0x00650184..0x00650196 always allocates the VisionSystem), so
    /// with no VisionSystem attached SetHeadlight logs no engine error, does not set _errG, still sends the message,
    /// and the requested mode is applied when a VisionSystem attaches.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_017_NoVisionSystemLogsNoErrorSendsHeadlightAndAppliesTheModeOnAttach()
    {
        using var rig = new Rig();
        rig.ToSynced();
        EngineErrorState.ErrorFlagSet = false;
        int mark = rig.Mark();
        rig.Robot.Lights.SetHeadlight(true);
        Assert.False(rig.Logged("NullVisionSystem"));
        Assert.False(EngineErrorState.ErrorFlagSet);
        Assert.Single(rig.SentSince(mark).OfType<SetHeadlight>());
        var vision = rig.Robot.Vision; vision.Calibration=new CameraCalibration
        { Rows = 16, Columns = 16, FocalLengthX = 20, FocalLengthY = 20, CenterX = 8, CenterY = 8 };
        vision.ModeEnableMask = 1;
        vision.ProcessImage(new GrayImage(16, 16), 1, 100, new VisionPoseData(100, Pose3d.Identity, 0, 0, false, false));
        Assert.Equal(0x4000, vision.ModeEnableMask);               // the held LimitedExposure (mode 14) request applied
    }

    /// <summary>
    /// M4-017 race: SetHeadlight's null-recipient test and enqueue are atomic with the VisionSystem ctor's
    /// set-recipient + take-pending, so a request racing the attach is never lost (it is on the new system's queue
    /// either way, and the mode bit is applied on its first Update).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_017_ARequestRacingTheVisionSystemAttachIsNeverLost()
    {
        using var rig = new Rig();
        rig.ToSynced();
        for (int i = 0; i < 40; i++)
        {
            using var gate = new ManualResetEventSlim();
            var setter = Task.Run(() => { gate.Wait(); rig.Robot.Lights.SetHeadlight(true); });
            gate.Set();
            var vision = rig.Robot.Vision; vision.Calibration=new CameraCalibration
            { Rows = 16, Columns = 16, FocalLengthX = 20, FocalLengthY = 20, CenterX = 8, CenterY = 8 };
            setter.Wait();
            vision.ModeEnableMask = 1;
            vision.ProcessImage(new GrayImage(16, 16), 1, 100, new VisionPoseData(100, Pose3d.Identity, 0, 0, false, false));
            Assert.Equal(0x4000, vision.ModeEnableMask);
        }
    }

    private sealed class TimeoutProbe : ActionRunner
    {
        public float Now;
        public TimeoutProbe() : base(0, 0) { }
        // Explicit test input for native +0x48; a CLR type-name fallback is not recovered engine data.
        protected override string ActionName => "TimeoutProbe";
        protected override float EngineClockSeconds => Now;
        public override uint CheckIfDone() => EngineActionResult.Running;
        public override bool CanInterrupt() => false;
    }

    /// <summary>
    /// M4-016 (0x00540E7C +0x57 test, 0x00540EB6 sWarningF; event "IAction.Update.TimedOut" 0x00540FE0, format
    /// "%s timed out after %.1f seconds." 0x00540FF8, timeout from slot 0x2C): the timeout result 0x03000018 is
    /// followed by the warning (sWarningF, no channel) while the +0x57 flag (default 1, ctor +0x55 = 0x10000 store 0x0053FE18..0x0053FE1C) is set.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_TimeoutLogsTheWarningForHeadAndLift()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State();
        var head = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        rig.Tick(5000);
        Assert.Equal(0x03000018u, (await head).EngineResult);
        Assert.Contains("warning: IAction.Update.TimedOut: MoveHeadTo28.647890Deg timed out after 5.0 seconds.", rig.Log);
        var lift = rig.Robot.Motion.SetLiftHeightAsync(80f);
        rig.Tick();
        rig.Tick(30_000);
        Assert.Equal(0x03000018u, (await lift).EngineResult);
        Assert.Contains("warning: IAction.Update.TimedOut: MoveLiftTo80.000000mm timed out after 30.0 seconds.", rig.Log);
    }

    /// <summary>
    /// M4-016 action names (the runner's +0x48 name string, from the ctor's name argument): head "MoveHeadTo" +
    /// to_string((float)getDegrees) + "Deg" (getDegrees = f32 multiply by 0x42652EE1; to_string of a float is "%f", 6
    /// decimals), lift "MoveLiftTo" + to_string((float)height) + "mm". 0.5 rad -> 28.647890 degrees. The names reach the
    /// base IActionRunner logs; the base texts are the engine's (rule 10): Cancel info "Actions"/"IActionRunner.Cancel"
    /// "Cancelling action %s[%d]"; SetTag while running warning "IActionRunner.SetTag" "Action %s [%d] is running unable to
    /// set tag to %d"; SetTag invalid error "IActionRunner.SetTag.InvalidTag" "Tag [%d] is invalid" then the error flag.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_ActionNamesAndBaseRunnerLogsMatchTheEngineTexts()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State();
        var head = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        // The live runner is on the action list; find its tag from the lift/head Cancel path below by cancelling all.
        rig.Robot.Engine.Robot!.ActionList.Cancel(-1);
        rig.Tick();
        await Task.WhenAny(head, Task.Delay(1000));
        string cancel = rig.Log.Single(l => l.StartsWith("info: [Actions] IActionRunner.Cancel: Cancelling action MoveHeadTo28.647890Deg["));
        Assert.EndsWith("]", cancel);

        var log = new List<string>();
        var a = new TimeoutProbe { Log = log.Add };
        int tag = (int)a.Tag;
        a.Now = 1f; a.Update();                                            // RUNNING
        EngineErrorState.ErrorFlagSet = false;
        Assert.False(a.SetTag(7));
        Assert.Contains($"warning: IActionRunner.SetTag: Action TimeoutProbe [{tag}] is running unable to set tag to 7", log);
        Assert.False(EngineErrorState.ErrorFlagSet);
        var b = new TimeoutProbe { Log = log.Add };
        Assert.False(b.SetTag(0));
        Assert.Contains("error: IActionRunner.SetTag.InvalidTag: Tag [0] is invalid", log);
        Assert.True(EngineErrorState.ErrorFlagSet);                        // sErrorF stores _errG
        EngineErrorState.ErrorFlagSet = false;
        new TimeoutProbe { Log = log.Add }.Cancel();                       // NOT_STARTED: unchanged, no log
        Assert.DoesNotContain(log, l => l.Contains("IActionRunner.Cancel"));
        a.Cancel();
        Assert.Contains($"info: [Actions] IActionRunner.Cancel: Cancelling action TimeoutProbe[{tag}]", log);
        a.Prep(); a.Prep();
        Assert.Contains($"debug: [Actions] IActionRunner.PrepForCompletion.AlreadyPrepped: TimeoutProbe [{tag}]", log);
    }

    /// <summary>M4-016 0x00540E7C: with the +0x57 flag clear, the timeout result is returned with no warning.</summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_016_TimeoutWarningIsSkippedWhenTheFlagIsClear()
    {
        var log = new List<string>();
        var a = new TimeoutProbe { TimeoutWarningEnabled = false, Log = log.Add };
        Assert.True(new TimeoutProbe().TimeoutWarningEnabled);            // the default is 1
        a.Now = 1f; a.Update();                                            // stamps the start, RUNNING
        a.Now = 31f;
        Assert.Equal(0x03000018u, a.Update());
        Assert.DoesNotContain(log, l => l.Contains("TimedOut"));
    }

    /// <summary>
    /// M4-016 eleven-count debug logs (head WaitingForAck 0x00548620, head NotInPosition 0x005487C0, lift
    /// WaitingForAck 0x00549446, lift NotInPosition 0x00549516: each `blo #0xb` then log then reset): the log fires
    /// when the u16 counter reaches 11 and the count restarts, so consecutive logs are exactly 11 CheckIfDone calls
    /// apart. The counters are process-wide (0x01051028/2A head, 0x0105102C/2E lift), so only the spacing between two
    /// logs is asserted.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_016_TheElevenCountLogsFireEveryEleventhCheckIfDone()
    {
        foreach (bool head in new[] { true, false })
        {
            foreach (bool waitingAck in new[] { true, false })
            {
                using var rig = new Rig();
                rig.ToSynced();
                rig.Calibrate();
                var inPos = RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos;
                rig.State(flags: inPos, liftAngle: 0f);
                int mark = rig.Mark();
                var pending = head ? rig.Robot.Motion.SetHeadAngleAsync(0.5f) : rig.Robot.Motion.SetLiftHeightAsync(80f);
                rig.Tick();
                var sent = rig.SentSince(mark).Single(m => m is SetHeadAngle or SetLiftHeight);
                byte id = sent is SetHeadAngle h ? h.ActionId : ((SetLiftHeight)sent).ActionId;
                if (!waitingAck) rig.Data(new MotorActionAck { ActionId = id });
                string name = head ? "MoveHeadToAngleAction" : "MoveLiftToHeightAction";
                string ev = $"debug: {name}.CheckIfDone.{(waitingAck ? "WaitingForAck" : "NotInPosition")}: [";
                int Logs() { lock (rig.Log) return rig.Log.Count(l => l.StartsWith(ev)); }
                int Step()
                {
                    int calls = 0;
                    for (int before = Logs(); Logs() == before && calls < 40; calls++)
                    {
                        if (waitingAck) rig.Tick();
                        else rig.State(flags: inPos, head: 0.1f, liftAngle: 0f);   // stopped, not in position, never moved
                    }
                    return calls;
                }
                Step();                                                     // align on a log (counter reset to 0)
                Assert.Equal(11, Step());                                   // counter 0 -> 11: the log fires on the 11th call
                string line;
                lock (rig.Log) line = rig.Log.Last(l => l.StartsWith(ev));
                if (waitingAck) Assert.EndsWith("] ActionID: " + id, line);
                else if (head) Assert.Contains("] Waiting for head to get in position: 5.7deg vs. 28.6deg(+/-0.0) tol:", line);
                else Assert.EndsWith("] Waiting for lift to get in position: 45.0mm vs. 80.0mm (tol: 5.000000)", line);
                Assert.False(pending.IsCompleted);
            }
        }
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_017_CheckedHeadlightQueuesModeUntilVisionUpdate()
    {
        using var rig = new Rig();
        rig.ToSynced();
        var vision = rig.Robot.Vision; vision.Calibration=new CameraCalibration
        { Rows = 16, Columns = 16, FocalLengthX = 20, FocalLengthY = 20, CenterX = 8, CenterY = 8 };
        var logs = new List<string>();
        vision.Log += logs.Add;
        vision.ModeEnableMask = 1; // Idle; no markers or opaque face recipients involved.
        var image = new GrayImage(16, 16);
        var pd = new VisionPoseData(100, Pose3d.Identity, 0, 0, false, false);
        int mark = rig.Mark();
        rig.Robot.Lights.SetHeadlight(true);
        Assert.Equal(1, vision.ModeEnableMask);
        Assert.Single(rig.SentSince(mark).OfType<SetHeadlight>());
        vision.ProcessImage(image, 1, 100, pd);
        Assert.Equal(0x4000, vision.ModeEnableMask); // clear Idle, set LimitedExposure.
        Assert.Contains("info: VisionSystem.EnablingMode: Adding mode LimitedExposure to current mode Idle.", logs);
        int before = logs.Count(l => l.Contains("VisionSystem.EnablingMode"));
        rig.Robot.Lights.SetHeadlight(true);
        vision.ProcessImage(image, 2, 133, pd);
        Assert.Equal(before, logs.Count(l => l.Contains("VisionSystem.EnablingMode")));
        rig.Robot.Lights.SetHeadlight(false);
        Assert.Equal(0x4000, vision.ModeEnableMask);
        vision.ProcessImage(image, 3, 166, pd);
        Assert.Equal(1, vision.ModeEnableMask); // empty mask becomes Idle.
        Assert.Contains("info: VisionSystem.DisablingMode: Removing mode LimitedExposure from current mode LimitedExposure.", logs);
    }

    /// <summary>
    /// IActionRunner::Interrupt 0x00540250 calls virtual +0x14 and acts only on a 1. MoveLiftToHeightAction's
    /// vtable `_ZTVN4Anki5Cozmo22MoveLiftToHeightActionE` = 0x10219B4 (object vptr 0x10219BC, +0x14 = 0x10219D0)
    /// resolves to 0x0052B0B2 (Thumb 0x0052B0B3): `movs r0,#0; bx lr`, which returns 0. Q14 NOW_AND_RESUME
    /// therefore refuses to interrupt a lift move and falls back to QueueNow (Q15): the running move is
    /// Cancelled and Deleted (0x02000000), not Interrupted (0x03000009), and the incoming move is queued.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_CanInterrupt_A_LiftMoveRefusesQ14InterruptionAndFallsBackToQueueNow()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.LiftInPos, liftAngle: 0f);
        int mark = rig.Mark();

        var first = rig.Robot.Motion.SetLiftHeightAsync(60f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();                                            // first is current, RUNNING (nothing acks it)

        var second = rig.Robot.Motion.SetLiftHeightAsync(90f, position: QueueActionPosition.NowAndResume,
                                                         timeout: TimeSpan.FromSeconds(5));
        rig.Tick();                                            // Q15: Cancel+Delete first, then promote second

        var firstOutcome = await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MotionResult.Failed, firstOutcome.Result);
        Assert.Equal(0x02000000u, firstOutcome.EngineResult);   // CANCELLED, not INTERRUPTED 0x03000009
        Assert.Contains(rig.SentSince(mark).OfType<SetLiftHeight>(), m => m.HeightMm == 90f);
    }

    /// <summary>
    /// M4-016 MA15: nothing is sent when the head is within tolerance + 1e-5 of the target (the game tolerance
    /// 0.0349066, at least 2°), nor when the lift is within 5 mm and not moving (MC+0xB = !LIFT_IN_POS); the move
    /// then succeeds.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_MA15_NothingIsSentWhenAlreadyInPosition()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos, head: 0.3f, liftAngle: 0f);
        int mark = rig.Mark();
        var r = rig.Robot.Motion.SetHeadAngleAsync(0.3f + 0.034f);
        rig.Tick();                                                              // NOW: Init sees in-position and sends nothing
        var ro = await r;
        Assert.True(ro.Ok, ro.Detail);
        var l = rig.Robot.Motion.SetLiftHeightAsync(48f);                        // 45 mm now
        rig.Tick();
        var lo = await l;
        Assert.True(lo.Ok, lo.Detail);
        Assert.DoesNotContain(rig.SentSince(mark), m => m is SetHeadAngle or SetLiftHeight);
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f, liftAngle: 0f);   // the lift is moving
        _ = rig.Robot.Motion.SetLiftHeightAsync(48f, timeout: TimeSpan.FromMilliseconds(1));
        rig.Tick();
        Assert.Contains(rig.SentSince(mark), m => m is SetLiftHeight);
    }

    /// <summary>
    /// M4-016 MA16/MA17: the ack counts only for the sent action's id; after it, the move succeeds once the head is in
    /// position and not moving (HEAD_IN_POS set). A state in position before the ack does not complete it.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_MA16_MA17_CompletionIsTheAckThenInPositionAndStopped()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos);
        int mark = rig.Mark();
        var pending = rig.Robot.Motion.SetHeadAngleAsync(0.3f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        var sent = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.3f);
        Assert.False(pending.IsCompleted);                               // no ack yet
        rig.Data(new MotorActionAck { ActionId = (byte)(sent.ActionId + 1) }); rig.Tick();
        Assert.False(pending.IsCompleted);                               // another id
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        var r = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(r.Ok, r.Detail);
    }

    /// <summary>M4-016 MA17: after the ack, a head that moved and then stopped out of position fails with 0x04000004.</summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_MA17_StoppingOutOfPositionIsStoppedMakingProgress()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos);
        int mark = rig.Mark();
        var pending = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        var sent = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode, head: 0.1f);                              // moving
        Assert.False(pending.IsCompleted);
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.1f);  // stopped short
        var r = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MotionResult.Failed, r.Result);
        Assert.Equal(0x04000004u, r.EngineResult);
        Assert.Contains(rig.Log, l => l.StartsWith("warning: MoveHeadToAngleAction.CheckIfDone.StoppedMakingProgress: [")
            && l.EndsWith("] giving up since we stopped moving"));
    }

    /// <summary>
    /// M4-016 C1 (0x005485E4..0x005485F4, 0x0054872E..0x00548734, 0x00548738..0x005488AC): the head's in-position is
    /// latched, so a head that reached the target while still moving and then stopped out of tolerance succeeds;
    /// StoppedMakingProgress needs not in position, not moving and having moved.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_C1_TheHeadInPositionIsLatched()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos);
        int mark = rig.Mark();
        var pending = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        var sent = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode, head: 0.5f);                               // at the target, moving
        Assert.False(pending.IsCompleted);
        Assert.Contains(rig.Log, l => l.StartsWith("info: MoveHeadToAngleAction.CheckIfDone.HeadMovingInPosition: [")
            && l.EndsWith("Head considered in position at 28.6deg but still moving at 28.6deg"));
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.4f);   // stopped outside 2 deg
        var r = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(r.Ok, r.Detail);
    }

    /// <summary>
    /// M4-016 R1/C1 (0x005485D8..0x005485E2 before the latch at 0x005485E4..0x005485F4): while the command is sent and not
    /// acked, CheckIfDone returns Running before it touches the latch, so a head passing through the target before the
    /// ack does not latch; after the ack, moving and then stopping short is StoppedMakingProgress.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_R1_PassingTheTargetBeforeTheAckDoesNotLatch()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos);
        int mark = rig.Mark();
        var pending = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        var sent = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        rig.State(flags: RobotStatusFlag.IsBodyAccMode, head: 0.5f);                               // at the target, before the ack
        rig.State(flags: RobotStatusFlag.IsBodyAccMode, head: 0.2f);                               // and past it, still before the ack
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode, head: 0.1f);                               // moving
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, head: 0.1f);   // stopped short
        var r = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MotionResult.Failed, r.Result);
        Assert.Equal(0x04000004u, r.EngineResult);
    }

    /// <summary>
    /// M4-016 C6 (rows L1..L6, 0x0054904C..0x0054932C, 0x005493F6..0x00549508): the lift waits for its ack (an in-position
    /// state before it does not complete it); after the ack it succeeds once in position and not moving (LIFT_IN_POS set,
    /// MC+0xB == 0); moving and then stopping out of position after having moved is 0x04000004.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_016_C6_TheLiftCompletion()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        var inPos = RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos;
        rig.State(flags: inPos, liftAngle: 0f);                                  // 45 mm
        int mark = rig.Mark();
        var ok = rig.Robot.Motion.SetLiftHeightAsync(80f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        var sent = Assert.IsType<SetLiftHeight>(rig.SentSince(mark).Single(m => m is SetLiftHeight));
        float at80 = MathF.Asin((80f - 45f) / 66f);
        rig.State(flags: inPos, liftAngle: at80);
        Assert.False(ok.IsCompleted);                                              // sent, not acked: Running
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        Assert.True((await ok.WaitAsync(TimeSpan.FromSeconds(2))).Ok);

        mark = rig.Mark();
        var fail = rig.Robot.Motion.SetLiftHeightAsync(40f, timeout: TimeSpan.FromSeconds(5));
        rig.Tick();
        sent = Assert.IsType<SetLiftHeight>(rig.SentSince(mark).Single(m => m is SetLiftHeight));
        rig.Data(new MotorActionAck { ActionId = sent.ActionId }); rig.Tick();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.HeadInPos, liftAngle: 0.3f);   // moving
        Assert.False(fail.IsCompleted);
        rig.State(flags: inPos, liftAngle: 0.3f);                                                     // stopped at 64 mm
        var r = await fail.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MotionResult.Failed, r.Result);
        Assert.Equal(0x04000004u, r.EngineResult);
    }

    // ------------------------------------------------------------------ M4-007, M4-014, M4-015

    /// <summary>
    /// Queue item Q3 / M4-007 MA5: EmergencyStop runs StopAllMotors' unlock preamble (EnableAnimTracks for a track
    /// direct drive holds) before its StopAllMotors and this stack's extra DriveWheels(0) (the shutdown decision note).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_007_MA5_EmergencyStopUnlocksAHeldTrackFirst()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        _ = rig.Robot.Motion.DriveWheelsAsync(20f, 20f, confirmWithin: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        int mark = rig.Mark();
        rig.Robot.EmergencyStop();
        Assert.Equal(new[] { "9E04", "3B", Convert.ToHexString(new DriveWheels(0f, 0f, 0f, 0f).ToBytes()) },
                     rig.RawSince(mark).Select(Convert.ToHexString).ToList());
        Assert.Equal(0, rig.Robot.Motion.LockedTracks);
    }

    /// <summary>
    /// M4-014 MA1..MA3: direct drive locks its track while the speed is non-zero, sending DisableAnimTracks 0x9D {mask}
    /// once, and unlocks it at zero with EnableAnimTracks 0x9E {mask}; BODY 4 (speed |l| + |r|), HEAD 1, LIFT 2; the
    /// command itself follows verbatim. |speed| &lt; 1e-5 counts as zero.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_014_MA1_MA2_MA3_DirectDriveLocksAndUnlocksTheTracks()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        var m = rig.Robot.Motion;
        int mark = rig.Mark();
        _ = m.DriveWheelsAsync(10f, -5f, confirmWithin: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        _ = m.DriveWheelsAsync(0f, 0f, confirmWithin: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        m.MoveLift(1f, requireCalibration: false);
        m.MoveLift(2f, requireCalibration: false);
        m.MoveLift(0f, requireCalibration: false);
        m.MoveHead(5e-6f, requireCalibration: false);
        var got = rig.RawSince(mark).Select(b => Convert.ToHexString(b)).ToList();
        Assert.Equal(new[]
        {
            "9D04", "32" + Convert.ToHexString(new DriveWheels(10f, -5f).ToBytes()[1..]),
            "9E04", "32" + Convert.ToHexString(new DriveWheels(0f, 0f).ToBytes()[1..]),
            "9D02", Convert.ToHexString(new MoveLift { SpeedRadPerSec = 1f }.ToBytes()),
            Convert.ToHexString(new MoveLift { SpeedRadPerSec = 2f }.ToBytes()),
            "9E02", Convert.ToHexString(new MoveLift { SpeedRadPerSec = 0f }.ToBytes()),
            Convert.ToHexString(new MoveHead { SpeedRadPerSec = 5e-6f }.ToBytes()),
        }, got);
    }

    /// <summary>
    /// M4-015 MA4 and M4-007 MA5: StopHead/StopLift/StopBody run the unlock preamble for a track direct drive holds, then
    /// send MoveHead{0}, MoveLift{0} or DriveWheels{0,0,0,0}; StopAllMotors runs the preamble for all three, then sends
    /// only StopAllMotors 0x3B (no DriveWheels).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_015_M4_007_MA4_MA5_TheStopsRunTheUnlockPreamble()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        var m = rig.Robot.Motion;
        m.MoveHead(1f, requireCalibration: false);
        int mark = rig.Mark();
        m.StopHead();
        m.StopLift();
        m.StopBody();
        Assert.Equal(new[]
        {
            "9E01", Convert.ToHexString(new MoveHead { SpeedRadPerSec = 0f }.ToBytes()),
            Convert.ToHexString(new MoveLift { SpeedRadPerSec = 0f }.ToBytes()),
            Convert.ToHexString(new DriveWheels(0f, 0f, 0f, 0f).ToBytes()),
        }, rig.RawSince(mark).Select(Convert.ToHexString).ToList());

        m.MoveLift(1f, requireCalibration: false);
        _ = m.DriveWheelsAsync(5f, 5f, confirmWithin: TimeSpan.FromMilliseconds(1), requireCalibration: false);
        mark = rig.Mark();
        m.StopAllMotors();
        var ids = rig.RawSince(mark).Select(b => b[0]).ToList();
        Assert.Equal(0x3B, ids[^1]);
        Assert.DoesNotContain((byte)0x32, ids);
        Assert.Equal(2, ids.Count(b => b == 0x9E));                    // BODY and LIFT unlocked first
        Assert.Equal(0, m.LockedTracks);
    }

    // ------------------------------------------------------------------ M4-017

    /// <summary>
    /// M4-017 LB1/LB2/LB3/LB4h: after the first state, with no source, every Robot::Update sends the Off lights: 0x03
    /// with LEDs 1..3 then 0x11 with LEDs 0 and 4, every LED `00 80 00 80 00 00 00 00 00 00`, then u8 0.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_017_LB1_LB2_LB3_TheOffLightsGoOutEveryTickWhileThereIsNoSource()
    {
        using var rig = new Rig();
        rig.ToSynced();
        int mark = rig.Mark();
        rig.Tick();
        Assert.DoesNotContain(rig.RawSince(mark), b => b[0] == 0x03);    // Robot::Update returns before the first full state
        rig.State();
        rig.Tick(); rig.Tick();
        const string led = "0080008000000000 0000";
        var middle = rig.RawSince(mark).Where(b => b[0] == 0x03).ToList();
        var turn = rig.RawSince(mark).Where(b => b[0] == 0x11).ToList();
        Assert.Equal(3, middle.Count);
        Assert.Equal(3, turn.Count);
        Assert.All(middle, b => Assert.Equal(Hex("03" + led + led + led + "00"), b));
        Assert.All(turn, b => Assert.Equal(Hex("11" + led + led + "00"), b));
        var seq = rig.RawSince(mark).Select(b => b[0]).Where(b => b is 0x03 or 0x11).ToList();
        Assert.Equal(new byte[] { 0x03, 0x11, 0x03, 0x11, 0x03, 0x11 }, seq);
    }

    /// <summary>
    /// M4-017 LB4, LB4c, LB4i, LB5: the charging state machine (on charger with IS_CHARGING → 1, off it with a good
    /// battery → 0 OffCharger, which the engine adds itself) shares one locator at source 2 with SetBackpackLEDs, so a
    /// change of charging state replaces the game's LEDs. Without the shipped JSON "Charging" does not resolve: a warning,
    /// the state still stored, nothing played. After OffCharger is looped the per-tick Off resend stops (LB4h).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_017_LB4_LB4i_LB5_TheChargingStateSharesTheLocatorWithSetBackpack()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsOnCharger | RobotStatusFlag.IsCharging);
        Assert.Equal(1, rig.Robot.Lights.Body.ChargingState);
        Assert.True(rig.Logged("Got null anim for state Charging"));
        rig.Robot.Lights.SetBackpack(LedColor.Red);
        int mark = rig.Mark();
        rig.Tick();
        var red = Assert.Single(rig.RawSince(mark), b => b[0] == 0x03);
        Assert.Equal(new[] { NativeOracleFixtures.Packed(0xFF0000FF), NativeOracleFixtures.Packed(0xFF0000FF), NativeOracleFixtures.Packed(0xFF0000FF) },
                     ((BackpackLightsMiddle)RobotMessage.Parse(red)).Field0.Select(l => l.OnColor));
        rig.Tick();
        Assert.Single(rig.RawSince(mark), b => b[0] == 0x03);            // unchanged: not resent
        mark = rig.Mark();
        rig.State(battery: 4.0f);                                          // off the charger: OffCharger replaces red
        Assert.Equal(0, rig.Robot.Lights.Body.ChargingState);
        var off = Assert.Single(rig.RawSince(mark), b => b[0] == 0x03);
        Assert.Equal(Hex("03" + string.Concat(Enumerable.Repeat("00800080000000000000", 3)) + "00"), off);
        rig.Tick(); rig.Tick();
        Assert.Single(rig.RawSince(mark), b => b[0] == 0x03);
        rig.State(battery: 3.4f);                                          // LB4: off the charger below 3.5 V → 3
        Assert.Equal(3, rig.Robot.Lights.Body.ChargingState);
    }

    /// <summary>
    /// M4-017 LB4b/LB4d/LB4f/LB4g with the shipped backpackLightPatterns.json: Charging on the wire is L1
    /// `E0 81 00 80 0A 1E 0A 0A E3 FF`, L2 `E0 81 00 80 1E 0A 0A 0A F7 FF`, L3 `E0 81 E0 81 00 00 0A 0A 00 00`, LEDs 0
    /// and 4 unlit. Skipped visibly when the OBB is not on this machine.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_017_LB4g_ChargingOnTheWireFromTheShippedPatterns()
    {
        var res = ObbResources();
        if (res is null) { Console.WriteLine("SKIPPED: no OBB (re-analysis/obb) on this machine"); return; }
        using var rig = new Rig(res);
        Assert.Contains("Charging", rig.Robot.Lights.Body.Animations.Names);
        rig.ToSynced();
        int mark = rig.Mark();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsOnCharger | RobotStatusFlag.IsCharging);
        var sent = rig.RawSince(mark).Where(b => b[0] is 0x03 or 0x11).ToList();
        Assert.Equal(Hex("03 E0810080 0A1E0A0A E3FF  E0810080 1E0A0A0A F7FF  E081E081 00000A0A 0000  00"), sent[0]);
        Assert.Equal(Hex("11 00800080000000000000 00800080000000000000 00"), sent[1]);
    }

    // ------------------------------------------------------------------ M4-018

    /// <summary>
    /// M4-018 LC1..LC6 (S5..S8): when a light cube connects the engine plays WakeUp on layer 2 and sends, reliable and in
    /// this order, SetCubeGamma {0x80} (the cache starts at 0), CubeID {activeID = the slot, rotation 0} and CubeLights
    /// with each LED `E0 83 00 80 01 0D 07 02 oo 00`, oo = 00, 04, 07, 0A. When the 1280 ms spin expires the fadeOut
    /// pattern follows (CubeID + CubeLights `E0 83 00 80 22 64 04 22 00 00` ×4, no gamma); 5100 ms later the animation
    /// ends and the default layer-2 animation (Connected) is asked for.
    /// </summary>
    // reach: production — message dispatch/tick or public command entry, with actual component wiring.
    [Fact]
    public void M4_018_LC1_LC6_WakeUpOnConnection()
    {
        var res = WakeUpResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            int mark = rig.Mark();
            rig.Data(new ObjectConnectionState { ObjectID = 2, FactoryID = 0x241A8EEC, ObjectType = ObjectType.Block_LIGHTCUBE2, Connected = true });
            rig.Tick();
            var cube = rig.RawSince(mark).Where(b => b[0] is 0x0C or 0x10 or 0x04).ToList();
            Assert.Equal(3, cube.Count);
            Assert.Equal(Hex("0C 80"), cube[0]);
            Assert.Equal(Hex("10 02000000 00"), cube[1]);
            Assert.Equal(Hex("04 E083008001 0D070200 00 E083008001 0D070204 00 E083008001 0D070207 00 E083008001 0D07020A 00"), cube[2]);

            mark = rig.Mark();
            for (int i = 0; i < 20; i++) rig.Tick();                     // 1200 ms: the spin has not expired
            Assert.DoesNotContain(rig.RawSince(mark), b => b[0] is 0x10 or 0x04);
            rig.Tick(); rig.Tick();                                       // past 1280 ms
            var fade = rig.RawSince(mark).Where(b => b[0] is 0x0C or 0x10 or 0x04).ToList();
            Assert.Equal(2, fade.Count);
            Assert.Equal(Hex("10 02000000 00"), fade[0]);
            Assert.Equal(Hex("04" + string.Concat(Enumerable.Repeat("E0830080226404220000", 4))), fade[1]);

            Assert.False(rig.Logged("CubeLightComponent.NoAnimForTrigger: No animation found for trigger "));
            for (int i = 0; i < 86; i++) rig.Tick();                     // 5160 ms more
            Assert.True(rig.Logged("CubeLightComponent.NoAnimForTrigger: No animation found for trigger "));        // LC3: the default layer-2 pick is Connected
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 LC2 (c), LC3 with the shipped assets: trigger WakeUp maps to "wakeUp" (CubeAnimationTriggerMap.json), whose
    /// two patterns are 1280 ms (overridable by default) and 5100 ms (canBeOverridden false); the default-layer triggers
    /// resolve too. Skipped visibly when the OBB is not on this machine.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_LC3_TheShippedWakeUpAnimationLoads()
    {
        var res = ObbResources();
        if (res is null) { Console.WriteLine("SKIPPED: no OBB (re-analysis/obb) on this machine"); return; }
        var anims = CubeLightAnimations.Load(res);
        var wake = anims.ForTrigger("WakeUp")!;
        Assert.Equal(new uint[] { 1280, 5100 }, wake.Select(p => p.DurationMs));
        Assert.Equal(new[] { true, false }, wake.Select(p => p.CanBeOverridden));
        Assert.Equal(new[] { "wakeUp_spin", "wakeUp_fadeOut" }, wake.Select(p => p.DebugName));
        Assert.NotNull(anims.ForTrigger("Connected"));
        Assert.NotNull(anims.ForTrigger("Visible"));
        Assert.NotNull(anims.ForTrigger("Carrying"));
    }

    /// <summary>
    /// M4-018 LC8/LC1: a disconnection sends nothing and keeps ObjectInfo. Reconnection attempts WakeUp,
    /// but the running shipped WakeUp's last-pattern false rejects the push (0x006386EC..0x006386F4).
    /// </summary>
    // reach: production — message dispatch/tick or public command entry, with actual component wiring.
    [Fact]
    public void M4_018_LC8_AReconnectCannotOverrideRunningWakeUp()
    {
        var res = WakeUpResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var conn = new ObjectConnectionState { ObjectID = 0, FactoryID = 0x241A8EEC, ObjectType = ObjectType.Block_LIGHTCUBE1, Connected = true };
            rig.Data(conn); rig.Tick();
            int mark = rig.Mark();
            rig.Data(new ObjectConnectionState { ObjectID = 0, FactoryID = 0x241A8EEC, ObjectType = ObjectType.Block_LIGHTCUBE1, Connected = false });
            rig.Tick();
            Assert.DoesNotContain(rig.RawSince(mark), b => b[0] is 0x0C or 0x10 or 0x04);
            rig.Data(conn); rig.Tick();
            var again = rig.RawSince(mark).Where(b => b[0] is 0x0C or 0x10 or 0x04).Select(b => b[0]).ToList();
            Assert.Empty(again);
            Assert.Contains(rig.Log,l=>l.Contains("CubeLightComponent.PlayLightAnim.CantBeOverridden"));
            Assert.Equal(1,rig.Robot.Lights.Cubes.PlayingForTest(ObjectType.Block_LIGHTCUBE1,2)!.Value.Count);
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 LC4/LC5: WhiteBalanceColor scales G and B by 0.6, truncating, when R ≠ 0; frames are u8((ms + 29) / 30)
    /// with 0xFFFFFFFF → 0xFF and a solid 0x7FFFFFFF → 0x45; LB4f's backpack offset maps −1 to 0x00FF.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_LC4_LC5_LB4f_TheColourAndFrameConversions()
    {
        Assert.Equal(new LedColor(255, 153, 153), CubeLightComponent.WhiteBalance(new LedColor(255, 255, 255)));
        Assert.Equal(new LedColor(0, 255, 255), CubeLightComponent.WhiteBalance(new LedColor(0, 255, 255)));
        Assert.Equal(new LedColor(10, 60, 0), CubeLightComponent.WhiteBalance(new LedColor(10, 101, 0)));
        Assert.Equal(0x45, LightWire.Frames(0x7FFFFFFF));
        Assert.Equal(0xFF, LightWire.Frames(0xFFFFFFFF));
        Assert.Equal(13, LightWire.Frames(380));
        Assert.Equal((short)0x00FF, LightWire.BackpackOffset(-1));
        Assert.Equal((short)-29, LightWire.BackpackOffset(-900));
        Assert.Equal((short)10, LightWire.CubeOffset(300));
    }

    // ------------------------------------------------------------------ M4-009, M4-023

    /// <summary>
    /// M4-023 CD10g (0x006311A2..0x006313D8) and M4-009 CD10a step 3 (0x00533E4C..0x005341BA): a Moved inside the
    /// double-tap window returns before SetIsMoving and MarkObjectDirty, so a located object stays Known; when the
    /// pending entry ends, BTF Update marks the located copy dirty. (M11-041: the cube is named by its radio slot, and the world's ObjectID
    /// is the connected object's, which AddConnectedActiveObject gave it; the located object here is a cube with that ID, and a Known object
    /// is what MarkDirty acts on.)
    /// </summary>
    // reach: production — message dispatch/tick or public command entry, with actual component wiring.
    [Fact]
    public void M4_023_CD10g_TheDoubleTapWindowReachesTheWorld()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced();
        rig.State();
        const uint id = 1;                                                // the radio slot
        ConnectCube(rig, slot: id);
        uint worldId = vision.World.ConnectedObjectIdForActiveId(id)!.Value;
        var located = new ObservableObject(worldId, ObjectType.Block_LIGHTCUBE1, CubeGeometry.MarkersFor(ObjectType.Block_LIGHTCUBE1))
        { Pose = Pose3d.Identity, PoseState = PoseState.Known, OriginId = vision.World.CurrentOriginId };
        vision.World.AddLocatedObject(located);
        Assert.Equal(PoseState.Known, located.PoseState);
        rig.Robot.Cubes.SetBlockTapFilterEnabled(false);
        rig.Data(new ObjectTapped { Timestamp = 1, ObjectID = id, TapNeg = -40, TapPos = 40 }); rig.Tick();
        rig.Data(new ObjectMoved { Timestamp = 2, ObjectID = id }); rig.Tick();
        Assert.Equal(PoseState.Known, located.PoseState);                // the Moved inside the window stopped early
        Assert.False(located.IsMoving);
        rig.Tick(300); rig.Tick(300);                                     // the pending entry ends
        Assert.Equal(PoseState.Dirty, located.PoseState);
    }

    internal static void ConnectCube(Rig rig, uint slot = 0, ObjectType type = ObjectType.Block_LIGHTCUBE1)
    {
        rig.Data(new ObjectConnectionState { ObjectID = slot, FactoryID = 0x1000 + slot, ObjectType = type, Connected = true });
        rig.Tick();
    }

    /// <summary>
    /// M4-009 CD10a/CD10b/CD10c: Moved and Stopped are broadcast for every message (SetIsMoving only on a change), an
    /// unknown active id is dropped with a warning, and UpAxisChanged for an unknown id is an error.
    /// </summary>
    // reach: production — message dispatch/tick or public command entry, with actual component wiring.
    [Fact]
    public void M4_009_CD10a_CD10b_CD10c_MovedAndStoppedAreBroadcastPerMessage()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced();
        rig.State();
        ConnectCube(rig);
        var moved = new List<bool>();
        rig.Robot.Cubes.CubeMoved += c => moved.Add(c.Moving);
        rig.Data(new ObjectMoved { Timestamp = 10, ObjectID = 0 });
        rig.Data(new ObjectMoved { Timestamp = 11, ObjectID = 0 });
        rig.Data(new ObjectStoppedMoving { Timestamp = 12, ObjectID = 0 });
        rig.Data(new ObjectMoved { Timestamp = 13, ObjectID = 3 });
        rig.Data(new ObjectUpAxisChanged { Timestamp = 14, ObjectID = 3 });
        rig.Tick();
        Assert.Equal(new[] { true, true, false }, moved);
        Assert.Equal(12u, rig.Robot.Cubes.ByObjectId(0)!.MovingChangedAt);
        Assert.True(rig.Logged("Robot.ActiveObjectMoved.UnknownActiveID: Could not find match for active object ID 3"));
        Assert.True(rig.Logged("Robot.HandleActiveObjectUpAxisChanged.UnknownActiveID: Could not find match for active object ID 3"));
    }

    [Fact]
    public void CapturedCubeActivityBroadcastsMotionOnlyWhenMotionPacketsArrive()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();

        void Deliver(string hex) => rig.Data(RobotMessage.Parse(Convert.FromHexString(hex)));
        var reports = new List<(ushort Tag, uint Timestamp, uint ObjectId)>();
        rig.Engine.EngineToGameMessage += (tag, body) =>
        {
            if (tag is not (0x0F or 0x10)) return;
            var reader = new CladReader(body);
            reports.Add((tag, reader.U32(), reader.U32()));
        };

        // 20261116-193450-PERSONALITY-HW-1-59ef28. Connect, then a move/stop pair
        // from the preceding tap round (frames 18776, 19716, and 19901).
        Deliver("D000000000EC8E1A240200000001");
        rig.Tick();
        uint worldId = rig.Robot.Vision.World.GetConnectedActiveObjectByActiveIdHelper(0)!.ObjectId;
        Deliver("B4949B020000000000000070C10000C8410000B04105");
        Deliver("B5E8A1020000000000");
        rig.Tick();
        Assert.Equal(new (ushort, uint, uint)[] { (0x0F, 170900, worldId), (0x10, 172520, worldId) }, reports);

        // The entire cube message slice during the move round was power plus disconnect.
        reports.Clear();
        Deliver("CE00000000650D000094"); // frame 21908
        Deliver("D000000000EC8E1A240200000000"); // frame 22513
        rig.Tick();
        Assert.Empty(reports);
    }

    /// <summary>
    /// M4-023 CD10e/CD10f: intensity = tapPos − tapNeg; ≤ 60 is dropped; on a physical robot (HandleFirmwareVersion with
    /// no "sim", SetPhysicalRobot) with the filter on, taps queue for 75 ms from the first and only the strongest is
    /// broadcast, the earliest winning a tie.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_023_CD10e_CD10f_TapsAreFilteredAndOnlyTheStrongestIsBroadcast()
    {
        using var rig = new Rig();
        rig.ToSynced();
        Assert.True(rig.Engine.Robot!.IsPhysicalRobot);
        rig.State();
        ConnectCube(rig);
        var taps = new List<ObjectTapped>();
        rig.Robot.Cubes.CubeTapped += c => taps.Add(c.LastTap!);
        rig.Data(new ObjectTapped { Timestamp = 1, ObjectID = 0, TapNeg = -30, TapPos = 30 });      // 60: dropped
        rig.Tick(10);
        rig.Data(new ObjectTapped { Timestamp = 2, ObjectID = 0, TapNeg = -40, TapPos = 30 });      // 70: queued, deadline +75
        rig.Tick(10);
        rig.Data(new ObjectTapped { Timestamp = 3, ObjectID = 0, TapNeg = -50, TapPos = 40 });      // 90
        rig.Tick(10);
        rig.Data(new ObjectTapped { Timestamp = 4, ObjectID = 0, TapNeg = -45, TapPos = 45 });      // 90, later
        rig.Tick(10);
        Assert.Empty(taps);
        rig.Tick(60);
        Assert.Equal(3u, Assert.Single(taps).Timestamp);
        Assert.True(rig.Logged("Tap ignored 60 <= 60"));
    }

    /// <summary>
    /// M4-023 CD10d/CD10e/CD10g: with the filter off a tap is broadcast at once; the tap opens a 500 ms window in which a
    /// Moved message is ignored; after it movement is reported again.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_023_CD10d_CD10g_TheDoubleTapWindowSuppressesMovement()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced();
        rig.State();
        ConnectCube(rig);
        rig.Robot.Cubes.SetBlockTapFilterEnabled(false);
        var taps = 0; var moves = 0;
        rig.Robot.Cubes.CubeTapped += _ => taps++;
        rig.Robot.Cubes.CubeMoved += _ => moves++;
        rig.Data(new ObjectTapped { Timestamp = 1, ObjectID = 0, TapNeg = -40, TapPos = 40 });
        rig.Tick();
        Assert.Equal(1, taps);
        rig.Data(new ObjectMoved { Timestamp = 2, ObjectID = 0 });
        rig.Tick(300);
        Assert.Equal(0, moves);
        Assert.False(rig.Robot.Cubes.ByObjectId(0)!.Moving);
        rig.Tick(300);                                                     // past the 500 ms window
        rig.Data(new ObjectMoved { Timestamp = 3, ObjectID = 0 });
        rig.Tick();
        Assert.Equal(1, moves);
        Assert.True(rig.Robot.Cubes.ByObjectId(0)!.Moving);
    }

    // ------------------------------------------------------------------ M4-018 P3

    /// <summary>
    /// M4-018 W4/P2/P3 with an explicitly overridable WakeUp fixture: a reconnect pushes a second entry. When the top
    /// one finishes and pops, the animation below it is resent immediately with its current pattern (the spin), with
    /// no timer or iterator reset; its own expired timer then advances it to fadeOut on the next tick.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_P3_APopResendsTheLowerAnimationsCurrentPattern()
    {
        var res = WakeUpResources();
        // The shipped last-pattern false forbids this stack. Make both patterns overridable to isolate P3.
        string file=Path.Combine(res,CubeLightAnimations.AnimationDirectory,"wakeUp.json");
        File.WriteAllText(file,File.ReadAllText(file).Replace("\"canBeOverridden\": false","\"canBeOverridden\": true"));
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var conn = new ObjectConnectionState { ObjectID = 0, FactoryID = 0x241A8EEC, ObjectType = ObjectType.Block_LIGHTCUBE1, Connected = true };
            rig.Data(conn); rig.Tick();                    // WakeUp#1: spin
            rig.Data(conn); rig.Tick();                    // reconnect: WakeUp#2: spin, sent immediately
            int mark = rig.Mark();
            for (int i = 0; i < 110; i++) rig.Tick();      // 6600 ms: WakeUp#2's spin + fadeOut end, and the resend
            var lights = rig.RawSince(mark).Where(b => b[0] == 0x04).Select(Convert.ToHexString).ToList();
            // P3: WakeUp#1's current pattern (the spin) is resent after WakeUp#2's fadeOut.
            Assert.Contains(lights, h => h.Contains("E0830080010D070200"));
            // Its own expired timer then advances it to the fadeOut.
            Assert.Contains(lights, h => h.Contains("E0830080226404220000"));
        }
        finally { Directory.Delete(res, true); }
    }

    // ------------------------------------------------------------------ M4-018 C12 (EnableGameLayerOnly enable=1)

    /// <summary>
    /// M4-018 C12.1/C12.2 (EnableGameLayerOnly 0x006399C0..0x00639B36; the static at 0x0105B4A0, _INIT_36
    /// 0x004D7EB4..0x004D7EE5): the enable = 1 branch sends the static off ObjectLights through SetObjectLights
    /// (eight u32 0x000000FF, every period/transition/offset 0, rotation 0; through SetLEDs it is solid off with gamma
    /// 0x80, so each LED is 00 00 00 00 45 45 00 00 00 00), then stops layers 1 and 2. The app's
    /// SetEnableFreeplayLightStates(enable = false) is the engine's enable = 1. After it the layer is empty (P5 sends
    /// the static off when it empties) and the cube is game-layer-only, so a WakeUp is refused.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_C12_1_C12_2_EnableGameLayerOnlySendsTheStaticOffLights()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();                                  // WakeUp ends; the default layer is Connected
            Assert.Equal("connected", cubes.TopPatternName(type));
            int mark = rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);   // app false -> engine enable 1
            var cube = rig.RawSince(mark).Where(b => b[0] is 0x0C or 0x10 or 0x04).ToList();
            Assert.DoesNotContain(cube, b => b[0] == 0x0C);          // gamma is cached at 0x80 after WakeUp
            string off = string.Concat(Enumerable.Repeat("00000000454500000000", 4));
            Assert.Contains(cube, b => b[0] == 0x10 && Convert.ToHexString(Body(b)) == "0000000000");
            Assert.Contains(cube, b => b[0] == 0x04 && Convert.ToHexString(Body(b)) == off);
            Assert.Null(cubes.TopPatternName(type));                 // P5: the layer is empty
            Assert.False(cubes.PlayLightAnim(type, "WakeUp", CubeLightComponent.StateLayer));
            Assert.True(rig.Logged("OnlyGameLayerEnabled"));
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 C12.2: the app enable = true is the engine's enable = 0 (game tag 0xBB EnableLightStates passes
    /// enable = (msg.byte0 == 0); Robot.cs:1902-1907). It clears the game-layer-only flag and picks the default
    /// layer-2 animation again, so a WakeUp is allowed once more.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_C12_2_AppEnableTrueRestoresTheDefaultLayer()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);   // engine enable = 1
            Assert.Null(cubes.TopPatternName(type));
            rig.Robot.SetEnableFreeplayLightStates(enable: true, objectID: -1);    // engine enable = 0
            Assert.Equal("connected", cubes.TopPatternName(type));
            Assert.True(cubes.PlayLightAnim(type, "WakeUp", CubeLightComponent.StateLayer));
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 entry log (sChanneledInfoF 0x0063997A, before the C13.4 gates; event "CubeLightComponent.EnableGameLayerOnly"
    /// 0x00639BAC, format "%s game layer only for %s" 0x00639BD4; "Enabling" 0x00BFAA93 / "Disabling" 0x00BFAA9C;
    /// "all objects" 0x00639B94 / "object " 0x00639BA0 + id), and the single-object no-op when the object has no
    /// ObjectInfo (cmp r7,end; beq 0x006399D8..0x006399E0): nothing is sent or stopped.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_EnableGameLayerOnlyLogsOnEntryAndASingleUnknownObjectIsANoOp()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);   // engine enable 1, all objects
            Assert.Contains("info: [CubeLightComponent] CubeLightComponent.EnableGameLayerOnly: Enabling game layer only for all objects", rig.Log);
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);   // already in state: still logs first
            Assert.Equal(2, rig.Log.Count(l => l == "info: [CubeLightComponent] CubeLightComponent.EnableGameLayerOnly: Enabling game layer only for all objects"));
            int worldId=unchecked((int)rig.Robot.LocalizationWorld.ConnectedObjectIdForActiveId(0)!.Value);
            rig.Robot.SetEnableFreeplayLightStates(enable: true, objectID: worldId); // engine enable 0, actual object
            Assert.Contains($"info: [CubeLightComponent] CubeLightComponent.EnableGameLayerOnly: Disabling game layer only for object {worldId}", rig.Log);

            int mark = rig.Mark();
            string top = cubes.TopPatternName(type) ?? "";
            int absentId=worldId==7?8:7;
            cubes.EnableGameLayerOnly(true, absentId);                            // no ObjectInfo for this ID
            Assert.Contains($"info: [CubeLightComponent] CubeLightComponent.EnableGameLayerOnly: Enabling game layer only for object {absentId}", rig.Log);
            Assert.Empty(rig.RawSince(mark));                                      // no SetObjectLights
            Assert.Equal(top, cubes.TopPatternName(type) ?? "");                   // no stops on any object
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 entry log precedes the ObjectInfo lookup, through the live caller: an unknown id logs "... for object N"
    /// (0x00639BA0 "object " + id) and is then a no-op; only id -1 is "all objects", so another negative id prints
    /// "object -5" and is looked up like any id.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_SetEnableFreeplayLightStatesLogsBeforeLookupForAnUnknownId()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            ConnectCube(rig, slot: 0, type: ObjectType.Block_LIGHTCUBE1);
            rig.Tick(); rig.Tick();
            int mark = rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: 99);
            Assert.Contains("info: [CubeLightComponent] CubeLightComponent.EnableGameLayerOnly: Enabling game layer only for object 99", rig.Log);
            rig.Robot.SetEnableFreeplayLightStates(enable: true, objectID: -5);
            Assert.Contains("info: [CubeLightComponent] CubeLightComponent.EnableGameLayerOnly: Disabling game layer only for object -5", rig.Log);
            Assert.DoesNotContain(rig.Log, l => l.Contains("for all objects"));
            Assert.Empty(rig.RawSince(mark));                                      // nothing sent for an unknown id
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 C13.1 disable-all order (0x00639AEA..0x00639B32): Stop(layer 0, all), then for each object
    /// ObjectInfo+0x1C := 0, +0x18, PickNextAnimForDefaultLayer, and comp+0x22 := 0 LAST. A re-entrant disable-all
    /// made from the first object's pick therefore still sees comp+0x22 == 1 and runs in full, so B is picked twice
    /// (nested, then outer); were comp+0x22 cleared first the nested call would return at C13.4 and B is picked once.
    /// Each object is cleared and re-picked before the next: at A's pick B has not been picked yet.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_C13_1_DisableAllClearsAndRepicksEachObjectThenWritesComp22Last()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var a = ObjectType.Block_LIGHTCUBE1; var b = ObjectType.Block_LIGHTCUBE2;
            ConnectCube(rig, slot: 0, type: a);
            ConnectCube(rig, slot: 1, type: b);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();
            cubes.EnableGameLayerOnly(true);                                       // all objects: layers emptied, comp+0x22 = 1
            Assert.Null(cubes.TopPatternName(a)); Assert.Null(cubes.TopPatternName(b));
            var picks = new List<(ObjectType Type, string? OtherTop)>();
            bool nested = false;
            cubes.IsCarried = (t, _) =>
            {
                picks.Add((t, cubes.TopPatternName(t == a ? b : a)));
                if (!nested) { nested = true; cubes.EnableGameLayerOnly(false); }
                return false;
            };
            cubes.EnableGameLayerOnly(false);
            Assert.Equal(2, picks.Count(p => p.Type == b));                        // nested B + outer B (comp+0x22 still 1 in the nested call)
            Assert.Equal(a, picks[0].Type); Assert.Equal(b, picks[^1].Type);
            Assert.Null(picks[0].OtherTop);                                        // A picked before B was touched
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 C13.4 (0x006399DC..0x006399E0 single-object, 0x00639A16..0x00639A1C all-objects): EnableGameLayerOnly
    /// branches to the epilogue without acting when the target is already in the requested state - comp+0x22 == enable
    /// for id -1, ObjectInfo+0x1C == enable for a named object. A repeated SetEnableFreeplayLightStates with the same
    /// value therefore sends nothing, on either direction and on both paths.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_C13_4_ARepeatedEnableGameLayerOnlySendsNothing()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();                                  // WakeUp ends; the default layer is Connected

            // all-objects enable = 1 (app false): the first call acts, the second is the already-in-state return.
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);
            int mark = rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);
            Assert.Empty(rig.RawSince(mark));

            // all-objects enable = 0 (app true): same.
            rig.Robot.SetEnableFreeplayLightStates(enable: true, objectID: -1);
            mark = rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(enable: true, objectID: -1);
            Assert.Empty(rig.RawSince(mark));

            // single-object ObjectInfo+0x1C (app false -> engine enable 1): same.
            int id=unchecked((int)rig.Robot.LocalizationWorld.ConnectedObjectIdForActiveId(0)!.Value);
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: id);
            mark = rig.Mark();
            rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: id);
            Assert.Empty(rig.RawSince(mark));
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 C12.1: the static off ObjectLights at 0x0105B4A0 (_INIT_36 0x004D7EB4..0x004D7EE5) is eight u32
    /// 0x000000FF (rev(NamedColors::BLACK) at 0x00C9744F), all periods/transitions/offsets 0 and rotation 0.
    /// This asserts the citation's bytes directly: the expected pattern is written out from C12.1, not composed
    /// from BodyLightComponent.OffLights. Through SetLEDs with gamma 0x80 it is the solid off LED
    /// `00 00 00 00 45 45 00 00 00 00`, which the production enable=1 path puts on the wire.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_C12_1_TheStaticOffLightsAreTheCitedBytes()
    {
        // C12.1: eight u32 0x000000FF = four LEDs, each onColor and offColor (0,0,0,255); +0x20..+0x7F zero.
        var cited = new[]
        {
            new LedPattern(new LedColor(0, 0, 0, 0xFF), new LedColor(0, 0, 0, 0xFF), 0, 0, 0, 0, 0),
            new LedPattern(new LedColor(0, 0, 0, 0xFF), new LedColor(0, 0, 0, 0xFF), 0, 0, 0, 0, 0),
            new LedPattern(new LedColor(0, 0, 0, 0xFF), new LedColor(0, 0, 0, 0xFF), 0, 0, 0, 0, 0),
            new LedPattern(new LedColor(0, 0, 0, 0xFF), new LedColor(0, 0, 0, 0xFF), 0, 0, 0, 0, 0),
        };
        Assert.Equal(4, CubeLightComponent.OffLights.Leds.Length);
        Assert.Equal(0u, CubeLightComponent.OffLights.RotationPeriodMs);
        for (int i = 0; i < 4; i++)
        {
            var actual = CubeLightComponent.OffLights.Leds[i];
            Assert.Equal(cited[i].OnColor, actual.OnColor);
            Assert.Equal(cited[i].OffColor, actual.OffColor);
            Assert.Equal(0u, actual.OnMs);
            Assert.Equal(0u, actual.OffMs);
            Assert.Equal(0u, actual.TransitionOnMs);
            Assert.Equal(0u, actual.TransitionOffMs);
            Assert.Equal(0, actual.OffsetMs);
        }

        // and through SetLEDs (both periods 0 -> colours 0, periods 0x7FFFFFFF) with gamma 0x80, solid off.
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        ConnectCube(rig);
        int mark = rig.Mark();
        rig.Robot.SetEnableFreeplayLightStates(enable: false, objectID: -1);   // app false -> engine enable 1
        string off = string.Concat(Enumerable.Repeat("00000000454500000000", 4));
        Assert.Contains(rig.RawSince(mark), b => b[0] == 0x04 && Convert.ToHexString(Body(b)) == off);
    }

    // ------------------------------------------------------------------ M4-019 SC4a, SC4c, H1..H4

    /// <summary>
    /// M4-019 SC4c W1..W5: a sample is taken only while the body is moving, off the treads and above the threshold
    /// cache; the sliding window's removal step uses N = the constant 100.0f, not the deque size, so 100 samples of
    /// 500 then one of 1500 give a variance of exactly 10000.0 (mean' = 500 + 1000/100, M2 = 1000*990, /99).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC4c_TheWelfordWindowUsesTheConstant100()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(flags: RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.AreWheelsMoving);   // moving, OnTreads
        var s = rig.Robot.Sensors;
        for (int i = 0; i < 100; i++) s.UpdateCliffRunningStats(500);
        Assert.Equal(0f, s.CliffVariance);
        s.UpdateCliffRunningStats(1500);                       // the 101st: the removal branch
        Assert.Equal(10000f, s.CliffVariance);
    }

    /// <summary>
    /// M4-019 SC4a S7: IncrementSuspiciousCliffCount returns while the cache is below 151; from 400 it stores 150
    /// and sends SetCliffDetectThreshold{150}, so a second call sends nothing.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC4a_IncrementSends150FromTheCache()
    {
        using var rig = new Rig();
        rig.ToSynced();
        var s = rig.Robot.Sensors;
        Assert.Equal(400, s.CliffDetectThreshold);
        int mark = rig.Mark();
        s.IncrementSuspiciousCliffCount();
        Assert.Equal(150, s.CliffDetectThreshold);
        var sent = Assert.Single(rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold));
        Assert.Equal(Hex("9600"), Body(sent));
        mark = rig.Mark();
        s.IncrementSuspiciousCliffCount();                     // 150 < 151: returns
        Assert.DoesNotContain(rig.RawSince(mark), b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold);
    }

    /// <summary>
    /// M4-019 SC4b S2..S6: with +0x1C set and the body stopped, the walk over the history from lower_bound(+0x1C)
    /// triggers IncrementSuspiciousCliffCount when the running variance is over 10000 and a sample exceeds min+15,
    /// sending 150 (from the cache of 400); +0x1C is then cleared.
    /// </summary>
    // reach: production — RobotState dispatch uses actual admission and query results.
    [Fact]
    public void M4_019_SC4b_TheSuspiciousWalkSends150()
    {
        using var rig = new Rig();

        rig.ToSynced();
        rig.Calibrate();
        var s = rig.Robot.Sensors;
        rig.State(x: 0); rig.State(x: 100);                    // > 50 mm: the cache becomes 400
        Assert.Equal(400, s.CliffDetectThreshold);
        for (int i = 0; i < 110; i++)
        {
            var st = rig.MakeState(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.AreWheelsMoving, x: 100);
            st.CliffDataRaw = new ushort[] { (ushort)(i % 2 == 0 ? 500 : 1500), 500, 500, 500 };
            rig.Data(st); rig.Tick();
        }
        Assert.True(s.CliffVariance > 10000f);
        s.EvaluateCliffSuspiciousnessWhenStopped(1);           // start the walk from the beginning
        int mark = rig.Mark();
        var duringWalk = new List<string>();
        rig.Engine.LogEntry += e => { if (e.Name == "CliffSensorComponent.UpdateCliffDetectThreshold.CliffValueWhileStopping") duringWalk.Add(e.Text); };
        var trig = rig.MakeState(RobotStatusFlag.IsBodyAccMode, x: 100);   // body stopped
        trig.CliffDataRaw = new ushort[] { 1500, 500, 500, 500 };
        rig.Data(trig); rig.Tick();
        var thresholds = rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        Assert.Contains(thresholds, b => Convert.ToHexString(Body(b)) == "9600");
        Assert.NotEmpty(duringWalk); Assert.All(duringWalk,text=>Assert.Contains(" - ",text)); // emitted payload survives deferred delivery; live state already completed S6
        Assert.Equal(0u, s.CliffSuspiciousAt);                 // S6: cleared after the walk
    }

    /// <summary>
    /// M4-019 H1..H4 (tag 0xD4, 0x0053539C..0x00535480): H3 Evaluate stores the Robot's last state timestamp into
    /// +0x1C; H4 broadcasts RobotStopped only while the cliff sensor is enabled. Nothing is sent to the robot.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_H1_H4_RobotStoppedEvaluatesAndBroadcasts()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        var s = rig.Robot.Sensors;
        var seen = new List<int>();
        s.RobotStopped += () => seen.Add(7);
        s.SetCliffSensorEnabled(true);
        int mark = rig.Mark();
        rig.Data(new RobotStopped { Field0 = 7 }); rig.Tick();
        Assert.Single(seen);                                                // the broadcast carries no fields (Size 0)
        Assert.Equal(rig.Engine.Robot!.StoredState!.Timestamp, s.CliffSuspiciousAt);
        Assert.DoesNotContain(rig.RawSince(mark), b => b[0] == 0x3B);      // no robot send
        seen.Clear();
        s.SetCliffSensorEnabled(false);
        rig.Data(new RobotStopped { Field0 = 8 }); rig.Tick();
        Assert.Empty(seen);                                                // disabled: no broadcast
    }

    /// <summary>
    /// M4-019 H4 (0x00535432..0x00535480) with M8-015 / M8-019: with the cliff sensor enabled, HandleRobotStopped calls
    /// BehaviorManager::RequestCurrentBehaviorEndImmediately (0x00535454), then ActionList::Cancel(-1)
    /// (0x0053546E) on the robot's own list, then broadcasts; with the sensor disabled none of the three happens. UpdateFullRobotState's
    /// DetectGyroDrift/DetectBias calls (0x00512FBA, 0x00512FC4, M10-015) are reported MISSING too, until a hook is set.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_019_H4_RobotStoppedRequestsEndBeforeCancelAndBroadcast()
    {
        Cozmo.Robot.Behavior.SteppedBehavior.ResetMissingForTests();
        var missing = new List<string>();
        void OnMissing(string m) { lock (missing) missing.Add(m); }
        Cozmo.Robot.Behavior.SteppedBehavior.MissingReported += OnMissing;
        try
        {
            using var rig = new Rig();
            rig.ToSynced();
            rig.Calibrate();
            rig.State();
            var s = rig.Robot.Sensors;
            s.SetCliffSensorEnabled(false);
            var head = rig.Robot.Motion.SetHeadAngleAsync(0.5f, timeout: TimeSpan.FromSeconds(5));
            rig.Tick();
            rig.Data(new RobotStopped { Field0 = 7 }); rig.Tick();
            Assert.DoesNotContain(rig.Log, l => l.Contains("IActionRunner.Cancel: Cancelling action MoveHeadTo"));   // disabled: no Cancel(-1)
            lock (missing) Assert.DoesNotContain(missing, m => m.StartsWith("MISSING: M8-019"));
            s.SetCliffSensorEnabled(true);
            var order = new List<string>();
            void OnOrder(EngineLogEntry e) { if(e.Name=="BehaviorManager.RequestCurrentBehaviorEndImmediately")lock(order)order.Add("behaviour-end"); }
            rig.Engine.LogEntry += OnOrder;
            int logSeen = 0;
            void OnStopped()
            {
                lock (order)
                {
                    // at the broadcast the Cancel(-1) line must already be in the log
                    if (rig.Log.Any(l => l.StartsWith("info: [Actions] IActionRunner.Cancel: Cancelling action MoveHeadTo"))) order.Add("cancel");
                    order.Add("broadcast"); logSeen++;
                }
            }
            s.RobotStopped += OnStopped;
            try{rig.Data(new RobotStopped { Field0 = 7 }); rig.Tick();}
            finally
            {
                s.RobotStopped -= OnStopped;
                rig.Engine.LogEntry -= OnOrder;
            }
            Assert.Equal(1, logSeen);                                                     // the broadcast fired
            lock (order) Assert.Equal(new[] { "behaviour-end", "cancel", "broadcast" }, order);   // H4 order: 0x00535454, 0x0053546E, 0x00535480
            Assert.Contains(rig.Log, l => l.StartsWith("info: [Actions] IActionRunner.Cancel: Cancelling action MoveHeadTo"));
            lock (missing)
            {
                Assert.DoesNotContain(missing, m => m.StartsWith("MISSING: M8-019 RequestCurrentBehaviorEndImmediately SwitchToBehaviorBase"));
                Assert.DoesNotContain(missing, m => m.StartsWith("MISSING: M11-097 C12.4"));
            }
            await Task.WhenAny(head, Task.Delay(1000));
        }
        finally { Cozmo.Robot.Behavior.SteppedBehavior.MissingReported -= OnMissing; }
    }

    // ------------------------------------------------------------------ M4-003, M4-005, M4-009, M4-012 (M12 wiring)

    /// <summary>
    /// M4-003 MA12: on the game path, a lift height of exactly 32.0 mm while carrying runs PlaceObjectOnGroundAction
    /// instead of MoveLiftToHeight; any other height still sends SetLiftHeight.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_003_MA12_A32mmLiftWhileCarryingRunsPlaceObjectOnGround()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        int placed = 0;
        rig.Robot.Motion.IsCarryingObject = () => true;
        rig.Robot.Motion.PlaceObjectOnGroundAsync = () =>
        {
            placed++;
            return Task.FromResult(new MotionOutcome(MotionResult.Acknowledged, "PlaceObjectOnGround"));
        };
        var r = await rig.Robot.Motion.SetLiftHeightAsync(32f);
        Assert.True(r.Ok);
        Assert.Equal(1, placed);
        Assert.DoesNotContain(rig.SentSince(0), m => m is SetLiftHeight);
        int mark = rig.Mark();
        _ = rig.Robot.Motion.SetLiftHeightAsync(40f, timeout: TimeSpan.FromMilliseconds(1));
        rig.Tick();
        Assert.Equal(1, placed);                                           // not 32: the ordinary lift path
        Assert.Contains(rig.SentSince(mark), m => m is SetLiftHeight);
    }

    /// <summary>
    /// M4-012 MA20: a MotorCalibration that starts the lift invokes the SetCarriedObjectAsUnattached(true) seam; the
    /// head starting or the lift finishing does not.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_012_MA20_ALiftCalibrationWhileCarryingDetaches()
    {
        using var rig = new Rig();
        rig.ToSynced();
        int detached = 0;
        rig.Robot.Sensors.UnattachCarriedObjectIfCarrying = () => detached++;
        rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_LIFT, CalibStarted = true }); rig.Tick();
        Assert.Equal(1, detached);
        rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_HEAD, CalibStarted = true }); rig.Tick();
        Assert.Equal(1, detached);
        rig.Data(new MotorCalibration { MotorID = MotorID.MOTOR_LIFT, CalibStarted = false }); rig.Tick();
        Assert.Equal(1, detached);
    }

    /// <summary>
    /// M4-009 CD10a: the carried-object exclusion suppresses the ObjectMoved broadcast (the manipulation layer wires
    /// the M12 CarryingComponent into this seam).
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_009_CD10a_TheCarriedObjectIsExcludedFromTheMovedBroadcast()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.State();
        ConnectCube(rig);
        var moved = new List<Cube>();
        rig.Robot.Cubes.CubeMoved += moved.Add;
        rig.Robot.Cubes.ExcludeFromMovedBroadcast = c => c.ObjectId == 0;
        rig.Data(new ObjectMoved { Timestamp = 1, ObjectID = 0 }); rig.Tick();
        Assert.Empty(moved);
        rig.Data(new ObjectMoved { Timestamp = 2, ObjectID = 0 }); rig.Tick();
        Assert.Empty(moved);
    }

    /// <summary>
    /// M4-009 C11.1 D1..D3 (0x0063BA1E/0x0063BA2A, 0x0063BAAC/0x0063BAB6, 0x0063BE10): DockingComponent+0xC is
    /// the dock target ObjectID. It defaults to −1 (none), DockWithObject writes it, and AbortDocking does not
    /// reset it.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_009_C11_1_DockWithObjectSetsAndAbortKeepsTheDockTarget()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        using var docking = new DockingSystem(rig.Robot, vision);
        rig.ToSynced();
        rig.State();
        Assert.Null(docking.DockTargetObjectId);                       // D1: default -1
        var target = vision.World.AddMarkerlessObject(Pose3d.Identity, ObjectType.CollisionObstacle);
        var marker = new KnownMarker(MarkerType.LightCubeI_Front, BlockFace.Front, Pose3d.Identity, 30);
        _ = docking.DockAsync(target, marker, DockAction.PickupLow, PathMotionProfile.Default,
                              timeout: TimeSpan.FromMilliseconds(50));
        Assert.Equal(target.ObjectId, docking.DockTargetObjectId);     // D2: DockWithObject writes +0xC
        docking.Abort();
        Assert.Equal(target.ObjectId, docking.DockTargetObjectId);     // D3: AbortDocking does not reset it
    }

    /// <summary>
    /// M4-005 MA8: a direct SetHeadAngle outside M4 (the M11 face-turn path) takes the shared u8 counter, so its ids
    /// run 1, 2, ... instead of the fixed 3.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public async Task M4_005_MA8_TheDirectHeadSendSharesTheCounter()
    {
        using var rig = new Rig();
        var vision = rig.Robot.Vision; vision.Calibration=CameraCalibration.Nominal(); vision.Enabled = false;
        rig.ToSynced();
        rig.State();
        Assert.NotNull(vision.History.Latest);
        int mark = rig.Mark();
        await FaceTurns.TurnAsync(vision, Pose3d.Identity, 0, CancellationToken.None);
        var h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(1, h.ActionId);
        mark = rig.Mark();
        await FaceTurns.TurnAsync(vision, Pose3d.Identity, 0, CancellationToken.None);
        h = Assert.IsType<SetHeadAngle>(rig.SentSince(mark).Single(m => m is SetHeadAngle));
        Assert.Equal(2, h.ActionId);
    }

    // ------------------------------------------------------------------ M4-018 S1..S5 (cube-sleep flags)

    /// <summary>
    /// M4-018 S1..S5: the cube-sleep flags (comp+0x23/+0x24) are written only by the game EnableCubeSleep message
    /// (S3); when set, the default layer plays Sleep (0x21) or SleepNoFade (0x22) on layer 2 and ignores the carried
    /// object (S1); enable = 0 stops both on layer 2 and calls EnableGameLayerOnly(all, false) (S4). That call returns
    /// at the epilogue because comp+0x22 is already 0 (C13.4), so it does not re-pick the default layer; the stops'
    /// own Update pops Sleep and SleepNoFade and leaves the still-running WakeUp on top. No game-message id is
    /// invented; the public API mirrors Robot.cs:2090.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_S1_S3_S4_S5_EnableCubeSleepPicksSleepAndStopsIt()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            rig.Data(new ObjectConnectionState { ObjectID = 0, FactoryID = 0x241A8EEC, ObjectType = type, Connected = true });
            rig.Tick();
            var cubes = rig.Robot.Lights.Cubes;
            Assert.Equal("wakeUp", cubes.TopPatternName(type));                 // LC1: WakeUp on connection
            cubes.IsCarried = (_, _) => true;                                   // S1 must ignore this
            cubes.EnableCubeSleep(true, skipAnimation: false);
            cubes.PickNextAnimForDefaultLayer(type);
            Assert.Equal("sleep", cubes.TopPatternName(type));                  // 0x21 Sleep, not Carrying
            cubes.EnableCubeSleep(true, skipAnimation: true);
            cubes.PickNextAnimForDefaultLayer(type);
            Assert.Equal("sleepNoFade", cubes.TopPatternName(type));            // 0x22 SleepNoFade
            cubes.EnableCubeSleep(false);                                       // S4: stop both, EnableGameLayerOnly(all, false)
            Assert.Equal("wakeUp", cubes.TopPatternName(type));                 // C13.4: EnableGameLayerOnly(all, false) is a no-op (comp+0x22 == 0), so WakeUp survives
        }
        finally { Directory.Delete(res, true); }
    }

    // ------------------------------------------------------------------ M4-018 S7/C11.2 (robot-is-localized gate)

    /// <summary>
    /// M4-018 S7/C11.2 L6 (0x0063A3A8, 0x00637924..0x00637940): a RobotDelocalized refresh request (+0x21) is
    /// held while robot+0x2C4 is 0 and applied on the first Update after it returns to 1, re-picking the default
    /// layer for every object.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_S7_C11_2_TheDelocalizeRefreshWaitsForRelocalization()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();                                   // WakeUp (100 ms) ends; the default layer is Connected
            Assert.Equal("connected", cubes.TopPatternName(type));
            cubes.IsCarried = (_, _) => true;                         // the next default pick would be Carrying
            cubes.IsLocalized = () => false;                          // robot+0x2C4 = 0: delocalized
            cubes.OnRobotDelocalized();                               // the RobotDelocalized handler sets +0x21
            cubes.Update();                                           // held: the default layer is not re-picked
            Assert.Equal("connected", cubes.TopPatternName(type));
            cubes.IsLocalized = () => true;                           // robot+0x2C4 returns to 1
            cubes.Update();                                           // applied: +0x21 cleared, every object re-picked
            Assert.Equal("carrying", cubes.TopPatternName(type));
        }
        finally { Directory.Delete(res, true); }
    }

    /// <summary>
    /// M4-018 S7/C11.2 L2/L4/L6: the stack's Delocalize path (CozmoEngine.RobotDelocalized, wired by CozmoRobot)
    /// clears robot+0x2C4 (OffTreadsClassifier.Robot2C4) and sets the cube-light refresh request, and the gate
    /// reads that same flag. The only writer back to 1 here is a commit to OnTreads; SetLocalizedTo is M11 and
    /// not built.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_S7_TheDelocalizePathFeedsTheCubeLightGate()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced();
            rig.State();
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var cubes = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();
            Assert.Equal("connected", cubes.TopPatternName(type));

            // A commit to OnTreads sets robot+0x2C4 = 1 (M10-001 A11 / C11.2 L4).
            var off = rig.Robot.Sensors.OffTreads;
            // This test drives OffTreads' flag owner; the world fixture supplies IDs only.
            cubes.IsLocalized = () => off.Robot2C4 != 0;
            off.HeadCalibrated = true; off.IsPhysical = true;
            off.Update(rig.MakeState(), 0);
            off.Update(rig.MakeState(RobotStatusFlag.IsPickedUp), 0);  // InAir
            off.Update(rig.MakeState(), 33);                           // back OnTreads: commit, flag = 1
            Assert.Equal(1, off.Robot2C4);

            cubes.IsCarried = (_, _) => true;
            rig.Engine.Robot!.Delocalize(false);                     // D1..D21: flag reset, then E2G cube-light subscriber.
            Assert.Equal(0, off.Robot2C4);
            cubes.Update();                                            // the wired IsLocalized reads 0: held
            Assert.Equal("connected", cubes.TopPatternName(type));

            off.Update(rig.MakeState(RobotStatusFlag.IsPickedUp), 33); // InAir
            off.Update(rig.MakeState(), 66);                           // OnTreads commit: flag = 1
            Assert.Equal(1, off.Robot2C4);
            cubes.Update();                                            // first Update after it returns to 1: applied
            Assert.Equal("carrying", cubes.TopPatternName(type));
        }
        finally { Directory.Delete(res, true); }
    }

    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_018_CheckedRefreshReadsTheSetLocalizedToOwner()
    {
        var res = CubeLightResources();
        try
        {
            using var rig = new Rig(res);
            rig.ToSynced(); rig.State();
            var vision = rig.Robot.Vision;
            var type = ObjectType.Block_LIGHTCUBE1;
            ConnectCube(rig, slot: 0, type: type);
            var lights = rig.Robot.Lights.Cubes;
            rig.Tick(); rig.Tick();                                  // WakeUp (100 ms) ends; the default layer is Connected
            Assert.Equal("connected", lights.TopPatternName(type));
            lights.IsCarried = (_, _) => true;                       // the next default pick would be Carrying
            vision.World.OnRobotDelocalized();
            lights.OnRobotDelocalized();
            Assert.False(lights.IsLocalized!());
            lights.Update(); // C11.2 (gate 0x00637930): the request remains pending while the owner's flag is zero.
            Assert.Equal("connected", lights.TopPatternName(type));
            vision.World.SetLocalizedTo(new ObservableObject(42, type, CubeGeometry.MarkersFor(type)));
            lights.Update(); // C11.2 / S7: the first Update after robot+0x2C4 returns to 1 applies the held refresh (re-pick).
            Assert.Equal("carrying", lights.TopPatternName(type));
        }
        finally { Directory.Delete(res, true); }
    }

    // ------------------------------------------------------------------ M4-019 SC4d, C7, S1

    /// <summary>
    /// M4-019 SC4d: ClearCliffRunningStats sets the count to 0, restores the cache to 400 and sends 400 when it was
    /// not already 400, and clears the window; a second call with the cache already at 400 sends nothing. The
    /// constructor's Delocalize runs it (M4-020 ConstructorDelocalize) with the cache at 400.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC4d_ClearCliffRunningStatsRestores400()
    {
        using var rig = new Rig();
        rig.ToSynced();
        var s = rig.Robot.Sensors;
        s.IncrementSuspiciousCliffCount();                     // 400 -> 150, sends 150
        Assert.Equal(150, s.CliffDetectThreshold);
        int mark = rig.Mark();
        s.ClearCliffRunningStats();
        Assert.Equal(400, s.CliffDetectThreshold);
        Assert.Equal(0, s.SuspiciousCliffCount);
        Assert.Equal(0f, s.CliffVariance);
        var sent = rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        Assert.Equal(Hex("9001"), Body(Assert.Single(sent)));
        mark = rig.Mark();
        s.ClearCliffRunningStats();                            // the cache is already 400: nothing is sent
        Assert.DoesNotContain(rig.RawSince(mark), b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold);
    }

    /// <summary>
    /// M4-019 SC4d: the Delocalize path (<see cref="CozmoEngine.RobotDelocalized"/>, run by the constructor's
    /// Delocalize, M4-020 ConstructorDelocalize) is wired to ClearCliffRunningStats. With the cache at 150 it restores
    /// 400 and sends 400.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_SC4d_TheDelocalizePathRestoresTheThreshold()
    {
        using var rig = new Rig();
        rig.ToSynced();
        var s = rig.Robot.Sensors;
        s.IncrementSuspiciousCliffCount();                     // 400 -> 150
        Assert.Equal(150, s.CliffDetectThreshold);
        int mark = rig.Mark();
        rig.Engine.ClearDelocalizationCliffs?.Invoke();        // D2 owning cliff-statistics hook.
        Assert.Equal(400, s.CliffDetectThreshold);
        var sent = rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        Assert.Equal(Hex("9001"), Body(Assert.Single(sent)));
    }

    /// <summary>
    /// M4-019 C7 D2: MoveRobotPoseForward's distance is 0.0 while carrying and −20.0 otherwise, so a pure turn in place
    /// moves the drive centre by d·Δθ: 0 while carrying, and 40 mm for a π turn when not. The 400 follows the drive
    /// centre, not the robot origin.
    /// </summary>
    // reach: unit (direct component/helper entry or substituted fixture state; complete production caller is not asserted).
    [Fact]
    public void M4_019_C7_TheDistanceIsZeroWhileCarrying()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Robot.Motion.IsCarryingObject = () => true;
        int mark = rig.Mark();
        List<byte[]> Thresholds() => rig.RawSince(mark).Where(b => b[0] == (byte)RobotMessageId.SetCliffDetectThreshold).ToList();
        var st = rig.MakeState(); st.Pose = new RobotPose { X = 0, Y = 0, Angle = 0 };
        rig.Data(st); rig.Tick();
        Assert.Equal(Hex("3200"), Body(Assert.Single(Thresholds())));           // the first accepted state sends 50
        st = rig.MakeState(); st.Pose = new RobotPose { X = 0, Y = 0, Angle = MathF.PI };
        rig.Data(st); rig.Tick();
        st = rig.MakeState(); st.Pose = new RobotPose { X = 0, Y = 0, Angle = 2 * MathF.PI };
        rig.Data(st); rig.Tick();
        Assert.Single(Thresholds());                                          // d = 0: the drive centre did not move
    }

    /// <summary>
    /// M4-019 S1 (0x00512FB0..0x00512F22): UpdateCliffRunningStats and UpdateCliffDetectThreshold also run on the
    /// frame-mismatch path while robot+0x2C0 &lt; 0x65; the 101st mismatch skips them. C12.3: the counter is
    /// per-mismatch-run, so the 101st also resets it to 0 (0x00512F88).
    /// </summary>
    // reach: unit (native SetNewPose supplies the frame change; history entries and results use real RobotState dispatch).
    [Fact]
    public void M4_019_S1_TheStatsRunForTheFirst100FrameMismatches()
    {
        using var rig = new Rig();

        rig.ToSynced();
        rig.Calibrate();
        rig.State(); // seed frame0 before native frame change
        using(var pose=new Cozmo.Robot.Vision.Pose3d(rig.Engine.Robot!.MainPose))rig.Engine.Robot.SetNewPose(pose);
        var s = rig.Robot.Sensors;
        for (int i = 0; i < 100; i++)
        {
            var st = rig.MakeState(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.AreWheelsMoving, frame: 0);
            st.CliffDataRaw = new ushort[] { (ushort)(i % 2 == 0 ? 500 : 1500), 500, 500, 500 };
            rig.Data(st); rig.Tick();
        }
        Assert.True(s.CliffVariance > 10000f);                 // the stats ran on the mismatched states
        Assert.Equal(100, s.FrameMismatchCount);
        float v = s.CliffVariance;
        var last = rig.MakeState(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.AreWheelsMoving, frame: 0);
        last.CliffDataRaw = new ushort[] { 500, 500, 500, 500 };
        rig.Data(last); rig.Tick();
        Assert.Equal(0f, s.CliffVariance);                      // the 101st mismatch: r6 = 1, the stats do not run
        Assert.Equal(0, s.FrameMismatchCount);                 // C12.3: 0 after the count reaches 0x65
    }

    /// <summary>
    /// M4-019 C12.3 (0x00512F1C, 0x00512EAE): robot+0x2C0 is per-mismatch-run. A frame-mismatched accepted state
    /// increments it; the next frame-matching state resets it to 0. (Origin-rejected states leave it untouched.)
    /// </summary>
    // reach: unit (native SetNewPose supplies the frame change; history entries and results use real RobotState dispatch).
    [Fact]
    public void M4_019_C12_3_TheFrameMismatchCounterResetsOnAFrameMatch()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(); // seed frame0 before native frame change
        using(var pose=new Cozmo.Robot.Vision.Pose3d(rig.Engine.Robot!.MainPose))rig.Engine.Robot.SetNewPose(pose);
        var s = rig.Robot.Sensors;
        rig.Data(rig.MakeState(frame: 0)); rig.Tick();
        Assert.Equal(1, s.FrameMismatchCount);
        rig.Data(rig.MakeState(frame: 0)); rig.Tick();
        Assert.Equal(2, s.FrameMismatchCount);
        rig.Data(rig.MakeState(frame: 1)); rig.Tick();          // frame match: reset
        Assert.Equal(0, s.FrameMismatchCount);
        rig.Data(rig.MakeState(origin: 0, frame: 0)); rig.Tick();   // origin miss: untouched
        Assert.Equal(0, s.FrameMismatchCount);
    }

    /// <summary>
    /// M4-019 C12.3 (0x00512F1C, 0x00512F88): a run of frame mismatches accumulates, the 101st (0x65) skips the
    /// stats and resets the counter, and the next mismatch starts a new run at 1.
    /// </summary>
    // reach: unit (native SetNewPose supplies the frame change; history entries and results use real RobotState dispatch).
    [Fact]
    public void M4_019_C12_3_TheFrameMismatchCounterResetsAfter0x65()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(); // seed frame0 before native frame change
        using(var pose=new Cozmo.Robot.Vision.Pose3d(rig.Engine.Robot!.MainPose))rig.Engine.Robot.SetNewPose(pose);
        var s = rig.Robot.Sensors;
        for (int i = 0; i < 100; i++) { rig.Data(rig.MakeState(frame: 0)); rig.Tick(); }
        Assert.Equal(100, s.FrameMismatchCount);
        rig.Data(rig.MakeState(frame: 0)); rig.Tick();          // the 101st: 0x65 -> 0
        Assert.Equal(0, s.FrameMismatchCount);
        rig.Data(rig.MakeState(origin:rig.Engine.Robot!.CurrentOriginId,frame: 0)); rig.Tick();          // a new run
        Assert.Equal(1, s.FrameMismatchCount);
    }

    /// <summary>
    /// M4-019 C13.2 (0x00512B9C..0x00512BAA): a committed treads change stores robot+0x2C0 = 0 and branches straight
    /// to the stats/threshold body at 0x512FB4, skipping the frame compare, the frame-match reset and the mismatch
    /// increment. The counter therefore stays 0 for the committing state, even though its frame id is mismatched.
    /// </summary>
    // reach: unit (native SetNewPose supplies the frame change; history entries and results use real RobotState dispatch).
    [Fact]
    public void M4_019_C13_2_TheTreadsChangeLeavesTheFrameMismatchCounterAtZero()
    {
        using var rig = new Rig();
        rig.ToSynced();
        rig.Calibrate();
        rig.State(); // seed frame0 before native frame change
        using(var pose=new Cozmo.Robot.Vision.Pose3d(rig.Engine.Robot!.MainPose))rig.Engine.Robot.SetNewPose(pose);
        var s = rig.Robot.Sensors;
        rig.Data(rig.MakeState(frame: 0)); rig.Tick();
        rig.Data(rig.MakeState(frame: 0)); rig.Tick();
        Assert.Equal(2, s.FrameMismatchCount);
        rig.Data(rig.MakeState(RobotStatusFlag.IsBodyAccMode | RobotStatusFlag.IsPickedUp, frame: 0)); rig.Tick();
        Assert.Equal(OffTreadsState.InAir, s.OffTreadsState);   // the commit
        Assert.Equal(0, s.FrameMismatchCount);                  // C13.2: the mismatch increment is skipped
    }
}
