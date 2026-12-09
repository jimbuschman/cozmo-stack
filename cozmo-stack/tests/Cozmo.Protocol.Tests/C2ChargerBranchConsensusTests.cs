using Cozmo.Robot.Vision;
using Xunit;

namespace Cozmo.Protocol.Tests;

// C2:charger-flat multi-view branch consensus (2026-12-09): the true planar branch keeps its world yaw while the
// mirrored branch swings with the viewing direction; the consensus follows the branch that stays put.
public sealed class C2ChargerBranchConsensusTests
{
    private static double Deg(double d)=>d*Math.PI/180;

    [Fact]
    public void FollowsTheBranchThatStaysPutAcrossViewpoints()
    {
        var c=new C2ChargerBranchConsensus();
        // True yaw 175 deg; the mirror is reflected about the viewing bearing, which sweeps 165..185 deg.
        double last=0;
        for(int i=0;i<40;i++)
        {
            double view=165+i*0.5,truth=175,mirror=2*view-truth;
            // Present the mirror as branch A on even frames so ordering cannot decide.
            last=(i%2==0?c.Add(1,Deg(mirror),Deg(truth)):c.Add(1,Deg(truth),Deg(mirror)))??double.NaN;
        }
        Assert.InRange(C2ChargerBranchConsensus.AngleDistance(last,Deg(175)),0,1e-9);
    }

    [Fact]
    public void HoldsThroughAStillApproachAfterSeeingTheChargerFromSeveralAngles()
    {
        // From one viewpoint alone the two branches fit equally well (nothing can separate them). Once he has
        // seen the charger from a few angles, a still stretch (the final approach) must not flip the choice.
        var c=new C2ChargerBranchConsensus();
        for(int i=0;i<10;i++){double view=170+i;c.Add(1,Deg(2*view-175),Deg(175));}
        for(int i=0;i<20;i++)
        {
            // Alternating order and small noise: the estimate must stay on one branch.
            double n=(i%3-1)*0.2;
            double e=(i%2==0?c.Add(1,Deg(186+n),Deg(175-n)):c.Add(1,Deg(175+n),Deg(186-n)))??double.NaN;
            Assert.True(C2ChargerBranchConsensus.AngleDistance(e,Deg(175))<Deg(1),$"frame {i} jumped to {e*180/Math.PI:F1}");
        }
    }

    [Fact]
    public void ResetsWhenTheOriginChanges()
    {
        var c=new C2ChargerBranchConsensus();
        for(int i=0;i<10;i++)c.Add(1,Deg(175),Deg(160+i));
        Assert.Equal(10,c.Count);
        var e=c.Add(2,Deg(90),Deg(100));
        Assert.Equal(1,c.Count);
        Assert.Null(e); // one view cannot choose a branch
        Assert.Null(c.Estimate);
    }

    [Fact]
    public void WrapsAroundPlusMinusPi()
    {
        var c=new C2ChargerBranchConsensus();
        double e=0;
        for(int i=0;i<20;i++)
        {
            double view=170+i,truth=179.5,mirror=2*view-truth; // truth straddles +-180 with the noise below
            double t=truth+(i%2==0?1:-0.5);
            e=c.Add(1,Deg(t>180?t-360:t),Deg(mirror))??double.NaN;
        }
        Assert.True(C2ChargerBranchConsensus.AngleDistance(e,Deg(180))<Deg(1.5));
    }

    [Fact]
    public void ResetForgetsViewsFromAnEarlierApproach()
    {
        // Robot session 2026-12-09, dock D: many earlier views favoured the -5 deg branch; after odometry drift the
        // current approach's views favour -13 deg. Without a reset the old views outvote them.
        var c=new C2ChargerBranchConsensus();
        for(int i=0;i<40;i++)c.Add(1,Deg(-5),Deg(-25));
        double stale=0;for(int i=0;i<5;i++)stale=c.Add(1,Deg(-13),Deg(7))!.Value;
        Assert.True(C2ChargerBranchConsensus.AngleDistance(stale,Deg(-5))<Deg(0.5));
        c.Reset();Assert.Equal(0,c.Count);
        double? fresh=null;for(int i=0;i<5;i++)fresh=c.Add(1,Deg(-13),Deg(7));
        Assert.True(C2ChargerBranchConsensus.AngleDistance(fresh!.Value,Deg(-13))<Deg(0.5));
    }

    [Fact]
    public void ASingleViewLeavesTheChoiceToTheLowerRmsBranch()
    {
        // Robot session 2026-12-09 dock 2: right after the mount reset one view decided the branch.
        var c=new C2ChargerBranchConsensus();
        Assert.Null(c.Add(1,Deg(171),Deg(177)));
        Assert.NotNull(c.Add(1,Deg(171),Deg(177)));
    }
}
