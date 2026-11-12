namespace EchoWave.Domain.Propagation;

/// <summary>The checks before propagation and submission, with the messages of LLD 11.1.</summary>
public static class PropagationGate
{
    /// <summary>E05: every anchor needs a mask before propagation runs ("Frames 15 and 23 have no mask yet.").</summary>
    public static void EnsureAnchorsAnnotated(IEnumerable<int> anchors, IReadOnlySet<int> framesWithMask)
    {
        var missing = anchors.Where(anchor => !framesWithMask.Contains(anchor)).Distinct().Order().ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var message = missing.Count == 1
            ? $"Frame {missing[0]} has no mask yet."
            : $"Frames {JoinWithAnd(missing.Select(frame => frame.ToString()).ToList())} have no mask yet.";
        throw new DomainException(ErrorCode.E05, ErrorKind.Conflict, message, new Dictionary<string, object?> { ["frames"] = missing });
    }

    /// <summary>E08: no interval may be out of date when the set is submitted ("Run propagation again for frames 7–15.").</summary>
    public static void EnsureNothingOutOfDate(IEnumerable<FrameInterval> outOfDate)
    {
        var intervals = outOfDate.Distinct().OrderBy(interval => interval.Start).ToList();
        if (intervals.Count == 0)
        {
            return;
        }

        var message = $"Run propagation again for frames {JoinWithAnd(intervals.Select(interval => interval.ToString()).ToList())}.";
        var details = new Dictionary<string, object?>
        {
            ["intervals"] = intervals.Select(interval => new[] { interval.Start, interval.End }).ToList(),
        };
        throw new DomainException(ErrorCode.E08, ErrorKind.Conflict, message, details);
    }

    private static string JoinWithAnd(IReadOnlyList<string> parts) => parts.Count switch
    {
        1 => parts[0],
        2 => $"{parts[0]} and {parts[1]}",
        _ => $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}",
    };
}
