using EchoWave.Domain.Propagation;
using EchoWave.Domain.Quality;
using EchoWave.Domain.Review;

namespace EchoWave.Domain.Entities;

/// <summary>A propagation or re-propagation run over one or more intervals (table propagation_jobs). One active job per loop.</summary>
public sealed class PropagationJob
{
    private readonly List<PropagationInterval> _intervals = [];

    private PropagationJob()
    {
    }

    private PropagationJob(Guid loopId, JobPurpose purpose, string modelId, Guid requestedBy, DateTimeOffset createdAt)
    {
        LoopId = loopId;
        Purpose = purpose;
        ModelId = Guard.Text(modelId, "The model id", 100);
        RequestedBy = requestedBy;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid LoopId { get; private set; }

    public JobPurpose Purpose { get; private set; }

    public JobStatus Status { get; private set; } = JobStatus.Queued;

    public string ModelId { get; private set; } = "";

    public Guid RequestedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public bool CancelRequested { get; private set; }

    public string? Error { get; private set; }

    /// <summary>For a re-propagation, the submitted version vN whose review revisions it writes.</summary>
    public int? VersionNumber { get; private set; }

    /// <summary>For a re-propagation, the frame the reviewer rejected; it is recorded as Re-propagated when the run succeeds.</summary>
    public int? RejectedFrame { get; private set; }

    public IReadOnlyList<PropagationInterval> Intervals => _intervals;

    public int IntervalsDone => _intervals.Count(interval => interval.Status == IntervalStatus.Succeeded);

    /// <summary>Frames the model has finished over all intervals, and the frames it fills in altogether.</summary>
    public int FramesDone => _intervals.Sum(interval => interval.FramesDone);

    public int FramesTotal => _intervals.Sum(interval => interval.FramesTotal);

    public bool IsActive => Status is JobStatus.Queued or JobStatus.Running;

    /// <summary>A queued job. E06 if the loop already has an active job.</summary>
    public static PropagationJob Queue(
        Guid loopId,
        JobPurpose purpose,
        IReadOnlyCollection<FrameInterval> intervals,
        string modelId,
        Guid requestedBy,
        IEnumerable<PropagationJob> jobsOfLoop,
        DateTimeOffset at)
    {
        if (jobsOfLoop.Any(job => job.LoopId == loopId && job.IsActive))
        {
            throw new DomainException(ErrorCode.E06, ErrorKind.Conflict, "A propagation job is already running.");
        }

        if (intervals.Count == 0)
        {
            throw DomainException.Invalid("A propagation job needs at least one interval.");
        }

        var job = new PropagationJob(loopId, purpose, modelId, requestedBy, at);
        foreach (var interval in intervals.OrderBy(interval => interval.Start))
        {
            job._intervals.Add(new PropagationInterval(job.Id, interval));
        }

        return job;
    }

    /// <summary>
    /// The reviewer rejected a frame of submitted version vN: one job over the interval between its nearest trusted
    /// frames (LLD 3.2, UC-20). E06 if the loop already has an active job.
    /// </summary>
    public static PropagationJob QueueRepropagation(
        Guid loopId,
        RepropagationPlan plan,
        int versionNumber,
        string modelId,
        Guid reviewerId,
        IEnumerable<PropagationJob> jobsOfLoop,
        DateTimeOffset at)
    {
        if (versionNumber < 1)
        {
            throw DomainException.Invalid("A re-propagation belongs to a submitted version.");
        }

        var job = Queue(loopId, JobPurpose.Repropagation, [plan.Interval], modelId, reviewerId, jobsOfLoop, at);
        job.VersionNumber = versionNumber;
        job.RejectedFrame = plan.RejectedFrame;
        return job;
    }

    /// <summary>The worker claims the job: Queued → Running.</summary>
    public void Start(DateTimeOffset at)
    {
        if (Status != JobStatus.Queued)
        {
            throw new InvalidOperationException($"Only a queued job can start; this one is {Status}.");
        }

        Status = JobStatus.Running;
        StartedAt = at;
    }

    /// <summary>The next interval to run in frame order, or null when none is left or cancel was requested.</summary>
    public PropagationInterval? NextInterval() =>
        CancelRequested ? null : _intervals.Where(interval => interval.Status == IntervalStatus.Pending).MinBy(interval => interval.Start);

    /// <summary>Cancel takes effect between intervals (LLD 11.2); a job that has not started is cancelled at once.</summary>
    public void RequestCancel(DateTimeOffset at)
    {
        if (!IsActive)
        {
            return;
        }

        CancelRequested = true;
        if (Status == JobStatus.Queued)
        {
            Status = JobStatus.Cancelled;
            FinishedAt = at;
        }
    }

    public void IntervalSucceeded(FrameInterval interval) => Find(interval).Succeed();

    /// <summary>A failed interval keeps its earlier masks; it can be retried alone in a new job.</summary>
    public void IntervalFailed(FrameInterval interval, string error) => Find(interval).Fail(error);

    /// <summary>Failed if any interval failed; Cancelled if stopped early; else Succeeded.</summary>
    public void Finish(DateTimeOffset at)
    {
        if (Status != JobStatus.Running)
        {
            throw new InvalidOperationException($"Only a running job can finish; this one is {Status}.");
        }

        var pending = _intervals.Any(interval => interval.Status == IntervalStatus.Pending);
        if (pending && !CancelRequested)
        {
            throw new InvalidOperationException("The job still has intervals to run.");
        }

        Status = _intervals.Any(interval => interval.Status == IntervalStatus.Failed)
            ? JobStatus.Failed
            : pending ? JobStatus.Cancelled : JobStatus.Succeeded;
        FinishedAt = at;
    }

    /// <summary>Start-up recovery (LLD 11.2): a job left running by a crash is marked failed; earlier masks stay current.</summary>
    public void FailAfterRestart(DateTimeOffset at)
    {
        if (Status != JobStatus.Running)
        {
            return;
        }

        Status = JobStatus.Failed;
        Error = "The API stopped while this job was running.";
        FinishedAt = at;
    }

    private PropagationInterval Find(FrameInterval interval) =>
        _intervals.SingleOrDefault(candidate => candidate.Start == interval.Start && candidate.End == interval.End)
        ?? throw new ArgumentException($"The job has no interval {interval}.", nameof(interval));
}

/// <summary>One interval of a job. Its results commit fully or not at all (LLD 11.2).</summary>
public sealed class PropagationInterval
{
    private PropagationInterval()
    {
    }

    internal PropagationInterval(Guid jobId, FrameInterval interval)
    {
        JobId = jobId;
        Start = interval.Start;
        End = interval.End;
        TrustedStart = interval.TrustedStart;
        TrustedEnd = interval.TrustedEnd;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid JobId { get; private set; }

    public int Start { get; private set; }

    public int End { get; private set; }

    /// <summary>False for the frames before the first anchor: frame Start is filled in, tracked from End only.</summary>
    public bool TrustedStart { get; private set; } = true;

    /// <summary>False for the frames after the last anchor: frame End is filled in, tracked from Start only.</summary>
    public bool TrustedEnd { get; private set; } = true;

    public IntervalStatus Status { get; private set; } = IntervalStatus.Pending;

    public string? Error { get; private set; }

    /// <summary>
    /// How many of the frames to fill the model has finished, as it reports them while the interval runs (frames are
    /// done in frame order, so these are the first ones). All of them once the interval has succeeded.
    /// </summary>
    public int FramesDone { get; private set; }

    /// <summary>The frames the model fills in: every frame of the interval except its trusted ends.</summary>
    public int FramesTotal => Frames.FramesToFill.Count;

    public FrameInterval Frames => new(Start, End, TrustedStart, TrustedEnd);

    internal void Succeed()
    {
        EnsurePending();
        Status = IntervalStatus.Succeeded;
        FramesDone = FramesTotal;
    }

    internal void Fail(string error)
    {
        EnsurePending();
        Status = IntervalStatus.Failed;
        Error = Guard.Text(error, "The error", 2000);
    }

    private void EnsurePending()
    {
        if (Status != IntervalStatus.Pending)
        {
            throw new InvalidOperationException($"Interval {Frames} has already finished.");
        }
    }
}

/// <summary>One propagated frame of a job (table propagation_frame_results): its masks, U, A, R and flag.</summary>
public sealed class FrameResult
{
    private FrameResult()
    {
    }

    /// <summary>Scores the frame with the rules of LLD 3.2 as it is created, so R always matches U and A.</summary>
    public FrameResult(
        Guid jobId,
        int frameIndex,
        FusionMethod method,
        string fusedMaskPath,
        string? forwardMaskPath,
        string? backwardMaskPath,
        double? uncertainty,
        double? agreement,
        bool emptyMask,
        double threshold,
        double weight = Reliability.StartingWeight)
    {
        if (frameIndex < 0)
        {
            throw DomainException.Invalid("Frame numbers start at 0.");
        }

        var assessment = Reliability.Assess(uncertainty, agreement, emptyMask, threshold, weight);
        JobId = jobId;
        FrameIndex = frameIndex;
        Method = method;
        FusedMaskPath = Guard.Text(fusedMaskPath, "The mask path", 1000);
        ForwardMaskPath = forwardMaskPath;
        BackwardMaskPath = backwardMaskPath;
        Uncertainty = uncertainty;
        Agreement = agreement;
        Score = assessment.Score;
        IsFlagged = assessment.IsFlagged;
        FlagReason = assessment.Reason;
    }

    /// <summary>
    /// Applies the stretch rule (<see cref="Reliability.AssessStretch"/>) to the results of one stretch: when any is
    /// flagged, the others are flagged as <see cref="FlagReason.WeakStretch"/>. Scores do not change. Only a stretch
    /// scored with the agreement A of two tracks (between two trusted frames) is flagged as a whole; without A, R = 1 − U
    /// is a per-frame score and each frame keeps its own flag. One-sided stretches are not passed here: their A compares
    /// each frame's track with its own U-Net mask, so it is a per-frame score too (DECISIONS 36).
    /// </summary>
    public static void FlagStretch(IReadOnlyList<FrameResult> stretch)
    {
        ArgumentNullException.ThrowIfNull(stretch);
        if (!stretch.Any(r => r.Agreement is not null))
        {
            return;
        }

        var assessed = Reliability.AssessStretch(stretch.Select(r => new FrameAssessment(r.Score, r.IsFlagged, r.FlagReason)).ToList());
        for (var i = 0; i < stretch.Count; i++)
        {
            stretch[i].IsFlagged = assessed[i].IsFlagged;
            stretch[i].FlagReason = assessed[i].Reason;
        }
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid JobId { get; private set; }

    public int FrameIndex { get; private set; }

    public FusionMethod Method { get; private set; }

    /// <summary>The frame's result: the fused mask for SAM 2, the only mask for the U-Net.</summary>
    public string FusedMaskPath { get; private set; } = "";

    public string? ForwardMaskPath { get; private set; }

    public string? BackwardMaskPath { get; private set; }

    public double? Uncertainty { get; private set; }

    public double? Agreement { get; private set; }

    public double? Score { get; private set; }

    public bool IsFlagged { get; private set; }

    public FlagReason? FlagReason { get; private set; }
}

/// <summary>A model file the inference service ran (table model_versions), as GET /v1/health reports it.</summary>
public sealed class ModelVersion
{
    private ModelVersion()
    {
    }

    public ModelVersion(string modelId, string version, DateTimeOffset firstSeenAt)
    {
        ModelId = Guard.Text(modelId, "The model id", 100);
        Version = Guard.Text(version, "The model version", 100);
        FirstSeenAt = firstSeenAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public string ModelId { get; private set; } = "";

    /// <summary>For the U-Net, the first 12 hex digits of the model file's SHA-256.</summary>
    public string Version { get; private set; } = "";

    public DateTimeOffset FirstSeenAt { get; private set; }
}
