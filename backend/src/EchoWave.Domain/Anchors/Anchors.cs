using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;

namespace EchoWave.Domain.Anchors;

/// <summary>The anchor rules (LLD 3.2 and 9.4, with DECISIONS 36: anchors may be any frames).</summary>
public static class AnchorRules
{
    /// <summary>At least two anchors, anywhere in the loop.</summary>
    public const int MinimumAnchors = 2;

    /// <summary>Sorted, distinct anchors: at least two, each a frame of the loop.</summary>
    public static IReadOnlyList<int> Validate(int frameCount, IEnumerable<int> anchors)
    {
        if (frameCount < CineLoop.MinFrames)
        {
            throw DomainException.Invalid($"A cine loop needs at least {CineLoop.MinFrames} frames.");
        }

        var sorted = anchors.Distinct().Order().ToList();
        var outside = sorted.Where(anchor => anchor < 0 || anchor >= frameCount).ToList();
        if (outside.Count > 0)
        {
            throw DomainException.Invalid(
                $"Anchors must be frames 0 to {frameCount - 1}.",
                new Dictionary<string, object?> { ["outside"] = outside });
        }

        if (sorted.Count < MinimumAnchors)
        {
            throw DomainException.Invalid($"A cine loop needs at least {MinimumAnchors} anchors.");
        }

        return sorted;
    }

    /// <summary>A proposal stays within 20% of the frames, and never below two: 20 frames allow 4 anchors.</summary>
    public static int MaxProposed(int frameCount) => Math.Max(MinimumAnchors, frameCount / 5);
}

/// <summary>
/// Proposes anchors from change scores (DECISIONS 36, replacing LLD 3.2's first-and-last rule). The scores come from the
/// inference service (POST /v1/change-scores): each frame's share of the loop's change against the previous frame
/// (optical-flow motion and 1 − SSIM, equal weight; DECISIONS 31), frame 0 at 0. The loop gets one anchor per
/// <see cref="FramesPerAnchor"/> frames (at least two, at most 20% of the frames), each in the middle of an equal share
/// of the loop's change: with k anchors, where the change built up crosses 1/2k, 3/2k, … . A still loop gets evenly
/// spaced anchors. On every CAMUS validation and test loop this placement, with one-sided frames scored by the overlap
/// of their track and the U-Net mask, needed the least work and missed no bad frame (DECISIONS, "Where the anchors go").
/// </summary>
public static class AnchorProposal
{
    /// <summary>One anchor per this many frames: CAMUS half cycles (11 to 30 frames) get 2 or 3.</summary>
    public const int FramesPerAnchor = 10;

    /// <summary>How many anchors a loop of this length gets.</summary>
    public static int Count(int frameCount) =>
        Math.Clamp((int)Math.Ceiling(frameCount / (double)FramesPerAnchor), AnchorRules.MinimumAnchors, AnchorRules.MaxProposed(frameCount));

    public static IReadOnlyList<int> Propose(IReadOnlyList<double> changeScores)
    {
        var count = changeScores.Count;
        if (count < CineLoop.MinFrames)
        {
            throw DomainException.Invalid($"A cine loop needs at least {CineLoop.MinFrames} frames.");
        }

        if (changeScores.Any(score => double.IsNaN(score) || score < 0))
        {
            throw DomainException.Invalid("Change scores must be 0 or more.");
        }

        var k = Count(count);
        var total = changeScores.Sum();
        if (total <= 0)
        {
            return Even(count, k);
        }

        var built = new double[count];
        var sum = 0.0;
        for (var frame = 0; frame < count; frame++)
        {
            sum += changeScores[frame];
            built[frame] = sum / total;
        }

        var anchors = new List<int>();
        for (var j = 0; j < k; j++)
        {
            var target = (2.0 * j + 1) / (2.0 * k);
            var frame = Array.FindIndex(built, value => value >= target);
            frame = frame < 0 ? count - 1 : frame;
            frame = Math.Min(Math.Max(frame, anchors.Count > 0 ? anchors[^1] + 1 : 0), count - 1); // distinct and in order
            anchors.Add(frame);
        }

        var distinct = anchors.Distinct().Order().ToList();
        return distinct.Count >= AnchorRules.MinimumAnchors ? distinct : Even(count, k);
    }

    /// <summary>The middles of k equal parts of the loop: 18 frames and 2 anchors give frames 4 and 13.</summary>
    public static IReadOnlyList<int> Even(int frameCount, int? anchors = null)
    {
        var k = anchors ?? Count(frameCount);
        return Enumerable.Range(0, k).Select(j => Math.Min(frameCount - 1, (2 * j + 1) * frameCount / (2 * k))).Distinct().Order().ToList();
    }

    /// <summary>The change inside an interval: the change scores of its frames after the first.</summary>
    public static double Change(IReadOnlyList<double> changeScores, FrameInterval interval)
    {
        var sum = 0.0;
        for (var frame = interval.Start + 1; frame <= interval.End; frame++)
        {
            sum += changeScores[frame];
        }

        return sum;
    }
}
