using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private CustomObjectDefinition[] customDefinitions=[];
    private EngineRobot? customDefinitionOwner;
    private string CustomConfigPath=>Path.Combine(Robot.Engine.Options.FilesPath,"custom-objects.json");
    private static string[] CustomMarkerNames=>Enumerable.Range(22,16).Select(i=>((MarkerType)i).ToString()).ToArray();

    private void AttachCustomObjects()
    {
        if(!Robot.Engine.Options.C2.CustomObjects)return;
        try
        {
            if(File.Exists(CustomConfigPath))
            {
                var saved=JsonSerializer.Deserialize<CustomObjectDefinition[]>(File.ReadAllText(CustomConfigPath));
                if(saved is null||!ValidCustomConfig(saved))throw new InvalidDataException("invalid custom object configuration");
                customDefinitions=saved;
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {Robot.Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: config load failed: {ex.Message}");}
        Robot.Engine.RobotStatePublished+=OnCustomOwnerState;
        Robot.Engine.ConnectionResponse+=OnCustomConnection;
        Robot.Engine.C2CustomObjectChanged+=OnCustomNotice;
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        EnsureCustomObjectOwner();
    }

    private void DetachCustomObjects()
    {
        Robot.Engine.RobotStatePublished-=OnCustomOwnerState;
        Robot.Engine.ConnectionResponse-=OnCustomConnection;
        Robot.Engine.C2CustomObjectChanged-=OnCustomNotice;
    }

    private static bool ValidCustomConfig(CustomObjectDefinition[] definitions)=>definitions.Length<=20&&
        definitions.All(d=>d is not null&&d.Valid)&&
        definitions.Select(d=>d.Type).Distinct().Count()==definitions.Length&&
        definitions.Select(d=>d.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count()==definitions.Length&&
        definitions.Where(d=>d.PlaceLabel is not null).Select(d=>d.PlaceLabel).Distinct(StringComparer.OrdinalIgnoreCase).Count()==definitions.Count(d=>d.PlaceLabel is not null)&&
        definitions.SelectMany(d=>d.Markers.Distinct()).Distinct().Count()==definitions.Sum(d=>d.Markers.Distinct().Count());

    private void OnCustomConnection(RobotConnectionResponse _)
    {
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        EnsureCustomObjectOwner();
    }

    private void OnCustomOwnerState(EngineRobotState _)
    {
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        EnsureCustomObjectOwner();
    }

    private void EnsureCustomObjectOwner()
    {
        if(!Robot.Engine.Options.C2.CustomObjects||Volatile.Read(ref disposed))return;
        if(Robot.Engine.Robot is not {Lifetime.Destroying:false} owner||ReferenceEquals(customDefinitionOwner,owner))return;
        customDefinitionOwner=owner;
        owner.C2CustomObjectDefinitions=customDefinitions.ToArray();
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: installed {customDefinitions.Length} definitions for current robot");
    }

    private void OnCustomNotice(CustomObjectNotice notice)
    {
        if(notice.Owner.Lifetime.Destroying||!ReferenceEquals(notice.Owner,Robot.Engine.Robot))return;
        var s=notice.Sighting;var d=s.Definition;
        Add(notice.Type,new {s.ObjectId,label=d.Label,objectType=d.Type.ToString(),d.Source,d.Confidence,s.OriginId,s.Pose,
            s.LastSeenTimestamp,s.Missing,notice.DistanceMm,notice.BearingRad},notice.Timestamp);
    }

    private Task<CommandResult> DefineCustomObject(BridgeArguments args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(!Robot.Engine.Options.C2.CustomObjects)return Task.FromResult(Refused("C2:custom-objects disabled"));
        string label=args.Text("label").Trim(),kind=args.Text("kind");
        if(customDefinitions.Any(d=>string.Equals(d.Label,label,StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult(Refused("Custom object label already defined"));
        int slot=Enumerable.Range(17,20).FirstOrDefault(i=>customDefinitions.All(d=>(int)d.Type!=i));
        if(slot==0)return Task.FromResult(Refused("20 native custom object type slots already used"));
        var markers=args.Value("markers").EnumerateArray().Select(m=>Enum.Parse<MarkerType>(m.GetString()!)).ToArray();
        if(customDefinitions.Any(d=>d.Markers.Intersect(markers).Any()))
            return Task.FromResult(Refused("Marker already belongs to another definition"));
        if(MarkerLibrary.EmbeddedOrNull is not {} library||markers.Any(m=>!library.LabelsForCode(m).Any(l=>library.RowsForLabel(l).Any())))
            return Task.FromResult(Refused("MISSING: SDK marker classifier data unavailable"));
        var sizes=args.Value("sizes");
        float Read(string name)=>sizes.TryGetProperty(name,out var el)&&el.TryGetSingle(out float value)&&float.IsFinite(value)?value:float.NaN;
        float depth=kind switch {"cube"=>Read("sizeMm"),"wall"=>10,_=>Read("depthMm")};
        float width=kind=="cube"?depth:Read("widthMm"),height=kind=="cube"?depth:Read("heightMm");
        string? placeLabel=args.OptionalText("placeLabel")?.Trim();
        if(placeLabel is not null&&!Robot.Engine.Options.C2.MapPlaces)return Task.FromResult(Refused("Place linking requires C2:map-places"));
        if(placeLabel is not null&&customDefinitions.Any(d=>string.Equals(d.PlaceLabel,placeLabel,StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult(Refused("Place is already linked to a custom object"));
        var definition=new CustomObjectDefinition((ObjectType)slot,label,kind,markers,depth,width,height,Read("markerWidthMm"),Read("markerHeightMm"),args.Flag("unique"),PlaceLabel:placeLabel);
        if(!definition.Valid)return Task.FromResult(Refused("Invalid dimensions or markers for shape: box needs six distinct markers, cube/wall one; markers must fit the printed face"));
        var all=customDefinitions.Append(definition).ToArray();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CustomConfigPath)!);
            string temp=CustomConfigPath+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,JsonSerializer.Serialize(all));
                File.Move(temp,CustomConfigPath,overwrite:true);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {return Task.FromResult(Refused("Custom object config could not be saved: "+ex.Message));}
        customDefinitions=all;EnsureCustomObjectOwner();
        if(Robot.Engine.Robot is {Lifetime.Destroying:false} owner)owner.C2CustomObjectDefinitions=all;
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: defined {label} as {definition.Type}");
        return Task.FromResult(CommandResult.Confirmed(new {definition,installed=ReferenceEquals(customDefinitionOwner,Robot.Engine.Robot)&&customDefinitionOwner is not null}));
    }

    private bool IsCustomSighting(EngineRobot owner,uint id)
    {
        using var world=Robot.LocalizationWorld.EnterPoseMutation();
        return owner.C2CustomSightings.Any(s=>s.ObjectId==id)||Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id)?.CustomDefinition is not null;
    }

    private sealed record CustomObjectView(uint ObjectId,string Label,string Type,string Source,double Confidence,uint OriginId,
        RoomPose Pose,uint LastSeenTimestamp,bool Missing,bool Located,double? DistanceMm,double? BearingRad);
    private CustomObjectView[] CustomObjectViews(EngineRobot? owner,WorldPose? here)
    {
        if(owner is null||!Robot.Engine.Options.C2.CustomObjects||owner.Lifetime.Destroying)return [];
        return owner.C2CustomSightings.OrderByDescending(s=>s.LastSeenTimestamp).Select(s=>
        {
            double? distance=null,bearing=null;
            if(here is not null&&here.OriginId==s.OriginId)
            {
                double dx=s.Pose.XMm-here.XMm,dy=s.Pose.YMm-here.YMm;
                distance=Math.Sqrt(dx*dx+dy*dy);
                double a=Math.Atan2(dy,dx)-here.HeadingRad;
                bearing=Math.Atan2(Math.Sin(a),Math.Cos(a));
            }
            bool located=Robot.LocalizationWorld.GetLocatedObjectByIdHelper(s.ObjectId) is {IsLocated:true} obj&&obj.OriginId==owner.CurrentOriginId;
            return new CustomObjectView(s.ObjectId,s.Definition.Label,s.Definition.Type.ToString(),s.Definition.Source,s.Definition.Confidence,
                s.OriginId,s.Pose,s.LastSeenTimestamp,s.Missing,located,distance,bearing);
        }).ToArray();
    }

    private Task<CommandResult> ListCustomObjects(int offset,int limit,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(!Robot.Engine.Options.C2.CustomObjects)return Task.FromResult(Refused("C2:custom-objects disabled"));
        EnsureCustomObjectOwner();
        var objects=CustomObjectViews(Robot.Engine.Robot,ReadWorldPose());
        var page=objects.Skip(offset).Take(limit).ToArray();
        return Task.FromResult(CommandResult.Confirmed(new {definitions=customDefinitions,objects=page,total=objects.Length,offset,limit,
            nextOffset=offset+page.Length<objects.Length?offset+page.Length:(int?)null}));
    }

    // Generic ID target, never a remembered/unlocated object. Native object
    // turn and pose-drive handlers remain the only motion paths; host stop-short
    // geometry is the same policy as go-to-place.
    private async Task<CommandResult> NavigateObject(uint id,float stopShortMm,bool turnOnly,float maximumTurnRadians,CancellationToken token)
    {
        var engine=Robot.Engine;
        Task<CommandResult> action;WorldPose? here;
        EngineRobot? owner;uint origin;
        using(engine.EnterSynchronousOwner())
        using(Robot.LocalizationWorld.EnterPoseMutation())
        {
            if(!engine.Options.C2.CustomObjects)return Refused("C2:custom-objects disabled");
            owner=engine.Robot;here=ReadWorldPose();
            if(owner is null||here is null||owner.Lifetime.Destroying)return CommandResult.NotReady();
            if(Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is not {IsLocated:true} obj||obj.OriginId!=here.OriginId)
                return Refused("Object is not located in the current origin");
            if(Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||Robot.Sensors.OnChargerContacts||Robot.Sensors.OnChargerPlatform||
                Robot.Sensors.CliffDetectedNow||Robot.Sensors.CliffDetectedByEvent||!Robot.Sensors.CliffSensorEnabled||
                owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.CliffDetected)!=true)
                return Refused("Robot is not safe to navigate now");
            if(owner.ActionList.ExternalActionsDisabled)return Refused("External actions are disabled by a reaction");
            origin=here.OriginId;
            if(turnOnly)action=FromAction(Robot.Motion.QueueAiTurnToObjectAsync(id,maximumTurnRadians,token));
            else
            {
                using var flat=obj.NativePose.GetWithRespectToRoot();
                double dx=flat.Translation.X-here.XMm,dy=flat.Translation.Y-here.YMm;
                double distance=Math.Sqrt(dx*dx+dy*dy),heading=distance<1e-6?here.HeadingRad:Math.Atan2(dy,dx);
                double travel=Math.Max(0,distance-stopShortMm);
                action=FromAction(Robot.Motion.QueueAiGotoPoseAsync((float)(here.XMm+travel*Math.Cos(heading)),
                    (float)(here.YMm+travel*Math.Sin(heading)),(float)heading,token));
            }
        }
        var result=await action.ConfigureAwait(false);
        using(engine.EnterSynchronousOwner())
        {
            if(!ReferenceEquals(owner,engine.Robot)||owner!.Lifetime.Destroying)return result with {Status="owner-retired",OwnerRetired=true};
            if(owner.CurrentOriginId!=origin)return result with {Status="unknown",Detail="Pose origin changed during navigation"};
        }
        return result;
    }
}
