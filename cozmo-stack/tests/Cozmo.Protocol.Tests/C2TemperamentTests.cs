using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using Cozmo.Mcp;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class C2TemperamentTests
{
    private static Fixture Create(bool enabled,string path)=>new(preloadAnimations:true,pumpAnimations:true,
        sourceNvEmpty:true,keepNeedsFull:true,
        engineOptions:new CozmoEngineOptions{ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=path,
            C2=CozmoC2Settings.Baseline with {Temperament=enabled}});

    [Fact]
    public void EveryCataloguedNameComesFromTheShippedFiles()
    {
        var model=MoodModel.Load(PickupPyramidNativeExecutionTests.Resources());
        Assert.Equal(model.Events.Select(e=>e.Name).Order(StringComparer.Ordinal),MoodModel.ShippedEventNames);
        Assert.Equal(34,model.Events.Count);
        var motion=Assert.IsType<EmotionEvent>(model.Event("MotionReact"));
        Assert.Equal(new[]{new EmotionAffector(EmotionType.Happy,.12),new EmotionAffector(EmotionType.Excited,.12),
            new EmotionAffector(EmotionType.Calm,-.12)},motion.Affectors);
        Assert.Contains(CozmoC2Settings.TemperamentName,CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.DoesNotContain(CozmoC2Settings.TemperamentName,CozmoC2Settings.Baseline.ActiveExtensions);
    }

    [Fact]
    public async Task ActualMcpNamedEventUsesShippedAffectorsAndUnknownDoesNotChangeMood()
    {
        using var dir=new TempFolder();
        using var f=Create(true,dir.Path);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        var mood=f.Robot.MoodOwner!;
        var before=mood.Snapshot();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var client=new McpServerTests.Client(bridge);
        await client.Initialize();
        var reply=(await client.Tool("emotion-event",new{name="StackSucceeded"})).GetProperty("result");
        Assert.False(reply.GetProperty("isError").GetBoolean(),reply.GetRawText());
        Assert.Equal(Math.Clamp((float)before[EmotionType.Happy]+.12f,-1f,1f),mood[EmotionType.Happy]);
        Assert.Equal(Math.Clamp((float)before[EmotionType.Confident]+.2f,-1f,1f),mood[EmotionType.Confident]);
        foreach(var axis in Enum.GetValues<EmotionType>().Except(new[]{EmotionType.Happy,EmotionType.Confident}))
            Assert.Equal(before[axis],mood[axis]);
        var after=mood.Snapshot();
        reply=(await client.Tool("emotion-event",new{name="stacksucceeded"})).GetProperty("result");
        Assert.True(reply.GetProperty("isError").GetBoolean());
        Assert.Contains("Unknown",reply.GetProperty("structuredContent").GetProperty("detail").GetString());
        Assert.Equal(after,mood.Snapshot());
        var context=(await client.Tool("get_context",new{})).GetProperty("result").GetProperty("structuredContent");
        var observed=context.GetProperty("current").GetProperty("mood");
        Assert.Equal(9,observed.GetProperty("values").EnumerateObject().Count());
        Assert.Equal(mood[EmotionType.Happy],observed.GetProperty("values").GetProperty("Happy").GetDouble());
        Assert.Equal(9,observed.GetProperty("temperament").EnumerateObject().Count());
    }

    [Fact]
    public void NativeDecayReturnsToLearnedNeutralAndReloadsOnlyTheNeutral()
    {
        using var dir=new TempFolder();
        double happy;
        using(var f=Create(true,dir.Path))
        {
            f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
            var mood=f.Robot.MoodOwner!;
            double start=f.Rig.Engine.Timer.Seconds;
            for(int i=0;i<20;i++)
            {
                mood.Trigger("StackSucceeded",start+i*30);
                for(int j=1;j<=30;j++)mood.Advance(start+i*30+j);
            }
            for(int i=601;i<=800;i++)mood.Advance(start+i);
            happy=mood.TemperamentSnapshot()![EmotionType.Happy];
            Assert.InRange(happy,.03,.6);
            Assert.Equal(happy,mood[EmotionType.Happy],3); // the mood trails a neutral that now also relaxes toward zero
            Assert.True(File.Exists(System.IO.Path.Combine(dir.Path,"temperament","00000002.json")));
            mood.Trigger("StackSucceeded",start+801);
            Assert.True(mood[EmotionType.Happy]>happy); // transient is not saved at retirement
        }
        using(var f=Create(true,dir.Path))
        {
            var mood=f.Robot.MoodOwner!;
            Assert.Equal(happy,mood.TemperamentSnapshot()![EmotionType.Happy],3); // relaxed slightly toward zero before it was saved
            Assert.Equal(happy,mood[EmotionType.Happy],3);
        }
    }

    [Fact]
    public void ALearnedSadNeutralRelaxesTowardZeroWhenNothingHappens()
    {
        // Robot session 2026-12-15: a persisted Happy -0.87 never recovered; mood and neutral only chased each other.
        using var dir=new TempFolder();
        var folder=System.IO.Path.Combine(dir.Path,"temperament");Directory.CreateDirectory(folder);
        File.WriteAllText(System.IO.Path.Combine(folder,"00000002.json"),"{\"Version\":1,\"Serial\":2,\"Values\":[-0.87,0,0,0,0,0,0,0,0]}");
        using var f=Create(true,dir.Path);
        var mood=f.Robot.MoodOwner!;
        Assert.Equal(-.87,mood.TemperamentSnapshot()![EmotionType.Happy],2);
        double start=f.Rig.Engine.Timer.Seconds;
        for(int i=1;i<=7200;i+=10)mood.Advance(start+i);
        double after=mood.TemperamentSnapshot()![EmotionType.Happy];
        Assert.InRange(after,-.4,-.2); // about e^-1 of it left after two quiet hours
        Assert.Equal(after,mood[EmotionType.Happy],2);
    }

    [Fact]
    public void AFileForDifferentSerialCannotSeedThisRobot()
    {
        using var dir=new TempFolder();
        var folder=System.IO.Path.Combine(dir.Path,"temperament");Directory.CreateDirectory(folder);
        var path=System.IO.Path.Combine(folder,"00000002.json");
        File.WriteAllText(path,"{\"Version\":1,\"Serial\":3,\"Values\":[0.7,0,0,0,0,0,0,0,0]}");
        using var f=Create(true,dir.Path);
        Assert.Equal(0,f.Robot.MoodOwner!.TemperamentSnapshot()![EmotionType.Happy],4);
    }

    [Fact]
    public async Task BaselineRefusesHostEventAndNativeDecayStillReturnsToZero()
    {
        using var dir=new TempFolder();
        using var f=Create(false,dir.Path);
        f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        var mood=f.Robot.MoodOwner!;
        Assert.Null(mood.TemperamentSnapshot());
        using var bridge=new CozmoBridge(f.Rig.Robot);await using var client=new McpServerTests.Client(bridge);
        await client.Initialize();
        var result=(await client.Tool("emotion-event",new{name="StackSucceeded"})).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("disabled",result.GetProperty("structuredContent").GetProperty("detail").GetString());
        var t=f.Rig.Engine.Timer.Seconds;
        Assert.True(mood.Trigger("StackSucceeded",t));mood.Advance(t+151);
        Assert.Equal(0,mood[EmotionType.Happy]);Assert.False(Directory.Exists(System.IO.Path.Combine(dir.Path,"temperament")));
    }

    private sealed class TempFolder:IDisposable
    {
        public string Path=Directory.CreateTempSubdirectory("cozmo-temperament-test-").FullName;
        public void Dispose()=>Directory.Delete(Path,true);
    }
}
