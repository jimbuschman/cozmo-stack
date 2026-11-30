using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using Cozmo.Robot.Behavior;

namespace Cozmo.Bridge;

// Host-only C2 policy, not a recovered engine classifier. The shipped trigger names
// are in assets/animationGroupMaps/AnimationTriggerMap.json; the speech action
// still uses its native canned-trigger/mood selection path.
internal sealed class SpeechExpression : IDisposable
{
    internal const string Revision = "c9745ed1d9f207416be6d2e6f8de32d1f16199bf";
    internal const string ModelFile = "model_quint8_avx2.onnx";
    // Conservative host-policy thresholds: absolute cosine plus separation from both
    // the next emotion and neutral examples, calibrated on a small offline corpus.
    internal const float MinimumSimilarity = 0.52f;
    internal const float MinimumMargin = 0.10f;
    internal const int MaxTokens = 128;
    private readonly InferenceSession session;
    private readonly BertTokenizer tokenizer;
    private readonly (AnimationTrigger Trigger, float[][] Vectors)[] examples;
    private readonly float[][] neutral;
    private readonly object gate = new();

    internal sealed record Decision(string? Trigger, float? Similarity, float? Margin, string Reason);
    // Examples describe expressions (rather than an arbitrary sentiment score).
    internal static readonly (AnimationTrigger Trigger, string[] Sentences)[] Examples =
    [
        (AnimationTrigger.CodeLabHappy, ["I'm so happy to see you!", "You make me smile.", "I feel wonderful today.", "It is lovely spending time together.", "Seeing you brightens my day.", "I am delighted to be here.", "This makes me cheerful.", "I am glad we are friends."]),
        (AnimationTrigger.CodeLabCelebrate, ["Congratulations! What an achievement!", "Let's celebrate this special occasion!", "Hooray, we did it!", "Three cheers for your success!", "We should throw a party for this.", "Cheers to a job well done!", "Time for a celebration.", "Bravo, that is worth celebrating!"]),
        (AnimationTrigger.CodeLabCurious, ["I wonder how that works.", "I want to know what is in there.", "I'm curious to find out more.", "How does this machine work?", "What happens if I try this?", "Let me investigate what is hidden inside.", "I am interested in learning about that.", "Can you show me how it works?"]),
        (AnimationTrigger.CodeLabWondering, ["Where is that cube hiding?", "I cannot remember where I left the cube.", "I wonder what happened to my toy.", "Let me think, where was it last?", "Did somebody move the power cube somewhere?", "Maybe it is hiding somewhere.", "I am trying to remember where I put it.", "What could be the reason for that?"]),
        (AnimationTrigger.CodeLabExcited, ["I'm so excited, I can hardly wait!", "This is going to be amazing!", "I can't wait to get started!", "I am eager to see what happens next!", "I am thrilled about our plans!", "This adventure is going to be great!", "I can hardly contain my enthusiasm!", "I am looking forward to this!"]),
        (AnimationTrigger.CodeLabFrustrated, ["This is frustrating, nothing is working.", "Argh, I keep making the same mistake.", "I'm annoyed that I can't do it.", "Why will this not cooperate?", "Ugh, this is getting on my nerves.", "I keep trying and it still fails.", "I am irritated by this problem.", "I cannot get this to work!"]),
        (AnimationTrigger.CodeLabBored, ["I'm bored, there's nothing to do.", "This is so tedious and dull.", "I'm tired of doing the same boring thing.", "Nothing interesting is happening.", "I wish something would happen.", "I am weary of waiting around.", "This routine is getting monotonous.", "I need something interesting to do."]),
        (AnimationTrigger.CodeLabScaredCozmo, ["I'm scared of that scary noise.", "That frightens me.", "Oh no, I'm terrified!", "Help, I am frightened!", "I am afraid of the dark.", "That is making me nervous and scared.", "I want to hide from that monster.", "Please make the frightening sound stop."]),
        (AnimationTrigger.CodeLabSurprise, ["Wow, what a surprise!", "I didn't expect that to happen!", "Whoa, that came out of nowhere!", "Well, I never saw that coming!", "Wait, how did that happen?", "Oh my, that is astonishing!", "I am amazed by that sudden change.", "That startled me!"]),
        (AnimationTrigger.CodeLabUnhappy, ["I'm sad and disappointed.", "I feel lonely and unhappy.", "That makes me feel miserable.", "I feel down today.", "I miss my friend and feel alone.", "I am upset that you are leaving.", "My heart feels heavy.", "I wish things were not so sad."]),
        (AnimationTrigger.CodeLabWin, ["I won the game!", "Victory! I'm the winner!", "I beat my opponent and came first.", "I finished in first place!", "The victory is mine!", "I scored the winning point.", "I am the champion!", "I defeated the other player."])
    ];
    private static readonly string[] NeutralExamples =
    [
        "The cube is on the table.", "The clock says three thirty.", "There are two objects in front of me.",
        "I am going to turn left.", "The weather is cloudy.", "Please put the charger here.",
        "My name is Cozmo.", "I'll go to the other side of the room."
    ];

    private static int defaultLoads;
    internal static int DefaultLoads => Volatile.Read(ref defaultLoads);
    private static readonly Lazy<SpeechExpression?> Default = new(() =>
    {
        string? path = FindModelDirectory();
        if (path is null) return null;
        Interlocked.Increment(ref defaultLoads);
        return new SpeechExpression(path);
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static string? FindModelDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("COZMO_SPEECH_EXPRESSION_MODEL");
        var installed = Path.Combine(AppContext.BaseDirectory, "speech-expression-model");
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "huggingface", "hub", "models--sentence-transformers--all-MiniLM-L6-v2", "snapshots", Revision);
        foreach (string? path in new[] { configured, installed, cache })
            if (path != null && File.Exists(Path.Combine(path, "vocab.txt")) &&
                (File.Exists(Path.Combine(path, ModelFile)) || File.Exists(Path.Combine(path, "onnx", ModelFile))))
                return path;
        return null;
    }

    public SpeechExpression(string path)
    {
        var filename = Path.Combine(path, ModelFile);
        if (!File.Exists(filename)) filename = Path.Combine(path, "onnx", ModelFile);
        tokenizer = BertTokenizer.Create(Path.Combine(path, "vocab.txt"), new BertOptions { LowerCaseBeforeTokenization = true });
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = 2,
            InterOpNumThreads = 1
        };
        session = new InferenceSession(filename, options);
        try
        {
            examples = Examples.Select(pair => (pair.Trigger, pair.Sentences.Select(Embed).ToArray())).ToArray();
            neutral = NeutralExamples.Select(Embed).ToArray();
        }
        catch { session.Dispose(); throw; }
    }

    internal static Decision Choose(bool enabled, string text, string? explicitTrigger)
    {
        if (!enabled) return new(explicitTrigger, null, null, "disabled");
        if (explicitTrigger != null) return new(explicitTrigger, null, null, "explicit");
        try
        {
            return Default.Value?.Classify(text) ?? new(null, null, null, "model-unavailable");
        }
        catch (Exception e) when (e is OnnxRuntimeException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(null, null, null, "model-error: " + e.GetType().Name);
        }
    }

    internal Decision Classify(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(null, null, null, "empty");
        lock (gate)
        {
            var vector = Embed(text);
            var ranked = examples.Select(e => (e.Trigger, Score: e.Vectors.Max(v => Dot(v, vector))))
                .OrderByDescending(e => e.Score).ToArray();
            float margin = ranked[0].Score - Math.Max(ranked[1].Score, neutral.Max(v => Dot(v, vector)));
            bool selected = ranked[0].Score >= MinimumSimilarity && margin >= MinimumMargin;
            return new(selected ? ranked[0].Trigger.ToString() : null,
                ranked[0].Score, margin, selected ? "classified" : "low-confidence");
        }
    }

    private float[] Embed(string text)
    {
        var ids = tokenizer.EncodeToIds(text, MaxTokens, true, out _, out _, true, true).Select(i => (long)i).ToArray();
        int length = ids.Length;
        int[] shape = [1, length];
        var input = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(Enumerable.Repeat(1L, length).ToArray(), shape)),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[length], shape))
        };
        using var output = session.Run(input);
        var tokens = output.First(v => v.Name == "last_hidden_state").AsTensor<float>();
        int dimensions = tokens.Dimensions[2];
        var pooled = new float[dimensions];
        for (int i = 0; i < length; i++)
            for (int j = 0; j < dimensions; j++)
                pooled[j] += tokens[0, i, j] / length;
        float norm = MathF.Sqrt(Dot(pooled, pooled));
        if (norm > 0)
            for (int j = 0; j < dimensions; j++) pooled[j] /= norm;
        return pooled;
    }

    private static float Dot(float[] left, float[] right)
    {
        float sum = 0;
        for (int i = 0; i < left.Length; i++) sum += left[i] * right[i];
        return sum;
    }

    public void Dispose() => session.Dispose();
}
