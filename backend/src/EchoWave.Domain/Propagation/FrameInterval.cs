namespace EchoWave.Domain.Propagation;

/// <summary>Frames Start to End. Both ends are trusted frames; the frames between them are propagated.</summary>
public readonly record struct FrameInterval
{
    public FrameInterval(int start, int end)
    {
        if (start < 0 || end <= start)
        {
            throw DomainException.Invalid($"An interval needs 0 <= start < end; got {start} to {end}.");
        }

        Start = start;
        End = end;
    }

    public int Start { get; }

    public int End { get; }

    /// <summary>The frames strictly between the ends: the ones propagation fills in.</summary>
    public IReadOnlyList<int> InnerFrames => Enumerable.Range(Start + 1, End - Start - 1).ToList();

    /// <summary>The intervals between consecutive anchors: anchors 0, 8 and 19 give 0–8 and 8–19.</summary>
    public static IReadOnlyList<FrameInterval> BetweenAnchors(IEnumerable<int> anchors)
    {
        var sorted = anchors.Distinct().Order().ToList();
        if (sorted.Count < 2)
        {
            throw DomainException.Invalid("An interval needs two anchors.");
        }

        return sorted.Zip(sorted.Skip(1), (start, end) => new FrameInterval(start, end)).ToList();
    }

    /// <summary>The one or two intervals ending at an anchor; they go out of date when that anchor changes (LLD 3.2).</summary>
    public static IReadOnlyList<FrameInterval> Touching(IEnumerable<int> anchors, int anchor) =>
        BetweenAnchors(anchors).Where(interval => interval.Start == anchor || interval.End == anchor).ToList();

    public bool Contains(int frame) => frame >= Start && frame <= End;

    public override string ToString() => $"{Start}–{End}";
}
