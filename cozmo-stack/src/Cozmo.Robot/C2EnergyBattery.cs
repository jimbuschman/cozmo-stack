using Cozmo.Protocol;
using Cozmo.Robot.Behavior;

namespace Cozmo.Robot;

public sealed partial class EngineRobot
{
    // Host policy (not a battery SOC estimate): native BodyLight low-battery
    // warning is <3.5 V (0x00631BB4..0x00631BC0). Align that voltage with the
    // shipped Energy Warning/Critical boundary 0.21; choose 3.3 V -> 0,
    // 4.1 V -> 1, linear on each side. Smooth load transients (tau 15 s).
    internal const double C2DischargeTauSec=15;
    internal const double C2ChargeTauSec=120;
    private const float C2BatteryFreshSec=2;
    private uint? _batteryEnergyStamp;
    private float _batteryEnergyAt,_batteryEnergy;
    private bool _batteryHomeQueued,_batteryHomeClaimed;
    private long _batteryHomeEpoch;

    internal static float C2EnergyFromVolts(float voltage)
    {
        if(voltage<=3.5f)return Math.Clamp((voltage-3.3f)/(3.5f-3.3f)*0.21f,0f,0.21f);
        return Math.Clamp(0.21f+(voltage-3.5f)/(4.1f-3.5f)*0.79f,0.21f,1f);
    }

    internal bool TryUpdateC2BatteryEnergy(float now,out float level)
    {
        level=_batteryEnergy;
        if(!Engine.Options.C2.EnergyBattery || !ReferenceEquals(Engine.Robot,this) ||
            Lifetime.Destroying || !FirstFullStateHandled || !Engine.IsReadyDelivered ||
            StoredState is not { } state || !float.IsFinite(state.BatteryVoltage) ||
            state.BatteryVoltage<2.5f || state.BatteryVoltage>4.5f)return false;
        // 0x0051293C..0x00512948 owns F0 even when pose-origin admission fails.
        // A repeated F0 timestamp never advances the filter; a stale feed holds
        // its last level, not an invented measurement or elapsed Energy decay.
        if(_batteryEnergyStamp is uint previous && unchecked((int)(state.Timestamp-previous))<=0)return false;
        float target=C2EnergyFromVolts(state.BatteryVoltage);
        bool onGoodCharger=state.Has(RobotStatusFlag.IsOnCharger) && !state.Has(RobotStatusFlag.IsChargerOos);
        if(_batteryEnergyStamp is null)_batteryEnergy=target;
        else
        {
            float dt=Math.Clamp(now-_batteryEnergyAt,0f,C2BatteryFreshSec);
            // Native body light calls contacts+charging "Charging", contacts
            // without charging "Charged" (0x00631B94..0x00631C36); both recover
            // gradually, never a bad charger. First sample still uses voltage.
            bool charging=onGoodCharger && state.Has(RobotStatusFlag.IsCharging);
            double tau=charging?C2ChargeTauSec:C2DischargeTauSec;
            float desired=onGoodCharger?1f:target;
            _batteryEnergy=Math.Clamp(_batteryEnergy+(desired-_batteryEnergy)*(float)(1-Math.Exp(-dt/tau)),0f,1f);
        }
        _batteryEnergyStamp=state.Timestamp;_batteryEnergyAt=now;level=_batteryEnergy;
        return true;
    }

    internal void ResetC2BatteryEnergyInput()
    {
        _batteryEnergyStamp=null;
        ResetC2BatteryHomingEpisode();
    }
    internal void ResetC2BatteryHomingEpisode()
    {
        _batteryHomeQueued=false;_batteryHomeClaimed=false;
        _batteryHomeEpoch++;
    }

    internal bool C2BatteryEnergyCritical => Engine.Options.C2.EnergyBattery &&
        ReferenceEquals(Engine.Robot,this) && !Lifetime.Destroying && !Engine.Needs.IsPaused &&
        !Engine.Needs.IsNeedPaused(NeedId.Energy) &&
        Engine.Needs.State.IsNeedAtBracket(NeedId.Energy,NeedBracketId.Critical);

    private bool C2BatterySampleFresh => _batteryEnergyStamp is not null &&
        StoredState?.Timestamp==_batteryEnergyStamp && Engine.Timer.SecondsF>=_batteryEnergyAt &&
        Engine.Timer.SecondsF-_batteryEnergyAt<=C2BatteryFreshSec;

    internal bool C2BatteryChargeHold => Engine.Options.C2.EnergyBattery && C2BatterySampleFresh &&
        ReferenceEquals(Engine.Robot,this) && !Lifetime.Destroying && !Engine.Needs.IsPaused &&
        !Engine.Needs.IsNeedPaused(NeedId.Energy) && StoredState is { } state &&
        state.Has(RobotStatusFlag.IsOnCharger) && !state.Has(RobotStatusFlag.IsChargerOos) &&
        Engine.Needs.State.GetNeedBracket(NeedId.Energy) is NeedBracketId.Critical or NeedBracketId.Warning;

    internal void DeferC2BatteryGoHome(long epoch)
    {
        if(epoch==_batteryHomeEpoch && !_batteryHomeClaimed)_batteryHomeQueued=false;
    }

    internal void RequestC2BatteryGoHome()
    {
        if(!C2BatteryEnergyCritical || !C2BatterySampleFresh || _batteryHomeQueued || _batteryHomeClaimed ||
            StoredState?.Has(RobotStatusFlag.IsOnCharger)==true ||
            BehaviorManagerOwner?.CurrentReactionTrigger is not null || ActionList.ExternalActionsDisabled)return;
        _batteryHomeQueued=true;
        if(!Engine.Options.C2.GoHome || !Engine.HasC2BatteryGoHomeRecipient)
        {
            Engine.EmitStackLog($"{CozmoC2Settings.EnergyBatteryName}: critical Energy; go-home unavailable, no random desperation drive");
            return;
        }
        Engine.EmitStackLog($"{CozmoC2Settings.EnergyBatteryName}: critical Energy; requesting C2:go-home");
        Engine.PublishC2BatteryGoHome(this,_batteryHomeEpoch);
    }

    internal bool TryClaimC2BatteryGoHome(long epoch)
    {
        if(epoch!=_batteryHomeEpoch || !_batteryHomeQueued || _batteryHomeClaimed)return false;
        if(!C2BatteryEnergyCritical || !C2BatterySampleFresh || StoredState?.Has(RobotStatusFlag.IsOnCharger)==true ||
            BehaviorManagerOwner?.CurrentReactionTrigger is not null || ActionList.ExternalActionsDisabled)
        {
            _batteryHomeQueued=false;return false;
        }
        _batteryHomeClaimed=true;return true;
    }
}

public sealed partial class CozmoEngine
{
    // A host request, not a native report. QueueDelivery is fenced outside the
    // engine tick, so handing off from the native Wait completion cannot reenter
    // the running behavior's callback or stop it on its own stack.
    internal event Action<EngineRobot,long>? C2BatteryGoHomeRequested;
    internal bool HasC2BatteryGoHomeRecipient=>C2BatteryGoHomeRequested is not null;
    internal void PublishC2BatteryGoHome(EngineRobot owner,long epoch)=>QueueAppDelivery(CaptureAppEvent(C2BatteryGoHomeRequested,owner,epoch));
}
