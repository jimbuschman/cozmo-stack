using Cozmo.Robot.Behavior;

namespace Cozmo.Robot.Manipulation;

// BehaviorLookAround::TransitionToRoaming 0x005C4ACA / 0x005C4AF2.
// C2 hosts the compound; native actions own the physical and result paths.
internal sealed class NativeStockRoamingRunner(EngineRobot owner, Func<bool> current,
    CompoundActionParallel preparation, DriveToPoseAction drive)
    : CompoundActionSequential(() => owner.Engine.Timer.SecondsF, preparation, drive)
{
    internal TaskCompletionSource<(uint Result, bool OwnerRetired)>? AiNativeEnded;
    internal string? HostUnavailable { get; private set; }
    private bool ending;

    public override uint Update()
    {
        if (!current() || !owner.C2ExploreFloorConfirmed) return EngineActionResult.Cancelled;
        if (HostUnavailable is not null) return EngineActionResult.Running;
        int depth = Watcher?.HostUpdateDepth ?? 0;
        try { return base.Update(); }
        catch (NativeActionUnavailable error)
        {
            Watcher?.UnwindUnavailableHostUpdate(depth);
            HostUnavailable = error.Message;
            SteppedBehavior.ReportMissing(error.Message);
            owner.ActionList.DeferHostCleanup(() => { if (owner.ActionList.ContainsRunner(this)) owner.ActionList.Cancel(Tag); });
            return EngineActionResult.Running;
        }
    }

    public override void WatcherEnding()
    {
        if (ending || DestructionObserved) return;
        ending = true;
        base.WatcherEnding();
        AiNativeEnded?.TrySetResult((State, owner.Lifetime.Destroying || !ReferenceEquals(owner.Engine.Robot, owner)));
    }
}
