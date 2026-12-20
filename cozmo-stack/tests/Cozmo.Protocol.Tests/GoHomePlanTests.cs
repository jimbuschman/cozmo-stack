using Cozmo.Bridge;
using Cozmo.Room;
using Xunit;

namespace Cozmo.Protocol.Tests;

/// <summary>docs/go-home-plan.md, step by step, on the sequence that runs it (GoHomePlan) with scripted robot steps.</summary>
public class GoHomePlanTests
{
    private sealed class Fake : IGoHomeSteps
    {
        public readonly List<string> Calls = [];
        public bool Charger;
        public Queue<string?> Placement = new(), Look = new(), Drive = new(), Staging = new();
        public Queue<GoHomeMount> Mount = new();
        public Queue<GoHomeCliff?> Cliff = new();
        public readonly object FactsObject = new { camera = "auto", brightness = 30 };
        public bool OnCharger { get { Calls.Add("contacts"); return Charger; } }
        public string? NotPlaced() { Calls.Add("placed?"); return Placement.Count > 0 ? Placement.Dequeue() : null; }
        public Task<string?> LookOnceAsync() { Calls.Add("look-once"); return Task.FromResult(Look.Count > 0 ? Look.Dequeue() : null); }
        public Task<string?> DriveToStagingAsync() { Calls.Add("staging"); return Task.FromResult(Drive.Count > 0 ? Drive.Dequeue() : null); }
        public Task<string?> LookAtStagingAsync() { Calls.Add("look-at-staging"); return Task.FromResult(Staging.Count > 0 ? Staging.Dequeue() : null); }
        public Task<GoHomeMount> DockFromMarkerAsync()
        {
            Calls.Add("mount");
            var m = Mount.Count > 0 ? Mount.Dequeue() : new GoHomeMount(true, false, "seated");
            if (m.Docked) Charger = true;
            return Task.FromResult(m);
        }
        public Task<GoHomeCliff?> WaitOutCliffAsync() { Calls.Add("cliff?"); return Task.FromResult(Cliff.Count > 0 ? Cliff.Dequeue() : null); }
        public object Facts() => FactsObject;
        public object? PlannerContext => null;
        public void Stage(string detail) { }
        public IEnumerable<string> Moves => Calls.Where(c => c is "look-once" or "staging" or "look-at-staging" or "mount");
    }

    private static Task<GoHomeOutcome> Run(Fake f) => GoHomePlan.RunAsync(f, CancellationToken.None);

    [Fact]
    public void Step2_already_on_the_charger_is_docked_without_moving()
    {
        var f = new Fake { Charger = true };
        var o = Run(f).Result;
        Assert.True(o.Docked);
        Assert.Empty(f.Moves);
    }

    [Fact]
    public void Steps_4_5_6_placed_he_stages_looks_and_docks_from_the_marker()
    {
        var f = new Fake();
        var o = Run(f).Result;
        Assert.True(o.Docked);
        Assert.Equal(["staging", "look-at-staging", "mount"], f.Moves);
    }

    [Fact]
    public void Step3_unsure_he_looks_once_then_stages()
    {
        var f = new Fake(); f.Placement.Enqueue("unsure where he is (sigma 400 mm)");
        var o = Run(f).Result;
        Assert.True(o.Docked);
        Assert.Equal(["look-once", "staging", "look-at-staging", "mount"], f.Moves);
    }

    [Fact]
    public void Step3_still_lost_after_one_look_reports_lost_with_the_facts_and_does_not_move_on()
    {
        var f = new Fake(); f.Placement.Enqueue("no room position"); f.Look.Enqueue("looked all the way round once: charger not seen");
        var o = Run(f).Result;
        Assert.Equal("lost", o.Kind);
        Assert.Same(f.FactsObject, o.Facts);
        Assert.Equal(["look-once"], f.Moves);
    }

    [Fact]
    public void Step4_not_reaching_the_staging_spot_is_a_try_and_he_goes_back_for_it()
    {
        var f = new Fake();
        for (int i = 0; i < 3; i++) f.Drive.Enqueue($"staging spot not reached: bump {i}");
        var o = Run(f).Result;
        Assert.Equal("tries-used", o.Kind);
        Assert.Equal(["staging", "staging", "staging"], f.Moves);
        Assert.Equal(3, o.Tries.Count);
    }

    [Fact]
    public void Step5_not_seen_at_the_staging_spot_is_reported_and_never_backed_onto()
    {
        var f = new Fake(); f.Staging.Enqueue("looked straight ahead and 25 and 50 deg either side");
        var o = Run(f).Result;
        Assert.Equal("not-seen", o.Kind);
        Assert.DoesNotContain("mount", f.Moves);
        Assert.Same(f.FactsObject, o.Facts);
    }

    [Fact]
    public void Step6_every_missed_marker_dock_goes_back_to_the_staging_spot_and_looks_again()
    {
        var f = new Fake();
        f.Mount.Enqueue(new(false, false, "timed out re-observing charger"));
        f.Mount.Enqueue(new(false, false, "missed the ramp"));
        var o = Run(f).Result;
        Assert.True(o.Docked);
        Assert.Equal(["staging", "look-at-staging", "mount", "staging", "look-at-staging", "mount", "staging", "look-at-staging", "mount"], f.Moves);
    }

    [Fact]
    public void No_back_on_ever_happens_except_right_after_the_marker_was_seen_from_the_staging_spot()
    {
        var f = new Fake();
        f.Drive.Enqueue("blocked"); f.Mount.Enqueue(new(false, false, "bump")); f.Staging.Enqueue(null); f.Staging.Enqueue("not seen");
        Run(f).Wait();
        var moves = f.Moves.ToList();
        for (int i = 0; i < moves.Count; i++)
            if (moves[i] == "mount") Assert.True(i >= 2 && moves[i - 1] == "look-at-staging" && moves[i - 2] == "staging", string.Join(",", moves));
    }

    [Fact]
    public void Step7_a_cliff_whose_reaction_seats_him_is_docked_and_one_that_stays_is_reported_without_moving()
    {
        var seated = new Fake(); seated.Cliff.Enqueue(new GoHomeCliff(true, "seated by the cliff reaction's back-up"));
        Assert.True(Run(seated).Result.Docked);
        Assert.Empty(seated.Moves);
        var stuck = new Fake(); stuck.Cliff.Enqueue(new GoHomeCliff(false, "a cliff was still detected after 20 s"));
        var o = Run(stuck).Result;
        Assert.Equal("cliff", o.Kind);
        Assert.Empty(stuck.Moves);
    }

    [Fact]
    public void Step8_after_three_missed_tries_he_reports_each_try_and_the_camera_facts()
    {
        var f = new Fake();
        for (int i = 0; i < 3; i++) f.Mount.Enqueue(new(false, false, $"miss {i}"));
        var o = Run(f).Result;
        Assert.Equal("tries-used", o.Kind);
        Assert.Equal(3, f.Moves.Count(m => m == "mount"));
        Assert.Equal(["marker dock missed: miss 0", "marker dock missed: miss 1", "marker dock missed: miss 2"], o.Tries);
        Assert.Same(f.FactsObject, o.Facts);
    }

    [Fact]
    public void A_mount_the_robot_or_caller_ended_stops_the_trip()
    {
        var f = new Fake(); f.Mount.Enqueue(new(false, true, "robot owner retired"));
        Assert.Equal("aborted", Run(f).Result.Kind);
        Assert.Single(f.Moves, m => m == "mount");
    }

    [Fact]
    public void The_plan_numbers()
    {
        Assert.Equal(170, CozmoBridge.StagingMm);
        Assert.Equal(new double[] { 0, 25, -25, -50, 50 }, CozmoBridge.StagingLookDeg);
        Assert.Equal(3, GoHomePlan.Tries);
        Assert.Equal(RoomLocalizer.UncertainPosMm, CozmoBridge.LostSigmaMm);
    }
}
