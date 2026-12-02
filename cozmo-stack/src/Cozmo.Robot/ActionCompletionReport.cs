namespace Cozmo.Robot;
/// <summary>Known action completion fields. NativeCompletionCache exposes the existing runner cache; concrete completion-union recovery remains with the action's owner (for animation, M8-020).</summary>
public sealed record ActionCompletionReport(uint Tag,int ActionType,uint Result,IReadOnlyList<uint> SubActionResults,uint NativeCompletionCache)
{
    internal object? HostCaller { get; init; }
    internal object? HostReply { get; init; }
    public string? AnimationName {get;init;}
    public byte? CompletionVariant {get;init;}
    public ObjectInteractionCompletion? ObjectInteraction {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TrackLockDetail { get; init; }
}
// fidelity: M8-015, M8-020
public sealed partial class CozmoEngine
{
    public event Action<ActionCompletionReport>? ActionCompleted;
    internal void BroadcastActionCompletion(RobotCompletedAction record)
    {
        if (record.ObjectInteraction?.ZeroFilledWordsRecord is { } policyRecord)
            EmitStackLog($"{policyRecord} action completion tag {record.Tag}, type {record.ActionType}: zeroed four undefined object-interaction ID words (operator decision 2026-11-22).");
        var typed=new ActionCompletionReport(record.Tag,record.ActionType,record.Result,
            Array.AsReadOnly(record.SubActionResults.ToArray()),record.CompletionUnion)
            {AnimationName=record.AnimationName,CompletionVariant=record.CompletionVariant,ObjectInteraction=record.ObjectInteraction,HostCaller=record.HostCaller,HostReply=record.HostReply,
                TrackLockDetail=record.TrackLockDetail};
        if(record.ObjectInteraction is {IsPayloadDefined:false})
        {
            if (record.ObjectInteraction.UndefinedPayloadPolicy is { } policy)
                EmitStackLog($"{policy} action completion tag {record.Tag}, type {record.ActionType}: skipped the undefined public 5A payload.");
            else
                Behavior.SteppedBehavior.ReportMissing("Concrete object-interaction completion fields unavailable: full public 5A payload withheld; defined local/scalar result and callback delivery retained. See the owning action's source diagnostic; no cross-action unused-word policy is applied.");
        }
        else if(record.ObjectInteraction is not null||record.CompletionVariant is 1 or 3 or 5 or 6)
            DeliverAnimationReportToApp(RobotCompletedAction.UnionTag,record.PackBody(),CaptureAppEvent(ActionCompleted,typed));
        else QueueAppBroadcast(ActionCompleted,typed); // Other concrete unions retain their named raw-cache gap.
        AnimationMessages.Deliver(RobotCompletedAction.UnionTag,true,record);
    }
}
