using Cozmo.Robot.Behavior;

namespace Cozmo.Robot;

public sealed partial class EngineRobot
{
    // AIWhiteboard ctor 0x0056A2B6; shared by every context for this Robot.
    internal float LastDriveOffChargerSeconds=-1f;
    internal bool MoodResourcesAvailable;
    internal bool NativeActivityRecipientsConstructed;
    internal Behavior.NativeBehaviorRuntime? NativeBehaviorRuntime;
    internal Dictionary<string,NativeScoredFields>? NativeConfiguredScoreFields;
    internal void InvalidateConfiguredScoreHistory(string id)
    {if(NativeConfiguredScoreFields?.TryGetValue(id,out var fields)==true)fields.Invalidate();}
    internal bool NativeBehaviorRuntimeConstructing;
    internal void UpdateNativeMood(float now)
    {
        MoodOwner?.Advance(now);
        MoodOwner?.SendEmotionsToGame();
    }
}

public sealed partial class CozmoRobot
{
    /// <summary>Enables Freeplay, or selects Selection and requests Wait when disabled.</summary>
    public void SetEnableFreeplayActivity(bool enabled)
    {
        // Unity Robot.SetEnableFreeplayActivity sends activity (0x005A4FA2), then Wait/-1
        // through the executable-type recipient (0x0060AAAE) when turning Freeplay off.
        using var owner = Engine.EnterSynchronousOwner();
        ActivateHighLevelActivity(enabled ? "Freeplay" : "Selection");
        if (!enabled)
            ExecuteBehaviorByExecutableType(0x0B, -1);
    }

    internal bool TryApplyHostFreeplaySetting(bool enabled)
    {
        return Engine.InvokeEngineRequest(() =>
        {
            if (!Engine.IsReadyDelivered || Engine.Robot is not { Lifetime.Destroying: false } owner) return false;
            owner.AllowFreeplayOnWake = enabled;
            owner.HostFreeplaySetting = enabled;
            return DeliverHostFreeplayInput(owner, enabled);
        });
    }

    internal bool DeliverHostFreeplayInput(EngineRobot owner, bool enabled)
    {
        if (!ReferenceEquals(Engine.Robot, owner) || owner.Lifetime.Destroying ||
            owner.NativeBehaviorRuntime is not { IsRetired: false } runtime) return false;

        // Robot.cs:1767–1776 sends G2E 0x92 at 0x005A4FA2 first, then G2E 0x93
        // Wait/-1 at 0x0060AAAE when disabling. Run both receivers on the engine owner.
        runtime.AdmitHostActivity(enabled ? "Freeplay" : "Selection");
        if (!enabled && ReferenceEquals(Engine.Robot, owner) && !owner.Lifetime.Destroying)
            Engine.AnimationMessages.Deliver(0x93, false, new Cozmo.Protocol.ExecuteBehaviorByExecutableTypeMessage(0x0B, -1).PackBody());
        return ReferenceEquals(Engine.Robot, owner) && !owner.Lifetime.Destroying;
    }

    /// <summary>Explicit host/app activity admission. Construction selects the native Selection activity.
    /// Specialized activity bodies that are not implemented retain the prior activity and report MISSING.</summary>
    public void ActivateHighLevelActivity(string activityId)
    {
        var owner=Engine.Robot;
        Engine.PostGameMessage(()=>
        {
            if(owner is null || !ReferenceEquals(Engine.Robot,owner) || owner.NativeBehaviorRuntime is not {} runtime)return;
            runtime.AdmitHostActivity(activityId);
        });
    }

    private void BindNativeMood(EngineRobot owner)
    {
        // Host app-boundary input: the filesystem DataPlatform service always exists.
        // A null ResourcesPath means a missing resource root, not a null native platform.
        string? resources=Engine.Options.ResourcesPath;
        owner.MoodResourcesAvailable=resources is not null && File.Exists(Path.Combine(resources,"config","engine","mood_config.json"));
        var model=Engine.LoadNativeMoodModel(resources);
        if(!owner.MoodResourcesAvailable)
        {
            Engine.EmitSourceLog(EngineLogLevel.Error,null,"HostDataPlatform.MoodResourcesUnavailable","Mood configuration resource root/file unavailable");
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
            // N1-N8: defined null JSON path retains source default/existing curves,
            // continues watcher registration and normal periodic updates. Separate
            // surviving emotion-event files are still loaded by LoadNative.
        }
        var mood=new MoodState(model){SourceLog=(l,c,k,t)=>Engine.EmitSourceLog(l,c,k,t),Log=Engine.EmitStackLog};
        mood.AttachRobot(this);
        // 0x0067AEE8..AF38: watcher registration is independent of the external gate,
        // and is not suppressed by the resource reader's failure result.
        int handle=owner.ActionList.RegisterActionEndedCallback(completed=>
        {
            var type=RobotActionType.NameOf(completed.ActionType);
            var category=ActionResultCategory.NameOf((int)(completed.Result>>24));
            if(type is not null && category is not null)
                mood.HandleActionEnded(type,category,completed.Tag.ToString(System.Globalization.CultureInfo.InvariantCulture),Engine.Timer.SecondsF);
        });
        mood.BindNativeLifetime(owner,handle);
        // Offline replay fixtures must never load or overwrite the user's actual temperament.
        // An explicitly supplied FilesPath permits an isolated persistence test.
        mood.BindC2Temperament(owner,!_offlineHost ||
            !string.Equals(Engine.Options.FilesPath,new CozmoEngineOptions().FilesPath,StringComparison.OrdinalIgnoreCase));
    }
}

public sealed partial class CozmoEngine
{
    private MoodModel? _nativeStaticMoodModel;
    internal MoodModel LoadNativeMoodModel(string? resources)
        =>_nativeStaticMoodModel=MoodModel.LoadNative(resources,_nativeStaticMoodModel,message=>
        {
            EmitSourceLog(EngineLogLevel.Error,null,"HostDataPlatform.MoodResourceReadFailed",message);
            Cozmo.Transport.EngineErrorState.StoreAndMaybeBreak();
        });
}
