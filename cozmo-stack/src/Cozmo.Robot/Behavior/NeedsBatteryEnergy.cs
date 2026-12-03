namespace Cozmo.Robot.Behavior;

public sealed partial class NeedsManager
{
    // The 0x00695C9C..0x00695CEC native Update cadence remains in place for
    // Repair/Play, device writes and regular 0x62 reports. C2 samples Energy
    // each fresh F0 in real/unpaused mode; bracket transitions use the same
    // native 0x0069CEA4 / 0x00695958 / 0x0069383C state and publication path.
    private void UpdateC2BatteryEnergy(float now)
    {
        if(HostEngine is not { } engine || !engine.Options.C2.EnergyBattery ||
            engine.Robot is not { } owner || !ReferenceEquals(engine.Needs,this))return;
        if(!_robotConnected || !NativeLevelsLoaded || _needPaused[(int)NeedId.Energy])
        {owner.ResetC2BatteryEnergyInput();return;}
        if(!owner.TryUpdateC2BatteryEnergy(now,out float level))return;
        var prior=State.GetNeedBracket(NeedId.Energy);
        SetPrevNeedsBrackets();
        State.SetNeedLevel(NeedId.Energy,level);
        var current=State.GetNeedBracket(NeedId.Energy);
        if(current!=prior)
        {
            DetectBracketChanges(nowOverride:now);
            SendNeedsStateToGame(NeedsActionId.NoAction);
        }
        if(current!=NeedBracketId.Critical)owner.ResetC2BatteryHomingEpisode();
    }
}
