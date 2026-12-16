using Cozmo.Robot.Manipulation;
using Xunit;

namespace Cozmo.Protocol.Tests;

// Hardware 2026-12-15: two mounts refused at 58-59 mm with axis error 9.1 deg, only 9 mm off the centre line.
public class DockOffAxisTests
{
    static double Lateral(double mm, double deg) => mm * Math.Sin(deg * Math.PI / 180);

    [Fact]
    public void A_small_sideways_offset_close_in_is_not_off_axis()
    {
        Assert.False(MountChargerAction.C2OffAxis(9.1 * Math.PI / 180, Lateral(58.3, 9.1)));
        Assert.False(MountChargerAction.C2OffAxis(9.1 * Math.PI / 180, Lateral(59.2, 9.1)));
    }

    [Fact]
    public void Pointing_across_the_ramp_is_still_refused()
    {
        Assert.True(MountChargerAction.C2OffAxis(15 * Math.PI / 180, Lateral(100, 15)));   // 26 mm to the side
        Assert.True(MountChargerAction.C2OffAxis(30 * Math.PI / 180, Lateral(60, 30)));    // 30 mm
        Assert.False(MountChargerAction.C2OffAxis(5 * Math.PI / 180, Lateral(110, 5)));    // within the engine tolerance
    }
}
