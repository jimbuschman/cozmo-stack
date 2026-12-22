using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot.Manipulation;

// fidelity: M13-008, M12-022
internal sealed class NativeDriveToMountChargerRunner : CompoundActionSequential
{
    internal NativeDriveToObjectRunner Drive { get; }
    internal MountChargerAction Mount { get; }
    internal bool C2CloseIn { get; }
    internal TaskCompletionSource<(uint Result, bool OwnerRetired)>? AiNativeEnded;
    internal EngineRobot? AiOwner;
    internal string? HostUnavailable { get; private set; }
    internal ObservableObject? C2Geometry { get; private set; }

    internal NativeDriveToMountChargerRunner(ManipulationSystem m, EngineRobot owner, uint id, Func<bool> current,
        ObservableObject? c2Geometry = null, bool c2CloseIn = false, bool c2DriveOnly=false, bool c2AlignOnly=false, bool c2SkipAlign=false,
        float c2BackupSpeedMmps=0)
        : base(() => m.Robot.Engine.Timer.SecondsF)
    {
        SourceLog = (level, channel, key, text) => m.Robot.Engine.EmitSourceLog(level, channel, key, text);
        SeedNativeEmptyCompletion();
        bool Live() => current() && !DestructionObserved;

        // 0x0054E7FE..0x0054E836: the original robot and ID, Docking(0),
        // distance 0, useApproachAngle false, angle 0, useManualSpeed false (caller stack bool).
        Drive = new(m, owner, id, PreActionType.Docking, Live);
        Drive.Unavailable = Unavailable;
        C2Geometry = c2Geometry;
        Drive.C2ChargerGeometry = c2Geometry;
        if(c2DriveOnly)
        {
            Drive.Action.PreActionAngleTolerance=CozmoMotion.C2DockDriveAngleToleranceRad;
            Drive.C2FreshGeometryAtEnd=true;
        }
        // 0x0054E856..0x0054E87A: same robot, copied ID, +0x80=false (handler
        // useManualSpeed), +0x81=false (handler literal zero).
        Mount = new(m, id, flag80: false, flag81: false) { C2Geometry = c2Geometry, C2BackupSpeedMmps = c2BackupSpeedMmps };
        // 0x0054E848 / 0x0054E88A: append both in order, both bools zero; no proxy.
        C2CloseIn = c2Geometry is not null && c2CloseIn;
        if (!C2CloseIn) AddAction(Drive, false, false);
        else Drive.RetireNeverAdmittedTree(); // C2 uses the handler's MountCharger-only branch (0x0052A2D6).
        if(!c2DriveOnly)AddAction(new MountRunner(m, owner, Mount, Live,c2AlignOnly,c2SkipAlign), false, false);
    }

    private void Unavailable(NativeActionUnavailable error)
    {
        HostUnavailable ??= error.Message;
        SteppedBehavior.ReportMissing("M13-008 mount input unavailable: " + error.Message);
        if (AiOwner is { } owner)
            owner.ActionList.DeferHostCleanup(() => { if (owner.ActionList.ContainsRunner(this)) owner.ActionList.Cancel(Tag); });
    }

    public override uint Update()
    {
        int depth = Watcher?.HostUpdateDepth ?? 0;
        try { return base.Update(); }
        catch (NativeActionUnavailable error)
        {
            Watcher?.UnwindUnavailableHostUpdate(depth);
            Unavailable(error);
            return EngineActionResult.Running;
        }
    }

    private void ReleaseC2Geometry()
    {
        var snapshot=C2Geometry;
        C2Geometry=null; Drive.C2ChargerGeometry=null; Mount.C2Geometry=null;
        snapshot?.DisposeC2ChargerGeometry();
    }

    internal override bool RetireNeverAdmittedTree()
    {
        if(!base.RetireNeverAdmittedTree())return false;
        ReleaseC2Geometry();
        return true;
    }

    public override void WatcherEnding()
    {
        if (DestructionObserved) return;
        base.WatcherEnding();
        ReleaseC2Geometry();
        if (AiOwner is { } owner)
            AiNativeEnded?.TrySetResult((State, owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot, owner)));
    }

    private sealed class MountRunner : NativeVisionRunner
    {
        private readonly MountChargerAction _mount;
        private readonly EngineRobot _owner;
        private readonly bool _c2AlignOnly,_c2SkipAlign;
        private CompoundActionSequential? _stage;
        private Stage _phase;

        private enum Stage { Align, Mount, Retry, Seat }
        private BackupRunner? _backup;
        private uint? _c2ReverseFailure;

        private bool SeatSafe()=>M.Robot.Sensors.OffTreadsState==OffTreadsState.OnTreads &&
            M.Robot.Sensors.CliffSensorEnabled && !M.Robot.Sensors.CliffDetectedByEvent &&
            !M.Robot.Sensors.CliffDetectedNow && !_owner.C2CliffHoldActive &&
            _owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected)==true;
        private const int MaxSeatAttempts=3;
        // Vector's design, read for the design only (BehaviorWiggleOntoChargerContacts, victor engine/aiComponent/
        // behaviorComponent/behaviors/basicWorldInteractions): back up 15 mm at 100 mm/s, done once the contacts hold, then
        // forward 6 mm at 120 mm/s, stopping on contacts. Cozmo's engine has no seat step after a stalled backup.
        // Robot session 2026-12-09 evening: after a ramp-lip stall the engine-speed (30 mm/s) seat reverses spun the
        // wheels at the lip, 120 mm by odometry with no contacts, while the faster back-up of his cliff reaction put him
        // on. The earlier small turns (+-0.08 rad) mid-ramp tipped him into the pitch stop, so the wiggle is straight.
        // 2026-12-14 table: stalled on the lip 7.5 mm short; three 15 mm wiggles (net 9 mm after each 6 mm forward) never
        // seated him, and the operator saw he only needed to back up more. Each wiggle now backs further (15, 30, 45 mm);
        // the back-up still ends the moment the contacts hold.
        private const float WiggleBackMm=15,WiggleBackMmps=100,WiggleForwardMm=6,WiggleForwardMmps=120;
        private float WiggleBackFor(int attempt)=>WiggleBackMm*Math.Max(1,attempt);
        private bool _seatForwardPending;
        // Hardware 2026-12-15: he reached the ramp a little crooked; each (growing) seat wiggle turned him further until
        // one tread was up on the ramp and one on the table, 38 mm past the docked spot, and the engine read the tilt as a
        // pick-up. The wiggles assume he is square: stop seating once he has twisted from where seating began, and let
        // the forward retry line him up again.
        internal const double SeatMaxTwistRad=0.15;
        private double? _seatStartHeading;
        private bool SeatTwisted()
        {
            double heading;
            using(M.World.EnterPoseMutation())heading=_owner.GetCheckedMainPose().AngleAroundZ;
            if(_seatStartHeading is not {} start){_seatStartHeading=heading;return false;}
            double twist=Math.IEEERemainder(heading-start,2*Math.PI);
            if(Math.Abs(twist)<=SeatMaxTwistRad)return false;
            _owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-dock: seating twisted {twist*180/Math.PI:F1} deg off the line he started on; stopping the seat wiggles"));
            return true;
        }
        private uint StartSeat()
        {
            if(!SeatSafe()||!Live())return (uint)ActionResult.RetryDriveDone;
            if(M.Robot.Sensors.OnChargerContacts)return _mount.BackupCheckIfDone(()=>EngineActionResult.Running,_owner);
            if(SeatTwisted())return (uint)ActionResult.RetryDriveDone;
            // Operator C2 policy. Native DriveStraight 0x005475F6; contact-first native backup CheckIfDone 0x0054E7A8.
            if(_seatForwardPending)
            {
                _seatForwardPending=false;
                _owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-dock: seat wiggle {_mount.C2SeatAttempts}/{MaxSeatAttempts}, forward {WiggleForwardMm:F0} mm at {WiggleForwardMmps:F0} mm/s"));
                SetStage(Stage.Seat,new DriveStraightAction(M,_owner,WiggleForwardMm,WiggleForwardMmps,false));
                return CheckIfDone();
            }
            if(_mount.C2SeatAttempts==MaxSeatAttempts)return (uint)ActionResult.RetryDriveDone;
            ++_mount.C2SeatAttempts;
            _seatForwardPending=true;
            float back=WiggleBackFor(_mount.C2SeatAttempts);
            _owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-dock: seat wiggle {_mount.C2SeatAttempts}/{MaxSeatAttempts}, back {back:F0} mm at {WiggleBackMmps:F0} mm/s (engine reverse remaining {_mount.C2LipRemainingMm:F1} mm)"));
            SetStage(Stage.Seat,new BackupRunner(M,_owner,_mount,back,seat:true,speedMmps:WiggleBackMmps));
            return CheckIfDone();
        }
        private bool Live() => ScopedCurrent && !DestructionObserved;
        protected override string ActionName => "MountCharger";
        public override string? NativeName => ActionName;
        public override byte? GetCompletionVariant() => 6;

        internal MountRunner(ManipulationSystem m, EngineRobot owner, MountChargerAction mount, Func<bool> current,bool c2AlignOnly=false,bool c2SkipAlign=false)
            : base(m, 0x11, 7) // IAction constructor at 0x0054E046.
        {
            ScopedOwner = _owner = owner;
            ScopedParentCurrent = current;
            _mount = mount;
            _c2AlignOnly=c2AlignOnly;_c2SkipAlign=c2SkipAlign;
        }

        public override int Init()
        {
            using var mutation = M.World.EnterPoseMutation();
            if (!Live()) return unchecked((int)EngineActionResult.Cancelled);
            var result = _mount.Initialize(); // 0x0054E106..0x0054E126, includes the charger ID store.
            if (result != ActionResult.Success) return unchecked((int)result);
            if(_c2SkipAlign)return unchecked((int)StartTurnAndMount());

            SetStage(Stage.Align,
                new AlignRunner(M, _owner, _mount.CreateAlignAction(), Live, _mount.C2Geometry),
                M.Robot.Motion.CreateNativeHeadChild(0, MountChargerAction.HeadToleranceRad,
                    CozmoMotion.ActionDefaultHeadSpeedRadPerSec, CozmoMotion.ActionDefaultHeadAccelRadPerSec2, _owner, Live));
            return 0;
        }

        public override uint CheckIfDone()
        {
            if (!Live()) return EngineActionResult.Cancelled;
            if(_phase==Stage.Seat)
            {
                if(M.Robot.Sensors.OnChargerContacts)return _mount.BackupCheckIfDone(()=>EngineActionResult.Running,_owner);
                if(!SeatSafe()||SeatTwisted())return EngineActionResult.Cancelled;
            }
            uint result = _stage!.Update();
            if (!Live()) return EngineActionResult.Cancelled;
            if (result == EngineActionResult.Running) return result;

            if (_phase == Stage.Align && result == 0)
            {
                if(_c2AlignOnly)return 0;
                uint configured=StartTurnAndMount();
                if(configured!=0)return configured;
                return CheckIfDone();
            }

            if (_phase == Stage.Mount && result != 0)
            {
                // C2 retries return to the viewing/re-observation owner instead of
                // starting the original 0x0054E3D4..0x0054E3E8 blind forward retry.
                if(_mount.C2Geometry is not null)
                {
                    // C2:dock-back-until-contact (plan revision F1): the one continuous reverse ended without contacts. End the
                    // attempt where he stands: no extended back-on, no seat wiggles, no forward recovery off the ramp.
                    if(_backup is {UntilContact:true,ReverseStarted:true} f1)
                    {
                        string why=f1.UntilContactEnd();
                        _mount.C2BackUntilContactEnd=why;
                        _owner.Engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.DockBackUntilContactName}: reverse ended without contacts after {f1.BackedMm():F0} of {f1.BudgetMm:F0} mm, {why} (result {result:X8}); ending the attempt where he stands"));
                        return result;
                    }
                    if(_backup?.StallAtLip==true && SeatSafe() &&
                        result is (uint)ActionResult.RetryDriveDone or (uint)ActionResult.FailedTraversingPath)
                        return StartSeat();
                    // The full reverse ran out without contacts after climbing the ramp: he is on or at the platform,
                    // so seat backwards instead of the forward recovery off the charger (robot session 2026-12-09:
                    // crested at -14.5 deg, level on the platform, one tread slipping, then driven off).
                    // Continue straight with the engine's own backup (BackupOntoChargerAction 0x0054E7A8: 120 mm at 30 mm/s,
                    // success on contacts, 0x0400000A below -15 deg), once; no seat turns on the ramp (2026-12-09: the
                    // +-0.08 rad seat turns mid-ramp tipped him into the pitch stop).
                    if(_backup is {Climbed:true,Extended:false} && SeatSafe() && result==(uint)ActionResult.RetryDriveDone)
                    {
                        _owner.Engine.EmitStackLog("C2:charger-dock: reverse ended without contacts after climbing the ramp; continuing the engine backup once more");
                        var more=new BackupRunner(M,_owner,_mount,Math.Abs(MountChargerAction.MountDriveMm),seat:true){ Extended=true };
                        _backup=more;
                        SetStage(Stage.Mount,more);
                        return CheckIfDone();
                    }
                    // Vector-style C2 stages use the original Cozmo forward
                    // recovery only on category-4 and only when safe/facing away.
                    if(!_c2SkipAlign || !CozmoMotion.C2DockRetryResult(result) || !SeatSafe() || M.Robot.Sensors.OnChargerContacts || M.Robot.Sensors.OnChargerPlatform)return result;
                    // A started reverse can lose its marker. Use the native
                    // 120mm/100mm/s forward retry (0x0054E742/0x0054E748,
                    // 0x0054E3D4..0x0054E3E8), undoing up to the full backup.
                    if(_backup?.ReverseStarted==true)
                    {
                        _c2ReverseFailure=result;
                        _mount.C2ReverseRecoveryStarted=true;
                        string where="";
                        if(M.World.GetLocatedObjectById(_mount.ChargerId) is {} missed && missed.OriginId==_owner.CurrentOriginId)
                        {
                            using var endPose=_owner.CopyCheckedMainPose();
                            if(endPose is not null)where="; at the end of the reverse "+MountChargerAction.C2DockFrame(missed.NativePose,endPose);
                        }
                        _owner.Engine.EmitStackLog($"C2:charger-dock: stage=ramp-recovery-forward, distanceMm={MountChargerAction.RetryDriveMm}, speedMmps={MountChargerAction.RetrySpeedMmps}, nativeReverseResult={result:X8}{where}");
                        SetStage(Stage.Retry,new DriveStraightAction(M,_owner,MountChargerAction.RetryDriveMm,MountChargerAction.RetrySpeedMmps,false));
                        return CheckIfDone();
                    }
                    using var currentPose=M.World.EnterPoseMutation();
                    var target=M.World.GetLocatedObjectById(_mount.ChargerId);
                    // The original 0x0054E374 checks charger yaw vs robot yaw.
                    // Use the native located object in the same origin, never
                    // historical memory. Fresh sighting required for next approach.
                    if(target is null || target.OriginId!=_owner.CurrentOriginId || !target.IsLocated || _mount.InsideRetryWindow(_owner))return result;
                }
                using var mutation = M.World.EnterPoseMutation();
                if (!_mount.InsideRetryWindow(_owner))
                {
                    // 0x0054E3D4..0x0054E3E8: start the retry on the same update.
                    EmitSource(EngineLogLevel.Warning, null, "MountChargerAction.CheckIfDone.PositionForRetry",
                        $"Turning and mounting the charger failed (action result = {(ActionResult)result}). Driving forward to position for a retry.");
                    if (!Live()) return EngineActionResult.Cancelled;
                    SetStage(Stage.Retry, new DriveStraightAction(M, _owner,
                        MountChargerAction.RetryDriveMm, MountChargerAction.RetrySpeedMmps, false));
                    return CheckIfDone();
                }
            }
            if(_phase==Stage.Seat && (result is (uint)ActionResult.RetryDriveDone or (uint)ActionResult.FailedTraversingPath ||
                result==0 && !M.Robot.Sensors.OnChargerContacts))
                return StartSeat();
            if(_phase==Stage.Retry && _c2ReverseFailure is uint reverseFailure)
            {
                _owner.Engine.EmitStackLog($"C2:charger-dock: stage=ramp-recovery-forward, result={result:X8}");
                _mount.C2ReverseRecoveryCompleted=result==0;
                return result==0?reverseFailure:result;
            }
            return _phase == Stage.Retry && result == 0 ? (uint)MountChargerAction.RetryDriveResult : result;
        }

        private uint StartTurnAndMount()
        {
        // 0x0054E458 configures the original turn/lift/backup compound.
            using var mutation = M.World.EnterPoseMutation();
            var (configured, angle, liftBelow) = _mount.ConfigureTurnAndMount(_owner);
            if (configured != 0) return configured;
            var turn = new NativeTurnInPlaceRunner(M, _owner, angle,
                MountChargerAction.TurnMaxSpeedRadPerSec, MountChargerAction.TurnAccelRadPerSec2, 0, true)
                { ScopedParentCurrent = Live };
            BackupRunner backup;
            if(_mount.C2Geometry is not null && _owner.Engine.Options.C2.DockBackUntilContact)
            {
                // F1: one reverse, the main and the extended back-on together, ending on the contacts.
                float speed=_mount.C2BackupSpeedMmps>0?_mount.C2BackupSpeedMmps:MountChargerAction.MountSpeedMmps;
                backup=new BackupRunner(M,_owner,_mount,C2BackUntilContactMm,false,_mount.C2BackupSpeedMmps)
                    { UntilContact=true, TimeoutSeconds=Math.Max(MountChargerAction.BackupTimeoutSec,C2BackUntilContactMm/speed+2) };
            }
            else backup = _mount.C2BackupSpeedMmps > 0
                ? new BackupRunner(M, _owner, _mount, Math.Abs(MountChargerAction.MountDriveMm), false, _mount.C2BackupSpeedMmps)
                : new BackupRunner(M, _owner, _mount);
            _backup = backup;
            if (liftBelow)
                SetStage(Stage.Mount, turn,
                    M.Robot.Motion.CreateNativeLiftChild(MountChargerAction.LiftHeightForMountMm,
                        MountChargerAction.LiftToleranceMm, _owner, Live), backup);
            else SetStage(Stage.Mount, turn, backup);
            return 0;
        }

        private void SetStage(Stage phase, params ActionRunner[] children)
        {
            EndStage();
            if (!Live())
            {
                foreach (var child in children) child.RetireNeverAdmittedTree();
                return;
            }
            _phase = phase;
            _stage = new(() => M.Robot.Engine.Timer.SecondsF)
                { SuppressTrackLocking = true, Watcher = Watcher, SourceLog = SourceLog };
            _stage.SeedNativeEmptyCompletion();
            foreach (var child in children) _stage.AddAction(child, false, false);
        }

        private void EndStage()
        {
            var stage = _stage;
            _stage = null;
            stage?.Prep();
            stage?.WatcherEnding();
        }

        public override void WatcherEnding()
        {
            EndStage();
            base.WatcherEnding();
        }
    }

    /// <summary>C2:dock-back-until-contact (F1): the reverse budget, the engine's 120 mm main back-on plus the 120 mm
    /// extended back-on that closed the contacts in 25 of the 33 recorded seats (N4, 2026-12-21).</summary>
    internal const float C2BackUntilContactMm=240;
    /// <summary>F1: a reverse whose tilt from where it began passed 5 deg reached the ramp (N4: on-ramp misses tilted 6.1 deg and more).</summary>
    internal const double C2OnRampTiltRad=5*Math.PI/180;
    /// <summary>F1: past -25 deg of tilt he is rearing, not climbing (good climbs reach 13-19 deg; 12-19 rears reached 57).</summary>
    internal const double C2RearingTiltRad=-25*Math.PI/180;

    internal static bool C2IsRampLipStall(double remainingMm,uint startStamp,uint now,UnexpectedMovementReport movement)
        => remainingMm>=0 && remainingMm<=20 && unchecked((int)(movement.Timestamp-startStamp))>0 &&
            unchecked(now-movement.Timestamp)<=500 && float.IsFinite(movement.AverageLeftMmps) &&
            float.IsFinite(movement.AverageRightMmps) && movement.AverageLeftMmps<0 && movement.AverageRightMmps<0 &&
            movement.Type is UnexpectedMovementType.TurnedButStopped or UnexpectedMovementType.TurnedInOppositeDirection;

    private sealed class BackupRunner(ManipulationSystem m, EngineRobot owner, MountChargerAction mount,
        float distanceMm,bool seat=false,float speedMmps=0)
        : DriveStraightAction(m, owner, -Math.Abs(distanceMm), speedMmps>0?speedMmps:MountChargerAction.MountSpeedMmps, false)
    {
        // Original factory shape remains available to the native baseline and
        // the recorded post-alignment fixture.
        internal BackupRunner(ManipulationSystem m,EngineRobot owner,MountChargerAction mount)
            :this(m,owner,mount,Math.Abs(MountChargerAction.MountDriveMm),false) { }
        public override float TimeoutSeconds { get; set; } = MountChargerAction.BackupTimeoutSec;
        private Vec3 _start;
        private double _heading;
        private uint _stamp,_origin;
        private bool _initialized,_pitchLogged;
        private float? _minimumPitch;
        private uint? _pitchCrossedAt;
        internal bool StallAtLip { get; private set; }
        /// <summary>C2 design (no engine counterpart): the reverse climbed the charger ramp when its pitch fell past half of the
        /// engine's own backup limit (MaxBackupPitchRad, 0x0054E7CC). Flat reverses stay within about 2 deg; every climb in the
        /// 2026-12-09 sessions reached 10 deg or more.</summary>
        internal bool Extended { get; init; }
        /// <summary>C2:dock-back-until-contact: one continuous reverse that ends on the contacts (or the budget, or rearing).</summary>
        internal bool UntilContact { get; init; }
        internal float BudgetMm=>Math.Abs(distanceMm);
        private double? _contactsAtMm;
        private bool _reared;
        internal double BackedMm()
        {
            if(!_initialized)return 0;
            using(m.World.EnterPoseMutation())
            {
                var d=owner.GetCheckedMainPose().Translation-_start;
                return -(d.X*Math.Cos(_heading)+d.Y*Math.Sin(_heading));
            }
        }
        private double TiltRad=>(_minimumPitch??0)-(_basePitch??0);
        internal bool OnRamp=>TiltRad< -C2OnRampTiltRad || m.Robot.Sensors.OnChargerPlatform;
        internal string UntilContactEnd()=>FormattableString.Invariant(
            $"{(_reared?"rearing":OnRamp?"on the ramp":"never tilted")} (tilt {TiltRad*180/Math.PI:F1} deg{(m.Robot.Sensors.OnChargerPlatform?", platform flag set":"")})");
        // Review 2026-12-18: flat floor reads +2..+5 deg, so an absolute test needed ~12 deg of real tilt and counted
        // reverses that climbed and seated as "never climbed". Measure from the pitch he had when the reverse began.
        internal bool Climbed=>_minimumPitch is {} p && p-(_basePitch??0)<MountChargerAction.MaxBackupPitchRad/2;
        private float? _basePitch;
        private int _samples,_oneTreadStopped;
        private double _leftSum,_rightSum,_gyroTurn;
        private uint? _lastSampleStamp,_contactsAt;
        private string _ended="done";
        internal bool ReverseStarted=>_initialized;
        public override int Init()
        {
            if(mount.C2Geometry is null)return base.Init();
            if(seat && m.Robot.Sensors.OnChargerContacts)return 0;
            if(seat)return base.Init();
            uint allowed;
            using(m.World.EnterPoseMutation())
            {
                allowed=mount.C2CheckBeforeBackup(owner);
                if(allowed==0)
                {
                    var pose=owner.GetCheckedMainPose();
                    _start=pose.Translation;_heading=pose.AngleAroundZ;
                    _origin=owner.CurrentOriginId;_stamp=owner.StoredState?.Timestamp??0;
                    _basePitch=m.Robot.Sensors.PitchRad;
                }
            }
            if(allowed!=0)return unchecked((int)allowed);
            int result=base.Init();_initialized=result==0;return result;
        }
        // Diagnostics sample the very same live pitch read used by native
        // BackupOntoChargerAction::CheckIfDone 0x0054E7C2..0x0054E7DE.
        // No cutoff, sample cadence or native result is changed.
        private void SamplePitch()
        {
            if(mount.C2Geometry is null||seat||!_initialized||m.Robot.Sensors.PitchRad is not {} pitch)return;
            _minimumPitch=_minimumPitch is {} old?Math.Min(old,pitch):pitch;
            if(owner.StoredState is {} st && st.Timestamp!=_lastSampleStamp)
            {
                if(_lastSampleStamp is {} prev && m.Robot.Sensors.Gyroscope is {} g)
                    _gyroTurn+=g.Z*unchecked(st.Timestamp-prev)/1000.0;
                _lastSampleStamp=st.Timestamp;
                if(m.Robot.Sensors.WheelSpeedsMmps is {} w && (Math.Abs(w.Left)>3||Math.Abs(w.Right)>3))
                {
                    _samples++;_leftSum+=w.Left;_rightSum+=w.Right;
                    if(Math.Min(Math.Abs(w.Left),Math.Abs(w.Right))<1 && Math.Max(Math.Abs(w.Left),Math.Abs(w.Right))>30)_oneTreadStopped++;
                }
                if(_contactsAt is null && m.Robot.Sensors.OnChargerContacts){_contactsAt=st.Timestamp;_contactsAtMm=BackedMm();}
            }
            if(pitch<MountChargerAction.MaxBackupPitchRad&&_pitchCrossedAt is null)_pitchCrossedAt=owner.StoredState?.Timestamp;
        }
        private void LogPitch()
        {
            if(_pitchLogged||mount.C2Geometry is null||seat||!_initialized)return;
            _pitchLogged=true;
            bool noClimb=!Climbed && !m.Robot.Sensors.OnChargerContacts;
            if(!Extended)mount.C2ReverseNoClimb|=noClimb;
            // Robot trial 2026-12-18: a reverse that never climbed drove its wheels the whole way while he stayed at the
            // lip; the bump detector is held off while docking, so nothing told his room tracker, and a correct charger
            // sighting 101 mm off was then rejected. Report the driven distance as slip.
            if(noClimb && owner.CurrentOriginId==_origin)
            {
                Vec3 now;
                using(m.World.EnterPoseMutation())now=owner.GetCheckedMainPose().Translation;
                m.Robot.Sensors.ReportWheelSlip(Math.Sqrt((now.X-_start.X)*(now.X-_start.X)+(now.Y-_start.Y)*(now.Y-_start.Y)));
            }
            owner.Engine.EmitStackLog(FormattableString.Invariant($"C2:charger-dock: reverse pitch minDeg={_minimumPitch*180/Math.PI:F2} crossedMinus15At={_pitchCrossedAt?.ToString()??"none"} reverseStart={_stamp}"));
            // Measurement only (review 2026-12-18): one line per reverse to classify failures over many trials.
            double n=Math.Max(1,_samples);
            owner.Engine.EmitStackLog(FormattableString.Invariant(
                $"C2:charger-dock: reverse summary start={_stamp} basePitchDeg={(_basePitch??0)*180/Math.PI:F1} tiltDeg={((_minimumPitch??0)-(_basePitch??0))*180/Math.PI:F1} climbed={Climbed} speed={speedMmps:F0} leftMmps={_leftSum/n:F0} rightMmps={_rightSum/n:F0} oneTreadStopped={_oneTreadStopped}/{_samples} gyroTurnDeg={_gyroTurn*180/Math.PI:F1} contactsAfterMs={(_contactsAt is {} c?unchecked(c-_stamp).ToString():"none")} contactsAtMm={(_contactsAtMm is {} cm?cm.ToString("F0",System.Globalization.CultureInfo.InvariantCulture):"none")} backedMm={BackedMm():F0} budgetMm={BudgetMm:F0} contactsNow={m.Robot.Sensors.OnChargerContacts} ended={_ended}"));
        }
        public override void WatcherEnding(){SamplePitch();LogPitch();base.WatcherEnding();}
        public override uint CheckIfDone()
        {
            SamplePitch();
            // F1: the reverse ends on the contacts or when he rears (tilt from the start past -25 deg); the engine's -15 deg
            // stop and the -21 deg absolute ramp stop are replaced by that tilt test.
            if(UntilContact && _initialized && !m.Robot.Sensors.OnChargerContacts && m.Robot.Sensors.PitchRad is {} now &&
                now-(_basePitch??0)<C2RearingTiltRad)
            {
                _reared=true;_ended="rearing";
                owner.Engine.EmitStackLog(FormattableString.Invariant($"{CozmoC2Settings.DockBackUntilContactName}: tilt {(now-(_basePitch??0))*180/Math.PI:F1} deg is past -25 deg: rearing, stopping the reverse"));
                LogPitch();
                return (uint)ActionResult.BackupPitchedTooFar;
            }
            uint result=mount.BackupCheckIfDone(base.CheckIfDone,_nativeOwner,
                c2IgnorePitch:mount.C2Geometry is not null && (UntilContact || owner.Engine.Options.C2.DockIgnorePitch),
                c2RampStop:!UntilContact);
            if(result!=EngineActionResult.Running)LogPitch();
            if(mount.C2Geometry is null || seat || !_initialized || result==0 || owner.CurrentOriginId!=_origin ||
                owner.StoredState is not { } state || m.Robot.Sensors.UnexpectedMovement.Last is not { } movement) return result;
            // The report is the engine's actual MovementComponent unexpected
            // motion result (0x0063E398). In session 11 the public report was
            // -5.58/-7.58 after Respond/Rewind, but raw F0 reverse wheels are
            // -35..-54/-42..-60; under the C2 lock Respond is skipped
            // (0x0063E398 B12), so do not require the post-rewind means.
            // Qualify the actual reverse mismatch only in the final 20 mm
            // of the commanded reverse using the measured MAIN displacement.
            double remaining;
            using(m.World.EnterPoseMutation())
            {
                var delta=owner.GetCheckedMainPose().Translation-_start;
                remaining=distanceMm+delta.X*Math.Cos(_heading)+delta.Y*Math.Sin(_heading);
            }
            if(!C2IsRampLipStall(remaining,_stamp,state.Timestamp,movement))return result;
            StallAtLip=true;_ended=FormattableString.Invariant($"lip-stall({remaining:F0}mm-left)");
            mount.C2LipRemainingMm=remaining;
            owner.Engine.EmitStackLog($"C2:charger-dock: ramp lip stall, {remaining:F1} mm remaining; {movement}");
            // End the current owned drive before admitting the seat child.
            return result==EngineActionResult.Running ? (uint)ActionResult.RetryDriveDone : result;
        }
    }

    // fidelity: M13-016, M12-017, M12-037
    private sealed class AlignRunner(ManipulationSystem m, EngineRobot owner, AlignWithObjectAction align, Func<bool> current,
        ObservableObject? c2Geometry)
        : NativeVisionRunner(m, 0, 7)
    {
        private CompoundActionSequential? _prepared;
        private IDisposable? _subscriptions;
        private short _marker;
        private bool _sent;
        private bool _ending;
        private ScopedAcquisition? _reactions;

        protected override string ActionName => "AlignWithObject";
        protected override bool HasCustomMotionProfile => Live() && HasSelectedDockProfile;
        // ConfigureAlign at 0x0054E22E calls SetSpeed, which sets the manual flag at 0x00550428.
        public override string? NativeName => ActionName;
        private bool Live() => current() && !_ending && !DestructionObserved && ScopedOwnerCurrent;

        public override int Init()
        {
            ScopedOwner = owner;
            using var mutation = M.World.EnterPoseMutation();
            if (!Live()) return unchecked((int)EngineActionResult.Cancelled);
            align.ResetNativeDockVerification();
            _sent = false;
            owner.BehaviorManagerOwner?.RemoveDisableReactionsLock("dockActions");
            if (!Live()) return unchecked((int)EngineActionResult.Cancelled);
            var target = M.World.GetLocatedObjectByIdHelper(align.ObjectId);
            if (target is null || !target.IsActive) return 0x03000004;
            // IDockAction ctor 0x005503A0..0x005503AA sets +0xB9=1. Mount leaves it set.
            var main = owner.GetCheckedMainPose();
            // Use the C2 flat geometry for the pre-action check; marker turn,
            // firmware visual servo and verification still use the live target.
            var geometry = c2Geometry ?? target;
            if(c2Geometry is not null && !PoseTreeNode.HasSameRoot(c2Geometry.NativePose.Node,owner.GetNativeOrigin(owner.CurrentOriginId).Node))
                return 0x03000005;
            var pre = DockPreActionPoses.GetNative(new(geometry, (PreActionType)align.AlignmentPreActionType,
                // IDockAction GetPreActionPoses 0x005508C8 / threshold 0x005513B0: reuse the approved C2 arrival corridor for its staged align entry; native mount retains 7.5 degrees.
                true, c2Geometry is null ? DockActionBase.PreActionAngleToleranceRad : CozmoMotion.C2DockDriveAngleToleranceRad, 0, false, 0), main,
                owner.CarryingOwner!.CarriedObjectId, () => M.NativeObstacles(main, owner), M.World);
            if (!Live()) return unchecked((int)EngineActionResult.Cancelled);
            if (pre.Result != ActionResult.Success) return unchecked((int)pre.Result);
            // 0x005534CC..0x005534DE: custom (3) selects ordinary Align (0xA).
            var subscriptions = M.Docking.RegisterActionHandlers(owner, align, DockAction.Align);
            if (!Live() || subscriptions is null)
            {
                subscriptions?.Dispose();
                return unchecked((int)EngineActionResult.Cancelled);
            }
            _subscriptions = subscriptions;
            _marker = unchecked((short)pre.Poses[pre.ClosestIndex].Marker.Code);
            // 0x005533DA clears +0xC0, leaving just the IDock turn child in SetupTurnAndVerifyAction.
            ReleasePreparation();
            _prepared = new CompoundActionSequential(() => owner.Engine.Timer.SecondsF)
                { SuppressTrackLocking = true, Watcher = Watcher };
            _prepared.SeedNativeEmptyCompletion();
            _prepared.AddAction(new NativeTurnTowardsObjectRunner(M, target.ObjectId, _marker, 0f, true, false)
                { SuppressTrackLocking = true, ScopedOwner = owner, ScopedParentCurrent = Live }, false, false);
            align.RemoveNativeDockSquintOnInit();
            uint started = _prepared.Update();
            if (!Live()) return unchecked((int)EngineActionResult.Cancelled);
            if (started != 0 && started != EngineActionResult.Running) return unchecked((int)started);
            if (owner.BehaviorManagerOwner is { } manager)
            {
                var reactions = _reactions = new ScopedAcquisition();
                if (!manager.DisableScopedReactions("dockActions", GroundPlacement.ReactionLockTable, reactions) || !Live())
                    return unchecked((int)EngineActionResult.Cancelled);
                reactions.Completed = true;
            }
            return 0;
        }

        public override uint CheckIfDone()
        {
            if (!Live()) return EngineActionResult.Cancelled;
            if (align.ObjectId == uint.MaxValue) return 0x03000004;
            if (!_sent)
            {
                uint turned = _prepared!.Update();
                if (turned != 0) return turned;
                ReleasePreparation();
                if (!Live()) return EngineActionResult.Cancelled;
                if (!M.Docking.StartNativeDock(owner, align.ObjectId, _marker, DockAction.Align, align.Profile,
                    align.AlignmentDockingMethod, false, Live, align.DockDistanceMm))
                    return Live() ? 0x03000016u : EngineActionResult.Cancelled;
                _sent = true;
            }
            return align.UpdateNativeDockVerification(owner, Verify, Live);
        }

        private uint Verify() => align.VerifyNative(owner);

        private void ReleasePreparation()
        {
            var prepared = _prepared;
            _prepared = null;
            prepared?.WatcherEnding();
        }

        public override void WatcherEnding()
        {
            if (_ending || DestructionObserved) return;
            _ending = true;
            var reactions = _reactions;
            _reactions = null;
            align.CleanUpNativeDock(owner, false, _prepared, State != EngineActionResult.NotStarted, reactions);
            _subscriptions?.Dispose();
            _subscriptions = null;
            ReleasePreparation();
            base.WatcherEnding();
        }
    }
}
