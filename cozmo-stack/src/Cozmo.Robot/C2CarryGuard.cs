namespace Cozmo.Robot;

public sealed record C2CarryGuardObservation(bool Carrying, string? Note);

public sealed partial class EngineRobot
{
    // The unmarked-load declaration is local to this robot lifetime. It is
    // independent of the native object id and never lies to CarryingComponent.
    private volatile C2CarryGuardObservation _c2CarryGuard = new(false, null);
    // Reporting only: native CarryingComponent stores the carried ObjectID
    // at +8 (SetCarryingObject 0x00633E78..0x00633F0E). Keep the unmarked
    // declaration and firmware animation-mask ownership distinct.
    public C2CarryGuardObservation C2CarryGuard
    {
        get
        {
            var declaration=_c2CarryGuard;
            return declaration with {Carrying=declaration.Carrying||CarryingOwner?.CarriedObjectId is not null};
        }
    }
    public bool C2CarryGuardActive => _c2CarryGuard.Carrying;
    private bool _c2CarryMaskApplied = true;

    internal bool SetC2CarryGuard(CozmoRobot host, bool carrying, string? note, string reason)
    {
        if (!Engine.Options.C2.CarryGuard || Lifetime.Destroying || !ReferenceEquals(Engine.Robot, this)) return false;
        bool changed = C2CarryGuardActive != carrying;
        var observation = new C2CarryGuardObservation(carrying, carrying ? note : null);
        _c2CarryGuard = observation;
        if (!changed && _c2CarryMaskApplied)
        {
            Engine.EmitStackLog($"{CozmoC2Settings.CarryGuardName}: declaration updated: {carrying}; {reason}");
            return true;
        }

        // The native known-object lift-safe constructor ORs bit 2 at
        // 0x00544714..0x00544732, and the movement lock sends DisableAnimTracks
        // at 0x006400D0..0x00640188 (unlock 0x0063FF96). This C2 overlay uses
        // the same firmware animation bit but not an IActionRunner lock:
        // required-track admission, cliff and other reactions remain native.
        // Protect all authored/idle animation lift motion while carrying,
        // including already-buffered animation messages; direct commands are unaffected.
        int discarded = carrying ? host.Animations.Scheduler.Stream.DiscardAnimationLiftMotion() : 0;
        bool sent = host.Motion.SetC2CarryAnimationTrack(this, carrying);
        _c2CarryMaskApplied = sent;
        Engine.EmitStackLog($"{CozmoC2Settings.CarryGuardName}: {(carrying ? "holding" : "released")} animation lift; {reason}; discarded {discarded} buffered lift messages; firmware mask {(sent ? "applied or already locked" : "send failed")}");
        return sent;
    }
}
