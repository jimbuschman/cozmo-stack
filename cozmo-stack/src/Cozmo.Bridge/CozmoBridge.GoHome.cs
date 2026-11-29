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
        var hazards=owner.Engine.RoomMap.Hazards(owner);
        uint? stamp=owner.StoredState?.Timestamp;
        return new { available=true,origin=pose.OriginId, points=points.Select(point=>new {
            point.label,point.x,point.y,
            nativeCells=map.Tree.CaptureTimedCells(point.x,point.y,100).Select(c=>new { type=c.Type.ToString(),bounds=Bounds(c.Bounds),lastTimestamp=c.Last,ageMs=stamp.HasValue?(uint?)unchecked(stamp.Value-c.Last):null }).ToArray(),
            rememberedHazards=hazards.Where(h=>h.CurrentPolygon is { } polygon && polygon.Any(v=>Math.Abs(v.X-point.x)<=100 && Math.Abs(v.Y-point.y)<=100)).ToArray()
        }).ToArray() };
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
        bool LiveCharger() => engine.C2ChargerMemory.Get(owner) is { Anchored: true } fused &&
            runtime.Manipulation?.World.GetLocatedObjectById(fused.WorldObjectId) is { IsLocated: true, Type: ObjectType.Charger_Basic } obj &&
            obj.OriginId == owner.CurrentOriginId;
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
        Stage("locating charger");
        if (!engine.Options.C2.ChargerDock || !engine.Options.C2.ChargerMemory) return Fail("charger dock and memory must be enabled");
        if (Robot.Sensors.OnChargerContacts) { Stage("already on charger"); return CommandResult.Confirmed(new { stages }); }
        if (GoHomeGoal(owner) is null && await Scan(() => GoHomeGoal(owner) is not null).ConfigureAwait(false) is { } failure)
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
            if (result.EngineResult != 0 || result.OwnerRetired == true)
            { Stage("approach failed: " + result.Detail); return result with { Report = new { stages, plannerContext = PlannerRefused(result) ? PlannerContext(owner,approachGoal) : null } }; }
        }
        Task<string?>? search = null;
        using (engine.EnterSynchronousOwner())
        {
            if (!Current() || owner.CurrentOriginId != origin) return Fail("robot or map origin changed during approach");
            if (!LiveCharger()) search = Scan(LiveCharger);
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
