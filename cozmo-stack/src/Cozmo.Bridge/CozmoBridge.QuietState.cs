using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    internal bool QuietStateEnabled=>Robot.Engine.Options.C2.QuietState;

    // The C# diagnostics and internal context keep the full snapshot. Only the
    // driver-facing get_state defaults to this projection, under C2.
    internal JsonElement GetDriverState(bool full)
    {
        if(full||!QuietStateEnabled)return AttachWorldFacts(GetState());
        using var lease=Robot.Engine.EnterSynchronousOwner();
        using var poses=Robot.LocalizationWorld.EnterPoseMutation();
        var snapshot=GetState();
        var owner=Robot.Engine.ConnectionState==2?Robot.Engine.Robot:null;
        var raw=owner?.StoredState;
        NarrationAction? action;
        lock(eventGate)action=LatestNarrationAction();
        return AttachRoom(AttachWorldFacts(AttachFreshMap(CompactState(snapshot,raw?.Timestamp,raw?.HeadAngle,raw?.LiftHeightMm,action,
            owner is null?0:Robot.Engine.RoomMap.KeepOutZones(owner).Length),ReadFreshMap(owner))));
    }

    // Existing native F0 (M2-012), Robot::GetRobotState 0x005180E2..0x00518160
    // and confirmed visual timestamps 0x00621146..0x006211DC. These fields
    // are a compact presentation, not a new sensor or a localization estimate.
    internal static JsonElement CompactState(JsonElement state,uint? robotTimestamp,float? headRadians,float? liftHeightMm,
        NarrationAction? action,int keepOutCount)
    {
        static JsonElement? Field(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var p)?p:null;
        static JsonElement[] Items(JsonElement e,string name)=>Field(e,name) is {ValueKind:JsonValueKind.Array} a?a.EnumerateArray().ToArray():[];
        static double? Rounded(JsonElement e,string name,int decimals=1)=>Field(e,name) is {ValueKind:JsonValueKind.Number} n&&n.TryGetDouble(out double v)&&double.IsFinite(v)?Math.Round(v,decimals):null;
        static uint? Stamp(JsonElement e,string name)=>Field(e,name) is {ValueKind:JsonValueKind.Number} n&&n.TryGetUInt32(out uint v)?v:null;
        int? Age(JsonElement e,string field)
        {
            if(robotTimestamp is not uint now||Stamp(e,field) is not uint seen||seen==0)return null;
            int age=unchecked((int)(now-seen));return age>=0?age:null;
        }
        var pose=Property(state,"pose");var physical=Property(state,"physical");
        var surface=Property(state,"surfaceBoundary");
        var objects=new List<CompactObject>();
        foreach(var (array,kind,idField) in new[]{("knownFaces","face","faceId"),("knownCubes","cube","worldObjectId"),("knownChargers","charger","worldObjectId"),("customObjects","custom","objectId")})
        foreach(var item in Items(state,array))
        {
            var relative=Property(item,"relative");
            var age=Age(item,kind=="custom"?"lastSeenTimestamp":"lastObservedTimestamp");
            var distance=kind=="custom"?Rounded(item,"distanceMm"):Rounded(relative,"distanceMm");
            var bearing=kind=="custom"&&Rounded(item,"bearingRad",4) is double radians?Math.Round(radians*180/Math.PI,1):Rounded(relative,"bearingDeg");
            long? id=Field(item,idField) is {ValueKind:JsonValueKind.Number} n&&n.TryGetInt64(out long idValue)?idValue:null;
            objects.Add(new(kind,id,TextField(item,"name")??TextField(item,"label"),TextField(item,"type"),age,distance,bearing,
                TextField(item,"poseState"),BoolField(item,"located"),BoolField(item,"connected"),Stamp(item,"factoryId")));
        }
        const int objectLimit=16;
        var locks=Items(state,"reactionLocks").Select(l=>new{id=TextField(l,"id"),triggers=Items(l,"triggers").Select(t=>t.GetString()).ToArray()}).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            timestampUtc=Field(state,"timestampUtc"),
            connection=Field(state,"connection"),
            pose=pose.ValueKind==JsonValueKind.Object?new {xMm=Rounded(pose,"xMm"),yMm=Rounded(pose,"yMm"),zMm=Rounded(pose,"zMm"),
                headingRad=Rounded(pose,"headingRad",3),originId=Stamp(pose,"originId"),poseFrameId=Stamp(pose,"poseFrameId"),robotTimestamp,ageMs=Rounded(pose,"ageMs"),localizedToObjectId=Stamp(pose,"localizedToObjectId")}:null,
            localized=pose.ValueKind==JsonValueKind.Object?(bool?)(Stamp(pose,"localizedToObjectId") is not null):null,
            isCarrying=BoolField(state,"isCarrying"),carriedObjectId=Stamp(state,"carriedObjectId"),
            batteryVolts=Rounded(state,"batteryVolts",3),isOnCharger=BoolField(state,"isOnCharger"),isCharging=BoolField(state,"isCharging"),
            battery=Field(state,"battery"),
            headRadians=headRadians is float h&&float.IsFinite(h)?(double?)Math.Round(h,3):null,
            liftHeightMm=liftHeightMm is float l&&float.IsFinite(l)?(double?)Math.Round(l,1):null,
            safety=new {offTreadsState=TextField(physical,"offTreadsState"),cliffDetected=BoolField(physical,"cliffDetected"),moving=BoolField(physical,"moving"),reaction=TextField(state,"reaction")},
            objects=objects.OrderBy(o=>o.LastSeenAgeMs??int.MaxValue).Take(objectLimit).ToArray(),omittedObjects=Math.Max(0,objects.Count-objectLimit),
            boundaries=new {surface=surface.ValueKind==JsonValueKind.Object?new {active=BoolField(surface,"active"),anchored=BoolField(surface,"anchored"),applied=BoolField(surface,"applied"),reason=TextField(surface,"reason")}:null,
                keepOutCount,cliffHoldActive=BoolField(state,"cliffHoldActive"),carryGuard=BoolField(Property(state,"carryGuard"),"carrying")},
            reactionLocks=locks,
            lastAction=action
        },Json);
    }

    private sealed record CompactObject(string Kind,long? Id,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Name,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Type,
        int? LastSeenAgeMs,double? DistanceMm,double? BearingDeg,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PoseState,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Located,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Connected,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] uint? FactoryId);
}
