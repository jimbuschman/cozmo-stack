namespace Cozmo.Robot.Vision;

internal sealed partial class C2RoomMap
{
    internal RoomPose? TransformToCurrent(EngineRobot owner,RoomOrigin origin)
    {
        lock(_gate)return PathsTo(new(owner.C2MapOwnerEpoch,owner.CurrentOriginId),freshOnly:owner.Engine.Options.C2.MapFreshOrigin).TryGetValue(origin,out var path)?path.Pose:null;
    }

    // A human-confirmed correspondence joins two existing, disconnected coordinate
    // frames without forging a native observation or reusing stale native object IDs.
    internal bool TryHintJoin(EngineRobot owner,RoomOrigin source,RoomPose sourcePose,RoomPose currentPose,out RoomPose shift,bool allowEmptyNativeSource=false)
    {
        shift=default;
        if(owner.Engine.Options.C2.MapFreshOrigin||!owner.Engine.Options.C2.MapReanchor||owner.Lifetime.Destroying||!ReferenceEquals(owner.Engine.Robot,owner))return false;
        var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
        lock(_gate)
        {
            if(source.Epoch!=current.Epoch||source==current||PathsTo(current,limitAutomatic:false).ContainsKey(source))return false;
            if(!_layers.ContainsKey(source) && (!allowEmptyNativeSource||source.ArchiveId!=Guid.Empty||!owner.ContainsOriginId(source.Id)))return false;
            shift=currentPose.Apply(sourcePose.Inverse());
            if(!double.IsFinite(shift.XMm)||!double.IsFinite(shift.YMm)||!double.IsFinite(shift.HeadingRad))return false;
            Link(source,current,shift,hint:true);
        }
        MarkHazardsBeforeHint(owner);
        return true;
    }

    internal bool TryHintLandmarkJoin(EngineRobot owner,RoomOrigin source,uint oldId,uint currentId,out RoomPose shift,out string? failure)
    {
        shift=default;failure=null;
        RoomLandmark old,live;
        lock(_gate)
        {
            var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
            if(!_layers.TryGetValue(source,out var archived)||!archived.Objects.TryGetValue(new(oldId),out old!))
            {failure="Archived landmark not found";return false;}
            if(!_layers.TryGetValue(current,out var local)||!local.Objects.TryGetValue(new(currentId),out live!))
            {failure="Current accepted landmark not found";return false;}
            if(!old.IsNativeMarker||!live.IsNativeMarker||old.Type!=live.Type || old.FactoryId!=0&&live.FactoryId!=0&&old.FactoryId!=live.FactoryId)
            {failure="Landmark type or known factory ID disagrees";return false;}
            if(owner.StoredState is not { } state||unchecked(state.Timestamp-live.Timestamp)>2000)
            {failure="Current landmark is not freshly observed (2 s)";return false;}
        }
        if(!TryHintJoin(owner,source,old.Pose,live.Pose,out shift))
        {failure="Selected layer is already anchored, missing, or not in this robot epoch";return false;}
        return true;
    }
}
