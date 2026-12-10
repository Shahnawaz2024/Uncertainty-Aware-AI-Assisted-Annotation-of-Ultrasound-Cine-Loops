using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Review;

namespace EchoWave.Application;

public sealed record UserView(Guid Id, string Username, string DisplayName, Role Role, bool IsSuspended)
{
    public static UserView From(User user) => new(user.Id, user.Username, user.DisplayName, user.Role, user.IsSuspended);
}

public sealed record DatasetView(
    Guid Id,
    string Name,
    string? Description,
    double LVCavityThreshold,
    double MyocardiumThreshold,
    double LeftAtriumThreshold,
    int MinimumAnchors,
    DateTimeOffset CreatedAt)
{
    public static DatasetView From(Dataset d) =>
        new(d.Id, d.Name, d.Description, d.LVCavityThreshold, d.MyocardiumThreshold, d.LeftAtriumThreshold, d.MinimumAnchors, d.CreatedAt);
}

public sealed record TaskView(
    Guid Id,
    Guid DatasetId,
    string Name,
    TargetStructure TargetStructure,
    AnnotationType AnnotationType,
    double? ThresholdOverride,
    double EffectiveThreshold,
    Guid AnnotatorId,
    AnnotationTaskStatus Status,
    DateOnly? DueDate,
    IReadOnlyList<Guid> LoopIds);

public sealed record LoopView(
    Guid Id,
    Guid DatasetId,
    Guid? TaskId,
    string Name,
    int FrameCount,
    int Width,
    int Height,
    double? FrameRate,
    LoopStatus Status,
    int LatestVersion,
    IReadOnlyList<int> Anchors);

/// <summary>
/// An interval of a job. FramesDone counts its frames to fill finished so far, in frame order. An untrusted end
/// (TrustedStart or TrustedEnd false) is the loop's first or last frame, filled in from the other end only.
/// </summary>
public sealed record IntervalView(int Start, int End, IntervalStatus Status, string? Error, int FramesDone, int FramesTotal, bool TrustedStart, bool TrustedEnd);

public sealed record JobView(
    Guid Id,
    Guid LoopId,
    JobPurpose Purpose,
    JobStatus Status,
    int IntervalsDone,
    int IntervalsTotal,
    bool CancelRequested,
    IReadOnlyList<IntervalView> Intervals,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int FramesDone,
    int FramesTotal)
{
    public static JobView From(PropagationJob job) => new(
        job.Id,
        job.LoopId,
        job.Purpose,
        job.Status,
        job.IntervalsDone,
        job.Intervals.Count,
        job.CancelRequested,
        job.Intervals.OrderBy(i => i.Start).Select(i => new IntervalView(i.Start, i.End, i.Status, i.Error, i.FramesDone, i.FramesTotal, i.TrustedStart, i.TrustedEnd)).ToList(),
        job.CreatedAt,
        job.StartedAt,
        job.FinishedAt,
        job.FramesDone,
        job.FramesTotal);
}

/// <summary>A frame's current working mask.</summary>
public sealed record MaskView(int RevisionNo, RevisionOrigin Origin, bool IsOutOfDate);

/// <summary>A frame's latest propagation result: U, A, R, the flag and its reason (LLD 3.2).</summary>
public sealed record ScoreView(Guid JobId, double? Uncertainty, double? Agreement, double? Score, bool IsFlagged, FlagReason? FlagReason);

public sealed record FrameView(int Index, bool IsAnchor, MaskView? Mask, ScoreView? Result);

public sealed record SavedMask(int FrameIndex, int RevisionNo);

public sealed record UploadedFile(string FileName, byte[] Content);

public sealed record CreateTaskCommand(
    Guid DatasetId,
    string Name,
    TargetStructure TargetStructure,
    AnnotationType AnnotationType,
    Guid AnnotatorId,
    double? ThresholdOverride,
    DateOnly? DueDate,
    IReadOnlyList<Guid> LoopIds);

/// <summary>A person named in a view.</summary>
public sealed record PersonView(Guid Id, string DisplayName);

/// <summary>A submitted or approved version in the loop's history (FR-SH-10).</summary>
public sealed record VersionView(int Number, VersionKind Kind, int? BasedOn, PersonView CreatedBy, DateTimeOffset CreatedAt, int FrameCount);

/// <summary>One completeness check as screen 12 shows it.</summary>
public sealed record CheckView(CompletenessCheck Check, CheckStatus Status, string Message, IReadOnlyList<int> Frames);

/// <summary>The five completeness checks of the loop's current set (UC-16).</summary>
public sealed record CompletenessView(LoopStatus Status, int? Version, IReadOnlyList<CheckView> Checks, bool CanSubmit, bool CanApprove);

/// <summary>A frame of the set under review: its current mask, the score of its last propagated mask and the decision.</summary>
public sealed record ReviewFrameView(
    int Index,
    bool IsAnchor,
    bool IsTrusted,
    RevisionOrigin Origin,
    AnnotationScope Scope,
    int RevisionNo,
    double? Uncertainty,
    double? Agreement,
    double? Score,
    bool IsFlagged,
    FlagReason? FlagReason,
    DecisionType? Decision,
    PersonView? DecidedBy,
    DateTimeOffset? DecidedAt);

/// <summary>The reviewer's queue (UC-17, UC-18): pending frames lowest score first, progress "2 of 5", and every frame.</summary>
public sealed record ReviewQueueView(
    Guid LoopId,
    int Version,
    int Reviewed,
    int ToReview,
    IReadOnlyList<ReviewFrameView> Pending,
    IReadOnlyList<ReviewFrameView> Frames,
    JobView? ActiveJob);

/// <summary>A decision on one frame, with the progress after it.</summary>
public sealed record DecisionView(int FrameIndex, DecisionType Decision, bool IsTrusted, PersonView DecidedBy, DateTimeOffset DecidedAt, int? RevisionNo, int Reviewed, int ToReview);

/// <summary>A set returned for correction (UC-21).</summary>
public sealed record ReturnView(Guid Id, int Version, string Reason, PersonView Reviewer, DateTimeOffset ReturnedAt, IReadOnlyList<int> CorrectedFramesCopied);

/// <summary>One audit row of a loop (TC-EW-SH03).</summary>
public sealed record HistoryEntryView(long Id, DateTimeOffset At, PersonView? User, string Action, string EntityType, Guid EntityId, System.Text.Json.JsonElement? Details);

public sealed record RevisionView(
    AnnotationScope Scope,
    int? Version,
    int RevisionNo,
    RevisionOrigin Origin,
    PersonView? Author,
    string? Model,
    string? Sha256,
    DateTimeOffset CreatedAt,
    bool IsCurrent);

/// <summary>Everything stored about one frame's annotation (TC-EW-SH03): type, structure, label, origin and every revision.</summary>
public sealed record FrameRecordView(
    int Index,
    AnnotationType AnnotationType,
    TargetStructure Structure,
    int Label,
    bool IsAnchor,
    IReadOnlyList<RevisionView> Revisions);

public sealed record ExportRequest(IReadOnlyList<Guid>? LoopIds, Guid? TaskId, Guid? DatasetId);

public sealed record ExportJobView(
    Guid Id,
    ExportScope Scope,
    Guid? ScopeId,
    IReadOnlyList<Guid> LoopIds,
    ExportStatus Status,
    PersonView RequestedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt,
    long? SizeBytes,
    string? Error,
    string? FileUrl);

public sealed record CreateUserCommand(string Username, string DisplayName, Role Role, string Password);

/// <summary>Only the fields that are set change; the username never does.</summary>
public sealed record EditUserCommand(string? DisplayName, Role? Role);

public sealed record TaskSummary(Guid Id, string Name, AnnotationTaskStatus Status);

/// <summary>A suspended account, with the unfinished tasks that wait for it to be reactivated (or reassigned).</summary>
public sealed record SuspensionView(UserView User, IReadOnlyList<TaskSummary> UnfinishedTasks);

/// <summary>One frame's change against the previous frame, and whether the proposal makes it an anchor.</summary>
public sealed record FrameChangeView(int Index, double Motion, double Appearance, double Score, bool IsProposed);

/// <summary>A stretch between two proposed anchors and its share of the loop's change.</summary>
public sealed record IntervalShareView(int Start, int End, double Share);

/// <summary>
/// The proposed anchors (UC-13, DECISIONS 36 and 38): the fewest (at least two, within 20% of the frames) that leave no
/// frame more than the motion budget from the anchor it is filled in from, placed optimally. Nothing is saved: PUT
/// .../anchors does that.
/// </summary>
public sealed record AnchorProposalView(
    Guid LoopId,
    int FrameCount,
    int MaxAnchors,
    IReadOnlyList<int> Proposed,
    IReadOnlyList<int> Saved,
    double MotionWeight,
    double AppearanceWeight,
    IReadOnlyList<FrameChangeView> Frames,
    IReadOnlyList<IntervalShareView> Intervals);
