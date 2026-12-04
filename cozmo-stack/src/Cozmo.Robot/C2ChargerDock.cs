using System.Diagnostics;
using Cozmo.Protocol;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

public sealed partial class CozmoMotion
{
    // C2 policy (not engine behavior): three distinct accepted sightings,
    // concentrated headings and a fresh, square-on current-origin marker view.
    // The angle bound is the existing native pre-action tolerance at 0x00558C80 /
    // 0x005513B0 (0x3E060A92); requiring it as a viewing gate is our extension.
    internal const int C2DockMinimumSightings = 3, C2DockMaximumAttempts = 3;
    internal const uint C2DockFreshnessMs = 2000;
    internal static readonly TimeSpan C2DockObservationTimeout = TimeSpan.FromSeconds(5);
    private static double C2DockAngle => DriveToObjectAction.PreActionAngleToleranceRad;

    private sealed class DockTrace
    {
        internal uint? ViewingAgeMs, MountAgeMs;
        internal string Describe() => $"viewingSource={(ViewingAgeMs.HasValue?"live-native":"none")} viewingAgeMs={ViewingAgeMs?.ToString()??"n/a"} mountSource={(MountAgeMs.HasValue?"live-native":"none")} mountAgeMs={MountAgeMs?.ToString()??"n/a"}";
    }

    private async Task<AiPickupActionResult> QueueC2MountChargerAsync(uint chargerId,
        PathMotionProfile? profile, CancellationToken cancel, DockTrace trace)
    {
        var engine=_robot.Engine;
        EngineRobot owner;
        NativeBehaviorRuntime runtime;
        ManipulationSystem manipulation;
        BehaviorManager manager;
        IDisposable? activity=null;
        string lockId=CozmoC2Settings.ChargerDockName+":"+Guid.NewGuid().ToString("N");
        bool acquired=false;
        AiPickupActionResult? last=null;
        bool Current() => AiOwnerReady(engine,owner) && ReferenceEquals(owner.NativeBehaviorRuntime,runtime)
            && !runtime.IsRetired && ReferenceEquals(owner.BehaviorManagerOwner,manager);
        AiPickupActionResult Fail(string reason,bool retired=false)
        {
            string detail=CozmoC2Settings.ChargerDockName+": "+reason;
            engine.EmitStackLog(detail);
            return last is null ? new(false,null,detail,retired) :
                last with { Detail=detail+"; last native mount: "+last.Detail, OwnerRetired=retired||last.OwnerRetired };
        }
        // Native lock table 0x00C55A21 covers index8 only; extending index20
        // through 0x005A27F6/0x005A3A52 is deliberate C2 policy, not native change.
        using(engine.EnterSynchronousOwner())
        {
            if(chargerId>int.MaxValue)return new(false,null,"Object ID must be a nonnegative signed world ID");
            if(cancel.IsCancellationRequested)return new(false,null,"Request cancelled before admission");
            if(engine.Robot is not { } original || !AiOwnerReady(engine,original) ||
                original.NativeBehaviorRuntime is not { IsRetired:false } liveRuntime ||
                liveRuntime.Manipulation is not { } m || original.BehaviorManagerOwner is not { } liveManager)
                return new(false,null,"Robot is not ready for an action");
            owner=original; runtime=liveRuntime; manipulation=m; manager=liveManager;
            if(owner.ActionList.ExternalActionsDisabled)return new(false,null,"External actions are disabled by a reaction");
            if(!engine.Options.C2.ChargerMemory)return Fail("charger-memory extension is disabled");
            if(owner.C2DockInFlight)return Fail("another charger docking command is already in progress");
            if(C2DockUnsafe(owner,manager) is { } unsafeReason)return Fail(unsafeReason);
            owner.C2DockInFlight=true;
        }
        try
        {
            using(engine.EnterSynchronousOwner())
            {
                if(!Current())return Fail("robot owner retired before admission",true);
                if(cancel.IsCancellationRequested)return Fail("cancelled before admission");
                activity=runtime.BeginAiCommand(); // keep Freeplay parked through all stages
                if(!Current())return Fail("robot owner retired while parking activity",true);
                var flags=new bool[BehaviorManager.TriggerCount];
                flags[(int)ReactionTrigger.UnexpectedMovement]=true;
                acquired=true;
                manager.DisableReactionsWithLock(lockId,flags);
                if(!Current())return Fail("robot owner retired while locking the dock reaction",true);
                engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: UnexpectedMovement lock held; cliff detection remains enabled");
            }

            for(int attempt=1;attempt<=C2DockMaximumAttempts;attempt++)
            {
                Task<AiHeadActionResult>? viewAction=null;
                RoomPose viewingGoal = default;
                uint viewingOrigin = 0;
                uint? observedAfter=null;
                bool closeIn=false;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return Fail("robot owner retired before attempt "+attempt,true);
                    if(cancel.IsCancellationRequested)return Fail("cancelled before attempt "+attempt);
                    if(C2DockUnsafe(owner,manager) is { } unsafeReason)return Fail(unsafeReason);
                    if(owner.ActionList.ExternalActionsDisabled)return Fail("external actions disabled by a reaction");
                    if (last is not null && _robot.Sensors.OnChargerContacts)
                        return last with { ConfirmedDockContactTimestamp = owner.StoredState?.Timestamp,
                            Detail = last.Detail + "; charger contacts confirmed before retry" };
                    using var mutation=manipulation.World.EnterPoseMutation();
                    string? reason=C2DockReadiness(owner,manipulation,chargerId);
                    closeIn=C2CanUseCloseInMount(owner,manipulation,chargerId);
                    if(!closeIn && (attempt>1 || reason is not null))
                    {
                        using var viewing=C2CopyViewingGoal(owner,manipulation,chargerId,out var age);
                        trace.ViewingAgeMs=age;
                        if(viewing is null)return Fail("no fresh current-origin charger sighting for a viewing approach (memory only or unavailable); drive to view first");
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: attempt {attempt} viewing approach ({reason??"re-observe after prior failure"})");
                        if(!Current())return Fail("owner retired before viewing approach",true);
                        uint tag=AllocateAiTag();
                        if(tag==0)return Fail("no external action tag for viewing approach");
                        // Native pre-dock DriveToObject constructs DriveToPose(head=true,
                        // manual=false) at 0x005592E8..0x005592FE. Use the real runner and
                        // normal collision/path planner, with our viewing goal.
                        var drive=new DriveToPoseAction(manipulation,true,false,owner,Current);
                        drive.SetNativeGoals([viewing]);
                        viewingOrigin = owner.CurrentOriginId;
                        viewingGoal = new(viewing.Translation.X, viewing.Translation.Y, viewing.AngleAroundZ);
                        viewAction=AdmitAiAction(drive,owner,tag,cancel,"C2 charger viewing approach ended",true,Current,profile);
                    }
                }
                if(viewAction is not null)
                {
                    var viewed=await viewAction.ConfigureAwait(false);
                    if(!viewed.Admitted || viewed.EngineResult!=0 || viewed.OwnerRetired)
                    {
                        // A completed but slightly short native path (0x0055B056)
                        // does not authorize blind travel. Only re-use a fresh,
                        // independently qualifying close-in observation.
                        using(engine.EnterSynchronousOwner())
                        {
                            if(viewed.Admitted && !viewed.OwnerRetired && viewed.EngineResult==0x04000002 &&
                                Current() && !cancel.IsCancellationRequested && C2DockUnsafe(owner,manager) is null)
                            {
                                using var mutation=manipulation.World.EnterPoseMutation();
                                closeIn=C2CanUseCloseInMount(owner,manipulation,chargerId);
                            }
                        }
                        if(!closeIn)return Fail($"viewing approach failed: {viewed.Detail}, native result {viewed.EngineResult:X8}",viewed.OwnerRetired)
                            with { DockViewingFailure = viewed.EngineResult is uint code ? (code, viewingOrigin, viewingGoal) : null };
                    }
                    {
                        using(engine.EnterSynchronousOwner())
                        {
                            if(!Current())return Fail("owner retired after viewing approach",true);
                            // Require a new accepted observation after the finished reposition,
                            // not one from while the robot was driving.
                            if(owner.CurrentOriginId!=viewingOrigin)return Fail("origin changed during viewing approach");
                            observedAfter=owner.StoredState?.Timestamp;
                            if(!observedAfter.HasValue)return Fail("no robot timestamp after viewing approach");
                        }
                        string? waitFailure=await C2WaitForDockView(owner,manipulation,manager,chargerId,observedAfter,viewingOrigin,closeIn,cancel,Current).ConfigureAwait(false);
                        if(waitFailure is not null)return Fail(waitFailure,!Current());
                    }
                }

                Task<AiPickupActionResult> mount;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return Fail("robot owner retired before native mount",true);
                    if(cancel.IsCancellationRequested)return Fail("cancelled before native mount");
                    if(observedAfter.HasValue && owner.CurrentOriginId!=viewingOrigin)return Fail("origin changed before native mount");
                    if(C2DockUnsafe(owner,manager) is { } unsafeReason)return Fail(unsafeReason);
                    using var mutation=manipulation.World.EnterPoseMutation();
                    closeIn=closeIn && C2CanUseCloseInMount(owner,manipulation,chargerId);
                    if(!closeIn && C2DockReadiness(owner,manipulation,chargerId) is { } reason)return Fail(reason);
                    var actual=manipulation.World.GetLocatedObjectById(chargerId);
                    using var live=C2CopyLiveDockPose(owner,actual,observedAfter);
                    if(live is null || actual is null)return Fail("fresh current-origin native charger pose unavailable");
                    trace.MountAgeMs=unchecked(owner.StoredState!.Timestamp-actual.LastObservedTimestamp);
                    // Detached geometry snapshot for this single native compound, never
                    // inserted into the world. The native camera servo remains live.
                    var geometry=new ObservableObject(chargerId,ObjectType.Charger_Basic,ChargerGeometry.Markers)
                    { OriginId=owner.CurrentOriginId,PoseState=PoseState.Known,LastObservedTimestamp=actual.LastObservedTimestamp,Pose=live };
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: native mount attempt {attempt}/{C2DockMaximumAttempts} using fresh native flat pose (memory only for search/readiness)");
                    if(closeIn)engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: fresh close-in pose; using native MountCharger without pre-dock drive");
                    mount=QueueAiMountChargerNativeAsync(chargerId,profile,cancel,owner,geometry,closeIn);
                }
                last=await mount.ConfigureAwait(false);
                // Session 8 G1: native NOT_ON_CHARGER (0x04000006) preceded the
                // contact report by 57 ms. BackupOntoChargerAction::CheckIfDone
                // 0x0054E7A8 returns the native result unchanged. Our host policy waits 500 ms before
                // deciding whether another viewing approach is appropriate.
                // The native result is retained; contacts are a separate observation.
                if(last.Admitted && !last.OwnerRetired && last.EngineResult is > 0 and
                    not (EngineActionResult.Cancelled or EngineActionResult.Interrupted or EngineActionResult.NotStarted or EngineActionResult.TracksLocked)
                    && !last.Detail.Contains("MISSING:", StringComparison.Ordinal) && !cancel.IsCancellationRequested)
                {
                    await C2WaitForChargerContact(owner,Current,cancel).ConfigureAwait(false);
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current())return Fail("owner retired while waiting for charger contacts",true);
                        if(C2DockUnsafe(owner,manager) is { } unsafeReason)return Fail(unsafeReason);
                        if(_robot.Sensors.OnChargerContacts)
                        {
                            engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: contacts confirmed after native mount result; no retry");
                            return last with { Detail=last.Detail+"; charger contacts confirmed after native result; no retry",
                                ConfirmedDockContactTimestamp = owner.StoredState?.Timestamp };
                        }
                        if(_robot.Sensors.OnChargerPlatform)return Fail("on charger platform without confirmed contacts; no retry");
                    }
                }
                if(last.Admitted && last.EngineResult==0 && !last.OwnerRetired)
                {
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: native mount succeeded on attempt {attempt}");
                    return last with { Detail=$"{CozmoC2Settings.ChargerDockName}: mounted on attempt {attempt}; "+
                        (last.DockSeatAttempts>0?$"seated after {last.DockSeatAttempts} wiggle(s); ":"")+last.Detail };
                }
                // Seating is one bounded stage for the entire host mount call.
                if(last.DockSeatAttempts>0)return Fail($"seating ended after {last.DockSeatAttempts} attempt(s) without contact");
                if(last.OwnerRetired || !last.Admitted || cancel.IsCancellationRequested ||
                    last.EngineResult is EngineActionResult.Cancelled or EngineActionResult.Interrupted or EngineActionResult.NotStarted or EngineActionResult.TracksLocked ||
                    last.Detail.Contains("MISSING:",StringComparison.Ordinal))
                    return Fail($"native attempt {attempt} ended without a retry",last.OwnerRetired);
                if(attempt==C2DockMaximumAttempts)
                    return Fail($"native mount failed after {attempt} attempts");
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return Fail("robot owner retired after native mount",true);
                    if(C2DockUnsafe(owner,manager) is { } unsafeReason)return Fail(unsafeReason);
                    if(owner.ActionList.ExternalActionsDisabled)return Fail("reaction preempted native mount");
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: native attempt {attempt} failed ({last.EngineResult:X8}); re-observe before retry");
                }
            }
            return Fail("retry limit reached");
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested)
        { return Fail("cancelled while awaiting a fresh charger observation",!Current()); }
        finally
        {
            using(engine.EnterSynchronousOwner())
            {
                if(acquired && !owner.Lifetime.Destroying && ReferenceEquals(engine.Robot,owner) && ReferenceEquals(owner.BehaviorManagerOwner,manager))
                    manager.RemoveDisableReactionsLock(lockId);
                owner.C2DockInFlight=false;
                activity?.Dispose();
                engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: docking scope ended; own reaction lock released or owner retired");
            }
        }
    }

    internal async Task<bool> C2WaitForChargerContact(EngineRobot owner,Func<bool> current,CancellationToken cancel)
    {
        var contacts=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(bool on) { if(on)contacts.TrySetResult(); }
        _robot.Sensors.OnChargerChanged+=Changed;
        try
        {
            using(owner.Engine.EnterSynchronousOwner())
                if(current() && _robot.Sensors.OnChargerContacts)return true;
            try { await contacts.Task.WaitAsync(TimeSpan.FromMilliseconds(500),cancel).ConfigureAwait(false); }
            catch(TimeoutException) { }
            using(owner.Engine.EnterSynchronousOwner())
                return current() && _robot.Sensors.OnChargerContacts;
        }
        finally { _robot.Sensors.OnChargerChanged-=Changed; }
    }

    private string? C2DockUnsafe(EngineRobot owner,BehaviorManager manager)
    {
        if(!_robot.Sensors.CliffSensorEnabled || !manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected))
            return "cliff detection or its reaction is disabled; docking refused";
        if(owner.C2CliffHoldActive || _robot.Sensors.CliffDetectedByEvent || _robot.Sensors.CliffDetectedNow)
            return "cliff detected; docking refused";
        return null;
    }

    // C2 policy: the app's usePreDockPose=false handler already selects the
    // native MountChargerAction (0x0052A292/0x0052A2B4..0x0052A2D6). Only
    // select it from a fresh, close, front-of-marker view, with the native
    // align pre-action obstacle/distance check still intact. Do not suppress
    // any current or remembered cliff; stale/edge starts retain the planner.
    internal static bool C2CanUseCloseInMount(EngineRobot owner,ManipulationSystem m,uint id)
    {
        if(owner.Engine.C2ChargerMemory.Get(owner) is not { Anchored:true } estimate ||
            estimate.WorldObjectId!=id || estimate.Sightings<C2DockMinimumSightings || estimate.HeadingConfidence<0.95 ||
            owner.StoredState is not { } state || unchecked(state.Timestamp-estimate.LastObservedTimestamp)>C2DockFreshnessMs ||
            estimate.LastViewingAngleDeg>DockPreActionPoses.MatchAngleRad*180/Math.PI ||
            owner.CarryingOwner is not { } carrying || m.World.Maps.CurrentOrigin!=owner.CurrentOriginId ||
            m.World.Maps.Current is not { } map) return false;
        var actual=m.World.GetLocatedObjectById(id);
        using var flat=C2CopyLiveDockPose(owner,actual);
        using var relative=new Pose3d();
        var main=owner.GetCheckedMainPose();
        if(flat is null || !Pose3d.GetWithRespectTo(main,flat,relative))return false;
        var t=relative.Translation;
        // The 200 mm bound is the operator's C2 close-in envelope, not an
        // engine constant; native 30-degree matching angle 0x00551418 bounds
        // the marker centring approach, and native alignment does the rest.
        if(t.X>=0 || t.X*t.X+t.Y*t.Y>200*200 || Math.Abs(Math.Atan2(t.Y,-t.X))>DockPreActionPoses.MatchAngleRad ||
            Math.Abs(relative.AngleAroundZ)>DockPreActionPoses.MatchAngleRad)return false;
        var from=main.Translation; var to=flat.Translation;
        double padding=Math.Sqrt(LatticeEnvironment.RobotBackMm*LatticeEnvironment.RobotBackMm+
            LatticeEnvironment.RobotHalfWidthMm*LatticeEnvironment.RobotHalfWidthMm)+LatticeEnvironment.RobotPaddingMm;
        double minX=Math.Min(from.X,to.X)-padding, maxX=Math.Max(from.X,to.X)+padding;
        double minY=Math.Min(from.Y,to.Y)-padding, maxY=Math.Max(from.Y,to.Y)+padding;
        bool Overlaps(double x0,double y0,double x1,double y1)=>x0<=maxX && x1>=minX && y0<=maxY && y1>=minY;
        bool Blocks(MemoryMapContentType type)=>MemoryMapTypes.BlocksTheRobot(type) &&
            type is not MemoryMapContentType.ObstacleCharger;
        if(map.Tree.CaptureTimedCells((minX+maxX)/2,(minY+maxY)/2,Math.Max(maxX-minX,maxY-minY)/2)
            .Any(c=>Blocks(c.Type) && Overlaps(c.Bounds.MinX,c.Bounds.MinY,c.Bounds.MaxX,c.Bounds.MaxY)))return false;
        if(owner.Engine.RoomMap.Hazards(owner,forPlanning:true).Any(h=>Blocks(h.Type) && h.CurrentPolygon is { Length:>0 } p &&
            Overlaps(p.Min(v=>v.X),p.Min(v=>v.Y),p.Max(v=>v.X),p.Max(v=>v.Y))))return false;
        if(owner.Engine.RoomMap.KeepOutZones(owner).Any(zone=>Overlaps(zone.Center.X-zone.RadiusMm,zone.Center.Y-zone.RadiusMm,
            zone.Center.X+zone.RadiusMm,zone.Center.Y+zone.RadiusMm)))return false;
        // AlignRunner also checks the native GetPreActionPoses (0x005508C8)
        // at Init, with the actual obstacle set (own-ID exclusion 0x004DF50A).
        // Evaluate it before selecting this branch rather than issuing an
        // unnecessary direct mount that could immediately fail.
        var geometry=new ObservableObject(id,ObjectType.Charger_Basic,ChargerGeometry.Markers)
        { OriginId=owner.CurrentOriginId,PoseState=PoseState.Known,Pose=flat };
        try
        {
            var pre=DockPreActionPoses.Get(new(geometry,PreActionType.Docking,true,DockActionBase.PreActionAngleToleranceRad,0,false,0),
                main,carrying.CarriedObjectId,()=>m.NativeObstacles(main,owner));
            return pre.Result==ActionResult.Success;
        }
        catch(NativeActionUnavailable unavailable)
        {
            // Leave native admission responsible for reporting the missing input;
            // never treat an incomplete native obstacle set as a clear corridor.
            owner.Engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: close-in refused (MISSING: {unavailable.Message})");
            return false;
        }
        finally { geometry.DisposeC2ChargerGeometry(); }
    }

    internal static string? C2DockReadiness(EngineRobot owner,ManipulationSystem m,uint chargerId)
    {
        if(owner.Engine.C2ChargerMemory.Get(owner) is not { Anchored:true } estimate || estimate.WorldObjectId!=chargerId)
            return "no anchored fused pose for requested charger";
        if(estimate.Sightings<C2DockMinimumSightings)return $"only {estimate.Sightings} of {C2DockMinimumSightings} required sightings";
        if(estimate.HeadingConfidence<0.95)return "charger headings disagree";
        if(owner.StoredState is not { } state || unchecked(state.Timestamp-estimate.LastObservedTimestamp)>C2DockFreshnessMs)
            return "charger sighting is stale";
        if(m.World.GetLocatedObjectById(chargerId) is not { Type:ObjectType.Charger_Basic } actual ||
            actual.OriginId!=owner.CurrentOriginId || !actual.IsLocated)return "charger has no live native located object";
        var fresh=owner.Engine.C2ChargerMemory.CopyFreshDockPose(owner,chargerId,C2DockFreshnessMs);
        using var live=fresh?.Pose;
        using var relative=new Pose3d();
        if(fresh is not { Count:>=C2DockMinimumSightings })return "waiting for three fresh charger sightings";
        if(live is null || !Pose3d.GetWithRespectTo(owner.GetCheckedMainPose(),live,relative))
            return "charger pose is outside current origin";
        var t=relative.Translation;
        double view=Math.Abs(Math.Atan2(t.Y,-t.X)), heading=Math.Abs(relative.AngleAroundZ);
        bool poseSquare=t.X<0 && view<=C2DockAngle && heading<=C2DockAngle;
        // Marker cross-check may resolve small noisy pose disagreement only,
        // never a rear-side or strongly oblique view. Three centered symmetric
        // fresh markers, and mean pose within twice the native angle tolerance.
        bool markerSquare=t.X<0 && view<=2*C2DockAngle && heading<=2*C2DockAngle &&
            fresh.Value.SquareMarkers>=C2DockMinimumSightings;
        if(!poseSquare&&!markerSquare)
            return FormattableString.Invariant($"not square-on: averaged view {view*180/Math.PI:F1} deg, heading {heading*180/Math.PI:F1} deg; {fresh.Value.SquareMarkers} square markers");
        owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-dock: square-on via {(poseSquare?"fresh pose average":"marker symmetry cross-check")} ({fresh.Value.Count} fresh sightings)"));
        return null;
    }

    // C2: prefer the live engine pose (the operand at 0x0054E4F8), not
    // the historical weighted world estimate, for final approach geometry.
    internal static Pose3d? C2CopyLiveDockPose(EngineRobot owner,ObservableObject? actual,uint? observedAfter=null)
    {
        if(actual is not { Type:ObjectType.Charger_Basic,IsLocated:true } ||
            actual.OriginId!=owner.CurrentOriginId || owner.StoredState is not { } state ||
            actual.LastObservedTimestamp==0 ||
            (observedAfter.HasValue && unchecked((int)(actual.LastObservedTimestamp-observedAfter.Value))<=0) ||
            unchecked(state.Timestamp-actual.LastObservedTimestamp)>C2DockFreshnessMs)
            return null;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        using var local=new Pose3d();
        if(!Pose3d.GetWithRespectTo(actual.NativePose,origin,local))return null;
        return new Pose3d(Rotation3d.FromAngleAxis((float)local.AngleAroundZ,new Vec3(0,0,1)),
            new Vec3(local.Translation.X,local.Translation.Y,0),parent:origin);
    }

    // Native mount constructs DriveToObject at 0x0054E836; the pre-action
    // reader at 0x005592E8 uses the located object, not our historical C2 memory.
    // Accepted observation timestamp is written at 0x00621146. The 2s age
    // bound and post-reposition observation floor are C2 admission policy.
    internal static Pose3d? C2CopyViewingGoal(EngineRobot owner,ManipulationSystem m,uint chargerId,out uint? ageMs)
    {
        ageMs=null;
        var actual=m.World.GetLocatedObjectById(chargerId);
        var flat=C2CopyLiveDockPose(owner,actual);
        if(flat is null)return null;
        ageMs=unchecked(owner.StoredState!.Timestamp-actual!.LastObservedTimestamp);
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        using(flat)
        using(var pre=ChargerGeometry.PreDockPose(flat)) // 0x004E9FE4..0x004EA058
        using(var local=new Pose3d())
        {
            // Compose returns a detached transform expressed in flat's parent frame.
            pre.SetParent(origin);
            if(!Pose3d.GetWithRespectTo(pre,origin,local))return null;
            return new Pose3d(Rotation3d.FromAngleAxis((float)local.AngleAroundZ,new Vec3(0,0,1)),
                new Vec3(local.Translation.X,local.Translation.Y,0),"C2ChargerViewingPose",origin);
        }
    }

    private async Task<string?> C2WaitForDockView(EngineRobot owner,ManipulationSystem m,BehaviorManager manager,
        uint chargerId,uint? observedAfter,uint viewingOrigin,bool closeIn,CancellationToken cancel,Func<bool> current)
    {
        var elapsed=Stopwatch.StartNew();
        var store=owner.Engine.C2ChargerMemory;
        string reason="no new charger observation after the viewing approach";
        while(true)
        {
            Task changed;
            using(owner.Engine.EnterSynchronousOwner())
            {
                if(!current())return "robot owner retired while waiting for charger";
                if(C2DockUnsafe(owner,manager) is { } unsafeReason)return unsafeReason;
                if(owner.ActionList.ExternalActionsDisabled)return "reaction preempted the viewing approach";
                using var mutation=m.World.EnterPoseMutation();
                var watch=store.Watch(owner); changed=watch.Changed;
                if(owner.CurrentOriginId!=viewingOrigin)return "origin changed while waiting for charger";
                using var live=C2CopyLiveDockPose(owner,m.World.GetLocatedObjectById(chargerId),observedAfter);
                if(live is not null)
                {
                    var denied=closeIn && C2CanUseCloseInMount(owner,m,chargerId) ? null : C2DockReadiness(owner,m,chargerId);
                    if(denied is null)return null;
                    reason=denied;
                }
            }
            var remaining=C2DockObservationTimeout-elapsed.Elapsed;
            if(remaining<=TimeSpan.Zero)return "timed out re-observing charger: "+reason;
            try { await changed.WaitAsync(remaining,cancel).ConfigureAwait(false); }
            catch(TimeoutException) { return "timed out re-observing charger: "+reason; }
        }
    }
}
