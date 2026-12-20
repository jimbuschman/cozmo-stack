using Cozmo.Bridge;
using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

// Robot session 2026-12-14 night: dark frames averaged 18-19 of 255 and he could not register his charger.
public class CameraBrightnessTests
{
    [Fact]
    public void A_dark_frame_gets_a_light_note_and_a_lit_one_does_not()
    {
        byte[] Fill(byte v) => Enumerable.Repeat(v, 320 * 240 * 3).ToArray();
        Assert.Equal(18, CozmoBridge.MeanBrightness(Fill(18)));
        Assert.Contains("very dark", CozmoBridge.LightNote(CozmoBridge.MeanBrightness(Fill(18))));
        Assert.Null(CozmoBridge.LightNote(CozmoBridge.MeanBrightness(Fill(90))));
        // 2026-12-15: with the headlight on the light box's symbol washed out at mean 127.
        Assert.Contains("printed symbols", CozmoBridge.LightNote(127, headlightOn: true));
        Assert.DoesNotContain("still very dark", CozmoBridge.LightNote(127, headlightOn: true));
        Assert.Contains("still very dark", CozmoBridge.LightNote(18, headlightOn: true));
        Assert.Contains("washes out", CozmoBridge.LightNote(18));
    }

    // Robot sessions 2026-12-19: camera-settings 20 ms / gain 2 stayed on for whole sessions and the charger view read
    // 30-55, against about 120 under auto-exposure. A dark frame at a hand-set exposure says so instead of "need a light".
    [Fact]
    public void A_dark_frame_at_a_hand_set_exposure_names_the_setting_not_the_room()
    {
        var note = CozmoBridge.LightNote(20, manual: new CurrentCameraParams(2f, 20, false));
        Assert.Contains("hand-set exposure (20 ms, gain 2)", note);
        Assert.Contains("auto=true", note);
        Assert.DoesNotContain("room light is needed", note);
        Assert.Null(CozmoBridge.LightNote(90, manual: new CurrentCameraParams(2f, 20, false)));
        Assert.Contains("room light is needed", CozmoBridge.LightNote(20, manual: null));
    }
}
