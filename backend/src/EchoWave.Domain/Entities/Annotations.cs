namespace EchoWave.Domain.Entities;

/// <summary>A decoded frame (table frames): an 8-bit grayscale PNG, numbered from 0.</summary>
public sealed class Frame
{
    private Frame()
    {
    }

    public Frame(Guid loopId, int frameIndex, string imagePath, string sha256)
    {
        if (frameIndex < 0)
        {
            throw DomainException.Invalid("Frame numbers start at 0.");
        }

        LoopId = loopId;
        FrameIndex = frameIndex;
        ImagePath = Guard.Text(imagePath, "The frame path", 1000);
        Sha256 = Guard.Sha256(sha256, "The frame hash");
    }

    public Guid LoopId { get; private set; }

    public int FrameIndex { get; private set; }

    public string ImagePath { get; private set; } = "";

    public string Sha256 { get; private set; } = "";
}

/// <summary>An anchor of a loop (table anchor_frames). The first and last frames always are anchors.</summary>
public sealed class AnchorFrame
{
    private AnchorFrame()
    {
    }

    public AnchorFrame(Guid loopId, int frameIndex)
    {
        if (frameIndex < 0)
        {
            throw DomainException.Invalid("Frame numbers start at 0.");
        }

        LoopId = loopId;
        FrameIndex = frameIndex;
    }

    public Guid LoopId { get; private set; }

    public int FrameIndex { get; private set; }
}

/// <summary>
/// The current mask or ROI box of one frame in one scope (table annotations): the Annotator's working set, or the
/// reviewer's revisions linked to submitted version vN. Every save adds a revision; revisions never change.
/// </summary>
public sealed class Annotation
{
    private readonly List<AnnotationRevision> _revisions = [];

    private Annotation()
    {
    }

    public Annotation(Guid loopId, int frameIndex, AnnotationScope scope, int? versionNumber = null)
    {
        if (frameIndex < 0)
        {
            throw DomainException.Invalid("Frame numbers start at 0.");
        }

        if (scope == AnnotationScope.Review && versionNumber is not > 0)
        {
            throw DomainException.Invalid("A review annotation belongs to a submitted version.");
        }

        if (scope == AnnotationScope.Working && versionNumber is not null)
        {
            throw DomainException.Invalid("A working annotation belongs to no version.");
        }

        LoopId = loopId;
        FrameIndex = frameIndex;
        Scope = scope;
        VersionNumber = versionNumber;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid LoopId { get; private set; }

    public int FrameIndex { get; private set; }

    public AnnotationScope Scope { get; private set; }

    /// <summary>For review revisions, the submitted version vN they belong to; vN itself never changes.</summary>
    public int? VersionNumber { get; private set; }

    public int CurrentRevisionNo { get; private set; }

    /// <summary>Set when an anchor next to this frame changed after propagation (LLD 3.2).</summary>
    public bool IsOutOfDate { get; private set; }

    public IReadOnlyList<AnnotationRevision> Revisions => _revisions;

    public AnnotationRevision? Current => _revisions.MaxBy(revision => revision.RevisionNo);

    /// <summary>Saves a mask as the next revision; earlier revisions stay as they are.</summary>
    public AnnotationRevision SaveMask(
        RevisionOrigin origin,
        string maskPath,
        string maskSha256,
        Guid? authorId,
        Guid? modelVersionId,
        DateTimeOffset at)
    {
        EnsureOriginFitsScope(origin);
        var revision = AnnotationRevision.ForMask(Id, CurrentRevisionNo + 1, origin, maskPath, maskSha256, authorId, modelVersionId, at);
        Add(revision);
        return revision;
    }

    /// <summary>Saves an ROI box as the next revision (E04 if it is under 4 x 4 px or not fully inside the frame).</summary>
    public AnnotationRevision SaveRoiBox(RoiBox box, int frameWidth, int frameHeight, RevisionOrigin origin, Guid authorId, DateTimeOffset at)
    {
        EnsureOriginFitsScope(origin);
        box.EnsureInside(frameWidth, frameHeight);
        var revision = AnnotationRevision.ForBox(Id, CurrentRevisionNo + 1, origin, box, authorId, at);
        Add(revision);
        return revision;
    }

    public void MarkOutOfDate() => IsOutOfDate = true;

    public void MarkUpToDate() => IsOutOfDate = false;

    private void EnsureOriginFitsScope(RevisionOrigin origin)
    {
        if (Scope == AnnotationScope.Review && origin == RevisionOrigin.Manual)
        {
            throw DomainException.Invalid("Review revisions are expert corrections or re-propagated masks.");
        }
    }

    private void Add(AnnotationRevision revision)
    {
        _revisions.Add(revision);
        CurrentRevisionNo = revision.RevisionNo;
    }
}

/// <summary>One saved mask or ROI box (table annotation_revisions). A revision is never changed.</summary>
public sealed class AnnotationRevision
{
    private AnnotationRevision()
    {
    }

    private AnnotationRevision(
        Guid annotationId,
        int revisionNo,
        RevisionOrigin origin,
        string? maskPath,
        string? maskSha256,
        RoiBox? box,
        Guid? authorId,
        Guid? modelVersionId,
        DateTimeOffset createdAt)
    {
        AnnotationId = annotationId;
        RevisionNo = revisionNo;
        Origin = origin;
        MaskPath = maskPath;
        MaskSha256 = maskSha256;
        Box = box;
        AuthorId = authorId;
        ModelVersionId = modelVersionId;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid AnnotationId { get; private set; }

    /// <summary>1, 2, 3 ... per annotation.</summary>
    public int RevisionNo { get; private set; }

    public RevisionOrigin Origin { get; private set; }

    /// <summary>The PNG mask (0 background, 255 structure), for a mask task.</summary>
    public string? MaskPath { get; private set; }

    public string? MaskSha256 { get; private set; }

    /// <summary>The box, for an ROI-box task.</summary>
    public RoiBox? Box { get; private set; }

    /// <summary>Who drew or corrected it; null for a propagated mask.</summary>
    public Guid? AuthorId { get; private set; }

    /// <summary>The model that made it; set only for a propagated mask.</summary>
    public Guid? ModelVersionId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static AnnotationRevision ForMask(
        Guid annotationId,
        int revisionNo,
        RevisionOrigin origin,
        string maskPath,
        string maskSha256,
        Guid? authorId,
        Guid? modelVersionId,
        DateTimeOffset at)
    {
        EnsureSource(origin, authorId, modelVersionId);
        var path = Guard.Text(maskPath, "The mask path", 1000);
        var hash = Guard.Sha256(maskSha256, "The mask hash");
        return new AnnotationRevision(annotationId, revisionNo, origin, path, hash, null, authorId, modelVersionId, at);
    }

    internal static AnnotationRevision ForBox(Guid annotationId, int revisionNo, RevisionOrigin origin, RoiBox box, Guid authorId, DateTimeOffset at)
    {
        if (origin == RevisionOrigin.Propagated)
        {
            throw DomainException.Invalid("ROI boxes are drawn by hand; the prototype does not propagate them.");
        }

        return new AnnotationRevision(annotationId, revisionNo, origin, null, null, box, authorId, null, at);
    }

    private static void EnsureSource(RevisionOrigin origin, Guid? authorId, Guid? modelVersionId)
    {
        if (origin == RevisionOrigin.Propagated)
        {
            if (modelVersionId is null || authorId is not null)
            {
                throw DomainException.Invalid("A propagated mask names the model version that made it, and no author.");
            }
        }
        else if (authorId is null || modelVersionId is not null)
        {
            throw DomainException.Invalid("A drawn or corrected annotation names its author, and no model.");
        }
    }
}

/// <summary>An ROI box in frame pixels (LLD 3.2), exported as JSON {x, y, width, height}.</summary>
public sealed record RoiBox(int X, int Y, int Width, int Height)
{
    public const int MinSide = 4;

    /// <summary>E04 unless the box is at least 4 x 4 px and lies fully inside the frame (LLD 9.4).</summary>
    public void EnsureInside(int frameWidth, int frameHeight)
    {
        var inside = X >= 0 && Y >= 0 && X + Width <= frameWidth && Y + Height <= frameHeight;
        if (Width < MinSide || Height < MinSide || !inside)
        {
            throw new DomainException(
                ErrorCode.E04,
                ErrorKind.Invalid,
                "The annotation is empty or incomplete.",
                new Dictionary<string, object?>
                {
                    ["reason"] = $"A box must be at least {MinSide}x{MinSide} px and lie inside the {frameWidth}x{frameHeight} frame.",
                });
        }
    }
}

/// <summary>The mask rules of LLD 9.4: frame size, only 0 and 255, not empty. A broken rule is E04 and nothing is saved.</summary>
public static class MaskRules
{
    public static void EnsureValid(int maskWidth, int maskHeight, int frameWidth, int frameHeight, bool onlyZeroAnd255, long structurePixels)
    {
        var problem = (maskWidth != frameWidth || maskHeight != frameHeight)
            ? $"The mask is {maskWidth}x{maskHeight}, but the frame is {frameWidth}x{frameHeight}."
            : !onlyZeroAnd255
                ? "A mask may only contain the values 0 and 255."
                : structurePixels <= 0
                    ? "The mask is empty."
                    : null;
        if (problem is not null)
        {
            throw new DomainException(
                ErrorCode.E04,
                ErrorKind.Invalid,
                "The annotation is empty or incomplete.",
                new Dictionary<string, object?> { ["reason"] = problem });
        }
    }
}
