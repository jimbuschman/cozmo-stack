using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>
/// C2:marker-plain-retry (our design). The fixture is a recorded camera payload from the 2026-12-09 robot session
/// (bundle 20261209-005840-LLM-SESSION, frame t=75000, resolution 4, encoding 8): a dim room at maximum exposure,
/// the charger marker sharp and in view, inside the dock's VisuallyVerifyObject window that failed.
/// </summary>
public sealed class C2MarkerPlainRetryTests
{
    private static GrayImage LoadDarkFrame()
    {
        byte[] bytes=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","MarkerPlainRetry","dark-charger-20261209-t75000-res4-enc8.bin"));
        var (w,h)=CameraResolutions.Size(4);
        var frame=new CameraFrame{ImageId=1,Timestamp=75000,Width=w,Height=h,Encoding=8,JpegWidth=w,RawPayload=bytes,Jpeg=MiniJpeg.ToJpeg(bytes,w,h,8)};
        Assert.True(frame.TryDecodeGray(out var gray,out _));
        return gray!;
    }

    [Fact]
    public void TheStockDarkPathFindsNoMarkerOnTheRecordedFrame()
    {
        var gray=LoadDarkFrame();
        Assert.True(VisionSystem.IsDarkForClahe(gray));
        var markerImage=VisionSystem.SelectMarkerImage(gray);
        Assert.NotSame(gray,markerImage);
        Assert.Empty(new MarkerDetector().Detect(markerImage,75000));
    }

    [Fact]
    public void TheRetryFindsTheChargerOnThePlainFrame()
    {
        var gray=LoadDarkFrame();var detector=new MarkerDetector();
        var markerImage=VisionSystem.SelectMarkerImage(gray);
        var clahe=detector.Detect(markerImage,75000);
        var plain=VisionSystem.C2MarkerPlainRetry(detector,gray,markerImage,clahe,75000);
        Assert.NotNull(plain);
        Assert.Contains(plain!,m=>m.Code==MarkerType.Charger);
    }

    [Fact]
    public void NoRetryWhenTheFrameWasNotDarkOrTheClahePassFoundAMarker()
    {
        var gray=LoadDarkFrame();var detector=new MarkerDetector();
        Assert.Null(VisionSystem.C2MarkerPlainRetry(detector,gray,gray,[],75000));
        var found=detector.Detect(gray,75000);Assert.NotEmpty(found);
        Assert.Null(VisionSystem.C2MarkerPlainRetry(detector,gray,VisionSystem.SelectMarkerImage(gray),found,75000));
    }

    [Fact]
    public void TheExtensionIsOffInBaselineOnAtMcpStartupAndNamed()
    {
        Assert.False(CozmoC2Settings.Baseline.MarkerPlainRetry);
        Assert.True(CozmoC2Settings.McpDefaults.MarkerPlainRetry);
        Assert.True(CozmoC2Settings.McpStartup.MarkerPlainRetry);
        Assert.Contains("C2:marker-plain-retry",CozmoC2Settings.McpDefaults.With(["marker-plain-retry"]).ActiveExtensions);
    }

    // Robot session 2026-12-18, night, charger ~25 cm ahead with the lift light on it (bridge grayscale stills, 320x240).
    private static GrayImage LoadNight(string name)
    {
        using var gz=new System.IO.Compression.GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory,"Fixtures","NightCharger",
            $"night-charger-20261218-{name}-320x240.gray.gz")),System.IO.Compression.CompressionMode.Decompress);
        using var ms=new MemoryStream();gz.CopyTo(ms);
        return new GrayImage(320,240,ms.ToArray());
    }

    // 20 ms / gain 2: the plain frame found the charger in 3 of 6 (noise broke the 1-2 px border); twice the size finds all 6,
    // with the corners back on the marker (centre (185, 119) in the frames the plain pass found).
    [Theory]
    [InlineData("e20_1")][InlineData("e20_2")][InlineData("e20_3")][InlineData("e20_4")][InlineData("e20_5")][InlineData("e20_6")]
    public void At_night_the_retry_finds_the_small_charger_marker(string name)
    {
        var gray=LoadNight(name);var detector=new MarkerDetector();
        var markerImage=VisionSystem.SelectMarkerImage(gray);
        Assert.NotSame(gray,markerImage);
        var found=VisionSystem.C2MarkerPlainRetry(detector,gray,markerImage,detector.Detect(markerImage,1),1);
        Assert.NotNull(found);
        var charger=Assert.Single(found!,m=>m.Code==MarkerType.Charger);
        Assert.InRange(charger.Center.X,183,187);Assert.InRange(charger.Center.Y,117,121);
        foreach(var c in charger.Corners){Assert.InRange(c.X,170,200);Assert.InRange(c.Y,107,130);}
    }

    // The 2x pass costs ~80-90 ms, so it only runs when the caller says it is due; without it e20_2's plain pass alone misses.
    [Fact]
    public void Without_the_upsample_the_broken_border_frame_is_missed()
    {
        var gray=LoadNight("e20_2");var detector=new MarkerDetector();
        var markerImage=VisionSystem.SelectMarkerImage(gray);
        Assert.Null(VisionSystem.C2MarkerPlainRetry(detector,gray,markerImage,detector.Detect(markerImage,1),1,upsample:false));
    }

    // Auto exposure (67 ms, gain ~4): the lit marker face saturates and its border reads 135 against 240, so no pass marks it
    // dark. That is the exposure, not the detector: the retry reports nothing rather than a guess.
    [Fact]
    public void At_auto_exposure_the_washed_out_border_is_not_found()
    {
        var gray=LoadNight("auto_1");var detector=new MarkerDetector();
        var markerImage=VisionSystem.SelectMarkerImage(gray);
        Assert.Null(VisionSystem.C2MarkerPlainRetry(detector,gray,markerImage,detector.Detect(markerImage,1),1));
    }

    [Fact]
    public void Upsample_doubles_the_size_and_keeps_flat_regions_flat()
    {
        var px=new byte[4*3];Array.Fill(px,(byte)77);px[5]=177;
        var up=VisionSystem.Upsample2x(new GrayImage(4,3,px));
        Assert.Equal((8,6),(up.Width,up.Height));
        Assert.Equal(77,up[0,0]);Assert.Equal(77,up[7,5]);
        Assert.InRange(up[2,2],120,177);Assert.InRange(up[3,3],120,177);
    }
}
