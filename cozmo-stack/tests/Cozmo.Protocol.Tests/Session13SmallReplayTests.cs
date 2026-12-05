using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using Xunit;
using Xunit.Abstractions;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class Session13SmallReplayTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordedMotionBudgetIsInMillimetersNotAccumulatedTreadRotation(bool session13)
    {
        var bundle=Environment.GetEnvironmentVariable(session13?"COZMO_SESSION13_VISION_BUNDLE":"COZMO_SESSION12_VISION_BUNDLE");
        if(string.IsNullOrEmpty(bundle))return;
        // Session12: last recorded landmark localization wire 418871,
        // subsequent delocalization changes the origin (no artificial pose
        // jump accumulation), explicit hint at 800281 measured 29mm.
        // Session13: origin3 accepted after charger placement 79199; drive-off
        // request 459355, ReactToCliff 463257..471309, state at 514346.
        double from=session13?79199:418871,to=session13?514346:800279;
        var drift=new C2PoseDrift();int accepted=0;
        foreach(var (at,message) in RecordedRobotInput.ReadInbound(bundle,t=>t>=from,to,[0xF0]))
        {
            if(message is not RobotState s||s.Has(RobotStatusFlag.IsPickedUp)||s.Has(RobotStatusFlag.IsFalling))continue;
            // Raw F0 state replay through just the host estimator. The native
            // drive-off platform and cliff reaction windows are observed inputs;
            // this is not a simulation of camera localization success.
            bool ramp=s.Has(RobotStatusFlag.IsOnCharger)||session13&&at>=459365&&at<=460021;
            bool reaction=s.Has(RobotStatusFlag.CliffDetected)||session13&&at>=463257&&at<=471309;
            drift.Observe(s.PoseOriginId,new(s.Pose.X,s.Pose.Y,s.Pose.Angle),s,
                wheelEligible:(s.Status&(uint)UnexpectedMovementDetector.ResetFlags)==0,ramp:ramp,reaction:reaction);
            accepted++;
        }
        var estimate=drift.Snapshot();
        Assert.True(accepted>1000);
        Assert.True(estimate.TravelMm>100);Assert.True(estimate.TurnRadians>6);
        if(session13){Assert.True(estimate.RampMm>0);Assert.True(estimate.ReactionMm>0);Assert.True(estimate.FastTurnRadians>6);}
        // Observations ~29/31mm, not measured covariance. Require the estimate
        // to fall within an order of magnitude, not fit to the two samples.
        double observed=session13?31:29;
        output.WriteLine($"session {(session13?13:12)}: estimate {estimate.EstimateMm:F2} mm vs observed {observed}, previous {(session13 ? .24 : 998)}; travel={estimate.TravelMm:F2}, turn={estimate.TurnRadians:F2}, fast={estimate.FastTurnRadians:F2}, ramp={estimate.RampMm:F2}, reaction={estimate.ReactionMm:F2}");
        Assert.InRange(estimate.EstimateMm,observed/3,observed*3);
        drift.Reset(estimate.OriginId,new(0,0,0),"localization");
        Assert.Equal(0,drift.EstimateMm);
    }

    [Fact]
    public void MotionGrowthUsesPoseDeltaAndDoesNotBridgeDiscontinuities()
    {
        var d=new C2PoseDrift();
        void Step(uint t,uint frame,RoomPose pose,float l,float r,bool ramp=false,bool reaction=false)
            => d.Observe(1,pose,new RobotState{Timestamp=t,PoseFrameId=frame,LwheelSpeedMmps=l,RwheelSpeedMmps=r},ramp:ramp,reaction:reaction);
        Step(100,1,new(0,0,3.1),0,0);
        Step(200,1,new(10,0,3.1),50,50,ramp:true);
        Step(300,1,new(10,0,-3.1),-100,100,reaction:true);
        var before=d.Snapshot();
        Assert.Equal(10,before.TravelMm);
        Assert.InRange(before.TurnRadians,.08,.09);
        Assert.Equal(before.TurnRadians,before.FastTurnRadians,6);
        Assert.Equal(10,before.RampMm);
        Step(400,2,new(10000,10000,0),50,50);
        Step(800,2,new(12000,12000,0),50,50);
        Step(900,2,new(14000,14000,2),0,0);
        Assert.Equal(before.EstimateMm,d.EstimateMm,6);
    }

    [Fact]
    public void LegacyMixedUncertaintyIsUnknownUntilRelabelledAndDoesNotPolluteGeometry()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true,
            engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",
                C2=CozmoC2Settings.Baseline with{MapPlaces=true,MapReanchor=true}});
        var owner=f.Robot;var map=owner.Engine.RoomMap;var now=DateTimeOffset.UtcNow;
        var legacy=new RoomPlace("Orange box",null,new(0,0,0),now,UncertaintyMm:291);
        Assert.NotNull(map.LabelPlace(owner,legacy).Place);
        Assert.Null(Assert.Single(map.Places(owner)).Place.UncertaintyMm);
        Assert.NotNull(map.LabelPlace(owner,legacy with{UncertaintyMm=null,LabelGeometryUncertaintyMm=.1}).Place);
        owner.C2Drift.Unexpected();
        Assert.Equal(5.1,Assert.Single(map.Places(owner)).Place.UncertaintyMm!.Value,6);
        Assert.NotNull(map.ConfirmPlace(owner,null,"Orange box",true,now).Place);
        owner.C2Drift.Reset(owner.CurrentOriginId,new(0,0,0),"landmark");
        Assert.Equal(.1,Assert.Single(map.Places(owner)).Place.UncertaintyMm!.Value,6);
    }
}
