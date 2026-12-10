namespace EchoWave.Domain.Entities;

/// <summary>
/// One cine loop (table cine_loops). Its status decides who may act and when a version is written (LLD 6.3):
/// Not started → In progress → Under review → Returned for correction (→ In progress) or Approved.
/// </summary>
public sealed class CineLoop
{
    public const int MinFrames = 2;
    public const int MaxFrames = 300;

    private CineLoop()
    {
    }

    public CineLoop(
        Guid datasetId,
        string name,
        string sourcePath,
        string sourceSha256,
        int frameCount,
        int width,
        int height,
        double? frameRate,
        DateTimeOffset createdAt,
        Guid? id = null)
    {
        Id = id ?? Guid.CreateVersion7(); // the upload chooses the id first, so its files can live under loops/{id}/
        Name = Guard.Text(name, "The cine loop name");
        if (frameCount is < MinFrames or > MaxFrames)
        {
            throw new DomainException(
                ErrorCode.E03,
                ErrorKind.Invalid,
                $"{Name} has {frameCount} frames; a cine loop needs {MinFrames} to {MaxFrames}.");
        }

        if (width <= 0 || height <= 0)
        {
            throw DomainException.Invalid($"{Name} has an invalid frame size of {width}x{height}.");
        }

        if (frameRate is { } rate && (double.IsNaN(rate) || rate <= 0))
        {
            throw DomainException.Invalid("The frame rate must be positive.");
        }

        DatasetId = datasetId;
        SourcePath = Guard.Text(sourcePath, "The source path", 1000);
        SourceSha256 = Guard.Sha256(sourceSha256, "The source hash");
        FrameCount = frameCount;
        Width = width;
        Height = height;
        FrameRate = frameRate;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid DatasetId { get; private set; }

    public Guid? TaskId { get; private set; }

    public string Name { get; private set; } = "";

    public string SourcePath { get; private set; } = "";

    /// <summary>Unique within a dataset, so the same file is not uploaded twice.</summary>
    public string SourceSha256 { get; private set; } = "";

    public int FrameCount { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public double? FrameRate { get; private set; }

    public LoopStatus Status { get; private set; } = LoopStatus.NotStarted;

    /// <summary>The number of the newest version; versions count up per loop (v1, v2, v3).</summary>
    public int LatestVersion { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public int LastFrame => FrameCount - 1;

    /// <summary>
    /// What a role may do to a loop in each status: the table of LLD 6.3 with two roles (DECISIONS 37). Under review, the
    /// Annotator checks the flagged frames and the Manager approves or returns the set once they are decided.
    /// </summary>
    public static IReadOnlySet<LoopAction> PermittedActions(LoopStatus status, Role role) => (status, role) switch
    {
        (LoopStatus.NotStarted, Role.Annotator) => Actions(LoopAction.Open),
        (LoopStatus.InProgress, Role.Annotator) => Actions(LoopAction.EditAnchorsAndMasks, LoopAction.Propagate, LoopAction.Submit),
        (LoopStatus.UnderReview, Role.Annotator) => Actions(LoopAction.Accept, LoopAction.Correct, LoopAction.Repropagate),
        (LoopStatus.UnderReview, Role.Manager) => Actions(LoopAction.Return, LoopAction.Approve),
        (LoopStatus.ReturnedForCorrection, Role.Annotator) => Actions(LoopAction.Reopen),
        (LoopStatus.Approved, Role.Manager) => Actions(LoopAction.Export),
        _ => Actions(),
    };

    /// <summary>Adds the loop to a task of the same dataset, before anyone has opened it.</summary>
    public void AssignTo(AnnotationTask task)
    {
        if (task.DatasetId != DatasetId)
        {
            throw DomainException.Invalid("A task can only hold cine loops from its own dataset.");
        }

        if (TaskId == task.Id)
        {
            return;
        }

        if (TaskId is not null)
        {
            throw DomainException.Invalid($"{Name} already belongs to another task.");
        }

        if (Status != LoopStatus.NotStarted)
        {
            throw DomainException.StateNotAllowed("added to a task", Status);
        }

        TaskId = task.Id;
    }

    /// <summary>True only while the loop is In progress and the user is the task's active Annotator.</summary>
    public bool CanEdit(User user, AnnotationTask task) =>
        Status == LoopStatus.InProgress && TaskId == task.Id && user.IsActive && user.Id == task.AnnotatorId;

    /// <summary>The Annotator opens the loop: Not started → In progress. Opening it again changes nothing.</summary>
    public void Open(User user, AnnotationTask task)
    {
        EnsureActor(user, task, task.AnnotatorId);
        if (Status == LoopStatus.InProgress)
        {
            return;
        }

        EnsureStatus(LoopStatus.NotStarted, "opened");
        Status = LoopStatus.InProgress;
    }

    /// <summary>Anchors and masks of the working set change only by the Annotator, while In progress (E09 once submitted).</summary>
    public void EnsureEditableBy(User user, AnnotationTask task)
    {
        EnsureActor(user, task, task.AnnotatorId);
        if (Status is LoopStatus.UnderReview or LoopStatus.Approved)
        {
            throw DomainException.ReadOnly(Status);
        }

        EnsureStatus(LoopStatus.InProgress, "edited");
    }

    /// <summary>Accept, correct and re-propagate: the task's Annotator, while the loop is Under review (E09 once approved).</summary>
    public void EnsureReviewableBy(User user, AnnotationTask task)
    {
        EnsureActor(user, task, task.AnnotatorId);
        if (Status == LoopStatus.Approved)
        {
            throw DomainException.ReadOnly(Status);
        }

        EnsureStatus(LoopStatus.UnderReview, "reviewed");
    }

    /// <summary>Return and approve: a Manager, while the loop is Under review (E09 once approved; DECISIONS 37).</summary>
    public void EnsureApprovableBy(User user, AnnotationTask task)
    {
        EnsureManager(user, task);
        if (Status == LoopStatus.Approved)
        {
            throw DomainException.ReadOnly(Status);
        }

        EnsureStatus(LoopStatus.UnderReview, "approved or returned");
    }

    /// <summary>The Annotator submits: In progress → Under review, writing Submitted version vN.</summary>
    public AnnotationSetVersion Submit(User user, AnnotationTask task, DateTimeOffset at)
    {
        EnsureActor(user, task, task.AnnotatorId);
        EnsureStatus(LoopStatus.InProgress, "submitted");
        var version = AnnotationSetVersion.Submitted(Id, LatestVersion + 1, user.Id, at);
        LatestVersion = version.Number;
        Status = LoopStatus.UnderReview;
        return version;
    }

    /// <summary>The Manager returns the set with a reason: Under review → Returned for correction. No version is written.</summary>
    public LoopReturn Return(User manager, AnnotationTask task, string reason, DateTimeOffset at)
    {
        EnsureManager(manager, task);
        EnsureStatus(LoopStatus.UnderReview, "returned");
        var loopReturn = new LoopReturn(Id, LatestVersion, reason, manager.Id, at);
        Status = LoopStatus.ReturnedForCorrection;
        return loopReturn;
    }

    /// <summary>The Annotator reopens a returned set: Returned for correction → In progress.</summary>
    public void Reopen(User user, AnnotationTask task)
    {
        EnsureActor(user, task, task.AnnotatorId);
        EnsureStatus(LoopStatus.ReturnedForCorrection, "reopened");
        Status = LoopStatus.InProgress;
    }

    /// <summary>The Manager approves: Under review → Approved, writing Approved version vN+1 = vN plus the review revisions. Final.</summary>
    public AnnotationSetVersion Approve(User manager, AnnotationTask task, DateTimeOffset at)
    {
        EnsureManager(manager, task);
        EnsureStatus(LoopStatus.UnderReview, "approved");
        var version = AnnotationSetVersion.Approved(Id, LatestVersion + 1, LatestVersion, manager.Id, at);
        LatestVersion = version.Number;
        Status = LoopStatus.Approved;
        return version;
    }

    private static HashSet<LoopAction> Actions(params LoopAction[] actions) => [.. actions];

    private void EnsureManager(User user, AnnotationTask task)
    {
        if (TaskId != task.Id)
        {
            throw DomainException.Invalid($"{Name} is not part of the task {task.Name}.");
        }

        if (!user.IsActive || user.Role != Role.Manager)
        {
            throw DomainException.RoleNotAllowed(user.IsActive ? "Only a Manager can do this." : "The account is suspended.");
        }
    }

    private void EnsureActor(User user, AnnotationTask task, Guid requiredUserId)
    {
        if (TaskId != task.Id)
        {
            throw DomainException.Invalid($"{Name} is not part of the task {task.Name}.");
        }

        if (!user.IsActive)
        {
            throw DomainException.RoleNotAllowed("The account is suspended.");
        }

        if (user.Id != requiredUserId)
        {
            throw DomainException.RoleNotAllowed("Only the task's Annotator can do this.");
        }
    }

    private void EnsureStatus(LoopStatus required, string action)
    {
        if (Status != required)
        {
            throw DomainException.StateNotAllowed(action, Status);
        }
    }
}
