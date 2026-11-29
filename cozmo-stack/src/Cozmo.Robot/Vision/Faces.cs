using Cozmo.Protocol;

namespace Cozmo.Robot.Vision;

/// <summary><c>Anki::Vision::FacialExpression</c> (UNITY, <c>Anki.Vision/FacialExpression.cs</c>).</summary>
public enum FacialExpression : sbyte { Unknown = -1, Neutral = 0, Happiness = 1, Surprise = 2, Anger = 3, Sadness = 4 }

/// <summary><c>Anki::Vision::PetType</c> (UNITY).</summary>
public enum PetType : byte { Unknown = 0, Cat = 1, Dog = 2 }

/// <summary>An axis-aligned image rectangle in pixels (<c>Anki::Rectangle&lt;float&gt;</c>).</summary>
public readonly record struct FaceRect(double X, double Y, double Width, double Height)
{
    public Vec2 Center => new(X + Width / 2, Y + Height / 2);
    /// <summary><c>Rectangle::ComputeOverlapScore</c>: intersection over union.</summary>
    public double OverlapScore(FaceRect o)
    {
        double x0 = Math.Max(X, o.X), y0 = Math.Max(Y, o.Y), x1 = Math.Min(X + Width, o.X + o.Width), y1 = Math.Min(Y + Height, o.Y + o.Height);
        double inter = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0);
        double union = Width * Height + o.Width * o.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }
}

/// <summary>
/// One face as a detector reports it for one image: the tracker's id (the engine's OKAO tracking id, or a
/// recognised face id), the face rectangle, the eye centres when the part detector found them, the
/// expression scores (<c>TrackedFace::SetExpressionValue</c>, one per <see cref="FacialExpression"/>), and the
/// name when the recogniser knows one.
/// </summary>
public sealed record DetectedFace(int Id, FaceRect Rect, Vec2? LeftEye = null, Vec2? RightEye = null, IReadOnlyList<byte>? ExpressionValues = null, string? Name = null, int Score = 0, double? RollRad = null)
{
    public int? NativeFaceDirectionThirdDegrees { get; init; }
    internal bool NativeSquareConversionFailed { get; init; }
    internal bool? NativeTrackerFlagChanged { get; init; }
    internal int NativeEnrollmentCount { get; init; }
    internal NativeFaceFeatures? NativeFeatures { get; init; }
    internal NativeFaceAttributes? NativeAttributes { get; init; }
    internal bool? NativeFacingCamera { get; init; }
    internal byte[]? NativeNameBytes { get; init; }
    // Explicit supplied native new-entry rotation predicate. Null means that input is unavailable.
    internal bool? NativeNewEntryRotatingTooFast { get; init; }
}

/// <summary>
/// The seam where the engine calls Omron's OKAO Vision library. <c>FaceTracker::Impl::Update</c>
/// (0x0086D6xx) runs <c>OKAO_DT_Detect_GRAY</c>, <c>OKAO_DT_GetResultCount</c>, <c>OKAO_DT_GetRawResultInfo</c>,
/// <c>OKAO_CO_ConvertCenterToSquare</c>, then per face <c>DetectFaceParts</c>, <c>EstimateExpression</c>,
/// <c>DetectSmile</c>, <c>DetectGazeAndBlink</c>, <c>IsEnrollable</c> and hands enrollable faces to
/// <c>FaceRecognizer::SetNextFaceToRecognize</c>. Everything from the image to the face rectangles, parts,
/// expressions and identities is inside that library (177 <c>OKAO_*</c> exports). The stock implementation
/// runs the user's shipped library under the emulator. Stock recognition uses the same guest owner;
/// optional expression, smile, gaze and blink paths remain open.
/// </summary>
public interface IFaceDetector
{
    bool IsAvailable { get; }
    string Description { get; }
    IReadOnlyList<DetectedFace> Detect(GrayImage image, uint timestamp);
}

/// <summary>The stock detector runs the shipped OKAO code in the embedded ARM machine.</summary>
public sealed class OkaoFaceDetector : IFaceDetector, IDisposable
{
    public const int OkaoExportCount = 177;
    private readonly object _gate = new();
    private readonly string? _libDir;
    private readonly bool _librariesPresent;
    private Emulation.OkaoFaceDetection? _detector;
    private bool _faulted, _disposed, _retiring;
    // 0 is the legacy lazy facade; 1 is initialized, 2 is a defined native failure,
    // 3 is an unavailable/faulted host guest.
    private int _stockStatus;
    private string[] _cleanupFailures=Array.Empty<string>();
    internal string[] TakeCleanupFailures(){lock(_gate){var failures=_cleanupFailures;_cleanupFailures=Array.Empty<string>();return failures;}}
    internal int StockStatus => Volatile.Read(ref _stockStatus);
    internal void SetStockStatus(int status)=>Volatile.Write(ref _stockStatus,status);
    internal void CreateStagedStock(Func<string,uint?>? createOverride)
    {
        lock(_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            string path=_libDir ?? throw new FileNotFoundException("M14-010 shipped OKAO libraries unavailable");
            _detector=new Emulation.OkaoFaceDetection(path,0,true);
            _detector.StockCreateOverrideForTest=createOverride;
        }
    }
    private Task<Emulation.OkaoFaceDetection.RecognitionExtraction>? _recognitionWorker;
    private Emulation.OkaoFaceDetection? _recognitionExtractor;
    private int _pendingTrack;
    private uint _pendingImageTimestamp;
    // Observes the queued input consumed by GetRecognitionData, not the later
    // tracker prediction on which its identity happens to become visible.
    internal Action<uint,int>? RecognitionFeatureConsumedForTest;
    private bool _pendingRegistrationAllowed;
    internal bool RecognitionWorkCompleted { get { lock (_gate) return _recognitionWorker is { IsCompleted: true }; } }
    internal Action<string>? Diagnostic { get; set; }
    internal Action<string,string>? SourceWarning { get; set; }
    public OkaoFaceDetector()
    {
        _libDir = Emulation.ShippedLibraries.FindLibDir();
        _librariesPresent = _libDir is not null && File.Exists(Path.Combine(_libDir, "libcozmoEngine.so"));
    }
    public bool IsAvailable { get { lock (_gate) return !_disposed && !_retiring && !_faulted && _librariesPresent && _stockStatus is not (2 or 3); } }
    public string Description => "Shipped Omron OKAO face detector on the embedded ARM emulator";
    internal T UseSession<T>(Func<Emulation.OkaoFaceDetection, T> operation)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stockStatus is 2 or 3) throw new InvalidOperationException("Stock face initialization did not succeed");
            if (_faulted) throw new InvalidOperationException("OKAO face detector is faulted");
            try
            {
                string path = _libDir ?? throw new FileNotFoundException("M14-010 shipped OKAO libraries unavailable");
                _detector ??= new Emulation.OkaoFaceDetection(path);
                return operation(_detector);
            }
            catch (Emulation.FaceGuestFailure) { throw; }
            catch { _faulted = true; throw; }
        }
    }
    public IReadOnlyList<DetectedFace> Detect(GrayImage image, uint timestamp)
        => Detect(image, timestamp, false);
    internal IReadOnlyList<DetectedFace> Detect(GrayImage image, uint timestamp, bool resetTracking)
        => DetectCore(image, timestamp, resetTracking, null, null, 0);

    internal IReadOnlyList<DetectedFace> Detect(GrayImage image, uint timestamp, bool resetTracking, int attributeMask)
        => DetectCore(image, timestamp, resetTracking, null, null, attributeMask);

    internal (IReadOnlyList<DetectedFace> Faces, IReadOnlyList<(int OldId, int NewId, string? Name)> Changes) DetectRecognized(
        GrayImage image, uint timestamp, bool resetTracking, FaceRecognizer recognizer, int attributeMask = 0)
    {
        var changes = new List<(int, int, string?)>();
        var faces = recognizer.WithStockFrame(() => DetectCore(image, timestamp, resetTracking, recognizer, changes, attributeMask));
        return (faces, changes);
    }

    private IReadOnlyList<DetectedFace> DetectCore(GrayImage image, uint timestamp, bool resetTracking,
        FaceRecognizer? recognizer, List<(int OldId, int NewId, string? Name)>? changes, int attributeMask)
    {
        var diagnostics = new List<string>();
        (string Key,string Text)? warning = null;
        IReadOnlyList<DetectedFace> faces;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stockStatus is 2 or 3) throw new InvalidOperationException("Stock face initialization did not succeed");
            if (_retiring) throw new InvalidOperationException("OKAO face detector is retiring");
            if (_faulted) throw new InvalidOperationException("OKAO face detector is faulted");
            try
            {
                string path = _libDir ?? throw new FileNotFoundException("M14-010 shipped OKAO libraries unavailable");
                if (_detector is null)
                {
                    try { _detector = new Emulation.OkaoFaceDetection(path); }
                    catch { _faulted = true; throw; }
                }
                _detector.Diagnostic = diagnostics.Add;
                _detector.SourceWarning = (key,text) => warning = (key,text);
                if (resetTracking)
                {
                    _detector.ResetTracking();
                    if (recognizer is not null) { recognizer.ClearStockTracking(); _pendingTrack = 0; }
                }
                if (recognizer is null) faces = _detector.DetectTracked(image.Pixels, image.Width, image.Height,attributeMask:attributeMask);
                else
                {
                    var machine = _detector;
                    DetectedFace Project(int[] raw, DetectedFace face, bool enrollable, bool excluded)
                    {
                        int track = raw[2];
                        if (_recognitionWorker is { IsCompleted: true } failed && failed.GetAwaiter().GetResult() is { Result: not 0 } failure)
                        {
                            // ExtractFeatures 0x008650BE..0x008650CC publishes idle on failure.
                            diagnostics.Add($"FaceRecognizer.ExtractFeatures.FaceLibFailure: Going back to Idle state. FaceLib Result={failure.Result}");
                            _recognitionWorker = null;
                        }
                        // 0x865A1C: attempt admission before consuming the prior completed slot.
                        if (!excluded && raw[12] == 0 && face.LeftEye is not null && face.RightEye is not null &&
                            _recognitionWorker is null && (enrollable || recognizer.StockFaceCount != 0))
                        {
                            var frame = machine.FrCaptureCurrentImage();
                            _pendingTrack = track;
                            _pendingImageTimestamp = timestamp;
                            _pendingRegistrationAllowed = enrollable;
                            // FaceRecognizer::Run (0x00862D70) extracts from the
                            // held image while the vision thread advances DT/PT.
                            _recognitionWorker = Task.Run(() =>
                            {
                                try
                                {
                                    _recognitionExtractor ??= Emulation.OkaoFaceDetection.CreateRecognitionExtractor(path);
                                    return _recognitionExtractor.FrExtractFrame(frame);
                                }
                                catch
                                {
                                    lock (_gate) _faulted = true;
                                    throw;
                                }
                            });
                        }
                        if (_recognitionWorker is { IsCompleted: true } worker)
                        {
                            var result = worker.GetAwaiter().GetResult();
                            if (result.Feature is { } feature && _pendingTrack != 0)
                            {
                                recognizer.ConsumeStockFeature(machine.FrImportFeature(feature), _pendingTrack, _pendingRegistrationAllowed);
                                RecognitionFeatureConsumedForTest?.Invoke(_pendingImageTimestamp,_pendingTrack);
                            }
                            _recognitionWorker = null;
                        }
                        var identity = recognizer.LookupStockTrack(track);
                        AppendStockFaceIdChanges(changes!, identity.Id, identity.Name, identity.PreviousId, identity.CurrentTrack, identity.PreviousTrack);
                        return identity.Id == 0 ? face : face with { Id = identity.Id, Name = identity.Name, NativeEnrollmentCount = identity.EnrollmentCount, NativeNameBytes = identity.NameBytes };
                    }
                    faces = machine.DetectTracked(image.Pixels, image.Width, image.Height, Project, recognizer.HasStockTrack, recognizer.EnrollmentTrack,attributeMask);
                }
            }
            catch { _faulted = true; throw; }
        }
        foreach (string message in diagnostics) Diagnostic?.Invoke(message);
        if (warning is { } native) SourceWarning?.Invoke(native.Key,native.Text);
        return faces;
    }
    internal static void AppendStockFaceIdChanges(List<(int OldId, int NewId, string? Name)> changes,
        int id, string? name, int? previousId, int currentTrack, int previousTrack)
    {
        if (previousId is { } old) changes.Add((old, id, name));
        if (id == 0 || currentTrack == previousTrack) return;
        int oldTrack = unchecked(-currentTrack);
        if (changes.Count != 0 && (changes[^1].OldId == oldTrack || changes[^1].NewId == id)) return;
        changes.Add((oldTrack, id, name));
    }
    internal void RetireRecognition()
    {
        Task<Emulation.OkaoFaceDetection.RecognitionExtraction>? worker;
        lock (_gate) { if (_disposed) return; _retiring = true; worker = _recognitionWorker; }
        try { worker?.GetAwaiter().GetResult(); }
        catch (Exception ex) { Diagnostic?.Invoke($"M1-034 M14-011 recognition worker faulted; guest owner quarantined: {ex.Message}"); }
        lock (_gate) if (ReferenceEquals(_recognitionWorker, worker)) _recognitionWorker = null;
    }
    internal bool NativeUsable { get { lock (_gate) return !_disposed && !_faulted; } }
    public void Dispose()
    {
        RetireRecognition();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _recognitionExtractor?.Dispose(); }
            finally
            {
                _recognitionExtractor = null;
                _detector?.Dispose();
                _cleanupFailures = _detector?.StockCleanupFailures.ToArray() ?? Array.Empty<string>();
                _detector = null;
                _recognitionWorker = null;
            }
        }
    }
}

/// <summary>
/// <c>Anki::Vision::TrackedFace</c>: a detected face with its head pose. <c>UpdateTranslation(camera)</c>
/// (0x0087DE24, C2-F23): the selector is the parts/eye-detected flag at +0x30 (here: both eye centres
/// present). With parts, the eye distance is <c>GetIntraEyeDistance</c> 0x0087DC68,
/// <c>sqrt((x1-x2)^2+(y1-y2)^2) / cos(roll)</c> at +0xec (the divisor is 1.0 when |cos| &lt; 1e-5, and
/// 6.0/divisor when the distance is under 1e-5); without parts, the box branch builds
/// A=(x+0.25w, y+0.375h) and B=(x+0.75w, y+0.375h), so the distance is |0.5 w| floored at 6.0. The
/// common tail takes the midpoint of the eye centres (the zeroed (0,0) slots, pixel (0,0), in the box
/// branch), the ray through it (inverse calibration, unit length), scales by
/// <c>focalX * 62.0 / eyeDistance</c> (0x42780000 = 62.0) and parents the pose to the camera pose.
/// </summary>
public sealed class TrackedFace
{
    /// <summary>The human inter-pupil distance the ray is scaled by, 62.0 mm (0x42780000).</summary>
    public const double InterPupilDistanceMm = 62.0;
    /// <summary>The parts-branch fallback and the box-branch floor, 6.0 px (0x0087DD86 / 0x0087DF0A).</summary>
    public const double MinIntraEyeDistancePx = 6.0;
    /// <summary>The binary32 literal 0x3727C5AC (1e-5 as the engine holds it): the |cos| divisor threshold, and the distance fallback.</summary>
    // fidelity: M14-001
    public const uint MinCosOrDistanceBits = 0x3727C5AC;   // literal at 0x0087DDC4 (vldr s4, 0x0087DCDE)
    public static readonly double MinCosOrDistance = BitConverter.Int32BitsToSingle(unchecked((int)MinCosOrDistanceBits));
    /// <summary>The binary32 literal 0x42780000 = 62.0 at 0x0087E084, loaded by the vldr at 0x0087E014 (<see cref="InterPupilDistanceMm"/>).</summary>
    public const uint InterPupilBits = 0x42780000;

    public TrackedFace(DetectedFace d, uint timestamp) { Detection = d; Timestamp = d.NativeSquareConversionFailed ? 0 : timestamp; }

    public DetectedFace Detection { get; }
    // OKAO successful third direction output, native TrackedFace+0xDC (not +0xEC RollRad).
    public float? NativeDirectionDcRadians => Detection.NativeFaceDirectionThirdDegrees is { } value
        ? new Radians((float)value * BitConverter.Int32BitsToSingle(0x3C8EFA35)).Value : null;
    public uint Timestamp { get; }
    public int Id => Detection.Id;
    public FaceRect Rect => Detection.Rect;
    public string? Name => Detection.Name;
    public Pose3d HeadPose { get; internal set; } = Pose3d.Identity;
    internal Pose3d? LegacyHeadPose { get; set; }
    internal Vec3 NativeCameraTranslation { get; private set; }
    internal Vec3? NativeTrackingTranslation { get; set; }
    internal Rotation3d? NativeTrackingRotation { get; set; }
    public double DistanceMm { get; private set; }

    /// <summary>The parts/eye-detected flag at +0x30: both eye centres present.</summary>
    public bool HasEyeParts => Detection.LeftEye is { } && Detection.RightEye is { };

    /// <summary>
    /// <c>TrackedFace::GetIntraEyeDistance</c> 0x0087DC68 (C2-F23), binary32 throughout: the two eye centres' distance
    /// <c>sqrtf((dx*dx) + (dy*dy))</c> (0x0087DC9C..0x0087DCB0) divided by <c>cosf(roll)</c> (0x0087DCD6), except that the divisor is
    /// 1.0 when <c>|cos| &lt; 0x3727C5AC</c> (0x0087DD08..0x0087DD20; the absolute value is only the threshold test). A distance under
    /// the same epsilon (<c>|dist|</c>, 0x0087DD1A) warns and uses 6.0 (0x0087DD86) in its place. The quotient is <c>vdiv.f32</c> (0x0087DD8A).
    /// MISSING (libm f32 stand-in): the engine calls bionic <c>cosf</c> (PLT 0x4A415C); <c>MathF.Cos</c> is not claimed bit-equal to it.
    /// </summary>
    // fidelity: M14-001
    public static double GetIntraEyeDistance(Vec2 left, Vec2 right, double rollRad) =>
        GetIntraEyeDistanceF((float)left.X, (float)left.Y, (float)right.X, (float)right.Y, (float)rollRad);

    internal static float GetIntraEyeDistanceF(float ax, float ay, float bx, float by, float roll)
    {
        float epsilon = BitConverter.Int32BitsToSingle(unchecked((int)MinCosOrDistanceBits));
        float dx = ax - bx, dy = ay - by;               // 0x0087DC82..0x0087DC96: [this+0x34] - [this+0x3C]
        float sq = dx * dx;
        sq = sq + dy * dy;
        float dist = MathF.Sqrt(sq);                    // vsqrt.f32 (0x0087DCB0)
        float cos = MathF.Cos(roll);                    // cosf: libm f32 stand-in
        float absCos = cos < 0f ? -cos : cos;           // 0x0087DCE6..0x0087DCFC: negated only when strictly negative
        float absDist = dist < 0f ? -dist : dist;
        float divisor = cos;
        if (absCos < epsilon) divisor = 1.0f;           // 0x0087DD08..0x0087DD20
        if (absDist < epsilon) dist = 6.0f;             // 0x0087DD1A..0x0087DD86
        return dist / divisor;
    }

    /// <summary><c>GetMaxExpression</c>: the highest-scoring expression, Unknown without scores.</summary>
    public FacialExpression MaxExpression()
    {
        var v = Detection.ExpressionValues;
        if (v is null || v.Count == 0) return FacialExpression.Unknown;
        int best = 0; for (int i = 1; i < v.Count; i++) if (v[i] > v[best]) best = i;
        return (FacialExpression)best;
    }

    // fidelity: M14-001
    /// <summary>
    /// <c>TrackedFace::UpdateTranslation(camera)</c> 0x0087DE24 (C2-F23), binary32 in the engine's operation order.
    /// The face roll (this+0xec) is the <see cref="DetectedFace.RollRad"/> seam input. A parts face (eye
    /// centres present) with no roll is an incomplete detector input and is not defaulted: it throws,
    /// because the engine always has the parts roll (the production detector is the M11-016 OKAO boundary
    /// recorded by M14-010).
    ///
    /// Parts branch (flag +0x30): <see cref="GetIntraEyeDistanceF"/>. Box branch (0x0087DE60..0x0087DF1C), with x, y, w, h = this+0x20/0x24/0x28/0x2C:
    /// <c>xm = x + w*0.5</c>, <c>ym = y + h*0.5</c>, <c>xA = xm - w*0.25</c>, <c>xB = w*0.25 + xm</c>, <c>y = ym + h*-0.125</c> for both, the distance
    /// <c>sqrtf((xB - xA)^2 + 0^2)</c> floored at 6.0 (<c>vcmpe s16,s0 / it mi</c>), and the two eye slots stay zero.
    /// Tail (0x0087DF20..0x0087E068): the midpoint <c>((B + A) * 0.5)</c> per component, <c>invK * (mx, my, 1)</c> with
    /// <c>GetInvCalibrationMatrix&lt;float&gt;</c> 0x0085EF3A (no distortion model), <c>MakeUnitLength</c>, scaled by <c>(fx * 62.0f) / eyeDistance</c>,
    /// and the result is the translation of a pose parented to the camera pose (this+0xF4, <c>SetParent</c> 0x0087E064).
    /// Boundary still in double: the camera pose composition that turns the camera-frame translation into the world pose.
    /// </summary>
    public void UpdateTranslation(CameraModel camera)
    {
        UpdateNativeCameraTranslation(camera.Calibration);
        // Compatibility adapter for standalone callers without the historical pose carriers.
        Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M14-001/M11-066 TrackedFace::UpdateTranslation 0x0087E042..0x0087E064: the native writes the camera-frame translation into the head pose, keeps the head pose's own rotation and calls SetParent(camera); the stack's consumers read a flattened world pose, so the head pose takes the camera's rotation and the camera-applied translation");
        HeadPose = new Pose3d(camera.Pose, camera.Pose.Apply(NativeCameraTranslation));
    }

    internal void UpdateNativeCameraTranslation(CameraCalibration cal)
    {
        float eyeDistance;
        float ax = 0f, ay = 0f, bx = 0f, by = 0f;          // [sp+0x58] and [sp+0x50]: the eye slots, zero in the box branch
        if (HasEyeParts)
        {
            var l = Detection.LeftEye!.Value;
            var r = Detection.RightEye!.Value;
            if (Detection.RollRad is not { } roll)
                throw new NotSupportedException("TrackedFace::UpdateTranslation: the parts branch needs the face roll (this+0xec), which IFaceDetector does not carry (M14-010/M11-016)");
            ax = (float)l.X; ay = (float)l.Y; bx = (float)r.X; by = (float)r.Y;
            eyeDistance = GetIntraEyeDistanceF(ax, ay, bx, by, (float)roll);
        }
        else
        {
            float x = (float)Rect.X, y = (float)Rect.Y, w = (float)Rect.Width, h = (float)Rect.Height;
            float s12 = w * 0.5f;                           // 0x0087DE86
            float s0 = h * 0.5f;                            // 0x0087DE8A
            float s6 = w * 0.25f;                           // 0x0087DE8E
            float s8 = h * -0.125f;                         // 0x0087DE92
            float s2 = x + s12;                             // 0x0087DE96
            s0 = y + s0;                                    // 0x0087DE9A
            float s4 = s2 - s6;                             // 0x0087DE9E: A.x
            s2 = s6 + s2;                                   // 0x0087DEA2: B.x
            s0 = s0 + s8;                                   // 0x0087DEA6: both y
            float dx = s2 - s4;                             // 0x0087DEAA
            float dy = s0 - s0;                             // 0x0087DED2: [sp+0x3C] - [sp+8], the same value
            float sq = dx * dx;
            sq = sq + dy * dy;
            eyeDistance = MathF.Sqrt(sq);                   // 0x0087DEF0
            if (eyeDistance < 6.0f) eyeDistance = 6.0f;     // 0x0087DF12..0x0087DF1C
        }
        float mx = (bx + ax) * 0.5f, my = (by + ay) * 0.5f; // 0x0087DF2E..0x0087DF5C

        float fx = (float)cal.FocalLengthX, fy = (float)cal.FocalLengthY, cx = (float)cal.CenterX, cy = (float)cal.CenterY, skew = (float)cal.Skew;
        // GetInvCalibrationMatrix<float> 0x0085EF3A..0x0085EF9E: [1/fx, -skew/fy, cy*skew/fy - cx/fx; 0, 1/fy, -cy/fy; 0, 0, 1]
        float a0 = 1.0f / fx;
        float a1 = (-skew) / fy;
        float a2 = (cy * skew) / fy - cx / fx;
        float a4 = 1.0f / fy;
        float a5 = (-cy) / fy;
        // 0x0087DF84..0x0087DFEE: the matrix times (mx, my, 1), each product rounded, then the last column added
        float rx = a0 * mx + a1 * my;
        rx = rx + a2;
        float ry = 0f * mx + a4 * my;
        ry = ry + a5;
        float rz = 0f * mx + 0f * my;
        rz = rz + 1.0f;
        ObservableObject.MakeUnitLength(ref rx, ref ry, ref rz);                                   // 0x0087E004
        float scale = fx * BitConverter.Int32BitsToSingle(unchecked((int)InterPupilBits));        // vldr 0x0087E014 (literal 0x0087E084)..0x0087E01E
        scale = scale / eyeDistance;                                                              // 0x0087E022
        float tx = scale * rx, ty = scale * ry, tz = scale * rz;                                   // 0x0087E026..0x0087E038
        NativeCameraTranslation = new Vec3(tx, ty, tz);
        DistanceMm = scale;
    }
}

/// <summary>
/// <c>Anki::Cozmo::SmartFaceID</c>: a face reference that follows <c>FaceWorld::ChangeFaceID</c> (a tracking
/// id merged into a recognised id) so a behaviour holding it keeps pointing at the same person.
/// </summary>
public sealed class SmartFaceID : IDisposable
{
    public const int Invalid = -1;
    private FaceWorld? _world;
    internal SmartFaceID(FaceWorld? world, int id) { _world = world; Id = id; if (world is not null) world.FaceIdChanged += OnChanged; }
    public SmartFaceID() : this(null, Invalid) { }
    public int Id { get; private set; }
    public bool IsValid => Id != Invalid;
    public bool MatchesFaceID(int id) => Id == id;
    public void Reset() => Id = Invalid;
    private void OnChanged(int oldId, int newId) { if (Id == oldId) Id = newId; }
    public string DebugStr => IsValid ? $"face {Id}" : "no face";
    public override string ToString() => DebugStr;

    /// <summary>
    /// Releases the <see cref="FaceWorld.FaceIdChanged"/> subscription. A smart id lives as long as the action
    /// holding it; without this every face action ever run would stay subscribed for the life of the world.
    /// </summary>
    public void Dispose()
    {
        var world = Interlocked.Exchange(ref _world, null);
        if (world is not null) world.FaceIdChanged -= OnChanged;
    }
}

/// <summary>An entry of the face world (<c>FaceWorld::FaceEntry</c>).</summary>
public sealed class FaceEntry
{
    public int Id { get; internal set; }
    public Pose3d HeadPose { get; internal set; }
    internal Pose3d? LegacyProjection { get; set; }
    internal Pose3d LegacyHeadPose => LegacyProjection ?? HeadPose;
    public FaceRect Rect { get; internal set; }
    public float? NativeDirectionDcRadians { get; internal set; }
    // Whole TrackedFace copy 0x004F5136 includes the contour vectors at +0x44 and following.
    internal NativeFaceFeatures? NativeFeatures { get; set; }
    // Strong allocation reference, like native PoseTreeNode's parent edge; no PoseBase owner is added.
    internal PoseTreeNode? NativeObservationOrigin { get; set; }
    internal Vec3? NativeTrackingTranslation { get; set; }
    internal Rotation3d? NativeTrackingRotation { get; set; }
    public uint LastObservedTimestamp { get; internal set; }
    public uint FirstObservedTimestamp { get; internal set; }
    public int TimesObserved { get; internal set; }
    internal uint NativeFrontalObservations { get; set; }
    internal byte[]? NativeNameBytes { get; set; }
    public string? Name { get; internal set; }
    public bool HasName => !string.IsNullOrEmpty(Name);
    public FacialExpression Expression { get; internal set; }
    /// <summary><c>SetTurnedTowardsFace</c> / <c>HasTurnedTowardsFace</c>: whether an action has already turned to this face.</summary>
    public bool TurnedTowards { get; internal set; }
    public override string ToString() => $"face {Id}{(HasName ? " " + Name : "")} at {HeadPose.Translation} t={LastObservedTimestamp}";
}

public sealed record FaceObservation(FaceEntry Face, uint Timestamp, bool IsNew, Pose3d PreviousPose)
{
    internal NativeFaceSnapshot? NativeSnapshot { get; init; }
}

internal sealed record NativeFaceSnapshot(int Id, uint Timestamp, int Count, string? Name, byte[]? NameBytes, FaceRect Rect,
    Vec3? Translation, Rotation3d? Rotation, PoseTreeNode? Origin);

/// <summary>
/// The engine's <c>FaceWorld</c> (0x004F3B30..0x004F5B10). <c>AddOrUpdateFace(TrackedFace)</c> (0x004F4278):
/// the robot state at the face's timestamp is looked up (<c>ComputeAndInsertStateAt</c>; "GetComputedStateAtFailed"
/// drops it); a face whose head pose is below the robot is ignored ("IgnoringFaceBelowRobot z=%f"); when the
/// body turned faster than 0.174533 rad/s or the head faster than 0.523599 the observation is skipped
/// (<c>WasRotatingTooFast</c>, the same rule as the markers); the observation matches an existing entry by id,
/// or, when the tracker has no recognition data, by pose within 220 mm (48400 mmÃ‚Â², 0x473D1000) and the
/// rectangle overlap (0.5), otherwise "Added new face with ID=%d at t=%d"; an observation older than the
/// entry's last is rejected ("Face observed before previous observation"). <c>RobotObservedFace</c> is
/// broadcast with the pose and the maximum expression. <c>Update()</c> (0x004F52xx): unnamed faces not seen for
/// 15000 ms (0x3A98) are removed ("Removing unnamed face %d at t=%d, because it hasn't been seen since
/// t=%d"; "robot.vision.remove_unobserved_session_only_face"). Observation-list queries check the robot's
/// current origin (see <see cref="ShouldReturnFace"/>). The managed raw face and last-observation views are separate.
/// </summary>
public sealed partial class FaceWorld
{
    // The C2-F7 dead branch's constants: present in the binary (0x004F441A / 0x004F4428) but unreachable,
// because FaceTracker::IsRecognitionSupported 0x0086B244 returns 1 unconditionally. Kept as the record's
// evidence, not used by the reachable match path.
    public const double MatchDistanceMm = 220.0;
    /// <summary>The dead-branch match threshold squared, 220^2 = 48400.0 (0x004F4428 loads 0x473D1000).</summary>
    public const double MatchDistanceSquaredMm = MatchDistanceMm * MatchDistanceMm;
    /// <summary>The dead-branch overlap threshold, 0.5 (0x004F441A).</summary>
    public const double MatchOverlapScore = 0.5;
    public const uint UnnamedFaceLifetimeMs = 15000;
    public const double MaxBodyRotationRadPerSec = 0.174533;
    public const double MaxHeadRotationRadPerSec = 0.523599;

    private readonly object _gate = new();
    private readonly Dictionary<int, FaceEntry> _faces = new();
    private readonly HashSet<FaceEntry> _removingFaces = new();
    private bool _enrollmentCompleted;
    internal bool EnrollmentCompleted { get { lock (_gate) return _enrollmentCompleted; } }
    internal void ApplyEnrollmentCount(int count) { if (count >= 1) lock (_gate) _enrollmentCompleted = true; }
    // Only the future BehaviorEnrollFace init owns this reset (0x005FD094).
    internal void ResetEnrollmentCompletionForBehavior() { lock (_gate) _enrollmentCompleted = false; }

    // fidelity: M14-008
    public event Action<FaceObservation>? FaceObserved;
    public event Action<int>? FaceDeleted;
    public event Action<int, int>? FaceIdChanged;
    public event Action<string>? Log;

    public IReadOnlyList<FaceEntry> Faces { get { lock (_gate) return _faces.Values.ToList(); } }
    public int Count { get { lock (_gate) return _faces.Count; } }

    /// <summary>Adds or updates a face seen in a frame; null when it was ignored.</summary>
    // fidelity: M14-008, M14-001
    public FaceObservation? AddOrUpdateFace(TrackedFace face, Pose3d robotPoseAtFrame, bool rotatingTooFast)
        => AddOrUpdateFaceCore(face,robotPoseAtFrame,rotatingTooFast,null);

    internal FaceObservation? AddOrUpdateNativeFace(TrackedFace face, Pose3d robotPoseAtFrame, bool? rotatingTooFast, PoseTreeNode origin, bool? onTreads = null, bool requireNativePose = false, EngineRobot? expectedOwner = null, int? expectedGeneration = null)
    {
        using var mutation = requireNativePose ? NativePoseScope?.Invoke() : null;
        return AddOrUpdateFaceCore(face,robotPoseAtFrame,rotatingTooFast,origin,onTreads: onTreads,requireNativePose:requireNativePose,expectedOwner:expectedOwner,expectedGeneration:expectedGeneration);
    }

    internal FaceObservation? AddOrUpdateNativeFace(TrackedFace face, Pose3d robotPoseAtFrame, Func<bool?> rotationInput, PoseTreeNode origin, bool? onTreads = null, bool requireNativePose = false, EngineRobot? expectedOwner = null, int? expectedGeneration = null)
    {
        using var mutation = requireNativePose ? NativePoseScope?.Invoke() : null;
        return AddOrUpdateFaceCore(face,robotPoseAtFrame,null,origin,rotationInput,onTreads,requireNativePose,expectedOwner,expectedGeneration);
    }

    private FaceObservation? AddOrUpdateFaceCore(TrackedFace face, Pose3d robotPoseAtFrame, bool? rotatingTooFast, PoseTreeNode? origin, Func<bool?>? rotationInput = null, bool? onTreads = null, bool requireNativePose = false, EngineRobot? expectedOwner = null, int? expectedGeneration = null)
    {
        var nativeOwner = requireNativePose ? expectedOwner ?? NativeOwner?.Invoke() : null;
        int generation = expectedGeneration ?? NativeGeneration?.Invoke() ?? 0;
        bool CurrentNative() => !requireNativePose || nativeOwner is not null && NativeOwnerCurrent(nativeOwner, generation);
        if (!CurrentNative()) return null;
        bool below = onTreads is { } on && face.NativeTrackingTranslation is { } native
            ? on && native.Z < 0 : face.HeadPose.Translation.Z < robotPoseAtFrame.Translation.Z;
        if (below) { LogCallbackDeferral.Run(() => Log?.Invoke($"FaceWorld.AddOrUpdateFace.IgnoringFaceBelowRobot z={face.HeadPose.Translation.Z:F1}")); return null; }
        FaceEntry? entry; bool isNew = false; Pose3d prev; NativeFaceSnapshot snapshot;
        using (LogCallbackDeferral.EnterGated(_gate))
        {
            if (!CurrentNative()) return null;
            // C2-F7: the reachable match is the map lookup keyed by the TrackedFace id at +0. The
            // pose/overlap loop is dead because FaceTracker::IsRecognitionSupported 0x0086B244 is
            // `movs r0,#1; bx lr`, so the 0x004F43DE cbz never branches and no generated id exists.
            entry = _faces.TryGetValue(face.Id, out var byId) ? byId : null;
            bool existing = entry is not null;
            if (requireNativePose && (origin is null || face.NativeTrackingTranslation is null || face.NativeTrackingRotation is null ||
                existing && !face.HasEyeParts && entry!.NativeTrackingTranslation is null))
            {
                Behavior.SteppedBehavior.ReportMissing("M14-001 native tracked-face pose or prior no-parts translation unavailable; face withheld");
                return null;
            }
            bool replacingLegacy = requireNativePose && existing && entry!.NativeTrackingTranslation is null;
            if (replacingLegacy)
            {
                rotatingTooFast = rotationInput?.Invoke() ?? rotatingTooFast;
                if (rotatingTooFast is null)
                {
                    Behavior.SteppedBehavior.ReportMissing("M14-008 native new-face rotation predicate input unavailable; new face entry skipped");
                    return null;
                }
                if (rotatingTooFast.Value)
                {
                    LogCallbackDeferral.Run(() => Log?.Invoke("FaceWorld.AddOrUpdateFace: rotating too fast, skipping"));
                    return null;
                }
                if (!CurrentNative()) return null;
                // A host-only observation is not a native observation for reporting/cache eligibility.
                entry!.TimesObserved = 0; entry.NativeFrontalObservations = 0;
                entry.Name = null; entry.NativeNameBytes = null;
                entry.TurnedTowards = false;
                entry.FirstObservedTimestamp = face.Timestamp; entry.LastObservedTimestamp = 0;
            }
            if (entry is null)
            {
                rotatingTooFast = rotationInput?.Invoke() ?? rotatingTooFast;
                if(rotatingTooFast is null)
                {
                    Behavior.SteppedBehavior.ReportMissing("M14-008 native new-face rotation predicate input unavailable; new face entry skipped");
                    return null;
                }
                // C2-F7c: WasRotatingTooFast 0x004F4596 gates the new-entry path only.
                if (rotatingTooFast.Value) { LogCallbackDeferral.Run(() => Log?.Invoke("FaceWorld.AddOrUpdateFace: rotating too fast, skipping")); return null; }
                if (!CurrentNative()) return null;
                entry = new FaceEntry { Id = face.Id, FirstObservedTimestamp = face.Timestamp };
                _faces[face.Id] = entry; isNew = true;
                string message = $"FaceWorld.UpdateFace.NewFace: Added new face with ID={face.Id} at t={face.Timestamp}.";
                LogCallbackDeferral.Run(() => Log?.Invoke(message));
            }
            else if (!replacingLegacy && face.Timestamp <= entry.LastObservedTimestamp)
            {
                // C2-F7b: a timestamp regression logs and continues with delta 0; it does not reject.
                string message = $"FaceWorld.UpdateFace.BadTimeStamp: Face observed before previous observation ({face.Timestamp} <= {entry.LastObservedTimestamp})";
                LogCallbackDeferral.Run(() => Log?.Invoke(message));
            }
            int priorCount = entry.TimesObserved;
            uint delta = existing && !replacingLegacy && face.Timestamp > entry.LastObservedTimestamp ? face.Timestamp - entry.LastObservedTimestamp : 0;
            prev = entry.HeadPose;
            var previousLegacy = entry.LegacyHeadPose;
            // C2-F7c: on the found path a no-parts observation keeps the entry's existing translation
            // (0x004F4784..0x004F47A8); its rotation still comes from the TrackedFace. A new entry, and a
            // parts observation, take the face's full pose.
            if (requireNativePose)
            {
                Vec3 translation = existing && !face.HasEyeParts ? entry.NativeTrackingTranslation!.Value : face.NativeTrackingTranslation!.Value;
                using var parent = Pose3d.WrapExisting(origin!);
                entry.HeadPose = new Pose3d(face.NativeTrackingRotation!.Value, translation, parent: parent);
                var legacy = face.LegacyHeadPose ?? face.HeadPose;
                if (existing && !face.HasEyeParts)
                {
                    var copy = new Pose3d(legacy);
                    copy.Node!.Transform = new(copy.Quaternion, previousLegacy.Translation);
                    entry.LegacyProjection = copy;
                }
                else entry.LegacyProjection = legacy;
            }
            else if(existing && !face.HasEyeParts)
            {
                //K27/4F42D0..42F2,4F479C..47BE: preserve the incoming full pose/parent/rotation;
                //only the three old translation words replace the prepared pose's translation.
                var prepared=new Pose3d(face.HeadPose);
                prepared.Node!.Transform=new(prepared.Quaternion,prev.Translation);
                entry.HeadPose=prepared;
            }
            else entry.HeadPose=face.HeadPose;
            if (!requireNativePose) entry.LegacyProjection = null;
            if (!requireNativePose) { entry.NativeTrackingTranslation = null; entry.NativeTrackingRotation = null; entry.NativeNameBytes = null; }
            else
            {
                if (!existing || face.HasEyeParts) entry.NativeTrackingTranslation = face.NativeTrackingTranslation;
                entry.NativeTrackingRotation = face.NativeTrackingRotation;
            }
            entry.NativeFeatures = face.Detection.NativeFeatures;
            entry.Rect = face.Rect; entry.NativeDirectionDcRadians = face.NativeDirectionDcRadians; entry.NativeObservationOrigin=origin; entry.LastObservedTimestamp = face.Timestamp; entry.TimesObserved++;
            entry.Expression = face.MaxExpression();
            if (requireNativePose && face.Detection.NativeFacingCamera is { } facing)
            {
                entry.Name = face.Name ?? "";
                entry.NativeNameBytes = face.Detection.NativeNameBytes?.ToArray();
                if (facing) entry.NativeFrontalObservations = unchecked(entry.NativeFrontalObservations + 1);
                if (nativeOwner is not null)
                {
                    string? key = null, data = "0"; bool advanceAfterEvent = false;
                    if (priorCount == 0 && entry.HasName) { key = "robot.vision.face_recognition.immediate_recognition"; data = "1"; }
                    else if (!entry.HasName && entry.Id > 0 && entry.NativeFrontalObservations == 30)
                    { key = "robot.vision.face_recognition.persistent_session_only"; advanceAfterEvent = true; }
                    else if (delta >= 10001 && entry.Id > 0 && (entry.HasName || entry.NativeFrontalObservations >= 30))
                    { key = "robot.vision.face_recognition.re_recognized"; data = entry.HasName ? "1" : "0"; }
                    if (key is not null) nativeOwner.Engine.EmitSourceLog(EngineLogLevel.Event, null, key,
                        entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), new Dictionary<string,string> { ["$data"] = data });
                    if (advanceAfterEvent) entry.NativeFrontalObservations++;
                }
            }
            else if (face.Name is { Length: > 0 }) entry.Name = face.Name;
            snapshot = new(entry.Id,entry.LastObservedTimestamp,entry.TimesObserved,entry.Name,entry.NativeNameBytes?.ToArray(),entry.Rect,
                entry.NativeTrackingTranslation,entry.NativeTrackingRotation,entry.NativeObservationOrigin);
            // Queued native callers hold the world/pose scope; cache this exact prepared native pose.
            if (requireNativePose)
            {
                if (nativeOwner is not null && CurrentNative()) UpdateNativeLastFace(entry, nativeOwner, generation);
            }
        }
        var obs = new FaceObservation(entry, face.Timestamp, isNew, prev)
        { NativeSnapshot = snapshot };
        if (requireNativePose)
        {
            var capturedOwner = nativeOwner;
            if (capturedOwner is null) return obs;
            var handlers = FaceObserved;
            LogCallbackDeferral.Run(() =>
            {
                if (handlers is null) return;
                foreach (Action<FaceObservation> handler in handlers.GetInvocationList())
                {
                    if (capturedOwner.Lifetime.Destroying || !ReferenceEquals(NativeOwner?.Invoke(), capturedOwner) ||
                        (NativeGeneration?.Invoke() ?? 0) != generation) return;
                    lock (_gate) if (!_faces.TryGetValue(entry.Id, out var current) || !ReferenceEquals(current, entry)) return;
                    capturedOwner.Engine.RunIsolated(() => handler(obs));
                }
            });
        }
        else FaceObserved?.Invoke(obs);
        return obs;
    }

    /// <summary><c>FaceWorld::Update</c>: forget unnamed faces not seen for 15 s.</summary>
    // fidelity: M14-008
    public IReadOnlyList<int> Update(uint lastProcessedImageTimestamp)
    {
        var owner=NativeOwner?.Invoke();int generation=NativeGeneration?.Invoke() ?? 0;
        using var mutation=NativePoseScope?.Invoke();
        KeyValuePair<int,FaceEntry>[] expired;
        lock(_gate)expired=_faces.Where(p=>!p.Value.HasName&&lastProcessedImageTimestamp>p.Value.LastObservedTimestamp&&lastProcessedImageTimestamp-p.Value.LastObservedTimestamp>UnnamedFaceLifetimeMs).ToArray();
        var standaloneResult=NativeOwner is null?expired.Select(p=>p.Value.Id).ToArray():null;
        var removed=new List<int>();
        foreach(var pair in expired)
        {
            if(!NativeOwnerCurrent(owner,generation))break;
            DeferPublicLog($"FaceWorld.Update.DeletingOldFace: Removing unnamed face {pair.Key} at t={lastProcessedImageTimestamp}.",owner,generation);
            if(RemoveNativeFaceCore(pair.Key,true,owner,generation,pair.Value,true))removed.Add(pair.Key);
        }
        return standaloneResult ?? (IReadOnlyList<int>)removed;
    }

    internal IReadOnlyList<int> UpdateNative(uint priorTimestamp,EngineRobot owner,Func<bool> current)
    {
        int generation=NativeGeneration?.Invoke() ?? 0;
        using var mutation=NativePoseScope?.Invoke();
        KeyValuePair<int,FaceEntry>[] expired;
        lock(_gate)expired=_faces.Where(p=>!p.Value.HasName && priorTimestamp>unchecked(p.Value.LastObservedTimestamp+UnnamedFaceLifetimeMs))
            .OrderBy(p=>p.Key).ToArray();
        var removed=new List<int>();
        foreach(var pair in expired)
        {
            if(!current() || !NativeOwnerCurrent(owner,generation))break;
            bool emit = false; uint lastObserved = 0;
            lock(_gate)
            {
                if(!_faces.TryGetValue(pair.Key,out var entry) || !ReferenceEquals(entry,pair.Value) || entry.HasName ||
                    priorTimestamp<=unchecked(entry.LastObservedTimestamp+UnnamedFaceLifetimeMs))continue;
            }
            DeferPublicLog($"FaceWorld.Update.DeletingOldFace: Removing unnamed face {pair.Key} at t={priorTimestamp}.",owner,generation);
            if(RemoveNativeFaceCore(pair.Key,true,owner,generation,pair.Value,true, () =>
            {
                if (emit) owner.Engine.EmitSourceLog(EngineLogLevel.Event, null, "robot.vision.remove_unobserved_session_only_face",
                    pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    new Dictionary<string,string> { ["$data"] = lastObserved.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }, entry =>
            {
                if (entry.HasName || priorTimestamp <= unchecked(entry.LastObservedTimestamp + UnnamedFaceLifetimeMs)) return false;
                emit = entry.Id >= 1 && entry.NativeFrontalObservations >= 30;
                lastObserved = entry.LastObservedTimestamp;
                return true;
            }))removed.Add(pair.Key);
        }
        return removed;
    }

    private bool NativeOwnerCurrent(EngineRobot? owner,int generation)
        => (NativeGeneration is null || NativeGeneration()==generation) &&
           (NativeOwner is null || ReferenceEquals(NativeOwner(),owner)) &&
           (owner is null || (!owner.Lifetime.Destroying && ReferenceEquals(owner.Engine.Robot,owner)));

    private void DeferPublicLog(string message,EngineRobot? owner,int generation)
    {
        var handlers=Log;
        if(handlers is not null)LogCallbackDeferral.Run(()=>{if(NativeOwnerCurrent(owner,generation))handlers(message);});
    }
    private void DeferFaceDeleted(int id,EngineRobot? owner,int generation)
    {
        var handlers=FaceDeleted;
        if(handlers is not null)LogCallbackDeferral.Run(()=>{if(NativeOwnerCurrent(owner,generation))handlers(id);});
    }

    /// <summary>Native47 follows unique insertion/removal, including an absent old ID; public events remain a separate adapter.</summary>
    public bool ChangeFaceID(int oldId,int newId,string? newName=null)
    {
        var owner=NativeOwner?.Invoke();int generation=NativeGeneration?.Invoke() ?? 0;
        using var mutation=NativePoseScope?.Invoke();
        if(!NativeOwnerCurrent(owner,generation))return false;
        bool found; bool reportRemap = false;
        lock(_gate)
        {
            if(!NativeOwnerCurrent(owner,generation))return false;
            if (owner?.Engine.Options.C2.PersonFollow == true && oldId != newId)
            {
                if (_c2Remaps.Count == 32) _c2Remaps.RemoveAt(0);
                _c2Remaps.Add((owner, owner.CurrentOriginId, owner.Engine.Timer.SecondsF, oldId, newId));
            }
            found=_faces.TryGetValue(oldId,out var old);
            if(old is not null)
            {
                old.Id=newId; //004F4000 updates the held old entry BEFORE unique insertion.
                if(newName is not null)old.Name=newName;
                if(!_faces.ContainsKey(newId))
                    _faces.Add(newId,new FaceEntry{Id=newId,Name=old.Name,HeadPose=new Pose3d(old.HeadPose),LegacyProjection=old.LegacyProjection is null ? null : new Pose3d(old.LegacyProjection),Rect=old.Rect,NativeTrackingRotation=old.NativeTrackingRotation,
                        LastObservedTimestamp=old.LastObservedTimestamp,NativeDirectionDcRadians=old.NativeDirectionDcRadians,NativeFeatures=old.NativeFeatures,NativeObservationOrigin=old.NativeObservationOrigin,NativeTrackingTranslation=old.NativeTrackingTranslation,Expression=old.Expression,TimesObserved=0,TurnedTowards=false,
                        FirstObservedTimestamp=old.FirstObservedTimestamp}); //existing host metadata, NOT native aux114.
                if (oldId != newId && oldId > 0 && newId > 0 && _faces.TryGetValue(newId, out var destination) &&
                    destination.Id > 0 && (destination.HasName || destination.NativeFrontalObservations >= 30)) reportRemap = true;
                old.NativeObservationOrigin=null;
                _faces.Remove(oldId); //native remove(false): no4B, including old==new.
            }
        }
        if(!found && oldId>=1)DeferPublicLog($"FaceWorld.ChangeFaceID.UnknownOldID: ID {oldId} does not exist, cannot update to {newId}",owner,generation);
        if(!NativeOwnerCurrent(owner,generation))return found;
        if (reportRemap && owner is not null)
            owner.Engine.EmitSourceLog(EngineLogLevel.Event, null, "robot.vision.update_face_id", newId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new Dictionary<string,string> { ["$data"] = oldId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        if(owner is not null)NativePublish?.Invoke(owner,0x47,new NativeChangedFace(oldId,newId));
        if(!NativeOwnerCurrent(owner,generation) || !found)return found;
        DeferPublicLog($"FaceWorld.ChangeFaceID.Success: Updating old face {oldId} to new ID {newId}",owner,generation);
        var changed=FaceIdChanged;
        if(changed is not null)LogCallbackDeferral.Run(()=>{if(NativeOwnerCurrent(owner,generation))changed(oldId,newId);});
        return true;
    }

    // Our bounded history of native E2G 0x47 reports bridges the interval before
    // the commanded TrackFaceAction subscribes at 0x00565C24. An old owner or
    // origin cannot supply an identity to a new robot frame.
    private readonly List<(EngineRobot Owner, uint Origin, double Time, int OldId, int NewId)> _c2Remaps = new();

    internal int ResolveRecentC2Remaps(EngineRobot owner, int id)
    {
        lock (_gate)
        {
            double now = owner.Engine.Timer.SecondsF;
            foreach (var change in _c2Remaps)
                if (ReferenceEquals(owner, change.Owner) && owner.CurrentOriginId == change.Origin &&
                    now >= change.Time && now - change.Time <= 3 && id == change.OldId)
                    id = change.NewId;
            return id;
        }
    }

    public FaceEntry? GetFace(int id) { lock (_gate) return _faces.GetValueOrDefault(id); }
    // FaceWorld::GetFace 0x004F597E: lookup is visible only in the current world origin.
    internal FaceEntry? GetNativeFace(EngineRobot robot, int id)
    {
        using var mutation = NativePoseScope?.Invoke();
        lock (robot.PoseTreeGate) lock (_gate)
        {
            if (!_faces.TryGetValue(id, out var face) || face.NativeObservationOrigin is null ||
                !robot.TryGetNativeOriginOwner(robot.CurrentOriginId, out var origin) || origin?.Node is null ||
                !PoseTreeNode.HasSameRoot(face.NativeObservationOrigin, origin.Node)) return null;
            return face;
        }
    }
    public FaceEntry? GetFace(SmartFaceID id) => id.IsValid ? GetFace(id.Id) : null;
    public SmartFaceID GetSmartFaceID(int id) => new(this, id);

    /// <summary>The robot whose current world origin the face queries test (Robot::IsPoseInWorldOrigin's robot); wired by VisionSystem.</summary>
    internal Func<EngineRobot?>? NativeOwner { get; set; }

    // fidelity: M14-009
    /// <summary>
    /// <c>FaceWorld::GetFaceIDsObservedSince(ts, bool)</c> 0x004F59EE..0x004F5A6E: for each entry, the
    /// <see cref="ShouldReturnFace"/> gates in the native order (last
    /// observed at node+0x1C not below <paramref name="timestamp"/>; with <paramref name="requireId"/> the id at
    /// node+0x14 at least 1; <c>IsPoseInWorldOrigin(node+0x108)</c>), inserting the key into a <c>std::set&lt;int&gt;</c>,
    /// so the ids come back ascending. The bool is the engine's id test, not a name test.
    /// </summary>
    public IReadOnlyList<int> GetFaceIDsObservedSince(uint timestamp, bool requireId = false)
    {
        return QueryCurrentOrigin((root, bare, missing) => _faces.Values
            .Where(f => ShouldReturnFaceForQuery(f, timestamp, requireId, root, bare, missing))
            .Select(f => f.Id).OrderBy(id => id).ToList());
    }
    public IReadOnlyList<int> GetFaceIDs(bool requireId = false) => GetFaceIDsObservedSince(0, requireId);

    // Bouncer GetFaceIDs(false): native origin ancestry, never the detached legacy pose.
    internal IReadOnlyList<int> GetNativeFaceIds(EngineRobot robot, uint observedSince = 0)
    {
        using var mutation=NativePoseScope?.Invoke();
        lock(robot.PoseTreeGate) lock(_gate)
        {
            if(_faces.Count==0)return Array.Empty<int>();
            if(!robot.TryGetNativeOriginOwner(robot.CurrentOriginId,out var currentOrigin) || currentOrigin is null)
                throw new InvalidOperationException("MISSING: M14-008 current native world-origin owner unavailable");
            if (_faces.Values.Any(f=>f.LastObservedTimestamp >= observedSince && f.NativeObservationOrigin is null))
                throw new InvalidOperationException("MISSING: M14-008 face observation has no native historical origin anchor");
            return _faces.Values.Where(f=>f.LastObservedTimestamp >= observedSince && PoseTreeNode.HasSameRoot(f.NativeObservationOrigin,currentOrigin.Node)).Select(f=>f.Id).OrderBy(id=>id).ToArray();
        }
    }

    // Enrollment's candidate-vs-current comparison (0x5FDDE0..0x5FDE24)
    // consumes the full historical native pose, not the public camera facade.
    internal bool NativeFacesSame(EngineRobot robot, int candidateId, int currentId)
    {
        using var mutation = NativePoseScope?.Invoke();
        lock (robot.PoseTreeGate) lock (_gate)
        {
            if (!_faces.TryGetValue(candidateId, out var candidate) || !_faces.TryGetValue(currentId, out var current)) return false;
            if (candidate.NativeObservationOrigin is null || candidate.NativeTrackingTranslation is not { } candidateTranslation ||
                candidate.NativeTrackingRotation is not { } candidateRotation || current.NativeObservationOrigin is null ||
                current.NativeTrackingTranslation is not { } currentTranslation || current.NativeTrackingRotation is not { } currentRotation)
                throw new InvalidOperationException("MISSING M14-008: enrollment comparison needs both native face poses");
            using var candidateOrigin = Pose3d.WrapExisting(candidate.NativeObservationOrigin);
            using var currentOrigin = Pose3d.WrapExisting(current.NativeObservationOrigin);
            using var candidatePose = new Pose3d(candidateRotation, candidateTranslation, parent: candidateOrigin);
            using var currentPose = new Pose3d(currentRotation, currentTranslation, parent: currentOrigin);
            return candidatePose.IsSameAs(currentPose, new Vec3(100, 100, 100),
                BitConverter.UInt32BitsToSingle(0x3F490FDB), out _);
        }
    }
    // fidelity: M14-009
    /// <summary><c>FaceWorld::HasAnyFaces(ts, bool)</c> 0x004F5A84..0x004F5ADE: the same three gates, true at the first entry that passes.</summary>
    public bool HasAnyFaces(uint seenSinceTimestamp = 0, bool requireId = false) => GetFaceIDsObservedSince(seenSinceTimestamp, requireId).Count > 0;

    // fidelity: M14-009
    /// <summary>
    /// <c>FaceWorld::ShouldReturnFace(entry, time, bool)</c> 0x004F55B8: an entry is returned only when
    /// its last observation is at or after <paramref name="time"/> (the native rejects when entry+8 &lt;
    /// time; entry+8 is the entry's last-observed timestamp, the field the observation queries use), and,
    /// when <paramref name="requireId"/> is set, only when its id is at least 1 (the native rejects when
    /// entry+0 &lt; 1).
    /// </summary>
    /// <remarks>
    /// The engine's third gate is <c>Robot::IsPoseInWorldOrigin(entry+0xF4)</c> (0x004F55CA..0x004F55DE), which is
    /// <c>pose.HasSameRootAs(currentOrigin)</c>: the robot's PoseOriginList at +0x294, its current origin at +0x14,
    /// then the veneer 0x008CAE2C to <c>HasSameRootAs</c> (PLT 0x004A4C78), 0x0051290C..0x00512916. A delocalize does
    /// NOT clear the faces (FaceWorld::OnRobotDelocalized 0x004F55E4..0x004F563A only erases viz objects), so a face
    /// seen before one is in an old origin and is not returned. An attached world uses its current robot;
    /// a bare host-only world retains its timestamp and ID checks.
    /// </remarks>
    public bool ShouldReturnFace(FaceEntry entry, uint time, bool requireId = false)
    {
        return QueryCurrentOrigin((root, bare, missing) => ShouldReturnFaceForQuery(entry, time, requireId, root, bare, missing));
    }

    private static bool ShouldReturnFaceForQuery(FaceEntry entry, uint time, bool requireId,
        PoseTreeNode? root, bool bare, Action missing)
    {
        if (entry.LastObservedTimestamp < time || (requireId && entry.Id < 1)) return false;
        if (bare && entry.NativeObservationOrigin is null) return true;
        if (root is null || entry.NativeObservationOrigin is null) { missing(); return false; }
        return PoseTreeNode.HasSameRoot(entry.NativeObservationOrigin, root);
    }

    private T QueryCurrentOrigin<T>(Func<PoseTreeNode?, bool, Action, T> query)
    {
        bool missing = false;
        T result;
        using (NativePoseScope?.Invoke())
        {
            var owner = NativeOwner?.Invoke();
            bool bare = NativeOwner is null;
            if (owner is null)
            {
                lock (_gate) result = query(null, bare, () => missing = true);
            }
            else
            {
                lock (owner.PoseTreeGate) lock (_gate)
                {
                    PoseTreeNode? root = null;
                    if (!owner.Lifetime.Destroying && ReferenceEquals(NativeOwner?.Invoke(), owner) &&
                        owner.TryGetNativeOriginOwner(owner.CurrentOriginId, out var origin)) root = origin?.Node;
                    result = query(root, false, () => missing = true);
                }
            }
        }
        if (missing) Behavior.SteppedBehavior.ReportMissing("M14-009 current robot or native face origin unavailable; face query withheld");
        return result;
    }

    // fidelity: M14-009
    /// <summary>The enrollment mode <c>FaceWorld::Enroll</c> 0x004F5C9E passes: 4 for a nonzero id.</summary>
    public const int EnrollModeKnownFace = 4;
    /// <summary>The enrollment mode for id 0: -1 (0x004F5CA8 <c>moveq.w r3, #-1</c>).</summary>
    public const int EnrollModeNewFace = -1;

    /// <summary>
    /// <c>FaceWorld::Enroll(int)</c> 0x004F5C9E selects the mode (4 when the id is nonzero, -1 when it is
    /// zero) and forwards id and mode to the VisionComponent at robot+0x258. The tail-call 0x8CAC3C
    /// resolves through VisionComponent/VisionSystem/FaceTracker to
    /// <c>FaceRecognizer::SetAllowedEnrollments</c> 0x008658AC (C1-F11), which stores the mode at
    /// +0x108/+0x10c, the id at +0x100 and the entry data at +0x104. The forward is
    /// <see cref="VisionSystem.SetFaceEnrollmentMode"/>, which calls the M14-011 recognizer.
    /// </summary>
    // fidelity: M14-009, M14-011
    public (int Id, int Mode) Enroll(int id) => (id, id != 0 ? EnrollModeKnownFace : EnrollModeNewFace);

    /// <summary><c>GetLastObservedFace</c>: the most recently seen face's pose.</summary>
    public FaceEntry? GetLastObservedFace(bool namedOnly = false)
    {
        lock (_gate) return _faces.Values.Where(f => !namedOnly || f.HasName).OrderByDescending(f => f.LastObservedTimestamp).FirstOrDefault();
    }

    public void SetTurnedTowardsFace(int id, bool turned) { lock (_gate) if (_faces.TryGetValue(id, out var e)) e.TurnedTowards = turned; }
    public bool HasTurnedTowardsFace(int id) { lock (_gate) return _faces.TryGetValue(id, out var e) && e.TurnedTowards; }

    public void RemoveFaceByID(int id)=>RemoveNativeFace(id,true);
    internal bool RemoveNativeFace(int id,bool publish)
    {
        var owner=NativeOwner?.Invoke();int generation=NativeGeneration?.Invoke() ?? 0;
        using var mutation=NativePoseScope?.Invoke();
        return RemoveNativeFaceCore(id,publish,owner,generation,null,true);
    }

    private bool RemoveNativeFaceCore(int id,bool publish,EngineRobot? owner,int generation,FaceEntry? expected,bool notifyPublic,Action? beforePublish=null,Func<FaceEntry,bool>? stillEligible=null)
    {
        if(!NativeOwnerCurrent(owner,generation))return false;
        FaceEntry entry;
        lock(_gate)
        {
            if(!NativeOwnerCurrent(owner,generation))return false;
            if(!_faces.TryGetValue(id,out entry!) || (expected is not null && !ReferenceEquals(expected,entry)) ||
                (stillEligible is not null && !stillEligible(entry)) || !_removingFaces.Add(entry))return false;
        }
        try
        {
            beforePublish?.Invoke();
            if (!NativeOwnerCurrent(owner,generation)) return false;
            if(publish && owner is not null)NativePublish?.Invoke(owner,0x4B,new NativeDeletedFace(id));
            if(!NativeOwnerCurrent(owner,generation))return false;
            lock(_gate)
            {
                if(!NativeOwnerCurrent(owner,generation))return false;
                if(!_faces.TryGetValue(id,out var current) || !ReferenceEquals(current,entry))return false;
                entry.NativeObservationOrigin=null;_faces.Remove(id);
            }
            if(notifyPublic){DeferPublicLog($"FaceWorld.RemoveFaceByID: Removing face {id}",owner,generation);DeferFaceDeleted(id,owner,generation);}
            return true;
        }
        finally { lock(_gate)_removingFaces.Remove(entry); }
    }

    public void ClearAllFaces()
    {
        if(NativeOwner is null)
        {
            List<int> ids;lock(_gate){ids=_faces.Keys.ToList();foreach(var entry in _faces.Values)entry.NativeObservationOrigin=null;_faces.Clear();_nativeLastStamp=0;}
            foreach(var id in ids)FaceDeleted?.Invoke(id);return;
        }
        var owner=NativeOwner();int generation=NativeGeneration?.Invoke() ?? 0;
        using var mutation=NativePoseScope?.Invoke();
        KeyValuePair<int,FaceEntry>[] entries;lock(_gate)entries=_faces.OrderBy(p=>p.Key).ToArray();
        var removed=new List<int>();
        foreach(var pair in entries)
        {
            if(!NativeOwnerCurrent(owner,generation))return;
            if(RemoveNativeFaceCore(pair.Key,true,owner,generation,pair.Value,false))removed.Add(pair.Key);
        }
        if(!NativeOwnerCurrent(owner,generation))return;
        lock(_gate){if(!NativeOwnerCurrent(owner,generation))return;_nativeLastStamp=0;}
        foreach(var id in removed)DeferFaceDeleted(id,owner,generation);
    }

    /// <summary>
    /// <c>FaceWorld::OnRobotDelocalized</c> 0x004F55E4..0x004F563A: for each face whose +0x120 is not the sentinel it
    /// erases the viz object (EraseVizObject 0x004F5614) and stores the sentinel. VizManager produces no output
    /// (V1-V6), so the body has nothing observable: no face is removed and no FaceDeleted is raised (B-M11-8 item 1).
    /// </summary>
    // fidelity: M11-069
    public void OnRobotDelocalized() { }

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the state right after construction, for a removed robot (CB33, CC26, CC27): no faces, session ids from 1.
    /// Unlike <see cref="ClearAllFaces"/> no FaceDeleted is raised. Subscribers are kept.
    /// </summary>
    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            foreach(var entry in _faces.Values)entry.NativeObservationOrigin=null;
            _faces.Clear();
            _enrollmentCompleted = false;
            _nativeLastPose?.Dispose();_nativeLastPose=null;_nativeLastStamp=0;
        }
    }
}

/// <summary>A pet as the detector reports it (the engine's OKAO pet detector fills <c>Vision::TrackedPet</c>).</summary>
public sealed record DetectedPet(int Id, PetType Type, FaceRect Rect, int Score = 0)
{
    /// <summary>The native tracker result flag, when supplied by a complete native-shaped detector.</summary>
    public bool? TrackerResultFlag { get; init; }
}

/// <summary>The pet detection seam (<c>PetTracker</c> in vision_config.json: max 4 pets, face size 60..240 px, threshold 900). OKAO again; unavailable here.</summary>
public interface IPetDetector
{
    bool IsAvailable { get; }
    /// <summary>True only when every successful result, including an empty result, has the native tracker fields.</summary>
    bool ProvidesNativeResults => false;
    IReadOnlyList<DetectedPet> Detect(GrayImage image, uint timestamp);
}

public sealed class OkaoPetDetector : IPetDetector, IDisposable
{
    private readonly object _gate = new();
    private readonly Emulation.OkaoPetDetection? _guest;
    private volatile bool _ready, _faulted, _disposed;
    private int _retireRequested;
    internal Action<string,string>? Warning { get; set; }
    internal Action<string>? Error { get; set; }
    private readonly List<string> _disposalErrors = new();
    public OkaoPetDetector() { }
    internal OkaoPetDetector(Emulation.OkaoPetDetection guest) => _guest=guest;
    internal void MarkReady() { lock (_gate) _ready=true; }
    internal void OverrideDetectResultForTest(int result) => OverrideDetectForTest(() => result);
    internal void OverrideDetectForTest(Func<int> result) { lock (_gate) _guest!.OverrideDetectForTest(result); }
    internal bool DisposedForTest => _disposed;
    internal bool ReadySnapshot => _ready && !_faulted && !_disposed && Volatile.Read(ref _retireRequested)==0;
    public bool IsAvailable => ReadySnapshot;
    public bool ProvidesNativeResults => IsAvailable;
    public IReadOnlyList<DetectedPet> Detect(GrayImage image, uint timestamp)
    {
        var warnings = new List<(string Key,string Text)>();
        IReadOnlyList<DetectedPet>? result=null;
        Exception? failure=null;
        lock (_gate)
        {
            if (!_ready || _faulted || _disposed || Volatile.Read(ref _retireRequested)!=0 || _guest is null) return Array.Empty<DetectedPet>();
            _guest.Warning=(key,text)=>warnings.Add((key,text));
            try { result=_guest.Detect(image); }
            catch (Emulation.PetGuestFailure e) { failure=e; }
            catch (Exception e) { _faulted=true; failure=e; }
            finally
            {
                _guest.Warning=null;
                if (Volatile.Read(ref _retireRequested)!=0) DisposeLocked();
            }
        }
        PublishDisposalErrors();
        foreach(var warning in warnings) Warning?.Invoke(warning.Key,warning.Text);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result!;
    }
    private void DisposeLocked()
    {
        if (_disposed) return;
        _disposed=true;
        if (_guest is null) return;
        try { _guest.Dispose(); }
        finally { _disposalErrors.AddRange(_guest.DisposalErrors); }
    }
    private void PublishDisposalErrors()
    {
        string[] errors;
        lock (_gate) { errors=_disposalErrors.ToArray();_disposalErrors.Clear(); }
        foreach(string error in errors) Error?.Invoke(error);
    }
    internal void Retire()
    {
        if (Interlocked.Exchange(ref _retireRequested,1)!=0) return;
        if (!Monitor.TryEnter(_gate))
        {
            _ = Task.Run(() =>
            {
                try { lock (_gate) DisposeLocked(); PublishDisposalErrors(); }
                catch (Exception e) { Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-016/M11-080 pet guest retirement failed: " + e.Message); }
            });
            return;
        }
        Exception? failure=null;
        try { DisposeLocked(); } catch (Exception e) { failure=e; } finally { Monitor.Exit(_gate); }
        PublishDisposalErrors();
        if(failure is not null)Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-016/M11-080 pet guest retirement failed: " + failure.Message);
    }
    public void Dispose()
    {
        Exception? failure=null;
        try { lock (_gate) DisposeLocked(); } catch(Exception e) { failure=e; }
        PublishDisposalErrors();
        if(failure is not null)Cozmo.Robot.Behavior.SteppedBehavior.ReportMissing("M11-016/M11-080 pet guest retirement failed: " + failure.Message);
    }
}

public sealed class PetEntry
{
    // C2 reaction evidence only. The 0x48 report still carries the detector's
    // actual score (including -1 for a tracked box) at 0x0050BA60..0x0050BA68.
    internal uint? LastScoredImage { get; private set; }
    internal uint? ConfirmedImage { get; private set; }
    internal const uint ConfirmationWindowMs = 1000;
    internal void ObserveScore(PetEntry? previous, int score)
    {
        if (previous?.Type == Type && LastObservedTimestamp >= previous.LastObservedTimestamp)
        {
            LastScoredImage = previous.LastScoredImage;
            ConfirmedImage = previous.ConfirmedImage;
        }
        // The shipped PetTracker.DetectionThreshold in vision_config.json is 900.
        if (score < 900) return;
        if (LastScoredImage is uint prior && LastObservedTimestamp > prior &&
            LastObservedTimestamp - prior <= ConfirmationWindowMs) ConfirmedImage = LastObservedTimestamp;
        LastScoredImage = LastObservedTimestamp;
    }
    public int Id { get; internal set; }
    public PetType Type { get; internal set; }
    public FaceRect Rect { get; internal set; }
    public uint LastObservedTimestamp { get; internal set; }
    public int TimesObserved { get; internal set; }
}

/// <summary>
/// <c>Anki::Cozmo::PetWorld</c> (0x0050B7E4..0x0050BC40): pets by id with the same rotating-too-fast skip
/// (0.174533 / 0.523599), tracker-flag telemetry and <c>RobotObservedPet</c> per observation.
/// Native-shaped results replace the entire map immediately; the legacy host adapter retains unseen pets
/// for <see cref="TrackLostFrames"/> frames. Pets are image-plane entities (no head pose).
/// </summary>
public sealed class PetWorld
{
    public const int TrackLostFrames = 2;
    private readonly Dictionary<int, (PetEntry Pet, int Missed)> _pets = new();
    private readonly object _nativeGate = new();
    private Dictionary<int, (PetEntry Pet, DetectedPet Input)> _nativePets = new();
    private EngineRobot? _nativeOwner;
    private bool _nativeCurrent;
    private long _nativeEpoch;
    public event Action<PetEntry, bool>? PetObserved;
    internal void BindNativeOwner(EngineRobot owner)
    {
        lock (_nativeGate)
        {
            if (ReferenceEquals(_nativeOwner, owner)) return;
            _nativeOwner = owner;
            _nativePets = new();
            _nativeCurrent = true;
            _nativeEpoch++;
        }
    }
    public IReadOnlyList<PetEntry> Pets
    {
        get { lock (_nativeGate) return _nativeCurrent ? _nativePets.OrderBy(p => p.Key).Select(p => p.Value.Pet).ToList() : _pets.Values.Select(p => p.Pet).ToList(); }
    }
    internal IReadOnlyList<PetEntry>? GetNativePets(EngineRobot owner)
    {
        lock (_nativeGate)
            return _nativeCurrent && ReferenceEquals(_nativeOwner, owner)
                ? _nativePets.OrderBy(p => p.Key).Select(p => p.Value.Pet).ToArray() : null;
    }

    public void Update(IReadOnlyList<DetectedPet> seen, uint timestamp, bool rotatingTooFast)
    {
        if (rotatingTooFast) return;
        lock (_nativeGate) { _nativeCurrent = false; _nativeEpoch++; }
        var ids = new HashSet<int>();
        foreach (var d in seen)
        {
            ids.Add(d.Id);
            bool isNew;
            PetEntry pet;
            lock (_nativeGate)
            {
                isNew = !_pets.TryGetValue(d.Id, out var cur);
                pet = isNew ? new PetEntry { Id = d.Id, Type = d.Type } : cur.Pet;
                pet.Rect = d.Rect; pet.LastObservedTimestamp = timestamp; pet.TimesObserved++; pet.Type = d.Type;
                _pets[d.Id] = (pet, 0);
            }
            PetObserved?.Invoke(pet, isNew);
        }
        lock (_nativeGate)
        {
            foreach (var id in _pets.Keys.ToList())
            {
                if (ids.Contains(id)) continue;
                var (pet, missed) = _pets[id];
                if (++missed > TrackLostFrames) _pets.Remove(id); else _pets[id] = (pet, missed);
            }
        }
    }

    // fidelity: M14-014
    // PetWorld::Update 0x0050B7F4: a prior ID counts +1 without the IMU test (0x0050B838..0x0050B8AE); an absent ID
    // is tested with mode 0/5 (0x0050B8C8..0x0050B8F4); the map is replaced (0x0050B96C..0x0050B99E); then the
    // per-ID report loop in signed ID order (0x0050B9A2..0x0050BA9A, broadcast 0x0050BA60/0x0050BA68).
    internal bool UpdateNative(IReadOnlyList<DetectedPet> seen, uint timestamp, Func<bool, bool?> rotating,
        Func<bool> current, Action<DetectedPet, PetEntry, Func<bool>> publish, Action<Action> isolate)
    {
        Dictionary<int, (PetEntry Pet, DetectedPet Input)> prior;
        long initialEpoch;
        lock (_nativeGate) { prior = _nativePets; initialEpoch = _nativeEpoch; }
        bool StillInitial() => current() && initialEpoch == Interlocked.Read(ref _nativeEpoch);
        var next = new Dictionary<int, (PetEntry Pet, DetectedPet Input)>();
        foreach (var input in seen)
        {
            if (!StillInitial()) return false;
            bool existing = prior.TryGetValue(input.Id, out var old);
            if (!existing)
            {
                bool? tooFast = rotating(input.TrackerResultFlag!.Value);
                if (!StillInitial() || tooFast is null) return false;
                if (tooFast.Value) continue;
            }
            var pet = new PetEntry { Id = input.Id, Type = input.Type, Rect = input.Rect, LastObservedTimestamp = timestamp,
                TimesObserved = existing ? unchecked(old.Pet.TimesObserved + 1) : 1 };
            if (_nativeOwner?.Engine.Options.C2.PetVerification == true)
                pet.ObserveScore(existing ? old.Pet : null, input.Score);
            next.TryAdd(input.Id, (pet, input));
        }
        long epoch;
        lock (_nativeGate)
        {
            if (!StillInitial()) return false;
            _nativePets = next;
            _nativeCurrent = true;
            epoch = ++_nativeEpoch;
        }
        bool CurrentEpoch() => current() && epoch == Interlocked.Read(ref _nativeEpoch);
        var ordered = next.OrderBy(p => p.Key).ToArray();
        foreach (var item in ordered)
        {
            if (!CurrentEpoch()) return false;
            publish(item.Value.Input, item.Value.Pet, CurrentEpoch);
        }
        foreach (var item in ordered)
        {
            if (!CurrentEpoch()) return false;
            if (PetObserved is { } handlers)
                foreach (Action<PetEntry, bool> handler in handlers.GetInvocationList())
                {
                    if (!CurrentEpoch()) return false;
                    isolate(() => handler(item.Value.Pet, !prior.ContainsKey(item.Key)));
                }
        }
        return CurrentEpoch();
    }

    public PetEntry? GetPetByID(int id)
    {
        lock (_nativeGate) return _nativeCurrent ? (_nativePets.TryGetValue(id, out var n) ? n.Pet : null) : (_pets.TryGetValue(id, out var p) ? p.Pet : null);
    }

    // fidelity: M1-025, M1-015
    /// <summary>Back to the state right after construction, for a removed robot (CB33, CC26, CC27): no pets. Subscribers are kept.</summary>
    internal void ResetToConstructed()
    {
        lock (_nativeGate) { _pets.Clear(); _nativePets = new(); _nativeOwner = null; _nativeCurrent = false; _nativeEpoch++; }
    }
    public IReadOnlyList<PetEntry> GetKnownPetsWithType(PetType type) => Pets.Where(p => type == PetType.Unknown || p.Type == type).ToList();
}
