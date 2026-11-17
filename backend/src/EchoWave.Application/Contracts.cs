using EchoWave.Domain;
using EchoWave.Domain.Entities;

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
    Guid ReviewerId,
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

public sealed record IntervalView(int Start, int End, IntervalStatus Status, string? Error);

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
    DateTimeOffset? FinishedAt)
{
    public static JobView From(PropagationJob job) => new(
        job.Id,
        job.LoopId,
        job.Purpose,
        job.Status,
        job.IntervalsDone,
        job.Intervals.Count,
        job.CancelRequested,
        job.Intervals.OrderBy(i => i.Start).Select(i => new IntervalView(i.Start, i.End, i.Status, i.Error)).ToList(),
        job.CreatedAt,
        job.StartedAt,
        job.FinishedAt);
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
    Guid ReviewerId,
    double? ThresholdOverride,
    DateOnly? DueDate,
    IReadOnlyList<Guid> LoopIds);
