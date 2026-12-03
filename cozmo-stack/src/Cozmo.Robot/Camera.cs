using Cozmo.Protocol;
using StbImageWriteSharp;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot;

/// <summary>Camera resolutions the robot can be asked for (official Anki.Cozmo.ImageResolution).</summary>
public static class CameraResolutions
{
    private static readonly (int w, int h)[] Table =
    {
        (16, 16),    // VerificationSnapshot
        (40, 30),    // QQQQVGA
        (80, 60),    // QQQVGA
        (160, 120),  // QQVGA
        (320, 240),  // QVGA
        (400, 296),  // CVGA
        (640, 480),  // VGA
        (800, 600),  // SVGA
        (1024, 768), // XGA
        (1280, 960), // SXGA
        (1600, 1200),// UXGA
        (2048, 1536),// QXGA
        (3200, 2400),// QUXGA
    };

    public static (int Width, int Height) Size(int resolution) =>
        resolution >= 0 && resolution < Table.Length ? Table[resolution] : (0, 0);
}

/// <summary>One complete camera frame, reassembled from <see cref="ImageChunk"/> messages.</summary>
public sealed class CameraFrame
{
    /// <summary>Robot-assigned image id; increments per frame.</summary>
    public uint ImageId { get; init; }
    /// <summary>The frame's timestamp: the last chunk's (A11, R7).</summary>
    public uint Timestamp { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Official Anki.Cozmo.ImageEncoding value the engine settled on (8 = JPEGMinimizedGray, 9 = JPEGMinimizedColor).</summary>
    public byte Encoding { get; init; }
    public byte Resolution { get; init; }
    /// <summary>
    /// <c>EncodedImage::IsColor</c> for <see cref="Encoding"/> (A7, <see cref="EncodedImageDecoder.IsColor"/>): true for
    /// 2, 3, 4, 6, 7, 9 and anything above 8. A colour frame (9) is encoded at half the resolution's width.
    /// </summary>
    public bool IsColor { get; init; }
    /// <summary>The second payload byte. Not entropy data; its meaning is not established.</summary>
    public byte StreamMarker { get; init; }
    /// <summary>
    /// True if this frame arrived while the sensor was still settling (policy M3-004: flagged and delivered like any
    /// other; the engine has no warm-up discard). See <see cref="CozmoCamera.WarmUpFrames"/>.
    /// </summary>
    public bool IsWarmUp { get; init; }
    /// <summary>Position of this frame in the stream, counting from the request that started it.</summary>
    public int FrameIndex { get; init; }
    /// <summary>Width the JPEG itself carries: half of <see cref="Width"/> for a colour frame.</summary>
    public int JpegWidth { get; init; }
    public int ChunkCount { get; init; }
    /// <summary>
    /// A standalone JPEG file for encodings 8 and 9 (the header restored and the byte stuffing reinserted,
    /// <see cref="MiniJpeg.ToJpeg"/>); the payload itself for other encodings; empty for a payload that is empty or
    /// all 0xFF (policy M3-020).
    /// </summary>
    public byte[] Jpeg { get; init; } = Array.Empty<byte>();
    /// <summary>The bytes exactly as the robot sent them, before header reconstruction.</summary>
    public byte[] RawPayload { get; init; } = Array.Empty<byte>();
    /// <summary>Gyro rates sampled with this frame, if the matching ImageImuData arrived.</summary>
    public (float X, float Y, float Z)? GyroRates { get; internal set; }
    public DateTime ReceivedUtc { get; init; } = DateTime.UtcNow;

    /// <summary><c>DecodeImageGray</c> (A8, A11): a 320 x 240 gray image, or false with the reason.</summary>
    public bool TryDecodeGray(out GrayImage? image, out string? error, Action<string>? log = null, SourceLogSink? sourceLog = null) => EncodedImageDecoder.TryDecodeGray(this, out image, out error, log, sourceLog);

    /// <summary><c>DecodeImageRGB</c> (A9..A11): 320 x 240 RGB, row-major, 3 bytes a pixel, or false with the reason.</summary>
    public bool TryDecodeRgb(out byte[]? rgb, out string? error, Action<string>? log = null, SourceLogSink? sourceLog = null) => EncodedImageDecoder.TryDecodeRgb(this, out rgb, out error, log, sourceLog);

    // fidelity: M3-046
    /// <summary>
    /// What <c>EncodedImage::Save</c> writes (the Save presentation; the JPEG encoder itself is out of scope, unreachable): encoding 9 is decoded to RGB (A9, A10) and written as a JPEG at
    /// quality 90; encoding 8 is the reconstructed JPEG; any other encoding is the raw bytes. The JPEG writer is
    /// StbImageWriteSharp in place of OpenCV's, so the bytes are not the engine's. Throws
    /// <see cref="InvalidDataException"/> when a colour frame does not decode.
    /// </summary>
    public byte[] PresentationJpeg()
    {
        if (Encoding == MiniJpeg.EncodingJpegMinimizedColor)
        {
            if (!TryDecodeRgb(out var rgb, out var error)) throw new InvalidDataException(error);
            using var output = new MemoryStream();
            new ImageWriter().WriteJpg(rgb!, EncodedImageDecoder.Columns, EncodedImageDecoder.Rows,
                                       StbImageWriteSharp.ColorComponents.RedGreenBlue, output, EncodedImageDecoder.SaveQuality);
            return output.ToArray();
        }
        return Encoding == MiniJpeg.EncodingJpegMinimizedGray ? Jpeg : RawPayload;
    }

    /// <summary>Writes <see cref="PresentationJpeg"/>.</summary>
    public void Save(string path) => File.WriteAllBytes(path, PresentationJpeg());
    public override string ToString() =>
        $"CameraFrame #{ImageId} {Width}x{Height} {(IsColor ? "colour" : "gray")} chunks={ChunkCount} " +
        $"jpeg={Jpeg.Length}B{(IsWarmUp ? " (warm-up, torn)" : "")}";
}

// fidelity: M3-001, M3-018, M3-020
/// <summary>
/// <c>EncodedImage::DecodeImageGray</c> and <c>DecodeImageRGB</c> (M3 inventory A7..A11, rows J1..J115): the live entry is
/// <see cref="CameraFrame.TryDecodeGray"/> / <see cref="CameraFrame.TryDecodeRgb"/>, which hand the frame to
/// <see cref="Cozmo.Robot.Vision.Jpeg.EncodedImageDecode"/> (the engine's dispatch around OpenCV: tbh 0x004F2898 and 0x004F21AE).
///
/// <list type="bullet">
/// <item><b>IsColor (I1, I2; tbb 0x004F2110).</b> 1, 5, 8 false; 2, 3, 4, 6, 7 true; above 8 true; encoding 0 takes
/// the VERIFY-failure path (<c>sVerifyFailedReturnFalse</c> 0x004F2130) and logs <c>VERIFY(false): NoneImageEncoding</c>
/// on the <c>EncodedImage.IsColor.UnsupportedImageEncoding</c> channel, and is false.</item>
/// <item><b>Gray (Y0..Y8; <c>DecodeImageHelper&lt;Image&gt;</c> 0x004F287C).</b> 1: the payload's <c>rows*cols</c> bytes copied;
/// 2: <c>rows*cols*3</c> bytes converted with cvtColor code 7; 5, 6: <c>imdecode(flags 0)</c>; 7: the same, then 160 zero columns
/// left and right; 8: the reconstructed gray JPEG decoded; 9: the half-width colour JPEG decoded to gray and resized to
/// 320 x 240; 0, 3, 4 and 10..255 take the <c>EncodedImage.DecodeImageRGB.UnsupportedEncoding</c> default.</item>
/// <item><b>RGB (Z0..Z8; <c>DecodeImageHelper&lt;ImageRGB&gt;</c> 0x004F2184).</b> 1: gray replicated (cvtColor code 8); 2: a
/// straight copy; 5, 6: <c>imdecode(flags 1)</c> then cvtColor code 4; 7: the same plus the 160-column border; 8: the gray JPEG
/// decoded as colour; 9: the half-width colour JPEG decoded and resized.</item>
/// <item><b>Check (A11, J38).</b> The result must be EncodedImage+0x18 rows by +0x14 columns (240 x 320, the only geometry
/// AddChunk accepts), otherwise BadDecode.</item>
/// </list>
/// The JPEG decode is the shipped libopencv_imgcodecs JpegDecoder (libjpeg 9) ported in <c>Vision/Jpeg</c>, the resize and the
/// BGR2RGB swap are the shipped libopencv_imgproc ones; none of it uses StbImageSharp any more. The raw cases read
/// <c>rows*cols</c> (<c>*3</c>) bytes from the vector start with no length check (G2, Y2, Y3, Z6, Z7); the engine's missing
/// bytes are stale or uninitialised heap, which no shipped artifact can derive, so this stack applies policy M3-037 (SD2).
/// MISSING: M11-058 | the disposition of a cv::Exception (empty JPEG vector, J114/J115) by the engine's caller, which the rows
/// leave to M11-058; it is reported here (SteppedBehavior.ReportMissing and the failed decode) carrying the shipped OpenCV text. The rendering of a NULL <c>%s</c>
/// (EnumToString above 9) is the phone's printf and is not in the inventory.
/// </summary>
public static class EncodedImageDecoder
{
    /// <summary>The only geometry the engine accepts: 240 rows (+0x18), 320 columns (+0x14) (R2, A11).</summary>
    public const int Rows = 240, Columns = 320;

    /// <summary><c>ImageRGB::Save(path, 90)</c> (A25, <c>movs r2,#0x5a</c>).</summary>
    public const int SaveQuality = 90;

    /// <summary>cv::INTER_LINEAR, the ResizeMethod value 1 the decode passes (A10).</summary>
    public const int InterLinear = 1;

    // fidelity: M3-018
    /// <summary>
    /// <c>EncodedImage::IsColor</c> (I1, I2; tbb table 0x004F2110, base 0x004F210C): true for 2, 3, 4, 6, 7 and any
    /// value above 8; false for 1, 5 and 8. Encoding 0 goes to the VERIFY-failure path at 0x004F2120
    /// (<c>sVerifyFailedReturnFalse</c> 0x004F2130), which formats <c>"VERIFY(%s): %s"</c> with <c>"false"</c> and
    /// <c>EnumToString(0) = "NoneImageEncoding"</c> and leaves the return register 0. It does not abort or trap.
    /// The exact text the engine logs is <c>"VERIFY(false): NoneImageEncoding"</c>; it is passed to
    /// <paramref name="log"/> when the decoder has a log seam.
    /// </summary>
    public static bool IsColor(byte encoding, Action<string>? log = null, SourceLogSink? sourceLog = null)
    {
        if (encoding > 8) return true;
        switch (encoding)
        {
            case 0:
                log?.Invoke("VERIFY(false): NoneImageEncoding");
                return false;
            case 2 or 3 or 4 or 6 or 7:
                return true;
            default:                                  // 1, 5, 8
                return false;
        }
    }

    // fidelity: M3-001
    /// <summary>
    /// <c>EncodedImage::DecodeImageGray</c> = <c>DecodeImageHelper&lt;Image&gt;</c> (Y0..Y8). See the class summary.
    /// </summary>
    public static bool TryDecodeGray(CameraFrame f, out GrayImage? image, out string? error, Action<string>? log = null, SourceLogSink? sourceLog = null)
    {
        var r=DecodeForCache(f,false,log,sourceLog);
        image=r.Image is {IsEmpty:false} m?new GrayImage(m.Cols,m.Rows,m.Data):null;
        error=r.Error;return r.Ok;
    }

    // fidelity: M3-018
    public static bool TryDecodeRgb(CameraFrame f, out byte[]? rgb, out string? error, Action<string>? log = null, SourceLogSink? sourceLog = null)
    {
        var r=DecodeForCache(f,true,log,sourceLog);
        rgb=r.Image?.Data;error=r.Error;return r.Ok;
    }

    // One helper dispatch for public decode and the native ImageCache-reset caller, including nonzero Results.
    internal static Cozmo.Robot.Vision.Jpeg.EncodedImageDecodeResult DecodeForCache(CameraFrame f,bool color,Action<string>? log,SourceLogSink? sourceLog)
    {
        if(EmptyMiniReconstruction(f))
        {PolicyFail(log,out var error);return new(){Ok=false,Error=error};}
        return color?Cozmo.Robot.Vision.Jpeg.EncodedImageDecode.DecodeRgb(f.Encoding,f.RawPayload,f.Jpeg,f.Height,f.Width,log,sourceLog)
            :Cozmo.Robot.Vision.Jpeg.EncodedImageDecode.DecodeGray(f.Encoding,f.RawPayload,f.Jpeg,f.Height,f.Width,log,sourceLog);
    }

    // fidelity: M3-020
    /// <summary>Policy M3-020: an empty or all-0xFF mini payload gives no reconstruction (the engine reads data[-1]); it is a decode failure.</summary>
    private static bool EmptyMiniReconstruction(CameraFrame f)
        => f.Jpeg.Length == 0 && f.Encoding is MiniJpeg.EncodingJpegMinimizedGray or MiniJpeg.EncodingJpegMinimizedColor;

    // fidelity: M3-020 (the visible line is part of the policy record)
    private const string EmptyMiniMessage = "EncodedImage.Decode: empty payload (policy M3-020)";

    // The policy failure is not an engine log line (the engine reads data[-1] here); it is reported through the same sink as a warning so that the
    // policy is visible when it fires, and returned as the failure text.
    private static bool PolicyFail(Action<string>? log, out string? error)
    {
        log?.Invoke("warning: " + EmptyMiniMessage);
        return Fail(EmptyMiniMessage, out error);
    }

    private static bool Fail(string why, out string? error) { error = why; return false; }
}

/// <summary>
/// Reassembles <see cref="ImageChunk"/> messages into complete frames and rebuilds a decodable JPEG.
///
/// The robot sends "minimized" JPEG (official ImageEncoding 8 = JPEGMinimizedGray, 9 = JPEGMinimizedColor):
/// the entire JFIF header is stripped, and the 0x00 that JPEG requires after every 0xFF in entropy-coded
/// data is removed. The first payload byte is not entropy data at all: it is a flag saying whether the
/// frame is colour. Restoring a frame therefore means prepending the fixed header the encoder used,
/// patching the height/width into it, dropping that first byte, re-inserting a 0x00 after each 0xFF and
/// appending the end-of-image marker (<see cref="MiniJpeg"/>).
/// </summary>
public sealed class CozmoCamera
{
    /// <summary>
    /// The largest chunk payload the engine will take: <c>cmp.w r1, #0x4b0</c> at 0x004F1CF0, warning
    /// "EncodedImage.AddChunk.ChunkTooBig", "Expecting chunks of size no more than %d, got %zu." A chunk
    /// over it is thrown away where it stands, before any bookkeeping, so the next chunk is out of order.
    /// </summary>
    public const int MaxChunkBytes = 0x4B0;

    /// <summary>
    /// The only resolution <c>AddChunk</c> accepts: <c>cmp r0, #4</c> at 0x004F1D4E, after which it writes
    /// 320 x 240 into the image (<c>movs r0, #0xf0</c>, <c>mov.w r1, #0x140</c>). Anything else warns with
    /// the resolution name from <c>EnumToString(ImageResolution)</c> and the chunk is dropped.
    /// </summary>
    public const int Resolution = 4;

    /// <summary>
    /// What the engine reserves for one image: <c>reserve(0x38400)</c> at 0x004F1DA6, 320 * 240 * 3. Kept
    /// as a note - nothing here needs to preallocate.
    /// </summary>
    public const int ReserveBytes = 0x38400;

    // fidelity: M3-005
    /// <summary>
    /// At most this many completed images per event time go on to vision (A3): HandleImageChunk keys the counter at
    /// RobotToEngineImplMessaging+0x128 to the event time against +0x130; a new time zeroes it, and within the same time
    /// the counter is incremented and the image passes while it is below 3. The 4th and later are dropped with
    /// "Ignoring %dth image (with t=%u) received during basestation tick at %fsec".
    /// </summary>
    public const int MaxImagesPerTick = 3;

    /// <summary>R10: the constructor's image id, 0xFFFFFFFF (0x004F1A8A..0x004F1A8E).</summary>
    public const uint NoImageId = 0xFFFFFFFF;

    private readonly Dictionary<uint, (float, float, float)> _imu = new();
    /// <summary>Reassembly runs on the engine's dispatch thread while callers may restart it.</summary>
    private readonly object _gate = new();

    // The engine's EncodedImage, field for field (M2 inventory App. C §3): the image id it is collecting (+0x1C,
    // 0xFFFFFFFF from the constructor), whether that image is still valid (+0x22), the chunk id it expects next
    // (+0x21), how many chunks it has taken (+0x23), the encoding it settled on (+0x20), the current and previous
    // timestamps (+0xC and +0x10) and the geometry (+0x14, +0x18).
    private readonly List<byte> _buffer = new();
    private uint _imageId = NoImageId;
    private bool _valid;
    /// <summary>Whether the image in hand was already handed out, so it is finished rather than abandoned (diagnostics).</summary>
    private bool _delivered;
    private byte _expectedChunk;
    private byte _chunksTaken;
    private byte _encoding;
    private uint _timestamp, _previousTimestamp;
    private int _width, _height;
    // A3: the per-event-time counter (+0x128) and the time it is keyed to (+0x130)
    private int _imagesThisTick;
    private double _tickTime = double.NaN;
    // fidelity: M1-061 — synchronous Impl event-time store, separate from this camera's NaN cap key.
    internal Action<double>? CompletedImageEventTime;

    /// <summary>Raised once per complete frame.</summary>
    public event Action<CameraFrame>? FrameReceived;
    /// <summary>Raised when a frame had to be abandoned (missing or out-of-order chunks).</summary>
    public event Action<uint, string>? FrameDropped;
    /// <summary>
    /// The frames handed on to vision (<c>VisionComponent::SetNextImage</c>, A3, H4): every completed frame except the
    /// 4th and later of one event time (<see cref="MaxImagesPerTick"/>). Raised after <see cref="FrameReceived"/>.
    /// </summary>
    public event Action<CameraFrame>? FrameForVision;
    /// <summary>The camera's warnings (the per-tick cap).</summary>
    public event Action<string>? Log;
    internal SourceLogSink? SourceLog { get; set; }

    // fidelity: M3-002
    /// <summary>
    /// H1/A1: HandleImageChunk does nothing unless robot+0x29 (time synced, set by SyncTimeAck) is set (0x00535A7A).
    /// <see cref="CozmoRobot"/> points this at the engine's Robot; left null (a camera on its own) nothing is gated.
    /// </summary>
    public Func<bool>? TimeSynced { get; set; }

    // fidelity: M3-005
    /// <summary>
    /// The time of the event a chunk arrived in (A3: the double at [event+0]). <see cref="CozmoRobot"/> gives the
    /// engine tick's BaseStationTimer seconds, which every message dispatched in one tick shares. Left null (a camera
    /// on its own) the cap is not applied.
    /// </summary>
    public Func<double>? EventTime { get; set; }

    // fidelity: M3-004 — warm-up frames flagged and delivered (no engine discard).
    /// <summary>
    /// Frames to flag as warm-up after the camera is started (policy M3-004). The sensor takes about eleven frames
    /// to lock: until then every picture is torn. The engine has no such idea - it hands every image it reassembles
    /// to <c>VisionComponent::SetNextImage</c> - so these frames are flagged and still delivered.
    /// </summary>
    public int WarmUpFrames { get; set; } = 15;

    public CameraFrame? LastFrame { get; private set; }
    /// <summary>Frames completed since <see cref="Restart"/>, warm-up included.</summary>
    public int FrameIndex { get; private set; }
    /// <summary>True once the sensor has settled and frames are usable.</summary>
    public bool Settled => FrameIndex > WarmUpFrames;
    public int FramesCompleted { get; private set; }
    public int FramesDropped { get; private set; }
    public int ChunksReceived { get; private set; }
    /// <summary>Chunks thrown away for being larger than <see cref="MaxChunkBytes"/>.</summary>
    public int ChunksRejected { get; private set; }
    /// <summary>Chunks ignored because the robot was not time synced yet (A1).</summary>
    public int ChunksIgnoredBeforeSync { get; private set; }
    /// <summary>Completed frames not handed to vision because of the per-tick cap (A3).</summary>
    public int FramesOverTickCap { get; private set; }

    /// <summary>Call when the camera is (re)started, so the warm-up count begins again.</summary>
    public void Restart()
    {
        lock (_gate)
        {
            _imu.Clear();
            _buffer.Clear();
            _imageId = NoImageId;
            _valid = false;
            _delivered = false;
            _expectedChunk = 0;
            _chunksTaken = 0;
            _timestamp = _previousTimestamp = 0;
            FrameIndex = 0;
        }
    }

    // fidelity: M1-025, M1-015
    /// <summary>
    /// Back to the state right after construction, for a removed robot (CB33, CC26, CC27): no image in hand, no
    /// counts, no last frame. <see cref="WarmUpFrames"/>, <see cref="TimeSynced"/> and <see cref="EventTime"/> are the
    /// owner's settings and are kept, as are subscribers.
    /// </summary>
    // Robot's inline EncodedImage buffer is freed at 0x0051133A..0x0051134C.
    internal void RetireEncodedImageStorage()
    {
        lock (_gate)
        {
            _buffer.Clear();
            _valid = false;
        }
    }

    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            _imu.Clear();
            _buffer.Clear();
            _imageId = NoImageId;
            _valid = false;
            _delivered = false;
            _expectedChunk = 0;
            _chunksTaken = 0;
            _encoding = 0;
            _timestamp = _previousTimestamp = 0;
            _width = _height = 0;
            _imagesThisTick = 0;
            _tickTime = double.NaN;
            LastFrame = null;
            FrameIndex = 0;
            FramesCompleted = 0;
            FramesDropped = 0;
            ChunksReceived = 0;
            ChunksRejected = 0;
            ChunksIgnoredBeforeSync = 0;
            FramesOverTickCap = 0;
        }
    }

    /// <summary>Feed every robot message here; the camera ignores the ones it does not care about.</summary>
    public void Handle(RobotMessage m)
    {
        switch (m)
        {
            case ImageChunk c:
                // fidelity: M3-002
                if (TimeSynced is { } synced && !synced()) { lock (_gate) ChunksIgnoredBeforeSync++; break; }   // A1, H1
                Add(c);
                break;
            case ImageImuData d: lock (_gate) _imu[d.ImageId] = (d.RateX, d.RateY, d.RateZ); break;
        }
    }

    private void Add(ImageChunk c)
    {
        CameraFrame? completed;
        bool toVision = false;
        string? capWarning = null;
        var dropped = new List<(uint Id, string Why)>();
        var warnings = new List<string>();
        lock (_gate)
        {
            completed = AddLocked(c, dropped, warnings);
            if (completed is not null) toVision = PassesTickCapLocked(completed, out capWarning);
        }
        foreach (var d in dropped) FrameDropped?.Invoke(d.Id, d.Why);
        foreach (var w in warnings) Log?.Invoke(w);
        if (completed is null) return;
        FrameReceived?.Invoke(completed);
        if (capWarning is not null)
            SourceLogDispatch.Write(SourceLog,Log,EngineLogLevel.Warning,null,"RobotImplMessaging.HandleImageChunk",capWarning);
        if (toVision) FrameForVision?.Invoke(completed);
    }

    // fidelity: M3-005
    /// <summary>
    /// A3 (0x00535B0E, 0x00535B28..0x00535B52): a new event time zeroes the counter and the image passes; within the
    /// same time the counter is incremented and the image passes while it is below 3.
    /// </summary>
    private bool PassesTickCapLocked(CameraFrame f, out string? warning)
    {
        warning = null;
        if (EventTime is not { } time) return true;
        double t = time();
        CompletedImageEventTime?.Invoke(t);
        if (t != _tickTime)
        {
            _tickTime = t;
            _imagesThisTick = 0;
            return true;
        }
        _imagesThisTick++;
        if (_imagesThisTick < MaxImagesPerTick) return true;
        FramesOverTickCap++;
        // 0x00535B4A..0x00535B6C passes the stored incremented counter (not one
        // more), ImageChunk+0 timestamp and the event's f64 tick time to sWarningF.
        warning = FormattableString.Invariant($"Ignoring {_imagesThisTick}th image (with t={f.Timestamp}) received during basestation tick at {t:F6}sec");
        return false;
    }

    // fidelity: M3-002
    /// <summary>
    /// <c>EncodedImage::AddChunk</c> 0x004F1CE0, step for step (M2 inventory App. C R1..R10).
    ///
    /// One image is collected at a time. A chunk whose image id differs from the one in hand starts a new image there
    /// and then (R2): the id is stored first, then the resolution is checked; a non-QVGA resolution returns with
    /// nothing else reset (R3). A new QVGA image is valid only if its first chunk is chunk 0, and its encoding is the
    /// chunk's own except that JPEGMinimizedGray with a non-zero first payload byte is JPEGMinimizedColor (A14).
    /// Every accepted chunk must carry the id the image expects, or the image is invalidated (R4..R6). The last
    /// chunk is the one with <c>chunkCount - 1 == chunkId</c> in int arithmetic, so a count of 0 never completes
    /// (R7, R10); on it the u8 counter must equal the count, then the timestamps move (even when the check that
    /// follows fails) and a previous timestamp above the current one invalidates (R7). Data is appended only while
    /// the image is valid (R8). The constructor's id 0xFFFFFFFF means a first chunk carrying that id takes the
    /// same-image path with the image invalid (R10).
    /// </summary>
    private CameraFrame? AddLocked(ImageChunk c, List<(uint Id, string Why)> dropped, List<string> warnings)
    {
        ChunksReceived++;
        if (c.Data.Length > MaxChunkBytes)
        {
            // R1 ChunkTooBig: the chunk is refused before any bookkeeping, which leaves the image expecting
            // this chunk id, so the next one is out of order and takes the image down with it.
            ChunksRejected++;
            dropped.Add((c.ImageId, $"chunk of {c.Data.Length} bytes, more than {MaxChunkBytes}"));
            return null;
        }

        if (c.ImageId != _imageId)
        {
            if (_valid && !_delivered && _chunksTaken > 0)
            {
                FramesDropped++;
                dropped.Add((_imageId, "superseded before all chunks arrived"));
            }
            _imageId = c.ImageId;
            if (c.ImageResolution != Resolution)
            {
                // R3: the new id is recorded and nothing else is touched
                dropped.Add((c.ImageId, $"resolution {c.ImageResolution}, and the engine only takes {Resolution}"));
                return null;
            }
            (_width, _height) = (EncodedImageDecoder.Columns, EncodedImageDecoder.Rows);
            _valid = c.ChunkId == 0;
            _delivered = false;
            _expectedChunk = 0;
            _chunksTaken = 0;
            _encoding = (byte)c.ImageEncoding;
            if (_encoding == MiniJpeg.EncodingJpegMinimizedGray && c.Data.Length > 0 && c.Data[0] != 0)
                _encoding = MiniJpeg.EncodingJpegMinimizedColor;
            _buffer.Clear();
        }

        if (c.ChunkId != _expectedChunk)
            Invalidate(dropped, $"chunk {c.ChunkId} arrived where chunk {_expectedChunk} was expected");
        _expectedChunk = (byte)(c.ChunkId + 1);
        _chunksTaken++;

        bool isLast = c.ImageChunkCount - 1 == c.ChunkId;     // R7, R10: int arithmetic, a count of 0 never completes
        if (isLast)
        {
            if (_chunksTaken != c.ImageChunkCount)
                Invalidate(dropped, $"expected {c.ImageChunkCount} chunks, received {_chunksTaken}");
            else
            {
                _previousTimestamp = _timestamp;
                _timestamp = c.FrameTimestamp;
                if (_previousTimestamp > _timestamp)
                    Invalidate(dropped, $"timestamp {_timestamp} is behind the previous {_previousTimestamp}");
            }
        }

        if (!_valid) return null;                          // invalidated: the data is not even kept
        _buffer.AddRange(c.Data);
        if (!isLast) return null;

        var payload = _buffer.ToArray();
        bool halfWidth = _encoding == MiniJpeg.EncodingJpegMinimizedColor;
        int jpegWidth = halfWidth ? _width / 2 : _width;
        var frame = new CameraFrame
        {
            ImageId = _imageId, Timestamp = _timestamp, Width = _width, Height = _height,
            Encoding = _encoding, Resolution = (byte)c.ImageResolution,
            // fidelity: M3-018
            // The encoding flag is computed here, but the engine's VERIFY log for encoding 0 is emitted at
            // the IsColor call in VisionSystem::Update (0x006B4B7C), not when the frame is assembled.
            IsColor = EncodedImageDecoder.IsColor(_encoding), JpegWidth = jpegWidth,
            StreamMarker = payload.Length > 1 ? payload[1] : (byte)0,
            FrameIndex = FrameIndex, IsWarmUp = FrameIndex < WarmUpFrames,
            ChunkCount = c.ImageChunkCount, RawPayload = payload,
            Jpeg = MiniJpeg.ToJpeg(payload, jpegWidth, _height, _encoding),
        };
        if (_imu.Remove(_imageId, out var g)) frame.GyroRates = g;
        _delivered = true;
        FrameIndex++;
        LastFrame = frame;
        FramesCompleted++;
        return frame;
    }

    /// <summary>Takes the image out of play, once, the way each of the engine's warnings clears +0x22.</summary>
    private void Invalidate(List<(uint Id, string Why)> dropped, string why)
    {
        if (!_valid) return;
        _valid = false;
        FramesDropped++;
        dropped.Add((_imageId, why));
    }
}

/// <summary>The CurrentCameraParams the engine broadcasts to the game after SetCameraSettings (A20): {gain, exposure, auto-exposure}.</summary>
public readonly record struct CurrentCameraParams(float Gain, ushort ExposureMs, bool AutoExposureEnabled);

// fidelity: M3-019, M3-021, M3-022, M3-023
/// <summary>
/// The parts of the engine's VisionComponent and VisionSystem that the device layer owns: the camera's exposure and
/// gain limits and settings (M3-021), the colour flag (M3-023), and the connection-time steps (M3-019, M3-022) that
/// read the robot's calibration and enable vision. The vision gates, the mailbox and auto-exposure are M11's (MD5).
/// </summary>
public sealed partial class CameraSettings
{
    // fidelity: M11-035
    /// <summary>VisionComponent+0xE8 (0x006527A2): previous consumed result during handlers, current result after their tail (0x006549AA).</summary>
    public uint LastProcessedImageTimestamp { get; internal set; }
    /// <summary>VisionSystem constructor (1a, A21; 0x006B002A..0x006B004A): max exposure 66 ms (+0x88).</summary>
    public const ushort ConstructorMaxExposureMs = 66;
    /// <summary>Min exposure 1 ms (+0x8C).</summary>
    public const ushort ConstructorMinExposureMs = 1;
    /// <summary>Min gain 0.1 (+0x90).</summary>
    public const float ConstructorMinGain = 0.1f;
    /// <summary>Max gain 4.0 (+0x94).</summary>
    public const float ConstructorMaxGain = 4.0f;
    /// <summary>Current exposure 16 ms (+0x98).</summary>
    public const ushort ConstructorExposureMs = 16;
    /// <summary>Current gain 2.0 (+0x9C).</summary>
    public const float ConstructorGain = 2.0f;
    /// <summary>The min gain SetCameraExposureParams is given on DefaultCameraParams (1k): 0.1f.</summary>
    public const float DefaultParamsMinGain = 0.1f;

    /// <summary>
    /// The initial exposure (.data 0x01051054, 1f): .data-initialised to 16, and overwritten by VisionComponent::Init
    /// from vision_config.json ImageQuality.InitialExposureTime_ms, which the shipped file sets to 16. This stack does
    /// exposes this compiled constant for callers; the component config prefix writes ConfiguredInitialExposureTimeMs.
    /// </summary>
    public const ushort InitialExposureTimeMs = 16;
    // fidelity: M11-059 — global0x01051054, compiled16 then component config read.
    internal static ushort ConfiguredInitialExposureTimeMs=InitialExposureTimeMs;

    /// <summary>The NV calibration size check: MakeWordAligned(CameraCalibration::Size()) = 56 (A17, 1j).</summary>
    public const int CalibrationBytes = (Vision.CameraCalibration.WireSize + 3) & ~3;

    /// <summary>
    /// The READ length for <c>NVEntry_CameraCalib</c>: 1, the factory size table's value for the tag
    /// (<c>_maxFactoryEntrySizeTable</c>, M3-027; PROJECT_STATE's NV finding, contradicting M11-011's 1024). The
    /// component computes it from the tag now, so this is documentation of the value, not an argument.
    /// </summary>
    public const int CalibrationReadLength = 1;

    private readonly CozmoRobot _robot;
    private readonly Func<RobotMessage, bool> _send;
    private readonly object _gate = new();
    /// <summary>The body hardware version (mfgId word 1, the engine Robot's +0x24); -1 until the connection response.</summary>
    private int _bodyHwVersion = -1;

    internal CameraSettings(CozmoRobot robot, Func<RobotMessage, bool> send)
    {
        _robot = robot;
        _send = send;
    }

    /// <summary>VisionSystem +0x88.</summary>
    public int MaxExposureMs { get; private set; } = ConstructorMaxExposureMs;
    /// <summary>VisionSystem +0x8C.</summary>
    public int MinExposureMs { get; private set; } = ConstructorMinExposureMs;
    /// <summary>VisionSystem +0x90.</summary>
    public float MinGain { get; private set; } = ConstructorMinGain;
    /// <summary>VisionSystem +0x94.</summary>
    public float MaxGain { get; private set; } = ConstructorMaxGain;
    /// <summary>VisionSystem +0x98: written only by VisionSystem::Update from the pending params (1d, M11).</summary>
    public int CurrentExposureMs { get; private set; } = ConstructorExposureMs;
    /// <summary>VisionSystem +0x9C (1d, M11).</summary>
    public float CurrentGain { get; private set; } = ConstructorGain;
    /// <summary>
    /// VisionSystem +0xA0..+0xA8: the params SetNextCameraParams queued (1d). Applying them to the current exposure
    /// and gain is VisionSystem::Update's M11-060 consumer, before CLAHE and mode dispatch.
    /// </summary>
    private bool _nextCameraParamsPending;
    private int _nextExposureMs;
    private float _nextGain;
    public (int ExposureMs, float Gain)? NextCameraParams
    {
        get => _nextCameraParamsPending ? (_nextExposureMs,_nextGain) : null;
        private set
        {
            if(value is {} pair) { _nextGain=pair.Gain;_nextExposureMs=pair.ExposureMs;_nextCameraParamsPending=true; }
            else _nextCameraParamsPending=false;
        }
    }
    /// <summary>The gamma table the last DefaultCameraParams gave SetGammaTable (17 bytes; its use is M11's ImagingPipeline).</summary>
    public byte[] GammaTable { get; private set; } = Array.Empty<byte>();
    /// <summary>VisionComponent +0x329: auto-exposure, 1 from the constructor (1n: <c>strh #0x100</c> at +0x328).</summary>
    public bool AutoExposureEnabled { get; private set; } = true;
    // fidelity: M11-059
    /// <summary>
    /// VisionSystem::IsInitialized (1g; 0x006B2CD6: <c>ldrb r0,[r0,#0x58]</c>), which HandleDefaultCameraParams reads at
    /// 0x00657CA8..0x00657CB0 (<c>ldr r0,[r5,#0x1c]; blx 0x006B2CD6; beq 0x00657D62</c>). The worker flag +0x58 is
    /// cleared when VisionSystem::Init is entered (0x006B0674..0x006B067C) and set only by its tail (0x006B141A); here it
    /// is the current owner's <see cref="Vision.NativeVisionInitialization.Initialized"/>, not ComponentInitialized
    /// (VisionComponent +0x10). False when the flag is clear and also when this stack cannot know it;
    /// <see cref="VisionSystemInitializedKnown"/> tells those apart.
    /// </summary>
    public bool VisionSystemInitialized => VisionSystemInitializedKnown == true;
    /// <summary>
    /// The current owner's worker flag, or null when the stack cannot know it (no Robot owner, a destroying owner, no
    /// VisionSystem, or an Init whose outcome the stack could not establish). Null is never answered as true.
    /// </summary>
    internal bool? VisionSystemInitializedKnown
    {
        get
        {
            var owner = _robot.Engine.Robot;
            if (owner is null || owner.Lifetime.Destroying) return null;
            return _robot.NativeVisionWorkerInitialized(owner);
        }
    }
    /// <summary>VisionComponent +0x32A: the colour flag (A24, 3a), 0 from the constructor (0x00650180).</summary>
    public bool ColorImagesEnabled { get; private set; }
    /// <summary>VisionComponent +0x48: 0 from the constructor (2a); set to 1 only by the NV calibration callback, on every path (1j, 2d).</summary>
    public bool VisionEnabled { get; private set; }
    /// <summary>The calibration the NV read installed (SetCameraCalibration, 1j), or null.</summary>
    public Vision.CameraCalibration? Calibration { get; private set; }
    /// <summary>The body hardware version from the last connection (mfgId word 1, the engine Robot's +0x24); -1 before one.</summary>
    public int BodyHwVersion { get { lock (_gate) return _bodyHwVersion; } }

    /// <summary>The NV callback installed a calibration (1j success path).</summary>
    public event Action<Vision.CameraCalibration>? CalibrationInstalled;
    internal event Action<EngineRobot, Vision.CameraCalibration>? NativeCalibrationInstalled;
    /// <summary>The NV callback set vision enabled (1j, all three paths).</summary>
    public event Action? VisionEnabledSet;
    /// <summary>The CurrentCameraParams broadcast to the game after a SetCameraSettings that sent (A20).</summary>
    public event Action<CurrentCameraParams>? CurrentCameraParamsChanged;
    /// <summary>The engine log lines of these steps.</summary>
    public event Action<string>? Log;

    // fidelity: M3-016 — the robot's colour frames after EnableColorImages are HARDWARE_ONLY (M3M4-HW bundles).
    // fidelity: M3-023
    /// <summary>
    /// VisionComponent::EnableColorImages (A24, 3a; 0x006582CC..0x00658314): stores the flag at +0x32A and sends
    /// EnableColorImages {enable}, reliable, not hot. It is never sent at connection. Nothing in vision reads the
    /// flag: decoding follows each image's encoding (3b).
    /// </summary>
    public void EnableColorImages(bool enable)
    {
        using var execution=_robot.Engine.Options.C2.MarkerGray ? _robot.Engine.EnterSynchronousOwner() : null;
        Interlocked.Increment(ref _colorRequestGeneration);
        SendColorMode(enable);
    }

    // Native 0x006582CC..0x00658314 writes the color byte and sends 0x66.
    // The C2 scope uses precisely this packet, without changing exposure or vision modes.
    private bool SendColorMode(bool enable)
    {
        ColorImagesEnabled = enable;
        return _send(new Protocol.EnableColorImages { Enable = enable });
    }

    // fidelity: M3-021
    /// <summary>
    /// VisionComponent::SetCameraSettings (A20, 1l): only when IsExposureValid (<c>min &lt;= e &lt;= max</c>, else the
    /// warning "Exposure %dms not in range") and IsGainValid (<c>minGain &lt;= g &lt;= maxGain</c>, NaN invalid), it
    /// sends SetCameraParams {f32 gain, u16 exposure, false} reliable, not hot, queues SetNextCameraParams(e, g) and
    /// broadcasts CurrentCameraParams {g, e, auto-exposure}. Returns whether it sent. VizManager::SendCameraInfo is
    /// the engine's visualiser and has no counterpart here.
    /// </summary>
    public bool SetCameraSettings(ushort exposureMs, float gain)
        => _robot.Engine.InvokeCameraRequest(()=>SetCameraSettings((int)exposureMs,gain));

    internal bool SetCameraSettings(int exposureMs, float gain)
    {
        int min, max; float minGain, maxGain;
        lock (_gate) { min = MinExposureMs; max = MaxExposureMs; minGain = MinGain; maxGain = MaxGain; }
        if (!(max >= exposureMs && min <= exposureMs))
        {
            Emit(EngineLogLevel.Warning, null, "VisionSystem.IsExposureValid.OOR", $"Exposure {exposureMs}ms not in range {min}ms to {max}ms");
            return false;
        }
        if (!(gain >= minGain && gain <= maxGain))
        {
            Emit(EngineLogLevel.Warning, null, "VisionSystem.IsGainValid.OOR", $"Gain {F(gain, 6)} not in range {F(minGain, 6)} to {F(maxGain, 6)}");
            return false;
        }
        Emit(EngineLogLevel.Info, "VisionComponent", "VisionComponent.SetCameraSettings", $"Exp:{exposureMs}ms Gain:{F(gain, 6)}");
        _send(new SetCameraParams { Gain = gain, ExposureMs = unchecked((ushort)exposureMs), AutoExposureEnabled = false });
        SetNextCameraParams(exposureMs, gain);
        CurrentCameraParams info;
        lock (_gate) info = new CurrentCameraParams(gain, unchecked((ushort)exposureMs), AutoExposureEnabled);
        if(_robot.Engine.Robot?.HasExternalInterface==true)
        {
            var body=new CladWriter().F32(info.Gain).U16(info.ExposureMs).U8(info.AutoExposureEnabled?(byte)1:(byte)0).ToArray();
            _robot.Engine.DeliverAnimationReportToApp(0x2F,body,_robot.Engine.CaptureAppEvent(CurrentCameraParamsChanged,info));
            _robot.Engine.AnimationMessages.Deliver(0x2F,true,info);
        }
        return true;
    }

    /// <summary>VisionSystem::SetNextCameraParams (1d): queues the params; warns for a still-pending request before overwriting its payload (M11-060).</summary>
    private static string F(double value, int digits) => double.IsNaN(value) ? "nan" : double.IsPositiveInfinity(value) ? "inf" : double.IsNegativeInfinity(value) ? "-inf" : value.ToString("F" + digits, System.Globalization.CultureInfo.InvariantCulture);

    // fidelity: M11-060
    private void SetNextCameraParams(int exposureMs, float gain)
    {
        // OV15-17 manager decision: these native words have no lock/barrier between producer and consumer.
        if(_nextCameraParamsPending)
            Emit(EngineLogLevel.Warning,null,"VisionSystem.SetNextCameraParams.OverwritingPreviousParams",
                $"Params already requested ({_nextExposureMs}ms,{F(_nextGain,2)}) but not sent. Replacing with ({exposureMs}ms,{F(gain,2)})");
        _nextGain=gain;
        _nextExposureMs=exposureMs;
        _nextCameraParamsPending=true;
    }

    // fidelity: M3-021, M11-059
    /// <summary>
    /// VisionComponent::HandleDefaultCameraParams (A19, 1k; 0x00657CA0..0x00657D34), with no time-sync gate
    /// (0x00537114..0x0053712A). It needs VisionSystem::IsInitialized (0x00657CA8..0x00657CB0; the not-initialized tail
    /// 0x00657D62..0x00657DA0 logs NotInitialized at 0x00657D72, joins the error tail at 0x00657DE4 and sends nothing);
    /// the initial exposure (16) must lie in
    /// [msg+8, msg+0xA], otherwise BadInitialExposureTime and nothing more. Then SetCameraSettings(16, gain = f32
    /// msg+4) first, against the limits in force (the constructor's on the first message), and only after it
    /// SetCameraExposureParams(16, min msg+8, max msg+0xA, gain msg+4, minGain 0.1, maxGain f32 msg+0, gamma msg+0xC):
    /// max at +0x88, min at +0x8C (1 when 0 or less), the gains at +0x90/+0x94, SetGammaTable, then
    /// SetNextCameraParams(16, gain) (A22, 1c). Its SetFailed error path is unreachable (1m).
    /// </summary>
    internal void Handle(DefaultCameraParams m)
    {
        // 0x00657CA8..0x00657CB0: ldr r0,[r5,#0x1c]; blx VisionSystem::IsInitialized (0x006B2CD6, +0x58); beq 0x00657D62.
        bool? initialized = VisionSystemInitializedKnown;
        if (initialized is null)
            Behavior.SteppedBehavior.ReportMissing("M11-059 | VisionComponent::HandleDefaultCameraParams: this stack cannot establish VisionSystem::IsInitialized (+0x58) for the current owner (no Robot owner, no VisionSystem, or an Init whose outcome is unknown); it takes the NotInitialized branch and sends nothing. That is a stack limitation, not the engine's behaviour");
        if (initialized != true)
        {
            // 0x00657D62..0x00657DA0: sErrorF NotInitialized (0x00657D72), then the error tail at 0x00657DE4; SetCameraSettings,
            // SetCameraExposureParams and SetNextCameraParams are never reached.
            Emit(EngineLogLevel.Error, null, "VisionComponent.HandleDefaultCameraParams.NotInitialized", "");
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            return;
        }
        ushort min = m.Field2, max = m.Field3;
        if (!(min <= ConfiguredInitialExposureTimeMs && ConfiguredInitialExposureTimeMs <= max))
        {
            Emit(EngineLogLevel.Error, null, "VisionComponent.HandleDefaultCameraParams.BadInitialExposureTime", $"Initial exp time {ConfiguredInitialExposureTimeMs}ms outside range [{min},{max}]");
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            return;
        }
        SetCameraSettings(ConfiguredInitialExposureTimeMs, m.Field1);
        // 0x006B938A..0x006B93A0: SetGammaTable precedes the zero-minimum diagnostic.
        lock (_gate) GammaTable = (byte[])m.Field4.Clone();
        if (min == 0) Emit(EngineLogLevel.Debug, "VisionSystem", "VisionSystem.SetCameraExposureParams.ZeroMinExposureTime", "Will use 1.");
        lock (_gate)
        {
            // 13.6: SetGammaTable 0x0085F594..0x0085F5B6 always returns 0; BadGammaCurve is unreachable.
            MaxExposureMs = max;
            MinExposureMs = min <= 0 ? 1 : min;
            MinGain = DefaultParamsMinGain;
            MaxGain = m.Field0;
        }
        SetNextCameraParams(ConfiguredInitialExposureTimeMs, m.Field1);
        Emit(EngineLogLevel.Info, "VisionSystem", "VisionSystem.SetCameraExposureParams.Success", $"Current Gain:{ConfiguredInitialExposureTimeMs}ms Limits:[{min} {max}], Current Exposure:{F(m.Field1, 3)} Limits:[{F(DefaultParamsMinGain, 3)} {F(m.Field0, 3)}]");
    }

    // fidelity: M3-019, M3-022
    /// <summary>
    /// VisionComponent's RobotConnectionResponse subscriber, for response 0 (1h, A17, A18; 0x006583BA..0x0065842C):
    /// it queues NVStorageComponent::Read(0x80000001, callback) first and then sends SetCameraParams, reliable, not
    /// hot. Policy M3-019 (MD1): the engine's f32 @0 and u16 @4 are stale stack bytes (1i), so this stack sends 0.0 and 0;
    /// the bool @6 is 1, as in the engine. The read goes through the robot's shared NV queue (M3-022), with
    /// <see cref="CalibrationReadLength"/> = 1 and READ; its callback runs when the read completes. Read only queues
    /// the request (M3-026), so the request goes out from NvStorage::Update after Gate A. The component computes
    /// <see cref="CalibrationReadLength"/> = 1 from the tag (M3-027). <paramref name="bodyHwVersion"/> is mfgId
    /// word 1, the engine Robot's +0x24, which the calibration callback's distortion rule reads.
    /// </summary>
    internal void OnRobotConnected(int bodyHwVersion)
    {
        var owner = _robot.Engine.Robot;
        if (owner is null || owner.Lifetime.Destroying)
        {
            Behavior.SteppedBehavior.ReportMissing("M3-022 camera calibration read: original Robot owner unavailable");
            return;
        }
        lock (_gate) _bodyHwVersion = bodyHwVersion;
        // 0x006583E2..0x006583FA queues the read before 0x00658414..0x0065842C sends SetCameraParams.
        _robot.Engine.NvStorage!.Read(Vision.CameraCalibration.NvEntryTag, result => OnCalibrationReadForOwner(owner, result));
        _send(new SetCameraParams { Gain = 0.0f, ExposureMs = 0, AutoExposureEnabled = true });
    }

    // fidelity: M3-022
    /// <summary>
    /// The NV callback (1j; 0x0065AB68): NVResult ≠ 0 logs "ReadCameraCalibration.Failed"; a size other than
    /// <see cref="CalibrationBytes"/> logs "SizeMismatch"; otherwise it unpacks and logs "…Recvd" with the received
    /// values (0x0065ACE8), then, when the body hardware version (robot+0x24, mfgId word 1) ≤ 6, logs
    /// "IgnoringDistCoeffs" (0x0065AD5A..0x0065AD9C) and zeroes the distortion coefficients, and installs the
    /// calibration (SetCameraCalibration, which starts processing). All three paths then set vision enabled
    /// (+0x48 = 1, 0x0065AE7E/0x0065AE80).
    /// </summary>
    private void OnCalibrationRead(NvResult r)
    {
        var owner = _robot.Engine.Robot;
        if (owner is null || owner.Lifetime.Destroying)
        {
            Behavior.SteppedBehavior.ReportMissing("M3-022 camera calibration callback: original Robot owner unavailable");
            return;
        }
        OnCalibrationReadForOwner(owner, r);
    }

    private void OnCalibrationReadForOwner(EngineRobot owner, NvResult r)
    {
        bool Current() => !owner.Lifetime.Destroying && ReferenceEquals(_robot.Engine.Robot, owner);
        if (!Current()) return;
        Vision.CameraCalibration? installed = null;
        lock (_gate)
        {
            if (!Current()) return;
            if (r.Result != 0) Emit(EngineLogLevel.Warning, null, "VisionComponent.ReadCameraCalibration.Failed", "");   // empty format (0xBE3F00, 0x0065AB7A)
            else if (r.Data.Length != CalibrationBytes)
                // "Expected %zu, got %zu" (0x0065AE50..0x0065AE58): r3 = MakeWordAligned(size) is compared with the blob size, which is the second arg.
                Emit(EngineLogLevel.Warning, null, "VisionComponent.ReadCameraCalibration.SizeMismatch", $"Expected {CalibrationBytes}, got {r.Data.Length}");
            else
            {
                installed = Vision.CameraCalibration.Unpack(r.Data);
                // 0x0065ACE8 logs the received struct before the <=6 check zeroes the distortion.
                Emit(EngineLogLevel.Info, "Unnamed", "VisionComponent.ReadCameraCalibration.Recvd", $"{RecvdText(installed)}");
                if (!Current()) return;
                if (_bodyHwVersion <= 6)
                {
                    Emit(EngineLogLevel.Info, "Unnamed", "VisionComponent.ReadCameraCalibration.IgnoringDistCoeffs", "");   // empty format (0xBE3F00)
                    if (!Current()) return;
                    installed = installed with { DistortionCoefficients = new double[8] };
                }
                if (!Current()) return;
                Calibration = installed;
            }
            if (!Current()) return;
        }
        // fidelity: M3-022
        // Order (0x0065AB68): SetCameraCalibration (0x0065ADE0; the install, which starts processing) runs first, and only then the
        // +0x48 store (0x0065AE80), on every path. The install reaches the retained detector; the readers of +0x48
        // (the image drop) remain M11-049's. The two events below are this stack's seam to them.
        if (installed is not null)
        {
            NativeCalibrationInstalled?.Invoke(owner, installed);
            if (!Current()) return;
            CalibrationInstalled?.Invoke(installed);
            if (!Current()) return;
        }
        lock (_gate) { if (!Current()) return; VisionEnabled = true; }
        if (!Current()) return;
        VisionEnabledSet?.Invoke();
    }

    // fidelity: M3-022, M4-032
    /// <summary>
    /// The Recvd format (0xBFE313) "Received new %dx%d camera calibration from robot. (fx: %f, fy: %f, cx: %f, cy: %f,
    /// distCoeffs: %s)" with its args (0x0065ACB2..0x0065AD20): %d = the u16 at struct +0x16 then the one at +0x14
    /// (columns, rows); %f = the float widened to double; %s = the ostream "[" a ", " b ... ", " h "]" of the eight floats
    /// (0x0065AC60..0x0065ACAE), each through the libc++ operator&lt;&lt;(float) (%g, precision 6; LibcxxPrintf). The %f
    /// rendering is the phone libc's printf (a boundary); fixed with six decimals.
    /// </summary>
    internal static string RecvdText(Vision.CameraCalibration c)
    {
        static string F(double v) => double.IsNaN(v) ? "nan" : double.IsInfinity(v) ? (v < 0 ? "-inf" : "inf")
            : v.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        var d = new string[8];
        for (int i = 0; i < 8; i++) d[i] = LibcxxPrintf.FormatFloat((float)c.DistortionCoefficients[i]);
        return $"Received new {c.Columns}x{c.Rows} camera calibration from robot. (fx: {F((float)c.FocalLengthX)}, fy: {F((float)c.FocalLengthY)}, " +
               $"cx: {F((float)c.CenterX)}, cy: {F((float)c.CenterY)}, distCoeffs: [{string.Join(", ", d)}])";
    }

    internal event Action<EngineLogLevel, string?, string, string>? SourceLog;
    private void Emit(EngineLogLevel level, string? channel, string key, string text)
    {
        SourceLog?.Invoke(level, channel, key, text);
        Log?.Invoke(level.ToString().ToLowerInvariant() + ": " + (channel is null ? "" : "[" + channel + "] ") + key + (text.Length == 0 ? "" : ": " + text));
    }

    // fidelity: M1-025, M1-015
    /// <summary>The as-constructed state, for a removed robot (the VisionComponent and VisionSystem are built afresh). Subscribers are kept.</summary>
    internal void ResetToConstructed()
    {
        lock (_gate)
        {
            _bodyHwVersion = -1;
            MaxExposureMs = ConstructorMaxExposureMs;
            MinExposureMs = ConstructorMinExposureMs;
            MinGain = ConstructorMinGain;
            MaxGain = ConstructorMaxGain;
            CurrentExposureMs = ConstructorExposureMs;
            CurrentGain = ConstructorGain;
            NextCameraParams = null;
            GammaTable = Array.Empty<byte>();
            AutoExposureEnabled = true;
            ColorImagesEnabled = false;
            ResetMarkerGrayScope();
            VisionEnabled = false;
            Calibration = null;
        }
    }
}
