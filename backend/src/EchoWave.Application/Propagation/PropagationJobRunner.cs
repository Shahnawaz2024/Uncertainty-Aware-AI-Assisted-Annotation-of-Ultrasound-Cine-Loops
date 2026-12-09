using EchoWave.Application.Abstractions;
using EchoWave.Application.Services;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EchoWave.Application.Propagation;

/// <summary>
/// Runs queued propagation jobs (LLD 7.4). For each interval it reads the frames and the trusted masks at both ends,
/// calls the model, checks the returned masks, and stores the frame results, revisions and flags in one transaction.
/// Trusted frames are never overwritten. A failed interval keeps its earlier masks; the next interval still runs.
/// </summary>
public sealed class PropagationJobRunner(
    IAppDbContext db,
    IPropagationService propagation,
    IArtifactStore store,
    IImageCodec codec,
    TimeProvider clock,
    ILogger<PropagationJobRunner> logger)
{
    /// <summary>Start-up recovery (LLD 11.2): jobs left running by a crash are marked failed.</summary>
    public async Task<int> RecoverAsync(CancellationToken ct)
    {
        var running = await db.PropagationJobs.Where(job => job.Status == JobStatus.Running).ToListAsync(ct);
        foreach (var job in running)
        {
            job.FailAfterRestart(clock.GetUtcNow());
        }

        if (running.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Marked {Count} propagation job(s) left running by a restart as failed", running.Count);
        }

        return running.Count;
    }

    /// <summary>Runs the oldest queued job. Returns false when there is none.</summary>
    public async Task<bool> RunNextJobAsync(CancellationToken ct)
    {
        var jobId = await db.PropagationJobs
            .Where(job => job.Status == JobStatus.Queued)
            .OrderBy(job => job.CreatedAt)
            .Select(job => job.Id)
            .FirstOrDefaultAsync(ct);
        if (jobId == Guid.Empty)
        {
            return false;
        }

        // Claim the job in one statement, so a cancel arriving at the same moment cannot be overwritten.
        var startedAt = clock.GetUtcNow();
        var claimed = await db.PropagationJobs
            .Where(job => job.Id == jobId && job.Status == JobStatus.Queued)
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, JobStatus.Running).SetProperty(job => job.StartedAt, startedAt), ct);
        if (claimed == 0)
        {
            return true;
        }

        // The update bypassed the change tracker, so drop any stale copy before loading the job.
        db.ClearChanges();
        var job = await LoadJobAsync(jobId, ct);
        var run = await PrepareAsync(job, ct);
        logger.LogInformation(
            "Job {JobId}: {Purpose} of loop {LoopId}, {Intervals} interval(s), structure {Structure}, threshold {Threshold}",
            job.Id, job.Purpose, run.Loop.Id, job.Intervals.Count, run.Task.TargetStructure, run.Threshold);

        foreach (var interval in job.Intervals.Where(i => i.Status == IntervalStatus.Pending).OrderBy(i => i.Start).Select(i => i.Frames).ToList())
        {
            if (await CancelRequestedAsync(job.Id, ct))
            {
                job.RequestCancel(clock.GetUtcNow());
                break;
            }

            var written = new List<string>();
            try
            {
                await StoreIntervalAsync(job, run, interval, written, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                foreach (var path in written)
                {
                    store.Delete(path);
                }

                db.ClearChanges();
                job = await LoadJobAsync(job.Id, ct);
                var reason = Describe(error);
                logger.LogWarning(error, "Job {JobId}: interval {Interval} failed: {Reason}", job.Id, interval, reason);
                job.IntervalFailed(interval, reason);
                await db.SaveChangesAsync(ct);
            }
        }

        if (!job.CancelRequested && await CancelRequestedAsync(job.Id, ct))
        {
            job.RequestCancel(clock.GetUtcNow());
        }

        job.Finish(clock.GetUtcNow());
        Audit.Record(db, clock.GetUtcNow(), (Guid?)null,
            job.Purpose == JobPurpose.Repropagation ? "RepropagationFinished" : "PropagationFinished", nameof(PropagationJob), job.Id, job.LoopId,
            new
            {
                status = job.Status.ToString(),
                intervalsDone = job.IntervalsDone,
                intervalsTotal = job.Intervals.Count,
                version = job.VersionNumber,
                rejectedFrame = job.RejectedFrame,
                error = job.Intervals.FirstOrDefault(i => i.Error is not null)?.Error,
            });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Job {JobId}: {Status}, {Done} of {Total} interval(s) done", job.Id, job.Status, job.IntervalsDone, job.Intervals.Count);
        return true;
    }

    private async Task StoreIntervalAsync(PropagationJob job, RunContext run, FrameInterval interval, List<string> written, CancellationToken ct)
    {
        var frames = await db.Frames.AsNoTracking()
            .Where(frame => frame.LoopId == run.Loop.Id && frame.FrameIndex >= interval.Start && frame.FrameIndex <= interval.End)
            .OrderBy(frame => frame.FrameIndex)
            .ToListAsync(ct);
        if (frames.Count != interval.End - interval.Start + 1)
        {
            throw new InvalidOperationException($"Frames {interval} are not all stored.");
        }

        var annotations = await db.Annotations.Include(annotation => annotation.Revisions)
            .Where(annotation => annotation.LoopId == run.Loop.Id
                && annotation.Scope == run.Scope
                && annotation.VersionNumber == run.VersionNumber
                && annotation.FrameIndex >= interval.Start
                && annotation.FrameIndex <= interval.End)
            .ToDictionaryAsync(annotation => annotation.FrameIndex, ct);

        // The interval's trusted ends: anchors, or the nearest accepted or corrected frames. A one-sided interval at the
        // loop's first or last frame has only one (DECISIONS 36).
        var trusted = new List<TrustedMask>();
        foreach (var end in new[] { interval.TrustedStart ? interval.Start : -1, interval.TrustedEnd ? interval.End : -1 }.Where(end => end >= 0))
        {
            trusted.Add(new TrustedMask(end, await TrustedMaskPathAsync(run, annotations, end, ct)));
        }

        var request = new PropagationRequest(
            Guid.NewGuid(),
            run.Loop.Id,
            interval.Start,
            interval.End,
            frames.Select(frame => new FrameFile(frame.FrameIndex, frame.ImagePath)).ToList(),
            trusted,
            job.ModelId,
            run.Task.TargetStructure);
        logger.LogInformation("Job {JobId}: frames {Interval}, request {RequestId}", job.Id, interval, request.RequestId.ToString("N"));
        var result = await PropagateShowingProgressAsync(job, interval, request, ct);

        var returned = result.Frames.ToDictionary(frame => frame.FrameIndex);
        if (returned.Count != frames.Count || frames.Any(frame => !returned.ContainsKey(frame.FrameIndex)))
        {
            throw new InvalidOperationException("The model did not return every frame of the interval.");
        }

        // A re-propagation stores its results under the loop's lock, after the model call, so a decision made meanwhile is
        // seen: an accepted or corrected frame is trusted and never overwritten (LLD 3.2 rule 3).
        await using var transaction = run.Scope == AnnotationScope.Review ? await db.BeginTransactionAsync(ct) : null;
        var trustedInReview = new HashSet<int>();
        if (transaction is not null)
        {
            await db.LockLoopAsync(run.Loop.Id, ct);
            trustedInReview = (await db.ReviewDecisions.AsNoTracking()
                    .Where(d => d.LoopId == run.Loop.Id && d.VersionNumber == run.VersionNumber && d.IsTrusted)
                    .Select(d => d.FrameIndex)
                    .ToListAsync(ct))
                .ToHashSet();
        }

        var now = clock.GetUtcNow();
        var model = await db.ModelVersions.SingleOrDefaultAsync(m => m.ModelId == result.ModelId && m.Version == result.ModelVersion, ct);
        if (model is null)
        {
            model = new ModelVersion(result.ModelId, result.ModelVersion, now);
            db.ModelVersions.Add(model);
        }

        var stretch = new List<FrameResult>();
        foreach (var index in interval.FramesToFill)
        {
            if (run.Anchors.Contains(index) || trustedInReview.Contains(index))
            {
                continue; // a trusted frame is never overwritten
            }

            var frame = returned[index];
            var structurePixels = CheckMask(frame, run.Loop);
            var path = ArtifactPaths.JobMask(run.Loop.Id, job.Id, "fused", index);
            var stored = await store.WriteAsync(path, frame.MaskPng, ct);
            written.Add(path);

            var frameResult = new FrameResult(
                job.Id, index, result.Method, path, null, null, frame.Uncertainty, frame.Agreement, structurePixels == 0, run.Threshold);
            db.FrameResults.Add(frameResult);
            stretch.Add(frameResult);
            if (!annotations.TryGetValue(index, out var annotation))
            {
                annotation = new Annotation(run.Loop.Id, index, run.Scope, run.VersionNumber);
                db.Annotations.Add(annotation);
            }

            db.AnnotationRevisions.Add(annotation.SaveMask(RevisionOrigin.Propagated, path, stored.Sha256, null, model.Id, now));
            annotation.MarkUpToDate();
        }

        // The untrusted frames of a stretch between two trusted frames go to review together when any of them is flagged
        // (DECISIONS 34). A one-sided stretch's frames are scored one by one (DECISIONS 36), so each keeps its own flag.
        if (!interval.IsOneSided)
        {
            FrameResult.FlagStretch(stretch);
        }

        if (job.RejectedFrame is { } rejected && interval.Contains(rejected))
        {
            // The rejected frame is recorded as Re-propagated, so it returns to the queue for a new decision (LLD 3.2 rule 4).
            var decision = await db.ReviewDecisions.SingleOrDefaultAsync(
                d => d.LoopId == run.Loop.Id && d.VersionNumber == run.VersionNumber && d.FrameIndex == rejected, ct);
            if (decision is null)
            {
                db.ReviewDecisions.Add(new ReviewDecision(run.Loop.Id, run.VersionNumber!.Value, rejected, DecisionType.Repropagated, job.RequestedBy, now));
            }
            else
            {
                decision.Change(DecisionType.Repropagated, job.RequestedBy, now);
            }
        }

        job.IntervalSucceeded(interval);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
    }

    /// <summary>
    /// Calls the model and, while it works, saves how many of the interval's frames are done, so the job's status shows
    /// the frames finished so far. The count is written straight to the row (the tracked interval is not touched), and only
    /// from this method's own flow, between waits, so the context is never used by two threads at once.
    /// </summary>
    private async Task<PropagationResult> PropagateShowingProgressAsync(
        PropagationJob job, FrameInterval interval, PropagationRequest request, CancellationToken ct)
    {
        var latest = new LatestProgress();
        var call = propagation.PropagateAsync(request, latest, ct);
        var intervalId = job.Intervals.Single(i => i.Start == interval.Start && i.End == interval.End).Id;
        var saved = 0;
        while (!call.IsCompleted)
        {
            await Task.WhenAny(call, Task.Delay(ProgressSaveInterval, ct));
            var done = Math.Min(latest.FramesDone, interval.FramesToFill.Count);
            if (done > saved && !call.IsCompleted)
            {
                await db.PropagationIntervals.Where(i => i.Id == intervalId)
                    .ExecuteUpdateAsync(set => set.SetProperty(i => i.FramesDone, done), ct);
                saved = done;
            }
        }

        return await call;
    }

    /// <summary>How often the frames done are saved while an interval runs.</summary>
    public static TimeSpan ProgressSaveInterval { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>Keeps only the newest report; the model's client reports from its own thread.</summary>
    private sealed class LatestProgress : IProgress<PropagationProgress>
    {
        private int _framesDone;

        public int FramesDone => Volatile.Read(ref _framesDone);

        public void Report(PropagationProgress value) => Volatile.Write(ref _framesDone, value.FramesDone);
    }

    /// <summary>The current mask of a trusted frame: its review revision during review, else its working mask.</summary>
    private async Task<string> TrustedMaskPathAsync(RunContext run, Dictionary<int, Annotation> annotations, int frame, CancellationToken ct)
    {
        if (annotations.TryGetValue(frame, out var annotation) && annotation.Current?.MaskPath is { } path)
        {
            return path;
        }

        if (run.Scope == AnnotationScope.Review)
        {
            var working = await db.Annotations.AsNoTracking().Include(a => a.Revisions)
                .SingleOrDefaultAsync(a => a.LoopId == run.Loop.Id && a.Scope == AnnotationScope.Working && a.FrameIndex == frame, ct);
            if (working?.Current?.MaskPath is { } workingPath)
            {
                return workingPath;
            }
        }

        throw new InvalidOperationException($"Frame {frame} has no mask to propagate from.");
    }

    /// <summary>The returned mask must be a frame-sized PNG holding only 0 and 255; returns its structure pixels.</summary>
    private long CheckMask(PropagatedFrame frame, CineLoop loop)
    {
        var image = codec.TryDecodeGray(frame.MaskPng)
            ?? throw new InvalidOperationException($"The mask of frame {frame.FrameIndex} is not a readable PNG.");
        if (image.Width != loop.Width || image.Height != loop.Height)
        {
            throw new InvalidOperationException(
                $"The mask of frame {frame.FrameIndex} is {image.Width}x{image.Height}, but the frames are {loop.Width}x{loop.Height}.");
        }

        long structurePixels = 0;
        foreach (var value in image.Pixels)
        {
            if (value == 255)
            {
                structurePixels++;
            }
            else if (value != 0)
            {
                throw new InvalidOperationException($"The mask of frame {frame.FrameIndex} holds values other than 0 and 255.");
            }
        }

        return structurePixels;
    }

    private async Task<RunContext> PrepareAsync(PropagationJob job, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleAsync(l => l.Id == job.LoopId, ct);
        var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == loop.TaskId, ct);
        var dataset = await db.Datasets.AsNoTracking().SingleAsync(d => d.Id == task.DatasetId, ct);
        var anchors = await db.AnchorFrames.AsNoTracking().Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).ToListAsync(ct);
        var review = job.Purpose == JobPurpose.Repropagation;
        return new RunContext(
            loop,
            task,
            task.EffectiveThreshold(dataset),
            review ? AnnotationScope.Review : AnnotationScope.Working,
            review ? job.VersionNumber : null,
            anchors.ToHashSet());
    }

    private Task<PropagationJob> LoadJobAsync(Guid jobId, CancellationToken ct) =>
        db.PropagationJobs.Include(job => job.Intervals).SingleAsync(job => job.Id == jobId, ct);

    private Task<bool> CancelRequestedAsync(Guid jobId, CancellationToken ct) =>
        db.PropagationJobs.AsNoTracking().Where(job => job.Id == jobId).Select(job => job.CancelRequested).SingleAsync(ct);

    private static string Describe(Exception error) => error switch
    {
        DomainException { Details: var details } domain when details.TryGetValue("reason", out var reason) => $"{domain.Message} {reason}",
        DomainException domain => domain.Message,
        _ => error.Message,
    };

    private sealed record RunContext(
        CineLoop Loop,
        AnnotationTask Task,
        double Threshold,
        AnnotationScope Scope,
        int? VersionNumber,
        IReadOnlySet<int> Anchors);
}
