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
    internal const string SquareUpName = CozmoC2Settings.DockSquareUpName;
    internal const float C2LipSlipSpeedUp = 2, C2LipSlipMaxSpeedMmps = 120;
    // C2:dock-lip-speed (hardware 12-14..12-18, 116 reverses): the first reverse backs on at 60 mm/s, not the engine's 30.
    // Nothing he can see before the reverse (line-up, lift, head, pitch, battery) separated climbs from misses; the
    // treads were at speed ~25 mm before the lip either way. What did: speed at the lip. At 30 mm/s the measured
    // approach speed sorted the climbs (>=27 mm/s 79%, 24-27 72%, 21-24 66%, <21 0/6), and after a miss the next
    // reverse climbed 7/13 at 30 mm/s but 9/12 at 60 and 3/3 at 120; climbs at 60 seated 11/12.
    internal const float C2FirstBackupSpeedMmps = 60;
    internal static float C2NextBackupSpeed(float was) => Math.Min((was>0?was:MountChargerAction.MountSpeedMmps)*C2LipSlipSpeedUp,C2LipSlipMaxSpeedMmps);
    internal const int C2SquareUpSteps = 6;
    internal const float C2SquareUpSpeedMmps = 40;
    // Where the visual line-up leaves him when it works (hardware 2026-12-14/15, charger frame: x -27.9..-29.6 mm,
    // |y| <= 6.9 mm, |heading| <= 2.3 deg), and how close is close enough for the turn-and-back-on.
    internal const double C2SquareX = -29, C2SquareXTol = 15, C2SquareYTol = 9, C2SquareYawTol = 4 * Math.PI / 180;
    // Far enough out that a sideways error can be taken out on the way back in.
    internal const double C2SquareOutX = -130;
    internal const double C2SquareCloseFixMm = 40, C2SquareBackMm = 90;
    internal const double C2SquareRunwayMm = 60, C2SquareMaxSlant = 35 * Math.PI / 180;
    /// <summary>In front of the charger and near enough that the square-up's still looks can do the approach.</summary>
    internal static bool C2SquareUpReaches(double x, double y) => x is <= -15 and >= -250 && Math.Abs(y) <= 120;
    internal readonly record struct C2SquareMove(double? TurnTo, double DriveMm)
    {
        public override string ToString() => TurnTo is { } t
            ? FormattableString.Invariant($"turn to {t * 180 / Math.PI:F0} deg{(Math.Abs(DriveMm) >= 1 ? $" and drive {DriveMm:F0} mm" : "")}")
            : FormattableString.Invariant($"drive {DriveMm:F0} mm");
    }
    /// <summary>The next moves to line up in front of the ramp, from where he is in the charger's frame (x toward the charger,
    /// heading 0 = facing it). Empty when he is lined up.</summary>
    internal static IReadOnlyList<C2SquareMove> C2SquareUpMoves(double x, double y, double h)
    {
        h = Math.IEEERemainder(h, Math.Tau);
        bool onAxis = Math.Abs(y) <= C2SquareYTol, facing = Math.Abs(h) <= C2SquareYawTol, atX = Math.Abs(x - C2SquareX) <= C2SquareXTol;
        if (onAxis && facing && atX) return [];
        if (onAxis && facing) return [new(null, C2SquareX - x)];
        if (onAxis && atX) return [new(0, 0)];
        // Close in front and a little to the side: this close the sighting's sideways reading is accurate (from 13 cm the
        // charger's yaw is a few degrees out and swings it 10-20 mm: robot session 2026-12-16 bounced between -20 and +12 mm).
        // Plan the whole correction from here: back straight out without turning, angle in to the spot, face the charger.
        if (x >= C2SquareX - C2SquareXTol && Math.Abs(y) <= C2SquareCloseFixMm && Math.Abs(h) <= C2SquareMaxSlant)
        {
            double bx = x - C2SquareBackMm * Math.Cos(h), by = y - C2SquareBackMm * Math.Sin(h);
            double jx = C2SquareX - bx, jy = -by;
            return [new(null, -C2SquareBackMm), new(Math.Atan2(jy, jx), Math.Sqrt(jx * jx + jy * jy)), new(0, 0)];
        }
        // Far enough out: drive in to the line-up spot on a shallow diagonal and face the charger. Sideways steps (turn 80
        // degrees, a few mm, turn back) undo themselves with each turn's error (robot session 2026-12-16: y went
        // -21, +17, -10, +7 mm over four such steps).
        double ix = C2SquareX - x, iy = -y, along = Math.Atan2(iy, ix);
        if (ix >= C2SquareRunwayMm && Math.Abs(along) <= C2SquareMaxSlant)
            return [new(along, Math.Sqrt(ix * ix + iy * iy)), new(0, 0)];
        // Too close or too steep: go out to a point on the axis (forward or in reverse, whichever turns less), face the
        // charger, look again.
        double dx = C2SquareOutX - x, dy = -y, dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 5) return [new(0, 0)];
        double fwd = Math.Atan2(dy, dx), rev = Math.IEEERemainder(fwd + Math.PI, Math.Tau);
        bool reverse = Math.Abs(Math.IEEERemainder(rev - h, Math.Tau)) < Math.Abs(Math.IEEERemainder(fwd - h, Math.Tau));
        return [new(reverse ? rev : fwd, reverse ? -dist : dist), new(0, 0)];
    }
    /// <summary>C2:dock-square-up (2026-12-18): the marker's two pose branches are mirror images about his line of sight, so
    /// seen at a slant they put him on opposite sides of the ramp's axis, the same distance off. Far out neither branch can
    /// be trusted: 20 cm out (robot session 2026-12-18 19:16, trial 1) a 40 mm step sideways left both branches still
    /// reading 46-48 mm off the axis, their yaws swinging 6-7 deg with the view, and their fit errors were alike (0.31 vs
    /// 0.38 px). Close in the right one stands out: at 5-13 cm out the wrong branch fit 4-30x worse (0.88-2.96 vs
    /// 0.05-0.26 px) in every look of that session, and over 67 recorded docks the lower-error branch agreed with where he
    /// sat 82 % of the time there with a ratio of 3 or more, against 54-69 % otherwise (DockBranchReplayTests CSV). So:
    /// branches on the same side, or one fitting C2SquareRmsRatio times better, decide the plan (null = keep the live
    /// pose, else 0 = A, 1 = B); otherwise Ambiguous, and he drives in along his line of sight first (C2SquareUpApproach).</summary>
    internal static (bool Ambiguous, int? Branch) C2SquareUpBranch(double yA, double yB, double rmsA, double rmsB)
    {
        bool opposite = Math.Sign(yA) != Math.Sign(yB) && Math.Max(Math.Abs(yA), Math.Abs(yB)) > C2SquareYTol;
        if (!opposite) return (false, null);
        if (rmsB >= C2SquareRmsRatio * rmsA) return (false, 0);
        if (rmsA >= C2SquareRmsRatio * rmsB) return (false, 1);
        return (true, null);
    }
    internal const double C2SquareRmsRatio = 3;
    /// <summary>Unsure of the side: face the marker centre (mx, my) and drive straight at it until he is
    /// C2SquareNearMarkerMm from it; the marker stays in front of him whichever branch is right, and his distance from the
    /// axis shrinks in proportion. Empty when he is already that close. (x, y) in either branch's charger frame.</summary>
    internal static IReadOnlyList<C2SquareMove> C2SquareUpApproach(double x, double y, double mx, double my)
    {
        double dx = mx - x, dy = my - y, dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist - C2SquareNearMarkerMm < 5) return [];
        return [new(Math.Atan2(dy, dx), dist - C2SquareNearMarkerMm)];
    }
    /// <summary>About 6 cm in front of the ramp (charger frame x = -60, the marker 86 mm further): where the session's
    /// close-in looks separated the branches.</summary>
    internal const double C2SquareNearMarkerMm = 146;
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
                // Robot session 2026-12-14: his frustration reaction (mood after a stalled reverse) cancelled the mount
                // after the first of three seat wiggles and then refused the forward retry. Held for the dock only.
                flags[(int)ReactionTrigger.Frustration]=true;
                // Robot trial 2026-12-19 (4): a hiccup reaction took the actions mid-square-up and ended the dock.
                flags[(int)ReactionTrigger.Hiccup]=true;
                acquired=true;
                manager.DisableReactionsWithLock(lockId,flags);
                if(!Current())return Fail("robot owner retired while locking the dock reaction",true);
                engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: UnexpectedMovement and Frustration lock held; cliff detection remains enabled");
                if(ClearBumpsInApproachLane(manipulation,owner,chargerId) is { Length: > 0 } cleared)
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: cleared bump obstacle(s) {cleared} in the charger's approach lane");
            }

            // C2 Vector-style flow. Replaces fused/three-sighting viewing
            // admission and the close-in bypass with native DOCKING drive-to,
            // a fresh current-origin sighting, native visual align/head, then
            // native turn/lift/backup. All budgets count failures across the
            // command; a mount recovery starts anew from drive-to.
            int driveRetries=0,alignRetries=0,mountRetries=0;
            // C2:dock-lip-slip (robot session 2026-12-16): lined up to 0.3 mm, he reversed the full 120 mm at the engine's
            // 30 mm/s with his treads slipping at the ramp lip (unexpected-movement "turned but stopped" all the way, pitch
            // +3.6 deg: nose up, never climbing; the climb that worked on 2026-12-14 reached -15 deg). After a reverse that
            // never climbed, the next one backs on faster, so he carries enough speed over the lip.
            float backupSpeed=C2FirstBackupSpeedMmps;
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
                    using var live=C2CopyBestDockPose(owner,actual,out var recentNote);
                    if(live is null || actual is null)return Rejected($"no fresh current-origin charger sighting for {stage} (memory only or unavailable); drive to view first");
                    if(recentNote is not null)engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage={stage} uses the last sighting: {recentNote}");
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
                        c2DriveOnly:drive,c2AlignOnly:align,c2SkipAlign:mount,c2BackupSpeedMmps:mount?backupSpeed:0);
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
            async Task RaiseLiftToLook(float? height)
            {
                if(height is not {} h || _robot.Sensors.LiftHeightMm is not {} now || now>=h-MountChargerAction.LiftToleranceMm)return;
                var raised=await QueueAiLiftHeightAsync(h,cancel).ConfigureAwait(false);
                engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.ChargerDockName}: lift back up from {now:F0} to {h:F0} mm to look ({(raised.EngineResult==0?"done":raised.Detail)})"));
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
                var waited=await C2WaitForDockView(owner,manipulation,manager,chargerId,stamp,origin,false,cancel,Current).ConfigureAwait(false);
                if(waited is null || !waited.StartsWith("timed out",StringComparison.Ordinal))return waited;
                // docs/docking-design.md rule 4: no new sighting is not a reason to stop while the last one still holds.
                using(engine.EnterSynchronousOwner())
                {
                    using var mutation=manipulation.World.EnterPoseMutation();
                    using var recent=C2CopyBestDockPose(owner,manipulation.World.GetLocatedObjectById(chargerId),out var note);
                    if(recent is null)return waited;
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: {waited}; going on from the last sighting ({note??"fresh"})");
                    return null;
                }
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
            async Task<(bool Done,string? Failure)> SquareUp(uint origin)
            {
                for(int step=0;step<C2SquareUpSteps;step++)
                {
                    IReadOnlyList<C2SquareMove> moves;double chargerYaw;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current())return (false,"owner retired while squaring up");
                        if(C2DockUnsafe(owner,manager) is {} unsafeReason)return (false,unsafeReason);
                        using var mutation=manipulation.World.EnterPoseMutation();
                        using var live=C2CopyBestDockPose(owner,manipulation.World.GetLocatedObjectById(chargerId),out var lookNote);
                        using var robot=manipulation.NativeMainSnapshot(owner);
                        if(live is null||robot is null)
                        {
                            engine.EmitStackLog($"{SquareUpName}: no recent sighting to plan from; using the visual line-up");
                            return (false,null);
                        }
                        if(lookNote is not null)engine.EmitStackLog($"{SquareUpName}: planning from the last sighting: {lookNote}");
                        using var inv=live.Inverse();
                        using var rel=inv.Compose(robot.Value);
                        double x=rel.Translation.X,y=rel.Translation.Y,h=rel.AngleAroundZ;
                        moves=C2SquareUpMoves(x,y,h);
                        chargerYaw=live.AngleAroundZ;
                        string probe="";
                        // C2SquareUpBranch: both branches of the sighting the live pose came from, in their own charger frames.
                        if(moves.Count>0&&_robot.LocalizationWorld.C2LastChargerFit is {} lastFit&&
                            manipulation.World.GetLocatedObjectById(chargerId) is {} seen&&seen.LastObservedTimestamp==lastFit.Stamp)
                        {
                            var f=lastFit.Fit;double rx=robot.Value.Translation.X,ry=robot.Value.Translation.Y,rh=robot.Value.AngleAroundZ;
                            (double X,double Y,double H) In(Vec3 c,double yaw)
                            {
                                double ex=rx-c.X,ey=ry-c.Y,cs=Math.Cos(yaw),sn=Math.Sin(yaw);
                                return (cs*ex+sn*ey,-sn*ex+cs*ey,Math.IEEERemainder(rh-yaw,Math.Tau));
                            }
                            var a=In(f.RawA,f.YawA);var b=In(f.RawB,f.YawB);
                            // The live pose is one of the two; if neither matches, the frames differ: leave it to the live pose.
                            bool sameFrame=Math.Min(Math.Abs(a.X-x)+Math.Abs(a.Y-y),Math.Abs(b.X-x)+Math.Abs(b.Y-y))<5;
                            var (ambiguous,branch)=sameFrame?C2SquareUpBranch(a.Y,b.Y,f.RmsA,f.RmsB):(false,null);
                            if(branch is {} pick)
                            {
                                var (bx,by,bh,byaw)=pick==0?(a.X,a.Y,a.H,f.YawA):(b.X,b.Y,b.H,f.YawB);
                                if(Math.Abs(bx-x)+Math.Abs(by-y)>=5)
                                    probe=FormattableString.Invariant($" (branch {(pick==0?"A":"B")} fits {Math.Max(f.RmsA,f.RmsB)/Math.Min(f.RmsA,f.RmsB):F1}x better: planning from it)");
                                x=bx;y=by;h=bh;chargerYaw=byaw;moves=C2SquareUpMoves(x,y,h);
                            }
                            else if(ambiguous&&C2SquareUpApproach(x,y,ChargerGeometry.MarkerXMm,0) is {Count:>0} approach)
                            {
                                moves=approach;
                                probe=FormattableString.Invariant($" (branches put him {a.Y:F0} / {b.Y:F0} mm off the axis, fits {f.RmsA:F2} / {f.RmsB:F2} px: too close to call from here, driving in toward the marker first)");
                            }
                        }
                        engine.EmitStackLog(FormattableString.Invariant($"{SquareUpName}: look {step+1}: robot in charger frame x={x:F1} y={y:F1} mm heading {h*180/Math.PI:F1} deg; {(moves.Count==0?"lined up":string.Join(", ",moves))}{probe}"));
                        if(moves.Count==0)return (true,null);
                    }
                    foreach(var move in moves)
                    {
                        if(move.TurnTo is {} heading)
                        {
                            Task<AiTurnActionResult> turn;
                            using(engine.EnterSynchronousOwner())
                            {
                                if(!Current())return (false,"owner retired while squaring up");
                                using var robot=manipulation.NativeMainSnapshot(owner);
                                float current=(float)(robot?.Value.AngleAroundZ??0),target=(float)Math.IEEERemainder(chargerYaw+heading,Math.Tau);
                                if(engine.Options.C2.DockTurnScale&&owner.C2DockTurnFactor() is var factor&&factor!=1)
                                    target=EngineRobot.C2ScaledDockTurn(current,target,factor);
                                turn=QueueAiTurnInPlaceAsync(target,MountChargerAction.TurnMaxSpeedRadPerSec,MountChargerAction.TurnAccelRadPerSec2,0,true,cancel);
                            }
                            var turned=await turn.ConfigureAwait(false);
                            if(!turned.Admitted||turned.EngineResult!=0||turned.OwnerRetired)
                            { engine.EmitStackLog($"{SquareUpName}: turn ended: {turned.Detail}; using the visual line-up"); return (false,turned.OwnerRetired?"owner retired while squaring up":null); }
                        }
                        if(Math.Abs(move.DriveMm)>=1)
                        {
                            Task<AiDriveActionResult> drive;
                            using(engine.EnterSynchronousOwner())
                            {
                                if(!Current())return (false,"owner retired while squaring up");
                                if(C2DockUnsafe(owner,manager) is {} driveUnsafe)return (false,driveUnsafe);
                                drive=QueueAiDriveStraightAsync((float)move.DriveMm,C2SquareUpSpeedMmps,false,cancel);
                            }
                            var moved=await drive.ConfigureAwait(false);
                            if(!moved.Admitted||moved.EngineResult!=0||moved.OwnerRetired)
                            { engine.EmitStackLog($"{SquareUpName}: drive ended: {moved.Detail}; using the visual line-up"); return (false,moved.OwnerRetired?"owner retired while squaring up":null); }
                        }
                    }
                    if(await Reobserve(origin).ConfigureAwait(false) is {} lost)
                    {
                        engine.EmitStackLog($"{SquareUpName}: {lost}; using the visual line-up");
                        return (false,null);
                    }
                }
                engine.EmitStackLog($"{SquareUpName}: not lined up after {C2SquareUpSteps} looks; using the visual line-up");
                return (false,null);
            }
            async Task<string?> RestoreView(uint origin)
            {
                if(await NearTurn(true).ConfigureAwait(false)==1)
                {
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=restore-view by turn in place");
                    return await Reobserve(origin).ConfigureAwait(false);
                }
                Task<AiDriveActionResult> recovery=null!;
                bool noTarget=false;
                using(engine.EnterSynchronousOwner())
                {
                    if(!Current()||owner.CurrentOriginId!=origin)return "origin changed before viewing recovery";
                    // Squared up from close in, there was no planned drive and so no viewing pose to go back to (robot
                    // trial 2026-12-19 (5) ended the dock here). Look again from where he is (rule 4: best info, don't stop).
                    if(recoveryOrigin!=origin||recoveryView is not {} goal)
                    {
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: no viewing pose to go back to; looking again from here");
                        noTarget=true;
                    }
                    else
                    {
                    if(cancel.IsCancellationRequested)return "cancelled before viewing recovery";
                    if(C2DockUnsafe(owner,manager) is {} unsafeReason)return unsafeReason;
                    if(owner.ActionList.ExternalActionsDisabled||_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||
                        _robot.Sensors.OnChargerPlatform||_robot.Sensors.OnChargerContacts)return "unsafe to restore viewing pose";
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=restore-view");
                    recovery=QueueAiGotoPoseAsync((float)goal.XMm,(float)goal.YMm,(float)goal.HeadingRad,cancel);
                    }
                }
                if(noTarget)return await Reobserve(origin).ConfigureAwait(false);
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
                // C2:dock-square-up: close in front of the charger with a fresh sighting, the square-up's still looks do the
                // approach; the planned drive to the viewing pose is for further out (robot session 2026-12-16: from 16 cm the
                // planned drive went to a stale pose, lost sight of the charger and ended the dock).
                bool close;
                Task<AiTurnActionResult>? face=null;
                using(engine.EnterSynchronousOwner())
                {
                    using var mutation=manipulation.World.EnterPoseMutation();
                    using var live=C2CopyBestDockPose(owner,manipulation.World.GetLocatedObjectById(chargerId),out _);
                    using var robot=manipulation.NativeMainSnapshot(owner);
                    close=false;
                    if(engine.Options.C2.DockSquareUp && live is not null && robot is not null)
                    {
                        using var inv=live.Inverse();
                        using var rel=inv.Compose(robot.Value);
                        close=C2SquareUpReaches(rel.Translation.X,rel.Translation.Y);
                        if(close)
                        {
                            // Robot trial 2026-12-19 (2): the search's turn carried on 46 deg past the sighting, so "in view"
                            // was behind his shoulder and the look for a new sighting timed out. Face it first.
                            double bearing=C2BearingTo(robot.Value.Translation.X,robot.Value.Translation.Y,robot.Value.AngleAroundZ,live.Translation.X,live.Translation.Y);
                            engine.EmitStackLog(FormattableString.Invariant($"{SquareUpName}: charger {-rel.Translation.X:F0} mm ahead of the ramp, {bearing*180/Math.PI:F0} deg off his nose; squaring up from here"));
                            if(Math.Abs(bearing)>C2DockFaceRad)
                                face=QueueAiTurnInPlaceAsync((float)Math.IEEERemainder(robot.Value.AngleAroundZ+bearing,Math.Tau),
                                    MountChargerAction.TurnMaxSpeedRadPerSec,MountChargerAction.TurnAccelRadPerSec2,0,true,cancel);
                        }
                    }
                }
                if(face is not null && await face.ConfigureAwait(false) is var faced && (!faced.Admitted||faced.EngineResult!=0||faced.OwnerRetired))
                    return Fail("turn to face the charger failed: "+faced.Detail,faced.OwnerRetired);
                if(!close) await NearTurn(false).ConfigureAwait(false);
                var drive=close ? new AiPickupActionResult(true,0,"square-up from here") : await Stage("drive-to",drive:true).ConfigureAwait(false);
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
                    // Seed 291 trial 6: "drive-to stage ended: Native charger mount ended" hid the cause, a planner refusal
                    // (PATH_PLANNING_FAILED_ABORT) 136 mm from the pre-dock pose. Name the engine's result (rule 6).
                    return Fail("drive-to stage ended"+(drive.EngineResult is uint dr && dr!=0 ? " with "+(ActionRunner.ResultName(dr)??$"0x{dr:X8}") : "")+": "+drive.Detail,drive.OwnerRetired);
                }
                string? denied=await Reobserve(origin).ConfigureAwait(false);
                if(denied is not null)return Fail(denied,!Current());
                // C2:dock-square-up (robot session 2026-12-16): the visual line-up steers on marker frames taken while he
                // drives; in dim light (67 ms exposure, full gain) every moving frame is blurred, the marker drops out at
                // ~16 cm, and the engine's blind steering ended him 26-43 mm off the ramp axis, so the turn was refused (no
                // mount through this path since 2026-12-14). Standing still he reads the marker in that light. So square up
                // from still sightings: look, make one short move, stop, look again, until he is where the line-up leaves
                // him (in front of the ramp, on its axis, facing it); then turn and back on. The line-up stays as fallback.
                var squared=await SquareUp(origin).ConfigureAwait(false);
                if(squared.Failure is {} squareFailure)return Fail(squareFailure,!Current());
                while(!squared.Done)
                {
                    var align=await Stage("turn-to-dock",align:true).ConfigureAwait(false);
                    if(align.Admitted && align.EngineResult==0 && !align.OwnerRetired)break;
                    last=align;
                    if(!Retry(align,ref alignRetries))return Fail("turn-to-dock stage ended: "+align.Detail,align.OwnerRetired);
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: retry turn-to-dock {alignRetries}/{C2DockStageRetries}");
                    denied=await RestoreView(origin).ConfigureAwait(false);
                    if(denied is not null)return Fail(denied,!Current());
                }
                int closesBefore=_robot.Sensors.ChargerContactCloses;
                float? lookLift=_robot.Sensors.LiftHeightMm; // the mount lowers it to back on; a retry looks again at this height
                last=await Stage("mount",mount:true).ConfigureAwait(false);
                if(last.DockReverseNoClimb)
                {
                    float was=backupSpeed>0?backupSpeed:MountChargerAction.MountSpeedMmps;
                    backupSpeed=C2NextBackupSpeed(was);
                    engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.ChargerDockName}: the reverse at {was:F0} mm/s never climbed the ramp (treads slipping at the lip); the next one backs on at {backupSpeed:F0} mm/s"));
                }
                if(last.Admitted && !last.OwnerRetired && last.EngineResult is >0 &&
                    !last.Detail.Contains("MISSING:",StringComparison.Ordinal) && !cancel.IsCancellationRequested)
                {
                    await C2WaitForChargerContact(owner,Current,cancel).ConfigureAwait(false);
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current())return Fail("owner retired while waiting for charger contacts",true);
                        if(C2DockUnsafe(owner,manager) is {} unsafeReason)return Fail(unsafeReason);
                        if(_robot.Sensors.OnChargerPlatform && !_robot.Sensors.OnChargerContacts)return Fail("on charger platform without confirmed contacts; no retry");
                    }
                    if(await C2ContactsHeld(owner,Current,cancel).ConfigureAwait(false))
                        using(engine.EnterSynchronousOwner())
                            return last with { Detail=last.Detail+"; charger contacts confirmed after native result; no retry",
                                ConfirmedDockContactTimestamp=owner.StoredState?.Timestamp };
                    bool brushed;
                    using(engine.EnterSynchronousOwner())brushed=Current()&&_robot.Sensors.ChargerContactCloses>closesBefore&&
                        _robot.Sensors.OffTreadsState==OffTreadsState.OnTreads&&!_robot.Sensors.OnChargerPlatform;
                    if(brushed && mountRetries<C2DockStageRetries)
                    {
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: contacts touched but did not hold; backing on {C2BrushBackOnMm:F0} mm");
                        if(await C2BackOnFromRampEdge(owner,Current,cancel,C2BrushBackOnMm).ConfigureAwait(false) is {} heldAt)
                            return last with { Detail=last.Detail+"; seated after the contacts slipped open", ConfirmedDockContactTimestamp=heldAt };
                    }
                }
                if(last.Admitted && last.EngineResult==0 && !last.OwnerRetired)
                {
                    if(await C2ContactsHeld(owner,Current,cancel).ConfigureAwait(false))return last;
                    bool slipped;
                    using(engine.EnterSynchronousOwner())slipped=Current()&&_robot.Sensors.OffTreadsState==OffTreadsState.OnTreads&&!_robot.Sensors.OnChargerPlatform;
                    if(!slipped)return last;
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: mount reported success but the contacts did not hold; backing on {C2BrushBackOnMm:F0} mm");
                    if(await C2BackOnFromRampEdge(owner,Current,cancel,C2BrushBackOnMm).ConfigureAwait(false) is {} heldAt)
                        return last with { Detail=last.Detail+"; seated after the contacts slipped open", ConfirmedDockContactTimestamp=heldAt };
                    return Fail("mount reported success but the contacts did not hold");
                }
                // C2:dock-back-until-contact (plan revision F1): the continuous reverse ended without contacts. The attempt ends
                // where he stands; no forward recovery, no re-line-up here. The caller goes back to the staging spot.
                if(last.DockBackUntilContactEnd is {} f1End && !last.OwnerRetired)
                    return Fail($"{CozmoC2Settings.DockBackUntilContactName}: back-on ended without contacts, {f1End}");
                // Seating ended without contacts, off the platform: the engine's own answer to a failed turn-and-mount is a
                // forward drive to position for a retry (MountChargerAction.CheckIfDone 0x0054E3D4..0x0054E3E8, 120 mm at
                // 100 mm/s). Do that, turn back to face the charger and line up again within the mount retry budget,
                // instead of ending the dock (robot session 2026-12-09 evening: "you keep giving up too quick").
                // A reverse that never climbed (treads slipping at the lip, robot session 2026-12-16: the drive timed out
                // stuck there) gets the same recovery: forward off the lip, turn back, look, line up, and back on faster.
                if(last.DockSeatAttempts>0 || last.DockReverseNoClimb && !last.OwnerRetired)
                {
                    if(last.OwnerRetired||cancel.IsCancellationRequested||mountRetries++>=C2DockStageRetries)
                        return Fail("bounded seating ended without contact");
                    engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.ChargerDockName}: seating ended without contact; engine forward retry {MountChargerAction.RetryDriveMm:F0} mm, turn back, line up again {mountRetries}/{C2DockStageRetries}"));
                    // A reaction still playing (the lock covers only some triggers) would refuse the retry; wait up to 8 s.
                    for(int waited=0;waited<80;waited++)
                    {
                        using(engine.EnterSynchronousOwner())
                            if(!Current()||!owner.ActionList.ExternalActionsDisabled)break;
                        await Task.Delay(100,cancel).ConfigureAwait(false);
                    }
                    Task<AiDriveActionResult> forward;uint forwardFrom;
                    using(engine.EnterSynchronousOwner())
                    {
                        if(!Current()||owner.CurrentOriginId!=origin)return Fail("owner/origin changed after seating",true);
                        if(C2DockUnsafe(owner,manager) is {} seatUnsafe)return Fail(seatUnsafe);
                        if(_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||_robot.Sensors.OnChargerContacts||_robot.Sensors.OnChargerPlatform)
                            return Fail("bounded seating ended without contact; unsafe to drive forward");
                        forwardFrom=owner.StoredState?.Timestamp??0;
                        forward=QueueAiDriveStraightAsync(MountChargerAction.RetryDriveMm,MountChargerAction.RetrySpeedMmps,false,cancel);
                    }
                    var moved=await forward.ConfigureAwait(false);
                    engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=seat-retry-forward, result={moved.EngineResult:X8}");
                    if(!moved.OwnerRetired && !cancel.IsCancellationRequested && (moved.EngineResult!=0||!moved.Admitted) &&
                        C2StoppedAtRampEdge(_robot.Sensors.CliffHistory,forwardFrom))
                    {
                        // Robot trial 2026-12-18: up the ramp but 17 mm short of the contacts, the forward retry was stopped
                        // after 0.2 s by his cliff sensor: the ramp's own front edge. He was still on the ramp, so the dock
                        // gave up; seconds later his cliff reaction backed him away from the "edge" straight onto the
                        // contacts. Back on deliberately instead.
                        engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: forward retry stopped at the ramp's front edge (cliff): still on the ramp, backing on {C2EdgeBackOnMm:F0} mm");
                        if(await C2BackOnFromRampEdge(owner,Current,cancel).ConfigureAwait(false) is {} contactAt)
                            return last with { Detail=last.Detail+"; seated after backing on from the ramp edge", ConfirmedDockContactTimestamp=contactAt };
                    }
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
                    await RaiseLiftToLook(lookLift).ConfigureAwait(false);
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

    internal const float C2EdgeBackOnMm = 60, C2EdgeBackOnSpeedMmps = 60;

    /// <summary>The forward retry off the ramp was stopped by his cliff sensor: a cliff since the drive began.</summary>
    internal static bool C2StoppedAtRampEdge(IReadOnlyList<CliffReport> cliffs,uint since) =>
        since!=0 && cliffs.Any(c=>c.Timestamp>=since);

    /// <summary>
    /// Still on the ramp after the forward retry hit its front edge: let any cliff reaction finish (it may seat him
    /// itself), then back on; returns the robot timestamp when the contacts close, or null.
    /// </summary>
    internal async Task<uint?> C2BackOnFromRampEdge(EngineRobot owner,Func<bool> current,CancellationToken cancel,float backMm=C2EdgeBackOnMm)
    {
        for(int waited=0;waited<80;waited++)
        {
            using(owner.Engine.EnterSynchronousOwner())
            {
                if(!current())return null;
                if(_robot.Sensors.OnChargerContacts)return owner.StoredState?.Timestamp;
                if(!owner.ActionList.ExternalActionsDisabled)break;
            }
            await Task.Delay(100,cancel).ConfigureAwait(false);
        }
        Task<AiDriveActionResult> back;
        using(owner.Engine.EnterSynchronousOwner())
        {
            if(!current()||_robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads)return null;
            back=QueueAiDriveStraightAsync(-backMm,C2EdgeBackOnSpeedMmps,false,cancel);
        }
        var r=await back.ConfigureAwait(false);
        owner.Engine.EmitStackLog($"{CozmoC2Settings.ChargerDockName}: stage=edge-back-on, result={r.EngineResult:X8}");
        if(await C2ContactsHeld(owner,current,cancel).ConfigureAwait(false))
            using(owner.Engine.EnterSynchronousOwner())return owner.StoredState?.Timestamp;
        return null;
    }

    internal static readonly TimeSpan C2ContactHold = TimeSpan.FromMilliseconds(500), C2ContactHoldWait = TimeSpan.FromSeconds(2.5);
    internal const float C2BrushBackOnMm = 20;

    /// <summary>
    /// Docked means the contacts stay closed with his wheels stopped for <see cref="C2ContactHold"/>. Robot trials
    /// 2026-12-18: twice the seat wiggle's 6 mm forward step at 120 mm/s brushed the contacts for 0.1 s on its way off
    /// them; the brush was taken as docked and he was left a few mm short, off the charger.
    /// </summary>
    internal async Task<bool> C2ContactsHeld(EngineRobot owner,Func<bool> current,CancellationToken cancel)
    {
        var until=DateTime.UtcNow+C2ContactHoldWait; DateTime? heldSince=null;
        while(DateTime.UtcNow<until)
        {
            using(owner.Engine.EnterSynchronousOwner())
            {
                if(!current())return false;
                if(_robot.Sensors.OnChargerContacts && !_robot.Sensors.WheelsMoving)heldSince??=DateTime.UtcNow;
                else heldSince=null;
            }
            if(heldSince is {} h && DateTime.UtcNow-h>=C2ContactHold)return true;
            await Task.Delay(50,cancel).ConfigureAwait(false);
        }
        return false;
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

    // Robot session 2026-12-14: a bump (unexpected movement) near the ramp left a CollisionObstacle in front of the
    // charger; from then on every DOCKING pre-action pose was "in the swept footprint" of it (NO_PREACTION_POSES, three
    // mounts in a row from a square 16 cm start). A bump inside the charger's own approach lane is the charger itself.
    internal const double ApproachLaneBackMm=-300,ApproachLaneFrontMm=60,ApproachLaneHalfWidthMm=90;
    internal static bool InApproachLane(Pose3d charger,Pose3d obstacle)
    {
        using var rel=new Pose3d();
        if(!Pose3d.GetWithRespectTo(obstacle,charger,rel))return false;
        var t=rel.Translation;
        return t.X>=ApproachLaneBackMm&&t.X<=ApproachLaneFrontMm&&Math.Abs(t.Y)<=ApproachLaneHalfWidthMm;
    }
    internal static string ClearBumpsInApproachLane(ManipulationSystem manipulation,EngineRobot owner,uint chargerId)
    {
        var charger=manipulation.World.GetLocatedObjectById(chargerId);
        if(charger is null||charger.OriginId!=owner.CurrentOriginId)return "";
        var filter=new BlockWorldFilter();
        filter.AllowedTypes.Add(ObjectType.CollisionObstacle);
        filter.Predicates.Add(o=>InApproachLane(charger.NativePose,o.NativePose));
        return string.Join(",",manipulation.World.DeleteLocatedObjects(filter).Select(o=>o.ObjectId));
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
    internal static Pose3d? C2CopyLiveDockPose(EngineRobot owner,ObservableObject? actual,uint? observedAfter=null,uint freshnessMs=C2DockFreshnessMs)
    {
        if(actual is not { Type:ObjectType.Charger_Basic,IsLocated:true } ||
            actual.OriginId!=owner.CurrentOriginId || owner.StoredState is not { } state ||
            actual.LastObservedTimestamp==0 ||
            (observedAfter.HasValue && unchecked((int)(actual.LastObservedTimestamp-observedAfter.Value))<=0) ||
            unchecked(state.Timestamp-actual.LastObservedTimestamp)>freshnessMs)
            return null;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        using var local=new Pose3d();
        if(!Pose3d.GetWithRespectTo(actual.NativePose,origin,local))return null;
        return new Pose3d(Rotation3d.FromAngleAxis((float)local.AngleAroundZ,new Vec3(0,0,1)),
            new Vec3(local.Translation.X,local.Translation.Y,0),parent:origin);
    }

    // C2 (robot session 2026-12-19, night): from the final line-up spot ~10 cm out the marker can drop out of view
    // (light on the raised lift misses the lower face), so a 2 s freshness rule refused the turn-and-backup although
    // he had seen the charger 5 s earlier and moved only 30 mm. Native mount docks from the located charger pose
    // without such an age bound. Accept the last current-origin sighting for the mount stage while his own motion
    // since it is small enough that odometry keeps the charger pose good to about a millimetre.
    internal const uint C2DockRecentMountMs = 15000;
    internal const double C2DockRecentMoveMm = 60, C2DockRecentTurnDeg = 10;
    internal static bool C2DockRecentMotionOk(double movedMm,double turnedDeg)=>
        movedMm<=C2DockRecentMoveMm && turnedDeg<=C2DockRecentTurnDeg;
    /// <summary>The best charger pose the dock has: a live sighting, else the last one while his own motion since keeps it
    /// good (docs/docking-design.md rule 4: every stage uses the same rule, so none demands a newer sighting than another).</summary>
    internal static Pose3d? C2CopyBestDockPose(EngineRobot owner,ObservableObject? actual,out string? note)
    {
        note=null;
        return C2CopyLiveDockPose(owner,actual) ?? C2CopyRecentDockPose(owner,actual,out note);
    }
    /// <summary>Within this of his nose the marker is well inside the picture (Cozmo's camera sees about +-29 deg).</summary>
    internal const double C2DockFaceRad = 20 * Math.PI / 180;
    internal static double C2BearingTo(double rx,double ry,double rh,double cx,double cy)=>
        Math.IEEERemainder(Math.Atan2(cy-ry,cx-rx)-rh,Math.Tau);
    internal static Pose3d? C2CopyRecentDockPose(EngineRobot owner,ObservableObject? actual,out string? note)
    {
        note=null;
        if(actual is not { Type:ObjectType.Charger_Basic,IsLocated:true } || actual.OriginId!=owner.CurrentOriginId ||
            owner.StoredState is not { } state || actual.LastObservedTimestamp==0)return null;
        uint age=unchecked(state.Timestamp-actual.LastObservedTimestamp);
        if(age>C2DockRecentMountMs || owner.Engine.C2ChargerMemory.RobotAtSighting(owner,actual.LastObservedTimestamp) is not { } at)
            return null;
        var origin=owner.GetNativeOrigin(owner.CurrentOriginId);
        using var now=new Pose3d();
        if(!Pose3d.GetWithRespectTo(owner.GetCheckedMainPose(),origin,now))return null;
        double dx=now.Translation.X-at.X, dy=now.Translation.Y-at.Y, moved=Math.Sqrt(dx*dx+dy*dy);
        double turned=Math.Abs(Math.IEEERemainder(now.AngleAroundZ-at.Yaw,Math.Tau))*180/Math.PI;
        if(!C2DockRecentMotionOk(moved,turned))return null;
        note=FormattableString.Invariant($"{age} ms old; moved {moved:F0} mm, turned {turned:F1} deg since");
        return C2CopyLiveDockPose(owner,actual,null,C2DockRecentMountMs);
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
