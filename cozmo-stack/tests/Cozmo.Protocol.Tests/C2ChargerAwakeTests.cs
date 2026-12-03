using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ChargerAwakeTests
{
    private static Fixture Create(bool enabled)=>new(preloadAnimations:true,pumpAnimations:true,sourceNvEmpty:true,keepNeedsFull:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {ChargerAwake=enabled}});
    private static async Task ArmNativePlacement(Fixture f)
    {
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.Motors(RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsCharging);
        Assert.True(f.Rig.Robot.Sensors.OnChargerContacts);
        var owner=f.Robot;var manager=owner.BehaviorManagerOwner!;
        var reaction=Assert.IsType<ReactToOnChargerBehavior>(f.Runtime.Bound["ReactToOnCharger"]);
        if(!ReferenceEquals(manager.Current,reaction))
            Assert.True(await manager.SwitchToBehaviorBase(reaction,f.Rig.Engine.Timer.SecondsF));
        Assert.Equal(300f,reaction.TimeTilSleepSec);Assert.Equal(330f,reaction.TimeTilDisconnectionSec);
        Assert.True(owner.Idle.FaceOffDeadline>0&&owner.Idle.DisconnectDeadline>0);
    }
    private static void Advance(Fixture f,double absoluteSeconds)
    {
        f.Rig.Engine.Timer.UpdateTime((long)Math.Round(absoluteSeconds*1e9));
        f.Robot.Idle.Update(); // native first subcomponent in Robot::Update 0x00513BE2
    }

    [Fact]
    public void ExtensionIsOffInBaselineAndOnForMcp()
    {
        Assert.DoesNotContain(CozmoC2Settings.ChargerAwakeName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.ChargerAwakeName,CozmoC2Settings.McpDefaults.ActiveExtensions);
    }

    [Fact]
    public async Task ActualMcpCallsPauseBothNativeDeadlinesPast330SecondsThenResumeRemainingTime()
    {
        using var f=Create(true);await ArmNativePlacement(f);
        var rig=f.Rig;var idle=f.Robot.Idle;var clock=rig.Engine.Timer;
        double start=clock.Seconds;float face=idle.FaceOffDeadline,disconnect=idle.DisconnectDeadline;
        int sleeps=0;var factory=rig.Engine.CreateGoToSleepSequence!;
        rig.Engine.CreateGoToSleepSequence=owner=>{sleeps++;return factory(owner);};
        var logs=new List<string>();rig.Engine.StackLogLine+=logs.Add;
        using var bridge=new CozmoBridge(rig.Robot);await using var client=new McpServerTests.Client(bridge);await client.Initialize(normal:false);
        foreach(double seconds in new[]{0d,100,200,300,340})
        {
            Advance(f,start+seconds);
            var reply=await client.Tool("get_state",new {});
            Assert.False(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        }
        Assert.Equal(0,sleeps);Assert.Equal(2,rig.Engine.ConnectionState);
        Assert.Equal(face+340,idle.FaceOffDeadline,2);Assert.Equal(disconnect+340,idle.DisconnectDeadline,2);
        // Last call at +340; hold expires exactly at +460. No reset to a new
        // arbitrary deadline: the full 300/330 s is still left in this trace.
        Advance(f,start+460);Assert.Equal(face+460,idle.FaceOffDeadline,2);
        Advance(f,face+459.9);Assert.Equal(0,sleeps);
        Advance(f,face+460.1);Assert.Equal(1,sleeps);Assert.Equal(0f,idle.FaceOffDeadline);
        Assert.True(idle.DisconnectDeadline>0);Assert.Equal(2,rig.Engine.ConnectionState);
        Advance(f,disconnect+460.1);Assert.Equal(0f,idle.DisconnectDeadline);
        Assert.Contains(logs,l=>l.Contains("C2:charger-awake")&&l.Contains("held"));
        Assert.Contains(logs,l=>l.Contains("C2:charger-awake")&&l.Contains("resumed"));
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task NoRecentMcpCallOrBaselineUsesTheOriginalDeadlines(bool enabled,bool call)
    {
        using var f=Create(enabled);await ArmNativePlacement(f);
        var idle=f.Robot.Idle;float face=idle.FaceOffDeadline,disconnect=idle.DisconnectDeadline;
        using var bridge=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(bridge);await client.Initialize(normal:false);
        if(call)await client.Tool("get_state",new {});
        Advance(f,face-.1);Assert.Equal(face,idle.FaceOffDeadline);
        Advance(f,face+.1);Assert.Equal(0f,idle.FaceOffDeadline);
        Assert.Equal(disconnect,idle.DisconnectDeadline);
        Advance(f,disconnect+.1);Assert.Equal(0f,idle.DisconnectDeadline);
    }

    [Fact]
    public async Task ACallAfterAnIdleGapDoesNotRetroactivelyHoldAndExplicitRequestsAndCancelStillWin()
    {
        using var f=Create(true);await ArmNativePlacement(f);
        var idle=f.Robot.Idle;double start=f.Rig.Engine.Timer.Seconds;float originalFace=idle.FaceOffDeadline;
        using var bridge=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(bridge);await client.Initialize(normal:false);
        await client.Tool("get_state",new {});
        Advance(f,start+160); // 120 seconds held, then 40 seconds counted down.
        Assert.Equal(originalFace+120,idle.FaceOffDeadline,2);
        await client.Tool("get_state",new {});
        Advance(f,start+200);Assert.Equal(originalFace+160,idle.FaceOffDeadline,2);
        // Explicit (non-placement) StartIdleTimeout remains unheld, retaining
        // the native earlier candidate rule 0x0052CFE4..0x0052D066.
        idle.Start(30,60);
        float explicitFace=idle.FaceOffDeadline;float explicitDisconnect=idle.DisconnectDeadline;
        Advance(f,start+220);await client.Tool("get_state",new {});
        Assert.Equal(explicitFace,idle.FaceOffDeadline);Assert.Equal(explicitDisconnect,idle.DisconnectDeadline);
        idle.Cancel();Assert.Equal(-1f,idle.FaceOffDeadline);Assert.Equal(-1f,idle.DisconnectDeadline);
        Advance(f,start+500);Assert.Equal(-1f,idle.FaceOffDeadline);Assert.Equal(-1f,idle.DisconnectDeadline);
    }
}
