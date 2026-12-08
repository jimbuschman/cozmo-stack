using Cozmo.Bridge;
using Cozmo.Protocol;
using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class CustomCarryLoadEvidenceTests
{
    [Fact]
    public void RequiresPositivePickupLoadSameGenerationAndFreshSettledState()
    {
        var state = new RobotState { Timestamp=1100, PoseOriginId=3, LiftAngle=RobotState.LiftAngleRadFromHeight(92),
            Status=(uint)(RobotStatusFlag.IsCarryingBlock|RobotStatusFlag.LiftInPos) };
        var positive = new PickupLoadEvidence(1,3,7,1000,true);
        bool Check(PickupLoadEvidence? evidence,(uint? Id,ulong Generation) identity,uint frame=1090) =>
            CozmoBridge.CustomLoadConfirmed(evidence,1,3,identity,state,frame,92);
        Assert.True(Check(positive,(1,7)));
        Assert.False(Check(null,(1,7)));
        Assert.False(Check(positive with {HasLoad=false},(1,7)));
        Assert.False(Check(positive,(1,8)));
        Assert.False(Check(positive,(null,7)));
        Assert.False(Check(positive with {ObjectId=2},(1,7)));
        Assert.False(Check(positive with {Origin=2},(1,7)));
        Assert.False(Check(positive,(1,7),1000));
        Assert.False(Check(positive,(1,7),1101));
        state.Timestamp=3100; Assert.False(Check(positive,(1,7)));
        state.Timestamp=1100; state.Status=(uint)RobotStatusFlag.LiftInPos; Assert.False(Check(positive,(1,7)));
        state.Status=(uint)(RobotStatusFlag.IsCarryingBlock|RobotStatusFlag.LiftInPos|RobotStatusFlag.IsPickingOrPlacing); Assert.False(Check(positive,(1,7)));
        state.Status=(uint)(RobotStatusFlag.IsCarryingBlock|RobotStatusFlag.LiftInPos); state.LiftAngle=0; Assert.False(Check(positive,(1,7)));
    }

    [Theory]
    [InlineData("COZMO_DEC8_DOCK_SIGHTINGS_BUNDLE",243150,247250,true,1)]
    [InlineData("COZMO_DEC6_DESK_EDGE_BUNDLE",554220,555500,false,2)]
    public void RecordedPositiveAndMissDifferInDaNotF0CarryBit(string env,double from,double to,bool expected,uint id)
    {
        if(Environment.GetEnvironmentVariable(env) is not {Length:>0} bundle)return;
        var input=RecordedRobotInput.ReadInbound(bundle,at=>at>=from&&at<=to,to,[0xDA,0xF0],discardRetries:true).ToArray();
        var load=Assert.Single(input.Select(x=>x.Message).OfType<LiftLoad>());
        Assert.Equal(expected,load.Field0);
        var states=input.Select(x=>x.Message).OfType<RobotState>().Where(s=>s.Has(RobotStatusFlag.IsCarryingBlock)&&s.Has(RobotStatusFlag.LiftInPos)&&!s.Has(RobotStatusFlag.IsPickingOrPlacing)&&Math.Abs(s.LiftHeightMm-92)<=1).ToArray();
        Assert.NotEmpty(states); // Both captures report a carry bit even when DA=false.
        var state=states[^1];
        // Deliberately supply equal carry ID/generation for both: DA00 must still fail.
        var evidence=new PickupLoadEvidence(id,state.PoseOriginId,1,state.Timestamp-60,load.Field0);
        Assert.Equal(expected,CozmoBridge.CustomLoadConfirmed(evidence,id,state.PoseOriginId,(id,1),state,state.Timestamp,92));
    }
}
