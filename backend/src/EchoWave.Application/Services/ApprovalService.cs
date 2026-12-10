using EchoWave.Application.Abstractions;
using EchoWave.Application.Versions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Review;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Approval (module M8 of LLD 5.2: ApprovalService; UC-22).</summary>
public sealed class ApprovalService(IAppDbContext db, IArtifactStore store, TimeProvider clock)
{
    /// <summary>
    /// The Manager approves (DECISIONS 37): the five checks run again (E10 with the failing checks), Approved version vN+1 = vN plus
    /// the review revisions is written with every decision, and the loop is locked. The task completes when all its
    /// loops are approved.
    /// </summary>
    public async Task<VersionView> ApproveAsync(User actor, Guid loopId, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        await db.LockLoopAsync(loopId, ct);
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureApprovableBy(actor, task);
        var set = await Sets.LoadReviewAsync(db, store, loop, loop.LatestVersion, ct);
        Completeness.Evaluate(set.Input).EnsureCanApprove();

        var now = clock.GetUtcNow();
        var version = loop.Approve(actor, task, now);
        var submitted = set.Submitted;
        var manifest = submitted with
        {
            Version = version.Number,
            Kind = version.Kind,
            BasedOn = set.Version,
            CreatedBy = new PersonView(actor.Id, actor.DisplayName),
            CreatedAt = now,
            Frames = set.Frames.Select(f => f.ToManifest(withDecision: true)).ToList(),
        };

        var written = new List<string>();
        try
        {
            await VersionFolder.WriteAsync(store, manifest, set.Frames.ToDictionary(f => f.Index, f => (f.MaskPath, f.Sha256)), written, ct);
            db.SetVersions.Add(version);
            await Loops.UpdateTaskStatusAsync(db, task, loop, ct);
            Audit.Record(db, now, actor, "LoopApproved", nameof(AnnotationSetVersion), version.Id, loop.Id, new
            {
                version = version.Number,
                basedOn = set.Version,
                accepted = set.Frames.Count(f => f.Decision?.Decision == DecisionType.Accepted),
                corrected = set.Frames.Count(f => f.Decision?.Decision == DecisionType.Corrected),
                taskCompleted = task.Status == AnnotationTaskStatus.Completed,
            });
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
}
