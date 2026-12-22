using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>Go-home S3: exposure follows the charger marker's bright side while the trip home holds the marker.</summary>
public class C2MarkerHoldTests
{
    private static readonly ImageQualityRectangle Marker = new(140, 100, 32, 24);
    private static CameraSettings.QualityCameraState State(int exposure, float gain) => new(exposure, gain, 1, 67, 0.1f, 3.984f);

    // A dark frame with a marker whose left half is black and right half is `bright`.
    private static GrayImage Frame(byte bright, byte background = 12)
    {
        var image = new GrayImage(320, 240);
        image.Fill(background);
        for (int y = Marker.Y; y < Marker.Y + Marker.Height; y++)
            for (int x = Marker.X; x < Marker.X + Marker.Width; x++)
                image[x, y] = x < Marker.X + Marker.Width / 2 ? (byte)5 : bright;
        return image;
    }

    [Fact]
    public void AReadableMarkerKeepsTheSetting()
    {
        Assert.Null(C2MarkerHold.Step(Frame(150), [Marker], State(10, 2f), out _));
        Assert.Null(C2MarkerHold.Step(Frame(101), [Marker], State(10, 2f), out _)); // trip 8: 101-102 was raised twice and lost
        Assert.Null(C2MarkerHold.Step(Frame(195), [Marker], State(10, 2f), out _));
    }

    [Fact]
    public void AMarkerGoingWhiteTurnsTheExposureDownAndNeverUp()
    {
        // Trip 1 (2026-12-22): the native meter climbed 10 -> 18 -> 32 -> 58 -> 67 ms with the marker in view.
        var next = C2MarkerHold.Step(Frame(252), [Marker], State(10, 2f), out string why);
        Assert.Equal((7, 2f), next);
        Assert.Contains("marker bright side 252", why);
        var mild = C2MarkerHold.Step(Frame(215), [Marker], State(20, 2f), out _);
        Assert.Equal((14, 2f), mild);
    }

    [Fact]
    public void AtTheShortestExposureTheGainComesDown()
    {
        var next = C2MarkerHold.Step(Frame(252), [Marker], State(1, 2f), out _);
        Assert.NotNull(next);
        Assert.Equal(1, next!.Value.Exposure);
        Assert.Equal(1.4f, next.Value.Gain, 3);
        Assert.Equal((1, 2f), C2MarkerHold.Step(Frame(252), [Marker], State(2, 2f), out _));
    }

    [Fact]
    public void ADimMarkerRaisesGainFirstThenExposure()
    {
        var gain = C2MarkerHold.Step(Frame(75), [Marker], State(10, 1f), out _);
        Assert.Equal(10, gain!.Value.Exposure);
        Assert.Equal(1.25f, gain.Value.Gain, 3);
        var exposure = C2MarkerHold.Step(Frame(75), [Marker], State(10, 2f), out _);
        Assert.Equal((13, 2f), exposure);
    }

    [Fact]
    public void WithNoMarkerTheSettingIsKeptUnlessTheFrameIsClippedWhite()
    {
        // Turned away to back on: dark frame, no marker. Keep the setting; do not climb.
        Assert.Null(C2MarkerHold.Step(Frame(12), [], State(10, 2f), out _));
        // Up close the lit marker is a solid white rectangle and is not detected: turn down.
        var image = new GrayImage(320, 240);
        image.Fill(12);
        for (int y = 80; y < 160; y++) for (int x = 100; x < 220; x++) image[x, y] = 255;
        var next = C2MarkerHold.Step(image, [], State(10, 2f), out string why);
        Assert.Equal((7, 2f), next);
        Assert.Contains("clipped white", why);
    }
}
