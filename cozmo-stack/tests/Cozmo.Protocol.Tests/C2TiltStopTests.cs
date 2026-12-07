using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Bridge;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2TiltStopTests
{
    private static bool Physical(RobotState s)=>(s.Status&(uint)(RobotStatusFlag.IsPickedUp|RobotStatusFlag.IsFalling|RobotStatusFlag.IsOnCharger|
        RobotStatusFlag.IsCarryingBlock|RobotStatusFlag.IsPickingOrPlacing|RobotStatusFlag.CliffDetected))==0;
    private static readonly byte[] Out=[0x32,0x33,0x39,0x3A,0x3B,0x3C,0x41,0x42,0x43];
    private static readonly byte[] In=[0xC4,0xC6,0xD4,0xF0];
    private static IEnumerable<(double At,bool Outbound,RobotMessage Message)> Commands(string bundle,double from,double to)=>
        RecordedRobotInput.ReadInbound(bundle,t=>t>=from,to,In,discardRetries:true).Select(e=>(e.At,false,e.Message))
        .Concat(RecordedRobotInput.ReadOutbound(bundle,t=>t>=from,to,Out).Select(e=>(e.At,true,e.Message))).OrderBy(e=>e.At);
    [Fact]
    public void RecordedFallFiresBeforeD4AtTheMeasuredPitchDrop()
    {
        string? bundle=Environment.GetEnvironmentVariable("COZMO_DEC6_DESK_EDGE_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        var tracker=new C2TiltTracker();uint? stopped=null;int states=0;
        foreach(var row in Commands(bundle,1270700,1275070.8))
        {
            if(row.Outbound)tracker.Sent(row.Message);
            else if(row.Message is RobotState s)
            {
                states++;
                if(tracker.State(s,new Cozmo.Robot.Radians(s.Pose.Pitch).Value,true,Physical(s)) is {} stop)
                {
                    Assert.Null(stopped);stopped=s.Timestamp;
                    Assert.Equal("path",stop.Motion);
                    Assert.InRange(stop.Baseline,.03f,.04f);
                    Assert.InRange(stop.Pitch,-.38f,-.37f);
                }
            }
            else tracker.Received(row.Message);
        }
        Assert.True(states>100);Assert.Equal(1280415u,stopped);
    }

    [Theory]
    [InlineData("COZMO_LLM_SESSION_BUNDLE")]
    [InlineData("COZMO_DEC4_HEADING_BUNDLE")]
    [InlineData("COZMO_DEC7_DESK_EDGE_BUNDLE")]
    [InlineData("COZMO_SESSION11_CHARGER_BUNDLE")]
    [InlineData("COZMO_SESSION13_PICKUP_BUNDLE")]
    [InlineData("COZMO_SESSION6_SLOPE_BUNDLE")]
    public void NormalRecordedDrivingDockingPickupAndSlopeNeverTrigger(string env)
    {
        string? bundle=Environment.GetEnvironmentVariable(env);
        if(string.IsNullOrEmpty(bundle))return;
        var tracker=new C2TiltTracker();int states=0;
        foreach(var row in Commands(bundle,0,double.MaxValue))
        {
            if(row.Outbound)tracker.Sent(row.Message);
            else if(row.Message is RobotState s)
            {
                states++;
                Assert.Null(tracker.State(s,new Cozmo.Robot.Radians(s.Pose.Pitch).Value,true,Physical(s)));
            }
            else tracker.Received(row.Message);
        }
        Assert.True(states>100);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AcceptedF0StopsOwnedPathLearnsAndPublishesOnlyWhenEnabled(bool enabled)
    {
        string directory=Directory.CreateTempSubdirectory("cozmo-tilt-stop-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:new CozmoEngineOptions{
                ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=directory,
                C2=new(){TiltStop=enabled,SurfaceBoundary=enabled}});
            f.Rig.Robot.SetEnableFreeplayActivity(false);
            using var bridge=new CozmoBridge(f.Rig.Robot);
            void State(float pitch,bool moving,int x)
            {
                var s=f.Rig.MakeState(RobotStatusFlag.IsBodyAccMode|RobotStatusFlag.HeadInPos|RobotStatusFlag.LiftInPos|
                    (moving?RobotStatusFlag.IsPathing|RobotStatusFlag.AreWheelsMoving:0),origin:f.Robot.CurrentOriginId,frame:f.Robot.PoseFrameId,x:x);
                s.Pose.Pitch=pitch;s.CurrPathSegment=moving?(sbyte)0:(sbyte)-1;s.LwheelSpeedMmps=s.RwheelSpeedMmps=moving?55:0;
                f.Rig.Data(s);f.Rig.Tick();
            }
            State(.0351f,false,0);
            var path=f.Rig.Robot.Motion.Path;
            Assert.Equal(0,path.ExecuteCustomPath([new PathSegment.Line(-20,0,200,0,55,100,100)],false));
            int mark=f.Rig.Mark();
            State(-.216f,true,80);State(-.279f,true,82);
            Assert.Empty(f.Rig.SentSince(mark).OfType<StopAllMotors>());
            State(-.377f,true,85);
            if(!enabled)
            {
                Assert.Empty(f.Rig.SentSince(mark).OfType<StopAllMotors>());
                Assert.DoesNotContain(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="tilt-stop");
                return;
            }
            Assert.NotEmpty(f.Rig.SentSince(mark).OfType<StopAllMotors>());
            Assert.NotEmpty(f.Rig.SentSince(mark).OfType<ClearPath>());
            var stop=Assert.Single(f.Rig.Engine.SurfaceBoundary.Status(f.Robot,f.M.World).LearnedStops!);
            Assert.True(stop.LocalOnly);Assert.Equal(0,stop.Flags);
            var ev=Assert.Single(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="tilt-stop");
            Assert.True(ev.GetProperty("significant").GetBoolean());
            Assert.Equal("path",ev.GetProperty("payload").GetProperty("motion").GetString());
            State(-.5f,true,87);
            Assert.Single(bridge.ReadEvents().GetProperty("events").EnumerateArray(),e=>e.GetProperty("type").GetString()=="tilt-stop");
        }
        finally{Directory.Delete(directory,true);}
    }

    [Fact]
    public void PositiveSlopeLevelingIsNotForwardTiltAndNegativeOffsetIsPreserved()
    {
        var tracker=new C2TiltTracker();
        var state=new RobotState{PoseOriginId=1,Status=(uint)(RobotStatusFlag.AreWheelsMoving|RobotStatusFlag.IsPathing),LwheelSpeedMmps=50,RwheelSpeedMmps=50};
        Assert.Null(tracker.State(state,.352344f,true,true));
        tracker.Sent(new ExecutePath{EventId=1});
        Assert.Null(tracker.State(state,-.009054f,true,true)); // captured slope put-down: nose-up to level
        Assert.NotNull(tracker.State(state,-.377f,true,true));
        tracker=new C2TiltTracker();
        Assert.Null(tracker.State(state,-.2f,true,true));
        tracker.Sent(new ExecutePath{EventId=2});
        Assert.Null(tracker.State(state,-.42f,true,true)); // sloped resting offset, not absolute threshold
        Assert.NotNull(tracker.State(state,-.57f,true,true));
    }

    [Fact]
    public void RepeatedDirectTurnTargetsRetainBaselineUntilMatchingTerminalAck()
    {
        var tracker=new C2TiltTracker();
        var state=new RobotState{PoseOriginId=1,Status=(uint)RobotStatusFlag.AreWheelsMoving,LwheelSpeedMmps=50,RwheelSpeedMmps=-50};
        Assert.Null(tracker.State(state,0,true,true));
        tracker.Sent(new SetBodyAngle{ActionId=1});
        Assert.Null(tracker.State(state,-.2f,true,true));
        tracker.Sent(new SetBodyAngle{ActionId=2});
        tracker.Received(new MotorActionAck{ActionId=1});
        Assert.NotNull(tracker.State(state,-.36f,true,true));
        tracker.Sent(new SetBodyAngle{ActionId=3});tracker.Received(new MotorActionAck{ActionId=3});
        Assert.Null(tracker.State(state,-.75f,true,true));
    }

    [Fact]
    public void SwitchIsNamedAndOptInOutsideMcp()
    {
        Assert.False(CozmoC2Settings.Baseline.TiltStop);
        Assert.True(CozmoC2Settings.McpDefaults.TiltStop);
        Assert.Contains(CozmoC2Settings.TiltStopName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.False(CozmoC2Settings.McpDefaults.Without(["tilt-stop"]).TiltStop);
    }
}
