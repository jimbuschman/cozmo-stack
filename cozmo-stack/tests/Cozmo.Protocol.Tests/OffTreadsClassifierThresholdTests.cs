using Cozmo.Protocol;
using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

// reach: unit (substitutes calibrated/physical inputs and native timing; no production owner join)
public sealed class OffTreadsClassifierThresholdTests
{
    [Fact]
    public void SixThresholdConstantsHaveNativeBitPatterns()
    {
        Assert.Equal(0x3FF5BE0B, BitConverter.SingleToInt32Bits(OffTreadsClassifier.OnFacePitchHighRad));
        Assert.Equal(unchecked((int)0xBFB2B8C2), BitConverter.SingleToInt32Bits(OffTreadsClassifier.OnFacePitchLowRad));
        Assert.Equal(0x3FF4CDE840000000L, BitConverter.DoubleToInt64Bits(OffTreadsClassifier.OnBackCentrePhysicalRad));
        Assert.Equal(0x3FFAEB8260000000L, BitConverter.DoubleToInt64Bits(OffTreadsClassifier.OnBackCentreSimulatedRad));
        Assert.Equal(0x3FD0C15240000000L, BitConverter.DoubleToInt64Bits(OffTreadsClassifier.OnBackHalfWidthRad));
        Assert.Equal(0x3F490FDB, BitConverter.SingleToInt32Bits(OffTreadsClassifier.LevelPitchRad));
    }

    [Fact]
    public void PhysicalPitch3FC7F1E1ClassifiesOnBack()
    {
        var c = new OffTreadsClassifier { HeadCalibrated = true, IsPhysical = true };
        float pitch = BitConverter.Int32BitsToSingle(0x3FC7F1E1);
        var s1 = new RobotState { Timestamp = 1, Pose = new RobotPose { Pitch = pitch }, Accel = new AccelData { Y = 9800f }, Status = 0 };
        c.Update(s1, 1000);
        var s2 = new RobotState { Timestamp = 2, Pose = new RobotPose { Pitch = pitch }, Accel = new AccelData { Y = 9800f }, Status = 0 };
        c.Update(s2, 2000);
        Assert.Equal(OffTreadsState.OnBack, c.Current);
    }

    [Fact]
    public void AdjacentPitchBelowPhysicalCentreStaysOnBackBandBoundary()
    {
        // Adjacent value just outside the native half-width must not classify as OnBack.
        var c = new OffTreadsClassifier { HeadCalibrated = true, IsPhysical = true };
        float pitch = BitConverter.Int32BitsToSingle(0x3FC7F1E1) + 0.01f; // adjacent, outside half-width
        var s1 = new RobotState { Timestamp = 1, Pose = new RobotPose { Pitch = pitch }, Accel = new AccelData { Y = 9800f }, Status = 0 };
        c.Update(s1, 1000);
        var s2 = new RobotState { Timestamp = 2, Pose = new RobotPose { Pitch = pitch }, Accel = new AccelData { Y = 9800f }, Status = 0 };
        c.Update(s2, 2000);
        Assert.NotEqual(OffTreadsState.OnBack, c.Current);
    }

    [Fact]
    public void LevelBoundaryAround3F490FDBUsesCandidateSemantics()
    {
        var c = new OffTreadsClassifier { HeadCalibrated = true, IsPhysical = false };
        float pitch = BitConverter.Int32BitsToSingle(0x3F490FDB);
        // level is true at exact boundary; candidate stays OnTreads without pickup
        var s = new RobotState { Timestamp = 1, Pose = new RobotPose { Pitch = pitch }, Accel = new AccelData { Y = 0f }, Status = 0 };
        // Accel Y=0 makes sideDev large (not onSide); pitch not extreme; not onBack; level true.
        c.Update(s, 1000);
        Assert.Equal(OffTreadsState.OnTreads, c.Current);
    }
}
