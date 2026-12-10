using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Review;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>
/// The review of a submitted version (module M7 of LLD 5.2): the queue, accept, correct, reject and re-propagate, and
/// return. Every change runs under the loop's lock in one transaction and adds an audit row.
/// </summary>
public sealed class ReviewService(
    IAppDbContext db,
    IArtifactStore store,
    IImageCodec codec,
    IPropagationService propagation,
    IPropagationSignal signal,
    TimeProvider clock)
{
    /// <summary>Flagged and re-propagated frames waiting for a decision, lowest score first, with progress (TC-EW-RC01).</summary>
    public async Task<ReviewQueueView> QueueAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);
        if (loop.Status != LoopStatus.UnderReview)
        {
            throw DomainException.StateNotAllowed("reviewed", loop.Status);
        }

        var set = await Sets.LoadReviewAsync(db, store, loop, loop.LatestVersion, ct);
        var people = await Sets.PeopleAsync(db, set.Frames.Where(f => f.Decision is not null).Select(f => f.Decision!.ReviewerId), ct);
        var views = set.Frames.Select(f => View(f, people)).ToDictionary(v => v.Index);
        var (reviewed, toReview) = ReviewQueue.Progress(set.Items);
        return new ReviewQueueView(
            loop.Id,
            set.Version,
            reviewed,
            toReview,
            ReviewQueue.Pending(set.Items).Select(index => views[index]).ToList(),
            views.Values.OrderBy(v => v.Index).ToList(),
            set.ActiveJob is null ? null : JobView.From(set.ActiveJob));
    }

    /// <summary>Accept: the frame's current mask is right, and the frame becomes trusted (UC-18).</summary>
    public async Task<DecisionView> AcceptAsync(User actor, Guid loopId, int frameIndex, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        var (loop, set) = await LoadForDecisionAsync(actor, loopId, frameIndex, ct);
        var now = clock.GetUtcNow();
        var decision = await DecideAsync(set, frameIndex, DecisionType.Accepted, actor, now, ct);
        Audit.Record(db, now, actor, "FrameAccepted", nameof(ReviewDecision), decision.Id, loop.Id, new { version = set.Version, frame = frameIndex });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await DecisionViewAsync(loop, set.Version, decision, actor, null, ct);
    }

    /// <summary>
    /// Correct (UC-19): the reviewer's mask is saved as a review revision linked to vN (vN itself never changes) and the
    /// frame becomes trusted. Any propagated frame can be corrected, flagged or not (TC-EW-RC02).
    /// </summary>
    public async Task<DecisionView> CorrectAsync(User actor, Guid loopId, int frameIndex, byte[] png, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        var (loop, set) = await LoadForDecisionAsync(actor, loopId, frameIndex, ct);
        var image = MaskInput.Validate(codec, png, loop);

        var annotation = await db.Annotations.Include(a => a.Revisions).SingleOrDefaultAsync(
            a => a.LoopId == loop.Id && a.FrameIndex == frameIndex && a.Scope == AnnotationScope.Review && a.VersionNumber == set.Version, ct);
        if (annotation is null)
        {
            annotation = new Annotation(loop.Id, frameIndex, AnnotationScope.Review, set.Version);
            db.Annotations.Add(annotation);
        }

        var stored = await store.WriteAsync(
            ArtifactPaths.Mask(loop.Id, frameIndex, AnnotationScope.Review, set.Version, annotation.CurrentRevisionNo + 1), codec.EncodePng(image), ct);
        try
        {
            var now = clock.GetUtcNow();
            var revision = annotation.SaveMask(RevisionOrigin.ExpertCorrected, stored.Path, stored.Sha256, actor.Id, null, now);
            db.AnnotationRevisions.Add(revision);
            var decision = await DecideAsync(set, frameIndex, DecisionType.Corrected, actor, now, ct);
            Audit.Record(db, now, actor, "FrameCorrected", nameof(Annotation), annotation.Id, loop.Id,
                new { version = set.Version, frame = frameIndex, revision = revision.RevisionNo });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return await DecisionViewAsync(loop, set.Version, decision, actor, revision.RevisionNo, ct);
        }
        catch
        {
            store.Delete(stored.Path);
            throw;
        }
    }

    /// <summary>
    /// Reject and re-propagate (UC-20): one job over the interval between the nearest trusted frames around the frame.
    /// Checked in order: role and status (E02, E09), the frame is not trusted (E02), no active job (E06), the model
    /// service is ready (E07). The frame is recorded as Re-propagated when the run succeeds; a failed run changes nothing.
    /// </summary>
    public async Task<JobView> RejectAsync(User actor, Guid loopId, int frameIndex, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        await db.LockLoopAsync(loopId, ct);
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureReviewableBy(actor, task);
        Loops.EnsureFrame(loop, frameIndex);
        var set = await Sets.LoadReviewAsync(db, store, loop, loop.LatestVersion, ct);
        var plan = Repropagation.Plan(loop.FrameCount, set.Trusted, frameIndex);
        if (set.ActiveJob is not null)
        {
            throw new DomainException(ErrorCode.E06, ErrorKind.Conflict, "A propagation job is already running.");
        }

        var status = await propagation.GetStatusAsync(ct);
        if (!status.Ready)
        {
            throw DomainException.ServiceUnavailable("The inference service is not running or not ready.");
        }

        var now = clock.GetUtcNow();
        var job = PropagationJob.QueueRepropagation(loop.Id, plan, set.Version, status.ModelId, actor.Id, [], now);
        db.PropagationJobs.Add(job);
        var interval = new[] { plan.Interval.Start, plan.Interval.End };
        Audit.Record(db, now, actor, "FrameRejected", nameof(CineLoop), loop.Id, loop.Id, new { version = set.Version, frame = frameIndex, interval });
        Audit.Record(db, now, actor, "RepropagationStarted", nameof(PropagationJob), job.Id, loop.Id,
            new { version = set.Version, rejectedFrame = frameIndex, interval, model = status.ModelId, modelVersion = status.ModelVersion });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signal.JobQueued();
        return JobView.From(job);
    }

    /// <summary>
    /// Return for correction (UC-21): reason of 10 to 1000 characters, no version is written. The reviewer's
    /// corrections are copied into the working set as anchors with an expert-corrected revision (LLD 6.3 and 3.2
    /// rule 1), so their neighbouring intervals go out of date until the Annotator propagates again.
    /// </summary>
    public async Task<ReturnView> ReturnAsync(User actor, Guid loopId, string? reason, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        await db.LockLoopAsync(loopId, ct);
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureApprovableBy(actor, task);
        var set = await Sets.LoadReviewAsync(db, store, loop, loop.LatestVersion, ct);
        if (set.ActiveJob is not null)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, "A re-propagation is still running; wait for it to finish or cancel it.");
        }

        var now = clock.GetUtcNow();
        var loopReturn = loop.Return(actor, task, reason ?? "", now);
        db.LoopReturns.Add(loopReturn);

        var corrected = set.Frames.Where(f => f.Decision?.Decision == DecisionType.Corrected && f.Origin == RevisionOrigin.ExpertCorrected).ToList();
        var written = new List<string>();
        try
        {
            var anchors = await db.AnchorFrames.Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).ToListAsync(ct);
            var working = await db.Annotations.Include(a => a.Revisions)
                .Where(a => a.LoopId == loop.Id && a.Scope == AnnotationScope.Working)
                .ToDictionaryAsync(a => a.FrameIndex, ct);
            foreach (var frame in corrected)
            {
                if (!working.TryGetValue(frame.Index, out var annotation))
                {
                    annotation = new Annotation(loop.Id, frame.Index, AnnotationScope.Working);
                    db.Annotations.Add(annotation);
                }

                var stored = await store.WriteAsync(
                    ArtifactPaths.Mask(loop.Id, frame.Index, AnnotationScope.Working, null, annotation.CurrentRevisionNo + 1),
                    await store.ReadAsync(frame.MaskPath, ct), ct);
                written.Add(stored.Path);
                db.AnnotationRevisions.Add(annotation.SaveMask(RevisionOrigin.ExpertCorrected, stored.Path, stored.Sha256, frame.AuthorId, null, now));
                annotation.MarkUpToDate();
                if (!anchors.Contains(frame.Index))
                {
                    db.AnchorFrames.Add(new AnchorFrame(loop.Id, frame.Index));
                }
            }

            var newAnchors = anchors.Union(corrected.Select(f => f.Index)).Order().ToList();
            await Loops.MarkOutOfDateAsync(db, loop.Id, loop.FrameCount, newAnchors, corrected.Select(f => f.Index), ct);
            await Loops.UpdateTaskStatusAsync(db, task, loop, ct);
            Audit.Record(db, now, actor, "LoopReturned", nameof(LoopReturn), loopReturn.Id, loop.Id,
                new { version = set.Version, reason = loopReturn.Reason, correctedFramesCopied = corrected.Select(f => f.Index) });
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

        return new ReturnView(loopReturn.Id, loopReturn.VersionNumber, loopReturn.Reason, new PersonView(actor.Id, actor.DisplayName),
            loopReturn.ReturnedAt, corrected.Select(f => f.Index).ToList());
    }

    /// <summary>The returns of a loop, newest first, so the Annotator can read the reason (screen 6).</summary>
    public async Task<IReadOnlyList<ReturnView>> ReturnsAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);
        var returns = await db.LoopReturns.AsNoTracking().Where(r => r.LoopId == loopId).OrderByDescending(r => r.ReturnedAt).ToListAsync(ct);
        var people = await Sets.PeopleAsync(db, returns.Select(r => r.ReviewerId), ct);
        var copied = (await db.AuditLog.AsNoTracking().Where(a => a.LoopId == loopId && a.Action == "LoopReturned").ToListAsync(ct))
            .ToDictionary(a => a.EntityId, a => CopiedFrames(a.DetailsJson));
        return returns.Select(r => new ReturnView(r.Id, r.VersionNumber, r.Reason, people[r.ReviewerId], r.ReturnedAt, copied.GetValueOrDefault(r.Id) ?? []))
            .ToList();
    }

    /// <summary>
    /// Locks the loop and checks a decision may be made: the task's Annotator, Under review (E02, E09), a propagated
    /// frame (anchors are trusted already; a wrong anchor is a reason to return the set), and not inside an interval
    /// that is being re-propagated (LLD 8.4).
    /// </summary>
    private async Task<(CineLoop Loop, ReviewSet Set)> LoadForDecisionAsync(User actor, Guid loopId, int frameIndex, CancellationToken ct)
    {
        await db.LockLoopAsync(loopId, ct);
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureReviewableBy(actor, task);
        Loops.EnsureFrame(loop, frameIndex);
        var set = await Sets.LoadReviewAsync(db, store, loop, loop.LatestVersion, ct);
        if (set[frameIndex].IsAnchor)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict,
                $"Frame {frameIndex} is an anchor drawn by the Annotator; return the set to have it changed.");
        }

        if (set.Busy.Contains(frameIndex))
        {
            var interval = set.ActiveJob!.Intervals.Single().Frames;
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict,
                $"Frames {interval.Start + 1}–{interval.End - 1} are being re-propagated; decide them when the job ends.",
                new Dictionary<string, object?> { ["jobId"] = set.ActiveJob.Id });
        }

        return (loop, set);
    }

    /// <summary>Records the decision on the frame of vN: one row per frame and version, changed in place (table review_decisions).</summary>
    private async Task<ReviewDecision> DecideAsync(ReviewSet set, int frameIndex, DecisionType type, User actor, DateTimeOffset now, CancellationToken ct)
    {
        var decision = await db.ReviewDecisions.SingleOrDefaultAsync(
            d => d.LoopId == set.Loop.Id && d.VersionNumber == set.Version && d.FrameIndex == frameIndex, ct);
        if (decision is null)
        {
            decision = new ReviewDecision(set.Loop.Id, set.Version, frameIndex, type, actor.Id, now);
            db.ReviewDecisions.Add(decision);
        }
        else
        {
            decision.Change(type, actor.Id, now);
        }

        return decision;
    }

    private async Task<DecisionView> DecisionViewAsync(CineLoop loop, int version, ReviewDecision decision, User actor, int? revisionNo, CancellationToken ct)
    {
        var after = await Sets.LoadReviewAsync(db, store, loop, version, ct);
        var (reviewed, toReview) = ReviewQueue.Progress(after.Items);
        return new DecisionView(decision.FrameIndex, decision.Decision, decision.IsTrusted, new PersonView(actor.Id, actor.DisplayName),
            decision.DecidedAt, revisionNo, reviewed, toReview);
    }

    private static ReviewFrameView View(SetFrame frame, IReadOnlyDictionary<Guid, PersonView> people) => new(
        frame.Index,
        frame.IsAnchor,
        frame.IsTrusted,
        frame.Origin,
        frame.Scope,
        frame.RevisionNo,
        frame.Assessment?.Uncertainty,
        frame.Assessment?.Agreement,
        frame.Assessment?.Score,
        frame.Assessment?.IsFlagged ?? false,
        frame.Assessment?.Reason,
        frame.Decision?.Decision,
        frame.Decision is { } d ? people.GetValueOrDefault(d.ReviewerId) : null,
        frame.Decision?.DecidedAt);

    private static List<int>? CopiedFrames(string? detailsJson)
    {
        if (detailsJson is null)
        {
            return null;
        }

        using var document = System.Text.Json.JsonDocument.Parse(detailsJson);
        return document.RootElement.TryGetProperty("correctedFramesCopied", out var frames)
            ? frames.EnumerateArray().Select(f => f.GetInt32()).ToList()
            : null;
    }
}
