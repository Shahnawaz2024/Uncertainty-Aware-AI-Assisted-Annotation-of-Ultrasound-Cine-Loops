using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Starting, following and cancelling propagation jobs (module M5 of LLD 5.2; sequence of LLD 7.3).</summary>
public sealed class PropagationJobService(IAppDbContext db, IPropagationService propagation, IPropagationSignal signal, TimeProvider clock)
{
    /// <summary>
    /// The gate of LLD 7.3: the loop is In progress and edited by its Annotator (E02, E09), every anchor has a mask
    /// (E05), no job is active (E06) and the model service is ready (E07). The job then runs in the background.
    /// </summary>
    public async Task<JobView> StartAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureEditableBy(actor, task);
        if (!task.UsesPropagation)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, "An ROI-box task is drawn by hand on every frame; it has no propagation.");
        }

        var anchors = await db.AnchorFrames.Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).OrderBy(f => f).ToListAsync(ct);
        if (anchors.Count == 0)
        {
            anchors = AnchorProposal.Even(loop.FrameCount).ToList(); // the proposal's placement without change scores (DECISIONS 36)
            db.AnchorFrames.AddRange(anchors.Select(frame => new AnchorFrame(loop.Id, frame)));
        }

        var withMask = await db.Annotations
            .Where(a => a.LoopId == loop.Id && a.Scope == AnnotationScope.Working && a.CurrentRevisionNo > 0 && anchors.Contains(a.FrameIndex))
            .Select(a => a.FrameIndex)
            .ToListAsync(ct);
        PropagationGate.EnsureAnchorsAnnotated(anchors, withMask.ToHashSet());

        var active = await db.PropagationJobs.Where(j => j.LoopId == loop.Id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ToListAsync(ct);
        if (active.Count > 0)
        {
            throw new DomainException(ErrorCode.E06, ErrorKind.Conflict, "A propagation job is already running.");
        }

        var status = await propagation.GetStatusAsync(ct);
        if (!status.Ready)
        {
            throw DomainException.ServiceUnavailable("The inference service is not running or not ready.");
        }

        var now = clock.GetUtcNow();
        var job = PropagationJob.Queue(loop.Id, JobPurpose.Propagation, FrameInterval.Covering(anchors, loop.FrameCount), status.ModelId, actor.Id, active, now);
        db.PropagationJobs.Add(job);
        Audit.Record(db, now, actor, "PropagationStarted", nameof(PropagationJob), job.Id, loop.Id,
            new { intervals = job.Intervals.Select(i => new[] { i.Start, i.End }), model = status.ModelId, version = status.ModelVersion });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ClearChanges();
            throw new DomainException(ErrorCode.E06, ErrorKind.Conflict, "A propagation job is already running."); // two requests at once
        }

        signal.JobQueued();
        return JobView.From(job);
    }

    public async Task<JobView> GetAsync(User actor, Guid jobId, CancellationToken ct)
    {
        var job = await LoadAsync(jobId, ct);
        var task = await TaskOfLoopAsync(job.LoopId, ct);
        Access.EnsureCanView(actor, task);
        return JobView.From(job);
    }

    /// <summary>Cancels a job between intervals (LLD 11.2); a queued job is cancelled at once. Earlier masks stay current.</summary>
    public async Task<JobView> CancelAsync(User actor, Guid jobId, CancellationToken ct)
    {
        var job = await LoadAsync(jobId, ct);
        var task = await TaskOfLoopAsync(job.LoopId, ct);
        var owner = job.Purpose == JobPurpose.Repropagation ? task?.ReviewerId : task?.AnnotatorId;
        if (!actor.IsActive || owner != actor.Id)
        {
            throw DomainException.RoleNotAllowed("Only the person who runs the job's step can cancel it.");
        }

        // Atomic updates, so the worker claiming the job at the same moment cannot be overwritten.
        var now = clock.GetUtcNow();
        var cancelled = await db.PropagationJobs.Where(j => j.Id == jobId && j.Status == JobStatus.Queued).ExecuteUpdateAsync(
            set => set.SetProperty(j => j.Status, JobStatus.Cancelled).SetProperty(j => j.CancelRequested, true).SetProperty(j => j.FinishedAt, now), ct);
        if (cancelled == 0)
        {
            await db.PropagationJobs.Where(j => j.Id == jobId && j.Status == JobStatus.Running)
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.CancelRequested, true), ct);
        }

        Audit.Record(db, now, actor, "PropagationCancelRequested", nameof(PropagationJob), jobId, job.LoopId);
        await db.SaveChangesAsync(ct);
        db.ClearChanges();
        return JobView.From(await LoadAsync(jobId, ct));
    }

    /// <summary>Model, version, device and readiness; the client keeps Run propagation disabled until ready (LLD 2.3).</summary>
    public Task<PropagationServiceStatus> GetServiceStatusAsync(CancellationToken ct) => propagation.GetStatusAsync(ct);

    private async Task<PropagationJob> LoadAsync(Guid jobId, CancellationToken ct) =>
        await db.PropagationJobs.AsNoTracking().Include(j => j.Intervals).SingleOrDefaultAsync(j => j.Id == jobId, ct)
        ?? throw DomainException.NotFound("The propagation job");

    private async Task<AnnotationTask?> TaskOfLoopAsync(Guid loopId, CancellationToken ct)
    {
        var taskId = await db.CineLoops.Where(l => l.Id == loopId).Select(l => l.TaskId).SingleAsync(ct);
        return taskId is null ? null : await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
    }
}
