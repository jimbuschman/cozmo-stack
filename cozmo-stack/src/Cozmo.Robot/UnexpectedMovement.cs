using Cozmo.Protocol;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

/// <summary>Anki's <c>UnexpectedMovementType</c> (decompiled <c>Anki.Cozmo/UnexpectedMovementType.cs</c>, <c>: byte</c>).</summary>
public enum UnexpectedMovementType : byte
{
    TurnedButStopped,
    TurnedInSameDirection,
    TurnedInOppositeDirection,
}

/// <summary>Anki's <c>UnexpectedMovementSide</c> (decompiled <c>Anki.Cozmo/UnexpectedMovementSide.cs</c>, <c>: byte</c>).</summary>
public enum UnexpectedMovementSide : byte
{
    Unknown,
    Front,
    Back,
    Left,
    Right,
}

// fidelity: M10-007
/// <summary>
/// The engine's UnexpectedMovement broadcast (B17): {timestamp = the current state's timestamp, movementType,
/// movementSide}, plus what it was computed from: <see cref="StartTimestamp"/> (+0x94, the history lookup time), the
/// wheel means and the count at the fire.
/// </summary>
public sealed record UnexpectedMovementReport(
    uint Timestamp, UnexpectedMovementType Type, UnexpectedMovementSide Side,
    float AverageLeftMmps, float AverageRightMmps, int Count)
{
    /// <summary>+0x94: the robot timestamp of the first increment (B10), which ComputeStateAt is asked for (B13).</summary>
    public uint StartTimestamp { get; init; }

    public override string ToString() =>
        $"unexpected movement {Type} from {Side} at {Timestamp} (avg wheels {AverageLeftMmps:F0}/{AverageRightMmps:F0} mm/s over {Count})";
}

/// <summary>What <c>RobotStateHistory::ComputeStateAt(t, &amp;t, &amp;hist, true)</c> returns (B13).</summary>
public enum HistoryLookupResult
{
    /// <summary>0: the historical state was computed.</summary>
    Ok,
    /// <summary>0x6000000: "PoseHistoryOriginMismatch" (info).</summary>
    OriginMismatch,
    /// <summary>Any other non-zero result: "PoseHistoryFailure" (warning).</summary>
    Failure,
}

// fidelity: M10-007
/// <summary>
/// The geometry of the unexpected-movement response (B14..B16, gap1 7a..7b).
/// </summary>
public static class UnexpectedMovementResponse
{
    /// <summary>B14: d = GetSizeByType(CollisionObstacle)[0] + 5.</summary>
    public const float ClearanceMm = 5f;
    /// <summary>B14: FRONT (d + 22.1, 0, 0).</summary>
    public const float FrontOffsetMm = 22.1f;
    /// <summary>B14: BACK (−55.9 − d, 0, 0).</summary>
    public const float BackOffsetMm = -55.9f;
    /// <summary>B14: LEFT (0, d + 27.1, 0) at +π/2; RIGHT (0, −27.1 − d, 0) at −π/2.</summary>
    public const float SideOffsetMm = 27.1f;

    /// <summary>
    /// B14 with gap1 7a/7b: d = 20 + 5 = 25, so FRONT x = 47.1, BACK x = −80.9, LEFT y = +52.1 (rotation +π/2),
    /// RIGHT y = −52.1 (rotation −π/2), in the frame of the robot pose after SetNewPose (B16).
    /// </summary>
    public static Pose3d ObstacleInRobotFrame(UnexpectedMovementSide side)
    {
        float depth = (float)MarkerlessObject.SizeByType(ObjectType.CollisionObstacle)!.Value.X + ClearanceMm; //63E6D4 f32
        return side switch
        {
            UnexpectedMovementSide.Front => new Pose3d(Mat3.Identity, new Vec3(depth + FrontOffsetMm, 0, 0)),
            UnexpectedMovementSide.Back => new Pose3d(Mat3.Identity, new Vec3(BackOffsetMm - depth, 0, 0)),
            UnexpectedMovementSide.Left => new Pose3d(Math.PI / 2, new Vec3(0, 0, 1), new Vec3(0, depth + SideOffsetMm, 0)),
            UnexpectedMovementSide.Right => new Pose3d(-Math.PI / 2, new Vec3(0, 0, 1), new Vec3(0, -(depth + SideOffsetMm), 0)),
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "no obstacle is placed for this side"),
        };
    }

    /// <summary>B16 steps 1..2: the obstacle parented to the robot pose after SetNewPose, taken with respect to the root.</summary>
    public static Pose3d ObstacleInWorld(Pose3d robotPoseAfterSetNewPose, UnexpectedMovementSide side) =>
        robotPoseAfterSetNewPose.Compose(ObstacleInRobotFrame(side));

    /// <summary>
    /// B15 steps 1..2: the historical pose with its 32-byte Rotation3d overwritten by the robot's current rotation,
    /// which is the pose SetNewPose receives.
    /// </summary>
    public static Pose3d RewoundPose(Pose3d historical, Pose3d now)
    {
        // 63E842 copies the historical pose (including parent), 63E868..878 copies
        // only the current 32-byte Rotation3d over its transform.
        var result=new Pose3d(historical);result.Node!.Transform=new(now.Quaternion,historical.Translation);return result;
    }

    /// <summary>The word the engine puts in "Adding obstacle %s robot" (log strings 0x63EAC8..0x63EAF0).</summary>
    public static string Name(UnexpectedMovementSide side) => side switch
    {
        UnexpectedMovementSide.Front => " front of",
        UnexpectedMovementSide.Back => "behind",
        UnexpectedMovementSide.Left => " left of",
        UnexpectedMovementSide.Right => " right of",
        _ => "",
    };
}

// fidelity: M10-002, M10-006, M10-007
/// <summary>
/// <c>MovementComponent::CheckForUnexpectedMovement</c> (0x0063E398), tail-called from MovementComponent::Update on
/// every synced state (B1), rows B1..B18.
///
/// <b>Gates (M10-006, B2..B5):</b> nothing while robot+0x14 (physical, M10-010) is 0; while robot+0x248
/// (AnimationState.tag) ≠ 0 the BODY track must be locked, otherwise return; IS_PICKING_OR_PLACING returns with no
/// reset; status &amp; 0x5008 resets +0x94..+0xA0 and returns.
///
/// <b>Rules (M10-002, B6..B11, C4):</b> |l|+|r| &lt; 20 decays; quiet gyro (&lt; binary32 0x3E32B8C2): opposite wheel signs, or
/// |0.5·|(r−l)/46| − |gz|| &gt; 0.2, adds 1 with type 0 and adds l and r to the sums (+0x98/+0x9C); active gyro with
/// the opposite sign adds 2 with type 2 (sums += 2l, 2r); the same sign decays and returns, its decrement guarded by
/// count &gt; 0 as B7's is. The first increment stamps +0x94 with the state timestamp; it fires at count &gt; 10. The
/// fire test is reached only from the quiet-gyro and active-opposite-sign paths, never the decay paths.
///
/// <b>Response (M10-007, B12..B18):</b> gate IsReactionTriggerEnabled(20); ComputeStateAt(+0x94); side from the wheel
/// means; the rewind and the obstacle; then on every fire the broadcast and the reset.
///
/// B15/B16 use the actual owning Robot's SetNewPose/history/publication and BlockWorld collision insertion.
/// A standalone detector without that owner retains a visible missing response boundary.
/// </summary>
public sealed class UnexpectedMovementDetector
{
    // ---------------------------------------------------------------- B6 constants
    /// <summary>B6: wheelbase literal 46.0 at 0x63E7D0.</summary>
    public const float WheelDistanceMm = 46f;
    /// <summary>B6: +0xB0 = 20.0.</summary>
    public const float MinWheelSpeedSumMmps = 20f;
    /// <summary>
    /// B6: +0xA4 = binary32 0x3E32B8C2 (movw/movt 0x0063DAB0/0x0063DAB6; compared with vcmpe.f32 at 0x0063E4B6..0x0063E4C2),
    /// not the decimal 0.174533f (0x3E32B8C7).
    /// </summary>
    public static readonly float GyroTurnThresholdRadps = BitConverter.Int32BitsToSingle(unchecked((int)0x3E32B8C2)); // fidelity: M10-002
    /// <summary>B6: +0xB4 = 0.2.</summary>
    public const float RotationMismatchToleranceRadps = 0.2f;
    /// <summary>B6: +0xAC = 10 (u8); B11 fires at count &gt; 10.</summary>
    public const int CountThreshold = 10;
    /// <summary>B14: ε = 1e-5 on the wheel means.</summary>
    public const float SideEpsilonMmps = 1e-5f;
    /// <summary>B5: IS_PICKED_UP | IS_ON_CHARGER | CLIFF_DETECTED (0x5008).</summary>
    public const RobotStatusFlag ResetFlags =
        RobotStatusFlag.IsPickedUp | RobotStatusFlag.IsOnCharger | RobotStatusFlag.CliffDetected;
    /// <summary>B12: the trigger whose enable state gates the rewind and the obstacle (20 = UnexpectedMovement).</summary>
    public const byte UnexpectedMovementTrigger = 20;

    // ---------------------------------------------------------------- inputs (copied in by CozmoSensors per state)
    /// <summary>B2: robot+0x14, 0 until FirmwareVersion (M10-010).</summary>
    public bool IsPhysical { get; set; }
    /// <summary>B3: robot+0x248, the tag of the last AnimationState (M3-012 C10).</summary>
    public byte AnimationStateTag { get; set; }
    /// <summary>B3: the BODY track's lock set is non-empty (MovementComponent+0x30 + 12·2; M4-014).</summary>
    public bool BodyTrackLocked { get; set; }

    // ---------------------------------------------------------------- response seams (B12, B13)
    /// <summary>
    /// B12: BehaviorManager::IsReactionTriggerEnabled(20). A <see cref="Behavior.BehaviorManager"/> installs it. Null (no
    /// manager attached) takes the disabled path: side UNKNOWN, no rewind, no obstacle.
    /// </summary>
    public Func<bool>? ReactionTriggerEnabled { get; set; }
    /// <summary>
    /// B13: RobotStateHistory::ComputeStateAt(+0x94, &amp;t, &amp;hist, true), the M11 interface; returns the result and the
    /// historical pose. Null (no ComputeStateAt in this stack) takes the failure path, logged as MISSING.
    /// </summary>
    public Func<uint, (HistoryLookupResult Result, Pose3d Pose)>? ComputeStateAt { get; set; }
    /// <summary>Optional standalone diagnostic pose; the live response reads its owning Robot at 0x0063E856.</summary>
    public Func<Pose3d?>? CurrentRobotPose { get; set; }

    // ---------------------------------------------------------------- state (+0x94..+0xA0)
    /// <summary>+0xA0: the count.</summary>
    public int Count { get; private set; }
    /// <summary>+0x94: the robot timestamp of the first increment.</summary>
    public uint StartTimestamp { get; private set; }
    /// <summary>C2:rewind-recent: the robot timestamp of the last state where wheels and gyro agreed (not an engine field).</summary>
    public uint LastAgreedTimestamp { get; private set; }
    /// <summary>C2:rewind-recent switch; the live Sensors binds it to the engine's settings.</summary>
    public Func<bool>? RewindRecent { get; set; }
    /// <summary>The history time the rewind uses: stock +0x94, or with C2:rewind-recent the later of it and the last agreement.</summary>
    internal uint RewindTimestamp => RewindRecent?.Invoke() == true && LastAgreedTimestamp > StartTimestamp ? LastAgreedTimestamp : StartTimestamp;
    /// <summary>+0x98 / +0x9C: the wheel-speed sums.</summary>
    public float SumLeft { get; private set; }
    public float SumRight { get; private set; }
    /// <summary>The last broadcast (not an engine field; ReactToUnexpectedMovement reads it).</summary>
    public UnexpectedMovementReport? Last { get; private set; }

    // Capture the actual B2..B11 branch at each state, not a second detector evaluation.
    // Wheel sum 0x0063E47E..8A; gyro 0x0063E4B6..C2; mismatch 0x0063E540..86;
    // count 0x0063E5B2..BA. Thresholds are the same ones the detector uses.
    internal sealed record Evaluation(uint RobotTimestamp, string Branch, bool IsPhysical,
        byte AnimationStateTag, bool BodyTrackLocked, uint Status, float? WheelAbsSumMmps,
        float? GyroZRadps, float? RotationMismatchRadps, int CountBefore, int CountAfter,
        float MinWheelSpeedSumMmps = UnexpectedMovementDetector.MinWheelSpeedSumMmps,
        float RotationMismatchToleranceRadps = UnexpectedMovementDetector.RotationMismatchToleranceRadps,
        int CountThreshold = UnexpectedMovementDetector.CountThreshold)
    {
        public float GyroTurnThresholdRadps => UnexpectedMovementDetector.GyroTurnThresholdRadps;
    }
    internal Evaluation? LastEvaluation { get; private set; }

    /// <summary>B17: the UnexpectedMovement broadcast, raised on every fire.</summary>
    public event Action<UnexpectedMovementReport>? Detected;
    internal CozmoEngine? HostEngine;
    /// <summary>The engine's log lines (B11, B13, B14, B15, B16).</summary>
    public event Action<string>? Log;
    public SourceLogSink? SourceLog { get; set; }

    /// <summary>B5 / B17: +0x94..+0xA0 = 0.</summary>
    public void Reset()
    {
        Count = 0; StartTimestamp = 0; SumLeft = 0; SumRight = 0; LastAgreedTimestamp = 0;
    }

    // fidelity: M1-025, M1-015
    /// <summary>
    /// <see cref="Reset"/> plus the last report and the Robot inputs, back to their as-constructed values, for a removed
    /// robot (CB33, CC26, CC27). Seams and subscribers are kept.
    /// </summary>
    internal void ResetToConstructed()
    {
        Reset();
        Last = null;
        LastEvaluation = null;
        IsPhysical = false;
        AnimationStateTag = 0;
        BodyTrackLocked = false;
    }

    /// <summary>Feeds one synced robot state. Returns the broadcast when one is raised on this state.</summary>
    public UnexpectedMovementReport? Update(RobotState s)
    {
        var native=HostEngine?.Robot;
        // MovementComponent is Robot-owned. A bound host without its live Robot
        // must not fall through to the standalone detector's diagnostic adapter.
        if (HostEngine is not null && (native is null || native.Lifetime.Destroying)) return null;
        int countBefore = Count;
        float? wheelSum = null, gyroZ = null, mismatch = null;
        void Observe(string branch) => LastEvaluation = new(s.Timestamp, branch, IsPhysical, AnimationStateTag,
            BodyTrackLocked, s.Status, wheelSum, gyroZ, mismatch, countBefore, Count);
        if (!IsPhysical) { Observe("not-physical"); return null; }              // B2
        if (AnimationStateTag != 0 && !BodyTrackLocked) { Observe("animation-body-unlocked"); return null; } // B3
        if (s.Has(RobotStatusFlag.IsPickingOrPlacing)) { Observe("picking-or-placing"); return null; } // B4
        if ((s.Status & (uint)ResetFlags) != 0) { Reset(); Observe("reset-flags"); return null; } // B5

        float l = s.LwheelSpeedMmps, r = s.RwheelSpeedMmps;
        float sum = MathF.Abs(l) + MathF.Abs(r);
        wheelSum = float.IsFinite(sum) ? sum : null;
        if (sum < MinWheelSpeedSumMmps)                                        // B7
        {
            if (Count > 0) Count--;
            Observe("wheels-below-threshold");
            return null;
        }

        float gz = s.Gyro.Z;
        gyroZ = float.IsFinite(gz) ? gz : null;
        UnexpectedMovementType type;
        if (MathF.Abs(gz) < GyroTurnThresholdRadps)                              // B8
        {
            type = UnexpectedMovementType.TurnedButStopped;
            if (float.IsNegative(l) != float.IsNegative(r)) Accumulate(s, l, r, 1);
            else
            {
                float delta = MathF.Abs(0.5f * MathF.Abs((r - l) / WheelDistanceMm) - MathF.Abs(gz));
                mismatch = float.IsFinite(delta) ? delta : null;
                if (delta > RotationMismatchToleranceRadps) Accumulate(s, l, r, 1);
                else LastAgreedTimestamp = s.Timestamp;
            }
        }
        else                                                                      // B9
        {
            if (float.IsNegative(r - l) == float.IsNegative(gz))
            {
                LastAgreedTimestamp = s.Timestamp;
                if (Count > 0) Count--;                                          // B9-a / C4: guarded by count > 0
                Observe("gyro-direction-matched");
                return null;
            }
            type = UnexpectedMovementType.TurnedInOppositeDirection;
            Accumulate(s, l, r, 2);
        }

        Observe(Count <= CountThreshold ? "count-not-above-threshold" : "report-threshold-crossed"); // B11
        if (Count <= CountThreshold) return null;
        Log?.Invoke($"MovementComponent.CheckForUnexpectedMovement: Unexpected movement detected {TypeName(type)}");
        SourceLogDispatch.GetSink(SourceLog,Log)?.Invoke(EngineLogLevel.Warning,null,
            "MovementComponent.CheckForUnexpectedMovement",$"Unexpected movement detected {TypeName(type)}"); //63E5DA
        if(native is not null && (native.Lifetime.Destroying||!ReferenceEquals(HostEngine?.Robot,native)))return null;
        var side = Respond(Count,native);                                        // B12..B16
        if(native is not null && (native.Lifetime.Destroying||!ReferenceEquals(HostEngine?.Robot,native)))return null;
        // B17: the broadcast on every fire, with the current state's timestamp, then the reset.
        var report = new UnexpectedMovementReport(s.Timestamp, type, side, SumLeft / Count, SumRight / Count, Count)
        { StartTimestamp = StartTimestamp };
        Last = report;
        if(HostEngine is {} host)host.QueueAppBroadcast(Detected,report);
        else Detected?.Invoke(report); // Standalone unit has no engine dispatcher; live Sensors binds it.
        Reset();
        return report;
    }

    /// <summary>B12..B16. Returns the side the broadcast carries.</summary>
    private UnexpectedMovementSide Respond(int n,EngineRobot? native)
    {
        if (ReactionTriggerEnabled?.Invoke() != true) return UnexpectedMovementSide.Unknown;          // B12
        if (ComputeStateAt is not { } lookup)
        {
            Log?.Invoke("MISSING: MovementComponent.CheckForUnexpectedMovement: no RobotStateHistory::ComputeStateAt (M11 interface); the failure path is taken");
            return UnexpectedMovementSide.Unknown;
        }
        uint at = RewindTimestamp;
        var (result, hist) = lookup(at);                                                                 // B13
        using var historical=hist;
        if (result == HistoryLookupResult.OriginMismatch)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Info, null, "MovementComponent.CheckForUnexpectedMovement.PoseHistoryOriginMismatch", "");
            return UnexpectedMovementSide.Unknown;
        }
        if (result != HistoryLookupResult.Ok)
        {
            SourceLogDispatch.GetSink(SourceLog, Log)?.Invoke(EngineLogLevel.Warning, null, "MovementComponent.CheckForUnexpectedMovement.PoseHistoryFailure", $"Could not get robot pose at t={at}");
            return UnexpectedMovementSide.Unknown;
        }
        // B14
        float meanL = SumLeft / n, meanR = SumRight / n;
        bool lf = meanL > SideEpsilonMmps, rf = meanR > SideEpsilonMmps;
        var side = lf && rf ? UnexpectedMovementSide.Front
                 : !lf && !rf ? UnexpectedMovementSide.Back
                 : rf ? UnexpectedMovementSide.Left
                 : UnexpectedMovementSide.Right;
        if(native is not null)
        {
            ApplyNativeResponse(native,hist,side);
            return side;
        }
        // The public standalone detector can classify a response with supplied
        // history/pose inputs, but has no owner for the two native side effects.
        // The connected path above already performs both calls and their downstream recipients.
        string detail = "MISSING: M10-007 detached unexpected-movement detector: no Robot/BlockWorld owner for SetNewPose 0x0063E87E and AddCollisionObstacle 0x0063E916";
        using var now = CurrentRobotPose?.Invoke();
        if (now is not null)
        {
            using var rewound = UnexpectedMovementResponse.RewoundPose(hist, now);
            detail += $"; candidate rewind {rewound.Translation}";
        }
        Log?.Invoke(detail);
        return side;
    }

    // fidelity: M10-007
    private void ApplyNativeResponse(EngineRobot native,Pose3d historical,UnexpectedMovementSide side)
    {
        bool Current()=>!native.Lifetime.Destroying&&ReferenceEquals(native.Engine.Robot,native);
        if(!Current())return;
        var world=native.Engine.DelocalizationWorld;
        if(world is null){Behavior.SteppedBehavior.ReportMissing("M10-007 unexpected-movement response63E87E..63E916: no owning BlockWorld");return;}
        using var frame=world.EnterPoseMutation();
        using var gate=LogCallbackDeferral.EnterGated(native.PoseTreeGate);
        if(!Current())return;
        using var rewind=UnexpectedMovementResponse.RewoundPose(historical,native.GetCheckedMainPose());
        if(native.SetNewPose(rewind)!=0) //63E87E; even failure continues to obstacle insertion63E8BA.
            native.Engine.EmitSourceLog(EngineLogLevel.Warning,null,"MovementComponent.CheckForUnexpectedMovement.SetNewPose","Failed to set new pose");
        if(!Current())return;
        using var local=UnexpectedMovementResponse.ObstacleInRobotFrame(side);
        local.SetParent(native.GetCheckedMainPose()); //63E8C4, then root conversion63E8CC.
        using var root=local.GetWithRespectToRoot();
        native.Engine.EmitSourceLog(EngineLogLevel.Info,"Unnamed","MovementComponent.CheckForUnexpectedMovement.AddingCollisionObstacle",
            $"Adding obstacle {UnexpectedMovementResponse.Name(side)} robot"); //63E8EA
        if(Current())world.AddCollisionObstacle(root); //63E916; caller ignores result.
    }

    private void Accumulate(RobotState s, float l, float r, int by)
    {
        if (Count == 0) StartTimestamp = s.Timestamp;                                                  // B10
        Count += by;
        SumLeft += l * by;
        SumRight += r * by;
    }

    /// <summary>B11: the type names in the warning (strings 0x63EA70/0x63EAA0).</summary>
    private static string TypeName(UnexpectedMovementType t) => t switch
    {
        UnexpectedMovementType.TurnedButStopped => "TURNED_BUT_STOPPED",
        UnexpectedMovementType.TurnedInOppositeDirection => "TURNED_IN_OPPOSITE_DIRECTION",
        _ => t.ToString(),
    };
}
