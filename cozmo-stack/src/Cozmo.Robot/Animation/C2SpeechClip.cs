namespace Cozmo.Robot.Animation;

// Operator-approved C2:speech-expression host composition, never used for
// explicit triggers or native callers. Native standard SayText inserts
// event 0xBF0BACE1 at time zero (0x00561636..0x005616D4).
internal static class C2SpeechClip
{
    internal const uint PlaybackEvent = 0xBF0BACE1;

    internal static AnimationClip Compose(AnimationClip source)
    {
        if (source.Keyframes.OfType<AudioKeyframe>().Any(key =>
            key.EventIds.Length == 1 && unchecked((uint)key.EventIds[0]) == PlaybackEvent))
            return source;
        var speech = new AudioKeyframe(0, [PlaybackEvent], 1f, [1f], false);
        return new AnimationClip
        {
            Name = source.Name,
            IsLive = source.IsLive,
            Keyframes = new Keyframe[] { speech }.Concat(source.Keyframes).OrderBy(key => key.TriggerTimeMs).ToArray(),
            Tracks = source.Tracks | AnimationTrack.Audio,
            DurationMs = Math.Max(source.DurationMs, speech.EndTimeMs),
            LoadTruncated = source.LoadTruncated
        };
    }
}
