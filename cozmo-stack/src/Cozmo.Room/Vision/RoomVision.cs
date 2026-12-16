namespace Cozmo.Room.Vision;

/// <summary>What one processed frame did.</summary>
public sealed record VisionStep(string Outcome, int Features, int? KeyframeAdded = null, int? MatchedKeyframe = null,
    HeadingMatch? Heading = null, PoseMatch? Pose = null, bool Fused = false, int Candidates = 0);

/// <summary>
/// The keyframe loop for one still camera frame. Localized: match nearby keyframes and correct heading (compass)
/// or pose (floor), then add a keyframe if this view is new. Uncertain: correct only. Lost: match every keyframe
/// and offer each full-pose match as a rejoin candidate; the localizer's rejoin rule decides.
/// Callers give only frames taken while robot and head were still.
/// </summary>
public sealed class RoomVision
{
    private readonly RoomLocalizer localizer;
    private readonly KeyframeStore keyframes;

    public RoomVision(RoomLocalizer localizer, KeyframeStore keyframes)
    {
        this.localizer = localizer; this.keyframes = keyframes;
        localizer.Attach(keyframes);
    }

    public const double CompassMaxMm = 100;
    public const double MatchPosFloorMm = 15, MatchYawFloorDeg = 1.0;
    public const int MaxRelocCandidatesPerFrame = 3;
    /// <summary>
    /// Floor points a lost robot's match needs to become a rejoin candidate. Replay of two robot sessions
    /// (2026-12-14, cozmo-conformance room --replay): matches with 8-14 floor points agreed with the nearby consensus
    /// 21-29% of the time, 15+ 61-76%. The thin ones were over half of all matches and crowded out the good ones.
    /// Corrections while localized keep VisualCompass.MinFloorInliers: they are gated against his estimate.
    /// </summary>
    public const int RelocMinFloorInliers = 15;

    public VisionStep Process(DateTimeOffset at, uint origin, Pose2 engineAtFrame, double head, Feature[] features)
    {
        if (features.Length < KeyframeStore.MinFeatures) return new("too few features", features.Length);
        var cur = localizer.Current;
        var state = localizer.Snapshot().State;
        var step = cur is { } c && state != RoomLocalization.Lost
            ? Correct(at, origin, engineAtFrame, head, features, c.Pose)
            : Relocalize(at, origin, engineAtFrame, head, features);
        // Every new view is saved, sure or not (robot sessions 2026-12-15: saved only within 6 cm, the map never grew
        // past the charger). Each keeps the uncertainty it was filed with; the pose graph moves it when he recognises
        // a place. While lost it is filed in the floating segment and compared only with that segment's views.
        if (localizer.ViewPose(origin, engineAtFrame) is { } vp)
        {
            bool floating = vp.Floating;
            var floatIds = localizer.FloatingIds(); // never call the localizer under the store's lock
            var added = keyframes.TryAdd(vp.Pose, vp.SigmaPos, vp.SigmaYaw, head, at, features, k => floatIds.Contains(k.Id) == floating);
            if (added is not null)
            {
                localizer.ViewAdded(added.Id, at, origin, engineAtFrame);
                step = step with { KeyframeAdded = added.Id, Outcome = step.Outcome + (floating ? "; view added (floating)" : "; keyframe added") };
            }
        }
        return step;
    }

    private VisionStep Correct(DateTimeOffset at, uint origin, Pose2 engine, double head, Feature[] features, Pose2 pose)
    {
        var floatIds = localizer.FloatingIds();
        foreach (var k in keyframes.Near(pose, head, among: k => !floatIds.Contains(k.Id)))
        {
            var matches = Features.Match(k.Features, features);
            if (VisualCompass.Floor(k.Features, k.HeadAngle, features, head, matches) is { } floor)
            {
                var measured = k.RoomPose.Compose(floor.Relative);
                double ep = floor.RmsMm + MatchPosFloorMm, ey = MatchYawFloorDeg * Math.PI / 180;
                double sp = Math.Sqrt(k.SigmaPosMm * k.SigmaPosMm + ep * ep);
                double sy = Math.Sqrt(k.SigmaYawRad * k.SigmaYawRad + ey * ey);
                bool fused = localizer.VisualFix(at, origin, engine, measured, sp, sy, "keyframe-pose",
                    FormattableString.Invariant($"keyframe {k.Id}: {floor.Inliers}/{floor.Candidates} floor points, rms {floor.RmsMm:F0} mm"),
                    k.Id, floor.Relative, ep, ey);
                return new(fused ? "pose fix" : "pose fix refused", features.Length, MatchedKeyframe: k.Id, Pose: floor, Fused: fused);
            }
            double dist = k.RoomPose.DistanceTo(pose);
            if (dist > CompassMaxMm) continue;
            if (VisualCompass.Heading(k.Features, k.HeadAngle, features, head, matches) is { } h)
            {
                // Parallax: at 1 m a sideways offset of dist mm bends bearings by about dist/1000 rad.
                double matchDeg = h.RmsDeg / Math.Sqrt(h.Inliers) + MatchYawFloorDeg * 0.5;
                double ey = Math.Sqrt(Math.Pow(matchDeg * Math.PI / 180, 2) + Math.Pow(dist / 1000, 2));
                double sy = Math.Sqrt(k.SigmaYawRad * k.SigmaYawRad + ey * ey);
                var measured = new Pose2(pose.X, pose.Y, Pose2.Wrap(k.RoomPose.Theta + h.YawRad));
                bool fused = localizer.VisualFix(at, origin, engine, measured, double.PositiveInfinity, sy, "keyframe-heading",
                    FormattableString.Invariant($"keyframe {k.Id}: {h.Inliers}/{h.Matches} bearings agree, rms {h.RmsDeg:F2} deg"),
                    k.Id, k.RoomPose.Inverse().Compose(measured), 0, ey);
                return new(fused ? "heading fix" : "heading fix refused", features.Length, MatchedKeyframe: k.Id, Heading: h, Fused: fused);
            }
        }
        return new("no keyframe match", features.Length);
    }

    private VisionStep Relocalize(DateTimeOffset at, uint origin, Pose2 engine, double head, Feature[] features)
    {
        var found = new List<(Keyframe K, PoseMatch P)>();
        var floatIds = localizer.FloatingIds();
        foreach (var k in keyframes.All())
        {
            if (Math.Abs(k.HeadAngle - head) > 0.3 || floatIds.Contains(k.Id)) continue;
            if (VisualCompass.Floor(k.Features, k.HeadAngle, features, head) is { Inliers: >= RelocMinFloorInliers } floor) found.Add((k, floor));
        }
        int offered = 0;
        foreach (var (k, floor) in found.OrderByDescending(f => f.P.Inliers).Take(MaxRelocCandidatesPerFrame))
        {
            var measured = k.RoomPose.Compose(floor.Relative);
            double ep = floor.RmsMm + MatchPosFloorMm, ey = MatchYawFloorDeg * Math.PI / 180;
            double sp = Math.Sqrt(k.SigmaPosMm * k.SigmaPosMm + ep * ep);
            double sy = Math.Sqrt(k.SigmaYawRad * k.SigmaYawRad + ey * ey);
            localizer.VisualFix(at, origin, engine, measured, sp, sy, $"keyframe {k.Id}",
                FormattableString.Invariant($"keyframe {k.Id} ({floor.Inliers} floor points)"), k.Id, floor.Relative, ep, ey);
            offered++;
        }
        return new(offered == 0 ? "lost: no keyframe matched" : $"lost: offered {offered} keyframe matches", features.Length, Candidates: offered);
    }
}
