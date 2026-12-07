using System.Diagnostics;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Mcp;
using Cozmo.Robot;
using Xunit;
using Fixture=Cozmo.Protocol.Tests.PickupPyramidNativeExecutionTests.Fixture;
using Client=Cozmo.Protocol.Tests.McpServerTests.Client;

namespace Cozmo.Protocol.Tests;

[Collection("SteppedBehavior missing-report statics")]
public sealed class McpToolProfileTests
{
    private static readonly string[] Skills=["look-around","look-while-carrying","find-person","approach-person","go-to-place","label-place",
        "list-places","go-home","say-text","animation","pickup","put-down","unstick","emotion-event","request-activity","get_context","get_image"];
    private static JsonElement Data(JsonElement response)=>response.GetProperty("result").GetProperty("structuredContent");
    private static async Task<JsonElement> Catalogue(Client c)=>
        (await c.Request("tools/list",new {})).GetProperty("result").GetProperty("tools");

    [Fact]
    public async Task FullIsUnchangedAndSkillsListsOnlySmallSchemas()
    {
        using var f=new Fixture();using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var baseline=new Client(bridge);await baseline.Initialize(false);
        await using var explicitFull=new Client(bridge,profile:McpToolProfile.Full);await explicitFull.Initialize(false);
        await using var skills=new Client(bridge,profile:McpToolProfile.Skills);await skills.Initialize(false);
        var full=await Catalogue(baseline);
        Assert.Equal(74,full.GetArrayLength());
        Assert.Contains(full.EnumerateArray(),tool=>tool.GetProperty("name").GetString()=="mark-object-gone");
        Assert.Equal(full.GetRawText(),(await Catalogue(explicitFull)).GetRawText());
        var listed=await Catalogue(skills);Assert.Equal(Skills,listed.EnumerateArray().Select(t=>t.GetProperty("name").GetString()));
        Assert.All(listed.EnumerateArray(),tool=>
        {
            Assert.InRange(tool.GetProperty("description").GetString()!.Length,1,200);
            Assert.False(tool.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
            Assert.Contains("Success:",tool.GetProperty("description").GetString());
            Assert.Contains("Failure:",tool.GetProperty("description").GetString());
        });
        var animation=listed.EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="animation").GetProperty("inputSchema").GetProperty("properties");
        Assert.Equal(new[]{"trigger","detail"},animation.EnumerateObject().Select(p=>p.Name));
        Assert.Contains(animation.GetProperty("trigger").GetProperty("enum").EnumerateArray(),e=>e.GetString()=="CodeLabHappy");
        var guide=(await skills.Request("resources/read",new {uri="cozmo://guide"})).GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.Contains("skills profile",guide);Assert.DoesNotContain("drive-straight",guide);
    }

    [Theory]
    [InlineData("drive-straight","""{"distanceMm":100,"speedMmps":30}""")]
    [InlineData("get_camera_image","""{}""")]
    [InlineData("lock-reactions","""{"id":"no","triggers":"all"}""")]
    [InlineData("animation","""{"trigger":"CodeLabHappy","loops":0}""")]
    [InlineData("animation","""{"trigger":"CodeLabTapCube"}""")]
    [InlineData("say-text","""{"text":"Hi","tracksToLock":0}""")]
    public async Task UnlistedCallsAndHiddenArgumentsRefuseBeforeDispatch(string name,string args)
    {
        using var f=new Fixture();using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var skills=new Client(bridge,profile:McpToolProfile.Skills);await skills.Initialize(false);
        int mark=f.Rig.Mark();
        var reply=await skills.Request("tools/call",new {name,arguments=JsonSerializer.Deserialize<JsonElement>(args)});
        Assert.True(reply.GetProperty("result").GetProperty("isError").GetBoolean());
        var data=Data(reply);Assert.False(data.GetProperty("success").GetBoolean());
        Assert.Contains("skills profile",data.GetProperty("reason").GetString());
        Assert.Empty(f.Rig.SentSince(mark));
    }

    [Fact]
    public async Task SkillsContextNarratesAndImageAliasReturnsFreshPng()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);f.Rig.Robot.SetEnableFreeplayActivity(false);f.Motors();
        using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var skills=new Client(bridge,profile:McpToolProfile.Skills);await skills.Initialize(false);
        var context=Data(await skills.Tool("get_context",new {}));
        Assert.True(context.TryGetProperty("narration",out var narration));Assert.False(string.IsNullOrWhiteSpace(narration.GetString()));
        var detail=Data(await skills.Tool("get_context",new {detail=true}));
        Assert.True(detail.TryGetProperty("narrationFacts",out _));
        int call=await skills.Send("tools/call",new {name="get_image",arguments=new {}});var pending=skills.Receive(call);
        for(uint id=400;id<470&&!pending.IsCompleted;id++){f.Motors();f.Image(id);await Task.Delay(7);}
        var reply=await pending.WaitAsync(TimeSpan.FromSeconds(5));var data=Data(reply);
        Assert.True(data.GetProperty("success").GetBoolean(),data.GetRawText());
        Assert.False(data.GetProperty("movingAtCapture").GetBoolean());
        Assert.Equal("image/png",reply.GetProperty("result").GetProperty("content")[1].GetProperty("mimeType").GetString());
    }

    [Fact]
    public async Task ListedCoarseActionReturnsSentenceAndReasonWithOptionalDetail()
    {
        using var f=new Fixture(sourceNvEmpty:true,keepNeedsFull:true);using var bridge=new CozmoBridge(f.Rig.Robot);
        await using var skills=new Client(bridge,profile:McpToolProfile.Skills);await skills.Initialize(false);
        var response=(await skills.Tool("list-places",new {})).GetProperty("result");
        Assert.True(response.GetProperty("isError").GetBoolean());var data=response.GetProperty("structuredContent");
        Assert.False(data.GetProperty("success").GetBoolean());Assert.Contains("disabled",data.GetProperty("reason").GetString());
        Assert.Equal(data.GetProperty("summary").GetString(),response.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.False(data.TryGetProperty("during",out _));
        var detailed=Data(await skills.Tool("list-places",new {detail=true}));Assert.True(detailed.TryGetProperty("during",out _));
    }

    [Theory]
    [InlineData("skills",0)]
    [InlineData("full",0)]
    [InlineData("invalid",1)]
    public async Task ExecutableValidatesProfileWithoutRobot(string profile,int expected)
    {
        var exe=Path.Combine(AppContext.BaseDirectory,OperatingSystem.IsWindows()?"cozmo-mcp.exe":"cozmo-mcp");
        var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};
        foreach(string arg in new[]{"--resources",PickupPyramidNativeExecutionTests.Resources(),"--tool-profile",profile,"--validate"})
            start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!;var err=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var output=await err;Assert.Equal(expected,process.ExitCode);
        Assert.Contains(expected==0?"No connection requested":"--tool-profile requires skills or full",output);
    }
}
