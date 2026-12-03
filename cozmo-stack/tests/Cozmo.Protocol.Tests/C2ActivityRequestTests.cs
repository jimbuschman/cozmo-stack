using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Behavior;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ActivityRequestTests
{
    private static Fixture Create(bool enabled)=>new(preloadAnimations:true,pumpAnimations:true,
        sourceNvEmpty:true,keepNeedsFull:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with {ActivityRequest=enabled}});

    private sealed class Probe(string id):IBehavior
    {
        public string Id=>id;
        public string Class=>"Probe";
        public bool Runnable=true;
        public bool IsRunnable(BehaviorContext c)=>Runnable;
        public double EvaluateScore(BehaviorContext c)=>1;
        public Task StartAsync(BehaviorContext c,BehaviorScope s,CancellationToken t)=>Task.CompletedTask;
        public bool Update(BehaviorContext c,double now)=>false;
        public void Stop(BehaviorStopReason reason){}
    }
    private sealed class Chooser(Probe p):IBehaviorChooser
    {
        public BehaviorChooserType Type=>BehaviorChooserType.StrictPriority;
        public IReadOnlyList<string> BehaviorIds=>new[]{p.Id};
        public ChooserDecision GetDesiredActiveBehavior(IBehavior? current,double running,BehaviorContext ctx,double now)=>
            new(p.Runnable?p:null,"probe",Array.Empty<(string,double,string)>());
    }

    [Fact]
    public void RequestedChildUsesSharedSelectionAndReturnsToNativePickerWithCooldown()
    {
        using var f=Create(true);
        var ctx=new BehaviorContext{Robot=f.Rig.Robot,Triggers=new AnimationTriggerMap()};
        var first=new Probe("first");var requested=new Probe("requested");
        var ordinary=new Activity{Id="Hiking",Chooser=new Chooser(first),Strategy=new ActivityStrategy{ShouldEndDurationSec=60}};
        var strategy=new ActivityStrategy{ShouldEndDurationSec=25};strategy.SetCooldown(30,0);
        var named=new Activity{Id="PlayAlone",Chooser=new Chooser(requested),Strategy=strategy};
        var root=new Activity{Id="Freeplay",Strategy=new ActivityStrategy(),SubActivities=new[]{ordinary,named}};
        var manager=new BehaviorManager(ctx);
        var system=new FreeplaySystem(manager,ctx,root,new Dictionary<string,IBehavior>{{first.Id,first},{requested.Id,requested}},new FreeplayInputs());
        var managed=(IManagedActivity)system;
        Assert.Same(first,managed.GetDesiredActiveBehavior(null,10));Assert.Same(ordinary,system.Current);
        requested.Runnable=false;
        Assert.False(system.RequestHostActivity("PlayAlone",8,11,out string blocked));Assert.Contains("no runnable",blocked);
        requested.Runnable=true;
        Assert.True(system.RequestHostActivity("PlayAlone",8,11,out _));
        Assert.Same(requested,managed.GetDesiredActiveBehavior(null,11));Assert.Same(named,system.Current);
        Assert.Equal(11,named.SelectedAtSec);Assert.Equal(7,system.ActivityTimeLeft(12));
        Assert.Same(requested,managed.GetDesiredActiveBehavior(null,18));Assert.Same(named,system.Current);
        Assert.Same(first,managed.GetDesiredActiveBehavior(null,20));Assert.Same(ordinary,system.Current);
        Assert.Equal(20,strategy.LastEndedSec);
        Assert.False(system.RequestHostActivity("PlayAlone",8,21,out string cooldown));Assert.Contains("cooldown",cooldown);
        Assert.True(system.RequestHostActivity("PlayAlone",8,51,out _));
    }

    [Fact]
    public async Task ShippedActivityIsSelectedAndContextReportsTimeLeft()
    {
        using var f=Create(true);f.Rig.Robot.SetEnableFreeplayActivity(true);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(bridge);
        await client.Initialize();
        Assert.NotEqual("NothingToDo",f.Runtime.FreeplayObserver.Current?.Id);
        var response=(await client.Tool("request-activity",new{name="NothingToDo",durationS=12})).GetProperty("result");
        Assert.False(response.GetProperty("isError").GetBoolean(),response.GetRawText());
        for(int i=0;i<4;i++)f.Motors();
        Assert.Equal("NothingToDo",f.Runtime.FreeplayObserver.Current?.Id);
        var context=(await client.Tool("get_context",new {})).GetProperty("result").GetProperty("structuredContent");
        var observed=context.GetProperty("current").GetProperty("freeplay");
        Assert.Equal("NothingToDo",observed.GetProperty("activity").GetString());
        Assert.InRange(observed.GetProperty("activityTimeLeftS").GetDouble(),0,12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualBridgeRefusesUnknownOrDisabledActivityWithoutChangingFreeplay(bool enabled)
    {
        using var f=Create(enabled);f.Rig.Robot.SetEnableFreeplayActivity(true);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new McpServerTests.Client(bridge);await client.Initialize();
        var before=f.Runtime.FreeplayObserver.Current;
        var result=(await client.Tool("request-activity",new{name=enabled?"Bogus":"Hiking"})).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains(enabled?"unknown":"disabled",result.GetProperty("structuredContent").GetProperty("detail").GetString());
        Assert.Same(before,f.Runtime.FreeplayObserver.Current);
        Assert.Contains(CozmoC2Settings.ActivityRequestName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.DoesNotContain(CozmoC2Settings.ActivityRequestName,CozmoC2Settings.Baseline.ActiveExtensions);
    }
}
