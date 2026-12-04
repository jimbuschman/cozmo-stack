namespace Cozmo.Robot;

public sealed partial class EngineRobot
{
    private Vision.ChargerLocalizationReport? _lastC2ChargerLocalization;
    public Vision.ChargerLocalizationReport? LastC2ChargerLocalization =>
        System.Threading.Volatile.Read(ref _lastC2ChargerLocalization);
    internal void RecordC2ChargerLocalization(Vision.ChargerLocalizationReport report) =>
        System.Threading.Volatile.Write(ref _lastC2ChargerLocalization,report);
}
