using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class VisitEdgeBackoffTests
{
    [Fact]
    public void PolicyIsNamedAndOptInOutsideMcp()
    {
        Assert.DoesNotContain(CozmoC2Settings.VisitEdgeBackoffName,CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.VisitEdgeBackoffName,CozmoC2Settings.McpDefaults.ActiveExtensions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalPlannerFailureSuppressesChooserUntilBackoffExpires(bool enabled)
    {
        using var f=new Fixture(preloadAnimations:true,sourceNvEmpty:true,engineOptions:new CozmoEngineOptions
        {
            ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
            C2=CozmoC2Settings.Baseline with { VisitEdgeBackoff=enabled }
        });
        var engine=f.Rig.Engine;var manager=f.Robot.BehaviorManagerOwner!;manager.Activity=null;
        var edge=Assert.IsType<VisitInterestingEdgeBehavior>(f.Runtime.Bound["Hiking_VisitInterestingEdge"]);
        var map=f.M.World.Maps.Current!;
        // Live border drives the real analyzer and selector. Archived geometry blocks the actual path, not the selector.
        map.InsertObject([new(180,-180),new(210,-180),new(210,180),new(180,180)],new SourceMapData(MemoryMapContentType.InterestingEdge,engine.Timer.TimeStampMs,engine.Timer.TimeStampMs));
        Vec2[] hazard=[new(-100,-100),new(100,-100),new(100,100),new(-100,100)];
        // A genuine cliff remains a hard planner refusal under C2 hazard policy.
        map.ReadC2Hazards=()=>[new(default,MemoryMapContentType.Cliff,null,hazard,hazard,0)];
        f.Runtime.AI.Analyzer.AddEnableRequest(1,"edge-test");f.Runtime.AI.Analyzer.Update();
        Assert.False(f.Runtime.AI.Analyzer.ActualBorderResultEmpty());
        Assert.True(edge.EvaluateHostReadiness(f.Runtime.Context).Runnable);
        var failures=new List<double>();
        var logs=new List<string>();engine.StackLogLine+=x=>logs.Add(x);
        var completions=new List<string>();
        using var sub=engine.AnimationMessages.SubscribeMessage(RobotCompletedAction.UnionTag,true,p=>
        {
            if(p is RobotCompletedAction a){completions.Add($"{a.Result:X8}");if(a.Result==(uint)ActionResult.PathPlanningFailedAbort)failures.Add(engine.Timer.Seconds);}
        });
        Assert.True(await manager.SwitchToBehaviorBase(edge,engine.Timer.Seconds));
        for(int i=0;i<200 && failures.Count==0;i++)
        {
            f.Motors();
            if(f.M.GetNativePlanners().Lattice is {} lattice && lattice.CheckPlanningStatus==1)
                Assert.True(SpinWait.SpinUntil(()=>lattice.CheckPlanningStatus!=1,TimeSpan.FromSeconds(10)));
        }
        Assert.True(failures.Count>0,$"running={edge.EngineRunning} current={manager.Current?.Id} state={edge.NativeState} completions={string.Join(",",completions)} logs={string.Join(" | ",logs.TakeLast(75))}");
        for(int i=0;i<10 && edge.EngineRunning;i++)f.Motors();
        Assert.False(edge.EngineRunning);
        f.Runtime.AI.Analyzer.Update();
        var chooser=new ScoringChooser(new[]{edge.NativeScoring!},f.Runtime.Bound,native:true);
        ChooserDecision Choose()=>chooser.GetDesiredActiveBehavior(null,0,f.Runtime.Context,engine.Timer.SecondsF);
        Assert.Equal(!enabled,Choose().Behavior==edge);
        int count=failures.Count,starts=0,majorStarts=0;
        var previous=manager.DasTransition;
        manager.DasTransition=next=>{previous?.Invoke(next);if(next.Id=="ReactToFrustrationMajor")majorStarts++;};
        double until=engine.Timer.Seconds+3;
        while(engine.Timer.Seconds<until)
        {
            if(manager.Current is null && Choose().Behavior==edge)
            {
                Assert.True(await manager.SwitchToBehaviorBase(edge,engine.Timer.Seconds));
                starts++;
            }
            f.Motors();
            if(f.M.GetNativePlanners().Lattice is {} lattice && lattice.CheckPlanningStatus==1)
                Assert.True(SpinWait.SpinUntil(()=>lattice.CheckPlanningStatus!=1,TimeSpan.FromSeconds(10)));
        }
        // The same native planner and mood route runs once in C2, and cannot feed a second
        // major frustration reaction by rapidly restarting this behavior. Baseline can reselect.
        if(enabled)
        {
            Assert.Equal(0,starts);Assert.Equal(count,failures.Count);Assert.InRange(majorStarts,0,1);
            Assert.Null(Choose().Behavior);
        }
        else {Assert.True(starts>0);Assert.True(failures.Count>count);}
        manager.DasTransition=previous;
        manager.Stop(BehaviorStopReason.Interrupted,engine.Timer.Seconds);
        f.Rig.Tick(31000);f.Runtime.AI.Analyzer.Update();
        Assert.Same(edge,Choose().Behavior);
    }
}
