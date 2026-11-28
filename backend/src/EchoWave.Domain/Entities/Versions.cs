namespace EchoWave.Domain.Entities;

/// <summary>A submitted or approved version (table annotation_set_versions): a complete, read-only snapshot.</summary>
public sealed class AnnotationSetVersion
{
    private AnnotationSetVersion()
    {
    }

    private AnnotationSetVersion(Guid loopId, int number, VersionKind kind, int? basedOnNumber, Guid createdBy, DateTimeOffset createdAt)
    {
        LoopId = loopId;
        Number = number;
        Kind = kind;
        BasedOnNumber = basedOnNumber;
        ManifestPath = $"loops/{loopId}/versions/v{number}/manifest.json";
        CreatedBy = createdBy;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid LoopId { get; private set; }

    /// <summary>Counts up per loop: v1 submitted, v2 resubmitted, v3 approved.</summary>
    public int Number { get; private set; }

    public VersionKind Kind { get; private set; }

    /// <summary>For an approved version, the submitted version it was built from.</summary>
    public int? BasedOnNumber { get; private set; }

    /// <summary>Relative to the artifact root (LLD 9.5); the manifest lists each frame's origin, revision, score, flag reason and hash.</summary>
    public string ManifestPath { get; private set; } = "";

    public Guid CreatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static AnnotationSetVersion Submitted(Guid loopId, int number, Guid annotatorId, DateTimeOffset at) =>
        new(loopId, number, VersionKind.Submitted, null, annotatorId, at);

    internal static AnnotationSetVersion Approved(Guid loopId, int number, int submittedNumber, Guid reviewerId, DateTimeOffset at) =>
        new(loopId, number, VersionKind.Approved, submittedNumber, reviewerId, at);
}

/// <summary>A set sent back to the Annotator with a reason (table loop_returns). A return writes no version.</summary>
public sealed class LoopReturn
{
    public const int MinReasonLength = 10;
    public const int MaxReasonLength = 1000;

    private LoopReturn()
    {
    }

    internal LoopReturn(Guid loopId, int versionNumber, string reason, Guid reviewerId, DateTimeOffset returnedAt)
    {
        var text = reason?.Trim() ?? "";
        if (text.Length is < MinReasonLength or > MaxReasonLength)
        {
            throw DomainException.Invalid(
                $"A return reason needs {MinReasonLength} to {MaxReasonLength} characters; this one has {text.Length}.");
        }

        LoopId = loopId;
        VersionNumber = versionNumber;
        Reason = text;
        ReviewerId = reviewerId;
        ReturnedAt = returnedAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid LoopId { get; private set; }

    /// <summary>The submitted version that was returned.</summary>
    public int VersionNumber { get; private set; }

    public string Reason { get; private set; } = "";

    public Guid ReviewerId { get; private set; }

    public DateTimeOffset ReturnedAt { get; private set; }
}

/// <summary>The reviewer's current decision on one frame of submitted version vN (table review_decisions: one per frame and version).</summary>
public sealed class ReviewDecision
{
    private ReviewDecision()
    {
    }

    public ReviewDecision(Guid loopId, int versionNumber, int frameIndex, DecisionType decision, Guid reviewerId, DateTimeOffset decidedAt)
    {
        if (versionNumber < 1)
        {
            throw DomainException.Invalid("A decision belongs to a submitted version.");
        }

        if (frameIndex < 0)
        {
            throw DomainException.Invalid("Frame numbers start at 0.");
        }

        LoopId = loopId;
        VersionNumber = versionNumber;
        FrameIndex = frameIndex;
        Apply(decision, reviewerId, decidedAt);
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid LoopId { get; private set; }

    public int VersionNumber { get; private set; }

    public int FrameIndex { get; private set; }

    public DecisionType Decision { get; private set; }

    /// <summary>Accepted and corrected frames are trusted: propagation never overwrites them.</summary>
    public bool IsTrusted { get; private set; }

    public Guid ReviewerId { get; private set; }

    public DateTimeOffset DecidedAt { get; private set; }

    /// <summary>A re-propagated frame gets a new decision; a trusted frame stays trusted and cannot be rejected.</summary>
    public void Change(DecisionType decision, Guid reviewerId, DateTimeOffset decidedAt)
    {
        if (IsTrusted && decision == DecisionType.Repropagated)
        {
            throw new DomainException(
                ErrorCode.E02,
                ErrorKind.Conflict,
                $"Frame {FrameIndex} is trusted (accepted or corrected), so it cannot be rejected.");
        }

        Apply(decision, reviewerId, decidedAt);
    }

    private void Apply(DecisionType decision, Guid reviewerId, DateTimeOffset decidedAt)
    {
        Decision = decision;
        IsTrusted = decision is DecisionType.Accepted or DecisionType.Corrected;
        ReviewerId = reviewerId;
        DecidedAt = decidedAt;
    }
}
