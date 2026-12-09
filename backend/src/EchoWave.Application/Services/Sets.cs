using EchoWave.Application.Abstractions;
using EchoWave.Application.Versions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Review;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>U, A, R, flag and reason of one propagated mask (LLD 3.2).</summary>
internal sealed record Assessment(double? Uncertainty, double? Agreement, double? Score, bool IsFlagged, FlagReason? Reason)
{
    public static Assessment From(FrameResult result) => new(result.Uncertainty, result.Agreement, result.Score, result.IsFlagged, result.FlagReason);

    public static Assessment? From(ManifestFrame frame) =>
        frame.IsAnchor ? null : new(frame.Uncertainty, frame.Agreement, frame.Score, frame.IsFlagged, frame.FlagReason);
}

/// <summary>
/// One frame of a set: its current mask and where it came from, the assessment of its last propagated mask, and (in
/// review) the reviewer's decision.
/// </summary>
internal sealed record SetFrame(
    int Index,
    bool IsAnchor,
    string MaskPath,
    string Sha256,
    RevisionOrigin Origin,
    AnnotationScope Scope,
    int RevisionNo,
    Guid? AuthorId,
    Guid? ModelVersionId,
    Assessment? Assessment,
    bool IsOutOfDate = false,
    ReviewDecision? Decision = null)
{
    public bool IsTrusted => IsAnchor || Decision?.IsTrusted == true;

    public ManifestFrame ToManifest(bool withDecision) => new(
        Index,
        IsAnchor,
        ArtifactPaths.VersionMaskInFolder(Index),
        Sha256,
        Origin,
        Scope,
        RevisionNo,
        AuthorId,
        ModelVersionId,
        Assessment?.Uncertainty,
        Assessment?.Agreement,
        Assessment?.Score,
        Assessment?.IsFlagged ?? false,
        Assessment?.Reason,
        withDecision ? Decision?.Decision : null,
        withDecision ? Decision?.ReviewerId : null,
        withDecision ? Decision?.DecidedAt : null);
}

/// <summary>The Annotator's working set: what a submission snapshots as version vN.</summary>
internal sealed record WorkingSet(CineLoop Loop, IReadOnlyList<int> Anchors, IReadOnlyDictionary<int, SetFrame> Frames, bool JobActive)
{
    public CompletenessInput Input => new(
        Loop.FrameCount,
        Anchors,
        Frames.Keys.ToHashSet(),
        Anchors.Where(a => Frames.TryGetValue(a, out var f) && f.Origin != RevisionOrigin.Propagated).ToHashSet(),
        Frames.Values.Where(f => f.IsOutOfDate).Select(f => f.Index).ToHashSet(),
        JobActive);
}

/// <summary>
/// The set under review: submitted version vN (read from its manifest) with the review revisions linked to vN on top,
/// and the reviewer's decisions on vN.
/// </summary>
internal sealed record ReviewSet(CineLoop Loop, int Version, VersionManifest Submitted, IReadOnlyList<SetFrame> Frames, PropagationJob? ActiveJob)
{
    public IReadOnlyList<int> Anchors => Frames.Where(f => f.IsAnchor).Select(f => f.Index).ToList();

    /// <summary>The propagated frames as the review queue sees them.</summary>
    public IReadOnlyList<ReviewItem> Items => Frames.Where(f => !f.IsAnchor)
        .Select(f => new ReviewItem(f.Index, f.Assessment?.Score, f.Assessment?.IsFlagged ?? false, f.Decision?.Decision))
        .ToList();

    /// <summary>The anchors plus every accepted or corrected frame.</summary>
    public IReadOnlySet<int> Trusted => ReviewQueue.TrustedFrames(Anchors, Items);

    /// <summary>The frames an active re-propagation is regenerating; the reviewer decides them once it ends (LLD 8.4).</summary>
    public IReadOnlySet<int> Busy => ActiveJob?.Intervals.SelectMany(i => i.Frames.FramesToFill).ToHashSet() ?? new HashSet<int>();

    public CompletenessInput Input => new(
        Loop.FrameCount,
        Anchors,
        Frames.Select(f => f.Index).ToHashSet(),
        Anchors.ToHashSet(),
        new HashSet<int>(),
        ActiveJob is not null,
        Items);

    public SetFrame this[int index] => Frames.SingleOrDefault(f => f.Index == index) ?? throw DomainException.NotFound($"Frame {index}");
}

internal static class Sets
{
    public static async Task<WorkingSet> LoadWorkingAsync(IAppDbContext db, CineLoop loop, CancellationToken ct)
    {
        var anchors = await db.AnchorFrames.AsNoTracking().Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).OrderBy(f => f).ToListAsync(ct);
        var annotations = await db.Annotations.AsNoTracking().Include(a => a.Revisions)
            .Where(a => a.LoopId == loop.Id && a.Scope == AnnotationScope.Working)
            .ToListAsync(ct);
        var results = await ResultsByPathAsync(db, loop.Id, ct);
        var frames = new Dictionary<int, SetFrame>();
        foreach (var annotation in annotations)
        {
            if (annotation.Current is not { MaskPath: { } path, MaskSha256: { } sha } current)
            {
                continue;
            }

            var isAnchor = anchors.Contains(annotation.FrameIndex);
            var assessment = !isAnchor && current.Origin == RevisionOrigin.Propagated && results.TryGetValue(path, out var result)
                ? Assessment.From(result)
                : null;
            frames[annotation.FrameIndex] = new SetFrame(
                annotation.FrameIndex, isAnchor, path, sha, current.Origin, AnnotationScope.Working, current.RevisionNo,
                current.AuthorId, current.ModelVersionId, assessment, annotation.IsOutOfDate);
        }

        return new WorkingSet(loop, anchors, frames, await JobActiveAsync(db, loop.Id, ct));
    }

    public static async Task<ReviewSet> LoadReviewAsync(IAppDbContext db, IArtifactStore store, CineLoop loop, int version, CancellationToken ct)
    {
        var submitted = await ManifestJson.ReadAsync(store, loop.Id, version, ct);
        var review = (await db.Annotations.AsNoTracking().Include(a => a.Revisions)
                .Where(a => a.LoopId == loop.Id && a.Scope == AnnotationScope.Review && a.VersionNumber == version)
                .ToListAsync(ct))
            .ToDictionary(a => a.FrameIndex);
        var decisions = await db.ReviewDecisions.AsNoTracking()
            .Where(d => d.LoopId == loop.Id && d.VersionNumber == version)
            .ToDictionaryAsync(d => d.FrameIndex, ct);
        var results = await ResultsByPathAsync(db, loop.Id, ct);
        var active = await db.PropagationJobs.AsNoTracking().Include(j => j.Intervals)
            .SingleOrDefaultAsync(j => j.LoopId == loop.Id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);

        var frames = submitted.Frames.OrderBy(f => f.Index).Select(baseline =>
        {
            var frame = new SetFrame(
                baseline.Index, baseline.IsAnchor, ArtifactPaths.VersionMask(loop.Id, version, baseline.Index), baseline.Sha256,
                baseline.Origin, baseline.Scope, baseline.RevisionNo, baseline.AuthorId, baseline.ModelVersionId,
                Assessment.From(baseline), Decision: decisions.GetValueOrDefault(baseline.Index));
            if (review.TryGetValue(baseline.Index, out var annotation) && annotation.Current is { MaskPath: { } path, MaskSha256: { } sha } current)
            {
                // The newest re-propagated mask gives the score; a correction keeps the score of the mask it replaced.
                var propagated = annotation.Revisions.Where(r => r.Origin == RevisionOrigin.Propagated).MaxBy(r => r.RevisionNo);
                var assessment = propagated?.MaskPath is { } propagatedPath && results.TryGetValue(propagatedPath, out var result)
                    ? Assessment.From(result)
                    : frame.Assessment;
                frame = frame with
                {
                    MaskPath = path,
                    Sha256 = sha,
                    Origin = current.Origin,
                    Scope = AnnotationScope.Review,
                    RevisionNo = current.RevisionNo,
                    AuthorId = current.AuthorId,
                    ModelVersionId = current.ModelVersionId,
                    Assessment = assessment,
                };
            }

            return frame;
        }).ToList();

        return new ReviewSet(loop, version, submitted, frames, active);
    }

    /// <summary>The submitted version a loop's review works on: its latest version while Under review, the base of its approved version once Approved.</summary>
    public static async Task<int> ReviewedVersionAsync(IAppDbContext db, CineLoop loop, CancellationToken ct)
    {
        if (loop.Status == LoopStatus.UnderReview)
        {
            return loop.LatestVersion;
        }

        if (loop.Status == LoopStatus.Approved)
        {
            return await db.SetVersions.Where(v => v.LoopId == loop.Id && v.Number == loop.LatestVersion).Select(v => v.BasedOnNumber).SingleAsync(ct)
                ?? throw new InvalidOperationException("An approved version names the submitted version it was built from.");
        }

        throw DomainException.StateNotAllowed("reviewed", loop.Status);
    }

    /// <summary>Every frame result of the loop's jobs, by the mask file it produced (a propagated revision points at that file).</summary>
    public static async Task<Dictionary<string, FrameResult>> ResultsByPathAsync(IAppDbContext db, Guid loopId, CancellationToken ct) =>
        await db.FrameResults.AsNoTracking()
            .Where(r => db.PropagationJobs.Any(j => j.Id == r.JobId && j.LoopId == loopId))
            .ToDictionaryAsync(r => r.FusedMaskPath, ct);

    public static Task<bool> JobActiveAsync(IAppDbContext db, Guid loopId, CancellationToken ct) =>
        db.PropagationJobs.AnyAsync(j => j.LoopId == loopId && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);

    /// <summary>Display names of the given people.</summary>
    public static async Task<Dictionary<Guid, PersonView>> PeopleAsync(IAppDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        return await db.Users.AsNoTracking().Where(u => wanted.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new PersonView(u.Id, u.DisplayName), ct);
    }
}
