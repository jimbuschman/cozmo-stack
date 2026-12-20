using System.Collections.Concurrent;
using Cozmo.Bridge;
using Cozmo.Conformance;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2EnergyBatteryTests
{
    private static Fixture Create(string dir,bool enabled,bool full=false,bool goHome=false)
    {
        long wall=NativeRewardCanonicalTests.FixedClockMicros+20_000_000;
        _=NativeRewardCanonicalTests.SourceOptions(dir,()=>wall,1f,0);
        var options=HardwareEngineOptions.CreateWithAnimationBudget(PickupPyramidNativeExecutionTests.Resources(),
            filesPath:dir,needsDirectory:dir,deviceIdPath:Path.Combine(dir,"device-id"),blockPoolPath:"",
            clock:()=>wall,localeName:"en-US",keepNeedsFull:full,
            c2:CozmoC2Settings.Baseline with {EnergyBattery=enabled,GoHome=goHome,ChargerDock=goHome,ChargerMemory=goHome});
        var stored=NativeRewardCanonicalTests.StoredBlob(1,1,1,2,1,NativeRewardCanonicalTests.InitialSeconds());
        return new Fixture(preloadAnimations:true,pumpAnimations:true,engineOptions:options,sourceNvEmpty:true,keepNeedsFull:full,
            sourceNvStored:tag=>tag==NeedsManager.NeedsNvKey?stored:null);
    }

    private static void Battery(Fixture f,float voltage,RobotStatusFlag flags=0,double tickMs=1000)
    {
        var rig=f.Rig;rig.Data(rig.MakeState(RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos|flags,
            origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,head:f.Head,liftAngle:f.Lift,battery:voltage));
        rig.Tick(tickMs);
    }

    [Fact]
    public void FallingBatteryFollowsStatedCurveThenChargingRestoresWithoutNativeTimerDrain()
    {
        using var dir=new TempFolder();using var f=Create(dir.Path,true);
        f.Rig.Robot.SetEnableFreeplayActivity(false);var engine=f.Rig.Engine;var needs=engine.Needs;
        Assert.True(needs.NativeLevelsLoaded);Assert.False(needs.IsPaused);
        Assert.Equal(.21f,EngineRobot.C2EnergyFromVolts(3.5f));
        Assert.Equal(0,EngineRobot.C2EnergyFromVolts(3.3f));Assert.Equal(1,EngineRobot.C2EnergyFromVolts(4.1f));
        for(int i=0;i<30;i++)Battery(f,4.1f);
        double high=needs.State.GetNeedLevel(NeedId.Energy);Assert.InRange(high,.97,1);
        Battery(f,3.3f);double first=needs.State.GetNeedLevel(NeedId.Energy);
        Assert.InRange(first,high*.90,high*.99);
        for(int i=0;i<32;i++)Battery(f,3.3f);
        double low=needs.State.GetNeedLevel(NeedId.Energy);
        Assert.InRange(low,0,.2);Assert.Equal(NeedBracketId.Critical,needs.State.GetNeedBracket(NeedId.Energy));
        // A repeated/stale F0 can neither advance the filter nor reintroduce timer Energy decay.
        needs.Update(engine.Timer.SecondsF+61);
        Assert.Equal(low,needs.State.GetNeedLevel(NeedId.Energy));
        Battery(f,3.3f,RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsCharging|RobotStatusFlag.IsChargerOos);
        Assert.True(needs.State.GetNeedLevel(NeedId.Energy)<=low);Assert.False(f.Robot.C2BatteryChargeHold);
        for(int i=0;i<75;i++)Battery(f,3.3f,RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsCharging);
        double recovering=needs.State.GetNeedLevel(NeedId.Energy);
        Assert.InRange(recovering,low+.25,.6);Assert.True(f.Robot.C2BatteryChargeHold);
        for(int i=0;i<120;i++)Battery(f,3.3f,RobotStatusFlag.IsOnCharger|RobotStatusFlag.IsCharging);
        Assert.True(needs.State.GetNeedLevel(NeedId.Energy)>.65);Assert.False(f.Robot.C2BatteryChargeHold);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,true)]
    public void BaselineAndExplicitFullModeDoNotUseBattery(bool enabled,bool full)
    {
        using var dir=new TempFolder();using var f=Create(dir.Path,enabled,full);
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        var needs=f.Rig.Engine.Needs;var before=needs.State.GetNeedLevel(NeedId.Energy);
        for(int i=0;i<30;i++)Battery(f,3.3f);
        Assert.InRange(needs.State.GetNeedLevel(NeedId.Energy),before-.02,before+.001);
        if(full)Assert.True(needs.IsPaused);
        Assert.DoesNotContain(CozmoC2Settings.EnergyBatteryName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.EnergyBatteryName,CozmoC2Settings.McpDefaults.ActiveExtensions);
    }

    [Fact]
    public async Task SevereNativeExpressionThenExistingGoHomeInsteadOfRandomDesperation()
    {
        using var dir=new TempFolder();using var f=Create(dir.Path,true,goHome:true);
        var engine=f.Rig.Engine;var needs=engine.Needs;var manager=f.Robot.BehaviorManagerOwner!;
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        for(int i=0;i<35;i++)Battery(f,3.3f);
        Assert.Equal(NeedBracketId.Critical,needs.State.GetNeedBracket(NeedId.Energy));
        var logs=new ConcurrentQueue<string>();engine.StackLogLine+=logs.Enqueue;
        int requests=0;engine.C2BatteryGoHomeRequested+=(_,_)=>Interlocked.Increment(ref requests);
        using var bridge=new CozmoBridge(f.Rig.Robot);
        int mark=f.Rig.Mark();byte activeAnimation=0;
        f.Rig.Robot.SetEnableFreeplayActivity(true);f.Rig.DefaultTickMs=100;
        bool getIn=false,state=false;
        for(int i=0;i<600 && !logs.Any(s=>s.Contains("one look round for the charger",StringComparison.Ordinal));i++)
        {
            f.AnswerInFlightNv();f.Motors(battery:3.3f);
            foreach(var message in f.Rig.SentSince(mark))
            {
                switch(message)
                {
                    case StartOfAnimation begin: activeAnimation=begin.AnimId;f.Rig.Data(new AnimationStarted{AnimId=activeAnimation});break;
                    case EndOfAnimation: f.Rig.Data(new AnimationEnded{AnimId=activeAnimation});break;
                }
            }
            mark=f.Rig.Mark();
            getIn|=manager.Current?.Id=="Needs_SevereLowEnergyGetIn";
            state|=manager.Current?.Id=="Needs_SevereLowEnergyState";
            await Task.Yield();
        }
        Assert.True(getIn,$"native GetIn absent: {string.Join(" | ",logs.TakeLast(20))}");
        Assert.True(state,$"severe state absent: current {manager.Current?.Id}; {string.Join(" | ",logs.TakeLast(30))}");
        Assert.Equal(1,requests);
        Assert.Contains(logs,s=>s.Contains("C2:energy-battery: critical Energy; requesting C2:go-home"));
        Assert.Contains(logs,s=>s.Contains("one look round for the charger"));
        Assert.DoesNotContain(logs,s=>s.Contains("Needs_SevereLowEnergyState")&&s.Contains("DriveRandom"));
        bridge.Dispose();
        f.Rig.Tick();
    }

    private sealed class TempFolder:IDisposable
    {
        public string Path=Directory.CreateTempSubdirectory("cozmo-energy-battery-test-").FullName;
        public void Dispose()=>Directory.Delete(Path,true);
    }
}
