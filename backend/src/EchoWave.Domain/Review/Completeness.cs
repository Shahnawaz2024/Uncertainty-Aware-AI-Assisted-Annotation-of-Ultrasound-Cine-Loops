using EchoWave.Domain.Propagation;

namespace EchoWave.Domain.Review;

/// <summary>The five completeness checks (UC-16; LLD 5.4 and 8.3). The LLD names five without listing them: DECISIONS.md.</summary>
public enum CompletenessCheck
{
    /// <summary>Every frame of the set has a mask (none is missing after a failed interval).</summary>
    EveryFrameHasMask,

    /// <summary>Every anchor carries a mask drawn by a person (the Annotator's, or an expert correction copied back on return).</summary>
    AnchorsAnnotated,

    /// <summary>No interval is out of date because an anchor changed after propagation.</summary>
    NothingOutOfDate,

    /// <summary>No propagation or re-propagation job is queued or running.</summary>
    NoActiveJob,

    /// <summary>Every flagged frame, and every re-propagated frame, has a decision. Applies from review on.</summary>
    FlagsDecided,
}

public enum CheckStatus
{
    Passed,
    Failed,

    /// <summary>Not part of this stage: decisions are made only during review.</summary>
    NotApplicable,
}

/// <summary>One check's result, with the frames it is about (empty when it passed).</summary>
public sealed record CheckResult(CompletenessCheck Check, CheckStatus Status, string Message, IReadOnlyList<int> Frames);

/// <summary>
/// What the checks look at. For a submission it is the Annotator's working set; for an approval it is the review set
/// (submitted version vN plus the review revisions), with <see cref="Review"/> holding the reviewer's decisions.
/// </summary>
public sealed record CompletenessInput(
    int FrameCount,
    IReadOnlyCollection<int> Anchors,
    IReadOnlySet<int> FramesWithMask,
    IReadOnlySet<int> AnchorsDrawnByPerson,
    IReadOnlySet<int> OutOfDateFrames,
    bool JobActive,
    IReadOnlyList<ReviewItem>? Review = null);

/// <summary>The five checks in order, as screen 12 lists them.</summary>
public sealed record CompletenessReport(IReadOnlyList<CheckResult> Checks)
{
    public CheckResult this[CompletenessCheck check] => Checks.Single(result => result.Check == check);

    /// <summary>Submission needs checks 1 to 4 (decisions come later).</summary>
    public bool CanSubmit => Checks.Where(c => c.Check != CompletenessCheck.FlagsDecided).All(c => c.Status == CheckStatus.Passed);

    /// <summary>Approval needs all five.</summary>
    public bool CanApprove => Checks.All(c => c.Status == CheckStatus.Passed);

    public IReadOnlyList<CheckResult> Failed => Checks.Where(c => c.Status == CheckStatus.Failed).ToList();

    /// <summary>
    /// Refuses a submission with the LLD's error for the first cause: E06 for an active job, E05 for an anchor without
    /// a drawn mask, else E08 naming the intervals to propagate again ("Run propagation again for frames 7–15.").
    /// </summary>
    public void EnsureCanSubmit()
    {
        if (CanSubmit)
        {
            return;
        }

        var details = Details();
        if (this[CompletenessCheck.NoActiveJob].Status == CheckStatus.Failed)
        {
            throw new DomainException(ErrorCode.E06, ErrorKind.Conflict, this[CompletenessCheck.NoActiveJob].Message, details);
        }

        if (this[CompletenessCheck.AnchorsAnnotated].Status == CheckStatus.Failed)
        {
            throw new DomainException(ErrorCode.E05, ErrorKind.Conflict, this[CompletenessCheck.AnchorsAnnotated].Message, details);
        }

        throw new DomainException(ErrorCode.E08, ErrorKind.Conflict, Completeness.RunAgainMessage(Intervals), details);
    }

    /// <summary>E10 for a failing approval check, with the first failure as the message ("1 flagged frame has no decision.").</summary>
    public void EnsureCanApprove()
    {
        if (!CanApprove)
        {
            throw new DomainException(ErrorCode.E10, ErrorKind.Conflict, Failed[0].Message, Details());
        }
    }

    /// <summary>The intervals that need propagation again, from checks 1 and 3.</summary>
    internal List<FrameInterval> Intervals { get; init; } = [];

    private Dictionary<string, object?> Details() => new()
    {
        ["failed"] = Failed.Select(c => new Dictionary<string, object?>
        {
            ["check"] = c.Check.ToString(),
            ["message"] = c.Message,
            ["frames"] = c.Frames,
        }).ToList(),
    };
}

public static class Completeness
{
    public static CompletenessReport Evaluate(CompletenessInput input)
    {
        var anchors = input.Anchors.Distinct().Order().ToList();
        var intervals = anchors.Count > 0 && anchors[^1] < input.FrameCount ? FrameInterval.Covering(anchors, input.FrameCount) : [];
        var frames = Enumerable.Range(0, input.FrameCount).ToList();

        var missing = frames.Where(f => !input.FramesWithMask.Contains(f) && !anchors.Contains(f)).ToList();
        var missingIntervals = Touching(intervals, missing);
        var masks = missing.Count == 0
            ? Pass(CompletenessCheck.EveryFrameHasMask, "Every frame has a mask.")
            : Fail(CompletenessCheck.EveryFrameHasMask, $"{Ranges(missing)} {(missing.Count == 1 ? "has" : "have")} no mask yet. " +
                RunAgainMessage(missingIntervals), missing);

        var undrawn = anchors.Where(a => !input.AnchorsDrawnByPerson.Contains(a)).ToList();
        var anchorsCheck = undrawn.Count == 0
            ? Pass(CompletenessCheck.AnchorsAnnotated, "Every anchor has a drawn mask.")
            : Fail(CompletenessCheck.AnchorsAnnotated, $"{Frames(undrawn)} {(undrawn.Count == 1 ? "has" : "have")} no mask yet.", undrawn);

        var outOfDate = input.OutOfDateFrames.Order().ToList();
        var outOfDateIntervals = Touching(intervals, outOfDate);
        var upToDate = outOfDate.Count == 0
            ? Pass(CompletenessCheck.NothingOutOfDate, "No interval is out of date.")
            : Fail(CompletenessCheck.NothingOutOfDate, RunAgainMessage(outOfDateIntervals), outOfDate);

        var job = input.JobActive
            ? Fail(CompletenessCheck.NoActiveJob, "A propagation job is already running.", [])
            : Pass(CompletenessCheck.NoActiveJob, "No propagation job is running.");

        CheckResult decided;
        if (input.Review is null)
        {
            decided = new CheckResult(CompletenessCheck.FlagsDecided, CheckStatus.NotApplicable, "Flagged frames are decided during review.", []);
        }
        else
        {
            var pending = ReviewQueue.Pending(input.Review).Order().ToList();
            decided = pending.Count == 0
                ? Pass(CompletenessCheck.FlagsDecided, "Every flagged frame has a decision.")
                : Fail(CompletenessCheck.FlagsDecided,
                    pending.Count == 1 ? "1 flagged frame has no decision." : $"{pending.Count} flagged frames have no decision.", pending);
        }

        return new CompletenessReport([masks, anchorsCheck, upToDate, job, decided])
        {
            Intervals = missingIntervals.Concat(outOfDateIntervals).Distinct().OrderBy(i => i.Start).ToList(),
        };
    }

    /// <summary>"Run propagation again for frames 7–15." (E08), or a plain request when no anchors are set yet.</summary>
    internal static string RunAgainMessage(IReadOnlyList<FrameInterval> intervals) =>
        intervals.Count == 0
            ? "Run propagation first."
            : $"Run propagation again for frames {JoinWithAnd(intervals.Select(i => i.ToString()).ToList())}.";

    private static List<FrameInterval> Touching(IReadOnlyList<FrameInterval> intervals, IReadOnlyCollection<int> frames) =>
        intervals.Where(interval => frames.Any(f => interval.FramesToFill.Contains(f))).ToList();

    /// <summary>"Frame 3", or runs of frames: "Frames 1–4 and 6–8".</summary>
    private static string Ranges(IReadOnlyList<int> frames)
    {
        var runs = new List<string>();
        for (var i = 0; i < frames.Count;)
        {
            var j = i;
            while (j + 1 < frames.Count && frames[j + 1] == frames[j] + 1)
            {
                j++;
            }

            runs.Add(i == j ? frames[i].ToString() : $"{frames[i]}–{frames[j]}");
            i = j + 1;
        }

        return (frames.Count == 1 ? "Frame " : "Frames ") + JoinWithAnd(runs);
    }

    private static string Frames(IReadOnlyList<int> frames) =>
        frames.Count == 1 ? $"Frame {frames[0]}" : $"Frames {JoinWithAnd(frames.Select(f => f.ToString()).ToList())}";

    private static string JoinWithAnd(IReadOnlyList<string> parts) => parts.Count switch
    {
        1 => parts[0],
        2 => $"{parts[0]} and {parts[1]}",
        _ => $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}",
    };

    private static CheckResult Pass(CompletenessCheck check, string message) => new(check, CheckStatus.Passed, message, []);

    private static CheckResult Fail(CompletenessCheck check, string message, IReadOnlyList<int> frames) => new(check, CheckStatus.Failed, message, frames);
}
