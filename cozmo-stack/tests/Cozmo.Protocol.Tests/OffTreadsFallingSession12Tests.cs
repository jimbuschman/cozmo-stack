using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class OffTreadsFallingSession12Tests
{
    // Shipped ARM oracle (emu_offtreads.py): 0x005129A4..0x00512A70 IMU
    // filter, 0x00511E00..0x00511FEA classification. 0x00511EC4 masks the
    // firmware's falling bit; 0x00511F36..44 backdates candidate by 250 ms.
    // The captured accelerations are unchanged in the bit-cleared counterfactual.
    [Theory]
    [InlineData(489000,491350,78,491980u,492220u,492490u,61310u,61490u,61790u,0xC3AA3559u,0xC3CE9BE0u,0x44A73A37u,492045u,492485u,160u,0x43C5BDC0u)]
    [InlineData(837000,839050,69,841150u,841810u,842080u,60650u,61310u,61550u,0xC50F70F3u,0x446D2F32u,0x4376AAAEu,841635u,842075u,255u,0x441854F0u)]
    public void RecordedPutDownMatchesShippedClassifierAndOnlyFirmwareFlagIntroducesFalling(
        int from,int to,int count,uint pickup,uint entered,uint landed,uint pickupCandidate,uint fallCandidate,uint landCandidate,
        uint pickupY,uint fallY,uint landedY,uint firmwareStarted,uint firmwareStopped,uint firmwareDuration,uint impactBits)
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_SESSION12_VISION_BUNDLE");
        if(string.IsNullOrWhiteSpace(bundle))return;
        var native=new OffTreadsClassifier{HeadCalibrated=true,IsPhysical=true};
        var cleared=new OffTreadsClassifier{HeadCalibrated=true,IsPhysical=true};
        var changes=new List<(uint Timestamp,OffTreadsState State,uint CandidateTime,uint YBits)>();
        var withoutFlag=new List<(uint Timestamp,OffTreadsState State)>();
        var durations=new List<uint>();native.FallingStopped+=durations.Add;
        int packets=0,starts=0;native.FallingStarted+=()=>starts++;
        var startMessages=new List<FallingStarted>();var stopMessages=new List<FallingStopped>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            if(!line.Contains("\"tag\":\"0xF0\"",StringComparison.Ordinal)&&
                !line.Contains("\"tag\":\"0xDD\"",StringComparison.Ordinal)&&!line.Contains("\"tag\":\"0xDE\"",StringComparison.Ordinal))continue;
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;double at=row.GetProperty("atMs").GetDouble();
            if(at>to)break;if(at<from||row.GetProperty("outbound").GetBoolean())continue;
            var message=RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!));
            if(message is FallingStarted start){startMessages.Add(start);continue;}
            if(message is FallingStopped stop){stopMessages.Add(stop);continue;}
            var state=Assert.IsType<RobotState>(message);packets++;
            // Independent oracle used the same 60 ms tick grouping, with a
            // positive 60 s base to avoid start-of-run unsigned backdate wrap.
            uint now=60000+(uint)(Math.Ceiling((at-from)/60)*60);
            if(native.Update(state,now))
                changes.Add((state.Timestamp,native.Current,native.CandidateTimeMs,BitConverter.SingleToUInt32Bits(native.FilteredAccel.Y)));
            state.Status&=~(uint)RobotStatusFlag.IsFalling;
            if(cleared.Update(state,now))withoutFlag.Add((state.Timestamp,cleared.Current));
        }
        Assert.Equal(count,packets);
        Assert.Equal(new[]{
            (pickup,OffTreadsState.InAir,pickupCandidate,pickupY),
            (entered,OffTreadsState.Falling,fallCandidate,fallY),
            (landed,OffTreadsState.OnTreads,landCandidate,landedY)},changes);
        Assert.Equal(new[]{(pickup,OffTreadsState.InAir),(landed,OffTreadsState.OnTreads)},withoutFlag);
        Assert.Equal(1,starts);Assert.Equal(landed-entered,Assert.Single(durations)); // 0x0051204A..52 engine DAS duration
        Assert.Equal(0u,native.FallingStartedTimestamp);
        // DD/DE is the firmware's separate event and duration, not the host's
        // F0-to-F0 interval. Impact threshold for the animation is 1000.0f
        // 0x0060643C..4E / 0x0060635A; both recorded falls are below it.
        Assert.Equal(firmwareStarted,Assert.Single(startMessages).Unknown);
        var ended=Assert.Single(stopMessages);
        Assert.Equal(firmwareStopped,ended.Timestamp);Assert.Equal(firmwareDuration,ended.DurationMs);
        Assert.Equal(impactBits,BitConverter.SingleToUInt32Bits(ended.ImpactIntensity));
        var impact=new ReactToImpactBehavior();impact.HandleFallingStarted();impact.HandleFallingStopped(ended.ImpactIntensity);
        Assert.True(impact.FallingStoppedSeen);Assert.False(impact.ImpactRecorded);
    }
}
