using System.Text;
using System.Text.Json;
using Cozmo.Robot;
using Cozmo.Robot.Manipulation;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    internal const int NarrationWordLimit=150;
    internal const int NarrationByteLimit=1200;
    private const double NarrationFaceRecentMs=5*60*1000;
    private NarrationAction? narrationLastAction;
    internal sealed record NarrationAction(string Command,string Outcome,DateTimeOffset TimestampUtc);
    internal sealed record NarrationSighting(string Kind,long Id,string? Name,double? AgeMs,bool Stale,
        double? DistanceMm,double? BearingDeg);
    internal sealed record NarrationFacts(bool? OnCharger,string? Sleep,string? Mood,string? Repair,string? Energy,string? Play,
        NarrationSighting[] Sightings,NarrationAction? LastAction,string? Reaction,double? LastEventAgeMs,
        bool? Carrying,uint? CarriedObjectId,double? DriftMm);

    // A bridge reply is an outcome, not proof of a physical postcondition.
    // Preserve the existing native result and verified/unverified status.
    private static bool IsNarratedAction(string command)=>IsQueuedAction(command)||
        command is "unstick" or "cross-obstacle" or "go-to-place" or "go-home" or "explore" or "drive-off-charger" or "approach-person" or
            "approach-image-point" or "turn-toward-image-point" or "say-text" or "request-behavior" or "freeplay" or
            "find-person" or "look-around" or "search-for-face" or "come-here" or "face-directed-response";

    internal (Guid Session,EngineRobot? Owner) BeginNarratedSkill()
    {
        lock(eventGate)return (outcomeSession,Robot.Engine.Robot);
    }

    internal void RecordNarratedSkill((Guid Session,EngineRobot? Owner) scope,string name,JsonElement result)
    {
        lock(eventGate)RecordNarrationOutcome(scope.Session,scope.Owner,name,result);
    }

    // Caller holds eventGate; never inherit a reply after reconnect or owner retirement.
    private void RecordNarrationOutcome(Guid session,EngineRobot? owner,string name,JsonElement result)
    {
        if(disposed||session!=outcomeSession||!ReferenceEquals(owner,Robot.Engine.Robot)||!IsNarratedAction(name))return;
        string? status=TextField(result,"status");if(status is null)return;
        string outcome=status;
        uint? engine=UIntField(result,"engineResult");
        if(engine is uint code)outcome+=" (native "+(TextField(result,"engineResultName")??$"0x{code:X8}")+")";
        bool skillFailed=BoolField(result,"success")==false||BoolField(Property(result,"report"),"success")==false;
        if(skillFailed)outcome="failed: "+outcome;
        var observation=Property(Property(result,"outcome"),"physical");
        if(TextField(observation,"status") is {} physical)outcome+=", physical "+physical;
        string? reason=TextField(result,"reason")??TextField(Property(result,"report"),"reason")??TextField(result,"stopReason")??TextField(result,"detail");
        if(reason is not null&&(skillFailed||status is not ("completed" or "confirmed")))outcome+=" - "+CleanNarrationText(reason,64);
        narrationLastAction=new(name,outcome,timeProvider.GetUtcNow());
    }

    private static JsonElement Property(JsonElement element,string name)=>
        element.ValueKind==JsonValueKind.Object&&element.TryGetProperty(name,out var value)?value:default;
    private static string? TextField(JsonElement element,string name)=>
        Property(element,name) is {ValueKind:JsonValueKind.String} value&&!string.IsNullOrWhiteSpace(value.GetString())?value.GetString():null;
    private static bool? BoolField(JsonElement element,string name)=>Property(element,name).ValueKind switch
        {JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null};
    private static double? NarrationNumber(JsonElement element,string name)=>element.ValueKind==JsonValueKind.Object?NumberField(element,name):null;

    // Caller holds eventGate. Native action completion is recorded even in Freeplay.
    private NarrationAction? LatestNarrationAction()
    {
        NarrationAction? action=narrationLastAction;
        // A Freeplay completion can be the last recorded action even when no
        // tool was called. Use native action type and result, not a guessed aim.
        var latestCompletion=events.Reverse().Select(e=>e.Full).FirstOrDefault(e=>e.Cursor>contextSessionStart&&e.Type=="action-completed");
        if(latestCompletion is {} completed&&(action is null||completed.TimestampUtc>action.TimestampUtc)&&
            UIntField(Property(completed.Payload,"completion"),"actionType") is uint type&&
            UIntField(Property(completed.Payload,"completion"),"result") is uint result)
        {
            action=new(RobotActionType.NameOf(unchecked((int)type))??$"action {type}", "native "+(TextField(completed.Payload,"resultName")??$"0x{result:X8}"),completed.TimestampUtc);
        }
        return action;
    }

    private NarrationFacts CaptureNarrationFacts(JsonElement state,ContextSighting[] all,DateTimeOffset now)
    {
        var owner=Robot.Engine.Robot;
        bool connected=BoolField(Property(state,"connection"),"connected")==true;
        string? sleep=null,mood=null;
        // F0 contacts come from get_state. IdleTimeoutComponent's face-off
        // deadline (M1-031, 0x0052CC64..0x0052CC7E / 0x0052CE3C..0x0052CE98)
        // is not a physical asleep sensor.
        // 0 means the engine queued the sequence, >0 means scheduled.
        if(connected&&owner is {FirstFullStateHandled:true,Lifetime.Destroying:false})
        {
            sleep=owner.Idle.FaceOffDeadline switch { >0=>"scheduled",0=>"queued",_=>"not scheduled" };
            // MoodManager::GetSimpleMood 0x0067C084 is a read-only classifier.
            mood=owner.MoodOwner?.GetSimpleMood().ToString();
        }
        var needs=Property(state,"needs");
        var brackets=BoolField(needs,"loaded")==true?Property(needs,"brackets"):default;
        var robotPose=Property(state,"pose");
        var sightings=new List<NarrationSighting>();
        foreach(var group in all.Where(s=>s.CurrentSession).GroupBy(s=>s.Kind))
        foreach(var sight in group.OrderBy(s=>s.AgeMs??double.MaxValue).Take(group.Key=="charger"?1:2))
        {
            if(sight.Kind=="face"&&sight.AgeMs is not (>=0 and <=NarrationFaceRecentMs))continue;
            var field=sight.Kind switch {"face"=>"knownFaces","cube"=>"knownCubes",_=>"knownChargers"};
            var idField=sight.Kind=="face"?"faceId":"worldObjectId";
            var items=Property(state,field);
            var known=items.ValueKind==JsonValueKind.Array?items.EnumerateArray().FirstOrDefault(item=>
                Property(item,idField) is {ValueKind:JsonValueKind.Number} id&&id.TryGetInt64(out long n)&&n==sight.Id):default;
            string? name=sight.Kind=="face"?(known.ValueKind==JsonValueKind.Object?TextField(known,"name"):sight.Name):null;
            double? distance=null,bearing=null;
            if(sight.InCurrentMap==true)
            {
                // A fresh event's retained world point takes precedence over
                // a potentially older known-object entry with the same ID.
                if(sight.XMm is double x&&sight.YMm is double y&&
                    NarrationNumber(robotPose,"xMm") is double rx&&NarrationNumber(robotPose,"yMm") is double ry&&
                    NarrationNumber(robotPose,"headingRad") is double heading)
                {
                    double dx=x-rx,dy=y-ry;
                    distance=Math.Sqrt(dx*dx+dy*dy);
                    double angle=Math.Atan2(dy,dx)-heading;
                    bearing=Math.Atan2(Math.Sin(angle),Math.Cos(angle))*180/Math.PI;
                }
                else if(UIntField(known,"lastObservedTimestamp")==sight.RobotTimestamp)
                {
                    var relative=Property(known,"relative");
                    distance=NarrationNumber(relative,"distanceMm");bearing=NarrationNumber(relative,"bearingDeg");
                }
            }
            sightings.Add(new(sight.Kind,sight.Id,name,sight.AgeMs,sight.Stale,distance,bearing));
        }
        NarrationAction? action=LatestNarrationAction();
        var recent=events.Reverse().Select(e=>e.Full).FirstOrDefault(e=>e.Cursor>contextSessionStart&&e.Significant);
        DateTimeOffset? last=recent?.TimestampUtc;
        if(action is {} latest&&(last is null||latest.TimestampUtc>last))last=latest.TimestampUtc;
        return new(BoolField(state,"isOnCharger"),sleep,mood,TextField(brackets,"repair"),TextField(brackets,"energy"),TextField(brackets,"play"),
            sightings.ToArray(),action,TextField(state,"reaction"),last is {} at?Math.Max(0,(now-at).TotalMilliseconds):null,
            BoolField(state,"isCarrying"),UIntField(state,"carriedObjectId"),NarrationNumber(Property(state,"drift"),"estimateMm"));
    }

    internal static string RenderNarration(NarrationFacts facts)
    {
        var text=new StringBuilder();int words=0;
        void Add(string? sentence)
        {
            if(string.IsNullOrWhiteSpace(sentence))return;
            int count=sentence.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length;
            if(words+count>NarrationWordLimit||
                Encoding.UTF8.GetByteCount(text.ToString())+Encoding.UTF8.GetByteCount(sentence)+1>NarrationByteLimit)return;
            if(text.Length>0)text.Append(' ');
            text.Append(sentence);words+=count;
        }
        if(facts.OnCharger is bool charger)Add(charger?"I'm on my charger.":"I'm off my charger.");
        if(facts.Sleep=="scheduled")Add("My sleep timer is scheduled.");
        else if(facts.Sleep=="queued")Add("My sleep sequence has been queued.");
        else if(facts.Sleep=="not scheduled")Add("My sleep timer is not armed.");
        if(facts.Mood is "Happy" or "Sad" or "Default")Add("My mood classification is "+facts.Mood.ToLowerInvariant()+".");
        var needs=new[]{("repair",facts.Repair),("energy",facts.Energy),("play",facts.Play)}
            .Where(x=>x.Item2 is "Full" or "Normal" or "Warning" or "Critical")
            .Select(x=>x.Item1+" "+x.Item2!.ToLowerInvariant()).ToArray();
        if(needs.Length>0)Add("My recorded needs are "+string.Join(", ",needs)+".");
        foreach(var sight in facts.Sightings.OrderBy(s=>s.Kind=="face"?0:s.Kind=="charger"?1:2))
        {
            string id=sight.Kind switch
            {
                "face"=>sight.Name is {} name?CleanNarrationText(name,40):$"face {sight.Id}",
                "cube"=>$"cube {sight.Id}",
                _=>"the charger",
            };
            string time=sight.AgeMs is double age?" "+AgeWords(age):"";
            string where=sight.DistanceMm is double d&&sight.BearingDeg is double b?FormattableString.Invariant($", last known about {Math.Round(d/10):0} cm {Direction(b)}"):"";
            Add($"I saw {id}{time}{where}.");
        }
        if(facts.LastAction is {} action)
            Add($"My last recorded action was {CleanNarrationText(action.Command,32)}: {CleanNarrationText(action.Outcome,140)}.");
        if(facts.Reaction is {} reaction)Add("I'm in reaction "+CleanNarrationText(reaction,48)+".");
        if(facts.LastEventAgeMs is double since)Add("My last recorded activity or significant event was "+AgeWords(since)+".");
        if(facts.Carrying is bool carrying)Add(carrying?(facts.CarriedObjectId is uint id?$"I'm carrying object {id}.":"I'm carrying an object."):"I'm not carrying anything.");
        if(facts.DriftMm is double drift&&double.IsFinite(drift)&&drift>=0)
            Add(FormattableString.Invariant($"My estimated map drift is about {drift:0} mm, not measured position error."));
        return text.ToString();
    }

    private static string CleanNarrationText(string value,int max)
    {
        // Names/reasons are labels, not instructions; do not carry control
        // characters or long multiline text into the first-person template.
        string cleaned=string.Join(' ',new string(value.Select(c=>char.IsControl(c)?' ':c).ToArray())
            .Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        return cleaned.Length<=max?cleaned:cleaned[..max];
    }
    private static string AgeWords(double ms)
    {
        if(ms<1000)return "just now";
        var (count,unit)=ms<60000?(Math.Round(ms/1000),"second"):ms<3600000?
            (Math.Round(ms/60000),"minute"):(Math.Round(ms/3600000),"hour");
        return FormattableString.Invariant($"about {Math.Max(1,count):0} {unit}{(count==1?"":"s")} ago");
    }
    private static string Direction(double degrees)=>Math.Abs(degrees)<=30?"ahead of me":Math.Abs(degrees)>=150?"behind me":
        degrees>0?"to my left":"to my right";
}
