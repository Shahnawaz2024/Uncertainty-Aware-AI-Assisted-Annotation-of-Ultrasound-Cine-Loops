using EchoWave.Application.Abstractions;
using EchoWave.Application.Versions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Review;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Submission and the completeness report (module M8 of LLD 5.2: SubmissionService, CompletenessChecker).</summary>
public sealed class SubmissionService(IAppDbContext db, IArtifactStore store, TimeProvider clock)
{
    /// <summary>
    /// The Annotator submits (UC-11): checks 1 to 4 pass (E06, E05, E08), Submitted version vN is written as a folder
    /// of masks plus manifest.json, and the loop becomes Under review. Its working set is read-only from then on (E09).
    /// </summary>
    public async Task<VersionView> SubmitAsync(User actor, Guid loopId, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        await db.LockLoopAsync(loopId, ct);
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureEditableBy(actor, task);
        if (task.AnnotationType != AnnotationType.Mask)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, "Submitting ROI-box tasks is not built yet.");
        }

        var working = await Sets.LoadWorkingAsync(db, loop, ct);
        Completeness.Evaluate(working.Input).EnsureCanSubmit();

        var now = clock.GetUtcNow();
        var version = loop.Submit(actor, task, now);
        var dataset = await db.Datasets.AsNoTracking().SingleAsync(d => d.Id == task.DatasetId, ct);
        var frames = working.Frames.Values.OrderBy(f => f.Index).ToList();
        var manifest = new VersionManifest(
            loop.Id, loop.Name, version.Number, version.Kind, null, new PersonView(actor.Id, actor.DisplayName), now,
            task.Id, task.TargetStructure, task.TargetStructure.CamusLabel(), task.AnnotationType, task.EffectiveThreshold(dataset),
            loop.FrameCount, loop.Width, loop.Height, loop.FrameRate,
            frames.Select(f => f.ToManifest(withDecision: false)).ToList());

        var written = new List<string>();
        try
        {
            await VersionFolder.WriteAsync(store, manifest, frames.ToDictionary(f => f.Index, f => (f.MaskPath, f.Sha256)), written, ct);
            db.SetVersions.Add(version);
            await Loops.UpdateTaskStatusAsync(db, task, loop, ct);
            Audit.Record(db, now, actor, "LoopSubmitted", nameof(AnnotationSetVersion), version.Id, loop.Id,
                new { version = version.Number, flagged = frames.Count(f => f.Assessment?.IsFlagged == true) });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            foreach (var path in written)
            {
                store.Delete(path);
            }

            throw;
        }

        return new VersionView(version.Number, version.Kind, version.BasedOnNumber, manifest.CreatedBy, version.CreatedAt, manifest.Frames.Count);
    }

    /// <summary>
    /// The five checks of the loop's current set (screen 12): the working set before submission, the review set
    /// (vN plus review revisions and decisions) while Under review and once Approved.
    /// </summary>
    public async Task<CompletenessView> CompletenessAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);

        CompletenessReport report;
        int? version = null;
        if (loop.Status is LoopStatus.UnderReview or LoopStatus.Approved)
        {
            version = await Sets.ReviewedVersionAsync(db, loop, ct);
            report = Completeness.Evaluate((await Sets.LoadReviewAsync(db, store, loop, version.Value, ct)).Input);
        }
        else
        {
            report = Completeness.Evaluate((await Sets.LoadWorkingAsync(db, loop, ct)).Input);
        }

        return new CompletenessView(
            loop.Status,
            version,
            report.Checks.Select(c => new CheckView(c.Check, c.Status, c.Message, c.Frames)).ToList(),
            loop.Status == LoopStatus.InProgress && report.CanSubmit,
            loop.Status == LoopStatus.UnderReview && report.CanApprove);
    }
}
