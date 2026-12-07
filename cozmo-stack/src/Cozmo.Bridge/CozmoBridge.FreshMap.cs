using System.Text.Json;
using System.Text.Json.Nodes;
using Cozmo.Robot;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private sealed record FreshMapView(DateTimeOffset Since,string Reason,uint OriginId,string Summary,bool ChargerAnchorRefound);

    // Capture under the same owner/pose gates as the map/state coordinates.
    // C2 operator policy: an old map is never a native current pose.
    private FreshMapView? ReadFreshMap(EngineRobot? owner)
    {
        if(!Robot.Engine.Options.C2.MapFreshOrigin || owner is null || owner.Lifetime.Destroying)return null;
        var (since,reason,origin)=owner.C2FreshMap;
        return new(since,reason,origin,$"fresh map since {since:O} ({reason})",Robot.Engine.RoomMap.FreshChargerFound(owner));
    }

    private JsonElement AttachFreshMap(JsonElement result,FreshMapView? view)
    {
        if(!Robot.Engine.Options.C2.MapFreshOrigin)return result;
        var node=JsonNode.Parse(result.GetRawText())!.AsObject();
        node["freshMap"]=JsonSerializer.SerializeToNode(view,Json);
        return JsonSerializer.SerializeToElement(node,Json);
    }
}
