using EchoWave.Domain.Quality;

namespace EchoWave.Domain.Entities;

/// <summary>A task (table annotation_tasks): one target structure, one Annotator and one Expert Reviewer.</summary>
public sealed class AnnotationTask
{
    private AnnotationTask()
    {
    }

    private AnnotationTask(
        Guid datasetId,
        string name,
        TargetStructure structure,
        AnnotationType type,
        Guid annotatorId,
        Guid reviewerId,
        double? thresholdOverride,
        DateOnly? dueDate,
        DateTimeOffset createdAt)
    {
        DatasetId = datasetId;
        Name = name;
        TargetStructure = structure;
        AnnotationType = type;
        AnnotatorId = annotatorId;
        ReviewerId = reviewerId;
        ThresholdOverride = thresholdOverride;
        DueDate = dueDate;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid DatasetId { get; private set; }

    public string Name { get; private set; } = "";

    public TargetStructure TargetStructure { get; private set; }

    public AnnotationType AnnotationType { get; private set; }

    /// <summary>Replaces the dataset's threshold for this task's structure when set.</summary>
    public double? ThresholdOverride { get; private set; }

    public Guid AnnotatorId { get; private set; }

    public Guid ReviewerId { get; private set; }

    public AnnotationTaskStatus Status { get; private set; } = AnnotationTaskStatus.Pending;

    public DateOnly? DueDate { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Propagation fills in masks only. An ROI-box task is drawn by hand on every frame (TC-EW-AN02).</summary>
    public bool UsesPropagation => AnnotationType == AnnotationType.Mask;

    /// <summary>A new, Pending task. The Annotator and the Expert Reviewer must be active and different people (LLD 9.4).</summary>
    public static AnnotationTask Create(
        Dataset dataset,
        string name,
        TargetStructure structure,
        AnnotationType type,
        User annotator,
        User reviewer,
        DateTimeOffset createdAt,
        double? thresholdOverride = null,
        DateOnly? dueDate = null)
    {
        if (annotator.Id == reviewer.Id)
        {
            throw DomainException.Invalid("The Annotator and the Expert Reviewer must be different people.");
        }

        if (annotator.Role != Role.Annotator || !annotator.IsActive)
        {
            throw DomainException.Invalid($"{annotator.Username} is not an active Annotator.");
        }

        if (reviewer.Role != Role.ExpertReviewer || !reviewer.IsActive)
        {
            throw DomainException.Invalid($"{reviewer.Username} is not an active Expert Reviewer.");
        }

        if (thresholdOverride is { } threshold)
        {
            Reliability.ValidateThreshold(threshold);
        }

        var taskName = Guard.Text(name, "The task name");
        return new AnnotationTask(dataset.Id, taskName, structure, type, annotator.Id, reviewer.Id, thresholdOverride, dueDate, createdAt);
    }

    /// <summary>The task's override if it has one, else the dataset's threshold for the task's structure.</summary>
    public double EffectiveThreshold(Dataset dataset)
    {
        if (dataset.Id != DatasetId)
        {
            throw new ArgumentException("The task belongs to another dataset.", nameof(dataset));
        }

        return ThresholdOverride ?? dataset.ThresholdFor(TargetStructure);
    }

    public void OverrideThreshold(double? threshold)
    {
        if (threshold is { } value)
        {
            Reliability.ValidateThreshold(value);
        }

        ThresholdOverride = threshold;
    }

    /// <summary>Pending until a loop is opened; Completed when every loop is approved (UC-22).</summary>
    public void UpdateStatus(IReadOnlyCollection<LoopStatus> loopStatuses)
    {
        Status = loopStatuses.Count > 0 && loopStatuses.All(status => status == LoopStatus.Approved)
            ? AnnotationTaskStatus.Completed
            : loopStatuses.Any(status => status != LoopStatus.NotStarted)
                ? AnnotationTaskStatus.InProgress
                : AnnotationTaskStatus.Pending;
    }
}
