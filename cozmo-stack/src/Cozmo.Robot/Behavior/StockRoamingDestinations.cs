using Cozmo.Robot.Animation;
using Cozmo.Robot.Vision;

namespace Cozmo.Robot.Behavior;

// C2 composition of the unconfigured native BehaviorLookAround destination
// generator. No claim that this is a shipped Freeplay behavior instance.
internal sealed class StockRoamingDestinations(RoomPose center, EngineRandom random)
{
    // BehaviorLookAround ctor 0x005C3E50..0x005C41D0 and reset 0x005C4668..0x005C46C2.
    internal const float RadiusMm = 150;
    internal const int DestinationCount = 6;
    private int remaining = DestinationCount;
    private int current = 0;
    private int previous = 0;
    internal int Remaining => remaining;
    private bool initial = true;

    // 0x005C4F28..0x005C504E: exclude current/previous, decrement the
    // countdown on a selection, and return the center on the last selection.
    internal RoomPose? Next()
    {
        if (initial) { initial = false; return Pose(current); } // 0x005C4844..0x005C484C
        if (remaining == 0) return null;
        if (remaining == 1)
        {
            remaining = 0;
            return center;
        }
        int[] candidates = [0, 1, 2, 3]; // native table 0x00C68030
        candidates = candidates.Where(d => d != current && d != previous).ToArray();
        previous = current;
        current = candidates[random.RandInt(candidates.Length)];
        --remaining;
        return Pose(current);
    }

    private RoomPose Pose(int destination)
    {
        // 0x005C4CDC..0x005C4E74: quadrant base + RandInt(90), then
        // translate along the rotated safe-center heading by radius*(1-.25*u).
        int baseDegrees = destination switch { 0 => 45, 1 => 135, 2 => -135, _ => -45 };
        double yaw = center.HeadingRad + (baseDegrees + random.RandInt(90)) * Math.PI / 180;
        double distance = RadiusMm * (1 - .25 * random.RandDbl(1));
        return new(center.XMm + Math.Cos(yaw) * distance, center.YMm + Math.Sin(yaw) * distance,
            Math.Atan2(Math.Sin(yaw), Math.Cos(yaw)));
    }
}

