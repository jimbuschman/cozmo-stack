using System.Text.Json;
using Cozmo.Robot.Animation;

namespace Cozmo.Mcp;

public enum McpToolProfile { Full, Skills }

// Host-only presentation policy. Tool calls use the existing bridge/native actions;
// the expressive names are from the shipped Code Lab expression mapping
// (unity/scripts/csharp/CodeLab/CodeLabGame.cs:3094..3244, M5-020).
internal static class McpToolProfiles
{
    internal static McpToolProfile Parse(string value)=>value switch
    {
        "full"=>McpToolProfile.Full,
        "skills"=>McpToolProfile.Skills,
        _=>throw new ArgumentException("--tool-profile requires skills or full.")
    };
    internal sealed record Skill(string Name,string Description,JsonElement InputSchema);
    private static Skill S(string name,string description,string properties,string required="[]")=>
        new(name,description,JsonSerializer.Deserialize<JsonElement>(
            "{\"type\":\"object\",\"properties\":{"+properties+"},\"required\":"+required+",\"additionalProperties\":false}"));
    private const string Detail=""" "detail":{"type":"boolean","description":"Return detailed evidence.","default":false} """;
    private const string Name=""" "name":{"type":"string","description":"Place name."} """;
    private const string ImageId=""" "imageId":{"type":"integer","minimum":0,"maximum":4294967295} """;
    private const string PixelX=""" "x":{"type":"integer","minimum":0,"maximum":319} """;
    private const string PixelY=""" "y":{"type":"integer","minimum":0,"maximum":239} """;
    internal static readonly string[] ExpressiveTriggers=
    [
        // A concise host-selected subset of the shipped expression table; no new clip or trigger.
        nameof(Expression.CodeLabHappy),nameof(Expression.CodeLabUnhappy),nameof(Expression.CodeLabSurprise),
        nameof(Expression.CodeLabExcited),nameof(Expression.CodeLabThinking),nameof(Expression.CodeLabBored),
        nameof(Expression.CodeLabFrustrated),nameof(Expression.CodeLabCelebrate),nameof(Expression.CodeLabCurious),
        nameof(Expression.CodeLabYes),nameof(Expression.CodeLabNo),nameof(Expression.CodeLabWondering)
    ];
    internal static readonly Skill[] Skills=
    [
        S("look-around","Scan the room. Success: fresh views. Failure: interrupted or unavailable view.",Detail),
        S("look-while-carrying","Set down, look up, restore; custom grips stay raised. Success: fresh images and loadConfirmed (marker or pickup lift-load). Failure: stop reason. Unmarked loads unconfirmed.",
            """ "headRadians":{"type":"number"},"imageCount":{"type":"integer","minimum":1,"maximum":4} """+","+Detail),
        S("find-person","Look for a person, optionally by name. Success: turned to a face. Failure: inspect returned views.",
            """ "name":{"type":"string","description":"Optional recognised name."} """+","+Detail),
        S("approach-person","Choose the floor pixel at their feet. Success: approached and looked up. Failure: stop reason.",
            ImageId+","+PixelX+","+PixelY+","+Detail,"[\"imageId\",\"x\",\"y\"]"),
        S("go-to-place","Go to a saved place. Success: arrived. Failure: unknown place or blocked.",Name+","+Detail,"[\"name\"]"),
        S("label-place","Remember this location by name, or choose a floor pixel. Success: saved. Failure: invalid location.",
            Name+","+ImageId+","+PixelX+","+PixelY+","+Detail,"[\"name\"]"),
        S("list-places","Read known places. Success: saved labels. Failure: unavailable.",
            """ "offset":{"type":"integer","minimum":0,"default":0} """+","+Detail),
        S("go-home","Return to the charger. Success: docked or native mount completed. Failure: stop reason.",Detail),
        S("say-text","Speak a short sentence in Cozmo's voice. Success: native speech completed. Failure: unavailable or interrupted.",
            """ "text":{"type":"string"} """+","+Detail,"[\"text\"]"),
        S("animation","Express a feeling with one shipped trigger. Success: playback completed. Failure: interrupted or unavailable.",
            """ "trigger":{"type":"string","enum":"""+JsonSerializer.Serialize(ExpressiveTriggers)+"},"+Detail,"[\"trigger\"]"),
        S("pickup","Pick up a reachable known cube. Success: native action completed; check carrying. Failure: stop reason.",
            """ "objectId":{"type":"integer","minimum":0,"maximum":2147483647} """+","+Detail,"[\"objectId\"]"),
        S("put-down","Put down the carried object. Success: native action completed; check carrying. Failure: stop reason.",Detail),
        S("unstick","Back out of what I bumped or stalled against, and inspect; not a cord, backing can wind it in. Optional direction retries crossing twice after a failed drive. Success: recovered. Failure: stop reason.",
            """ "headingRadians":{"type":"number"},"distanceMm":{"type":"number","minimum":1,"default":60} """+ ","+ImageId+","+PixelX+","+Detail),
        S("emotion-event","Fire a named shipped Cozmo mood event; see the names in the schema. Success: native mood updated. Failure: unknown name or unavailable owner.",
            """ "name":{"type":"string","enum":"""+JsonSerializer.Serialize(Cozmo.Robot.Behavior.MoodModel.ShippedEventNames)+"},"+Detail,"[\"name\"]"),
        S("request-activity","Request a Freeplay activity: PutDownDispatch, Socialize, Singing, PlayAlone, Hiking, NothingToDo. Success: submitted. Failure: native eligibility reason.",
            """ "name":{"type":"string"},"durationS":{"type":"number","minimum":0,"maximum":300} """+","+Detail,"[\"name\"]"),
        S("get_context","Read what Cozmo knows, in his own words. Success: current facts. Failure: unavailable.",
            """ "narrate":{"type":"boolean","default":true} """+","+Detail),
        S("get_image","See a fresh still camera PNG; color:true requests a one-shot color view. Success: image and ID. Failure: unavailable or marker-gray hold.",
            """ "color":{"type":"boolean","default":false} """+","+Detail)
    ];

    internal static string SkillsGuide => "# Cozmo skills profile\nUse get_context (narration by default) and get_image for fresh views. Never assume physical success from an engine result. Stop on safety interruptions. Use detail:true for evidence.\n\n"+
        string.Join("\n",Skills.Select(s=>$"- {s.Name}: {s.Description}"));

    internal static Skill? Find(string name)=>Skills.FirstOrDefault(s=>s.Name==name);

    internal static string? Refusal(string name,JsonElement args)
    {
        var skill=Find(name);
        if(skill is null)return $"Tool '{name}' is not available in the skills profile.";
        var allowed=skill.InputSchema.GetProperty("properties");
        foreach(var arg in args.EnumerateObject())
            if(!allowed.TryGetProperty(arg.Name,out _))return $"Argument '{arg.Name}' is not available for {name} in the skills profile.";
        if(name=="animation"&&(!args.TryGetProperty("trigger",out var trigger)||trigger.ValueKind!=JsonValueKind.String||
            !ExpressiveTriggers.Contains(trigger.GetString(),StringComparer.Ordinal)))
            return "Choose a listed expressive trigger in the skills profile.";
        return null;
    }
}
