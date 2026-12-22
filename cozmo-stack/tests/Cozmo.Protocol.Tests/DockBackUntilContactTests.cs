using System.Globalization;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Cozmo.Robot.Behavior;
using Cozmo.Transport;
using Xunit;
using Fixture = Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// C2:dock-back-until-contact (docking plan revision F1, 2026-12-21). The live mount runs to its reverse in the fixture; the
/// reverse is then fed the wheel, pitch, gyro and contact states of one recorded attempt of each kind from the N4 table
/// (TestData/DockBackUntilContact, written from the session bundles). Pitch is replayed relative to the pitch the recorded
/// reverse began with, since the fixture stands level before the reverse.
/// </summary>
[Collection("SteppedBehavior missing-report statics")]
public sealed class DockBackUntilContactTests
{
    private sealed record Row(int Ms, double BackMm, float Left, float Right, float Pitch, float GyroZ, uint Status);

    private static Row[] Load(string name) =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "TestData", "DockBackUntilContact", name + ".csv"))
            .Where(l => !l.StartsWith('#') && !l.StartsWith("ms,", StringComparison.Ordinal))
            .Select(l => l.Split(','))
            .Select(p => new Row(int.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture),
                float.Parse(p[2], CultureInfo.InvariantCulture), float.Parse(p[3], CultureInfo.InvariantCulture),
                float.Parse(p[4], CultureInfo.InvariantCulture), float.Parse(p[5], CultureInfo.InvariantCulture),
                uint.Parse(p[6], CultureInfo.InvariantCulture)))
            .ToArray();

    [Fact]
    public void SwitchIsOnAtStartupAndOffInBaseline()
    {
        Assert.False(CozmoC2Settings.Baseline.DockBackUntilContact);
        Assert.True(CozmoC2Settings.McpStartup.DockBackUntilContact);
        Assert.Contains(CozmoC2Settings.DockBackUntilContactName, CozmoC2Settings.McpStartup.ActiveExtensions);
        Assert.False(CozmoC2Settings.McpStartup.Without([CozmoC2Settings.DockBackUntilContactName]).DockBackUntilContact);
    }

    // seated-after-extended: 20261219-222620 t=122330. The 120 mm main back-on ran out 8 mm short; contacts closed at
    // 129 mm during the extended back-on. One 240 mm reverse ends on them.
    [Fact]
    public async Task RecordedSeatEndsTheOneReverseOnTheContacts()
    {
        var rows = Load("seated-after-extended");
        var run = await Reverse(rows, untilMs: int.MaxValue, completeAtEnd: false);
        Assert.Equal(0u, run.Result.EngineResult);
        Assert.Contains(run.Log, l => l.Contains("reverse summary") && l.Contains("contactsAtMm=") && !l.Contains("contactsAtMm=none"));
        double at = double.Parse(run.Log.Last(l => l.Contains("reverse summary")).Split("contactsAtMm=")[1].Split(' ')[0], CultureInfo.InvariantCulture);
        Assert.InRange(at, 120, 135);
        Assert.DoesNotContain(run.Log, l => l.Contains("continuing the engine backup"));
        Assert.DoesNotContain(run.Log, l => l.Contains("seat wiggle"));
    }

    // ramp-no-contacts: 20261220-103601 t=130140. Tilted 6.1 deg, ran out at 121 mm without contacts, then was driven
    // 120 mm forward off the ramp. Ending there now ends the attempt where he stands.
    [Fact]
    public async Task RecordedRampEndWithoutContactsIsNotDrivenForward()
    {
        var run = await Reverse(Load("ramp-no-contacts"), untilMs: 2520, completeAtEnd: true);
        AssertEndedWhereHeStands(run, "on the ramp");
    }

    // never-tilted: 20261216-165825 t=93925. Never tilted (1.6 deg); a lip stall, then three seat wiggles. Now no wiggles:
    // the attempt ends and goes back to the staging spot.
    [Fact]
    public async Task RecordedNeverTiltedReverseGetsNoSeatWiggles()
    {
        var run = await Reverse(Load("never-tilted"), untilMs: 2280, completeAtEnd: true);
        AssertEndedWhereHeStands(run, "never tilted");
    }

    // rearing: 20261219-093151 t=500780. Reared past -27 deg. The reverse stops when the tilt passes -25 deg.
    [Fact]
    public async Task RecordedRearingStopsTheReverseAtMinusTwentyFive()
    {
        var run = await Reverse(Load("rearing"), untilMs: 3000, completeAtEnd: false);
        Assert.Contains(run.Log, l => l.Contains("C2:dock-back-until-contact: tilt") && l.Contains("rearing, stopping the reverse"));
        double tilt = double.Parse(run.Log.First(l => l.Contains("C2:dock-back-until-contact: tilt")).Split("tilt ")[1].Split(' ')[0], CultureInfo.InvariantCulture);
        Assert.InRange(tilt, -32, -25);
        AssertEndedWhereHeStands(run, "rearing");
    }

    private static void AssertEndedWhereHeStands((AiPickupActionResult Result, List<string> Log, List<RobotMessage> Sent) run, string why)
    {
        Assert.NotEqual(0u, run.Result.EngineResult ?? 0u);
        Assert.Contains("C2:dock-back-until-contact", run.Result.Detail);
        Assert.Contains(why, run.Result.Detail);
        Assert.Contains(run.Log, l => l.Contains("ending the attempt where he stands"));
        // no forward drive of any kind after the reverse, no wiggle, no extended back-on, no re-line-up
        Assert.DoesNotContain(run.Sent.OfType<AppendPathSegmentLine>(), p => p.Speed.SpeedMmps > 0);
        Assert.Single(run.Sent.OfType<AppendPathSegmentLine>());
        Assert.DoesNotContain(run.Log, l => l.Contains("seat wiggle") || l.Contains("continuing the engine backup") ||
            l.Contains("ramp-recovery-forward") || l.Contains("seat-retry-forward") || l.Contains("retry mount"));
    }

    /// <summary>Runs the live C2 mount to its reverse, then replays the recorded reverse. With completeAtEnd the path is
    /// reported done after the last replayed row (the budget spent without contacts).</summary>
    private static async Task<(AiPickupActionResult Result, List<string> Log, List<RobotMessage> Sent)> Reverse(Row[] rows, int untilMs, bool completeAtEnd)
    {
        using var f = new Fixture(preloadAnimations: true, pumpAnimations: true, sourceNvEmpty: true, keepNeedsFull: true,
            engineOptions: new CozmoEngineOptions
            {
                ResourcesPath = PickupPyramidNativeExecutionTests.Resources(), BlockPoolPath = "",
                C2 = new CozmoC2Settings { ChargerMemory = true, ChargerDock = true, DockIgnorePitch = true, DockBackUntilContact = true },
            });
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.X = 16; f.Motors();
        f.M.World.AddLocatedObject(new ObservableObject(4, ObjectType.Charger_Basic, ChargerGeometry.Markers)
        {
            Pose = new Pose3d(Rotation3d.Identity, new Vec3(180, 0, 0), parent: f.Robot.GetNativeOrigin(f.Robot.CurrentOriginId)),
            OriginId = f.Robot.CurrentOriginId, PoseState = PoseState.Known,
        });
        f.Motors();
        var owner = f.Robot;
        var charger = f.M.World.GetLocatedObjectById(4)!;
        uint stamp = owner.StoredState!.Timestamp;
        for (int i = 0; i < 3; i++)
        {
            charger.LastObservedTimestamp = stamp - (uint)(2 - i);
            owner.Engine.C2ChargerMemory.Observe(owner, charger, 4, owner.GetCheckedMainPose());
        }
        using var cancel = new CancellationTokenSource();
        var pending = f.Rig.Robot.Motion.QueueAiMountChargerAsync(4, cancel.Token);
        var root = Assert.IsType<NativeDriveToMountChargerRunner>(owner.ActionList.GetCurrentAction());
        root.Drive.Initialized = true;
        int mark = f.Rig.Mark();
        try
        {
            for (int i = 0; i < 100 && !f.Rig.SentSince(mark).OfType<DockWithObject>().Any(); i++)
            {
                f.Motors(RobotStatusFlag.IsBodyAccMode);
                f.Image((uint)(61000 + i), cube: true, cubeX: 180, markerObjectType: ObjectType.Charger_Basic);
                charger.LastObservedTimestamp = owner.StoredState!.Timestamp;
                owner.Engine.C2ChargerMemory.Observe(owner, charger, 4, charger.NativePose);
                await Task.Delay(1);
            }
            Assert.True(f.Rig.SentSince(mark).OfType<DockWithObject>().Count() == 1, string.Join("\n", f.Rig.Log.TakeLast(60)));
            // The firmware's marker alignment ends 65 mm in front of the dock point, as the recorded reverses began.
            f.X = 115; f.Y = 0; f.Yaw = 0; f.Motors(RobotStatusFlag.IsPickingOrPlacing);
            charger = f.M.World.GetLocatedObjectById(4)!;
            var alignedMain = owner.GetCheckedMainPose();
            double headingAtAlign = alignedMain.AngleAroundZ + Math.PI / 180;
            var alignedPosition = alignedMain.Translation + new Vec3(65 * Math.Cos(headingAtAlign), 65 * Math.Sin(headingAtAlign), 0);
            using (var alignedPose = new Pose3d(Rotation3d.FromAngleAxis((float)headingAtAlign, new Vec3(0, 0, 1)), alignedPosition, parent: owner.GetNativeOrigin(owner.CurrentOriginId))) charger.Pose = alignedPose;
            charger.LastObservedTimestamp = owner.StoredState!.Timestamp;
            f.Rig.Data(new PickAndPlaceResult { Field0 = owner.StoredState.Timestamp, Field1 = true });
            f.Motors();
            // Wait for the reverse: the first path segment with a negative speed (the square-up drive before it is forward).
            int Back(List<RobotMessage> sent) => sent.FindIndex(m => m is AppendPathSegmentLine p && p.Speed.SpeedMmps < 0);
            for (int i = 0; i < 300 && Back(f.Rig.SentSince(mark)) < 0; i++) { f.Motors(); await Task.Delay(1); }
            var before = f.Rig.SentSince(mark); int k = Back(before);
            Assert.True(k >= 0, string.Join("\n", f.Rig.Log.Where(l => l.Contains("C2:") || l.Contains("Mount")).TakeLast(60)));
            var line = (AppendPathSegmentLine)before[k];
            var reverse = before.Skip(k).OfType<ExecutePath>().First();
            int reverseMark = mark + k;
            Assert.InRange(Math.Sqrt(Math.Pow(line.XEndMm - line.XStartMm, 2) + Math.Pow(line.YEndMm - line.YStartMm, 2)), 239.99, 240.01);
            f.Rig.Data(new PathFollowingEvent { EventId = reverse.EventId, EventType = (byte)PathEventType.Started });
            var start = owner.GetCheckedMainPose().Translation; double heading = owner.GetCheckedMainPose().AngleAroundZ;
            float basePitch = rows[0].Pitch;
            foreach (var row in rows)
            {
                if (row.Ms > untilMs || pending.IsCompleted) break;
                f.X = (float)(start.X - row.BackMm * Math.Cos(heading)); f.Y = (float)(start.Y - row.BackMm * Math.Sin(heading));
                var state = f.Rig.MakeState(RobotStatusFlag.HeadInPos | RobotStatusFlag.LiftInPos | (RobotStatusFlag)(row.Status & (uint)RobotStatusFlag.IsOnCharger),
                    origin: owner.CurrentOriginId, frame: owner.PoseFrameId, x: f.X, y: f.Y, head: f.Head, liftAngle: f.Lift);
                state.Pose.Angle = f.Yaw; state.Pose.Pitch = row.Pitch - basePitch;
                state.LwheelSpeedMmps = row.Left; state.RwheelSpeedMmps = row.Right; state.Gyro = new GyroData { Z = row.GyroZ };
                f.Rig.Data(state); f.Rig.Tick(30);
                await Task.Delay(1);
            }
            if (completeAtEnd && !pending.IsCompleted)
                f.Rig.Data(new PathFollowingEvent { EventId = reverse.EventId, EventType = (byte)PathEventType.Completed });
            bool seated = rows.Any(r => (r.Status & (uint)RobotStatusFlag.IsOnCharger) != 0 && r.Ms <= untilMs);
            for (int i = 0; i < 400 && !pending.IsCompleted; i++)
            { f.Motors(seated ? RobotStatusFlag.IsOnCharger : 0); await Task.Delay(5); }
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            return (result, f.Rig.Log.ToList(), f.Rig.SentSince(reverseMark));
        }
        finally { cancel.Cancel(); f.Rig.Tick(); owner.ActionList.Clear(); owner.C2DockInFlight = false; }
    }
}
