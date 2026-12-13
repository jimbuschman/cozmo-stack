using System.Text.Json;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Vision;
using Cozmo.Transport;

namespace Cozmo.Robot.Manipulation;

/// <summary>
/// The binary32 helpers the planner's engine functions share (M13-003, M13-004, M13-018). Every function states the instruction range it follows.
/// The engine computes in <c>float</c> except where an instruction widens (<c>vcvt.f64.f32</c>): those widenings are kept, in the order the instructions do them.
/// bionic's <c>atan2f</c>, <c>cosf</c>, <c>sinf</c> and <c>hypotf</c> are not shipped (they are system libraries), so the host's <see cref="MathF"/> stands in for them.
/// </summary>
// fidelity: M13-003, M13-004, M13-018
internal static class EngineF
{
    public static float Bits(uint bits) => BitConverter.UInt32BitsToSingle(bits);
    /// <summary>6.283185307179586, the double literal 0x401921FB54442D18 the angle loops add (e.g. 0x00851614).</summary>
    public const double TwoPiD = 6.283185307179586;
    /// <summary>3.141592653589793, 0x400921FB54442D18 (0x00855132, 0x00841394).</summary>
    public const double PiD = 3.141592653589793;
    public static readonly float Pi = Bits(0x40490FDB);
    public static readonly float NegPi = Bits(0xC0490FDB);
    public static readonly float TwoPi = Bits(0x40C90FDB);
    public static readonly float NegTwoPi = Bits(0xC0C90FDB);

    /// <summary><c>Radians::rescale()</c> 0x0084C87C in binary32 (also the <c>Radians(float)</c> constructor 0x0084C832).</summary>
    public static float Rescale(float a)
    {
        if (a > NegPi && a <= Pi) return a;                                       // 0x0084C892..0x0084C8A8
        if (!(MathF.Abs(a) < 10f))                                                // vcmpe |a|, 10.0f; bpl 0x0084C902 (also taken for NaN)
        {
            float t = MathF.Ceiling(a / TwoPi + -0.5f);                            // vdiv, vadd -0.5, ceilf
            int n = float.IsNaN(t) ? 0 : (int)Math.Clamp(t, int.MinValue, int.MaxValue);
            return a - (float)n * TwoPi;                                           // vcvt.s32, vcvt.f32.s32, vmul, vsub
        }
        if (!(a > NegPi)) { do a += TwoPi; while (a <= NegPi); }                   // 0x0084C8BC..0x0084C8D8
        if (a > Pi) { do a += NegTwoPi; while (a > Pi); }                          // 0x0084C8DC..0x0084C8FC
        return a;
    }

    /// <summary><c>Anki::operator-(Radians, Radians)</c> 0x0084CA18: a float subtraction of the two (already rescaled) values, then a rescale.</summary>
    public static float RadiansMinus(float a, float b) => Rescale(Rescale(a) - Rescale(b));

    /// <summary><c>Radians::angularDistance(this, other, flag)</c> 0x0084CD74: <c>other - this</c> in float; negative with the flag clear gets +2pi; with the flag set a positive value gets -2pi.</summary>
    public static float AngularDistance(float thisAngle, float otherAngle, bool flag)
    {
        float d = otherAngle - thisAngle;
        if (d < 0f && !flag) return d + TwoPi;                                      // 0x0084CD8C..0x0084CD94
        float s2 = d + NegTwoPi;
        float s4 = flag ? s2 : d;
        return d > 0f ? s4 : d;
    }

    /// <summary><c>hypotf</c> (bionic, not shipped): the double sum of squares, square-rooted and narrowed.</summary>
    public static float Hypot(float a, float b) => (float)Math.Sqrt((double)a * a + (double)b * b);

    /// <summary>A <c>vsqrt.f32</c> of <c>(float)(dx*dx + dy*dy)</c> with the squares formed in double, as <c>GetDistanceBetween</c> 0x00850DCC and the primitive import do.</summary>
    public static float SqrtOfDoubleSquares(float dx, float dy)
    {
        float s = (float)((double)dx * (double)dx + (double)dy * (double)dy);
        return MathF.Sqrt(s);
    }

    /// <summary>
    /// The wrap and the index every theta in the planner goes through (<c>IsInCollision(State_c)</c> 0x0085160A..0x0085167A, <c>CheckGoal</c> 0x0085903C..0x008590BA,
    /// <c>RoundSafe</c> 0x00855B08..0x00855B7C): add 2pi in double while negative, subtract it while at or above 2pi, scale by env+0x10, <c>roundf</c>, and the remainder by env+8.
    /// </summary>
    public static int ThetaIndex(float theta, float invAngleStep, int numAngles)
    {
        float t = theta;
        if (t < 0f) { do t = (float)((double)t + TwoPiD); while (t < 0f); }
        while ((double)t >= TwoPiD) t = (float)((double)t + -TwoPiD);
        float scaled = t * invAngleStep;
        uint r = (uint)MathF.Round(scaled, MidpointRounding.AwayFromZero);
        return (int)(r % (uint)numAngles);
    }
}

/// <summary>A <c>State_c</c>: the continuous state (x mm, y mm, heading radians), all binary32.</summary>
public readonly record struct StateC(float X, float Y, float Theta);

/// <summary>
/// A lattice <c>State</c> (<c>x</c> and <c>y</c> in cells as 16-bit values, <c>theta</c> a heading index) and its <c>StateID</c>: heading in bits 0..3, <b>x in bits 4..17</b> (14 bits) and
/// <b>y in bits 18..31</b>, as <c>State::GetStateID</c> 0x0084FC58 packs it (<c>(y &lt;&lt; 18) | ((x &amp; 0x3FFF) &lt;&lt; 4) | (theta &amp; 0xF)</c>), <c>SuccessorIterator::Next</c> packs
/// it (0x00851500..0x00851514) and <c>State::State(StateID)</c> 0x0084F88C unpacks it (<c>sbfx(id, 4, 14)</c> is x, <c>id &gt;&gt; 18</c> is y; <c>State::Import</c> reads "x" into +0 and "y" into +2).
/// </summary>
// fidelity: M13-003, M13-018
public readonly record struct LatticeState(short X, short Y, byte Theta)
{
    public uint Id => unchecked(((uint)(int)Y << 18) | (((uint)(int)X << 4) & 0x3FFF0u) | ((uint)Theta & 0xFu));
    public static LatticeState FromId(uint id) => new((short)((int)(id << 14) >> 18), (short)((int)id >> 18), (byte)(id & 0xF));
}

/// <summary>
/// One action of the motion-primitive set (<c>cozmo_mprim.json</c> "actions"): its index, name, extra cost
/// factor (a binary32, <c>asFloat</c>) and whether it drives backwards.
/// </summary>
public sealed record PrimitiveAction(int Index, string Name, float ExtraCostFactor, bool Reverse);

/// <summary>
/// One sampled pose of a primitive (<c>Anki::Planning::IntermediatePosition</c>, 0x14 bytes): x and y in mm and the heading in radians relative to the start cell (binary32,
/// <c>State_c::Import</c>), the heading's index byte at +0xC (rounded by env+0x10, 0x00853F7E..0x00853FB4) and the soft-collision reciprocal at +0x10 (M13-003, M13-004).
/// </summary>
public readonly record struct IntermediatePose(float X, float Y, float Theta, byte ThetaIndex, float Reciprocal);

/// <summary>
/// One motion primitive (<c>Anki::Planning::MotionPrimitive</c>): from a start heading index, the action moves
/// the robot by (EndX, EndY) cells to heading EndTheta, through the listed intermediate poses. <see cref="Cost"/> is the primitive's traversal cost, computed by
/// <c>MotionPrimitive::Create</c> in binary32 (M13-004).
/// </summary>
public sealed record MotionPrimitive(int ActionIndex, int StartTheta, short EndX, short EndY, int EndTheta,
                                     IReadOnlyList<IntermediatePose> Intermediate, float Cost)
{
    /// <summary>The primitive's <c>straight_length_mm</c> (<c>asFloat</c>, 0x008540D0); zero when absent.</summary>
    public float StraightLengthMm { get; init; }

    /// <summary>The <c>arc</c> block as the engine reads it (<c>asFloat</c> each, 0x008541D4..0x0085421A): centre, radius, start angle and sweep.</summary>
    public (float CenterX, float CenterY, float Radius, float StartRad, float SweepRad)? Arc { get; init; }

    /// <summary><c>turn_in_place_direction</c> (<c>asDouble</c>, 0x00854278); null otherwise.</summary>
    public double? TurnInPlaceDirection { get; init; }

    internal IReadOnlyList<PathSegment> CachedPath { get; init; } = Array.Empty<PathSegment>();

    // CacheBoundingBox 0x00855868..0x00855900 includes exactly the intermediate positions.
    internal PlannerBounds Bounds { get; } = PlannerBounds.FromSamples(Intermediate);
}

/// <summary>
/// The engine's motion-primitive set, ASSET <c>config/engine/cozmo_mprim.json</c>, imported as <c>xythetaEnvironment::ParseMotionPrims</c> 0x00852014 and
/// <c>MotionPrimitive::Create</c> 0x00853DD0 do it: the resolution, its reciprocal, the angle definitions and every cost and reciprocal in binary32 (with the double
/// widenings the instructions have), the jsoncpp readers (<c>asFloat</c>, short, unsigned byte) as the engine uses them.
/// </summary>
// fidelity: M13-001, M13-004
public sealed class MotionPrimitiveSet
{
    /// <summary>env+0: <c>resolution_mm</c> via <c>GetValueOptional&lt;float&gt;</c> (0x0085203C).</summary>
    public float ResolutionMm { get; private init; }
    /// <summary>env+4: <c>1.0f / resolution</c> (<c>vdiv.f32</c> at 0x008520B0).</summary>
    public float InverseResolution { get; private init; }
    /// <summary>
    /// The JSON <c>num_angles</c> (env+8). The production <c>xythetaEnvironment::Init(Json const&amp;)</c> 0x00851F9E does not overwrite it; the hard-coded-16 override is on the uncalled
    /// <c>Init(char const*)</c> 0x008528A8 (M13-019). The shipped asset's value is 16.
    /// </summary>
    // fidelity: M13-019
    public int NumAngles { get; private init; }
    /// <summary>env+0xC: <c>(float)(2pi / 16.0)</c>, set by the environment constructor (0x00851EF2..0x00851F0C) and not changed by the JSON parse.</summary>
    public float AngleStep { get; } = (float)(EngineF.TwoPiD / 16.0);
    /// <summary>env+0x10: <c>1.0f / env+0xC</c> (0x00851F10).</summary>
    public float InverseAngleStep { get; }
    /// <summary>env+0x38: <c>angle_definitions</c> via <c>asFloat</c> (0x008521FA).</summary>
    public IReadOnlyList<float> Angles { get; private init; } = Array.Empty<float>();
    public IReadOnlyList<PrimitiveAction> Actions { get; private init; } = Array.Empty<PrimitiveAction>();
    /// <summary>Primitives by start heading index (env+0x14).</summary>
    public IReadOnlyList<IReadOnlyList<MotionPrimitive>> ByAngle { get; private init; } = Array.Empty<IReadOnlyList<MotionPrimitive>>();

    private MotionPrimitiveSet() => InverseAngleStep = 1.0f / AngleStep;

    /// <summary>
    /// The <c>RobotActionParams</c> defaults the environment constructs (ctor 0x0084EDE6 as called at 0x00851EE2), stored as DOUBLES at env+0x60, +0x68, +0x70 and +0x78:
    /// half wheel base 24.0 (0x4038000000000000), max velocity 60.0 (0x404E000000000000), max reverse velocity 25.0 (0x4039000000000000) and 1/60 (0x3F91111111111111).
    /// <c>RobotActionParams::Import</c> has no callers and the asset has no such keys, so these stand (M13-004).
    /// </summary>
    public const double HalfWheelBaseMm = 24.0;
    public const double MaxVelocityMmps = 60.0;
    public const double MaxReverseVelocityMmps = 25.0;
    public static readonly double InverseMaxVelocity = BitConverter.Int64BitsToDouble(0x3F91111111111111);

    public static string ObbRelativePath => Path.Combine("assets", "cozmo_resources", "config", "engine", "cozmo_mprim.json");

    /// <summary>Loads the set from an OBB root; null when the file is not there or the parse fails.</summary>
    public static MotionPrimitiveSet? FromObb(string obbRoot)
    {
        var p = Path.Combine(obbRoot, ObbRelativePath);
        if (!File.Exists(p)) return null;
        try { return Parse(File.ReadAllText(p)); }
        catch (InvalidDataException) { return null; }   // ReadMotionPrimitives returns 0 -> no planner
    }

    /// <summary>jsoncpp <c>asFloat</c>: the JSON number narrowed to binary32.</summary>
    private static float AsFloat(JsonElement e) => (float)e.GetDouble();

    public static MotionPrimitiveSet Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        float res = AsFloat(root.GetProperty("resolution_mm"));
        int n = (int)root.GetProperty("num_angles").GetUInt32();
        var angles = root.GetProperty("angle_definitions").EnumerateArray().Select(AsFloat).ToArray();
        var actions = root.GetProperty("actions").EnumerateArray()
            .Select(a => new PrimitiveAction((int)a.GetProperty("index").GetDouble(), a.GetProperty("name").GetString() ?? "",
                                             AsFloat(a.GetProperty("extra_cost_factor")),
                                             a.TryGetProperty("reverse_action", out var r) && r.GetBoolean()))
            .OrderBy(a => a.Index).ToArray();
        // fidelity: M13-001
        // ParseMotionPrims 0x00852014 aborts and returns 0 when either count differs from num_angles
        // (0x0085223C, 0x0085225A); the messages are the engine's.
        if (angles.Length != n)
            throw new InvalidDataException($"ERROR: numAngles is {n}, but we read {angles.Length} angle definitions");
        var angleEntries = root.GetProperty("angles").EnumerateArray().ToArray();
        if (angleEntries.Length != n)
            throw new InvalidDataException("error: could not find key 'angles' in motion primitives");

        var set = new MotionPrimitiveSet { ResolutionMm = res, InverseResolution = 1.0f / res, NumAngles = n, Angles = angles, Actions = actions };
        var byAngle = new List<IReadOnlyList<MotionPrimitive>>();
        int start = 0;
        foreach (var ang in angleEntries)
        {
            var prims = new List<MotionPrimitive>();
            foreach (var p in ang.GetProperty("prims").EnumerateArray())
            {
                // MotionPrimitive::Create returns 0 on a bad primitive; ParseMotionPrims logs "Failed to import motion primitive" and stops (r7 = 1 at 0x008523B4, the loop at 0x00852402)
                if (!TryCreate(p, start, set, out var prim, out var why))
                    throw new InvalidDataException($"Failed to import motion primitive: {why}");
                prims.Add(prim!);
            }
            byAngle.Add(prims);
            start++;
        }
        // PopulateReverseMotionPrims 0x008544C0 (env+0x20), after the forward set exists
        // fidelity: M13-001, M13-004, M13-019
        return new MotionPrimitiveSet
        {
            ResolutionMm = res, InverseResolution = 1.0f / res, NumAngles = n, Angles = angles, Actions = actions, ByAngle = byAngle,
            Reflected = BuildReflected(byAngle, n),
        };
    }

    /// <summary>
    /// <c>MotionPrimitive::Create</c> 0x00853DD0: <c>action_index</c> (unsigned byte), <c>end_pose</c> through <c>State::Import</c> (x, y shorts and theta a byte), the intermediate poses through
    /// <c>State_c::Import</c> (three floats) with each pose's reciprocal and heading index, then the straight / arc / turn-in-place cost, the action's extra cost factor and the 1e-6 failure gates.
    /// </summary>
    // fidelity: M13-004
    private static bool TryCreate(JsonElement p, int startTheta, MotionPrimitiveSet env, out MotionPrimitive? prim, out string why)
    {
        prim = null; why = "";
        // a per-primitive extra_cost_factor is rejected (0x00853FFC, M13-004)
        if (p.TryGetProperty("extra_cost_factor", out _)) { why = "ERROR: individual primitives shouldn't have cost factors. Old file format?"; return false; }
        if (!p.TryGetProperty("action_index", out var ai)) { why = "no action_index"; return false; }
        int actionIndex = (byte)(int)ai.GetDouble();                                  // GetValueOptional<unsigned char>: jsoncpp asUInt of the number
        if (actionIndex >= env.Actions.Count) { why = $"action_index {actionIndex} has no action"; return false; }
        var action = env.Actions[actionIndex];
        // State::Import 0x0084F8A4: "x"/"y" are shorts in grid cells, "theta" an unsigned byte heading index (0x0084F920/0x0084F940/0x0084F962)
        var end = p.GetProperty("end_pose");
        short ex = (short)(int)end.GetProperty("x").GetDouble();                      // jsoncpp asInt truncates a real value (the asset writes 1.0 and 5)
        short ey = (short)(int)end.GetProperty("y").GetDouble();
        byte eth = (byte)(int)end.GetProperty("theta").GetDouble();

        var inter = new List<IntermediatePose>();
        foreach (var q in p.GetProperty("intermediate_poses").EnumerateArray())
        {
            // State_c::Import 0x0084FD70: x_mm, y_mm, theta_rads, each GetValueOptional<float>
            float qx = AsFloat(q.GetProperty("x_mm")), qy = AsFloat(q.GetProperty("y_mm")), qt = AsFloat(q.GetProperty("theta_rads"));
            float recip = 0f;
            if (inter.Count > 0)
            {
                var prev = inter[^1];
                float dx = qx - prev.X, dy = qy - prev.Y;                              // 0x00853EBA, 0x00853EC2: vsub.f32
                float dist = EngineF.SqrtOfDoubleSquares(dx, dy);                      // vcvt.f64 x2, vmul.f64 x2, vadd.f64, vcvt.f32.f64, vsqrt.f32 (0x00853EC6..0x00853EDE)
                float dth = MathF.Abs(EngineF.RadiansMinus(qt, prev.Theta));           // Radians(cur), Radians(prev), operator-, vabs.f32 (0x00853EF8..0x00853F24)
                // 0x00853F28..0x00853F46: d0 = (double)|dth|; d0 = env+0x60 * d0; d0 = env+0x78 * d0; d0 += (double)dist; vcvt.f32.f64; recip = 1.0f / that
                double dd = MaxVelocityMmps == 0 ? 0 : InverseMaxVelocity * (HalfWheelBaseMm * (double)dth);
                float sum = (float)(dd + (double)dist);
                recip = 1.0f / sum;
            }
            // 0x00853F5A..0x00853FB4: wrap the heading into [0, 2pi) in double steps, scale by env+0x10, roundf, remainder by env+8
            byte idx = (byte)EngineF.ThetaIndex(qt, env.InverseAngleStep, env.NumAngles);
            inter.Add(new IntermediatePose(qx, qy, qt, idx, recip));
        }

        // cost: 0x00854036..0x0085437C
        double d8, d9;
        if (action.Reverse) { d9 = MaxReverseVelocityMmps; d8 = 1.0 / d9; }          // 0x00854048..0x00854050
        else { d9 = MaxVelocityMmps; d8 = InverseMaxVelocity; }                        // 0x00854078..0x0085407C (env+0x68 and env+0x78)
        float cost = 0f;
        float straight = 0f;
        var cachedPath = new List<PathSegment>(2);
        double straightD = p.TryGetProperty("straight_length_mm", out var sl) ? sl.GetDouble() : 0.0;
        if (!(straightD == 0.0 || double.IsNaN(straightD)))                           // vcmp.f64 d0, #0; beq/bvs 0x00854144
        {
            cost = (float)(d8 * Math.Abs(straightD) + (double)cost);                   // vabs.f64, vmul.f64 d8*|len|, vadd.f64 with the float cost widened, vcvt.f32.f64
            straight = (float)straightD;                                               // asFloat 0x008540D0
            // 0x008540D8..0x00854140: omit tiny lines, start at the primitive origin, use signed default velocity.
            if (Math.Abs(straight) > 0.001)
            {
                float heading = env.Angles[startTheta];
                float speed = (float)(action.Reverse ? -d9 : d9);
                cachedPath.Add(NativePlanDependencies.DefineLine(0, 0, straight * MathF.Cos(heading),
                    straight * MathF.Sin(heading), speed, 200, 200));
            }
        }
        (float CenterX, float CenterY, float Radius, float StartRad, float SweepRad)? arc = null;
        double? turnDir = null;
        if (p.TryGetProperty("arc", out var ja))
        {
            double sweepD = Math.Abs(ja.GetProperty("sweepRad").GetDouble());          // the first asDouble, sign bit cleared (bfc at 0x00854190)
            double radiusD = Math.Abs(ja.GetProperty("radius_mm").GetDouble());        // the second asDouble
            // d0 = radius + env+0x60; d0 = sweep * d0; d0 = d8 * d0; s0 = (float)d0 (0x008541A4..0x008541B0)
            float term = (float)(d8 * (sweepD * (radiusD + HalfWheelBaseMm)));
            cost = cost + term;                                                         // vadd.f32 (0x008541BC)
            arc = (AsFloat(ja.GetProperty("centerPt_x_mm")), AsFloat(ja.GetProperty("centerPt_y_mm")), AsFloat(ja.GetProperty("radius_mm")),
                   AsFloat(ja.GetProperty("startRad")), AsFloat(ja.GetProperty("sweepRad")));
            // 0x008541B4..0x008541C0 divides wheel travel by the rounded time term.
            // 0x0085422C..0x0085425A applies reverse sign, and supplies 200 for both accelerations.
            float speed = (float)((sweepD * radiusD) / term);
            var a = arc.Value;
            cachedPath.Add(NativePlanDependencies.DefineArc(a.CenterX, a.CenterY, a.Radius, a.StartRad,
                a.SweepRad, action.Reverse ? -speed : speed, 200, 200));
        }
        else if (p.TryGetProperty("turn_in_place_direction", out var td))
        {
            double dir = td.GetDouble();
            turnDir = dir;
            // 0x00854280..0x008542EE: Radians(angles[start]), Radians(angles[end]); angularDistance(start, end, dir < 0); term = (float)(d8 * (env+0x60 * |dth|)); cost += term
            float a0 = EngineF.Rescale(env.Angles[startTheta]);
            float a1 = EngineF.Rescale(env.Angles[eth]);
            float dth = EngineF.AngularDistance(a0, a1, dir < 0);
            float term = (float)(d8 * (HalfWheelBaseMm * (double)MathF.Abs(dth)));
            cost = cost + term;
            // 0x008542CE..0x0085431A: signed angle / wheel travel time,
            // then append at (0,0) with the raw target heading, accel/decel 10, 2 degrees, shortest=true.
            float speed = dth / (float)((HalfWheelBaseMm * (double)MathF.Abs(dth)) * d8);
            cachedPath.Add(new PathSegment.PointTurn(0f, 0f, env.Angles[eth], EngineF.Bits(0x3D0EFA35),
                speed, 10, 10, true));
        }
        // 0x00854322..0x0085437C: base cost below 1e-6 fails (printf, return 0); then * the action's extra cost factor, and the product must be at least 1e-6 as well
        if ((double)cost < 1e-6) { why = $"base action cost is {cost} for action {actionIndex}"; return false; }
        cost = cost * action.ExtraCostFactor;
        if ((double)cost < 1e-6) { why = $"cost is {cost} for action {actionIndex}"; return false; }
        prim = new MotionPrimitive(actionIndex, startTheta, ex, ey, eth, inter, cost)
        {
            StraightLengthMm = straight,
            Arc = arc,
            TurnInPlaceDirection = turnDir,
            CachedPath = cachedPath.ToArray(),
        };
        return true;
    }

    /// <summary>
    /// <c>PopulateReverseMotionPrims</c> 0x008544C0: the reflected primitive set the heuristic expansion walks
    /// (env+0x20). For each forward primitive it negates the end-pose x and y (16-bit), sets the end-pose theta
    /// byte to the forward primitive's <b>start</b> heading index, stores the result in the bucket of the forward
    /// <b>end</b> theta, and copies the cost (+4), the <c>Path</c> (+0x2C), the intermediate-pose vector (+0x10)
    /// and the cached bbox (+0x1C..+0x28) unchanged. The start theta byte (+1) is copied unchanged too, so a reflected primitive's start and end heading bytes are
    /// always equal.
    /// </summary>
    // fidelity: M13-018
    public IReadOnlyList<IReadOnlyList<MotionPrimitive>> Reflected { get; private init; } = Array.Empty<IReadOnlyList<MotionPrimitive>>();

    private static IReadOnlyList<IReadOnlyList<MotionPrimitive>> BuildReflected(IReadOnlyList<IReadOnlyList<MotionPrimitive>> byAngle, int n)
    {
        var buckets = new List<MotionPrimitive>[n];
        for (int i = 0; i < n; i++) buckets[i] = new List<MotionPrimitive>();
        for (int start = 0; start < byAngle.Count; start++)
            foreach (var p in byAngle[start])
                buckets[p.EndTheta].Add(p with { EndX = unchecked((short)-p.EndX), EndY = unchecked((short)-p.EndY), EndTheta = start });
        return buckets.Select(b => (IReadOnlyList<MotionPrimitive>)b).ToArray();
    }

    /// <summary>The heading index of a continuous heading, as the planner computes it (<see cref="EngineF.ThetaIndex"/>).</summary>
    public int ThetaIndex(float angleRad) => EngineF.ThetaIndex(angleRad, InverseAngleStep, NumAngles);
}

/// <summary>A 2-D point as the engine's <c>Point&lt;2, float&gt;</c>.</summary>
public readonly record struct P2f(float X, float Y);

/// <summary>
/// The engine's <c>Anki::Polygon&lt;2, float&gt;</c> and <c>ConvexPolygon</c> operations the planner's obstacle path uses, in binary32: <c>ComputeCentroid</c> 0x0050238A,
/// <c>GetEdgeAngle</c> 0x008413F0, the <c>ConvexPolygon</c> constructor 0x008412F0 (which reverses a polygon whose first turn is to the left), <c>RadialExpand</c> 0x00841580 and
/// <c>Polygon::ImportQuad2d</c> 0x0050096C.
/// </summary>
// fidelity: M13-003
public static class PolygonF
{
    /// <summary><c>Polygon::ComputeCentroid</c> 0x0050238A: <c>inv = 1.0f / (float)n</c>, then every point's <c>inv * p</c> added in order to a running sum that starts at zero.</summary>
    public static P2f Centroid(IReadOnlyList<P2f> pts)
    {
        if (pts.Count == 0) return new P2f(0, 0);
        float inv = 1.0f / (float)pts.Count;
        float x = 0, y = 0;
        foreach (var p in pts) { x = x + inv * p.X; y = y + inv * p.Y; }
        return new P2f(x, y);
    }

    /// <summary><c>Polygon::GetEdgeAngle(i)</c> 0x008413F0: <c>atan2f(p[(i+1)%n].y - p[i].y, p[(i+1)%n].x - p[i].x)</c> with float differences.</summary>
    public static float EdgeAngle(IReadOnlyList<P2f> pts, int i)
    {
        var a = pts[i]; var b = pts[(i + 1) % pts.Count];
        return MathF.Atan2(b.Y - a.Y, b.X - a.X);
    }

    /// <summary><c>sub_8554d8</c>: the edge vector <c>p[(i+1)%n] - p[i]</c> in float.</summary>
    public static P2f EdgeVector(IReadOnlyList<P2f> pts, int i)
    {
        var a = pts[i]; var b = pts[(i + 1) % pts.Count];
        return new P2f(b.X - a.X, b.Y - a.Y);
    }

    /// <summary>
    /// The <c>ConvexPolygon</c> constructor 0x008412F0: the angle of edge 1 less the angle of edge 0 (floats), plus 2pi in double, <c>fmod</c> by 2pi (double), narrowed to float; a result
    /// below pi (a left turn, a counter-clockwise polygon) reverses the point order (<c>std::reverse</c> at 0x008413B6..0x008413D0). The polygons the planner then works with are clockwise.
    /// </summary>
    public static P2f[] ConvexPolygon(IReadOnlyList<P2f> input)
    {
        var pts = input.ToArray();
        if (pts.Length == 0) return pts;
        float a1 = MathF.Atan2(pts[(2) % pts.Length].Y - pts[1 % pts.Length].Y, pts[2 % pts.Length].X - pts[1 % pts.Length].X);
        int next0 = pts.Length != 1 ? 1 : 0;
        float a0 = MathF.Atan2(pts[next0].Y - pts[0].Y, pts[next0].X - pts[0].X);
        float diff = a1 - a0;
        float turn = (float)(((double)diff + EngineF.TwoPiD) % EngineF.TwoPiD);          // vadd.f64 2pi, fmod(x, 2pi), vcvt.f32.f64 (0x00841378..0x00841398)
        if ((double)turn < EngineF.PiD) Array.Reverse(pts);                              // vcmpe.f64 d0, pi; bpl skips the reversal (0x008413A0..0x008413A8)
        return pts;
    }

    /// <summary>
    /// <c>ConvexPolygon::RadialExpand(float)</c> 0x00841580: a negative amount only warns; otherwise the centroid is taken once and every point moves to <c>v + (by / hypotf(v - c)) * (v - c)</c> in
    /// float: the division first, then the multiplication, then the addition (a zero-length offset divides by zero and leaves NaN, as the engine's does).
    /// </summary>
    public static P2f[] RadialExpand(IReadOnlyList<P2f> poly, float by, Action<string>? warn = null)
    {
        if (by < 0f) { warn?.Invoke("called expand with a negative distance."); return poly.ToArray(); }
        var c = Centroid(poly);
        var outp = new P2f[poly.Count];
        for (int i = 0; i < poly.Count; i++)
        {
            float dx = poly[i].X - c.X, dy = poly[i].Y - c.Y;
            float len = EngineF.Hypot(dx, dy);
            float scale = by / len;
            outp[i] = new P2f(scale * dx + poly[i].X, scale * dy + poly[i].Y);
        }
        return outp;
    }

    /// <summary>
    /// <c>Quadrilateral::SortCornersClockwise</c> 0x004E7EFC and <c>Polygon::ImportQuad2d</c> 0x0050096C: the quad's centroid is <c>((c0 + c2) + c1) + c3</c> times 0.25f (0x004DF7BE); the
    /// angle of each corner from it is <c>atan2f(y - cy, x - cx)</c>; the corners sorted by ascending angle are (s0, s1, s2, s3), the quadrilateral is rebuilt as (s0, s3, s1, s2) and the
    /// polygon takes corners 0, 1, 3, 2: (s0, s3, s2, s1), a clockwise order.
    /// </summary>
    public static P2f[] ImportQuad2d(IReadOnlyList<P2f> corners)
    {
        // Quadrilateral::ComputeCentroid
        float cx = corners[0].X; float cy = corners[0].Y;
        cx = corners[2].X + cx; cy = corners[2].Y + cy;
        cx = corners[1].X + cx; cy = corners[1].Y + cy;
        cx = corners[3].X + cx; cy = corners[3].Y + cy;
        cx *= 0.25f; cy *= 0.25f;
        var order = Enumerable.Range(0, 4).Select(i => (Angle: MathF.Atan2(corners[i].Y - cy, corners[i].X - cx), Name: i))
                              .OrderBy(t => t.Angle).ToArray();                          // std::sort of (float, CornerName) by the float (ties are not distinguishable for a real quad)
        return new[] { corners[order[0].Name], corners[order[3].Name], corners[order[2].Name], corners[order[1].Name] };
    }
}

// The ordered four floats used by CacheBoundingBox (0x00855868) and PrepareForPlanning (0x00850FFC).
internal readonly record struct PlannerBounds(float MinX, float MaxX, float MinY, float MaxY)
{
    internal static readonly PlannerBounds Empty = new(float.MaxValue, EngineF.Bits(0x00800000),
        float.MaxValue, EngineF.Bits(0x00800000));

    internal PlannerBounds Include(float minX, float maxX, float minY, float maxY) => new(
        minX < MinX ? minX : MinX, maxX > MaxX ? maxX : MaxX,
        minY < MinY ? minY : MinY, maxY > MaxY ? maxY : MaxY);

    internal static PlannerBounds FromSamples(IReadOnlyList<IntermediatePose> samples)
    {
        var bounds = Empty;
        foreach (var sample in samples)
            bounds = bounds.Include(sample.X, sample.X, sample.Y, sample.Y);
        return bounds;
    }
}

/// <summary>
/// The engine's <c>Anki::FastPolygon</c> built from a polygon (ctor 0x008416F0): the edge vectors (<c>CreateEdgeVectors</c> 0x0084173C: <c>(-dy*inv, dx*inv)</c> with <c>inv = 1.0f / sqrtf(dx*dx + dy*dy)</c>
/// per edge, binary32), the centre and bounding box (<c>ComputeCenter</c> 0x008418A4), the circumscribed and inscribed radii squared (<c>ComputeCircles</c> 0x00841980, with the squares of the
/// circumscribed one formed in double) and <c>Contains(x, y)</c> 0x00841BA0.
/// </summary>
// fidelity: M13-003
public sealed class FastPolygonF
{
    private readonly P2f[] _pts;
    private (float Nx, float Ny, int Index)[] _edges;
    public float MinX { get; private set; } = float.MaxValue;
    public float MaxX { get; private set; } = -float.MaxValue;
    public float MinY { get; private set; } = float.MaxValue;
    public float MaxY { get; private set; } = -float.MaxValue;
    public float CenterX { get; private set; }
    public float CenterY { get; private set; }
    public float CircumscribedRadiusSquared { get; private set; }
    public float InscribedRadiusSquared { get; private set; } = float.MaxValue;
    public IReadOnlyList<P2f> Points => _pts;

    public FastPolygonF(IReadOnlyList<P2f> polygon)
    {
        _pts = polygon.ToArray();
        // CreateEdgeVectors 0x0084173C: only for two or more points
        var edges = new List<(float, float, int)>();
        if (_pts.Length >= 2)
        {
            for (int i = 0; i < _pts.Length; i++)
            {
                var a = _pts[i]; var b = _pts[(i + 1) % _pts.Length];
                float dx = b.X - a.X, dy = b.Y - a.Y;
                float s = dx * dx;                                                      // vmul s2 = dx*dx
                s = s + dy * dy;                                                        // vadd
                float inv = 1.0f / MathF.Sqrt(s);                                       // vsqrt.f32, vdiv.f32
                edges.Add((-(inv * dy), inv * dx, i));                                  // vnmul.f32 s2 = -(inv*dy); vmul.f32 s0 = inv*dx
            }
        }
        _edges = edges.ToArray();
        ComputeCenter();
        ComputeCircles();
    }

    private void ComputeCenter()
    {
        var c = PolygonF.Centroid(_pts);
        CenterX = c.X; CenterY = c.Y;
        if (_pts.Length == 0) { MinX = float.MaxValue; MaxX = -float.MaxValue; MinY = float.MaxValue; MaxY = -float.MaxValue; return; }
        float mnx = float.MaxValue, mxx = -float.MaxValue, mny = float.MaxValue, mxy = -float.MaxValue;
        foreach (var p in _pts)
        {
            if (p.X < mnx) mnx = p.X;                                                   // vcmpe; vmovmi
            if (p.X > mxx) mxx = p.X;                                                   // vmovgt
            if (p.Y < mny) mny = p.Y;
            if (p.Y > mxy) mxy = p.Y;
        }
        MinX = mnx; MaxX = mxx; MinY = mny; MaxY = mxy;
    }

    private void ComputeCircles()
    {
        CircumscribedRadiusSquared = 0f; InscribedRadiusSquared = float.MaxValue;
        if (_pts.Length < 3)
        {
            // 0x00841A8A..0x00841AE2: the first other point's offset, in double squares narrowed to float; the inscribed value is 0
            int k = _pts.Length == 1 ? 0 : 1;
            float dx = _pts[k].X - _pts[0].X, dy = _pts[k].Y - _pts[0].Y;
            InscribedRadiusSquared = 0f;
            CircumscribedRadiusSquared = (float)((double)dx * (double)dx + (double)dy * (double)dy);
            return;
        }
        float maxCirc = 0f, minIns = float.MaxValue;
        for (int i = 0; i < _pts.Length; i++)
        {
            float dy = _pts[i].Y - CenterY, dx = _pts[i].X - CenterX;
            float d2 = (float)((double)dx * (double)dx + (double)dy * (double)dy);
            if (maxCirc < d2) { CircumscribedRadiusSquared = d2; maxCirc = d2; }
            var e = _edges[i];
            float cx = CenterX - _pts[e.Index].X, cy = CenterY - _pts[e.Index].Y;
            float dot = e.Nx * cx;
            dot = dot + e.Ny * cy;
            dot = dot * dot;
            if (minIns > dot) { InscribedRadiusSquared = dot; minIns = dot; }
        }
    }

    // SortEdgeVectors 0x00841CB8. Two rings, one at the circumscribed radius and one
    // at 0.3*circumscribed + 0.7*inscribed. Match the f32 angle increment and f64 end test.
    internal void SortEdgeVectors(Action<string> reportError)
    {
        if (_edges.Length == 0) return;
        float outer = MathF.Sqrt(CircumscribedRadiusSquared);
        float inner = MathF.Sqrt(InscribedRadiusSquared);
        float middle = (float)(outer * 0.3d + inner * 0.7d);
        var samples = new List<P2f>();
        for (float angle = 0; angle <= 6.283195307179586; angle += EngineF.Bits(0x3EC90FDB))
        {
            float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
            samples.Add(new(CenterX + outer * cos, CenterY + outer * sin));
            samples.Add(new(CenterX + middle * cos, CenterY + middle * sin));
        }

        var selected = new bool[_edges.Length];
        var rejected = new bool[samples.Count];
        var ordered = new List<(float Nx, float Ny, int Index)>(_edges.Length);
        // 0x00841E3E..0x00841EE4 picks the edge excluding most unclaimed points.
        // The unsigned >= tie takes the later edge in the current ordering.
        for (int pass = 0; pass < _edges.Length && pass < 1000; pass++)
        {
            int bestEdge = 0, bestCount = 0;
            for (int edge = 0; edge < _edges.Length; edge++)
            {
                if (selected[edge]) continue;
                int hits = CheckSamples(edge, mark: false);
                if (hits < bestCount) continue;
                bestEdge = edge;
                bestCount = hits;
            }
            selected[bestEdge] = true;
            ordered.Add(_edges[bestEdge]);
            CheckSamples(bestEdge, mark: true);
        }

        // At exactly the native loop bound the error path runs before the size test.
        if (ordered.Count == 1000)
        {
            reportError("LoopBoundOverflow");
            EngineErrorState.StoreAndMaybeBreak();
        }
        _edges = ordered.ToArray();

        int CheckSamples(int index, bool mark)
        {
            int count = 0;
            var edge = _edges[index];
            var start = _pts[edge.Index];
            for (int i = 0; i < samples.Count; i++)
            {
                var sample = samples[i];
                // CheckTestPoints 0x008420B0 skips both previously rejected and outside-AABB samples.
                if (rejected[i] || sample.X < MinX || sample.X > MaxX || sample.Y < MinY || sample.Y > MaxY)
                    continue;
                float dot = edge.Nx * (sample.X - start.X) + edge.Ny * (sample.Y - start.Y);
                if (!(dot > 0)) continue;
                count++;
                if (mark) rejected[i] = true;
            }
            return count;
        }
    }

    /// <summary><c>FastPolygon::Contains(float, float)</c> 0x00841BA0.</summary>
    public bool Contains(float x, float y)
    {
        if (MinX > x) return false;                                                     // 0x00841BA4..0x00841BB0
        if (MaxX < x) return false;
        if (MinY > y) return false;
        if (MaxY < y) return false;
        float dx = x - CenterX, dy = y - CenterY;
        float d2 = dy * dy + dx * dx;                                                   // vadd s4 = s6 + s4
        if (d2 > CircumscribedRadiusSquared) return false;                              // bgt 0x00841C62
        if (d2 < InscribedRadiusSquared) return true;                                   // bmi 0x00841C66
        foreach (var e in _edges)
        {
            var v = _pts[e.Index];
            float dot = e.Nx * (x - v.X);
            dot = dot + e.Ny * (y - v.Y);
            if (!(dot > 0f)) continue;                                                  // ble 0x00841C24 is taken for an unordered (NaN) compare too
            return false;
        }
        return true;
    }
}

/// <summary>A <c>xythetaEnvironment::SuccessorIterator</c> result.</summary>
public readonly record struct LatticeSuccessor(uint NextId, int ActionIndex, float Cost, float SoftPenalty, MotionPrimitive Prim);

/// <summary>Availability is distinct from a present owner's native FFFFFFFF sentinel.</summary>
public readonly record struct LatticeCarryingState(bool Available, uint RawObjectId)
{
    public static LatticeCarryingState FromRaw(uint? raw) => new(true, raw ?? uint.MaxValue);
}

/// <summary>
/// The engine's <c>Anki::Planning::xythetaEnvironment</c>: the primitive set plus the obstacles the plan must avoid, per heading (env+0x44), as the engine builds and queries them.
///
/// <b>One obstacle table per heading.</b> <c>AddObstacleWithExpansion(obstacle, robot, theta, penalty)</c> 0x00855528 stores <c>FastPolygon(ExpandCSpace(obstacle, robot))</c> with the penalty in the
/// heading's bucket; <c>IsInCollision(State_c)</c> 0x008515F8, <c>IsInCollision(State)</c> 0x008515BC, <c>IsInSoftCollision</c> 0x00851708 and <c>GetCollisionPenalty</c> 0x008517B0 read that table.
/// <c>ExpandCSpace</c> 0x008550E8 is a merge of the obstacle's edges and the robot's reversed edges by polar angle, starting at <c>obstacle[0] - robot[k]</c> (binary32).
///
/// <b>What the import puts in it.</b> <c>LatticePlannerImpl::ImportBlockworldObstaclesIfNeeded</c> 0x004FD4B8: the paddings are the robot's 7 and the obstacle's 6 (or 2 and 1 for the function's own
/// <c>true</c> argument); each obstacle polygon becomes a <c>ConvexPolygon</c> (clockwise), is radially expanded by the obstacle padding and is expanded into configuration space for each
/// heading against the robot's bounding quad at that heading, with the constant penalty 0.1f. <b>The engine takes the polygons from the memory map</b> (<c>FindContentIf</c> for content type 3,
/// <c>ObstacleObservable</c>, in approved first-found insertion order); <see cref="ImportBlockWorldObstacles"/> consumes the native tree's stored
/// observable payload polygons without rebuilding live object footprints.
/// </summary>
// fidelity: M13-003
public sealed class LatticeEnvironment
{
    /// <summary>The robot bounding quad's canonical corners (<c>Robot::GetBoundingQuadXY</c> 0x00514DB0): 22.1f (0x41B0CCCC), 27.1f (0x41D8CCCD), -27.1f (0xC1D8CCCD), -55.9f (0xC25F999A).</summary>
    public static readonly float RobotFrontMm = EngineF.Bits(0x41B0CCCC);
    public static readonly float RobotBackMm = EngineF.Bits(0xC25F999A);
    public static readonly float RobotHalfWidthMm = EngineF.Bits(0x41D8CCCD);

    /// <summary>7.0f, the padding the import gives the robot's quad (<c>vmov.f32 s16,#7.0</c> at 0x004FD4EE).</summary>
    public const float RobotPaddingMm = 7.0f;
    /// <summary>6.0f, the radial expansion it gives each obstacle (0x004FD4F2).</summary>
    public const float ObstaclePaddingMm = 6.0f;
    /// <summary>2.0f, the robot padding for the function's own true argument (0x004FD4EA).</summary>
    public const float TightRobotPaddingMm = 2.0f;
    /// <summary>1.0f, the obstacle padding for that argument (0x004FD4E4).</summary>
    public const float TightObstaclePaddingMm = 1.0f;
    /// <summary>C2:edge-walls: seen edge cells this close to his current footprint are not walls (our design).</summary>
    internal const float EdgeWallFootprintMarginMm = 30f;
    /// <summary>0.1f (0x3DCCCCCD at 0x004FE0CE), the penalty the import gives every obstacle it adds.</summary>
    public static readonly float ObstaclePenalty = EngineF.Bits(0x3DCCCCCD);
    /// <summary>1000.0f (0x447A0000): a penalty at or above it is a hard collision (0x008516D4, 0x00851382).</summary>
    public static readonly float HardPenalty = EngineF.Bits(0x447A0000);

    private readonly List<(FastPolygonF Poly, float Penalty)>[] _buckets;
    // C2 only: visual edges retain their own footprint identity at every heading,
    // so overlapping segments are not summed as a fictitious hard wall.
    private Dictionary<FastPolygonF,int> _c2EdgePolygons = new();
    // Diagnostic only: retain the originating hard fragment, not just its
    // inflated C-space polygon, for the actual native rejection sample.
    private sealed record C2HardSource(string Kind,Vec2[] Points,P2f[] Expanded);
    private Dictionary<FastPolygonF,C2HardSource> _c2HardSources=new();
    private Action<string>? _c2HardLog;
    internal void LogC2HardCollision(string check,int bucket,float x,float y)
    {
        if(_c2HardLog is null)return;
        foreach(var (polygon,penalty) in Bucket(bucket))
            if(penalty>=HardPenalty && polygon.Contains(x,y) && _c2HardSources.TryGetValue(polygon,out var source))
            {
                var bounds=source.Points;
                _c2HardLog(FormattableString.Invariant($"hard collision {check}: {source.Kind}, source bounds=({bounds.Min(v=>v.X):F2},{bounds.Min(v=>v.Y):F2})..({bounds.Max(v=>v.X):F2},{bounds.Max(v=>v.Y):F2}), drive-centre=({x:F2},{y:F2}) headingBucket={bucket}"));
                return; // one actual source, not a census of all overlapping polygons
            }
    }
    internal void LogC2HardCollision(string check,StateC pose)
        => LogC2HardCollision(check,EngineF.ThetaIndex(pose.Theta,Primitives.InverseAngleStep,Primitives.NumAngles),pose.X,pose.Y);
    internal bool IsC2VisualEdge(FastPolygonF polygon)=>_c2EdgePolygons.ContainsKey(polygon);
    // Separate host visual polygons from the native collision loop. A small
    // exact point cache reuses overlapping edge computations among primitives.
    private List<(FastPolygonF Poly,float Penalty)>[]? _c2OrdinaryBuckets;
    private List<(FastPolygonF Poly,float Penalty,int Id)>[]? _c2VisualBuckets;
    private Dictionary<(int X,int Y),List<(FastPolygonF Poly,float Penalty,int Id)>>[]? _c2VisualGrid;
    private const float C2GridMm=20f;
    private static int C2Cell(float coordinate)=>(int)MathF.Floor(coordinate/C2GridMm);
    private Dictionary<(int Theta,float X,float Y),(int Id,float Cost)[]> _c2PointEdges=new();
    private IReadOnlyList<(FastPolygonF Poly,float Penalty)> OrdinaryBucket(int theta)=>_c2OrdinaryBuckets?[theta]??_buckets[theta];
    private (int Id,float Cost)[] VisualEdgesAt(int theta,float x,float y)
    {
        if(_c2VisualGrid is null || !_c2VisualGrid[theta].TryGetValue((C2Cell(x),C2Cell(y)),out var candidates))return [];
        var key=(theta,x,y);
        if(_c2PointEdges.TryGetValue(key,out var found))return found;
        found=candidates.Where(p=>p.Poly.Contains(x,y)).Select(p=>(p.Id,p.Penalty)).ToArray();
        // Bound cache storage without changing any computed costs.
        if(_c2PointEdges.Count>=65536)_c2PointEdges.Clear();
        _c2PointEdges.Add(key,found);return found;
    }
    private HashSet<int>? StartingVisualEdges(int theta,float x,float y)
        => _c2VisualBuckets is null?null:VisualEdgesAt(theta,x,y).Select(p=>p.Id).ToHashSet();
    private float VisualEdgeCost(int theta,float x,float y,HashSet<int> escape)
    {
        foreach(var (id,cost) in VisualEdgesAt(theta,x,y))
            if(!escape.Contains(id))return cost; // descending cost order: exact max
        return 0;
    }
    private void RebuildC2VisualBuckets()
    {
        _c2PointEdges.Clear();
        _c2OrdinaryBuckets=_c2EdgePolygons.Count==0?null:_buckets.Select(b=>b.Where(p=>!IsC2VisualEdge(p.Poly)).ToList()).ToArray();
        _c2VisualBuckets=_c2EdgePolygons.Count==0?null:_buckets.Select(b=>b.Where(p=>IsC2VisualEdge(p.Poly))
            .Select(p=>(p.Poly,p.Penalty,_c2EdgePolygons[p.Poly])).OrderByDescending(p=>p.Penalty).ToList()).ToArray();
        _c2VisualGrid=_c2VisualBuckets?.Select(b=>
        {
            var grid=new Dictionary<(int,int),List<(FastPolygonF,float,int)>>();
            foreach(var edge in b)
                for(int x=C2Cell(edge.Poly.MinX);x<=C2Cell(edge.Poly.MaxX);x++)
                    for(int y=C2Cell(edge.Poly.MinY);y<=C2Cell(edge.Poly.MaxY);y++)
                    {
                        if(!grid.TryGetValue((x,y),out var items))grid[(x,y)]=items=new();
                        items.Add(edge);
                    }
            return grid;
        }).ToArray();

    }
    private int _obstacleCount;
    private PlannerBounds[] _obstacleBounds = Array.Empty<PlannerBounds>();
    // Direct tool calls may replace buckets without native StartPlanning; use the full walk until prepared.
    private bool _boundsMatchBuckets;

    public LatticeEnvironment(MotionPrimitiveSet prims)
    {
        Primitives = prims;
        _buckets = new List<(FastPolygonF, float)>[prims.NumAngles];
        for (int i = 0; i < _buckets.Length; i++) _buckets[i] = new();
    }

    public MotionPrimitiveSet Primitives { get; }
    /// <summary>The number of obstacles added since the last <see cref="ClearObstacles"/> (each is stored once per heading).</summary>
    public int ObstacleCount => _obstacleCount;
    /// <summary>The C-space polygons of one heading, in the order they were added.</summary>
    public IReadOnlyList<(FastPolygonF Poly, float Penalty)> Bucket(int theta) => _buckets[theta];
    // PrepareForPlanning 0x00850F74..0x008510BC sorts every heading's polygons, then indexes
    // the union bounds by obstacle slot. resize 0x008510C0 keeps retained slots (0x00857052).
    internal void PrepareForPlanning(Action<string> reportError)
    {
        foreach (var bucket in _buckets)
            foreach (var (polygon, _) in bucket)
                polygon.SortEdgeVectors(reportError);

        int count = _buckets.Length == 0 ? 0 : _buckets[0].Count;
        int retained = _obstacleBounds.Length;
        Array.Resize(ref _obstacleBounds, count);
        if (retained < count)
            Array.Fill(_obstacleBounds, PlannerBounds.Empty, retained, count - retained);
        foreach (var bucket in _buckets)
        {
            for (int i = 0; i < bucket.Count; i++)
            {
                var polygon = bucket[i].Poly;
                _obstacleBounds[i] = _obstacleBounds[i].Include(polygon.MinX, polygon.MaxX, polygon.MinY, polygon.MaxY);
            }
        }
        _boundsMatchBuckets = true;
    }

    // fidelity: M13-034
    // xythetaEnvironment::ApplyAction 0x00850478..0x0085060C; distinct from SuccessorIterator.
    internal SurfacePolygon? SurfaceBoundary { get; set; }
    internal (LatticeState State,float Penalty) ApplyAction(LatticeState state,int actionIndex,bool check,bool includeVisualCost=true)
    {
        if(state.Theta>=Primitives.ByAngle.Count || actionIndex<0 || actionIndex>=Primitives.ByAngle[state.Theta].Count)
            return(state,EngineF.Bits(0x447A4000));
        var primitive=Primitives.ByAngle[state.Theta][actionIndex];float penalty=0;
        if(check)
        {
            float x=Primitives.ResolutionMm*state.X,y=Primitives.ResolutionMm*state.Y;
            var escape=includeVisualCost?StartingVisualEdges(state.Theta,x,y):null;
            foreach(var sample in primitive.Intermediate)
            {
                if(SurfaceBoundary is {} surface && !surface.AllowsPose(new(x+sample.X,y+sample.Y),sample.Theta))return(state,HardPenalty);
                float edgeCost=escape is null?0:VisualEdgeCost(sample.ThetaIndex,x+sample.X,y+sample.Y,escape);
                foreach(var obstacle in OrdinaryBucket(sample.ThetaIndex))
                    if(obstacle.Poly.Contains(x+sample.X,y+sample.Y))
                    {
                        float contribution=obstacle.Penalty*sample.Reciprocal;
                        penalty+=contribution;
                        if(penalty>=EngineF.Bits(0x447A0000))return(state,penalty);
                    }
                if(escape is not null)penalty+=edgeCost*sample.Reciprocal;
            }
        }
        return(NativePlanDependencies.Advance(state,primitive),penalty);
    }
    /// <summary>The engine's CoreTechPrint / warning lines, for tests and the log.</summary>
    public event Action<string>? Log;
    internal void RaiseLog(string line) => Log?.Invoke(line);

    /// <summary>Whether the tight padding pair was the one the last import used.</summary>
    public bool TightPadding { get; set; }
    public float RobotPadding => TightPadding ? TightRobotPaddingMm : RobotPaddingMm;
    public float ObstaclePadding => TightPadding ? TightObstaclePaddingMm : ObstaclePaddingMm;

    /// <summary><c>xythetaEnvironment::ClearObstacles()</c> 0x00851FB6: every heading's bucket is emptied.</summary>
    public void ClearObstacles()
    {
        foreach (var b in _buckets) b.Clear();
        _c2EdgePolygons.Clear();_c2HardSources.Clear();
        RebuildC2VisualBuckets();
        _obstacleCount = 0;
        _boundsMatchBuckets = false;
    }

    /// <summary>
    /// The robot's bounding quad at a heading, padded: <c>Robot::GetBoundingQuadXY(pose, padding)</c> 0x00514D74. The canonical quad is (TL, BL, TR, BR) = (front, -w), (front, w), (back, -w),
    /// (back, w); a non-zero padding adds (p, -p), (p, p), (-p, -p), (-p, p) corner by corner; each corner is rotated by <c>RotationMatrix2d(angle)</c> = [cosf, -sinf; sinf, cosf] with
    /// <c>x' = x*c + y*(-s)</c>, <c>y' = x*s + y*c</c> (separate float operations). This canonical helper has no origin shift;
    /// pose-based callers supply their own yaw and translation, while the importer constructs its source-specific pose separately.
    /// </summary>
    // fidelity: M13-003
    public static P2f[] RobotQuad(float headingRad, float paddingMm)
    {
        var q = new[] { new P2f(RobotFrontMm, -RobotHalfWidthMm), new P2f(RobotFrontMm, RobotHalfWidthMm), new P2f(RobotBackMm, -RobotHalfWidthMm), new P2f(RobotBackMm, RobotHalfWidthMm) };
        if (paddingMm != 0f)
        {
            float p = paddingMm, n = -paddingMm;
            var pad = new[] { new P2f(p, n), new P2f(p, p), new P2f(n, n), new P2f(n, p) };
            for (int i = 0; i < 4; i++) q[i] = new P2f(q[i].X + pad[i].X, q[i].Y + pad[i].Y);
        }
        float c = MathF.Cos(headingRad), s = MathF.Sin(headingRad);
        float negS = -s;
        for (int i = 0; i < 4; i++)
        {
            float x = q[i].X, y = q[i].Y;
            float nx = x * c + y * negS;
            float ny = x * s + y * c;
            q[i] = new P2f(nx, ny);
        }
        return q;
    }

    /// <summary>
    /// <c>xythetaEnvironment::ExpandCSpace(obstacle, robot)</c> 0x008550E8, the engine's merge of two clockwise polygons: the start index k of the robot's edges is the one whose edge angle plus pi
    /// is the smallest counter-clockwise <c>angularDistance</c> from the obstacle's first edge; the first point is <c>obstacle[0] - robot[k]</c>; then the obstacle's edges (added) and the robot's
    /// (subtracted) are taken in order of their angular distance from that first angle (the obstacle's on a strict win, the robot's otherwise), the leftovers are appended, and the closing
    /// duplicate of the first point is dropped. All in binary32; <c>Radians(float)</c> rescales every angle.
    /// </summary>
    // fidelity: M13-003
    public static P2f[] ExpandCSpace(IReadOnlyList<P2f> obstacle, IReadOnlyList<P2f> robot)
    {
        int nA = obstacle.Count, nB = robot.Count;
        float baseAngle = EngineF.Rescale(PolygonF.EdgeAngle(obstacle, 0));
        float best = float.MaxValue; int k = 0;
        for (int i = 0; i < nB; i++)
        {
            float angB = EngineF.Rescale((float)((double)PolygonF.EdgeAngle(robot, i) + EngineF.PiD));
            float dist = EngineF.AngularDistance(angB, baseAngle, false);
            if (dist < best) { best = dist; k = i; }                                    // vcmpe s0, s16; itt mi
        }
        var a0 = obstacle[0]; var bk = robot[k];
        float cx = a0.X - bk.X, cy = a0.Y - bk.Y;
        var result = new List<P2f> { new(cx, cy) };
        int iA = 0, cntB = 0, curB = k;
        if (nA != 0 && nB != 0)
        {
            while (true)
            {
                float angB = EngineF.Rescale((float)((double)PolygonF.EdgeAngle(robot, curB) + EngineF.PiD));
                float dB = EngineF.AngularDistance(angB, baseAngle, false);
                float angA = EngineF.Rescale(PolygonF.EdgeAngle(obstacle, iA));
                float dA = EngineF.AngularDistance(angA, baseAngle, false);
                if (dA < dB)
                {
                    var v = PolygonF.EdgeVector(obstacle, iA);
                    cx = v.X + cx; cy = v.Y + cy;                                       // vadd.f32 s0 = s2 + s0
                    iA++;
                }
                else
                {
                    var v = PolygonF.EdgeVector(robot, curB);
                    cx = cx - v.X; cy = cy - v.Y;                                       // vsub.f32 s0 = s2 - s0
                    curB = (curB + 1) % nB; cntB++;
                }
                result.Add(new P2f(cx, cy));
                if (cntB >= nB || iA >= nA) break;                                      // 0x00855466..0x00855478
            }
        }
        for (; iA < nA; iA++)                                                           // 0x0085523C..0x0085528A
        {
            var v = PolygonF.EdgeVector(obstacle, iA);
            cx = v.X + cx; cy = v.Y + cy;
            result.Add(new P2f(cx, cy));
        }
        for (; cntB < nB; cntB++)                                                       // 0x0085529A..0x008552EE
        {
            var v = PolygonF.EdgeVector(robot, curB);
            cx = cx - v.X; cy = cy - v.Y;
            result.Add(new P2f(cx, cy));
            curB = (curB + 1) % nB;
        }
        result.RemoveAt(result.Count - 1);                                              // 0x008552F0..0x008552F4: the last point repeats the first
        return result.ToArray();
    }

    /// <summary>
    /// <c>xythetaEnvironment::AddObstacleWithExpansion(obstacle, robot, theta, penalty)</c> 0x00855528: a theta outside the table prints a message and uses 0 (0x0085554C..0x00855560);
    /// the C-space polygon goes into that heading's bucket with the penalty.
    /// </summary>
    // fidelity: M13-003
    public void AddObstacleWithExpansion(IReadOnlyList<P2f> obstacle, IReadOnlyList<P2f> robot, int theta, float penalty)
    {
        if ((uint)theta >= (uint)_buckets.Length) { Log?.Invoke($"AddObstacleWithExpansion: theta {theta} is out of range"); theta = 0; }
        _buckets[theta].Add((new FastPolygonF(ExpandCSpace(obstacle, robot)), penalty));
        _boundsMatchBuckets = false;
    }

    /// <summary>
    /// The import loop (0x004FDF8C..0x004FE1E6) for a list of obstacle polygons: each becomes a <c>ConvexPolygon</c> and is radially expanded by the obstacle padding; then for each heading the
    /// robot's padded quad at that heading becomes a <c>ConvexPolygon</c> (through <c>ImportQuad2d</c>) and every obstacle is expanded against it with the penalty 0.1f. The obstacle count is the
    /// number of polygons imported.
    /// </summary>
    // fidelity: M13-003
    // Legacy public tool signatures cannot infer native carrying state. Keep the API and expose the missing input.
    public void ImportObstaclePolygons(IEnumerable<IReadOnlyList<P2f>> polygons, bool tightPadding)
        => MissingCarryingContext();

    public bool ImportObstaclePolygons(IEnumerable<IReadOnlyList<P2f>> polygons, bool tightPadding, uint? rawCarriedObjectId)
        => ImportObstaclePolygons(polygons, tightPadding, () => LatticeCarryingState.FromRaw(rawCarriedObjectId));

    public bool ImportObstaclePolygons(IEnumerable<IReadOnlyList<P2f>> polygons, bool tightPadding, Func<LatticeCarryingState>? carrying)
    {
        float obstaclePadding = tightPadding ? TightObstaclePaddingMm : ObstaclePaddingMm;
        var obstacles = polygons.Select(p => PolygonF.RadialExpand(PolygonF.ConvexPolygon(p), obstaclePadding)).ToList();
        return BuildObstacleBuckets(obstacles, tightPadding, carrying, ObstaclePenalty, append: false);
    }

    // fidelity: M13-003, M11-065, M11-067, M11-094
    // CM13-04 O1-O12: importer locals, NOT a change to the canonical RobotQuad helper.
    internal static float OriginOffset(uint rawCarriedObjectId)
        => rawCarriedObjectId == uint.MaxValue ? 20f : EngineF.Bits(0x80000000); // 0x00517F90: negative zero

    internal static P2f[] ImportRobotQuad(float heading, float padding, uint rawCarriedObjectId)
    {
        TryImportRobotQuad(heading, padding, () => LatticeCarryingState.FromRaw(rawCarriedObjectId), out var quad);
        return quad;
    }

    private static bool TryImportRobotQuad(float heading, float padding, Func<LatticeCarryingState>? carrying, out P2f[] quad)
    {
        quad = Array.Empty<P2f>();
        var radians = new Radians(heading); // exactly one input construction; FromAngleAxis does not rescale
        using var input = new Pose3d(Rotation3d.FromAngleAxis(radians.Value, new Vec3(0, 0, 1)), Vec3.Zero);
        using var output = new Pose3d(); // output destroyed before input, 0x004FE1CC/1D2
        var state = carrying?.Invoke() ?? default; // 0x00517F6C/78 reads current owner/word after local pose construction
        if (!state.Available) return MissingCarryingContext();
        output.Assign(input); // 0x00517ED4 retains the copied rotation/parent
        float yaw = (float)input.AngleAroundZ, offset = OriginOffset(state.RawObjectId);
        float dx = MathF.Cos(yaw) * offset, dy = MathF.Sin(yaw) * offset;
        output.Node!.Transform = new(output.Quaternion, new Vec3((float)input.Translation.X + dx, (float)input.Translation.Y + dy, 0f));
        var bounds = ObjectFootprint.RobotBoundingQuadXY(output, padding);
        quad = Enumerable.Range(0, 4).Select(i => new P2f(bounds[i].X, bounds[i].Y)).ToArray();
        return true;
    }

    private bool BuildObstacleBuckets(IReadOnlyList<P2f[]> obstacles, bool tightPadding, Func<LatticeCarryingState>? carrying, float penalty, bool append, IReadOnlyList<C2HardSource>? hard = null, IReadOnlyList<(P2f[] Shape,float Penalty)>? visualEdges=null)
    {
        // Missing context is not no-carry. Stage all buckets so a missing owner even mid-loop retains the whole prior snapshot.
        var staged = new List<(FastPolygonF Poly, float Penalty)>[_buckets.Length];
        float robotPadding = tightPadding ? TightRobotPaddingMm : RobotPaddingMm;
        var stagedEdges=append?new Dictionary<FastPolygonF,int>(_c2EdgePolygons):new Dictionary<FastPolygonF,int>();
        var stagedHard=append?new Dictionary<FastPolygonF,C2HardSource>(_c2HardSources):new Dictionary<FastPolygonF,C2HardSource>();
        for (int t = 0; t < Primitives.NumAngles; t++)
        {
            if (!TryImportRobotQuad(Primitives.Angles[t], robotPadding, carrying, out var quad)) return false;
            staged[t] = append ? new(_buckets[t]) : new();
            var robot = PolygonF.ConvexPolygon(PolygonF.ImportQuad2d(quad));
            foreach (var obstacle in obstacles) staged[t].Add((new FastPolygonF(ExpandCSpace(obstacle, robot)), penalty));
            if (hard is not null)
                foreach (var obstacle in hard)
                {
                    var polygon=new FastPolygonF(ExpandCSpace(obstacle.Expanded,robot));
                    staged[t].Add((polygon,HardPenalty));stagedHard.Add(polygon,obstacle);
                }
            if(visualEdges is not null)
                for(int i=0;i<visualEdges.Count;i++)
                {
                    var edge=visualEdges[i];var poly=new FastPolygonF(ExpandCSpace(edge.Shape,robot));
                    staged[t].Add((poly,edge.Penalty));stagedEdges.Add(poly,i);
                }
        }
        for (int t = 0; t < _buckets.Length; t++) _buckets[t] = staged[t];
        _c2EdgePolygons=stagedEdges;_c2HardSources=stagedHard;
        RebuildC2VisualBuckets();
        TightPadding = tightPadding;
        _obstacleCount = (append ? _obstacleCount : 0) + obstacles.Count + (hard?.Count ?? 0) + (visualEdges?.Count ?? 0);
        _boundsMatchBuckets = false;
        return true;
    }

    private static bool MissingCarryingContext()
    {
        StackDiagnostics.Write("MISSING: M13-003 ComputeOriginPose current CarryingOwner/raw field unavailable; complete prior obstacle snapshot retained");
        return false;
    }

    public void AddRectangleObstacle(Pose3d pose, double lengthX, double widthY, string name = "", float? penalty = null)
        => MissingCarryingContext();

    public void AddPolygonObstacle(IReadOnlyList<P2f> polygon, float penalty)
        => MissingCarryingContext();

    /// <summary>Standalone rectangle tool: carrying state must be supplied explicitly.</summary>
    public bool AddRectangleObstacle(Pose3d pose, double lengthX, double widthY, uint rawCarriedObjectId, string name = "", float? penalty = null)
        => AddRectangleObstacleWithCarrying(pose, lengthX, widthY, () => LatticeCarryingState.FromRaw(rawCarriedObjectId), name, penalty);

    public bool AddRectangleObstacleWithCarrying(Pose3d pose, double lengthX, double widthY, Func<LatticeCarryingState>? carrying, string name = "", float? penalty = null)
    {
        var corners = new[] { new Vec3(-lengthX / 2, -widthY / 2, 0), new Vec3(lengthX / 2, -widthY / 2, 0), new Vec3(lengthX / 2, widthY / 2, 0), new Vec3(-lengthX / 2, widthY / 2, 0) }
            .Select(p => { var w = pose.Apply(p); return new P2f((float)w.X, (float)w.Y); }).ToArray();
        return AddPolygonObstacle(PolygonF.ImportQuad2d(corners), penalty ?? ObstaclePenalty, carrying);
    }

    public bool AddPolygonObstacle(IReadOnlyList<P2f> polygon, float penalty, uint? rawCarriedObjectId)
        => AddPolygonObstacle(polygon, penalty, () => LatticeCarryingState.FromRaw(rawCarriedObjectId));

    public bool AddPolygonObstacle(IReadOnlyList<P2f> polygon, float penalty, Func<LatticeCarryingState>? carrying)
    {
        var obstacle = PolygonF.RadialExpand(PolygonF.ConvexPolygon(polygon), ObstaclePadding);
        return BuildObstacleBuckets(new[] { obstacle }, TightPadding, carrying, penalty, append: true);
    }

    /// <summary>
    /// Imports the current native map's type-3 stored polygons (0x004FDF18..0x004FDF8C).
    /// Raw carried ID drives ComputeOriginPose only; this consumer applies no object-ID filter.
    /// </summary>
    // fidelity: M13-003, M11-074
    public void ImportBlockWorldObstacles(BlockWorld world, uint? carriedObjectId, bool tightPadding, IEnumerable<uint>? ignore = null)
        => ImportBlockWorldObstaclesWithCarrying(world, () => LatticeCarryingState.FromRaw(carriedObjectId), tightPadding, ignore);

    public bool ImportBlockWorldObstaclesWithCarrying(BlockWorld world, Func<LatticeCarryingState> carrying, bool tightPadding, IEnumerable<uint>? ignore = null)
    {
        // 0x004FD5E2 obtains the current helper again, separately from the timestamp sample.
        if(world.Maps.Current is not {} map)
        {
            StackDiagnostics.Write("M1-034 M13-003/M13-030 skip absent current map dereference at 0x004FD50C; prior obstacle snapshot retained");
            return false;
        }
        var matches=new List<SourceMapData>();
        map.FindContentIf(data=>data.Type==MemoryMapContentType.ObstacleObservable?1:0,matches);
        var polygons=new List<IReadOnlyList<P2f>>();
        foreach(var data in matches)
        {
            if(data is ObservableMapData observable)polygons.Add(observable.Polygon.ToArray());
            else StackDiagnostics.Write("M1-034 M13-003/M11-074 skip forged type-3 polygon layout read at 0x004FDF64; other obstacles retained");
        }
        SurfaceBoundary=map.ReadC2SurfaceBoundary?.Invoke();
        _c2HardLog=map.C2HazardDecision;
        if (map.ReadC2Hazards is null)
        {
            if(!map.C2CliffEdges&&!map.C2EdgeWalls)return ImportObstaclePolygons(polygons,tightPadding,carrying);
            // C2:cliff-edge: remembered cliff cells are hard obstacles (Cozmo's stock import takes type 3 only).
            // C2:edge-walls: so are camera-seen edge cells, except those under his current footprint.
            float pad=tightPadding?TightObstaclePaddingMm:ObstaclePaddingMm;
            var cliffHard=new List<C2HardSource>();
            Vec2[]? under=null;
            if(map.C2EdgeWalls&&world.CurrentRobotPose?.Invoke() is {} robotPose)
            {
                using var rooted=robotPose.GetWithRespectToRoot();
                float a=(float)rooted.AngleAroundZ;
                under=RobotQuad(a,0f).Select(q=>new Vec2(rooted.Translation.X+q.X,rooted.Translation.Y+q.Y)).ToArray();
            }
            var allCells=map.Tree.CaptureCells(0,0,1e7).Cells;
            var wallCells=map.C2EdgeWalls?MemoryMap.C2EdgeWallCells(allCells):[];
            for(int ci=0;ci<allCells.Length;ci++)
            {
                var cell=allCells[ci];
                bool cliff=map.C2CliffEdges&&cell.Type==MemoryMapContentType.Cliff;
                bool edge=map.C2EdgeWalls&&wallCells.Contains(ci);
                if(!cliff&&!edge)continue;
                var b=cell.Bounds;
                var pts=new[]{new Vec2(b.MinX,b.MinY),new Vec2(b.MaxX,b.MinY),new Vec2(b.MaxX,b.MaxY),new Vec2(b.MinX,b.MaxY)};
                if(edge&&under is not null&&MemoryMap.PolygonsTouch(under,pts,EdgeWallFootprintMarginMm))continue;
                cliffHard.Add(new(cliff?"cliff-edge":"edge-wall",pts,PolygonF.RadialExpand(PolygonF.ConvexPolygon(pts.Select(p=>new P2f((float)p.X,(float)p.Y)).ToArray()),pad)));
            }
            var softOnly=polygons.Select(p=>PolygonF.RadialExpand(PolygonF.ConvexPolygon(p),pad)).ToList();
            return BuildObstacleBuckets(softOnly,tightPadding,carrying,ObstaclePenalty,append:false,hard:cliffHard);
        }
        // C2 adds remembered geometry to the native 0x004FDF18..0x004FDF8C
        // import. The planner expands each footprint by the same robot profile.
        float padding = tightPadding ? TightObstaclePaddingMm : ObstaclePaddingMm;
        var hard = new List<C2HardSource>();
        var visualEdges=new List<(P2f[] Shape,float Penalty)>();
        var soft = polygons.Select(p => PolygonF.RadialExpand(PolygonF.ConvexPolygon(p), padding)).ToList();
        var liveIds = matches.OfType<ObservableMapData>().Select(item => item.ObjectId).ToHashSet();
        foreach (var hazard in map.PlanningHazards())
        {
            if (hazard.CurrentPolygon is not { Length: >= 2 } points ||
                (hazard.ObjectId is { } id && (liveIds.Contains(id) || ignore?.Contains(id) == true))) continue;
            var outline = points.Select(p => new P2f((float)p.X, (float)p.Y)).ToArray();
            if (outline.Length == 2)
            {
                // Give a line segment a one-mm half-width for polygon expansion.
                var delta = points[1] - points[0];
                if (delta.Length < 0.001) continue;
                float nx = (float)(-delta.Y / delta.Length), ny = (float)(delta.X / delta.Length);
                var a = outline[0]; var b = outline[1];
                outline = [new(a.X+nx,a.Y+ny),new(b.X+nx,b.Y+ny),new(b.X-nx,b.Y-ny),new(a.X-nx,a.Y-ny)];
            }
            var expanded=PolygonF.RadialExpand(PolygonF.ConvexPolygon(outline),padding);
            if(C2RoomMap.IsVisualEdge(hazard.Type))
            {
                // C2-DESK-EDGE-4: camera-only edges are soft, not physical cliff evidence.
                float cost=C2RoomMap.VisualEdgePenalty(hazard.AgeMs);
                if(cost>0)visualEdges.Add((expanded,cost));
            }
            else if(hazard.Type==MemoryMapContentType.Cliff)hard.Add(new(hazard.Type.ToString(),points,expanded));
            else soft.Add(expanded);
        }
        foreach(var zone in map.ReadC2KeepOutZones?.Invoke()??[])
            {
            var points=zone.Polygon();
            hard.Add(new("keep-out",points,PolygonF.RadialExpand(PolygonF.ConvexPolygon(points.Select(p=>new P2f((float)p.X,(float)p.Y)).ToArray()),padding)));
        }
        if (!BuildObstacleBuckets(soft,tightPadding,carrying,ObstaclePenalty,append:false,hard:hard,visualEdges:visualEdges)) return false;
        if (hard.Count + soft.Count + visualEdges.Count > polygons.Count)
            map.C2HazardDecision?.Invoke($"planner imported {hard.Count} hard cliff/keep-out, {visualEdges.Count} soft visual edge and {soft.Count-polygons.Count} remembered obstacle footprints");
        return true;
    }

    /// <summary>
    /// <c>xythetaEnvironment::IsInCollision(State_c)</c> 0x008515F8: the heading wraps and rounds to a bucket (<see cref="EngineF.ThetaIndex"/>); hard collision only - a containing
    /// polygon whose penalty is at least 1000.0f (<c>vcmpe.f32</c>, <c>bge</c> at 0x008516D8/0x008516DC).
    /// </summary>
    // fidelity: M13-003
    public bool IsInCollision(float xMm, float yMm, float thetaRad)
    {
        if(SurfaceBoundary is {} surface && !surface.AllowsPose(new(xMm,yMm),thetaRad))return true;
        int idx = EngineF.ThetaIndex(thetaRad, Primitives.InverseAngleStep, Primitives.NumAngles);
        foreach (var (poly, penalty) in OrdinaryBucket(idx))
            if (poly.Contains(xMm, yMm) && penalty >= HardPenalty) return true;
        return false;
    }

    /// <summary><c>IsInCollision(State)</c> 0x008515BC: the cell coordinates to mm (<c>res * (float)x</c>), the heading from the table, then the same test.</summary>
    public bool IsInCollision(LatticeState s)
    {
        float x = Primitives.ResolutionMm * (float)s.X, y = Primitives.ResolutionMm * (float)s.Y;
        return IsInCollision(x, y, Primitives.Angles[s.Theta]);
    }

    /// <summary><c>xythetaEnvironment::IsInSoftCollision(State)</c> 0x00851708: any containing polygon in the state's heading bucket.</summary>
    // fidelity: M13-003
    public bool IsInSoftCollision(LatticeState s)
    {
        float x = Primitives.ResolutionMm * (float)s.X, y = Primitives.ResolutionMm * (float)s.Y;
        foreach (var (poly, _) in OrdinaryBucket(s.Theta)) if (poly.Contains(x, y)) return true;
        return false;
    }

    /// <summary><c>GetCollisionPenalty(State)</c> 0x008517B0: the first containing polygon's penalty, or 0.0f.</summary>
    // fidelity: M13-003
    public float PenaltyAt(LatticeState s)
    {
        float x = Primitives.ResolutionMm * (float)s.X, y = Primitives.ResolutionMm * (float)s.Y;
        foreach (var (poly, penalty) in _buckets[s.Theta]) if (poly.Contains(x, y)) return penalty;
        return 0f;
    }

    /// <summary>
    /// <c>SuccessorIterator::Next</c> 0x0085110C over a state: for each primitive of the state's heading in file order (the reflected set when <paramref name="reverse"/>), the successor
    /// state id, the action index, the total cost <c>soft + (startCost + primitive cost)</c> and the soft part. The collision test is the engine's: a non-turning primitive
    /// (<c>end theta == start theta</c> byte) tests every intermediate pose in the end heading's bucket; a turning one walks the poses last to first, each in its own heading's bucket; a containing
    /// polygon with penalty below 1000.0f adds <c>base + penalty * reciprocal</c> (base 0.0f forward, 1000.0f for a reverse action) and one at or above rejects the primitive. The position is the
    /// start state's, or the NEW state's in reverse mode (0x008511EE..0x00851214). The prepared union bounds gate
    /// the per-polygon walk at 0x00851216..0x00851286; Contains still tests each polygon's own AABB.
    /// </summary>
    // fidelity: M13-003
    public IEnumerable<LatticeSuccessor> Successors(LatticeState s, float startCost, bool reverse)
    {
        var set = reverse ? Primitives.Reflected : Primitives.ByAngle;
        float res = Primitives.ResolutionMm;
        float x0f = res * (float)s.X, y0f = res * (float)s.Y;
        foreach (var prim in set[s.Theta])
        {
            short nx = unchecked((short)(s.X + prim.EndX)), ny = unchecked((short)(s.Y + prim.EndY));
            float ox, oy;
            if (!reverse) { ox = x0f; oy = y0f; }
            else { ox = res * (float)nx; oy = res * (float)ny; }
            bool reverseAction = Primitives.Actions[prim.ActionIndex].Reverse;
            float baseCost = reverseAction ? HardPenalty : 0f;                          // the literal pair at 0x008515B0: 0.0f, 1000.0f
            float soft = 0f; bool hard = false;
            bool nonTurning = prim.EndTheta == prim.StartTheta;
            var inter = prim.Intermediate;
            if(SurfaceBoundary is {} surface && (!surface.AllowsPose(new(x0f,y0f),Primitives.Angles[s.Theta]) || !surface.AllowsPose(new(res*nx,res*ny),Primitives.Angles[prim.EndTheta]) || inter.Any(p=>!surface.AllowsPose(new(ox+p.X,oy+p.Y),p.Theta))))continue;
            var escape=StartingVisualEdges(prim.StartTheta,ox,oy);
            // 0x00851286 -> 0x008514DC yields the primitive with no soft penalty when the bounds miss.
            bool checkObstacles = !_boundsMatchBuckets || HasOverlappingObstacleBounds(prim.Bounds, ox, oy);
            if (checkObstacles && nonTurning)
            {
                foreach (var (poly, penalty) in OrdinaryBucket(prim.EndTheta))
                    for (int i = 0; i < inter.Count; i++)
                    {
                        if (!poly.Contains(ox + inter[i].X, oy + inter[i].Y)) continue;
                        if (penalty >= HardPenalty) { hard = true; goto done; }
                        soft = soft + (baseCost + penalty * inter[i].Reciprocal);
                    }
            }
            else if (checkObstacles)
            {
                for (int i = inter.Count - 1; i >= 0; i--)
                {
                    float px = ox + inter[i].X, py = oy + inter[i].Y;
                    foreach (var (poly, penalty) in OrdinaryBucket(inter[i].ThetaIndex))
                    {
                        if (!poly.Contains(px, py)) continue;
                        if (penalty >= HardPenalty) { hard = true; continue; }          // the hit flag is set and the walk goes on (0x0085149A, then 0x0085149E)
                        soft = soft + (baseCost + penalty * inter[i].Reciprocal);
                    }
                }
            }
            done:
            if (hard) continue;
            // C2 visual marks are a bounded preference, including on reverse
            // steps; waive only marks covering the primitive's start to escape.
            if(escape is not null && checkObstacles)for(int i=0;i<inter.Count;i++)
                soft+=VisualEdgeCost(inter[i].ThetaIndex,ox+inter[i].X,oy+inter[i].Y,escape)*inter[i].Reciprocal;
            float total = soft + (startCost + prim.Cost);                                // vadd.f32 s2 = start + cost; vadd.f32 s0 = soft + s2 (0x0085150A..0x0085151E)
            var next = new LatticeState(nx, ny, (byte)prim.EndTheta);
            yield return new LatticeSuccessor(next.Id, prim.ActionIndex, total, soft, prim);
        }
    }

    private bool HasOverlappingObstacleBounds(PlannerBounds bounds, float x, float y)
    {
        float minX = x + bounds.MinX, maxX = x + bounds.MaxX;
        float minY = y + bounds.MinY, maxY = y + bounds.MaxY;
        foreach (var obstacle in _obstacleBounds)
        {
            if (maxX < obstacle.MinX || minX > obstacle.MaxX || maxY < obstacle.MinY) continue;
            if (!(minY > obstacle.MaxY)) return true;
        }
        return false;
    }

    /// <summary>
    /// <c>RoundSafe(State_c, State&amp;)</c> 0x00855AF8: the heading's index, then of the (up to four) cells around the point that are not in collision, the one with the smallest squared distance
    /// (strictly, from 999999.875f, the squares formed in double). False when none is free.
    /// </summary>
    // fidelity: M13-018
    public bool RoundSafe(StateC c, out LatticeState state)
    {
        int theta = EngineF.ThetaIndex(c.Theta, Primitives.InverseAngleStep, Primitives.NumAngles);
        float res = Primitives.ResolutionMm, inv = Primitives.InverseResolution;
        float sx = c.X * inv, sy = inv * c.Y;
        int xf = (int)MathF.Floor(sx), xc = (int)MathF.Ceiling(sx), yf = (int)MathF.Floor(sy), yc = (int)MathF.Ceiling(sy);
        float bestD = EngineF.Bits(0x497423FE);
        short bx = 0, by = 0;
        for (int x = xf; x <= xc; x++)
            for (int y = yf; y <= yc; y++)
            {
                var cand = new LatticeState((short)x, (short)y, (byte)theta);
                if (IsInCollision(cand)) continue;
                float ddx = res * (float)(short)x - c.X, ddy = res * (float)(short)y - c.Y;
                float d2 = (float)((double)ddx * ddx + (double)ddy * ddy);
                if (bestD > d2) { bx = (short)x; by = (short)y; bestD = d2; }
            }
        state = new LatticeState(bx, by, (byte)theta);
        return (double)bestD < BitConverter.Int64BitsToDouble(0x412E847F9999999A);   // vcmpe.f64 with the literal at 0x00855CA8 (999999.8)
    }
}

/// <summary>A plan: the start state and the primitives taken from it (<c>Anki::Planning::xythetaPlan</c>).</summary>
public sealed record LatticePlan(LatticeState Start, IReadOnlyList<MotionPrimitive> Actions, float Cost, int Expansions)
{
    internal IReadOnlyList<float> Penalties {get;init;}=Array.Empty<float>();
    public IEnumerable<LatticeState> States()
    {
        var s = Start; yield return s;
        foreach (var a in Actions) { s = new LatticeState(unchecked((short)(s.X + a.EndX)), unchecked((short)(s.Y + a.EndY)), (byte)a.EndTheta); yield return s; }
    }
}

/// <summary>
/// The engine's <c>Anki::Planning::xythetaPlanner</c> / <c>xythetaPlannerImpl</c> in binary32, with the engine's open list and state table:
/// <c>ComputePath</c> 0x008586A0 (goal check on pop, <c>ExpandState</c>, the max-expansion bound), <c>ExpandState</c> 0x0085A34C, <c>InitializeHeuristic</c> 0x008598DC,
/// <c>ExpandCollisionStatesFromGoal</c> 0x00859BF0, <c>heur</c> 0x0085A780 and <c>heur_internal</c> 0x0085A7B8.
///
/// <b>The open list is the engine's multimap.</b> <c>OpenList</c> is a <c>std::multimap&lt;float, StateID&gt;</c> (0x0084E4DA..0x0084E67C): <c>insert</c> goes after every entry with an equal key, <c>pop</c>
/// takes the first, so equal <c>f</c> pops in insertion order; <c>remove</c> erases one entry. <see cref="OpenList"/> keeps that order.
///
/// <b>The heuristic shares one best-cost map with the goal expansion.</b> <c>ExpandCollisionStatesFromGoal</c> writes the planner's map (planner+0xAC) and <c>heur</c> reads it first; a state not in it
/// goes to <c>heur_internal</c>, whose value is NOT stored back: <c>min over goals of (float)(1/60.0 * (double)distance + (double)goalCost)</c> with the distance <c>GetDistanceBetween(State_c, State)</c>.
///
/// Native worker/reuse dispatch is owned by NativeLatticePlannerRuntime. ToPath remains an explicitly reported
/// candidate where native cached primitive paths and PathSegment helpers have not been built.
/// </summary>
// fidelity: M13-018
public class LatticePlanner
{
    /// <summary>
    /// 30,000,000 = 0x01C9C380: the maximum number of state expansions, the argument <c>DoPlanning</c>
    /// passes to <c>Replan</c> (0x005000F2/0x005000FA; <c>ComputePath</c> warns "exceeded max expansions
    /// of %u, stopping" at 0x00858A96 and returns 0).
    /// </summary>
    // fidelity: M13-018
    public const int MaxExpansions = 30_000_000;

    public LatticePlanner(LatticeEnvironment env)
    {
        Env = env;
        _lastImportedMapTimestamp = 0; // LatticePlannerImpl ctor 0x004FCCDE, r1=0 at 0x004FCCA6.
    }
    public LatticeEnvironment Env { get; }
    private uint _lastImportedMapTimestamp;
    private readonly object _obstacleImportGate = new();

    // fidelity: M13-030, M13-003 — 0x004FD4DA..0x004FD5CE. Cache belongs to the planner, not a map or import call.
    internal bool ImportBlockWorldObstacles(BlockWorld world, uint? carriedObjectId, bool tightPadding, IEnumerable<uint>? ignore = null)
        => ImportBlockWorldObstaclesWithCarrying(world, () => LatticeCarryingState.FromRaw(carriedObjectId), tightPadding, ignore);

    internal bool ImportBlockWorldObstaclesWithCarrying(BlockWorld world, Func<LatticeCarryingState> carrying, bool tightPadding, IEnumerable<uint>? ignore = null)
    {
        object gate = NativeRuntime?.ContextMutex ?? _obstacleImportGate;
        if (!Monitor.TryEnter(gate)) return false;
        try
        {
            if (world.Maps.Current is not {} map)
            {
                StackDiagnostics.Write("M1-034 M13-003/M13-030 skip absent current map dereference at 0x004FD50C; prior obstacle snapshot/cache retained");
                return false;
            }
            uint sampled = map.LastObservedTime;
            if (tightPadding && map.ReadC2Hazards is null && map.ReadC2SurfaceBoundary is null && !map.C2EdgeWalls && _lastImportedMapTimestamp >= sampled) return false; // unsigned, including backward clocks
            _lastImportedMapTimestamp = sampled; // 0x004FD5CE: before any obstacle rebuild
            return Env.ImportBlockWorldObstaclesWithCarrying(world, carrying, tightPadding, ignore);
        }
        finally { Monitor.Exit(gate); }
    }

    /// <summary>
    /// impl+0x108: the pre-plan wait in ms. The ctor 0x004FCCF6 sets 0 and
    /// <c>LatticePlanner::SetArtificialPlannerDelay_ms</c> 0x004FFFEC sets it (M13-018).
    /// </summary>
    // fidelity: M13-018
    public int ArtificialPlannerDelayMs { get; set; }

    /// <summary>impl+0xA1 (= planner context +0x99): the bool <c>StartPlanning</c> stores (0x004FEB7E): true = force a replan.</summary>
    // fidelity: M13-018
    public bool ReplanFlag { get; private set; }

    /// <summary>
    /// impl+0xF2: the run/continue flag, not an abort flag. 1 = keep planning (ctor 0x004FCCCA and
    /// <c>StartPlanning</c> 0x004FF310), 0 = stop (<c>StopPlanning</c> 0x004FD1C8). <c>DoPlanning</c> reads it
    /// during the sleep and passes it to <c>Replan</c>; <c>ComputePath</c> tests it before every pop (0x00858886..0x00858890) (M13-018).
    /// </summary>
    // fidelity: M13-018
    private volatile bool _runFlag=true;
    public bool RunFlag {get=>_runFlag;private set=>_runFlag=value;}
    internal int LastNumExpansions=>_expansions;
    internal int LastNumConsiderations=>_considerations;
    internal long LastPlanningElapsedMs;

    /// <summary><c>LatticePlannerImpl::StopPlanning</c> 0x004FD1BA: clear the run flag.</summary>
    // fidelity: M13-018
    internal NativeLatticePlannerRuntime? NativeRuntime;
    public void StopPlanning() => NativeRuntime?.StopPlanning();
    internal void SetRunFlag(bool value)=>RunFlag=value;
    internal void SetReplanFlag(bool value)=>ReplanFlag=value;

    /// <summary>The engine's <c>DoPlanning</c> result: 0 failure, 3 empty plan, 2 success.</summary>
    // fidelity: M13-018
    public enum PlanningResult { Failure = 0, EmptyPlan = 3, Success = 2 }

    /// <summary>Host outcome of the last PlanTo; production observes NativeRuntime's F8.</summary>
    // fidelity: M13-018
    public PlanningResult LastPlanningResult { get; private set; } = PlanningResult.Failure;

    /// <summary>
    /// <c>LatticePlannerImpl::StartPlanning</c> 0x004FEB44: store the bool at impl+0xA1, set the run flag to
    /// 1 (0x004FF310) and import the world's obstacles. <paramref name="forceReplan"/> true selects the
    /// 7.0/6.0 padding pair (bool 0 at 0x004FEEFE); false would first select 2.0/1.0 (bool 1 at 0x004FEC38)
    /// and then reuse a safe old plan through <c>FindClosestPlanSegmentToPose</c> 0x00856310 and
    /// <c>PlanIsSafe</c> 0x00850B78. The false branch is live through PathComponent restart.
    /// This method is the legacy obstacle-import tool surface; production dispatch uses NativeRuntime.
    /// </summary>
    // fidelity: M13-018
    public void StartPlanning(BlockWorld world, uint? carriedObjectId, bool forceReplan, IEnumerable<uint>? ignore = null)
    {
        ReplanFlag = forceReplan;
        RunFlag = true;
        ImportBlockWorldObstacles(world, carriedObjectId, tightPadding: !forceReplan, ignore);
    }

    /// <summary>
    /// <c>LatticePlannerImpl::DoPlanning</c> 0x00500090: sleep in <c>min(remaining, 10) ms</c> chunks up to
    /// <see cref="ArtificialPlannerDelayMs"/> (impl+0x108) checking the run flag each iteration, then plan.
    /// Host outcome classification only. Native callers observe F8; the native DoPlanning return register
    /// is clobbered by cleanup and is not a recovered return-value ABI.
    /// </summary>
    // fidelity: M13-018
    internal event Action? PlanningStarted;
    public PlanningResult DoPlanning(StateC start, IReadOnlyList<StateC> goals, out LatticePlan? plan)
        =>DoPlanningContext(start,goals.Select((g,i)=>(unchecked((byte)i),g)).ToArray(),out plan);

    // fidelity: M13-033 -- CM13-03 P3/P5: repeated validation consumes unchanged raw original-ID pairs.
    internal PlanningResult DoPlanningContext(StateC start,IReadOnlyList<(byte Id,StateC C)> goals,out LatticePlan? plan)
    {
        PlanningStarted?.Invoke();
        if (ArtificialPlannerDelayMs > 0)
        {
            int slept = 0;
            while (slept < ArtificialPlannerDelayMs)
            {
                if (!RunFlag) break;                                                     // 0x005000BE cbz r0, 0x005000EC: the sleep ends and Replan is still called
                int chunk = Math.Min(ArtificialPlannerDelayMs - slept, 10);
                Thread.Sleep(chunk);
                slept += chunk;
            }
        }
        long before=System.Diagnostics.Stopwatch.GetTimestamp();
        plan = ComputePathContext(start, goals,MaxExpansions);
        LastPlanningElapsedMs=(System.Diagnostics.Stopwatch.GetTimestamp()-before)*1000/System.Diagnostics.Stopwatch.Frequency;
        if (plan is null) return PlanningResult.Failure;
        if (plan.Actions.Count == 0) return PlanningResult.EmptyPlan;
        return PlanningResult.Success;
    }

    // ---------------------------------------------------------------------------------------------------- the open list and the state table

    /// <summary>The engine's <c>OpenList</c>: a multimap from <c>f</c> to state, FIFO among equal keys (<c>__emplace_multi</c> inserts at the upper bound).</summary>
    internal sealed class OpenList
    {
        private readonly SortedDictionary<float, LinkedList<uint>> _map = new();
        private readonly Dictionary<LinkedListNode<uint>, float> _keyOf = new();
        public int Count { get; private set; }
        public bool Empty => Count == 0;
        public LinkedListNode<uint> Insert(uint id, float f)
        {
            if (!_map.TryGetValue(f, out var list)) _map[f] = list = new LinkedList<uint>();
            var node = list.AddLast(id);
            _keyOf[node] = f; Count++;
            return node;
        }
        public float TopF() { foreach (var kv in _map) return kv.Key; return float.NaN; }
        public uint Pop()
        {
            foreach (var kv in _map)
            {
                var node = kv.Value.First!;
                Remove(node);
                return node.Value;
            }
            throw new InvalidOperationException("pop on an empty open list");
        }
        public void Remove(LinkedListNode<uint> node)
        {
            float f = _keyOf[node];
            var list = _map[f];
            list.Remove(node);
            if (list.Count == 0) _map.Remove(f);
            _keyOf.Remove(node); Count--;
        }
    }

    /// <summary>A <c>StateEntry</c> (the table value): the open-list handle (+0), the closed tag (+4, -1 while open, 0 once expanded), the parent (+8), the action (+0xC), the soft penalty (+0x10) and g (+0x14).</summary>
    private sealed class StateEntry
    {
        public LinkedListNode<uint>? OpenNode;
        public int ClosedTag = -1;
        public uint Parent;
        public MotionPrimitive? Prim;
        public float Penalty;
        public float G;
    }

    // ---------------------------------------------------------------------------------------------------- the search

    private Dictionary<uint, StateEntry> _table = new();
    private OpenList _open = new();
    /// <summary>The shared best-cost map (planner+0xAC) for tests.</summary>
    internal IReadOnlyDictionary<uint, float> HeuristicMapForTests => _heurMap;
    private readonly Dictionary<uint, float> _heurMap = new();           // planner+0xAC
    private readonly List<(byte Id, LatticeState State)> _goalStates = new();
    private readonly List<(byte Id, StateC C)> _goalC = new();
    private readonly List<(byte Id, float Cost)> _goalCosts = new();
    private int _expansions;
    private int _considerations;
    /// <summary>planner+0x74: the final cost of the last successful plan.</summary>
    public float LastFinalCost { get; private set; }
    /// <summary>planner+0x78: the goal id (the index in the goal list passed in) of the goal state the last plan reached.</summary>
    public int ChosenGoalId { get; private set; }

    /// <summary>
    /// <c>CheckContextStart</c> 0x008596B0: a start in hard collision fails (info log); otherwise the cell is the rounded x and y (<c>roundf(x * invRes)</c>) with the heading index, and a
    /// rounded cell that is in collision goes to <see cref="LatticeEnvironment.RoundSafe"/>, which must find a free neighbour.
    /// </summary>
    // fidelity: M13-018
    public bool CheckContextStart(StateC start, out LatticeState state)
    {
        state = default;
        if (Env.IsInCollision(start.X, start.Y, start.Theta)){Env.LogC2HardCollision("start",start);return false;}
        var set = Env.Primitives;
        float inv = set.InverseResolution;
        float xr = MathF.Round(start.X * inv, MidpointRounding.AwayFromZero);
        float yr = MathF.Round(inv * start.Y, MidpointRounding.AwayFromZero);
        var rounded = new LatticeState((short)(int)xr, (short)(int)yr, (byte)EngineF.ThetaIndex(start.Theta, set.InverseAngleStep, set.NumAngles));
        if (Env.IsInCollision(rounded)) { if (!Env.RoundSafe(start, out rounded)) return false; }
        state = rounded;
        return true;
    }

    /// <summary>
    /// <c>CheckContextGoals</c> 0x008591B0 (with <c>CheckGoal</c> 0x00858F90 inlined): goals in hard collision are dropped first; each remaining goal is rounded like the start (<c>RoundSafe</c> when the
    /// rounded cell is in collision, dropped when that fails) and kept as (id, StateID) and (id, State_c of the rounded cell). Returns whether any goal is left.
    /// </summary>
    // fidelity: M13-018
    public bool CheckContextGoals(IReadOnlyList<StateC> goals, List<(byte Id, LatticeState State)> outStates, List<(byte Id, StateC C)> outC)
        =>CheckContextGoalsWithIds(goals.Select((g,i)=>(unchecked((byte)i),g)).ToArray(),outStates,outC);

    // fidelity: M13-033 -- 0x00858470..8A discards these rounded outputs at initial admission.
    internal bool GoalIsValid(StateC goal)=>TryCheckGoal(goal,out _);
    private bool TryCheckGoal(StateC g,out LatticeState rounded)
    {
        rounded=default;
        if(Env.IsInCollision(g.X,g.Y,g.Theta)){Env.LogC2HardCollision("goal",g);return false;}
        var set=Env.Primitives;float inv=set.InverseResolution;
        float xr=MathF.Round(g.X*inv,MidpointRounding.AwayFromZero);
        float yr=MathF.Round(inv*g.Y,MidpointRounding.AwayFromZero);
        rounded=new LatticeState((short)(int)xr,(short)(int)yr,(byte)EngineF.ThetaIndex(g.Theta,set.InverseAngleStep,set.NumAngles));
        if(Env.IsInCollision(rounded) && !Env.RoundSafe(g,out rounded))return false;
        return true;
    }
    // fidelity: M13-033 -- 0x008591CE..0x00859488 retains IDs while creating temporary rounded outputs.
    internal bool CheckContextGoalsWithIds(IReadOnlyList<(byte Id,StateC C)> goals,
        List<(byte Id,LatticeState State)> outStates,List<(byte Id,StateC C)> outC)
    {
        var set=Env.Primitives;
        foreach(var g in goals)
        {
            if(!TryCheckGoal(g.C,out var rounded))continue;
            outStates.Add((g.Id,rounded));
            outC.Add((g.Id,new StateC(set.ResolutionMm*(float)rounded.X,set.ResolutionMm*(float)rounded.Y,set.Angles[rounded.Theta])));
        }
        return outStates.Count>0;
    }

    /// <summary>
    /// <c>InitializeHeuristic</c> 0x008598DC: the best-cost map is cleared; the goals are visited LAST TO FIRST; a goal not in soft collision costs 0.0f, otherwise <see cref="ExpandCollisionStatesFromGoal"/>
    /// and a cost above 1000.0f removes the goal by swapping it with the last one and popping (goals, goal states and costs alike). True when a goal is left.
    /// </summary>
    // fidelity: M13-018
    private bool InitializeHeuristic()
    {
        _heurMap.Clear();
        _goalCosts.Clear();
        foreach (var g in _goalStates) _goalCosts.Add((g.Id, 0f));
        for (int i = _goalStates.Count - 1; i >= 0; i--)
        {
            float cost;
            if (Env.IsInSoftCollision(_goalStates[i].State))
            {
                cost = ExpandCollisionStatesFromGoal(_goalStates[i].State.Id);
                if (cost > LatticeEnvironment.HardPenalty)
                {
                    int last = _goalStates.Count - 1;
                    (_goalStates[i], _goalStates[last]) = (_goalStates[last], _goalStates[i]);
                    (_goalC[i], _goalC[last]) = (_goalC[last], _goalC[i]);
                    (_goalCosts[i], _goalCosts[last]) = (_goalCosts[last], _goalCosts[i]);
                    _goalStates.RemoveAt(last); _goalC.RemoveAt(last); _goalCosts.RemoveAt(last);
                    continue;
                }
            }
            else cost = 0f;
            _goalCosts[i] = (_goalCosts[i].Id, cost);
        }
        return _goalStates.Count > 0;
    }

    /// <summary>
    /// <c>ExpandCollisionStatesFromGoal(goal)</c> 0x00859BF0: a Dijkstra from the goal over the REFLECTED primitives with its own open list and closed set. The goal's cost is 0 in the shared
    /// best-cost map; each popped state is looked at: not in soft collision returns its <c>f</c>; otherwise the map keeps the smaller of its value and <c>f</c> (a new key takes <c>f</c>), the state is
    /// closed, and every successor (<c>startCost = f</c>, reverse mode) not already closed is inserted with its total cost. An empty open list or a cleared run flag returns 0.0f; after the 1000-expansion
    /// bound (<c>cmp r6,#0x3E8</c>, 0x00859ECC) it warns and returns the last popped <c>f</c>.
    /// </summary>
    // fidelity: M13-018
    private float ExpandCollisionStatesFromGoal(uint goalId)
    {
        _heurMap[goalId] = 0f;
        var closed = new HashSet<uint>();
        var open = new OpenList();
        open.Insert(goalId, 0f);
        uint expansions = 0;
        float f = 0f;
        while (true)
        {
            if (open.Empty) return 0f;                                                  // 0x00859F0C..0x00859F4A
            if (!RunFlag) return 0f;                                                    // 0x00859C5E..0x00859C68
            f = open.TopF();
            uint s = open.Pop();
            var st = LatticeState.FromId(s);
            if (!Env.IsInSoftCollision(st)) return f;                                   // 0x00859F50
            if (_heurMap.TryGetValue(s, out var old)) { if (f < old) _heurMap[s] = f; } else _heurMap[s] = f;
            closed.Add(s);
            foreach (var succ in Env.Successors(st, f, reverse: true))
                if (!closed.Contains(succ.NextId)) open.Insert(succ.NextId, succ.Cost);
            expansions++;
            if (expansions > 1000) { Env.RaiseLog("exceeded max allowed expansions of 1000"); return f; }
        }
    }

    /// <summary><c>heur(StateID)</c> 0x0085A780: the best-cost map's value when present, else <see cref="HeurInternal"/> (not stored).</summary>
    private float Heur(uint id) => _heurMap.TryGetValue(id, out var v) ? v : HeurInternal(id);

    /// <summary>
    /// <c>heur_internal</c> 0x0085A7B8: over the goals in order, <c>(float)(env+0x78 * (double)GetDistanceBetween(goal State_c, state) + (double)goalCost)</c>, keeping the
    /// smallest (starting at FLT_MAX); no goals gives FLT_MAX.
    /// </summary>
    private float HeurInternal(uint id)
    {
        var st = LatticeState.FromId(id);
        float res = Env.Primitives.ResolutionMm;
        float best = float.MaxValue;
        for (int i = 0; i < _goalC.Count; i++)
        {
            float dy = res * (float)st.Y - _goalC[i].C.Y;                                // GetDistanceBetween(State_c, State) 0x00850DCC
            float dx = res * (float)st.X - _goalC[i].C.X;
            float dist = EngineF.SqrtOfDoubleSquares(dx, dy);
            float h = (float)(MotionPrimitiveSet.InverseMaxVelocity * (double)dist + (double)_goalCosts[i].Cost);
            if (best > h) best = h;
        }
        return best;
    }

    /// <summary>
    /// <c>ExpandState(StateID)</c> 0x0085A34C: the state's entry must not be closed (0x0085A366..0x0085A370); every successor of it (<c>startCost = g</c>) is considered in primitive order: an existing
    /// open entry with a strictly larger g is replaced (removed from the open list and re-inserted with <c>g' + heur</c>, parent, action and g updated (the penalty stays as first stored), the tag back to -1), a new one is
    /// inserted with <c>g' + heur</c>; a closed entry is left alone; at the end the entry is closed.
    /// </summary>
    // fidelity: M13-018
    private void ExpandState(uint id)
    {
        var entry = _table[id];
        if (entry.ClosedTag == 0) return;                                                // "ExpandState: expanding a closed state" (0x0085A370..0x0085A3C0)
        float g = entry.G;
        foreach (var succ in Env.Successors(LatticeState.FromId(id), g, reverse: false))
        {
            _considerations++;
            float g2 = succ.Cost;
            if (_table.TryGetValue(succ.NextId, out var ex))
            {
                if (ex.ClosedTag == 0) continue;
                if (g2 < ex.G)
                {
                    float h = Heur(succ.NextId);
                    _open.Remove(ex.OpenNode!);
                    ex.OpenNode = _open.Insert(succ.NextId, g2 + h);
                    ex.ClosedTag = -1; ex.Parent = id; ex.Prim = succ.Prim; ex.G = g2;
                }
            }
            else
            {
                float h = Heur(succ.NextId);
                var node = _open.Insert(succ.NextId, g2 + h);
                _table[succ.NextId] = new StateEntry { OpenNode = node, ClosedTag = -1, Parent = id, Prim = succ.Prim, Penalty = succ.SoftPenalty, G = g2 };
            }
        }
        entry.ClosedTag = 0;                                                             // 0x0085A53E..0x0085A544: [entry+4] = [planner+0x8C] = 0
    }

    /// <summary>
    /// <c>xythetaPlannerImpl::ComputePath(maxExpansions, abortFlag)</c> 0x008586A0 for one planning call (the previous-plan reuse is not built, see the class). The goals are validated
    /// (<see cref="CheckContextGoals"/>), the start rounded (<see cref="CheckContextStart"/>), the tables reset, the heuristic initialised, the start inserted at f = 0.0f, and then states are popped:
    /// the run flag is tested first, a popped goal state ends the search and builds the plan (at most 1000 steps), otherwise it is expanded and the expansion count compared with the maximum
    /// (unsigned greater-than fails). An empty open list fails.
    /// </summary>
    // fidelity: M13-018
    /// <summary>The goal-id hash (planner+0x10) of the last <see cref="ComputePath"/>, as built before the heuristic pruned any goal.</summary>
    internal IReadOnlyDictionary<uint, byte> GoalIdMapForTests { get; private set; } = new Dictionary<uint, byte>();

    public LatticePlan? ComputePath(StateC start, IReadOnlyList<StateC> goals, int maxExpansions = MaxExpansions)
        =>ComputePathContext(start,goals.Select((g,i)=>(unchecked((byte)i),g)).ToArray(),maxExpansions);

    // fidelity: M13-033 -- worker search revalidates numeric context, never caller Pose3d wrappers.
    internal LatticePlan? ComputePathContext(StateC start,IReadOnlyList<(byte Id,StateC C)> goals,int maxExpansions)
    {
        _goalStates.Clear(); _goalC.Clear();
        if (!CheckContextGoalsWithIds(goals, _goalStates, _goalC)) return null;
        if (!CheckContextStart(start, out var startState)) return null;
        _table = new(); _open = new(); _expansions = 0; _considerations = 0;
        // the goal-id hash (planner+0x10) is filled from the CheckContextGoals output (0x00858760..0x00858780) BEFORE InitializeHeuristic, which prunes only planner+4, +0x24 and +0xA0
        // (0x008598DC..0x00859AB6) and never touches it: a goal that was pruned (cost > 1000) still ends the search when it is popped
        var goalMap = new Dictionary<uint, byte>();
        foreach (var g in _goalStates) goalMap[g.State.Id] = g.Id;
        GoalIdMapForTests = goalMap;
        if (!InitializeHeuristic()) return null;
        uint startId = startState.Id;
        var startNode = _open.Insert(startId, 0f);
        _table[startId] = new StateEntry { OpenNode = startNode, ClosedTag = -1, Parent = startId, G = 0f };
        while (!_open.Empty)
        {
            if (!RunFlag) return null;                                                   // 0x00858886..0x00858890
            uint s = _open.Pop();
            if (goalMap.ContainsKey(s))
            {
                LastFinalCost = _table[s].G;
                ChosenGoalId = goalMap[s];                                              // 0x008589E2..0x008589E4: the goal id byte is stored at +0x78
                return BuildPlan(startState, s);
            }
            ExpandState(s);
            _expansions++;
            if ((uint)_expansions > (uint)maxExpansions) return null;                    // 0x008588C6..0x008588CA: "exceeded max expansions"
        }
        return null;
    }

    /// <summary>
    /// <c>BuildPlan</c> 0x0085A5D8: from the goal state back through the parents to the start (a bounded loop of 1000 steps, 0x0085A610..0x0085A616), then reversed. This stack keeps the primitive
    /// itself where the engine keeps its action index and penalty.
    /// </summary>
    private LatticePlan? BuildPlan(LatticeState start, uint goalId)
    {
        var steps = new List<MotionPrimitive>();
        var penalties=new List<float>();
        uint s = goalId;
        int n = 0;
        while (s != start.Id)
        {
            var e = _table[s];
            steps.Add(e.Prim!);
            penalties.Add(e.Penalty);
            s = e.Parent;
            n++;
            if (n >= 1000)                                                              // 0x0085A616 cmp r5,#0x3e8; blo loops: the 1000th step falls to the error
            {
                Env.RaiseLog("BuildPlan: the plan has more than 1000 steps");           // 0x0085A634 sErrorF, then the plan built so far is reversed and kept (0x0085A672..)
                break;
            }
        }
        steps.Reverse();
        penalties.Reverse();
        return new LatticePlan(start, steps, LastFinalCost, _expansions){Penalties=penalties};
    }

    /// <summary>The planner entry from poses: <c>LatticePlannerImpl</c> turns a <c>Pose3d</c> into a <c>State_c</c> (x, y, <c>GetAngleAroundZaxis</c>) as binary32 (0x004FEB84..0x004FEBA6).</summary>
    public static StateC ToStateC(Pose3d pose) => new((float)pose.Translation.X, (float)pose.Translation.Y, (float)pose.AngleAroundZ);

    /// <summary>
    /// TOOL/TEST-ONLY stand-in, NOT the engine's path builder and never on a production drive. Production paths come from
    /// <c>NativeLatticePlannerRuntime.GetCompletePath</c> (the engine's <c>LatticePlannerImpl::GetCompletePath</c> 0x004FFB64: status gate on +0xF8,
    /// goal byte +0x100 at 0x004FFB8C, FindClosest, AppendToPath, trailing point-turn pop and final angle correction, ApplyMotionProfile), reached through
    /// NativePathComponent → <c>NativePlannerSet.Read</c>; ManipulationSystem.LoadPlanner/LoadNativePlanner always wrap the backend in that runtime.
    /// The only callers of this method are <see cref="PlanTo"/>, the conformance ManipTool and unit tests (PLANNER-GEOMETRY-GAPS-1, 2026-11-25).
    /// What it does: the plan as robot path segments. Straight primitives in a row merge into one line; an in-place turn is a
    /// point turn to the new lattice heading; a turning primitive is its own <c>straight_length_mm</c> followed by its own <c>arc</c>, both of which <c>cozmo_mprim.json</c> states outright. A final
    /// point turn to the goal's exact heading is appended when the lattice heading differs from it. The segment values are binary32 (the engine's <c>PathSegment</c> words); how the engine
    /// builds them (the primitive's own <c>Path</c> with its speeds, <c>AppendToPath</c>) is not transliterated here.
    /// </summary>
    public IReadOnlyList<PathSegment> ToPath(LatticePlan plan, Pose3d? exactGoal, PathMotionProfile profile)
    {
        var p = profile;
        var path = new List<PathSegment>();
        float res = Env.Primitives.ResolutionMm;
        var states = plan.States().ToList();
        int i = 0;
        while (i < plan.Actions.Count)
        {
            var a = plan.Actions[i]; var s0 = states[i];
            var action = Env.Primitives.Actions[a.ActionIndex];
            bool straight = a.EndTheta == a.StartTheta && (a.EndX != 0 || a.EndY != 0);
            if (straight)
            {
                int j = i;
                while (j + 1 < plan.Actions.Count)
                {
                    var b = plan.Actions[j + 1]; var bAct = Env.Primitives.Actions[b.ActionIndex];
                    if (b.EndTheta == b.StartTheta && (b.EndX != 0 || b.EndY != 0) && bAct.Reverse == action.Reverse) j++; else break;
                }
                var s1 = states[j + 1];
                float speed = action.Reverse ? -p.SpeedMmps : p.SpeedMmps; // Native ApplyMotionProfile uses profile+0 with source direction.
                path.Add(new PathSegment.Line(res * (float)s0.X, res * (float)s0.Y, res * (float)s1.X, res * (float)s1.Y, speed, p.AccelMmps2, p.DecelMmps2));
                i = j + 1;
                continue;
            }
            if (a.EndX == 0 && a.EndY == 0)
            {
                int j = i;
                while (j + 1 < plan.Actions.Count && plan.Actions[j + 1].EndX == 0 && plan.Actions[j + 1].EndY == 0) j++;
                var s1 = states[j + 1];
                path.Add(new PathSegment.PointTurn(res * (float)s0.X, res * (float)s0.Y, Env.Primitives.Angles[s1.Theta], StraightLinePlanner.PointTurnToleranceRad,
                                                   p.PointTurnSpeedRadPerSec, p.PointTurnAccelRadPerSec2, p.PointTurnDecelRadPerSec2, true));
                i = j + 1;
                continue;
            }
            float th0 = Env.Primitives.Angles[a.StartTheta];
            float x0 = res * (float)s0.X, y0 = res * (float)s0.Y;
            float line = a.StraightLengthMm;
            float xl = x0 + MathF.Cos(th0) * line, yl = y0 + MathF.Sin(th0) * line;
            if (MathF.Abs(line) > 0.5f) path.Add(new PathSegment.Line(x0, y0, xl, yl, p.SpeedMmps, p.AccelMmps2, p.DecelMmps2));
            if (a.Arc is { } arc)
                path.Add(new PathSegment.Arc(x0 + arc.CenterX, y0 + arc.CenterY, arc.Radius, arc.StartRad, arc.SweepRad, p.SpeedMmps, p.AccelMmps2, p.DecelMmps2));
            i++;
        }
        if (exactGoal is { } goal)
        {
            var end = states[^1];
            float latticeHeading = Env.Primitives.Angles[end.Theta];
            float goalHeading = (float)goal.AngleAroundZ;
            if (MathF.Abs(EngineF.RadiansMinus(goalHeading, latticeHeading)) > StraightLinePlanner.PointTurnToleranceRad)
                path.Add(new PathSegment.PointTurn(res * (float)end.X, res * (float)end.Y, goalHeading, StraightLinePlanner.PointTurnToleranceRad,
                                                   p.PointTurnSpeedRadPerSec, p.PointTurnAccelRadPerSec2, p.PointTurnDecelRadPerSec2, true));
        }
        return path;
    }

    /// <summary>
    /// Tool/test entry (not a production drive; see <see cref="ToPath"/>): plans from a pose to one of several goal poses; null when no plan is found or the goals are all in
    /// collision. <c>virtual</c> so a caller can substitute the planner; the no-path branch is
    /// <c>DoPlanning</c>'s: Replan == 0 returns 0 (0x00500202) and no path is sent.
    /// </summary>
    // fidelity: M13-005, M13-018
    public virtual (LatticePlan Plan, IReadOnlyList<PathSegment> Path, Pose3d Goal)? PlanTo(Pose3d start, IReadOnlyList<Pose3d> goals, PathMotionProfile profile)
    {
        var goalCs = goals.Select(ToStateC).ToList();
        LastPlanningResult = DoPlanning(ToStateC(start), goalCs, out var plan);
        if (plan is null) return null;
        int gi = ChosenGoalId;
        var goal = goals[gi];
        return (plan, ToPath(plan, goal, profile), goal);
    }
}
