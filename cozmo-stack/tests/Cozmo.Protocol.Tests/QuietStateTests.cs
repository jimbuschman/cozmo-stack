using System.Text;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class QuietStateTests(ITestOutputHelper output)
{
    private static readonly string[] CompactFields=["timestampUtc","connection","pose","localized","isCarrying","carriedObjectId",
        "batteryVolts","isOnCharger","isCharging","battery","headRadians","liftHeightMm","safety","objects","omittedObjects","boundaries","reactionLocks","lastAction"];
    private static CozmoEngineOptions Options(bool enabled)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
        C2=CozmoC2Settings.Baseline with {QuietState=enabled,MapImage=enabled,MapReanchor=enabled,ObstacleMemory=enabled}
    };
    private static JsonElement Data(JsonElement reply)=>reply.GetProperty("result").GetProperty("structuredContent");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpStateDefaultsCompactOnlyWhenEnabled(bool enabled)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(enabled));
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=.2f;f.Lift=RobotState.LiftAngleRadFromHeight(45);f.Motors();
        using var b=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(b);await client.Initialize();
        var state=Data(await client.Tool("get_state",new {}));
        var full=Data(await client.Tool("get_state",new {detail="full"}));
        Assert.True(full.TryGetProperty("physicalReactionChecks",out _));
        Assert.Equal(!enabled,state.TryGetProperty("physicalReactionChecks",out _));
        if(enabled)
        {
            Assert.Equal(CompactFields,state.EnumerateObject().Select(p=>p.Name));
            Assert.Equal(.2,state.GetProperty("headRadians").GetDouble(),3);
            Assert.InRange(state.GetProperty("liftHeightMm").GetDouble(),44.9,45.1);
        }
        Assert.True((await client.Tool("get_state",new {detail="bad"})).GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public void DecemberSixStateProjectionIsUnderQuarter()
    {
        if(Environment.GetEnvironmentVariable("COZMO_DEC6_DESK_EDGE_BUNDLE") is not {Length:>0} bundle)return;
        JsonElement snapshot=default;CozmoBridge.NarrationAction? action=null;
        foreach(var line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(row.TryGetProperty("kind",out var actionKind)&&actionKind.GetString()=="mcp-output"&&
                row.TryGetProperty("id",out var actionId)&&actionId.ValueKind==JsonValueKind.Number&&actionId.GetInt32()==74)
            {
                var completed=row.GetProperty("result").GetProperty("structuredContent");
                Assert.Equal(0u,completed.GetProperty("engineResult").GetUInt32());
                var physical=completed.GetProperty("outcome").GetProperty("physical").GetProperty("status").GetString();
                action=new("head",$"completed (native {completed.GetProperty("engineResultName").GetString()}), physical {physical}",row.GetProperty("timestampUtc").GetDateTimeOffset());
            }
            if(row.TryGetProperty("kind",out var kind)&&kind.GetString()=="mcp-output"&&
                row.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.GetInt32()==79)
            {snapshot=row.GetProperty("result").GetProperty("structuredContent").Clone();break;}
        }
        Assert.Equal(JsonValueKind.Object,snapshot.ValueKind);
        uint stamp=snapshot.GetProperty("physical").GetProperty("robotTimestamp").GetUInt32();
        Assert.Equal(967755u,stamp);
        var packet=RecordedRobotInput.ReadInbound(bundle,at=>at is >=950000 and <=970000,970000,[0xF0])
            .Select(x=>x.Message).OfType<RobotState>().FirstOrDefault(s=>s.Timestamp==stamp);
        Assert.NotNull(packet);
        Assert.NotNull(action);
        var result=CozmoBridge.CompactState(snapshot,stamp,packet!.HeadAngle,packet.LiftHeightMm,action,0);
        Assert.Equal(CompactFields,result.EnumerateObject().Select(p=>p.Name));
        var cube=Assert.Single(result.GetProperty("objects").EnumerateArray().Where(o=>o.GetProperty("kind").GetString()=="cube"));
        Assert.Equal(967755-716335,cube.GetProperty("lastSeenAgeMs").GetInt32());
        int full=Encoding.UTF8.GetByteCount(snapshot.GetRawText()),compact=Encoding.UTF8.GetByteCount(result.GetRawText());
        output.WriteLine($"Dec6 state id79: full={full} bytes; compact={compact} bytes; ratio={(double)compact/full:P2}");
        Assert.True(compact*4<full);
    }

    [Fact]
    public void FrontierPolicyNeedsARealNewStopMovementAndTwoMinutes()
    {
        var gate=new CozmoBridge.QuietFrontierGate();var now=DateTimeOffset.UtcNow;
        gate.Observe(1,false);Assert.True(gate.MayOffer(now,1,1,0,0,0,false));
        gate.Emitted(now,1,1,0,0,0);
        Assert.False(gate.MayOffer(now.AddMinutes(10),1,1,500,0,0,false)); // same stop
        gate.Observe(1,true);gate.Observe(1,false);
        Assert.False(gate.MayOffer(now.AddMinutes(3),1,1,299,0,0,false));
        Assert.False(gate.MayOffer(now.AddSeconds(119),1,1,300,0,0,false));
        Assert.True(gate.MayOffer(now.AddSeconds(119),1,1,300,0,0,true));
        Assert.True(gate.MayOffer(now.AddMinutes(2),1,1,300,0,0,false));
        gate.Emitted(now.AddMinutes(2),1,1,300,0,0);
        gate.Observe(1,true);gate.Observe(1,false);
        Assert.False(gate.MayOffer(now.AddMinutes(4),1,1,300,0,Math.PI/4-.001,false));
        Assert.True(gate.MayOffer(now.AddMinutes(4),1,1,300,0,Math.PI/4,false));
    }

    private sealed class TestClock:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    [Fact]
    public async Task FrontierEventSuppressedAtIdleAndOfferedAfterARealMove()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true));
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=0;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var clock=new TestClock();using var b=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        f.Motors();f.Image(1000);b.GetCameraImage();
        var first=await b.ReadEventPageAsync(0,5000,100,["frontier-nearby"],null,true,CancellationToken.None,true);
        Assert.Single(first.GetProperty("events").EnumerateArray());
        long cursor=first.GetProperty("cursor").GetInt64();
        clock.Now=clock.Now.AddMinutes(3);f.Motors();f.Image(1001);b.GetCameraImage();
        var idle=await b.ReadEventPageAsync(cursor,300,100,["frontier-nearby"],null,true,CancellationToken.None,true);
        Assert.Empty(idle.GetProperty("events").EnumerateArray());
        clock.Now=clock.Now.AddMinutes(1);
        for(int x=30;x<=330;x+=30){f.X=x;f.Motors(RobotStatusFlag.IsMoving|RobotStatusFlag.AreWheelsMoving);}
        f.Motors();f.Image(1002);b.GetCameraImage();
        var moved=await b.ReadEventPageAsync(idle.GetProperty("cursor").GetInt64(),5000,100,["frontier-nearby"],null,true,CancellationToken.None,true);
        Assert.Single(moved.GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task PriorityFilterKeepsSafetyLinkAndActionEventsDespiteSignificanceOverride()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:Options(true));
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        using var b=new CozmoBridge(f.Rig.Robot,significantEventTypes:["frontier-nearby"]);
        long cursor=b.CurrentEventCursor();
        b.ReportLinkRecovery("frontier-nearby","routine offer");
        int mark=f.Rig.Mark();
        var head=BridgeCommandTests.Invoke(b,"head","""{"radians":0.23}""");
        f.Rig.Tick();var motor=Assert.Single(f.Rig.SentSince(mark).OfType<SetHeadAngle>());
        f.Rig.Data(new MotorActionAck{ActionId=motor.ActionId});f.Rig.Tick();
        f.Rig.State(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos,head:.23f);
        Assert.Equal(0u,(await head.WaitAsync(TimeSpan.FromSeconds(3))).GetProperty("engineResult").GetUInt32());
        Assert.Equal("head",b.GetDriverState(false).GetProperty("lastAction").GetProperty("command").GetString());
        f.Rig.Data(new CliffEvent{Timestamp=f.Robot.StoredState!.Timestamp,DetectedFlags=3,DidStopForCliff=true});f.Rig.Tick();
        b.ReportLinkRecovery("link-lost","test link");

        // Highest priority bypasses routine significant-only categorization, not explicit type filters.
        await using var client=new McpServerTests.Client(b);await client.Initialize();
        var reply=Data(await client.Tool("read_events",new {since=cursor,significantOnly=true,min_priority="high",detail="full",limit=1}));
        Assert.Single(reply.GetProperty("events").EnumerateArray());
        Assert.True(reply.GetProperty("cursor").GetInt64()>cursor);
        var rest=Data(await client.Tool("read_events",new {since=reply.GetProperty("cursor").GetInt64(),significantOnly=true,min_priority="high",detail="full"}));
        var types=reply.GetProperty("events").EnumerateArray().Concat(rest.GetProperty("events").EnumerateArray())
            .Select(e=>e.GetProperty("type").GetString()).ToArray();
        Assert.Contains("cliff-detected",types);Assert.Contains("link-lost",types);Assert.Contains("action-completed",types);
        Assert.DoesNotContain("frontier-nearby",types);
    }
}
