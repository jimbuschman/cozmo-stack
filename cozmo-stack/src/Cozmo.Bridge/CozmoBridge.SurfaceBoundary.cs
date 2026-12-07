using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private Task<CommandResult> SurfaceBoundary(BridgeArguments args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine=Robot.Engine;
        using var lease=engine.EnterSynchronousOwner();
        using var poses=Robot.LocalizationWorld.EnterPoseMutation();
        if(!engine.Options.C2.SurfaceBoundary)return Task.FromResult(Refused("C2:surface-boundary disabled"));
        var owner=engine.Robot;var world=Robot.LocalizationWorld;
        string mode=args.Text("mode");
        if(mode=="status")return Task.FromResult(CommandResult.Confirmed(engine.SurfaceBoundary.Status(owner,world)));
        if(owner is null||owner.Lifetime.Destroying||!engine.IsReadyDelivered||owner.StoredState is not {} state)
            return Task.FromResult(CommandResult.NotReady());
        if(owner.ActionList.GetCurrentAction() is not null||state.Has(RobotStatusFlag.IsMoving)||Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads)
            return Task.FromResult(Refused("surface boundary edits require a stationary robot on treads without an active action"));
        if(mode=="clear")
        {
            if(engine.SurfaceBoundary.Clear(owner) is {} error)return Task.FromResult(Refused(error));
            return Task.FromResult(CommandResult.Confirmed(engine.SurfaceBoundary.Status(owner,world)));
        }
        if(args.OptionalUInt("originId")!=owner.CurrentOriginId)return Task.FromResult(Refused("define requires the current originId"));
        System.Text.Json.JsonElement input;
        try{input=args.Value("points");}catch(KeyNotFoundException){return Task.FromResult(Refused("define requires ordered edge points"));}
        var points=input.EnumerateArray().Select(p=>new Vec2(p.GetProperty("xMm").GetDouble(),p.GetProperty("yMm").GetDouble())).ToArray();
        var here=owner.MainPose.Translation;
        if(engine.SurfaceBoundary.Define(owner,world,points,new(here.X,here.Y),true) is {} reason)
            return Task.FromResult(Refused(reason));
        return Task.FromResult(CommandResult.Confirmed(engine.SurfaceBoundary.Status(owner,world)));
    }
}
