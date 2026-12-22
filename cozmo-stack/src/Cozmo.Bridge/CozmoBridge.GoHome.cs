using System.Text;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Cozmo.Robot.Behavior;
using RoomPose2 = Cozmo.Room.Pose2;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    // docs/go-home-plan.md (operator-approved 2026-12-20): the map drives him to the staging spot, the marker docks him,
    // any failure goes back to the staging spot, and after three tries he reports. Nothing else.
    /// <summary>The staging spot: 170 mm out in front of the charger on its axis, facing it (seed 301: 8/8 marker sightings there).</summary>
    internal const double StagingMm = 170;
    /// <summary>Step 5: straight ahead, then 25 and 50 deg either side (the camera sees about 58 deg across).</summary>
    internal static readonly double[] StagingLookDeg = [0, 25, -25, -50, 50];
    /// <summary>Lift height for looks when the lift is in the camera's view: the top, so a lift-mounted light clears it.</summary>
    internal const float GoHomeLookLiftMm = 92;
    /// <summary>Head angle for looks: level, as the engine's charger align sets it (0x0054E1C4..0x0054E270).</summary>
    internal const float GoHomeLookHeadRad = 0;
    internal const double GoHomeLookHeadToleranceRad = 3 * Math.PI / 180;
    /// <summary>The localizer's "lost" line (RoomLocalizer.UncertainPosMm): within it he is placed well enough to drive to the staging spot.</summary>
    internal const double LostSigmaMm = 250;
    /// <summary>A still settle (300 ms) plus one processed frame (400 ms) and the engine's map, as relocalize waits.</summary>
    internal static readonly TimeSpan GoHomeLookPause = TimeSpan.FromMilliseconds(1100);
    /// <summary>Darker fixed settings tried at each staging view when the automatic one shows no marker (S1, 2026-12-22:
    /// lit marker at 252-255 at 67 ms / gain 3.98). Trip 1 that day: seen at 10 ms on all three tries, never at 67 ms.</summary>
    internal static readonly (int ExposureMs, float Gain)[] StagingLookExposures = [(10, 2f), (20, 2f)];
    /// <summary>Wait after a fixed setting is sent before judging the view: the camera takes it within a few frames,
    /// then one processed frame (about 400 ms) has to reach the charger finder.</summary>
    internal static readonly TimeSpan StagingExposureSettle = TimeSpan.FromMilliseconds(900);
    /// <summary>The cliff reaction (stop, "huh", back away) takes a few seconds; seed 291 trial 2's ran about 6 s.</summary>
    internal static readonly TimeSpan GoHomeCliffWait = TimeSpan.FromSeconds(20);

    // Our C2 policy selects goals. DriveToPose and the charger's pre-dock goal
    // (0x005592E8..0x005592FE, 0x004E9FE4..0x004EA058) own the approach.
    internal static RoomPose? GoHomeGoal(EngineRobot owner)
    {
        var engine = owner.Engine;
        if (engine.C2ChargerMemory.Get(owner) is { Anchored: true } fused)
            return new(fused.XMm, fused.YMm, fused.HeadingRad);
        if (!engine.Options.C2.MapReanchor) return null;
        foreach (var layer in engine.RoomMap.Snapshot(owner).Where(layer => layer.Anchored))
            if (layer.ToCurrent is { } transform &&
                layer.Landmarks.FirstOrDefault(o => o.Type == ObjectType.Charger_Basic) is { } charger)
                return transform.Apply(charger.Pose);
        return null;
    }

    // Host diagnostic: capture the native map cells and C2 overlay separately
    // rather than changing collision semantics (native ray 0x0068176E).
    private static bool PlannerRefused(CommandResult result)=>result.EngineResult==0x03000013u ||
        result.Detail?.Contains("03000013",StringComparison.Ordinal)==true;

    // LLM host response limits only. The native planner/map and every hazard
    // remain unchanged; only the diagnostic view over 0x0068176E is bounded.
    internal const int PlannerDetailLimit=16;
    internal const int PlannerContextByteLimit=8*1024;
    private const double PlannerContextRadius=100;
    private sealed record PlannerCellDetail(MemoryMapContentType Type,double[] Bounds,uint? LastTimestamp,
        long? AgeMs,uint? ObjectId,uint? Origin,bool Remembered);

    private static double PlannerDistance(double[] bounds,double x,double y)
    {
        double dx=Math.Max(0,Math.Max(bounds[0]-x,x-bounds[2]));
        double dy=Math.Max(0,Math.Max(bounds[1]-y,y-bounds[3]));
        return dx*dx+dy*dy;
    }

    private object PlannerContext(EngineRobot owner,RoomPose? goal)
    {
        using var read=Robot.Engine.EnterSynchronousOwner();
        using var poses=Robot.LocalizationWorld.EnterPoseMutation();
        var pose=ReadWorldPose();
        var map=Robot.LocalizationWorld.Maps.Current;
        if(!ReferenceEquals(owner,Robot.Engine.Robot)||pose is null||map is null)return new { available=false };
        var points=new List<(string label,double x,double y)>{("start",pose.XMm,pose.YMm)};
        if(goal is { } g)points.Add(("requested approach",g.XMm,g.YMm));
        if(GoHomeGoal(owner) is { } charger)
        {
            using var flat=new Pose3d(Mat3.AboutZ(charger.HeadingRad),new Vec3(charger.XMm,charger.YMm,0));
            using var pre=ChargerGeometry.PreDockPose(flat);
            points.Add(("pre-dock",pre.Translation.X,pre.Translation.Y));
        }
        var hazards=owner.Engine.RoomMap.Hazards(owner,forPlanning:true);
        uint? stamp=owner.StoredState?.Timestamp;
        // Share a single 16-item budget across the start, requested goal and
        // optional pre-dock point, so adding a diagnostic point cannot expand
        // the reply unboundedly. Preserve complete local counts before selection.
        var inputs=points.Select(point=>
        {
            var cells=map.Tree.CaptureTimedCells(point.x,point.y,PlannerContextRadius).Select(c=>
                new PlannerCellDetail(c.Type,[c.Bounds.MinX,c.Bounds.MinY,c.Bounds.MaxX,c.Bounds.MaxY],c.Last,
                    stamp.HasValue?(long?)unchecked(stamp.Value-c.Last):null,null,null,false)).ToArray();
            var nearby=hazards.Where(h=>h.CurrentPolygon is { Length:>0 }).Select(h=>
            {
                var p=h.CurrentPolygon!;
                // An AABB is diagnostic only: explicitly label it bounds, not
                // an abbreviated footprint or the actual collision geometry.
                return new PlannerCellDetail(h.Type,[p.Min(v=>v.X),p.Min(v=>v.Y),p.Max(v=>v.X),p.Max(v=>v.Y)],
                    null,h.AgeMs,h.ObjectId,h.Origin.Id,true);
            }).Where(h=>h.Bounds[0]<=point.x+PlannerContextRadius && h.Bounds[2]>=point.x-PlannerContextRadius &&
                h.Bounds[1]<=point.y+PlannerContextRadius && h.Bounds[3]>=point.y-PlannerContextRadius).ToArray();
            var sorted=cells.Concat(nearby).OrderByDescending(c=>MemoryMapTypes.BlocksTheRobot(c.Type))
                .ThenBy(c=>PlannerDistance(c.Bounds,point.x,point.y)).ThenBy(c=>c.AgeMs??long.MaxValue)
                .ThenBy(c=>c.Type).ThenBy(c=>c.Remembered).ToArray();
            return new { point, sorted, nativeCount=cells.Length, rememberedCount=nearby.Length,
                countsByType=cells.GroupBy(c=>c.Type).ToDictionary(g=>g.Key.ToString(),g=>g.Count()),
                rememberedCountsByType=nearby.GroupBy(c=>c.Type).ToDictionary(g=>g.Key.ToString(),g=>g.Count()) };
        }).ToArray();
        for(int detail=PlannerDetailLimit;;detail/=2)
        {
            var summaries=inputs.Select((input,index)=>
            {
                int share=detail/points.Count+(index<detail%points.Count?1:0);
                var selected=input.sorted.Take(share).ToArray();
                var native=selected.Where(c=>!c.Remembered).Select(c=>new { type=c.Type.ToString(),c.Bounds,c.LastTimestamp,c.AgeMs }).ToArray();
                var retained=selected.Where(c=>c.Remembered).Select(c=>new { type=c.Type.ToString(),c.Bounds,c.Origin,c.ObjectId,c.AgeMs }).ToArray();
                return new { input.point.label,input.point.x,input.point.y,nativeCells=native,rememberedHazards=retained,
                    input.countsByType,input.rememberedCountsByType,
                    omitted=new { nativeCells=input.nativeCount-native.Length,rememberedHazards=input.rememberedCount-retained.Length } };
            }).ToArray();
            var context=JsonSerializer.SerializeToElement(new { available=true,origin=pose.OriginId,
                detailLimit=detail,radiusMm=PlannerContextRadius,points=summaries },Json);
            // Counts-only has a fixed maximum of three points and eleven
            // enum keys per source, and therefore always fits this budget.
            if(detail==0 || Encoding.UTF8.GetByteCount(context.GetRawText())<=PlannerContextByteLimit)return context;
        }
    }

    private sealed record DockReport(uint? ViewingEngineResult, object? PlannerContext, uint? ContactTimestamp);

    private async Task<CommandResult> MountWithReport(uint id, CancellationToken token)
    {
        var owner = Robot.Engine.Robot;
        AiPickupActionResult action;
        RoomDockBegin();
        try { action = await Robot.Motion.QueueAiMountChargerAsync(id, token).ConfigureAwait(false); }
        finally { RoomDockEnd(); }
        var result = CommandResult.Action(action.Admitted, action.EngineResult, action.Detail, action.OwnerRetired)
            with { OwnedCompletionTag = action.PublishedCompletionTag };
        var failed = action.DockViewingFailure;
        if (failed is null && action.ConfirmedDockContactTimestamp is null) return result;
        object? context = failed is { Result: 0x03000013 } view && owner?.CurrentOriginId == view.Origin
            ? PlannerContext(owner, view.Goal) : null;
        return result with { Status = action.ConfirmedDockContactTimestamp.HasValue ? "confirmed" : result.Status,
            Report = new DockReport(failed?.Result, context, action.ConfirmedDockContactTimestamp) };
    }

    private async Task<CommandResult> GoHome(CancellationToken token)
    {
        var engine = Robot.Engine;
        var stages = new List<string>();
        void Stage(string detail)
        {
            stages.Add(detail);
            Add("go-home-stage", new { stage = detail });
            engine.EmitStackLog(CozmoC2Settings.GoHomeName + ": " + detail);
        }
        var owner = engine.Robot;
        if (!engine.Options.C2.GoHome) return new("not-admitted", false, null, null, "C2:go-home disabled");
        if (owner?.NativeBehaviorRuntime is not { } runtime) return CommandResult.NotReady();
        // Step 1, get ready: the camera set up to see (auto exposure unless a caller hand-set it), mood reactions held,
        // Freeplay parked for the whole trip, and the docking camera leases the native mount uses.
        Stage(GoHomeCameraSetup());
        using var moodLock = GoHomeReactionLock(owner);
        IDisposable? parked;
        using (engine.EnterSynchronousOwner()) parked = ReferenceEquals(owner, engine.Robot) && !runtime.IsRetired ? runtime.BeginAiCommand() : null;
        using var parkedLease = parked;
        using var exposure = Robot.CameraSettings.BeginC2Exposure(owner, docking: true);
        using var markerGray = Robot.CameraSettings.BeginC2MarkerGray(owner);
        var steps = new GoHomeSteps(this, owner, runtime, Stage, token);
        GoHomeOutcome outcome;
        try { outcome = await GoHomePlan.RunAsync(steps, token).ConfigureAwait(false); }
        finally { steps.ReleaseMarker(); }
        Stage(outcome.Detail);
        var report = new { stages, outcome = outcome.Kind, tries = outcome.Tries, facts = outcome.Facts, plannerContext = outcome.PlannerContext };
        return outcome.Docked ? CommandResult.Confirmed(report) : new("failed", true, null, null, outcome.Detail, Report: report);
    }

    /// <summary>The robot side of each step of docs/go-home-plan.md; the sequence is <see cref="GoHomePlan.RunAsync"/>.</summary>
    private sealed class GoHomeSteps(CozmoBridge b, EngineRobot owner, NativeBehaviorRuntime runtime, Action<string> stage, CancellationToken token) : IGoHomeSteps
    {
        private CozmoRobot Robot => b.Robot;
        private bool Current() => ReferenceEquals(owner, Robot.Engine.Robot) && !owner.Lifetime.Destroying && !runtime.IsRetired;
        public void Stage(string detail) => stage(detail);
        public object? PlannerContext { get; private set; }

        /// <summary>A fresh, live charger marker in the current origin: what the mount docks from. With C2:charger-memory
        /// the fused charger; without it (baseline) any charger the engine has located, as its own mount uses.</summary>
        private bool LiveCharger() => LiveChargerId() is not null;
        private uint? LiveChargerId()
        {
            using var _ = Robot.Engine.EnterSynchronousOwner();
            if (!Current() || runtime.Manipulation?.World is not { } world) return null;
            var candidates = Robot.Engine.Options.C2.ChargerMemory
                ? Robot.Engine.C2ChargerMemory.Get(owner) is { Anchored: true } fused ? [fused.WorldObjectId] : Array.Empty<uint>()
                : world.LocatedObjects.Where(o => o.Type == ObjectType.Charger_Basic).Select(o => o.ObjectId).ToArray();
            foreach (uint id in candidates)
            {
                using var fresh = CozmoMotion.C2CopyLiveDockPose(owner, world.GetLocatedObjectById(id));
                if (fresh is not null) return id;
            }
            return null;
        }
        /// <summary>The live charger's pose in his current origin, for the staging drive without room map or charger memory.</summary>
        private RoomPose? LiveChargerPose()
        {
            if (LiveChargerId() is not { } id || runtime.Manipulation?.World is not { } world) return null;
            using var flat = CozmoMotion.C2CopyLiveDockPose(owner, world.GetLocatedObjectById(id));
            return flat is null ? null : new RoomPose(flat.Translation.X, flat.Translation.Y, flat.AngleAroundZ);
        }
        private bool Placed => b.room.Room is not null && b.room.Current is { } c && c.SigmaPos <= LostSigmaMm;

        // Camera set up before each look (docs/docking-design.md rule 3): reactions done, head level, lift raised only
        // when it is in the camera's view (operator 2026-12-19).
        private async Task PrepareLook()
        {
            await b.WaitForActions(token).ConfigureAwait(false);
            if (Robot.Sensors.HeadAngleRad is { } head && Math.Abs(head - GoHomeLookHeadRad) > GoHomeLookHeadToleranceRad)
            {
                bool ok = await b.RoomHead(GoHomeLookHeadRad, token).ConfigureAwait(false);
                Stage(FormattableString.Invariant($"head {(ok ? "put back" : "could not be put back")} from {head * 180 / Math.PI:F0} deg to level to look"));
            }
            if (Robot.Sensors.LiftHeightMm is { } lift && lift < GoHomeLookLiftMm - 5 && b.LiftInViewNow() == true)
            {
                var raised = await Robot.Motion.QueueAiLiftHeightAsync(GoHomeLookLiftMm, token).ConfigureAwait(false);
                Stage(raised.EngineResult == 0 ? $"lift at {lift:F0} mm was in the camera's view: raised to {GoHomeLookLiftMm:F0} mm to look"
                    : $"could not raise lift from {lift:F0} mm: {raised.Detail}");
            }
        }

        public bool OnCharger => Robot.Sensors.OnChargerContacts;

        /// <summary>No room map yet: the charger pose in his current engine origin is the only placement there is.</summary>
        private bool EngineCharger() { using (Robot.Engine.EnterSynchronousOwner()) return Current() && GoHomeGoal(owner) is not null; }

        // Step 2.
        public string? NotPlaced()
        {
            if (Placed || LiveCharger()) return null;
            if (b.room.Room is null) return EngineCharger() ? null : "no room map yet and no charger pose in his current origin";
            return b.room.Current is { } c
                ? FormattableString.Invariant($"unsure where he is (sigma {c.SigmaPos:F0} mm, past the {LostSigmaMm:F0} mm 'lost' line)")
                : "no room position";
        }

        // Step 3: one turn round where he stands. Each pause lets a still frame through to the charger finder and, when the
        // room is bright enough, to the keyframe matcher (CozmoBridge.Room OnRoomFrame).
        public async Task<string?> LookOnceAsync()
        {
            await PrepareLook().ConfigureAwait(false);
            // The same darker settings as the staging look (10 trips, 2026-12-22: with his light on the automatic 67 ms
            // never showed the marker, and the two trips that started lost looked round at 67 ms only). Each view is
            // judged at the automatic setting first, which his map's views need, then at the darker ones for the charger.
            var cs = Robot.CameraSettings;
            bool bracket = cs.AutoExposureEnabled;
            (int ExposureMs, float Gain) auto = (cs.CurrentExposureMs, cs.CurrentGain);
            try
            {
                for (int k = 0; k < 8; k++)
                {
                    await Task.Delay(GoHomeLookPause, token).ConfigureAwait(false);
                    if (Placed || LiveCharger() || (b.room.Room is null && EngineCharger())) { Stage(LiveCharger() ? "charger seen during the look" : "placed again during the look"); return null; }
                    if (b.PhysicalStop() is { } stop) return "look stopped: " + stop;
                    if (bracket)
                    {
                        foreach (var setting in StagingLookExposures)
                        {
                            cs.SetAndDisableAutoExposure((ushort)setting.ExposureMs, setting.Gain);
                            await Task.Delay(StagingExposureSettle, token).ConfigureAwait(false);
                            if (!LiveCharger()) continue;
                            // One more still moment at this setting so his map gets the sighting too.
                            await Task.Delay(StagingExposureSettle, token).ConfigureAwait(false);
                            Stage(FormattableString.Invariant($"charger seen during the look at a fixed {setting.ExposureMs} ms, gain {setting.Gain:0.##}"));
                            return null;
                        }
                        cs.SetAndDisableAutoExposure((ushort)auto.ExposureMs, auto.Gain);
                    }
                    if (!await b.RoomTurn(Math.PI / 4, token).ConfigureAwait(false) && b.PhysicalStop() is { } halted) return "look stopped: " + halted;
                }
                await Task.Delay(GoHomeLookPause, token).ConfigureAwait(false);
                if (Placed || LiveCharger() || (b.room.Room is null && EngineCharger())) return null;
            }
            finally
            {
                if (bracket) using (Robot.Engine.EnterSynchronousOwner()) cs.EnableAutoExposure(true);
            }
            string views = b.roomLastStep?.Outcome.StartsWith("too dark", StringComparison.Ordinal) == true
                ? $"his views were too dark for his map (brightness {b.roomLastLight})" : "no place he knows matched";
            return $"looked all the way round once: charger not seen, {views}";
        }

        // Step 4: the room map takes him to the staging spot; with no room placement but a live marker, the engine's
        // pre-dock pose for that marker is the same spot.
        public async Task<string?> DriveToStagingAsync()
        {
            await b.WaitForActions(token).ConfigureAwait(false);
            if (Placed && b.room.Room is { } rf && b.room.Current is { } cur)
            {
                var view = rf.ChargerRoom.Compose(new RoomPose2(-StagingMm, 0, 0));
                Stage(FormattableString.Invariant($"driving to the staging spot ({view.X:F0}, {view.Y:F0}) facing the charger, from ({cur.Pose.X:F0}, {cur.Pose.Y:F0}), sigma {cur.SigmaPos:F0} mm"));
                if (Interlocked.CompareExchange(ref b.roomNavBusy, 1, 0) != 0) return "another room move is running";
                try
                {
                    var go = await b.RoomGoTo((view.X, view.Y), view.Theta, true, TimeSpan.FromSeconds(90), token, onBestGuess: true).ConfigureAwait(false);
                    return go.Arrived ? null : $"staging spot not reached: {go.StopReason} after {go.DistanceMm:F0} mm";
                }
                finally { Volatile.Write(ref b.roomNavBusy, 0); }
            }
            Task<CommandResult> drive;
            RoomPose stagingGoal;
            using (Robot.Engine.EnterSynchronousOwner())
            {
                if (!Current()) return "robot owner retired";
                if ((GoHomeGoal(owner) ?? LiveChargerPose()) is not { } goal) return "staging spot not reached: no room placement and no charger pose";
                using var flat = new Pose3d(Mat3.AboutZ(goal.HeadingRad), new Vec3(goal.XMm, goal.YMm, 0));
                using var pre = ChargerGeometry.PreDockPose(flat);
                stagingGoal = new(pre.Translation.X, pre.Translation.Y, pre.AngleAroundZ);
                Stage("driving to the staging spot from the charger pose in his current origin (no room map)");
                drive = FromAction(Robot.Motion.QueueAiGotoPoseAsync((float)pre.Translation.X, (float)pre.Translation.Y, (float)pre.AngleAroundZ, token));
            }
            var r = await drive.ConfigureAwait(false);
            if (r.EngineResult == 0 && r.OwnerRetired != true) return null;
            if (PlannerRefused(r) && Current()) PlannerContext = b.PlannerContext(owner, stagingGoal);
            return FormattableString.Invariant($"staging spot not reached: {r.Detail} (engine result 0x{r.EngineResult ?? 0:X8})");
        }

        // Step 5.
        public async Task<string?> LookAtStagingAsync()
        {
            await PrepareLook().ConfigureAwait(false);
            // S1 (2026-12-22): from this spot, in a dark room with his light on, auto exposure sits at its maximum
            // (67 ms, gain 3.98) because the frame as a whole is dark, and the lit marker is at 252-255: 0 reads in
            // 1,876 frames. Nothing turns the exposure down for a bright subject in a dark frame. So when the view at
            // the automatic setting shows no marker, try darker fixed settings before turning away (Vector cycles
            // exposure the same way when it cannot see its charger). A caller's hand-set exposure is left alone.
            var cs = Robot.CameraSettings;
            bool bracket = cs.AutoExposureEnabled;
            (int ExposureMs, float Gain) found = (cs.CurrentExposureMs, cs.CurrentGain);
            void Fixed((int ExposureMs, float Gain) s) => cs.SetAndDisableAutoExposure((ushort)s.ExposureMs, s.Gain);
            try
            {
                double at = 0;
                bool first = true;
                foreach (double deg in StagingLookDeg)
                {
                    if (deg != at)
                    {
                        if (b.PhysicalStop() is { } stop) return "look stopped: " + stop;
                        await b.RoomTurn((deg - at) * Math.PI / 180, token).ConfigureAwait(false);
                        at = deg;
                        await PrepareLook().ConfigureAwait(false);
                    }
                    // After the first view the camera is on the last darker setting: put the automatic one back first.
                    if (bracket && !first) Fixed(found);
                    first = false;
                    await Task.Delay(GoHomeLookPause, token).ConfigureAwait(false);
                    if (LiveCharger()) { Stage(FormattableString.Invariant($"marker seen {deg:+0;-0;0} deg from straight ahead")); HoldMarker(); return null; }
                    if (!bracket) continue;
                    foreach (var setting in StagingLookExposures)
                    {
                        Fixed(setting);
                        await Task.Delay(StagingExposureSettle, token).ConfigureAwait(false);
                        if (!LiveCharger()) continue;
                        Stage(FormattableString.Invariant($"marker seen {deg:+0;-0;0} deg from straight ahead at a fixed {setting.ExposureMs} ms, gain {setting.Gain:0.##} (not seen at the automatic {found.ExposureMs} ms, gain {found.Gain:0.##})"));
                        HoldMarker();
                        return null;
                    }
                }
                if (bracket) Fixed(found);
                return bracket ? "looked straight ahead and 25 and 50 deg either side, each at the automatic exposure and the darker ones"
                    : "looked straight ahead and 25 and 50 deg either side";
            }
            finally
            {
                // Auto exposure is switched back on from the setting in force. When the marker was seen, HoldMarker has
                // already put exposure under the marker hold, so it does not climb back (trip 1, 2026-12-22: the native
                // meter went 10, 18, 32, 58, 67 ms in 5 s and the marker was lost on the way in, all three tries).
                if (bracket) using (Robot.Engine.EnterSynchronousOwner()) cs.EnableAutoExposure(true);
            }
        }

        // S3: from the moment the staging look sees the marker until the mount ends, exposure follows the marker's bright
        // side (Cozmo.Robot.Vision.C2MarkerHold) and is kept when the marker is out of view.
        private IDisposable? markerHold;
        private void HoldMarker() { markerHold?.Dispose(); markerHold = Robot.CameraSettings.BeginC2MarkerHold(owner); }
        public void ReleaseMarker() => Interlocked.Exchange(ref markerHold, null)?.Dispose();

        // Step 6: the native mount (square up, turn, back on, contacts) from the marker he has just seen.
        public async Task<GoHomeMount> DockFromMarkerAsync()
        {
            try { return await DockFromMarkerCore().ConfigureAwait(false); }
            finally { ReleaseMarker(); }
        }
        private async Task<GoHomeMount> DockFromMarkerCore()
        {
            Task<CommandResult> mount;
            using (Robot.Engine.EnterSynchronousOwner())
            {
                if (!Current()) return new(false, true, "robot owner retired");
                if (LiveChargerId() is not { } id) return new(false, false, "marker out of sight before the mount");
                mount = b.MountWithReport(id, token);
            }
            var mounted = await mount.ConfigureAwait(false);
            bool docked = Robot.Sensors.OnChargerContacts && Current();
            Stage(docked ? "charger contacts observed" : "mount failed: " + mounted.Detail);
            if ((mounted.Report as DockReport)?.PlannerContext is { } planner) PlannerContext = planner;
            return new(docked, !docked && (mounted.OwnerRetired == true || token.IsCancellationRequested || !Current()), mounted.Detail ?? "");
        }

        // Step 7 (seed 291 trial 2: the native mount's forward re-position off the ramp met a cliff, and the cliff
        // reaction's back-up then seated him).
        public async Task<GoHomeCliff?> WaitOutCliffAsync()
        {
            bool Cliffy() { using (Robot.Engine.EnterSynchronousOwner()) return Current() && (Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow || owner.C2CliffHoldActive); }
            if (!Cliffy()) return null;
            Stage("a cliff stopped him; waiting for the cliff reaction to finish");
            for (int i = 0; i < GoHomeCliffWait.TotalMilliseconds / 200 && Cliffy(); i++) await Task.Delay(200, token).ConfigureAwait(false);
            await b.WaitForActions(token).ConfigureAwait(false);
            if (Robot.Sensors.OnChargerContacts && Current()) return new(true, "seated by the cliff reaction's back-up");
            if (Cliffy()) return new(false, FormattableString.Invariant($"a cliff was still detected after {GoHomeCliffWait.TotalSeconds:F0} s: not driving over it"));
            Stage("cliff cleared: going on");
            return null;
        }

        public object Facts()
        {
            var cam = b.CameraState();
            var here = b.room.Current;
            return new
            {
                camera = new { autoExposure = cam.Auto, exposureMs = cam.ExposureMs, gain = cam.Gain },
                brightness = b.roomLastLight >= 0 ? b.roomLastLight : (int?)null,
                views = b.roomLastStep?.Outcome,
                liftMm = Robot.Sensors.LiftHeightMm is { } l ? Math.Round(l) : (double?)null,
                liftInView = b.LiftInViewNow(),
                headDeg = Robot.Sensors.HeadAngleRad is { } h ? Math.Round(h * 180 / Math.PI, 1) : (double?)null,
                room = b.room.Snapshot().State.ToString(),
                sigmaMm = here is { } c ? Math.Round(c.SigmaPos) : (double?)null,
                roomPose = RoomPoseView(here?.Pose),
            };
        }
    }
}
