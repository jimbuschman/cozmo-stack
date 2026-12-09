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
    public void TheExtensionIsOffInBaselineAndAtMcpStartupAndNamed()
    {
        Assert.False(CozmoC2Settings.Baseline.MarkerPlainRetry);
        Assert.True(CozmoC2Settings.McpDefaults.MarkerPlainRetry);
        Assert.False(CozmoC2Settings.McpStartup.MarkerPlainRetry);
        Assert.Contains("C2:marker-plain-retry",CozmoC2Settings.McpDefaults.With(["marker-plain-retry"]).ActiveExtensions);
    }
}
