using Cozmo.Robot;
using Cozmo.Robot.Vision;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private static object DriftSummary(DriftObservation drift)=>new
    {
        drift.EstimateMm,drift.WheelMismatchMm,drift.UnexpectedMovements,drift.Since,drift.OriginId,
        drift.SessionStart,drift.SessionStartOrigin,trailSamples=drift.Trail.Length,drift.TravelMm,drift.TurnRadians,drift.FastTurnRadians,drift.RampMm,drift.ReactionMm,
        formula="sqrt(.25*travelMm + 16*turnRadians + 4*fastTurnRadians + rampMm + reactionMm + 25*unexpectedMovements); accepted same-frame on-treads F0 intervals 0<dt<=.25s, wheel sum >=5; host heuristic, not position accuracy"
    };

    private Task<CommandResult> Reanchor(BridgeArguments args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var engine=Robot.Engine;
        using var gate=engine.EnterSynchronousOwner();using var world=Robot.LocalizationWorld.EnterPoseMutation();
        if(!engine.Options.C2.MapReanchor)return Task.FromResult(Refused("C2:map-reanchor disabled"));
        if(engine.Robot is not {Lifetime.Destroying:false} owner||ReadWorldPose() is not {} here||here.OriginId!=owner.CurrentOriginId)
            return Task.FromResult(CommandResult.NotReady());
        if(Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads||Robot.Sensors.Moving||Robot.Sensors.WheelsMoving||Robot.Sensors.CliffDetectedByEvent||Robot.Sensors.CliffDetectedNow||
            Robot.Sensors.OnChargerContacts||Robot.Sensors.OnChargerPlatform||!owner.ActionList.IsEmpty||owner.C2DockInFlight||Volatile.Read(ref lookAroundInFlight)!=0)
            return Task.FromResult(Refused("Stop at a safe, stationary pose with no running or queued actions before re-anchoring"));
        lock(eventGate)if(pendingIntents.Any(i=>!ReferenceEquals(i,activeIntent.Value)))
            return Task.FromResult(Refused("Another command is still in flight; wait before re-anchoring"));
        var current=new RoomPose(here.XMm,here.YMm,here.HeadingRad);
        var currentOrigin=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
        RoomOrigin source;RoomPose shift;RoomPose? target=null;
        bool joined=false;string mode=args.Text("mode"),reason;
        var map=engine.RoomMap;
        double? heading=args.OptionalNumber("headingRadians") is float supplied ? Math.Atan2(Math.Sin(supplied),Math.Cos(supplied)) : null;
        if(engine.Options.C2.MapFreshOrigin && mode=="landmark")return Task.FromResult(Refused("C2:map-fresh-origin keeps historical map layers detached"));
        if(mode=="landmark")
        {
            if(args.OptionalUInt("originId") is not uint origin||args.OptionalUInt("landmarkId") is not uint landmark||args.OptionalUInt("objectId") is not uint live)
                return Task.FromResult(Refused("Landmark hint requires originId, landmarkId and currently observed objectId"));
            Guid? archive=null;
            if(args.OptionalText("archiveId") is { } id)
            {
                if(!Guid.TryParse(id,out Guid parsed))return Task.FromResult(Refused("archiveId must be a GUID from get_map"));
                archive=parsed;
            }
            var layers=map.Snapshot(owner).Where(l=>l.Origin.Id==origin && (!archive.HasValue||l.Origin.ArchiveId==archive)).ToArray();
            if(layers.Length!=1)return Task.FromResult(Refused("Select exactly one map layer using originId and archiveId"));
            source=layers[0].Origin;
            var obj=Robot.LocalizationWorld.GetLocatedObjectById(live);
            if(obj is not {IsLocated:true}||obj.OriginId!=owner.CurrentOriginId)
                return Task.FromResult(Refused("Current landmark must be a located object in the current origin"));
            if(!map.TryHintLandmarkJoin(owner,source,landmark,live,out shift,out var failure))
                return Task.FromResult(Refused(failure??"landmark hint was refused"));
            joined=true;reason="explicit fresh landmark correspondence";
        }
        else
        {
            RoomPose local;
            if(mode=="session-start")
            {
                if(owner.C2Drift.Start is not {} start)return Task.FromResult(Refused("No accepted session-start pose"));
                source=new(owner.C2MapOwnerEpoch,start.Origin);local=start.Pose;
            }
            else
            {
                if(!engine.Options.C2.MapPlaces)return Task.FromResult(Refused("C2:map-places disabled"));
                if(args.OptionalText("name") is not { } label)return Task.FromResult(Refused("Place hint requires name"));
                var matches=map.Places(owner).Where(p=>string.Equals(p.Place.Name,label.Trim(),StringComparison.OrdinalIgnoreCase)).ToArray();
                if(matches.Length!=1)return Task.FromResult(Refused(matches.Length==0?"Place not found":"Place name is ambiguous"));
                source=matches[0].Origin;local=matches[0].Place.Pose;
            }
            var transform=source==currentOrigin?(RoomPose?)default(RoomPose):map.TransformToCurrent(owner,source);
            if(transform is { } anchored)
            {
                var position=anchored.Apply(local);
                target=new(position.XMm,position.YMm,heading??current.HeadingRad);
                if(!owner.C2ApplyPoseHint(target.Value,out shift))return Task.FromResult(Refused("Current pose/history could not accept the hint; wait for a fresh robot state"));
                // SetLocalizedTo(nullptr) clears the previous object association at
                // 0x005124EE..0x005124F6; a hint must not claim a visible landmark.
                Robot.LocalizationWorld.SetLocalizedTo(null);
                // The frame changed even though the numeric origin did not. Never use
                // a cached pre-shift image ray to drive or label a point afterward.
                lock(cameraGate){returnedImages.Clear();recentCameraFrames.Clear();receivedCamera=null;processedCamera=null;}
                reason="explicit position hint in current map";
            }
            else
            {
                if(engine.Options.C2.MapFreshOrigin)return Task.FromResult(Refused("C2:map-fresh-origin keeps historical map layers detached"));
                // A point correspondence alone cannot determine the relative yaw.
                // Caller must explicitly provide heading in the selected map or
                // confirm the saved heading before joining disconnected roots.
                if(heading is null&&!args.Flag("sameHeading"))return Task.FromResult(Refused("Unanchored place requires headingRadians in its map or sameHeading=true"));
                local=local with {HeadingRad=heading??local.HeadingRad};
                if(!map.TryHintJoin(owner,source,local,current,out shift,allowEmptyNativeSource:mode=="session-start"))
                    return Task.FromResult(Refused("Selected map origin cannot be joined"));
                joined=true;reason="explicit position and heading correspondence to detached map";
            }
        }
        if(joined)owner.C2ResetDriftFromHintJoin();
        engine.EmitStackLog($"{CozmoC2Settings.MapReanchorName}: {reason}; shift ({shift.XMm:F1},{shift.YMm:F1},{shift.HeadingRad:F3}); older remembered hazards marked lower confidence; hard safety unchanged");
        return Task.FromResult(CommandResult.Confirmed(new {mode,source,currentOrigin,joined,reason,before=current,after=target??current,shift,
            poseFrameId=owner.PoseFrameId,drift=DriftSummary(owner.C2Drift.Snapshot()),hazards="older remembered hazards lower confidence; no collision or cliff protection removed"}));
    }
}
