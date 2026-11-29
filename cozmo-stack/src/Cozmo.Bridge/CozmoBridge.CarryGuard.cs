namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private Task<CommandResult> SetCarrying(bool enabled, string? note, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = Robot.Engine;
        if (!engine.Options.C2.CarryGuard) return Task.FromResult(CommandResult.Action(false, null, "C2:carry-guard is disabled", false));
        var owner = engine.Robot;
        if (owner is null || engine.ConnectionState != 2 || !engine.IsReadyDelivered ||
            engine.RobotValidated != true || owner.Lifetime.Destroying || !owner.FirstFullStateHandled)
            return Task.FromResult(CommandResult.NotReady());
        return Task.FromResult(engine.InvokeEngineRequest(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(engine.Robot, owner) || owner.Lifetime.Destroying) return CommandResult.NotReady();
            bool applied = owner.SetC2CarryGuard(Robot, enabled, note, "set-carrying");
            return applied ? CommandResult.Posted() with { Report = owner.C2CarryGuard }
                : CommandResult.Action(false, null, "Carry declaration recorded but firmware animation mask send failed", false, owner.C2CarryGuard);
        }));
    }
}
