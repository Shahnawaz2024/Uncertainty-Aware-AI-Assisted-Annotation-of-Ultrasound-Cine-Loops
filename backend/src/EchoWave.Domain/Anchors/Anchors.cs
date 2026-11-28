using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;

namespace EchoWave.Domain.Anchors;

/// <summary>The anchor rules of LLD 3.2 and 9.4.</summary>
public static class AnchorRules
{
    /// <summary>The first and last frames are always anchors.</summary>
    public const int MinimumAnchors = 2;

    /// <summary>Sorted, distinct anchors. The first and last frames must be among them (TC-EW-KF02).</summary>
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

        if (!sorted.Contains(0) || !sorted.Contains(frameCount - 1))
        {
            throw DomainException.Invalid(
                $"The first and last frames (0 and {frameCount - 1}) are always anchors and cannot be removed.");
        }

        return sorted;
    }

    /// <summary>A proposal stays within 20% of the frames, and never below the two ends: 20 frames allow 4 anchors.</summary>
    public static int MaxProposed(int frameCount) => Math.Max(MinimumAnchors, frameCount / 5);
}

/// <summary>
/// Proposes anchors from change scores (LLD 3.2). The scores come from the inference service (POST /v1/change-scores):
/// frame i against frame i − 1 after downsampling to 128 x 128 and blurring, from optical-flow motion and 1 − SSIM
/// with equal weight (brief M7; DECISIONS.md), with frame 0 at 0. Starting from the first and last frames, an interval
/// holding more than 25% of the total change gets an extra anchor where half of its change has built up, the interval
/// with the most change first, while the anchors stay within 20% of the frames.
/// </summary>
public static class AnchorProposal
{
    /// <summary>An interval holding more than this share of the total change gets an extra anchor.</summary>
    public const double SplitShare = 0.25;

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

        var anchors = new SortedSet<int> { 0, count - 1 };
        var total = Change(changeScores, new FrameInterval(0, count - 1));
        var limit = AnchorRules.MaxProposed(count);
        while (anchors.Count < limit && total > 0)
        {
            var candidates = FrameInterval.BetweenAnchors(anchors)
                .Where(interval => interval.End - interval.Start >= 2 && Change(changeScores, interval) > SplitShare * total)
                .OrderByDescending(interval => Change(changeScores, interval))
                .ThenBy(interval => interval.Start)
                .ToList();
            if (candidates.Count == 0)
            {
                break;
            }

            anchors.Add(HalfwayFrame(changeScores, candidates[0]));
        }

        return anchors.ToList();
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

    /// <summary>The first inner frame by which half of the interval's change has built up.</summary>
    private static int HalfwayFrame(IReadOnlyList<double> changeScores, FrameInterval interval)
    {
        var half = Change(changeScores, interval) / 2;
        var built = 0.0;
        for (var frame = interval.Start + 1; frame < interval.End; frame++)
        {
            built += changeScores[frame];
            if (built >= half)
            {
                return frame;
            }
        }

        return interval.End - 1;
    }
}
