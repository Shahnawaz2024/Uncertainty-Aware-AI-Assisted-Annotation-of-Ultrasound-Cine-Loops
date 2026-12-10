namespace EchoWave.Domain;

/// <summary>
/// The two roles of the platform (DECISIONS 37; LLD 2.1 had three). The Annotator also checks the flagged frames of
/// their own loops, and the Manager approves or returns them and exports.
/// </summary>
public enum Role
{
    Manager,
    Annotator,
}

/// <summary>The one structure a task annotates. The values are the CAMUS labels.</summary>
public enum TargetStructure
{
    LVCavity = 1,
    Myocardium = 2,
    LeftAtrium = 3,
}

/// <summary>A segmentation mask, or an ROI box drawn by hand on every frame (LLD 3.2).</summary>
public enum AnnotationType
{
    Mask,
    RoiBox,
}

/// <summary>The status of a cine loop (LLD 6.3, Figure 3).</summary>
public enum LoopStatus
{
    NotStarted,
    InProgress,
    UnderReview,
    ReturnedForCorrection,
    Approved,
}

/// <summary>Pending until one of its loops is opened; Completed when all of its loops are approved.</summary>
public enum AnnotationTaskStatus
{
    Pending,
    InProgress,
    Completed,
}

/// <summary>The Annotator's working set, or the reviewer's revisions linked to a submitted version.</summary>
public enum AnnotationScope
{
    Working,
    Review,
}

/// <summary>Where a saved mask came from.</summary>
public enum RevisionOrigin
{
    Manual,
    Propagated,
    ExpertCorrected,
}

public enum JobPurpose
{
    Propagation,
    Repropagation,
}

public enum JobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public enum IntervalStatus
{
    Pending,
    Succeeded,
    Failed,
}

/// <summary>How the generated frame mask combines image segmentation and directional tracks.</summary>
public enum FusionMethod
{
    Independent,
    DistanceWeighted,
    BidirectionalOpticalFlow,

    /// <summary>Tracked from one trusted frame only (before the first or after the last anchor); A = Dice of track and U-Net.</summary>
    OneSidedOpticalFlow,
}

public enum VersionKind
{
    Submitted,
    Approved,
}

/// <summary>The reviewer's decision on a frame. Accepted and Corrected make the frame trusted.</summary>
public enum DecisionType
{
    Accepted,
    Corrected,
    Repropagated,
}

/// <summary>Why a frame was flagged, or which part of its score is missing (LLD 3.2).</summary>
public enum FlagReason
{
    HighUncertainty,
    LowAgreement,
    AgreementUnavailable,
    UncertaintyUnavailable,
    ScoreUnavailable,
    EmptyMask,

    /// <summary>
    /// The frame scored at or above the threshold, but another untrusted frame of the same stretch (the frames between
    /// two trusted frames) did not, so the whole stretch goes to review (DECISIONS 34). Only for stretches scored with
    /// the agreement A.
    /// </summary>
    WeakStretch,
}

/// <summary>What an export package holds: loops chosen by id, or the approved loops of one task or one dataset (LLD 3.3).</summary>
public enum ExportScope
{
    Loops,
    Task,
    Dataset,
}

public enum ExportStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>What can be done to a cine loop. Who may do it depends on the loop's status (LLD 6.3).</summary>
public enum LoopAction
{
    Open,
    EditAnchorsAndMasks,
    Propagate,
    Submit,
    Accept,
    Correct,
    Repropagate,
    Return,
    Approve,
    Reopen,
    Export,
}

public static class EnumText
{
    /// <summary>The status as the screens and messages show it.</summary>
    public static string Display(this LoopStatus status) => status switch
    {
        LoopStatus.NotStarted => "Not started",
        LoopStatus.InProgress => "In progress",
        LoopStatus.UnderReview => "Under review",
        LoopStatus.ReturnedForCorrection => "Returned for correction",
        LoopStatus.Approved => "Approved",
        _ => status.ToString(),
    };

    /// <summary>The role as the screens and messages show it.</summary>
    public static string Display(this Role role) => role.ToString();

    /// <summary>The CAMUS label k of a structure: binary mask = (label == k) * 255.</summary>
    public static int CamusLabel(this TargetStructure structure) => (int)structure;
}
