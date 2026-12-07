using Cozmo.Robot;
using Cozmo.Robot.Manipulation;
using Cozmo.Robot.Vision;
using Cozmo.Robot.Behavior;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    internal sealed record LookedDirection(double DistanceMm,double BearingRad,double WorldX,double WorldY);
    private sealed record LookedCoverage(int CellMm,int RangeMm,int LookedCells,int SurveyCells,double Fraction,
        double LookedAreaMm2,double SurveyAreaMm2,LookedDirection[] NearestUnlookedDirections,string Assumption);
    private void RecordLookedImageId(uint id)
    {
        if(!Robot.Engine.Options.C2.MapImage)return;
        ReturnedImagePose? pose;lock(cameraGate)returnedImages.TryGetValue(id,out pose);
        if(pose is not null)RecordLookedImage(pose);
    }

    private void RecordLookedImage(ReturnedImagePose image)
    {
        var engine=Robot.Engine;
        if(!engine.Options.C2.MapImage||image.Failure is not null||image.CameraPose is not {} camera||
            image.Calibration is not {} cal||image.Position is not {} position)return;
        int added;
        using(engine.EnterSynchronousOwner())
        {
            if(!ReferenceEquals(image.Owner,engine.Robot)||image.Owner.Lifetime.Destroying||image.Owner.CurrentOriginId!=image.Origin||
                image.Owner.C2HintTimestamp is uint hint&&unchecked((int)(image.Timestamp-hint))<=0)return;
            var cells=C2RoomMap.FloorFootprint(cal,camera.Position,camera.Rotation,position);
            added=engine.RoomMap.RecordLooked(image.Owner,image.Origin,cells);
        }
        if(added>0)
        {
            engine.EmitStackLog($"{CozmoC2Settings.MapImageName}: delivered image marked {added} new looked cells in origin {image.Origin}");
            ScheduleFrontierOffer();
        }
    }

    private static HashSet<LookedCell> CurrentLooked(LookedLayer[] layers)=>
        layers.SelectMany(l=>l.Current??[]).ToHashSet();

    // Nearest unlooked floor sample per eight sectors; geometric coverage, not obstacle detection.
    private static LookedDirection[] UnlookedDirections(WorldPose pose,HashSet<LookedCell> looked,double range)
    {
        var directions=new List<LookedDirection>();
        for(int sector=0;sector<8;sector++)
        {
            double angle=pose.HeadingRad+sector*Math.Tau/8;
            for(double distance=150;distance<=range;distance+=50)
            {
                var cell=LookedCell.At(pose.XMm+Math.Cos(angle)*distance,pose.YMm+Math.Sin(angle)*distance);
                if(looked.Contains(cell))continue;
                var c=cell.Center;double dx=c.X-pose.XMm,dy=c.Y-pose.YMm;
                var bearing=Math.IEEERemainder(Math.Atan2(dy,dx)-pose.HeadingRad,Math.Tau);
                double actual=Math.Sqrt(dx*dx+dy*dy);
                if(actual>range)continue;
                directions.Add(new(actual,bearing,c.X,c.Y));break;
            }
        }
        return directions.OrderBy(d=>d.DistanceMm).ThenBy(d=>Math.Abs(d.BearingRad)).ToArray();
    }

    private static LookedCoverage Coverage(WorldPose pose,double radius,LookedLayer[] layers)
    {
        var looked=CurrentLooked(layers);
        int count=0,total=0;
        var low=LookedCell.At(pose.XMm-radius,pose.YMm-radius);
        var high=LookedCell.At(pose.XMm+radius,pose.YMm+radius);
        var center=new Vec2(pose.XMm,pose.YMm);
        for(int x=low.X;x<=high.X;x++)for(int y=low.Y;y<=high.Y;y++)
        {
            var cell=new LookedCell(x,y);
            if((cell.Center-center).LengthSq>radius*radius)continue;
            total++;if(looked.Contains(cell))count++;
        }
        int area=C2RoomMap.LookedCellMm*C2RoomMap.LookedCellMm;
        return new(C2RoomMap.LookedCellMm,C2RoomMap.LookedRangeMm,count,total,total==0?0:(double)count/total,
            count*(double)area,total*(double)area,UnlookedDirections(pose,looked,Math.Min(radius,1000)),
            "flat-floor camera frustum centres; geometry only, not measured visibility, obstacles or safe floor");
    }

    // C2 quiet policy: one offer per actual stop; cumulative displacement
    // or yaw since the last offer, and a separate two-minute wall-clock cap.
    internal sealed class QuietFrontierGate
    {
        private long _owner;
        private bool _moving;
        private long _stop;
        private (long Owner,long Stop,uint Origin,double X,double Y,double Heading,DateTimeOffset Time)? _last;
        internal void Observe(long owner,bool moving)
        {
            if(owner!=_owner){_owner=owner;_moving=moving;_stop=0;return;}
            if(_moving&&!moving)_stop++;
            _moving=moving;
        }
        internal bool MayOffer(DateTimeOffset now,long owner,uint origin,double x,double y,double heading,bool explore)
        {
            if(owner!=_owner||_moving)return false;
            if(_last is not {} last)return true;
            if(!explore&&now-last.Time<TimeSpan.FromMinutes(2))return false;
            if(last.Owner!=owner)return true;
            if(last.Stop==_stop)return false;
            if(last.Origin!=origin) { _last=(owner,_stop,origin,x,y,heading,last.Time);return false; } // new reference, no inferred travel
            return Math.Pow(x-last.X,2)+Math.Pow(y-last.Y,2)>=300*300 ||
                Math.Abs(Math.IEEERemainder(heading-last.Heading,Math.Tau))>=Math.PI/4;
        }
        internal void Emitted(DateTimeOffset now,long owner,uint origin,double x,double y,double heading)
            =>_last=(owner,_stop,origin,x,y,heading,now);
    }
    private readonly QuietFrontierGate quietFrontier=new();

    private readonly object frontierGate=new();
    private DateTimeOffset frontierLastAttempt=DateTimeOffset.MinValue;
    private bool frontierInFlight;
    private readonly Dictionary<(RoomOrigin Origin,LookedCell Cell),DateTimeOffset> offeredFrontiers=new();
    internal const int FrontierMaximumExpansions=2000;

    // Host event policy: at most one bounded, independent native planner query
    // per 30 seconds, one candidate offer, no motion or modification to live path state.
    private void MaybeScheduleFrontierForState(EngineRobotState state)
    {
        var engine=Robot.Engine;
        if(!engine.Options.C2.MapImage||disposed)return;
        if(!engine.Options.C2.QuietState)lock(frontierGate)if(frontierInFlight||timeProvider.GetUtcNow()-frontierLastAttempt<TimeSpan.FromSeconds(30))return;
        using(engine.EnterSynchronousOwner())
        {
            // RobotStatePublished is after native Robot::Update 0x0052F6E4..0x0052F716.
            if(engine.Robot is not {} owner||!ReferenceEquals(owner.LastPublishedState,state)||
                owner.StoredState is not {} observed)return;
            bool moving=CaptureMoving(observed);
            if(engine.Options.C2.QuietState)lock(frontierGate)quietFrontier.Observe(owner.C2MapOwnerEpoch,moving);
            if(moving||!engine.RoomMap.HasLooked(owner))return;
        }
        ScheduleFrontierOffer();
    }

    private void ScheduleFrontierOffer()
    {
        if(!Robot.Engine.Options.C2.MapImage||disposed)return;
        lock(frontierGate)
        {
            var now=timeProvider.GetUtcNow();
            if(frontierInFlight||now-frontierLastAttempt<TimeSpan.FromSeconds(30))return;
            frontierInFlight=true;frontierLastAttempt=now;
        }
        _=Task.Run(()=>
        {
            try{CheckFrontierOffer();}
            catch(Exception error){Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapImageName}: frontier check unavailable: {error.Message}");}
            finally{lock(frontierGate)frontierInFlight=false;}
        });
    }

    private void CheckFrontierOffer()
    {
        var engine=Robot.Engine;
        EngineRobot owner;WorldPose pose;uint mapStamp;RoomOrigin origin;
        MemoryMap map;LatticePlanner planner;StateC start;
        LookedDirection[] candidates;
        using(engine.EnterSynchronousOwner())
        using(Robot.LocalizationWorld.EnterPoseMutation())
        {
            if(disposed||engine.ConnectionState!=2||engine.Robot is not {Lifetime.Destroying:false} live||
                live.NativeBehaviorRuntime?.Manipulation?.Planner is not {} native||
                live.StoredState is not {} state||CaptureMoving(state)||Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||
                Robot.Sensors.CliffDetectedNow||Robot.Sensors.CliffDetectedByEvent||
                !Robot.Sensors.CliffSensorEnabled||Robot.Sensors.OnChargerContacts||Robot.Sensors.OnChargerPlatform||
                live.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected)!=true||
                live.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true||
                live.ActionList.GetCurrentAction() is not null||ReadWorldPose() is not {} here||
                Robot.LocalizationWorld.Maps.Current is not {} currentMap)return;
            owner=live;pose=here;map=currentMap;mapStamp=map.LastObservedTime;
            if(engine.Options.C2.QuietState)lock(frontierGate)
            {
                quietFrontier.Observe(owner.C2MapOwnerEpoch,false);
                if(!quietFrontier.MayOffer(timeProvider.GetUtcNow(),owner.C2MapOwnerEpoch,pose.OriginId,pose.XMm,pose.YMm,pose.HeadingRad,Volatile.Read(ref exploring)!=0))return;
            }
            origin=new(owner.C2MapOwnerEpoch,pose.OriginId);
            var looked=CurrentLooked(engine.RoomMap.LookedLayers(owner));
            if(looked.Count==0)return;
            var now=timeProvider.GetUtcNow();
            lock(frontierGate)
            {
                foreach(var key in offeredFrontiers.Where(k=>now-k.Value>TimeSpan.FromMinutes(5)).Select(k=>k.Key).ToArray())offeredFrontiers.Remove(key);
                candidates=UnlookedDirections(pose,looked,1000).Where(d=>
                    !offeredFrontiers.ContainsKey((origin,LookedCell.At(d.WorldX,d.WorldY)))&&
                    !map.HasPlanningCollisionRay(new(pose.XMm,pose.YMm),new(d.WorldX,d.WorldY))).Take(4).ToArray();
            }
            if(candidates.Length==0)return;
            // Native obstacle import 0x004FDF18..0x004FDF8C with current
            // carried object and remembered C2 hazard inputs. Use a fresh backend;
            // the real planner worker and RNG are untouched.
            planner=new LatticePlanner(new LatticeEnvironment(native.Env.Primitives));
            if(!planner.ImportBlockWorldObstacles(Robot.LocalizationWorld,owner.CarryingOwner?.CarriedObjectId,false))return;
            start=LatticePlanner.ToStateC(owner.GetCheckedForwardPose());
        }
        // Native xytheta ComputePath 0x008586A0, limited expansions as a host
        // offer budget. No result (including exhausted budget) means no event.
        var goals=candidates.Select(d=>new StateC((float)d.WorldX,(float)d.WorldY,
            (float)Math.Atan2(d.WorldY-pose.YMm,d.WorldX-pose.XMm))).ToArray();
        if(planner.ComputePath(start,goals,FrontierMaximumExpansions) is not {Actions.Count:>0} plan||
            planner.ChosenGoalId<0||planner.ChosenGoalId>=candidates.Length)return;
        var candidate=candidates[planner.ChosenGoalId];
        using(engine.EnterSynchronousOwner())
        using(Robot.LocalizationWorld.EnterPoseMutation())
        {
            if(disposed||!ReferenceEquals(owner,engine.Robot)||owner.Lifetime.Destroying||owner.CurrentOriginId!=pose.OriginId||
                owner.PoseFrameId!=pose.PoseFrameId||!ReferenceEquals(map,Robot.LocalizationWorld.Maps.Current)||
                map.LastObservedTime!=mapStamp||owner.StoredState is not {} state||CaptureMoving(state)||
                Robot.Sensors.CliffDetectedNow||Robot.Sensors.CliffDetectedByEvent||Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||
                !Robot.Sensors.CliffSensorEnabled||Robot.Sensors.OnChargerContacts||Robot.Sensors.OnChargerPlatform||owner.ActionList.GetCurrentAction() is not null||
                owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.CliffDetected)!=true||
                owner.BehaviorManagerOwner?.IsReactionTriggerEnabled(ReactionTrigger.RobotPickedUp)!=true||
                ReadWorldPose() is not {} current||Math.Pow(current.XMm-pose.XMm,2)+Math.Pow(current.YMm-pose.YMm,2)>100||
                Math.Abs(Math.IEEERemainder(current.HeadingRad-pose.HeadingRad,Math.Tau))>.1||
                CurrentLooked(engine.RoomMap.LookedLayers(owner)).Contains(LookedCell.At(candidate.WorldX,candidate.WorldY))||
                map.HasPlanningCollisionRay(new(current.XMm,current.YMm),new(candidate.WorldX,candidate.WorldY)))return;
            lock(frontierGate)
            {
                if(engine.Options.C2.QuietState)
                {
                    if(!quietFrontier.MayOffer(timeProvider.GetUtcNow(),owner.C2MapOwnerEpoch,current.OriginId,current.XMm,current.YMm,current.HeadingRad,Volatile.Read(ref exploring)!=0))return;
                    quietFrontier.Emitted(timeProvider.GetUtcNow(),owner.C2MapOwnerEpoch,current.OriginId,current.XMm,current.YMm,current.HeadingRad);
                }
                if(offeredFrontiers.Count>=128)offeredFrontiers.Remove(offeredFrontiers.MinBy(k=>k.Value).Key);
                offeredFrontiers[(origin,LookedCell.At(candidate.WorldX,candidate.WorldY))]=timeProvider.GetUtcNow();
            }
            double dx=candidate.WorldX-current.XMm,dy=candidate.WorldY-current.YMm;
            Add("frontier-nearby",new {originId=pose.OriginId,bearingRad=Math.IEEERemainder(Math.Atan2(dy,dx)-current.HeadingRad,Math.Tau),
                distanceMm=Math.Sqrt(dx*dx+dy*dy),
                worldPoint=new {xMm=candidate.WorldX,yMm=candidate.WorldY},nativePlannerReachable=true,
                plannerCost=plan.Cost,assumption="unlooked floor sample; route checked against native planner snapshot, not proof of safe floor"},current.RobotTimestamp);
        }
    }
}
