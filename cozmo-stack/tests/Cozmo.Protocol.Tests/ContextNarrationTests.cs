using System.Text;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class ContextNarrationTests
{
    private sealed class Clock:TimeProvider
    {
        internal DateTimeOffset Now=new(2026,12,2,12,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private static JsonElement Data(JsonElement reply)=>reply.GetProperty("result").GetProperty("structuredContent");
    private static CozmoBridge.NarrationFacts Empty()=>new(null,null,null,null,null,null,[],null,null,null,null,null,null);

    [Fact]
    public void TemplateStatesOnlyTheSuppliedFactsInFirstPerson()
    {
        var facts=Empty() with
        {
            OnCharger=true,Sleep="scheduled",Mood="Happy",Repair="Full",Energy="Normal",Play="Warning",
            Sightings=[new("face",7,"Ada",7000,true,200,4),new("cube",11,null,1000,false,340,-90),new("charger",2,null,1500,false,70,179)],
            LastAction=new("turn-to-face","completed (native Success), physical verified",DateTimeOffset.UnixEpoch),
            Reaction="CliffDetected",LastEventAgeMs=4000,Carrying=true,CarriedObjectId=11,DriftMm=12.4,
        };
        Assert.Equal("I'm on my charger. My sleep timer is scheduled. My mood classification is happy. My recorded needs are repair full, energy normal, play warning. "+
            "I saw Ada about 7 seconds ago, last known about 20 cm ahead of me. I saw the charger about 2 seconds ago, last known about 7 cm behind me. "+
            "I saw cube 11 about 1 second ago, last known about 34 cm to my right. My last recorded action was turn-to-face: completed (native Success), physical verified. "+
            "I'm in reaction CliffDetected. My last recorded activity or significant event was about 4 seconds ago. I'm carrying object 11. My estimated map drift is about 12 mm, not measured position error.",
            CozmoBridge.RenderNarration(facts));
    }

    [Fact]
    public void EmptyFactsAreOmittedAndNarrationNeverExceedsStatedLimits()
    {
        Assert.Equal("",CozmoBridge.RenderNarration(Empty()));
        var partial=Empty() with {Carrying=true,Sightings=[new("face",8,null,null,true,null,null)]};
        Assert.Equal("I saw face 8. I'm carrying an object.",CozmoBridge.RenderNarration(partial));
        var full=partial with {Sightings=Enumerable.Range(0,40).Select(i=>new CozmoBridge.NarrationSighting("face",i,
            new string('界',120),6000,false,100,90)).ToArray()};
        string text=CozmoBridge.RenderNarration(full);
        Assert.InRange(text.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length,1,CozmoBridge.NarrationWordLimit);
        Assert.InRange(Encoding.UTF8.GetByteCount(text),1,CozmoBridge.NarrationByteLimit);
        Assert.EndsWith(".",text);
        Assert.DoesNotContain("sleep",text);Assert.DoesNotContain("mood",text);Assert.DoesNotContain("drift",text);
    }

    [Fact]
    public async Task McpNarratesActualBridgeStateAndActionReceiptWithoutAdvancingCursor()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        var clock=new Clock();using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        f.Motors();f.Robot.Idle.Start(300,330);
        uint stamp=f.Robot.StoredState!.Timestamp;
        uint origin=f.Robot.CurrentOriginId;
        var pose=new EngineGamePose(200,15,60,1,0,0,0,origin);
        f.Rig.Engine.PublishRobotObservedFace(new(7,stamp,pose,new(10,10,20,20),"Ada",[],[],[],[]));
        f.Rig.Engine.DeliverObservedObjectToApp(new(stamp,(uint)ObjectFamily.LightCube,(uint)ObjectType.Block_LIGHTCUBE1,
            21,0,0,20,20,new(0,-200,22,1,0,0,0,origin),0,true));
        f.Rig.Engine.DeliverObservedObjectToApp(new(stamp,(uint)ObjectFamily.Charger,(uint)ObjectType.Charger_Basic,
            22,0,0,20,20,new(150,0,0,1,0,0,0,origin),0,true));
        f.Rig.Engine.DrainAppDelivery();
        clock.Now+=TimeSpan.FromSeconds(1);
        using var cancel=new CancellationTokenSource();
        var action=BridgeCommandTests.Invoke(bridge,"head","""{"radians":0.1}""",cancel.Token);
        for(int i=0;i<60&&!action.IsCompleted;i++){f.Motors();await Task.Delay(5);}
        Assert.Equal(0u,(await action.WaitAsync(TimeSpan.FromSeconds(3))).GetProperty("engineResult").GetUInt32());
        clock.Now+=TimeSpan.FromSeconds(7);
        await using var client=new McpServerTests.Client(bridge);await client.Initialize(normal:false);
        var reply=await client.Tool("get_context",new {narrate=true});
        var data=Data(reply);string text=data.GetProperty("narration").GetString()!;
        Assert.Equal(text,reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.True(data.GetProperty("success").GetBoolean());Assert.Equal(0,data.GetProperty("cursor").GetInt64());
        Assert.True(data.GetProperty("asOfCursor").GetInt64()>0);
        Assert.Contains("I'm off my charger.",text);Assert.Contains("My sleep timer is scheduled.",text);
        Assert.Contains("I saw Ada",text);Assert.Contains("about 20 cm ahead of me",text);
        Assert.Contains("cube 21",text);Assert.Contains("to my right",text);Assert.Contains("the charger",text);
        Assert.Contains("My last recorded action was head:",text);
        Assert.Contains("I'm not carrying anything.",text);
        var detail=Data(await client.Tool("get_context",new {narrate=true,detail=true}));
        Assert.Equal(text,detail.GetProperty("narration").GetString());
        Assert.Equal("head",detail.GetProperty("narrationFacts").GetProperty("lastAction").GetProperty("command").GetString());
        Assert.True(detail.GetProperty("cursor").GetInt64()>0);
        Assert.InRange(Encoding.UTF8.GetByteCount(detail.GetRawText()),1,CozmoBridge.ContextByteLimit);
        Assert.False((await client.Tool("get_context",new {})).GetProperty("result").GetProperty("structuredContent").TryGetProperty("narration",out _));
        Assert.True((await client.Tool("get_context",new {narrate="yes"})).GetProperty("result").GetProperty("isError").GetBoolean());
        // A prior session's face ID and last tool receipt must not be inherited.
        bridge.ReportLinkRecovery("link-lost","fixture owner retired");
        var after=Data(await client.Tool("get_context",new {narrate=true})).GetProperty("narration").GetString()!;
        Assert.DoesNotContain("Ada",after);Assert.DoesNotContain("last recorded action was head",after);
    }
}
