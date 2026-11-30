using System.Diagnostics;
using Cozmo.Bridge;
using Cozmo.Robot;
using Cozmo.Robot.Animation;
using Xunit;
using Xunit.Abstractions;

namespace Cozmo.Protocol.Tests;

public sealed class C2SpeechExpressionTests(ITestOutputHelper output)
{
    [Fact]
    public void OptInAndExplicitTriggerDoNotNeedModel()
    {
        Assert.DoesNotContain(CozmoC2Settings.SpeechExpressionName, CozmoC2Settings.Baseline.ActiveExtensions);
        Assert.Contains(CozmoC2Settings.SpeechExpressionName, CozmoC2Settings.McpDefaults.ActiveExtensions);
        Assert.Null(SpeechExpression.Choose(false, "I feel happy!", null).Trigger);
        Assert.Equal("CodeLabWin", SpeechExpression.Choose(true, "I'm sad.", "CodeLabWin").Trigger);
        Assert.Equal("explicit", SpeechExpression.Choose(true, "I'm sad.", "CodeLabWin").Reason);
    }

    [Fact]
    public void PinnedModelSelectsIndependentExamplesAndAbstainsOnNeutralSpeech()
    {
        var path = SpeechExpression.FindModelDirectory();
        // Public checkout may not have installed the optional weights; the operator gate does.
        if (path is null)
        {
            Assert.Equal("model-unavailable", SpeechExpression.Choose(true, "Hello.", null).Reason);
            return;
        }
        (string Text, string? Expected)[] cases =
        [
            ("I'm really happy to see you!", "CodeLabHappy"),
            ("Let's celebrate your achievement!", "CodeLabCelebrate"),
            ("I'm curious about what is inside.", "CodeLabCurious"),
            ("I'm so excited for tomorrow!", "CodeLabExcited"),
            ("It's frustrating when nothing works.", "CodeLabFrustrated"),
            ("This is boring. There is nothing to do.", "CodeLabBored"),
            ("That scary noise frightened me!", "CodeLabScaredCozmo"),
            ("That was an unexpected surprise!", "CodeLabSurprise"),
            ("I am very sad and lonely.", "CodeLabUnhappy"),
            ("I won the match!", "CodeLabWin"),
            ("Hmm, I wonder where my cube went?", "CodeLabWondering"), // session 9 holdout
            ("Hello Jim! It's so good to see you!", "CodeLabHappy"),
            ("The red cube is sitting on the table.", null),
            ("I will move to the left.", null),
            ("It is five o'clock.", null),
            ("This is a wooden box.", null),
            ("The cardboard package contains a toy.", null),
            ("There are three books on the shelf.", null)
        ];
        // First call loads the model and computes the exemplar bank once.
        SpeechExpression.Choose(true, cases[0].Text, null);
        var timing = Stopwatch.StartNew();
        var actual = cases.Select(c => SpeechExpression.Choose(true, c.Text, null)).ToArray();
        timing.Stop();
        double mean = timing.Elapsed.TotalMilliseconds / cases.Length;
        for (int i = 0; i < cases.Length; i++)
            output.WriteLine($"{cases[i].Text}: {actual[i]} (expected {cases[i].Expected ?? "none"})");
        var sessionNineDock = SpeechExpression.Choose(true, "Wow, I made it onto my charger! That was hard work!", null);
        output.WriteLine($"Session 9 dock line: {sessionNineDock}");
        Assert.All(SpeechExpression.Examples, e => Assert.Equal(8, e.Sentences.Length));
        output.WriteLine($"Warm CPU inference mean: {mean:F2} ms over {cases.Length} calls");
        Assert.Equal(1, SpeechExpression.DefaultLoads);
        Assert.Equal(cases.Select(c => c.Expected), actual.Select(a => a.Trigger));
        Assert.All(actual, a => Assert.NotNull(a.Similarity));
        Assert.True(mean < 50, $"Warm mean {mean:F2} ms exceeds 50 ms");
    }

    [Fact]
    public void AutomaticCompositionMaintainsShippedGestureAndAddsExactlyOneSpeechEvent()
    {
        var library = AnimationLibrary.Open(Path.Combine(PickupPyramidNativeExecutionTests.Resources(), "assets"));
        foreach (var label in SpeechExpression.Examples)
        {
            var group = library.GetGroup(library.GetAnimationForTrigger(label.Trigger));
            Assert.NotNull(group);
            Assert.NotEmpty(group.Entries);
            foreach (var entry in group.Entries)
            {
                var original = library.GetClip(entry.Name);
                var composed = C2SpeechClip.Compose(original);
                Assert.Equal(original.Name, composed.Name);
                Assert.Equal(original.Keyframes.Where(k => k is not AudioKeyframe), composed.Keyframes.Where(k => k is not AudioKeyframe));
                var speechEvents = composed.Keyframes.OfType<AudioKeyframe>().Where(k => k.EventIds.Contains((long)C2SpeechClip.PlaybackEvent));
                Assert.Single(speechEvents);
                Assert.True(composed.Tracks.HasFlag(AnimationTrack.Audio));
                Assert.All(original.Keyframes, k => Assert.Contains(k, composed.Keyframes));
                Assert.Same(composed, C2SpeechClip.Compose(composed));
            }
        }
    }
}
