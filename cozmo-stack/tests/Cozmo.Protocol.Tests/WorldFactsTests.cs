using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Robot;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;

namespace Cozmo.Protocol.Tests;
[Collection("SteppedBehavior missing-report statics")]
public sealed class WorldFactsTests
{
    private static CozmoEngineOptions Options(string path,bool enabled=true)=>new()
    {
        ResourcesPath=PickupPyramidNativeExecutionTests.Resources(),BlockPoolPath="",FilesPath=path,
        C2=CozmoC2Settings.Baseline with {WorldFacts=enabled,QuietState=enabled,MapPlaces=enabled}
    };
    private static Task<JsonElement> Invoke(CozmoBridge b,string name,object args)=>b.ExecuteAsync(name,JsonSerializer.SerializeToElement(args));
    private static JsonElement Fact(JsonElement answer)=>answer.GetProperty("report").GetProperty("fact");
    private static JsonElement Facts(JsonElement answer)=>answer.GetProperty("report").GetProperty("facts");
    [Fact]
    public async Task NoteSurvivesRestartAppearsInStartupAndCompactStateAndForgetRemovesIt()
    {
        string dir=Directory.CreateTempSubdirectory("cozmo-facts-").FullName;
        try
        {
            Guid id;uint serial;
            using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir)))
            using(var b=new CozmoBridge(f.Rig.Robot))
            {
                serial=f.Rig.Engine.AcquiredSerialNumber!.Value;
                f.Rig.Robot.SetEnableFreeplayActivity(false);int mark=f.Rig.Mark();
                var created=await Invoke(b,"remember-fact",new {text="He is on a desk",tag="surface"});
                Assert.Equal("confirmed",created.GetProperty("status").GetString());
                id=Fact(created).GetProperty("factId").GetGuid();
                Assert.Empty(f.Rig.SentSince(mark));
                Assert.Empty(f.Rig.Engine.RoomMap.Places(f.Robot)); // driver note is not a map constraint
                Assert.Equal(id,Assert.Single(b.GetDriverState(false).GetProperty("worldFacts").GetProperty("facts").EnumerateArray()).GetProperty("factId").GetGuid());
                Assert.Contains("He is on a desk",b.WorldFactSessionInstructions());
            }
            using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir)))
            using(var b=new CozmoBridge(f.Rig.Robot))
            {
                Assert.Equal(serial,f.Rig.Engine.AcquiredSerialNumber);
                var list=await Invoke(b,"list-facts",new {});
                var fact=Assert.Single(Facts(list).EnumerateArray());
                Assert.Equal(id,fact.GetProperty("factId").GetGuid());Assert.Equal("He is on a desk",fact.GetProperty("text").GetString());
                Assert.True(b.GetContext().GetProperty("worldFacts").GetProperty("available").GetBoolean());
                Assert.Equal(id,Assert.Single(b.GetContext().GetProperty("worldFacts").GetProperty("facts").EnumerateArray()).GetProperty("factId").GetGuid());
                Assert.Contains("He is on a desk",b.WorldFactSessionInstructions());
                await using(var client=new McpServerTests.Client(b))
                {
                    await client.Initialize(normal:false);
                    var reply=(await client.Tool("get_context",new {narrate=true})).GetProperty("result");
                    Assert.Contains(reply.GetProperty("content").EnumerateArray(),item=>item.GetProperty("text").GetString()!.Contains("He is on a desk"));
                }
                f.Rig.Engine.RaiseSerialNumberAcquired(serial+1);
                Assert.Empty(Facts(await Invoke(b,"list-facts",new {})).EnumerateArray());
                f.Rig.Engine.RaiseSerialNumberAcquired(serial);
                var removed=await Invoke(b,"forget-fact",new {factId=id.ToString()});
                Assert.Equal("confirmed",removed.GetProperty("status").GetString());
                Assert.Empty(Facts(await Invoke(b,"list-facts",new {})).EnumerateArray());
            }
            using(var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir)))
            using(var b=new CozmoBridge(f.Rig.Robot))
                Assert.Empty(Facts(await Invoke(b,"list-facts",new {})).EnumerateArray());
        }
        finally{Directory.Delete(dir,true);}
    }

    [Fact]
    public async Task CapRefusesRatherThanEvictingAndPreviewIsBounded()
    {
        string dir=Directory.CreateTempSubdirectory("cozmo-facts-cap-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir));using var b=new CozmoBridge(f.Rig.Robot);
            for(int i=0;i<CozmoBridge.WorldFactCap;i++)
            {
                var saved=await Invoke(b,"remember-fact",new {text="Note "+i+": "+new string('x',120)});
                Assert.Equal("confirmed",saved.GetProperty("status").GetString());
            }
            var refused=await Invoke(b,"remember-fact",new {text="one too many"});
            Assert.Equal("not-admitted",refused.GetProperty("status").GetString());
            Assert.Contains("cap",refused.GetProperty("detail").GetString());
            var all=Facts(await Invoke(b,"list-facts",new {}));
            Assert.Equal(CozmoBridge.WorldFactCap,all.GetArrayLength());
            var preview=b.GetDriverState(false).GetProperty("worldFacts");
            Assert.Equal(CozmoBridge.WorldFactPreview,preview.GetProperty("facts").GetArrayLength());
            Assert.Equal(CozmoBridge.WorldFactCap-CozmoBridge.WorldFactPreview,preview.GetProperty("omitted").GetInt32());
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(b.GetContext().GetRawText())<=CozmoBridge.ContextByteLimit);
        }
        finally{Directory.Delete(dir,true);}
    }

    [Fact]
    public async Task DisabledHasNoFactsOrStateFields()
    {
        string dir=Directory.CreateTempSubdirectory("cozmo-facts-off-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir,false));using var b=new CozmoBridge(f.Rig.Robot);
            Assert.Equal("not-admitted",(await Invoke(b,"remember-fact",new {text="note"})).GetProperty("status").GetString());
            Assert.False(b.GetDriverState(false).TryGetProperty("worldFacts",out _));
            Assert.False(b.GetContext().TryGetProperty("worldFacts",out _));
            Assert.Equal("",b.WorldFactSessionInstructions());
            Assert.False(CozmoC2Settings.Baseline.WorldFacts);
            Assert.True(CozmoC2Settings.McpDefaults.WorldFacts);
            Assert.False(CozmoC2Settings.McpDefaults.Without([CozmoC2Settings.WorldFactsName]).WorldFacts);
        }
        finally{Directory.Delete(dir,true);}
    }
    [Fact]
    public async Task PlaceReferenceAndCorruptStoreStayExplicit()
    {
        string dir=Directory.CreateTempSubdirectory("cozmo-facts-place-").FullName;
        try
        {
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir));using var b=new CozmoBridge(f.Rig.Robot);
            f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
            var labelled=await Invoke(b,"label-place",new {name="Desk"});
            var place=labelled.GetProperty("report").GetProperty("place").GetProperty("place").GetProperty("placeId").GetGuid();
            var remembered=await Invoke(b,"remember-fact",new {text="desk corner",tag="place",placeId=place.ToString()});
            Assert.Equal("confirmed",remembered.GetProperty("status").GetString());
            Assert.False(Fact(remembered).GetProperty("orphaned").GetBoolean());
            await Invoke(b,"forget-place",new {name="Desk"});
            Assert.True(Assert.Single(Facts(await Invoke(b,"list-facts",new {})).EnumerateArray()).GetProperty("orphaned").GetBoolean());
            string path=Path.Combine(dir,"world-facts",$"{f.Rig.Engine.AcquiredSerialNumber!.Value:X8}.json");
            File.WriteAllText(path,"{broken");
            Assert.Equal("not-admitted",(await Invoke(b,"remember-fact",new {text="no overwrite"})).GetProperty("status").GetString());
            Assert.Equal("{broken",File.ReadAllText(path));
            Assert.False(b.GetDriverState(false).GetProperty("worldFacts").GetProperty("available").GetBoolean());
        }
        finally{Directory.Delete(dir,true);}
    }

    [Fact]
    public async Task WithASharedMapWhatOneBodyWasToldTheOtherKnows()
    {
        string dir=Directory.CreateTempSubdirectory("cozmo-facts-shared-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir,"room"));File.WriteAllText(Path.Combine(dir,"room","shared-map.txt"),"0240E889");
            Directory.CreateDirectory(Path.Combine(dir,"world-facts"));
            using var f=new Fixture(sourceNvEmpty:true,engineOptions:Options(dir));using var b=new CozmoBridge(f.Rig.Robot);
            Assert.NotEqual(0x0240E889u,f.Rig.Engine.AcquiredSerialNumber!.Value);
            await Invoke(b,"remember-fact",new {text="my light box is a lamp",tag="light"});
            Assert.True(File.Exists(Path.Combine(dir,"world-facts","0240E889.json")));
            Assert.Single(Facts(await Invoke(b,"list-facts",new {})).EnumerateArray());
        }
        finally{Directory.Delete(dir,true);}
    }
}
