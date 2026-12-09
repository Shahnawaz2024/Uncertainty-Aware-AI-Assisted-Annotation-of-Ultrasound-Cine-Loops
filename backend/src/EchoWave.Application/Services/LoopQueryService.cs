using EchoWave.Application.Abstractions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Reading a loop: its frames, current masks and latest scores (LLD 10.3: assigned users only).</summary>
public sealed class LoopQueryService(IAppDbContext db, IArtifactStore store)
{
    public async Task<LoopView> GetAsync(User actor, Guid loopId, CancellationToken ct) => await Loops.ViewAsync(db, await LoadAsync(actor, loopId, ct), ct);

    /// <summary>Every frame with its anchor mark, current working mask and latest U, A, R, flag and reason.</summary>
    public async Task<IReadOnlyList<FrameView>> FramesAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        var anchors = (await db.AnchorFrames.Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).ToListAsync(ct)).ToHashSet();
        var masks = (await db.Annotations.AsNoTracking().Include(a => a.Revisions)
                .Where(a => a.LoopId == loop.Id && a.Scope == AnnotationScope.Working)
                .ToListAsync(ct))
            .Where(a => a.Current is not null)
            .ToDictionary(a => a.FrameIndex, a => new MaskView(a.CurrentRevisionNo, a.Current!.Origin, a.IsOutOfDate));

        // The newest job that scored a frame gives its result; results exist only for intervals that succeeded.
        // Re-propagations belong to a review and are shown by the review queue. An anchor has no result, even when an
        // earlier job filled it in before it became an anchor: its mask is drawn by a person and is not scored.
        var jobs = await db.PropagationJobs.Where(j => j.LoopId == loop.Id && j.Purpose == JobPurpose.Propagation)
            .Select(j => new { j.Id, j.CreatedAt }).ToListAsync(ct);
        var jobIds = jobs.Select(j => j.Id).ToArray();
        var created = jobs.ToDictionary(j => j.Id, j => j.CreatedAt);
        var results = (await db.FrameResults.AsNoTracking().Where(r => jobIds.Contains(r.JobId)).ToListAsync(ct))
            .GroupBy(r => r.FrameIndex)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => created[r.JobId]).First());

        return Enumerable.Range(0, loop.FrameCount).Select(index => new FrameView(
            index,
            anchors.Contains(index),
            masks.GetValueOrDefault(index),
            !anchors.Contains(index) && results.TryGetValue(index, out var r) ? new ScoreView(r.JobId, r.Uncertainty, r.Agreement, r.Score, r.IsFlagged, r.FlagReason) : null)).ToList();
    }

    public async Task<byte[]> FrameImageAsync(User actor, Guid loopId, int frameIndex, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        var frame = await db.Frames.SingleOrDefaultAsync(f => f.LoopId == loop.Id && f.FrameIndex == frameIndex, ct)
            ?? throw DomainException.NotFound($"Frame {frameIndex}");
        return await store.ReadAsync(frame.ImagePath, ct);
    }

    /// <summary>
    /// The frame's mask in the loop's current set, as 8-bit PNG (0 background, 255 structure): the review set (vN plus
    /// review revisions) while Under review, the approved version once Approved, else the working set.
    /// </summary>
    public async Task<byte[]> MaskAsync(User actor, Guid loopId, int frameIndex, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        if (loop.Status == LoopStatus.UnderReview)
        {
            Loops.EnsureFrame(loop, frameIndex);
            var set = await Sets.LoadReviewAsync(db, store, loop, loop.LatestVersion, ct);
            return await store.ReadAsync(set[frameIndex].MaskPath, ct);
        }

        if (loop.Status == LoopStatus.Approved)
        {
            Loops.EnsureFrame(loop, frameIndex);
            return await store.ReadAsync(ArtifactPaths.VersionMask(loop.Id, loop.LatestVersion, frameIndex), ct);
        }

        var annotation = await db.Annotations.AsNoTracking().Include(a => a.Revisions)
            .SingleOrDefaultAsync(a => a.LoopId == loop.Id && a.FrameIndex == frameIndex && a.Scope == AnnotationScope.Working, ct);
        var path = annotation?.Current?.MaskPath ?? throw DomainException.NotFound($"A mask for frame {frameIndex}");
        return await store.ReadAsync(path, ct);
    }

    private async Task<CineLoop> LoadAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);
        return loop;
    }
}
