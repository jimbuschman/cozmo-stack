using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class CubeRadioStateTests
{
    private const uint Factory=0x241a8eec;
    private static ObjectConnectionState Connection(bool connected)=>new(){ObjectID=0,FactoryID=Factory,ObjectType=ObjectType.Block_LIGHTCUBE2,Connected=connected};
    private static JsonElement CubeState(CozmoBridge bridge)=>Assert.Single(bridge.GetState().GetProperty("knownCubes").EnumerateArray(),c=>c.GetProperty("factoryId").ValueKind==JsonValueKind.Number&&c.GetProperty("factoryId").GetUInt32()==Factory);
    private static JsonElement[] Events(CozmoBridge bridge,string type)=>bridge.ReadEvents().GetProperty("events").EnumerateArray().Where(e=>e.GetProperty("type").GetString()==type).ToArray();

    [Fact]
    public async Task NativeMoveStopAndConnectionAreConsistentWithStateAndLights()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Rig.Data(Connection(true));f.Rig.Tick();
        var first=CubeState(bridge);uint id=first.GetProperty("worldObjectId").GetUInt32();
        Assert.True(first.GetProperty("connected").GetBoolean());Assert.False(first.GetProperty("moving").GetBoolean());
        var connection=Assert.Single(Events(bridge,"cube-connection"));
        Assert.Equal(id,connection.GetProperty("payload").GetProperty("worldObjectId").GetUInt32());
        Assert.Equal(JsonValueKind.Null,connection.GetProperty("robotTimestamp").ValueKind);
        f.Rig.Data(new ObjectMoved{ObjectID=0,Timestamp=370195,Accel=new ActiveAccel{X=-1,Z=31},AxisOfAccel=UpAxis.ZPositive});f.Rig.Tick();
        Assert.True(CubeState(bridge).GetProperty("moving").GetBoolean());
        Assert.True(Assert.Single(Events(bridge,"cube-moved")).GetProperty("payload").GetProperty("cube").GetProperty("moving").GetBoolean());
        f.Rig.Data(Connection(true));f.Rig.Tick(); // duplicate connection must not clear a moving native object
        Assert.True(CubeState(bridge).GetProperty("moving").GetBoolean());
        f.Rig.Data(new ObjectStoppedMoving{ObjectID=0,Timestamp=373295});f.Rig.Tick();
        Assert.False(CubeState(bridge).GetProperty("moving").GetBoolean());
        var stopped=Events(bridge,"cube-moved").Last();Assert.False(stopped.GetProperty("payload").GetProperty("cube").GetProperty("moving").GetBoolean());
        Assert.Equal(373295u,stopped.GetProperty("robotTimestamp").GetUInt32());
        var submitted=await BridgeCommandTests.Invoke(bridge,"set-cube-lights",JsonSerializer.Serialize(new{objectId=id,onColor="FFFFFF"}));
        Assert.Equal("submitted",submitted.GetProperty("status").GetString());
        f.Rig.Data(new ObjectMoved{ObjectID=0,Timestamp=374000});f.Rig.Tick();
        f.Rig.Data(Connection(false));f.Rig.Tick();
        Assert.False(CubeState(bridge).GetProperty("connected").GetBoolean());Assert.Equal(JsonValueKind.Null,CubeState(bridge).GetProperty("moving").ValueKind);
        var dropped=Events(bridge,"cube-connection").Last().GetProperty("payload");Assert.False(dropped.GetProperty("connected").GetBoolean());Assert.Equal(id,dropped.GetProperty("worldObjectId").GetUInt32());
        var unavailable=await BridgeCommandTests.Invoke(bridge,"set-cube-lights",JsonSerializer.Serialize(new{objectId=id,onColor="FFFFFF"}));
        Assert.Contains("No connected cube",unavailable.GetProperty("detail").GetString());
        f.Rig.Data(Connection(true));f.Rig.Tick();
        Assert.True(CubeState(bridge).GetProperty("connected").GetBoolean());Assert.False(CubeState(bridge).GetProperty("moving").GetBoolean());
        var cube=Assert.Single(f.Rig.Robot.Cubes.ConnectedCubes,c=>c.FactoryId==Factory);Assert.False(cube.Moving);
    }

    [Fact]
    public async Task NativeTapDuringDriveReportsWithoutCancellingOrInventingMovement()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        f.Rig.Data(Connection(true));f.Rig.Tick();using var bridge=new CozmoBridge(f.Rig.Robot);
        int mark=f.Rig.Mark();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var pending=BridgeCommandTests.Invoke(bridge,"drive-straight","""{"distanceMm":50,"speedMmps":40,"shouldPlayAnimation":false}""",timeout.Token);
        for(int i=0;i<80&&!f.Rig.SentSince(mark).OfType<ExecutePath>().Any();i++){f.Motors();await Task.Delay(5);}
        var path=Assert.Single(f.Rig.SentSince(mark).OfType<ExecutePath>());
        f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Started});f.Motors();
        int afterStart=f.Rig.Mark();
        // Session 12 raw B6, 368921ms. Native intensity 172 >60.
        f.Rig.Data(new ObjectTapped{ObjectID=0,Timestamp=369770,NumTaps=1,TapTime=16,TapNeg=-88,TapPos=84});
        f.Rig.Tick(10);f.Rig.Tick(100);f.Motors();
        var report=Assert.Single(Events(bridge,"cube-tapped")).GetProperty("payload").GetProperty("cube");
        Assert.True(report.GetProperty("connected").GetBoolean());Assert.False(report.GetProperty("moving").GetBoolean());
        Assert.Empty(Events(bridge,"cube-moved"));Assert.Empty(f.Rig.SentSince(afterStart).OfType<ClearPath>());
        Assert.False(pending.IsCompleted);Assert.IsType<DriveStraightAction>(f.Robot.ActionList.GetCurrentAction());
        f.X=50;f.Motors();f.Rig.Data(new PathFollowingEvent{EventId=path.EventId,EventType=(byte)PathEventType.Completed});
        for(int i=0;i<50&&!pending.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        Assert.Equal(0u,(await pending.WaitAsync(TimeSpan.FromSeconds(4))).GetProperty("engineResult").GetUInt32());
        // Actual D0, not the prior tap, terminates the radio connection.
        f.Rig.Data(Connection(false));f.Rig.Tick();Assert.False(CubeState(bridge).GetProperty("connected").GetBoolean());
    }

    [Fact]
    public void QueuedTapKeepsOriginalWorldIdButDoesNotClaimAClosedConnection()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Motors();
        Assert.True(f.Robot.IsPhysicalRobot);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        f.Rig.Data(Connection(true));f.Rig.Tick();
        uint id=CubeState(bridge).GetProperty("worldObjectId").GetUInt32();
        f.Rig.Data(new ObjectTapped{ObjectID=0,Timestamp=1060720,NumTaps=1,TapTime=180,TapNeg=-56,TapPos=55});f.Rig.Tick(10);
        Assert.Empty(Events(bridge,"cube-tapped"));
        f.Rig.Data(Connection(false));f.Rig.Tick(10);
        f.Rig.Tick(100);
        var eventCube=Assert.Single(Events(bridge,"cube-tapped")).GetProperty("payload").GetProperty("cube");
        Assert.Equal(id,eventCube.GetProperty("worldObjectId").GetUInt32());
        Assert.False(eventCube.GetProperty("connected").GetBoolean());
        Assert.False(eventCube.GetProperty("moving").GetBoolean());
    }

    [Fact]
    public void Session12RecordedTapWasNotTheCancellationAndPickupHadNoMovementPackets()
    {
        var bundle=Environment.GetEnvironmentVariable("COZMO_SESSION12_VISION_BUNDLE");
        if(string.IsNullOrWhiteSpace(bundle))return;
        var radio=new List<(double At,RobotMessage Message)>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"messages.jsonl")))
        {
            if(!new[]{"0xB4","0xB5","0xB6","0xD0","0xF5"}.Any(tag=>line.Contains("\"tag\":\""+tag+"\"",StringComparison.Ordinal)))continue;
            using var doc=JsonDocument.Parse(line);var row=doc.RootElement;
            if(row.GetProperty("outbound").GetBoolean())continue;
            radio.Add((row.GetProperty("atMs").GetDouble(),RobotMessage.Parse(Convert.FromHexString(row.GetProperty("payloadHex").GetString()!))));
        }
        Assert.Single(radio.Where(p=>p.Message is ObjectMoved));Assert.Single(radio.Where(p=>p.Message is ObjectStoppedMoving));
        Assert.Empty(radio.Where(p=>p.Message is ObjectAccel));Assert.Equal(7,radio.Count(p=>p.Message is ObjectTapped));
        var pickedUp=Assert.Single(radio.Where(p=>p.At is >=1056000 and <=1057000&&p.Message is ObjectTapped));
        var tap=Assert.IsType<ObjectTapped>(pickedUp.Message);Assert.Equal(1060720u,tap.Timestamp);
        Assert.Empty(radio.Where(p=>p.At is >=1053610 and <=1071369&&p.Message is ObjectMoved or ObjectStoppedMoving));
        var previous=radio.Last(p=>p.At<pickedUp.At&&p.Message is ObjectConnectionState);
        Assert.True(Assert.IsType<ObjectConnectionState>(previous.Message).Connected);
        var next=radio.First(p=>p.At>pickedUp.At&&p.Message is ObjectConnectionState);
        Assert.False(Assert.IsType<ObjectConnectionState>(next.Message).Connected);
        Assert.InRange(next.At,1071300,1071450);
        // The actual cancellation is the engine's UnexpectedMovement route,
        // not the earlier cube tap. Keep that native safety reaction.
        var trace=new List<(double At,string Key,string Text)>();
        foreach(string line in File.ReadLines(Path.Combine(bundle,"events.jsonl")))
        {
            if(!line.Contains("\"kind\":\"engine-log\"",StringComparison.Ordinal) ||
                !new[]{"MovementComponent.CheckForUnexpectedMovement","IActionRunner.Cancel","robot.reaction_trigger"}.Any(key=>line.Contains(key,StringComparison.Ordinal)))continue;
            using var doc=JsonDocument.Parse(line);var e=doc.RootElement;double at=e.GetProperty("atMs").GetDouble();
            if(at is <368000 or >371000)continue;
            trace.Add((at,e.GetProperty("name").GetString()!,e.GetProperty("text").GetString()!));
        }
        var unexpected=Assert.Single(trace.Where(e=>e.Key.Contains("CheckForUnexpectedMovement")&&e.Text.Contains("TURNED_IN_OPPOSITE_DIRECTION")));
        var cancel=Assert.Single(trace.Where(e=>e.Key=="IActionRunner.Cancel"&&e.Text.Contains("DriveStraight[23]")));
        var reaction=Assert.Single(trace.Where(e=>e.Key=="robot.reaction_trigger"&&e.Text=="UnexpectedMovement"));
        Assert.True(unexpected.At<cancel.At&&cancel.At<=reaction.At);
    }
}
