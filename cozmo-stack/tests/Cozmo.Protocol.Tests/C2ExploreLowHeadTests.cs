using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;
using Client=Cozmo.Protocol.Tests.McpServerTests.Client;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2ExploreLowHeadTests
{
    // Drive the host time-limit and scan/capture timers from one monotonic
    // clock; the robot fixture still pumps its normal native action lifecycle.
    private sealed class ExploreClock:TimeProvider
    {
        private readonly object gate=new();private readonly List<ClockTimer> timers=[];
        private long now;
        public override long TimestampFrequency=>1000;
        public override long GetTimestamp()=>Interlocked.Read(ref now);
        public override DateTimeOffset GetUtcNow()=>DateTimeOffset.UnixEpoch.AddMilliseconds(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)
        {
            var timer=new ClockTimer(this,callback,state);lock(gate)timers.Add(timer);timer.Change(dueTime,period);return timer;
        }
        private sealed class ClockTimer(ExploreClock clock,TimerCallback callback,object? state):ITimer
        {
            internal long Due=long.MaxValue,Period=-1;private bool disposed;
            public bool Change(TimeSpan due,TimeSpan period)
            {
                lock(clock.gate)
                {
                    if(disposed)return false;Due=due==Timeout.InfiniteTimeSpan?long.MaxValue:clock.now+(long)due.TotalMilliseconds;
                    Period=period==Timeout.InfiniteTimeSpan?-1:(long)period.TotalMilliseconds;return true;
                }
            }
            internal void Fire()=>callback(state);
            public void Dispose(){lock(clock.gate){disposed=true;Due=long.MaxValue;clock.timers.Remove(this);}}
            public ValueTask DisposeAsync(){Dispose();return ValueTask.CompletedTask;}
        }
        internal void Advance(int milliseconds)
        {
            ClockTimer[] due;
            lock(gate)
            {
                now+=milliseconds;due=timers.Where(t=>t.Due<=now).ToArray();
                foreach(var timer in due)timer.Due=timer.Period>0?now+timer.Period:long.MaxValue;
            }
            foreach(var timer in due)timer.Fire();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SixtySecondExploreCapsLowHeadScanAndReturnsFourActualLegImages(bool nearArrival)
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions
        {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.McpDefaults});
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Head=.45f;f.Motors();
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var clock=new ExploreClock();using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        await using var client=new Client(bridge);await client.Initialize(false);
        int call=await client.Send("tools/call",new {name="explore",arguments=new {maxSeconds=60,detail=true}});
        var manager=f.Robot.BehaviorManagerOwner!;
        var scan=Assert.IsType<NativeSparksLookInPlace>(f.Runtime.Bound["Hiking_LookInPlace360"]);
        uint imageId=1200;DriveToPoseAction? lastDrive=null;
        int completed=0;
        for(int tick=0;tick<500&&clock.GetTimestamp()<62_000;tick++)
        {
            f.Motors();
            if(f.Robot.ActionList.GetCurrentAction() is DriveToPoseAction drive&&drive.Goal is {} goal&&
                !ReferenceEquals(lastDrive,drive)&&clock.GetTimestamp()<60_000)
            {
                Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.FacePositionUpdated));
                Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected));
                Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp));
                lastDrive=drive;
                // Advance virtual travel time while this native action owns
                // the path, not while the scan/capture budget is active.
                clock.Advance(4500);
                if(clock.GetTimestamp()<60_000)
                {
                    // Supplied terminal outcome for the admitted action and
                    // current goal, not a claim of physical robot traversal.
                    f.X=(float)goal.Translation.X;f.Y=(float)goal.Translation.Y;f.Yaw=(float)goal.AngleAroundZ;
                    f.Motors();
                    if(ReferenceEquals(f.Robot.ActionList.GetCurrentAction(),drive))
                    {drive.State=nearArrival&&completed==0?0x04000002u:0;f.Robot.ActionList.Update();completed++;}
                }
            }
            f.Image(imageId++);
            bool scanning=manager.GetReactionLocks().Any(l=>l.Id.StartsWith(CozmoC2Settings.MapExploreName+":scan:"));
            clock.Advance(scanning?500:100);await Task.Delay(5);
        }
        Assert.True(clock.GetTimestamp()>=60_000);
        var rpc=await client.Receive(call);Assert.True(rpc.TryGetProperty("result",out var reply),rpc.GetRawText());
        var data=reply.GetProperty("structuredContent");var report=data.GetProperty("report");
        Assert.Equal("time limit reached",report.GetProperty("reason").GetString());
        Assert.Equal(15000,report.GetProperty("scanBudgetMs").GetDouble());
        Assert.InRange(report.GetProperty("scanActiveMs").GetDouble(),0,15000);
        Assert.Equal(0u,scan.SearchIterations);
        Assert.Equal(0f,f.Head,2);
        Assert.True(report.GetProperty("completedLegs").GetInt32()>=4,report.GetRawText());
        Assert.Equal(completed,report.GetProperty("completedLegs").GetInt32());
        Assert.Equal(nearArrival?1:0,report.GetProperty("nearArrivals").GetInt32());
        Assert.True(report.GetProperty("distanceCoveredMm").GetDouble()>1000,report.GetRawText());
        Assert.Equal(4,report.GetProperty("images").GetArrayLength());
        Assert.Equal(4,report.GetProperty("imageIds").EnumerateArray().Select(id=>id.GetUInt32()).Distinct().Count());
        Assert.Equal(5,reply.GetProperty("content").GetArrayLength());
        foreach(var item in report.GetProperty("images").EnumerateArray())
        {
            Assert.False(item.GetProperty("movingAtCapture").GetBoolean());
            Assert.True(double.IsFinite(item.GetProperty("worldHeadingRad").GetDouble()));
            Assert.Equal("image/png",reply.GetProperty("content")[item.GetProperty("contentIndex").GetInt32()].GetProperty("mimeType").GetString());
        }
        Assert.DoesNotContain(manager.GetReactionLocks(),l=>l.Id.StartsWith(CozmoC2Settings.MapExploreName+":scan:"));
        Assert.True(manager.IsReactionTriggerEnabled(ReactionTrigger.FacePositionUpdated));
        Assert.NotEmpty(f.Rig.Engine.RoomMap.LookedLayers(f.Robot));
    }
    [Fact]
    public void ChooserUsesFarUnlookedFrontierAndSkipsBlockedOrVisited()
    {
        var map=new MemoryMap();
        var looked=new HashSet<LookedCell>{LookedCell.At(150,0),LookedCell.At(300,0)};
        var goal=CozmoBridge.ChooseExploreLeg(map,new(0,0),0,[],looked:looked);
        Assert.NotNull(goal);Assert.Equal(600,goal.Value.XMm,3);
        var skipped=CozmoBridge.ChooseExploreLeg(map,new(0,0),0,[new(600,0)],looked:looked);
        Assert.NotNull(skipped);Assert.NotEqual(goal,skipped);
        Assert.InRange(Math.Sqrt(skipped.Value.XMm*skipped.Value.XMm+skipped.Value.YMm*skipped.Value.YMm),400,1000);
        Assert.True(CozmoBridge.ExploreLegReached(0x04000002,50));
        Assert.False(CozmoBridge.ExploreLegReached(0x04000002,50.01));
        Assert.False(CozmoBridge.ExploreLegReached(0x03000018,0));
    }

    [Fact]
    public async Task ThreeConsecutiveFailuresStopAndSkipEachFrontier()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,engineOptions:new CozmoEngineOptions
        {ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",C2=CozmoC2Settings.McpDefaults});
        f.Rig.Robot.SetEnableFreeplayActivity(false);
        f.M.Vision.SetNativeOuterCalibration(f.M.Vision.Calibration!);
        var clock=new ExploreClock();using var bridge=new CozmoBridge(f.Rig.Robot,timeProvider:clock);
        var pending=BridgeCommandTests.Invoke(bridge,"explore","""{"maxSeconds":60}""");
        var goals=new HashSet<(double X,double Y)>();
        DriveToPoseAction? previous=null;uint image=1900;
        try
        {
            for(int i=0;i<500&&!pending.IsCompleted;i++)
            {
                f.Motors();f.Image(image++);
                if(f.Robot.ActionList.GetCurrentAction() is DriveToPoseAction drive&&drive.Goal is {} goal&&!ReferenceEquals(previous,drive))
                {
                    previous=drive;
                    Assert.True(goals.Add((goal.Translation.X,goal.Translation.Y)));
                    drive.State=0x03000018;
                    f.Robot.ActionList.Update();
                }
                clock.Advance(100);await Task.Delay(5);
            }
            var result=await pending.WaitAsync(TimeSpan.FromSeconds(4));
            var report=result.GetProperty("report");
            Assert.Equal(3,goals.Count);
            Assert.Equal("three failed legs in a row",report.GetProperty("reason").GetString());
            Assert.Equal(3,report.GetProperty("failedLegs").GetInt32());
            Assert.Equal(0,report.GetProperty("completedLegs").GetInt32());
        }
        finally{f.Robot.ActionList.Clear();}
    }
}
