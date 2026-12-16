using System.Text;
using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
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
        var action = await Robot.Motion.QueueAiMountChargerAsync(id, token).ConfigureAwait(false);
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
        CommandResult Fail(string reason)
        {
            Stage(reason);
            return new("not-admitted", false, null, null, reason, Report: new { stages });
        }
        var owner = engine.Robot;
        if (!engine.Options.C2.GoHome) return new("not-admitted", false, null, null, "C2:go-home disabled");
        if (owner?.NativeBehaviorRuntime is not { } runtime) return CommandResult.NotReady();
        bool Current() => ReferenceEquals(owner, engine.Robot) && !owner.Lifetime.Destroying && !runtime.IsRetired;
        bool LiveCharger()
        {
            if(engine.C2ChargerMemory.Get(owner) is not { Anchored:true } fused)return false;
            var obj=runtime.Manipulation?.World.GetLocatedObjectById(fused.WorldObjectId);
            if(!engine.Options.C2.ChargerDock)
                return obj is { IsLocated:true,Type:ObjectType.Charger_Basic } && obj.OriginId==owner.CurrentOriginId;
            using var fresh=CozmoMotion.C2CopyLiveDockPose(owner,obj);
            return fresh is not null;
        }
        // C2:room-frame: cross the room on the room map first, so the charger search and mount start close. Not when the
        // charger is in sight: robot session 2026-12-16 run 30 drove 33 cm away from the charger he had just seen, to
        // where his (drifted) room map put it.
        bool inSight;
        using (engine.EnterSynchronousOwner()) inSight = Current() && LiveCharger();
        if (inSight) Stage("charger in sight: going straight to it");
        else if (await RoomApproachCharger(Stage, token).ConfigureAwait(false) is { } roomStage) Stage(roomStage);
        async Task<string?> Scan(Func<bool> goal)
        {
            Stage("looking around in place with head down");
            // Host search policy: the native charger align compound sets head
            // zero at 0x0054E1C4..0x0054E270. Use the same native head action,
            // then eight bounded relative turn steps at native turn defaults.
            var lowered=await FromAction(Robot.Motion.QueueAiHeadAngleAsync(0,token)).ConfigureAwait(false);
            if(lowered.EngineResult!=0 || lowered.OwnerRetired==true)return "charger search head move failed: "+lowered.Detail;
            for(int step=0;step<8;step++)
            {
                Task<CommandResult> turn;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return "robot owner retired during charger search";
                    if(goal())return null;
                    if(Robot.Sensors.CliffDetectedByEvent || Robot.Sensors.CliffDetectedNow ||
                        Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads)return "charger search interrupted by physical state";
                    Stage($"charger search turn {step+1}/8");
                    turn=FromAction(Robot.Motion.QueueAiTurnInPlaceAsync(MathF.PI/4,TurnInPlaceAction.DefaultMaxSpeed,
                        TurnInPlaceAction.DefaultAccel,absolute:false,cancellationToken:token));
                }
                var result=await turn.ConfigureAwait(false);
                if(result.EngineResult!=0 || result.OwnerRetired==true)return "charger search turn failed: "+result.Detail;
                // Allow the normal camera/vision worker to publish the new view.
                await Task.Delay(TimeSpan.FromMilliseconds(500),token).ConfigureAwait(false);
            }
            using(engine.EnterSynchronousOwner())return Current() && goal()?null:"charger not observed during low-head sweep";
        }
        // Robot session 2026-12-16 run 29: the drive to the remembered viewing pose ended early, the trip home stopped at
        // "approach failed", and he sat facing boxes with the charger somewhere behind him. Not seeing the charger where
        // it was expected now means searching wider, not giving up: sweep here, back off for a wider view and sweep,
        // then cross to where his room map puts the charger and sweep there.
        async Task<string?> SearchWide(Func<bool> goal)
        {
            if (await Scan(goal).ConfigureAwait(false) is not { } first) return null;
            if (!Current()) return first;
            Stage("not seen here: backing off for a wider view");
            await RoomStraight(-150, token).ConfigureAwait(false);
            if (await Scan(goal).ConfigureAwait(false) is not { } second) return null;
            if (!Current()) return second;
            if (room.Room is { } rf && room.Current is { } cur)
            {
                var view = rf.ChargerRoom.Compose(new Cozmo.Room.Pose2(-170, 0, 0));
                if (cur.Pose.DistanceTo(view) > 200)
                {
                    Stage($"not seen: crossing to where my room map puts the charger ({view.X:F0}, {view.Y:F0})");
                    var go = await RoomGoTo((view.X, view.Y), view.Theta, true, TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
                    Stage(go.Arrived ? "room: there" : $"room: stopped ({go.StopReason}) after {go.DistanceMm:F0} mm");
                    if (await Scan(goal).ConfigureAwait(false) is not { } third) return null;
                    return third + " (searched three spots)";
                }
            }
            return second + " (searched two spots)";
        }
        Stage("locating charger");
        // A reaction (frustration after a miss, a bump) briefly refuses actions; wait it out rather than failing the trip home.
        if (!await WaitForActions(token).ConfigureAwait(false)) return Fail("a reaction kept hold of him for 8 s");
        if (!engine.Options.C2.ChargerDock || !engine.Options.C2.ChargerMemory) return Fail("charger dock and memory must be enabled");
        if (Robot.Sensors.OnChargerContacts) { Stage("already on charger"); return CommandResult.Confirmed(new { stages }); }
        // The outer lease covers the low-head search and remembered approach;
        // the nested native mount lease does not restore color between stages.
        using var exposure=Robot.CameraSettings.BeginC2Exposure(owner,docking:true);
        using var markerGray=Robot.CameraSettings.BeginC2MarkerGray(owner);
        if(!Current())return Fail("robot owner retired before charger search");
        if (GoHomeGoal(owner) is null && await SearchWide(() => GoHomeGoal(owner) is not null).ConfigureAwait(false) is { } failure)
            return Fail(failure);
        Task<CommandResult>? drive = null;
        uint origin;
        RoomPose? approachGoal=null;
        using (engine.EnterSynchronousOwner())
        {
            token.ThrowIfCancellationRequested();
            if (!Current()) return Fail("robot owner retired");
            origin = owner.CurrentOriginId;
            if (!LiveCharger())
            {
                if (GoHomeGoal(owner) is not { } goal) return Fail("charger map is unanchored");
                using var flat = new Pose3d(Mat3.AboutZ(goal.HeadingRad), new Vec3(goal.XMm, goal.YMm, 0));
                using var pre = ChargerGeometry.PreDockPose(flat);
                approachGoal=new RoomPose(pre.Translation.X,pre.Translation.Y,pre.AngleAroundZ);
                Stage("driving to remembered charger viewing pose");
                drive = FromAction(Robot.Motion.QueueAiGotoPoseAsync((float)pre.Translation.X,
                    (float)pre.Translation.Y, (float)pre.AngleAroundZ, token));
            }
        }
        if (drive is not null)
        {
            var result = await drive.ConfigureAwait(false);
            // A planner refusal (no path) returns with the planner's map context for the mind to read; an approach that
            // started and ended early searches wider from wherever it stopped.
            if (result.OwnerRetired == true || (result.EngineResult != 0 && PlannerRefused(result)))
            { Stage("approach failed: " + result.Detail); return result with { Report = new { stages, plannerContext = PlannerRefused(result) ? PlannerContext(owner,approachGoal) : null } }; }
            if (result.EngineResult != 0) Stage("approach to the remembered viewing pose ended early (" + result.Detail + "); searching from here");
        }
        Task<string?>? search = null;
        using (engine.EnterSynchronousOwner())
        {
            if (!Current() || owner.CurrentOriginId != origin) return Fail("robot or map origin changed during approach");
            if (!LiveCharger()) search = SearchWide(LiveCharger);
        }
        if (search is not null && await search.ConfigureAwait(false) is { } reason) return Fail(reason);
        Task<CommandResult> mount;
        using (engine.EnterSynchronousOwner())
        {
            token.ThrowIfCancellationRequested();
            if (!Current() || !LiveCharger()) return Fail("live charger unavailable for mounting");
            Stage("approaching and mounting live charger");
            mount = MountWithReport(engine.C2ChargerMemory.Get(owner)!.WorldObjectId, token);
        }
        var mounted = await mount.ConfigureAwait(false);
        Stage(Robot.Sensors.OnChargerContacts && Current() ? "charger contacts observed" : mounted.EngineResult == 0 && mounted.OwnerRetired != true ? "mounted" : "mount failed: " + mounted.Detail);
        var dock = mounted.Report as DockReport;
        return mounted with { Report = new { stages, contactTimestamp = dock?.ContactTimestamp,
            viewingEngineResult = dock?.ViewingEngineResult, plannerContext = dock?.PlannerContext ??
                (dock?.ViewingEngineResult is null && PlannerRefused(mounted) ? PlannerContext(owner, null) : null) } };
    }
}
