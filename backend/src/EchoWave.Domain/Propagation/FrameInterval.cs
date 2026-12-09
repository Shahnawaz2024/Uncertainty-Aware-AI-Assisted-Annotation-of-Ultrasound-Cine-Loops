namespace EchoWave.Domain.Propagation;

/// <summary>
/// Frames Start to End. Between two anchors both ends are trusted and the frames between them are tracked from both
/// sides. Before the first anchor or after the last one, the end at the loop's edge is not trusted: those frames are
/// tracked from one side only (DECISIONS 36).
/// </summary>
public readonly record struct FrameInterval
{
    public FrameInterval(int start, int end, bool trustedStart = true, bool trustedEnd = true)
    {
        if (start < 0 || end <= start)
        {
            throw DomainException.Invalid($"An interval needs 0 <= start < end; got {start} to {end}.");
        }

        if (!trustedStart && !trustedEnd)
        {
            throw DomainException.Invalid($"Interval {start}–{end} needs at least one trusted end.");
        }

        Start = start;
        End = end;
        TrustedStart = trustedStart;
        TrustedEnd = trustedEnd;
    }

    public int Start { get; }

    public int End { get; }

    /// <summary>Start is an anchor (or an accepted or corrected frame) whose mask is sent to the model.</summary>
    public bool TrustedStart { get; }

    /// <summary>End is an anchor (or an accepted or corrected frame) whose mask is sent to the model.</summary>
    public bool TrustedEnd { get; }

    /// <summary>Only one end is trusted: the interval runs from an anchor to the first or last frame of the loop.</summary>
    public bool IsOneSided => !TrustedStart || !TrustedEnd;

    /// <summary>The frames propagation fills in: every frame of the interval except its trusted ends, in order.</summary>
    public IReadOnlyList<int> FramesToFill
    {
        get
        {
            var (start, end, trustedStart, trustedEnd) = (Start, End, TrustedStart, TrustedEnd);
            return Enumerable.Range(start, end - start + 1)
                .Where(frame => !(frame == start && trustedStart) && !(frame == end && trustedEnd))
                .ToList();
        }
    }

    /// <summary>The intervals between consecutive anchors only: anchors 0, 8 and 19 give 0–8 and 8–19.</summary>
    public static IReadOnlyList<FrameInterval> BetweenAnchors(IEnumerable<int> anchors)
    {
        var sorted = anchors.Distinct().Order().ToList();
        if (sorted.Count < 2)
        {
            throw DomainException.Invalid("An interval needs two anchors.");
        }

        return sorted.Zip(sorted.Skip(1), (start, end) => new FrameInterval(start, end)).ToList();
    }

    /// <summary>
    /// The intervals that cover the whole loop: the frames before the first anchor (one-sided), between each pair of
    /// anchors, and after the last anchor (one-sided). Anchors 3 and 12 of 18 frames give 0–3, 3–12 and 12–17.
    /// </summary>
    public static IReadOnlyList<FrameInterval> Covering(IEnumerable<int> anchors, int frameCount)
    {
        var sorted = anchors.Distinct().Order().ToList();
        if (sorted.Count == 0)
        {
            throw DomainException.Invalid("Propagation needs at least one anchor.");
        }

        if (sorted[0] < 0 || sorted[^1] >= frameCount)
        {
            throw DomainException.Invalid($"Anchors must be frames 0 to {frameCount - 1}.");
        }

        var intervals = new List<FrameInterval>();
        if (sorted[0] > 0)
        {
            intervals.Add(new FrameInterval(0, sorted[0], trustedStart: false));
        }

        intervals.AddRange(sorted.Zip(sorted.Skip(1), (start, end) => new FrameInterval(start, end)));
        if (sorted[^1] < frameCount - 1)
        {
            intervals.Add(new FrameInterval(sorted[^1], frameCount - 1, trustedEnd: false));
        }

        return intervals;
    }

    public bool Contains(int frame) => frame >= Start && frame <= End;

    public override string ToString() => $"{Start}–{End}";
}
