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
    // C2 extension based on the later Vector approach; native +0x14C remains 7.5deg.
    internal const double C2DockDriveAngleToleranceRad = Math.PI/12;
    internal const int C2DockStageRetries = 2;
    // Vector's GoHome design (goHome.json driveToRetryCount 3; read for the design only): the drive to the charger is
    // retried three times. Turn-to-dock and mount keep two (Vector: 1 and 2).
    internal const int C2DockDriveToRetries = 3;
    internal static bool C2DockRetryResult(uint result)=>(result&0xFF000000)==0x04000000;
    // C2 only: native visual observation failure 0x0300001D or the
    // explicit stale-view admission gate are eligible for viewing recovery.
    internal static bool C2DockViewRetry(AiPickupActionResult result)=>
        result.Admitted?result.EngineResult==(uint)ActionResult.VisualObservationFailed:
            result.Detail.StartsWith("no fresh current-origin charger sighting",StringComparison.Ordinal);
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

            // C2 Vector-style flow. Replaces fused/three-sighting viewing
            // admission and the close-in bypass with native DOCKING drive-to,
            // a fresh current-origin sighting, native visual align/head, then
            // native turn/lift/backup. All budgets count failures across the
            // command; a mount recovery starts anew from drive-to.
            int driveRetries=0,alignRetries=0,mountRetries=0;
            RoomPose? recoveryView=null;uint recoveryOrigin=0;
            bool Retry(AiPickupActionResult result,ref int used,int budget=C2DockStageRetries) =>
                !result.OwnerRetired && !cancel.IsCancellationRequested &&
                (result.Admitted && result.EngineResult is uint code && C2DockRetryResult(code) || C2DockViewRetry(result)) &&
                !result.Detail.Contains("MISSING:",StringComparison.Ordinal) && used++<budget;
            string Heading(bool mount)
            {
                if(!Current())return "n/a";
                var actual=manipulation.World.GetLocatedObjectById(chargerId);
                if(actual is null || actual.OriginId!=owner.CurrentOriginId)return "n/a";
                using var robot=manipulation.NativeMainSnapshot(owner);
                if(robot is null)return "n/a";
                double wanted=actual.NativePose.AngleAroundZ+(mount?Math.PI:0);
                return FormattableString.Invariant($"{Math.Abs(Math.IEEERemainder(robot.Value.AngleAroundZ-wanted,Math.Tau))*180/Math.PI:F1}");
            }
            async Task<AiPickupActionResult> Stage(string stage,bool drive=false,bool align=false,bool mount=false)
            {
                Task<AiPickupActionResult> task;
                RoomPose? goal=null;uint stageOrigin=0;
                AiPickupActionResult Rejected(string reason,bool retired=false)
                {
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage={stage}, result=not-admitted, headingErrorDeg=n/a, reason={reason}");
                    return new(false,null,reason,retired);
                }
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return Rejected($"owner retired before {stage}",true);
                    if(cancel.IsCancellationRequested)return Rejected($"cancelled before {stage}");
                    if(C2DockUnsafe(owner,manager) is {} unsafeReason)return Rejected(unsafeReason);
                    if(owner.ActionList.ExternalActionsDisabled)return Rejected("external actions disabled by reaction");
                    using var mutation=manipulation.World.EnterPoseMutation();
                    var actual=manipulation.World.GetLocatedObjectById(chargerId);
                    using var live=C2CopyLiveDockPose(owner,actual);
                    if(live is null || actual is null)return Rejected($"no fresh current-origin charger sighting for {stage} (memory only or unavailable); drive to view first");
                    var age=unchecked(owner.StoredState!.Timestamp-actual.LastObservedTimestamp);
                    if(drive)
                    {
                        trace.ViewingAgeMs=age;
                        using var pre=ChargerGeometry.PreDockPose(live);
                        stageOrigin=owner.CurrentOriginId;
                        goal=new(pre.Translation.X,pre.Translation.Y,pre.AngleAroundZ);
                        recoveryView=goal;recoveryOrigin=stageOrigin;
                    }
                    if(mount)trace.MountAgeMs=age;
                    var geometry=new ObservableObject(chargerId,ObjectType.Charger_Basic,ChargerGeometry.Markers)
                    { OriginId=owner.CurrentOriginId,PoseState=PoseState.Known,LastObservedTimestamp=actual.LastObservedTimestamp,Pose=live };
                    task=QueueAiMountChargerNativeAsync(chargerId,profile,cancel,owner,geometry,c2CloseIn:!drive,
                        c2DriveOnly:drive,c2AlignOnly:align,c2SkipAlign:mount);
                }
                var result=await task.ConfigureAwait(false);
                using(engine.EnterSynchronousOwner())
                {
                    using var mutation=manipulation.World.EnterPoseMutation();
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage={stage}, result={result.EngineResult:X8}, headingErrorDeg={Heading(mount)}");
                }
                return drive && result.EngineResult is uint code && code!=0 && goal is {} g
                    ? result with {DockViewingFailure=(code,stageOrigin,g)} : result;
            }
            async Task<string?> Reobserve(uint origin)
            {
                uint? stamp;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return "owner retired before fresh sighting";
                    if(owner.CurrentOriginId!=origin)return "origin changed during docking stage";
                    stamp=owner.StoredState?.Timestamp;
                    if(!stamp.HasValue)return "no robot timestamp after docking stage";
                }
                return await C2WaitForDockView(owner,manipulation,manager,chargerId,stamp,origin,false,cancel,Current).ConfigureAwait(false);
            }
            // C2:dock-near-turn (Vector design: a turn in place lines up with the charger, chargerActions.cpp
            // TurnToAlignWithChargerAction, research 20261204-vector-docking-compare.md). Inside the engine's own pre-dock box
            // (CubePreActionPoses.DistanceThresholdMm, 0x005500B8..0x005501A8, at the C2 drive tolerance) the native planner
            // reaches a heading-only or few-mm correction by a loop of about 360 deg (robot session 2026-12-09: 346, 361 and
            // 392 deg), and the gyro's 2.78% under-read leaves him about 10 deg off the charger. Turn in place instead.
            // Returns 1 when it turned, 0 when it does not apply, -1 when the turn failed.
            async Task<int> NearTurn(bool restoring)
            {
                Task<AiTurnActionResult> turn;
                using(engine.EnterSynchronousOwner())
                {
                    if(!engine.Options.C2.DockNearTurn||!Current()||cancel.IsCancellationRequested)return 0;
                    if(C2DockUnsafe(owner,manager) is not null||owner.ActionList.ExternalActionsDisabled||
                        _robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||_robot.Sensors.OnChargerPlatform||_robot.Sensors.OnChargerContacts)return 0;
                    var actual=manipulation.World.GetLocatedObjectById(chargerId);
                    using var live=C2CopyLiveDockPose(owner,actual);
                    using var robot=manipulation.NativeMainSnapshot(owner);
                    if(live is null||robot is null)return 0;
                    using var pre=ChargerGeometry.PreDockPose(live);
                    // DistanceThresholdMm's box (0x00550102..0x005501A8): d = |charger - pre-dock|, once = d*sin(tol), twice = 2*once.
                    // The norm is frame-free, so it is taken from the two free-standing poses directly.
                    float ex=(float)(live.Translation.X-pre.Translation.X),ey=(float)(live.Translation.Y-pre.Translation.Y),ez=(float)(live.Translation.Z-pre.Translation.Z);
                    float once=MathF.Sqrt(ex*ex+ey*ey+ez*ez)*MathF.Sin((float)C2DockDriveAngleToleranceRad);
                    double tx=once+once,ty=once;
                    double dx=Math.Abs(robot.Value.Translation.X-pre.Translation.X),dy=Math.Abs(robot.Value.Translation.Y-pre.Translation.Y);
                    double yaw=Math.IEEERemainder(pre.AngleAroundZ-robot.Value.AngleAroundZ,Math.Tau);
                    if(dx>tx||dy>ty)return 0;
                    if(!restoring&&Math.Abs(yaw)<C2DockDriveAngleToleranceRad)return 0;
                    float current=(float)robot.Value.AngleAroundZ,target=(float)pre.AngleAroundZ;
                    if(engine.Options.C2.DockTurnScale&&owner.C2DockTurnFactor() is var factor&&factor!=1)
                        target=EngineRobot.C2ScaledDockTurn(current,target,factor);
                    engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.DockNearTurnName}: {(restoring?"restore-view":"drive-to")} inside the pre-dock box (|dx|={dx:F1}/{tx:F1} mm, |dy|={dy:F1}/{ty:F1} mm), heading off {yaw*180/Math.PI:F1} deg; turning in place to {target*180/Math.PI:F1} deg instead of a planned path"));
                    turn=QueueAiTurnInPlaceAsync(target,MountChargerAction.TurnMaxSpeedRadPerSec,MountChargerAction.TurnAccelRadPerSec2,0,true,cancel);
                }
                var turned=await turn.ConfigureAwait(false);
                if(turned.Admitted&&turned.EngineResult==0&&!turned.OwnerRetired)return 1;
                engine.EmitStackLog($"{CozmoC2Settings.DockNearTurnName}: turn ended: {turned.Detail}");
                return -1;
            }
            // C2 recovery policy: return to the last authored native pre-dock
            // target (0x004E9FE4..0x004EA058) via the existing planned pose
            // action, then require a new current-origin view. No blind reverse.
            async Task<string?> RestoreView(uint origin)
            {
                if(await NearTurn(true).ConfigureAwait(false)==1)
                {
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=restore-view by turn in place");
                    return await Reobserve(origin).ConfigureAwait(false);
                }
                Task<AiDriveActionResult> recovery;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current()||owner.CurrentOriginId!=origin||recoveryOrigin!=origin||recoveryView is not {} goal)
                        return "no current-origin pre-dock recovery target";
                    if(cancel.IsCancellationRequested)return "cancelled before viewing recovery";
                    if(C2DockUnsafe(owner,manager) is {} unsafeReason)return unsafeReason;
                    if(owner.ActionList.ExternalActionsDisabled||_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||
                        _robot.Sensors.OnChargerPlatform||_robot.Sensors.OnChargerContacts)return "unsafe to restore viewing pose";
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=restore-view");
                    recovery=QueueAiGotoPoseAsync((float)goal.XMm,(float)goal.YMm,(float)goal.HeadingRad,cancel);
                }
                var restored=await recovery.ConfigureAwait(false);
                // The viewing pose only has to show the charger. The engine's DriveToPoseAction fails a finished path that
                // ends outside its goal tolerance (DoneNotInPlace, FAILED_TRAVERSING_PATH); robot session 2026-12-09 ended
                // 11.2 mm short with the marker in every frame. Re-observe from there; Reobserve still needs a fresh sighting.
                if(restored is {Admitted:true,OwnerRetired:false} && restored.EngineResult==(uint)ActionResult.FailedTraversingPath &&
                    !cancel.IsCancellationRequested)
                {
                    using(engine.EnterSynchronousOwner())
                    {
                        if(C2DockUnsafe(owner,manager) is {} unsafeAfter)return unsafeAfter;
                        if(_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||_robot.Sensors.OnChargerPlatform)return "view recovery ended: "+restored.Detail;
                    }
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: viewing pose reached outside the path tolerance; re-observing from here");
                    return await Reobserve(origin).ConfigureAwait(false);
                }
                if(!restored.Admitted||restored.EngineResult!=0||restored.OwnerRetired)return "view recovery ended: "+restored.Detail;
                return await Reobserve(origin).ConfigureAwait(false);
            }
            while(true)
            {
                uint origin;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current())return Fail("owner retired before drive-to",true);
                    origin=owner.CurrentOriginId;
                    if(last is not null && _robot.Sensors.OnChargerContacts)
                        return last with { ConfirmedDockContactTimestamp=owner.StoredState?.Timestamp };
                }
                await NearTurn(false).ConfigureAwait(false);
                var drive=await Stage("drive-to",drive:true).ConfigureAwait(false);
                if(!drive.Admitted || drive.EngineResult!=0 || drive.OwnerRetired)
                {
                    last=drive;
                    if(Retry(drive,ref driveRetries,C2DockDriveToRetries))
                    {
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: retry drive-to {driveRetries}/{C2DockDriveToRetries}");
                        if(C2DockViewRetry(drive))
                        {
                            if(await RestoreView(origin).ConfigureAwait(false) is {} recoveryFailure)return Fail(recoveryFailure,!Current());
                            continue;
                        }
                        bool needFresh;
                        using(engine.EnterSynchronousOwner())
                        {
                            if(!Current())return Fail("owner retired before drive retry",true);
                            using var live=C2CopyLiveDockPose(owner,manipulation.World.GetLocatedObjectById(chargerId));
                            needFresh=live is null;
                        }
                        if(needFresh && await Reobserve(origin).ConfigureAwait(false) is {} freshFailure)return Fail(freshFailure,!Current());
                        continue;
                    }
                    return Fail("drive-to stage ended: "+drive.Detail,drive.OwnerRetired);
                }
                string? denied=await Reobserve(origin).ConfigureAwait(false);
                if(denied is not null)return Fail(denied,!Current());
                while(true)
                {
                    var align=await Stage("turn-to-dock",align:true).ConfigureAwait(false);
                    if(align.Admitted && align.EngineResult==0 && !align.OwnerRetired)break;
                    last=align;
                    if(!Retry(align,ref alignRetries))return Fail("turn-to-dock stage ended: "+align.Detail,align.OwnerRetired);
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: retry turn-to-dock {alignRetries}/{C2DockStageRetries}");
                    denied=await RestoreView(origin).ConfigureAwait(false);
                    if(denied is not null)return Fail(denied,!Current());
                }
                last=await Stage("mount",mount:true).ConfigureAwait(false);
                if(last.Admitted && !last.OwnerRetired && last.EngineResult is >0 &&
                    !last.Detail.Contains("MISSING:",StringComparison.Ordinal) && !cancel.IsCancellationRequested)
                {
                    await C2WaitForChargerContact(owner,Current,cancel).ConfigureAwait(false);
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current())return Fail("owner retired while waiting for charger contacts",true);
                        if(C2DockUnsafe(owner,manager) is {} unsafeReason)return Fail(unsafeReason);
                        if(_robot.Sensors.OnChargerContacts)
                            return last with { Detail=last.Detail+"; charger contacts confirmed after native result; no retry",
                                ConfirmedDockContactTimestamp=owner.StoredState?.Timestamp };
                        if(_robot.Sensors.OnChargerPlatform)return Fail("on charger platform without confirmed contacts; no retry");
                    }
                }
                if(last.Admitted && last.EngineResult==0 && !last.OwnerRetired)return last;
                // Seating ended without contacts, off the platform: the engine's own answer to a failed turn-and-mount is a
                // forward drive to position for a retry (MountChargerAction.CheckIfDone 0x0054E3D4..0x0054E3E8, 120 mm at
                // 100 mm/s). Do that, turn back to face the charger and line up again within the mount retry budget,
                // instead of ending the dock (robot session 2026-12-09 evening: "you keep giving up too quick").
                if(last.DockSeatAttempts>0)
                {
                    if(last.OwnerRetired||cancel.IsCancellationRequested||mountRetries++>=C2DockStageRetries)
                        return Fail("bounded seating ended without contact");
                    engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.ChargerDockName}: seating ended without contact; engine forward retry {MountChargerAction.RetryDriveMm:F0} mm, turn back, line up again {mountRetries}/{C2DockStageRetries}"));
                    Task<AiDriveActionResult> forward;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current()||owner.CurrentOriginId!=origin)return Fail("owner/origin changed after seating",true);
                        if(C2DockUnsafe(owner,manager) is {} seatUnsafe)return Fail(seatUnsafe);
                        if(_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||_robot.Sensors.OnChargerContacts||_robot.Sensors.OnChargerPlatform)
                            return Fail("bounded seating ended without contact; unsafe to drive forward");
                        forward=QueueAiDriveStraightAsync(MountChargerAction.RetryDriveMm,MountChargerAction.RetrySpeedMmps,false,cancel);
                    }
                    var moved=await forward.ConfigureAwait(false);
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=seat-retry-forward, result={moved.EngineResult:X8}");
                    if(!moved.Admitted||moved.EngineResult!=0||moved.OwnerRetired)return Fail("forward retry after seating failed: "+moved.Detail,moved.OwnerRetired);
                    Task<AiTurnActionResult> back;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current()||owner.CurrentOriginId!=origin)return Fail("owner/origin changed after seating",true);
                        if(C2DockUnsafe(owner,manager) is {} turnUnsafe)return Fail(turnUnsafe);
                        back=QueueAiTurnInPlaceAsync(MathF.PI,MountChargerAction.TurnMaxSpeedRadPerSec,MountChargerAction.TurnAccelRadPerSec2,0,false,cancel);
                    }
                    var turnedBack=await back.ConfigureAwait(false);
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=seat-retry-turn, result={turnedBack.EngineResult:X8}");
                    if(!turnedBack.Admitted||turnedBack.EngineResult!=0||turnedBack.OwnerRetired)return Fail("turn back after seating failed: "+turnedBack.Detail,turnedBack.OwnerRetired);
                    if(engine.Options.C2.ChargerFlat){_robot.LocalizationWorld.C2ResetChargerConsensus();engine.EmitStackLog("C2:charger-flat: branch consensus reset for seat retry");}
                    if(await Reobserve(origin).ConfigureAwait(false) is {} seatRetryFailure)return Fail(seatRetryFailure,!Current());
                    continue;
                }
                if(last.DockReverseRecoveryStarted&&!last.DockReverseRecoveryCompleted)return Fail("ramp recovery forward failed; no further movement");
                // A turn refused off the ramp axis left him in front of the charger, unmoved: back to the viewing pose and
                // line up again, as for a lost marker, within the same retry budget (robot session 2026-12-09: refused at
                // 13 deg axis error and the dock ended).
                if(last.DockTurnRefusedOffAxis && !last.OwnerRetired && !cancel.IsCancellationRequested && mountRetries++<C2DockStageRetries)
                {
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: turn refused off axis; re-line-up {mountRetries}/{C2DockStageRetries}");
                    if(engine.Options.C2.ChargerFlat){_robot.LocalizationWorld.C2ResetChargerConsensus();engine.EmitStackLog("C2:charger-flat: branch consensus reset for re-line-up");}
                    if(await RestoreView(origin).ConfigureAwait(false) is {} refusedFailure)return Fail(refusedFailure,!Current());
                    continue;
                }
                if(!Retry(last,ref mountRetries))return Fail("mount stage ended: "+last.Detail,last.OwnerRetired);
                engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: retry mount {mountRetries}/{C2DockStageRetries}; re-drive and re-observe");
                // A failed climb slips the treads, so odometry before the retry no longer matches the views after it.
                // Forget the charger-flat branch votes, as at mount start (robot session 2026-12-09: a stale vote at
                // yaw 0.00 chose the branch with 10x the RMS, 18 deg off, and the retry was refused at 11 deg axis error).
                if(engine.Options.C2.ChargerFlat)
                {
                    _robot.LocalizationWorld.C2ResetChargerConsensus();
                    engine.EmitStackLog("C2:charger-flat: branch consensus reset for mount retry");
                }
                if(C2DockViewRetry(last))
                {
                    if(await RestoreView(origin).ConfigureAwait(false) is {} recoveryFailure)return Fail(recoveryFailure,!Current());
                    continue;
                }
                // Forward recovery moves away from the charger. Re-acquire
                // its marker by turning in place on the native current-origin
                // located object before the fresh-sighting gate; never drive
                // to a remembered pose.
                Task<AiTurnToObjectActionResult>? turn=null;
                Task<AiTurnActionResult>? reverseTurn=null;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current() || owner.CurrentOriginId!=origin)return Fail("owner/origin changed after mount",true);
                    if(C2DockUnsafe(owner,manager) is {} unsafeReason)return Fail(unsafeReason);
                    using var mutation=manipulation.World.EnterPoseMutation();
                    var actual=manipulation.World.GetLocatedObjectById(chargerId);
                    if(last.DockReverseRecoveryCompleted)
                    {
                        if(_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||_robot.Sensors.OnChargerPlatform||_robot.Sensors.OnChargerContacts||owner.ActionList.ExternalActionsDisabled)
                            return Fail("unsafe to turn after ramp recovery");
                        // A completed backup began facing away. Native relative
                        // turn (0x00545D50) reacquires even if pose was retired.
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=ramp-recovery-turn, angleRad={MathF.PI}");
                        reverseTurn=QueueAiTurnInPlaceAsync(MathF.PI,MountChargerAction.TurnMaxSpeedRadPerSec,
                            MountChargerAction.TurnAccelRadPerSec2,0,false,cancel);
                    }
                    else if(actual is {IsLocated:true} && actual.OriginId==origin)
                    {
                        using var robot=manipulation.NativeMainSnapshot(owner);
                        if(robot is not null && Math.Abs(Math.IEEERemainder(robot.Value.AngleAroundZ-actual.NativePose.AngleAroundZ,Math.Tau))>Math.PI/2)
                            turn=QueueAiTurnToObjectAsync(chargerId,(float)Math.PI,cancel);
                    }
                }
                if(reverseTurn is not null)
                {
                    var turned=await reverseTurn.ConfigureAwait(false);
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=ramp-recovery-turn, result={turned.EngineResult:X8}");
                    if(!turned.Admitted||turned.EngineResult!=0||turned.OwnerRetired)return Fail("ramp recovery turn failed: "+turned.Detail,turned.OwnerRetired);
                }
                if(turn is not null)
                {
                    var turned=await turn.ConfigureAwait(false);
                    using(engine.EnterSynchronousOwner())
                    {
                        using var mutation=manipulation.World.EnterPoseMutation();
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=reacquire, result={turned.EngineResult:X8}, headingErrorDeg={Heading(false)}");
                    }
                    if(!turned.Admitted || turned.EngineResult!=0 || turned.OwnerRetired)return Fail("charger reacquisition turn failed: "+turned.Detail,turned.OwnerRetired);
                }
                denied=await Reobserve(origin).ConfigureAwait(false);
                if(denied is not null)return Fail(denied,!Current());
            }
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
                    return null;
                }
            }
            var remaining=C2DockObservationTimeout-elapsed.Elapsed;
            if(remaining<=TimeSpan.Zero)return "timed out re-observing charger: "+reason;
            try { await changed.WaitAsync(remaining,cancel).ConfigureAwait(false); }
            catch(TimeoutException) { return "timed out re-observing charger: "+reason; }
        }
    }
}
