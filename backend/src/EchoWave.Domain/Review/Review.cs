using EchoWave.Domain.Propagation;
using EchoWave.Domain.Quality;

namespace EchoWave.Domain.Review;

/// <summary>A propagated frame of a submitted version as the review sees it: its score, its flag and the decision so far.</summary>
public sealed record ReviewItem(int FrameIndex, double? Score, bool IsFlagged, DecisionType? Decision = null);

/// <summary>The reviewer's queue and progress (LLD 3.2, UC-18).</summary>
public static class ReviewQueue
{
    /// <summary>
    /// Frames waiting for a decision, lowest score first (frames without a score first): flagged frames
    /// without a decision, and re-propagated frames, which always come back for a decision.
    /// </summary>
    public static IReadOnlyList<int> Pending(IEnumerable<ReviewItem> items) =>
        items.Where(NeedsDecision)
            .OrderBy(item => item.Score ?? double.NegativeInfinity)
            .ThenBy(item => item.FrameIndex)
            .Select(item => item.FrameIndex)
            .ToList();

    /// <summary>"2 of 5": frames needing review that have an accept or correct decision, against all of them (TC-EW-RC01).</summary>
    public static (int Reviewed, int ToReview) Progress(IEnumerable<ReviewItem> items)
    {
        var toReview = items.Where(item => item.IsFlagged || item.Decision is not null).ToList();
        return (toReview.Count(item => item.Decision is DecisionType.Accepted or DecisionType.Corrected), toReview.Count);
    }

    /// <summary>The anchors plus every accepted or corrected frame. Propagation never overwrites them.</summary>
    public static IReadOnlySet<int> TrustedFrames(IEnumerable<int> anchors, IEnumerable<ReviewItem> items) =>
        anchors.Concat(items.Where(item => item.Decision is DecisionType.Accepted or DecisionType.Corrected).Select(item => item.FrameIndex))
            .ToHashSet();

    /// <summary>E10: approval needs a decision on every flagged frame ("1 flagged frame has no decision.").</summary>
    public static void EnsureAllDecided(IEnumerable<ReviewItem> items)
    {
        var undecided = items.Count(NeedsDecision);
        if (undecided == 0)
        {
            return;
        }

        var message = undecided == 1 ? "1 flagged frame has no decision." : $"{undecided} flagged frames have no decision.";
        throw new DomainException(ErrorCode.E10, ErrorKind.Conflict, message, new Dictionary<string, object?> { ["undecided"] = undecided });
    }

    private static bool NeedsDecision(ReviewItem item) =>
        item.Decision == DecisionType.Repropagated || (item.IsFlagged && item.Decision is null);
}

/// <summary>A rejected frame's re-propagation: the interval between its nearest trusted frames.</summary>
public sealed record RepropagationPlan(FrameInterval Interval, int RejectedFrame)
{
    /// <summary>Only the untrusted frames of the interval are regenerated; its trusted ends are sent as anchors.</summary>
    public IReadOnlyList<int> FramesToRegenerate => Interval.FramesToFill;
}

/// <summary>Reject and re-propagate (LLD 3.2, UC-20).</summary>
public static class Repropagation
{
    /// <summary>
    /// Rejecting frame f re-propagates from the nearest trusted frame before f to the nearest trusted frame after f. With
    /// no trusted frame on one side, the interval runs to that end of the loop and is tracked from one side (DECISIONS 36).
    /// </summary>
    public static RepropagationPlan Plan(int frameCount, IReadOnlySet<int> trustedFrames, int rejectedFrame)
    {
        Guard.FrameIndex(rejectedFrame, frameCount);
        if (trustedFrames.Contains(rejectedFrame))
        {
            throw new DomainException(
                ErrorCode.E02,
                ErrorKind.Conflict,
                $"Frame {rejectedFrame} is trusted (an anchor, or accepted or corrected), so it cannot be rejected.");
        }

        var before = trustedFrames.Where(frame => frame >= 0 && frame < rejectedFrame).DefaultIfEmpty(-1).Max();
        var after = trustedFrames.Where(frame => frame > rejectedFrame && frame < frameCount).DefaultIfEmpty(-1).Min();
        if (before < 0 && after < 0)
        {
            throw DomainException.Invalid("A frame can be rejected only when the loop has a trusted frame to propagate from.");
        }

        var interval = new FrameInterval(before < 0 ? 0 : before, after < 0 ? frameCount - 1 : after, trustedStart: before >= 0, trustedEnd: after >= 0);
        return new RepropagationPlan(interval, rejectedFrame);
    }

    /// <summary>
    /// The review after a re-propagation run. On success only the regenerated frames change: they take their new
    /// scores, the rejected frame is recorded as Re-propagated so it returns to the queue, and every other decision
    /// stays valid. A failed or cancelled run (no results) changes nothing.
    /// </summary>
    public static IReadOnlyList<ReviewItem> Apply(
        IReadOnlyList<ReviewItem> items,
        RepropagationPlan plan,
        IReadOnlyDictionary<int, FrameAssessment>? results)
    {
        if (results is null)
        {
            return items;
        }

        var regenerated = plan.FramesToRegenerate;
        if (results.Count != regenerated.Count || !regenerated.All(results.ContainsKey))
        {
            throw new ArgumentException("The results must cover exactly the regenerated frames.", nameof(results));
        }

        return items.Select(item =>
        {
            if (!results.TryGetValue(item.FrameIndex, out var result))
            {
                return item;
            }

            if (item.Decision is DecisionType.Accepted or DecisionType.Corrected)
            {
                throw new InvalidOperationException($"Frame {item.FrameIndex} is trusted and must not be regenerated.");
            }

            var decision = item.FrameIndex == plan.RejectedFrame ? DecisionType.Repropagated : item.Decision;
            return item with { Score = result.Score, IsFlagged = result.IsFlagged, Decision = decision };
        }).ToList();
    }
}
