using System.Text.Json;
using Cozmo.Protocol;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class CliffPathRecordedReplayTests
{
    private sealed record Wire(double At, bool Outbound, RobotMessage Message);

    private static IEnumerable<Wire> Read(string bundle, double until)
    {
        foreach (var line in File.ReadLines(Path.Combine(bundle, "messages.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            double at = row.GetProperty("atMs").GetDouble();
            if (at > until) yield break;
            if (row.GetProperty("tag").GetString() is not ("0x60" or "0x54" or "0xC0" or "0xC1" or "0xD4" or "0xC6" or "0xDD" or "0xF0" or "0x3D" or "0x41")) continue;
            yield return new(at, row.GetProperty("outbound").GetBoolean(), RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!)));
        }
    }

    [Fact]
    public void DecemberSevenPathWasInterruptedByFirmwareBeforeTheFall()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_DEC7_CLIFF_PATH_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var wire = Read(bundle, 585000).ToArray();
        // No host disable (0x60) or PotentialCliff (0xC1, 0x0053582C) before the stop.
        Assert.DoesNotContain(wire, w => w.At <= 582156.3 && w.Message is EnableStopOnCliff { Enable: false } or PotentialCliff);
        var stop = Assert.Single(wire.Where(w => w.Message is RobotStopped));
        Assert.False(stop.Outbound);
        Assert.Equal((byte)1, ((RobotStopped)stop.Message).Field0);
        int stopIndex = Array.IndexOf(wire, stop);
        // 0xC6 path event 0x0064B370: robot interrupted the active path, before 0xD4.
        var interruption = Assert.Single(wire.Where(w => w.At == stop.At && w.Message is PathFollowingEvent { EventId: 19, EventType: 1 }));
        Assert.True(Array.IndexOf(wire, interruption) < stopIndex);
        Assert.Contains(wire, w => w.At > 577700 && w.At < 577800 && w.Outbound && w.Message is AppendPathSegmentLine s && s.Speed.SpeedMmps == 200f);
        var states = wire.Select(w => w.Message).OfType<RobotState>().Where(s => s.Timestamp >= 584010 && s.Timestamp <= 584370).ToDictionary(s => s.Timestamp);
        var prior = states[584010]; var detected = states[584040]; var braking = states[584070];
        Assert.False(prior.Has(RobotStatusFlag.CliffDetected));
        Assert.True(detected.Has(RobotStatusFlag.CliffDetected));
        Assert.Equal((sbyte)2, prior.CurrPathSegment); Assert.Equal((sbyte)-1, detected.CurrPathSegment);
        Assert.InRange(detected.LwheelSpeedMmps, 200, 202); Assert.InRange(detected.RwheelSpeedMmps, 195, 197);
        Assert.True(braking.LwheelSpeedMmps < 0 && braking.RwheelSpeedMmps < 0);
        Assert.InRange(MathF.Abs(states[584190].Pose.Pitch), .4f, .5f);
        Assert.Equal(0, states[584310].LwheelSpeedMmps); Assert.Equal(0, states[584310].RwheelSpeedMmps);
        Assert.True(states[584370].Has(RobotStatusFlag.IsFalling));
        var late = Assert.Single(wire.Where(w => w.Message is CliffEvent));
        Assert.True(late.At > stop.At);
        Assert.Equal((byte)0, ((CliffEvent)late.Message).DetectedFlags);
        Assert.True(((CliffEvent)late.Message).DidStopForCliff);
    }

    [Fact]
    public void DecemberEightStraightStopsHaveTheSameFirmwareStopThenDirectionalReport()
    {
        string? bundle = Environment.GetEnvironmentVariable("COZMO_DEC8_DOCK_SIGHTINGS_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) return;
        var wire = Read(bundle, 593000).ToArray();
        Assert.DoesNotContain(wire, w => w.Message is EnableStopOnCliff { Enable: false } or PotentialCliff);
        var stops = wire.Where(w => w.Message is RobotStopped { Field0: 1 }).ToArray();
        Assert.Equal(4, stops.Length);
        foreach (var stop in stops)
        {
            var report = Assert.Single(wire.Where(w => w.At > stop.At && w.At < stop.At+700 && w.Message is CliffEvent { DetectedFlags: 3, DidStopForCliff: true }));
            Assert.InRange(report.At-stop.At, 500, 550);
        }
    }
}
