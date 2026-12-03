using Cozmo.Robot;
using Cozmo.Robot.Behavior;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private readonly CancellationTokenSource batteryHomeStop=new();

    private void OnBatteryGoHome(EngineRobot owner,long epoch)
    {
        if(disposed)return;
        _=RunBatteryGoHome(owner,epoch);
    }

    private async Task RunBatteryGoHome(EngineRobot owner,long epoch)
    {
        var engine=Robot.Engine;
        IDisposable? bracket=null;
        try
        {
            Task<CommandResult> operation;
            using(engine.EnterSynchronousOwner())
            {
                if(disposed || !ReferenceEquals(engine.Robot,owner) || owner.Lifetime.Destroying)return;
                if(owner.NativeBehaviorRuntime is not {IsRetired:false} runtime ||
                    runtime.SelectedActivityId!="Freeplay" ||
                    owner.BehaviorManagerOwner?.Current?.Id!="Needs_SevereLowEnergyState" ||
                    Robot.Sensors.OffTreadsState!=OffTreadsState.OnTreads || Robot.Sensors.CliffDetectedByEvent ||
                    Robot.Sensors.CliffDetectedNow || owner.C2CliffHoldActive)
                {owner.DeferC2BatteryGoHome(epoch);return;}
                if(!owner.TryClaimC2BatteryGoHome(epoch))return;
                // Use the existing AI command bracket for the entire host
                // go-home sequence (native G2E 0x92/0x93); the wait callback
                // was drained before this entry. No direct motor commands.
                bracket=runtime.BeginAiCommand();
                if(!ReferenceEquals(engine.Robot,owner)||owner.Lifetime.Destroying)return;
                operation=GoHome(batteryHomeStop.Token);
            }
            var result=await operation.ConfigureAwait(false);
            engine.EmitStackLog($"{CozmoC2Settings.EnergyBatteryName}: go-home ended {result.Status}: {result.Detail}");
        }
        catch(OperationCanceledException){engine.EmitStackLog($"{CozmoC2Settings.EnergyBatteryName}: go-home cancelled");}
        catch(Exception error){engine.EmitStackLog($"{CozmoC2Settings.EnergyBatteryName}: go-home failed: {error.Message}");}
        finally
        {
            using(engine.EnterSynchronousOwner())bracket?.Dispose();
        }
    }
}
