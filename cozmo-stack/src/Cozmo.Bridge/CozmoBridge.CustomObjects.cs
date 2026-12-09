using System.Text.Json;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private CustomObjectDefinition[] customDefinitions=[];
    private EngineRobot? customDefinitionOwner;
    private readonly HashSet<(EngineRobot Owner,ObjectType Type)> customNavigation=new();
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
        definitions.Where(d=>d.DefinitionId!=Guid.Empty).Select(d=>d.DefinitionId).Distinct().Count()==definitions.Count(d=>d.DefinitionId!=Guid.Empty)&&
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
        // A newly attached bridge may share an already-live engine. Fresh
        // config records are a new definition generation, so its old
        // located poses must not survive and block subsequent observations.
        var retired=owner.C2CustomObjectDefinitions.Where(old=>!customDefinitions.Any(d=>ReferenceEquals(d,old)))
            .Select(old=>old.Type).Distinct().ToArray();
        owner.C2CustomObjectDefinitions=customDefinitions.ToArray();
        foreach(var type in retired)owner.C2RetireCustomType(type,Robot.LocalizationWorld);
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: installed {customDefinitions.Length} definitions for current robot");
    }

    private void OnCustomNotice(CustomObjectNotice notice)
    {
        if(notice.Owner.Lifetime.Destroying||!ReferenceEquals(notice.Owner,Robot.Engine.Robot))return;
        var s=notice.Sighting;var d=s.Definition;
        if(!notice.Owner.C2CustomObjectDefinitions.Any(active=>ReferenceEquals(active,d)))return;
        Add(notice.Type,new {s.ObjectId,label=d.Label,objectType=d.Type.ToString(),d.Source,d.Confidence,s.OriginId,s.Pose,
            s.LastSeenTimestamp,s.Missing,notice.DistanceMm,notice.BearingRad},notice.Timestamp);
    }

    private Task<CommandResult> DefineCustomObject(BridgeArguments args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(!Robot.Engine.Options.C2.CustomObjects)return Task.FromResult(Refused("C2:custom-objects disabled"));
        string label=args.Text("label").Trim(),kind=args.Text("kind");
        var previous=customDefinitions.FirstOrDefault(d=>string.Equals(d.Label,label,StringComparison.OrdinalIgnoreCase));
        if(previous is not null && CustomDefinitionBusy(previous.Type))
            return Task.FromResult(Refused("Custom object has an active navigation or carried load"));
        int slot=previous is null?Enumerable.Range(17,20).FirstOrDefault(i=>customDefinitions.All(d=>(int)d.Type!=i)):(int)previous.Type;
        if(slot==0)return Task.FromResult(Refused("20 native custom object type slots already used"));
        var markers=args.Value("markers").EnumerateArray().Select(m=>Enum.Parse<MarkerType>(m.GetString()!)).ToArray();
        if(customDefinitions.Any(d=>!ReferenceEquals(d,previous)&&d.Markers.Intersect(markers).Any()))
            return Task.FromResult(Refused("Marker already belongs to another definition"));
        if(MarkerLibrary.EmbeddedOrNull is not {} library||markers.Any(m=>!library.LabelsForCode(m).Any(l=>library.RowsForLabel(l).Any())))
            return Task.FromResult(Refused("MISSING: SDK marker classifier data unavailable"));
        var sizes=args.Value("sizes");
        float Read(string name)=>sizes.TryGetProperty(name,out var el)&&el.TryGetSingle(out float value)&&float.IsFinite(value)?value:float.NaN;
        float depth=kind switch {"cube"=>Read("sizeMm"),"wall"=>10,_=>Read("depthMm")};
        float width=kind=="cube"?depth:Read("widthMm"),height=kind=="cube"?depth:Read("heightMm");
        string? placeLabel=args.OptionalText("placeLabel")?.Trim();
        if(placeLabel is not null&&!Robot.Engine.Options.C2.MapPlaces)return Task.FromResult(Refused("Place linking requires C2:map-places"));
        if(placeLabel is not null&&customDefinitions.Any(d=>!ReferenceEquals(d,previous)&&string.Equals(d.PlaceLabel,placeLabel,StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult(Refused("Place is already linked to a custom object"));
        bool pickable=args.Flag("pickable");
        if(pickable&&!Robot.Engine.Options.C2.CustomPickup)return Task.FromResult(Refused("C2:custom-pickup disabled"));
        if(pickable&&!Enum.TryParse<BlockFace>(args.OptionalText("gripFace"),true,out _))return Task.FromResult(Refused("Pickable objects require a gripFace"));
        var gripFace=Enum.TryParse<BlockFace>(args.OptionalText("gripFace"),true,out var parsedFace)?parsedFace:BlockFace.Front;
        var definition=new CustomObjectDefinition((ObjectType)slot,label,kind,markers,depth,width,height,Read("markerWidthMm"),Read("markerHeightMm"),args.Flag("unique"),PlaceLabel:placeLabel,Pickable:pickable,GripFace:gripFace,CarryLiftMm:args.Number("carryLiftMm"))
        {DefinitionId=previous?.DefinitionId is Guid existing&&existing!=Guid.Empty?existing:Robot.Engine.Options.C2.WorldFacts?Guid.NewGuid():Guid.Empty};
        if(!definition.Valid)return Task.FromResult(Refused("Invalid dimensions or markers for shape: box needs six distinct markers, cube/wall one; markers must fit the printed face"));
        var all=previous is null?customDefinitions.Append(definition).ToArray():
            customDefinitions.Select(d=>ReferenceEquals(d,previous)?definition:d).ToArray();
        if(!TrySaveCustomDefinitions(all,out var failure))return Task.FromResult(Refused(failure!));
        InstallCustomDefinitions(all,previous?.Type);
        string change=previous is null?"defined":"redefined";
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: {change} {label} as {definition.Type}");
        // 0x006220F0 passes 40px to the native marker visibility gate. This
        // nominal front-on pinhole estimate is advisory, not a detection guarantee.
        var calibration=CameraCalibration.Nominal();
        double? markerReadRangeMm=definition.Pickable?Math.Min(calibration.FocalLengthX*definition.MarkerWidthMm,calibration.FocalLengthY*definition.MarkerHeightMm)/40:null;
        const double dockPrePoseRangeMm=65+75; // native 0x004E5938, 0x004E5A36
        string? warning=markerReadRangeMm<dockPrePoseRangeMm?"Nominal front-on marker range is shorter than maximum dock pre-pose pushout; camera offset/tilt matter. Use a larger marker or start closer.":null;
        return Task.FromResult(CommandResult.Confirmed(new {definition,change,markerReadRangeMm,dockPrePoseRangeMm=definition.Pickable?(double?)dockPrePoseRangeMm:null,warning,installed=ReferenceEquals(customDefinitionOwner,Robot.Engine.Robot)&&customDefinitionOwner is not null}));
    }

    private Task<CommandResult> ForgetCustomObject(string label,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var engine=Robot.Engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(!Robot.Engine.Options.C2.CustomObjects)return Task.FromResult(Refused("C2:custom-objects disabled"));
        var previous=customDefinitions.FirstOrDefault(d=>string.Equals(d.Label,label.Trim(),StringComparison.OrdinalIgnoreCase));
        if(previous is null)return Task.FromResult(Refused("Custom object label not found"));
        if(CustomDefinitionBusy(previous.Type))return Task.FromResult(Refused("Custom object has an active navigation or carried load"));
        var all=customDefinitions.Where(d=>!ReferenceEquals(d,previous)).ToArray();
        if(!TrySaveCustomDefinitions(all,out var failure))return Task.FromResult(Refused(failure!));
        InstallCustomDefinitions(all,previous.Type);
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.CustomObjectsName}: forgot {previous.Label} ({previous.Type}); live engine definition and sightings retired");
        return Task.FromResult(CommandResult.Confirmed(new {label=previous.Label,definition=previous.Type.ToString(),change="forgotten",effective="immediate host engine; no robot firmware definition"}));
    }

    private bool CustomDefinitionBusy(ObjectType type)
    {
        if(Robot.Engine.Robot is not {Lifetime.Destroying:false} owner)return false;
        return customNavigation.Contains((owner,type)) ||
            owner.CarryingOwner?.CarriedObjectId is uint carried&&Robot.LocalizationWorld.GetLocatedObjectByIdHelper(carried)?.Type==type;
    }

    private bool TrySaveCustomDefinitions(CustomObjectDefinition[] all,out string? failure)
    {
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
        {failure="Custom object config could not be saved: "+ex.Message;return false;}
        failure=null;return true;
    }

    private void InstallCustomDefinitions(CustomObjectDefinition[] all,ObjectType? retire)
    {
        customDefinitions=all;EnsureCustomObjectOwner();
        if(Robot.Engine.Robot is not {Lifetime.Destroying:false} owner)return;
        owner.C2CustomObjectDefinitions=all; // update the classifier's current definition array first
        if(retire is {} old)owner.C2RetireCustomType(old,Robot.LocalizationWorld);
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

    private bool CustomNavigationSafe(EngineRobot owner)=>
        Robot.Sensors.OffTreadsState==OffTreadsState.OnTreads&&!Robot.Sensors.OnChargerContacts&&!Robot.Sensors.OnChargerPlatform&&
        !Robot.Sensors.CliffDetectedNow&&!Robot.Sensors.CliffDetectedByEvent&&Robot.Sensors.CliffSensorEnabled&&
        owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(Cozmo.Robot.Behavior.ReactionTrigger.CliffDetected)==true;

    // Generic ID target, never a remembered/unlocated object. Native object
    // turn and pose-drive handlers remain the only motion paths; host stop-short
    // geometry is the same policy as go-to-place.
    private async Task<CommandResult> NavigateObject(uint id,float stopShortMm,bool turnOnly,float maximumTurnRadians,CancellationToken token)
    {
        var engine=Robot.Engine;
        Task<CommandResult> action;WorldPose? here;
        EngineRobot? owner;uint origin;
        ObjectType? activeType=null;
        CustomObjectDefinition? activeDefinition=null;
        object? customGoal=null;
        using(engine.EnterSynchronousOwner())
        using(Robot.LocalizationWorld.EnterPoseMutation())
        {
            if(!engine.Options.C2.CustomObjects)return Refused("C2:custom-objects disabled");
            owner=engine.Robot;here=ReadWorldPose();
            if(owner is null||here is null||owner.Lifetime.Destroying)return CommandResult.NotReady();
            if(Robot.LocalizationWorld.GetLocatedObjectByIdHelper(id) is not {IsLocated:true} obj||obj.OriginId!=here.OriginId)
                return Refused("Object is not located in the current origin");
            if(!CustomNavigationSafe(owner))return Refused("Robot is not safe to navigate now");
            if(owner.ActionList.ExternalActionsDisabled)return Refused("External actions are disabled by a reaction");
            origin=here.OriginId;
            CustomObjectSighting? latest=null;
            if(obj.CustomDefinition is {} definition)
            {
                // Native observed-object commit 0x00621146..0x006211DC supplies
                // LastObservedTimestamp and pose. Like the native located-ID lookup
                // (0x0054A1F0, 0x00559650), age alone does not invalidate it.
                latest=owner.C2CustomSightings.FirstOrDefault(s=>s.ObjectId==id&&s.OriginId==origin&&!s.Missing&&ReferenceEquals(s.Definition,definition));
                if(latest is null||!owner.C2CustomObjectDefinitions.Any(d=>ReferenceEquals(d,definition))||
                    latest.LastSeenTimestamp!=obj.LastObservedTimestamp)
                    return Refused("Custom object is not located from a current-origin sighting");
                if(customNavigation.Contains((owner,definition.Type)))return Refused("Custom object navigation already active");
                activeType=definition.Type;activeDefinition=definition;
            }
            if(activeType is {} type)customNavigation.Add((owner,type));
            try
            {
                if(turnOnly)action=FromAction(Robot.Motion.QueueAiTurnToObjectAsync(id,maximumTurnRadians,token));
            else
            {
                using var flat=obj.NativePose.GetWithRespectToRoot();
                // The located pose is the current transformed copy of this
                // exact observation, so native origin corrections stay applied.
                double dx=flat.Translation.X-here.XMm,dy=flat.Translation.Y-here.YMm;
                double distance=Math.Sqrt(dx*dx+dy*dy),heading=distance<1e-6?here.HeadingRad:Math.Atan2(dy,dx);
                double travel=Math.Max(0,distance-stopShortMm);
                float x=(float)(here.XMm+travel*Math.Cos(heading)),y=(float)(here.YMm+travel*Math.Sin(heading));
                if(latest is not null)customGoal=new {observationTimestamp=latest.LastSeenTimestamp,
                    target=new {xMm=flat.Translation.X,yMm=flat.Translation.Y},goal=new {xMm=x,yMm=y,headingRadians=heading},stopShortMm};
                action=FromAction(Robot.Motion.QueueAiGotoPoseAsync(x,y,(float)heading,token));
                }
            }
            catch
            {
                if(activeType is {} failedType)customNavigation.Remove((owner,failedType));
                throw;
            }
        }
        try
        {
            var result=await action.ConfigureAwait(false);
            Task<CommandResult>? verifyAction=null;
            uint verifyLastSeen=0;
            using(engine.EnterSynchronousOwner())
            using(Robot.LocalizationWorld.EnterPoseMutation())
            {
                if(!ReferenceEquals(owner,engine.Robot)||owner!.Lifetime.Destroying)return result with {Status="owner-retired",OwnerRetired=true};
                if(owner.CurrentOriginId!=origin)return result with {Status="unknown",Detail="Pose origin changed during navigation"};
                // Native skips arrival verification when carrying the target (0x00559366..0x00559380).
                if(!turnOnly && activeDefinition is not null && result.EngineResult==0 && result.Admitted==true &&
                    owner.CarryingOwner?.CarriedObjectId!=id && owner.CarryingOwner?.CarriedOnTopId!=id)
                {
                    if(!CustomNavigationSafe(owner)||owner.ActionList.ExternalActionsDisabled)
                        return result with {Status="unknown",EngineResult=null,EngineResultName=null,Detail="Arrival verification unavailable: robot not safe to navigate now",Report=customGoal};
                    // CustomObject cannot generate the cube pre-action pose. The
                    // C2 stop-short drive above remains host geometry; reuse the
                    // native DriveToObject arrival turn with verify=true (0x00559392).
                    var sighting=owner.C2CustomSightings.FirstOrDefault(s=>s.ObjectId==id&&s.OriginId==origin&&ReferenceEquals(s.Definition,activeDefinition));
                    if(sighting is null)return CommandResult.Action(true,0x03000004,"Object no longer exists on arrival",false,customGoal);
                    verifyLastSeen=sighting.LastSeenTimestamp;
                    verifyAction=FromAction(Robot.Motion.QueueAiTurnToObjectAsync(id,0,true,token));
                }
            }
            if(verifyAction is not null)
            {
                result=await verifyAction.ConfigureAwait(false);
                using(engine.EnterSynchronousOwner())
                using(Robot.LocalizationWorld.EnterPoseMutation())
                {
                    if(!ReferenceEquals(owner,engine.Robot)||owner!.Lifetime.Destroying)return result with {Status="owner-retired",OwnerRetired=true};
                    if(owner.CurrentOriginId!=origin)return result with {Status="unknown",Detail="Pose origin changed during navigation"};
                    // BAD_OBJECT if the located ID disappeared; VISUAL_OBSERVATION_FAILED
                    // when no 0x44 matched inside the native ten-image window.
                    if(result.EngineResult is 0x03000004 or 0x0300001D)
                        owner.C2MarkNavigationMissing(id,origin,activeDefinition!,verifyLastSeen);
                }
            }
            if(customGoal is not null)result=result with {Report=customGoal};
            return result;
        }
        finally
        {
            if(activeType is {} type)
                using(engine.EnterSynchronousOwner())customNavigation.Remove((owner!,type));
        }
    }
}
