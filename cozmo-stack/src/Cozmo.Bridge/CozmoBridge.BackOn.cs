using System.Diagnostics;
using Cozmo.Robot;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    internal const float BackOnMaxSpeedMmps = 200, BackOnMaxDistanceMm = 250, BackOnRearingDeg = -25;

    /// <summary>
    /// Both wheels back at one speed until the charger contacts close. drive-straight follows a path, and its steering is
    /// what threw him off the ramp: when one tread met the lip first it ran the other wheel forward (hardware 2026-12-22,
    /// -214/+131 mm/s, a 17 degree swing in 240 ms, onto the dock's side arm). Direct wheel commands have no such loop.
    /// Our own design; the engine has no counterpart.
    /// </summary>
    internal async Task<CommandResult> BackOn(float distanceMm, float speedMmps, CancellationToken token)
    {
        if (!(distanceMm > 0 && distanceMm <= BackOnMaxDistanceMm) || !(speedMmps >= 10 && speedMmps <= BackOnMaxSpeedMmps))
            return CommandResult.Action(false, null, $"distanceMm must be over 0 and at most {BackOnMaxDistanceMm:F0}, speedMmps 10 to {BackOnMaxSpeedMmps:F0}", false);
        var sensors = Robot.Sensors;
        if (Robot.State.Latest is not { } first) return CommandResult.NotReady();
        if (sensors.OffTreadsState != OffTreadsState.OnTreads) return CommandResult.Action(false, null, "not on his treads", false);
        var clock = Stopwatch.StartNew();
        double limitMs = distanceMm / speedMmps * 1000 + 900, x0 = first.Pose.X, y0 = first.Pose.Y, h0 = first.Pose.Angle;
        double Back(double x, double y) => -((x - x0) * Math.Cos(h0) + (y - y0) * Math.Sin(h0));
        var trace = new List<int[]>();
        double minPitch = 90, pitch = 0, backed = 0, twist = 0, maxTwist = 0;
        uint stamp = first.Timestamp;
        string? stop = null;
        try
        {
            var started = await Robot.Motion.DriveWheelsAsync(-speedMmps, -speedMmps, 400, 400, TimeSpan.FromMilliseconds(1), requireCalibration: false).ConfigureAwait(false);
            if (started.Result == MotionResult.Refused) return CommandResult.Action(false, null, started.Detail, false);
            while (stop is null)
            {
                token.ThrowIfCancellationRequested();
                if (sensors.OnChargerContacts) { stop = "contacts"; break; }
                if (Robot.State.Latest is { } s && s.Timestamp != stamp)
                {
                    stamp = s.Timestamp;
                    pitch = s.Pose.Pitch * 180 / Math.PI; minPitch = Math.Min(minPitch, pitch);
                    backed = Back(s.Pose.X, s.Pose.Y);
                    twist = Math.IEEERemainder(s.Pose.Angle - h0, 2 * Math.PI) * 180 / Math.PI;
                    if (Math.Abs(twist) > Math.Abs(maxTwist)) maxTwist = twist;
                    trace.Add([(int)clock.ElapsedMilliseconds, (int)s.LwheelSpeedMmps, (int)s.RwheelSpeedMmps, (int)Math.Round(pitch), (int)Math.Round(twist)]);
                    if (pitch < BackOnRearingDeg) stop = "rearing";
                    else if (backed >= distanceMm) stop = "distance";
                }
                if (stop is null && sensors.OffTreadsState != OffTreadsState.OnTreads) stop = "off-treads";
                if (stop is null && clock.ElapsedMilliseconds > limitMs) stop = "time";
                if (stop is null) await Task.Delay(8, token).ConfigureAwait(false);
            }
        }
        finally
        {
            await Robot.Motion.StopWheelsAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
        }
        Robot.Engine.EmitStackLog(FormattableString.Invariant($"C2:back-on: stopped by {stop} after {backed:F0} mm, lowest pitch {minPitch:F1}, twist {twist:F1} (most {maxTwist:F1}) deg"));
        return CommandResult.Confirmed(new
        {
            stoppedBy = stop, onContacts = sensors.OnChargerContacts, backedMm = Math.Round(backed), ms = clock.ElapsedMilliseconds,
            minPitchDeg = Math.Round(minPitch, 1), endPitchDeg = Math.Round(pitch, 1), twistDeg = Math.Round(twist, 1),
            maxTwistDeg = Math.Round(maxTwist, 1), traceColumns = "ms,leftMmps,rightMmps,pitchDeg,twistDeg", trace,
        });
    }
}
