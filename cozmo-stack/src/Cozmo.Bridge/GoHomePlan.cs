namespace Cozmo.Bridge;

/// <summary>
/// The robot-facing steps of go-home, one per step of docs/go-home-plan.md (approved by the operator 2026-12-20). The
/// sequence that calls them is <see cref="GoHomePlan.RunAsync"/>; the bridge supplies the robot, tests supply fakes.
/// </summary>
internal interface IGoHomeSteps
{
    /// <summary>Step 2 (and every check for success): are the charger contacts closed?</summary>
    bool OnCharger { get; }
    /// <summary>Step 2: null when he is placed well enough to drive to the staging spot; otherwise why not.</summary>
    string? NotPlaced();
    /// <summary>Step 3: one look all the way round where he stands. Null when it placed him; otherwise what it found.</summary>
    Task<string?> LookOnceAsync();
    /// <summary>Step 4: drive to the staging spot. Null when he is there, facing the charger; otherwise why not.</summary>
    Task<string?> DriveToStagingAsync();
    /// <summary>Step 5: at the staging spot, look straight ahead then 25 and 50 deg either side. Null when the marker is seen.</summary>
    Task<string?> LookAtStagingAsync();
    /// <summary>Step 6: the engine's own mount from the staging spot. <c>Abort</c>: the robot or the caller ended it.</summary>
    Task<GoHomeMount> DockFromMarkerAsync();
    /// <summary>Step 7: wait out a cliff stop. Null when there was none or it cleared.</summary>
    Task<GoHomeCliff?> WaitOutCliffAsync();
    /// <summary>Camera, light and position facts for every report (rule 6).</summary>
    object Facts();
    /// <summary>The planner's view around the start and goal of the last drive the planner refused, if any.</summary>
    object? PlannerContext { get; }
    void Stage(string detail);
}

internal sealed record GoHomeMount(bool Docked, bool Abort, string Detail);
internal sealed record GoHomeCliff(bool Docked, string Detail);

/// <summary>How a go-home ended. <c>Kind</c>: docked, lost, not-seen, cliff, aborted or tries-used.</summary>
internal sealed record GoHomeOutcome(string Kind, string Detail, IReadOnlyList<string> Tries, object? Facts, object? PlannerContext)
{
    public bool Docked => Kind == "docked";
}

internal static class GoHomePlan
{
    /// <summary>Step 8: tries before reporting. A try ends at the staging spot unreached or at a missed marker dock.</summary>
    internal const int Tries = 3;

    /// <summary>
    /// Steps 2-8 of docs/go-home-plan.md (step 1, getting ready, is the caller's: reactions held, camera set). The map is
    /// used only to reach the staging spot; he backs on only through the marker mount, and only after he has seen the
    /// marker from the staging spot. Every failure of a try goes back to the staging spot; anything else is reported.
    /// </summary>
    internal static async Task<GoHomeOutcome> RunAsync(IGoHomeSteps s, CancellationToken token, int tries = Tries)
    {
        var missed = new List<string>();
        GoHomeOutcome End(string kind, string detail) => new(kind, detail, missed.ToArray(), s.Facts(), s.PlannerContext);
        for (int attempt = 1; attempt <= tries; attempt++)
        {
            token.ThrowIfCancellationRequested();
            // Step 7: a cliff stop on the way (a missed back-on drives forward off the ramp) is waited out first.
            if (await s.WaitOutCliffAsync().ConfigureAwait(false) is { } cliff)
                return cliff.Docked ? End("docked", cliff.Detail) : End("cliff", cliff.Detail);
            // Step 2: where am I?
            if (s.OnCharger) return End("docked", attempt == 1 ? "already on the charger" : "charger contacts observed");
            if (missed.Count > 0) s.Stage($"back to the staging spot (try {attempt} of {tries}) after: {missed[^1]}");
            if (s.NotPlaced() is { } unsure)
            {
                // Step 3: lost, one look.
                s.Stage(unsure + ": one look round for the charger and places he knows");
                if (await s.LookOnceAsync().ConfigureAwait(false) is { } lost) return End("lost", $"{unsure}; {lost}");
            }
            // Step 4: the staging spot.
            if (await s.DriveToStagingAsync().ConfigureAwait(false) is { } notThere) { missed.Add(notThere); continue; }
            // Step 5: stop and look. Not seen from here is reported, never docked blind.
            if (await s.LookAtStagingAsync().ConfigureAwait(false) is { } notSeen)
                return End("not-seen", "at the staging spot, charger not seen: " + notSeen);
            // Step 6: dock from the marker.
            s.Stage("charger seen from the staging spot: docking from the marker");
            var mount = await s.DockFromMarkerAsync().ConfigureAwait(false);
            if (mount.Docked || s.OnCharger) return End("docked", "docked from the marker");
            if (mount.Abort) return End("aborted", mount.Detail);
            missed.Add("marker dock missed: " + mount.Detail);
        }
        if (await s.WaitOutCliffAsync().ConfigureAwait(false) is { Docked: true } seated) return End("docked", seated.Detail);
        if (s.OnCharger) return End("docked", "charger contacts observed");
        // Step 8: report.
        return End("tries-used", $"not docked after {tries} tries from the staging spot; last: {missed[^1]}");
    }
}
