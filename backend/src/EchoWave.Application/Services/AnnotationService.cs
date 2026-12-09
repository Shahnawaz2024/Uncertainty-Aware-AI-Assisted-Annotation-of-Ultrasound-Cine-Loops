using EchoWave.Application.Abstractions;
using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Opening a loop, anchors and masks (module M4 of LLD 5.2).</summary>
public sealed class AnnotationService(IAppDbContext db, IArtifactStore store, IImageCodec codec, TimeProvider clock, AnchorSelectionService anchorSelection)
{
    /// <summary>
    /// The Annotator opens the loop: Not started → In progress (decision 5 in docs/design/DECISIONS.md), or reopens a
    /// set returned for correction: Returned for correction → In progress. A loop opened for the first time without
    /// anchors gets the AI's proposed anchors (DECISIONS 36); the Annotator can change them.
    /// </summary>
    public async Task<LoopView> OpenAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        var before = loop.Status;
        if (before == LoopStatus.ReturnedForCorrection)
        {
            loop.Reopen(actor, task);
        }
        else
        {
            loop.Open(actor, task);
        }

        if (loop.Status != before)
        {
            await Loops.UpdateTaskStatusAsync(db, task, loop, ct);
            Audit.Record(db, clock.GetUtcNow(), actor, before == LoopStatus.ReturnedForCorrection ? "LoopReopened" : "LoopOpened",
                nameof(CineLoop), loop.Id, loop.Id);
            if (before == LoopStatus.NotStarted && task.UsesPropagation && !await db.AnchorFrames.AnyAsync(a => a.LoopId == loop.Id, ct))
            {
                var proposed = await anchorSelection.InitialAnchorsAsync(loop, ct);
                db.AnchorFrames.AddRange(proposed.Select(frame => new AnchorFrame(loop.Id, frame)));
                Audit.Record(db, clock.GetUtcNow(), actor, "AnchorsProposed", nameof(CineLoop), loop.Id, loop.Id, new { anchors = proposed });
            }

            await db.SaveChangesAsync(ct);
        }

        return await Loops.ViewAsync(db, loop, ct);
    }

    /// <summary>Saves the anchor set: at least two frames, anywhere in the loop (DECISIONS 36).</summary>
    public async Task<LoopView> SaveAnchorsAsync(User actor, Guid loopId, IReadOnlyList<int> anchors, CancellationToken ct)
    {
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureEditableBy(actor, task);
        var wanted = AnchorRules.Validate(loop.FrameCount, anchors ?? []);
        var current = await db.AnchorFrames.Where(a => a.LoopId == loop.Id).ToListAsync(ct);
        var currentFrames = current.Select(a => a.FrameIndex).ToHashSet();
        var changed = currentFrames.Count == 0 ? [] : currentFrames.Except(wanted).Concat(wanted.Except(currentFrames)).ToList();

        db.AnchorFrames.RemoveRange(current.Where(a => !wanted.Contains(a.FrameIndex)));
        db.AnchorFrames.AddRange(wanted.Where(frame => !currentFrames.Contains(frame)).Select(frame => new AnchorFrame(loop.Id, frame)));
        await Loops.MarkOutOfDateAsync(db, loop.Id, loop.FrameCount, wanted, changed, ct);
        Audit.Record(db, clock.GetUtcNow(), actor, "AnchorsSaved", nameof(CineLoop), loop.Id, loop.Id, new { anchors = wanted });
        await db.SaveChangesAsync(ct);
        return await Loops.ViewAsync(db, loop, ct);
    }

    /// <summary>
    /// Saves a mask drawn by the Annotator as the frame's next revision. E04 unless it is a frame-sized PNG holding only
    /// 0 and 255 with something drawn (LLD 9.4). A new anchor mask after propagation puts its neighbouring intervals out of date.
    /// </summary>
    public async Task<SavedMask> SaveMaskAsync(User actor, Guid loopId, int frameIndex, byte[] png, CancellationToken ct)
    {
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        loop.EnsureEditableBy(actor, task);
        if (task.AnnotationType != AnnotationType.Mask)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, "This task is annotated with ROI boxes, not masks.");
        }

        if (frameIndex < 0 || frameIndex >= loop.FrameCount)
        {
            throw DomainException.NotFound($"Frame {frameIndex}");
        }

        var image = MaskInput.Validate(codec, png, loop);

        var annotation = await db.Annotations.Include(a => a.Revisions)
            .SingleOrDefaultAsync(a => a.LoopId == loop.Id && a.FrameIndex == frameIndex && a.Scope == AnnotationScope.Working, ct);
        if (annotation is null)
        {
            annotation = new Annotation(loop.Id, frameIndex, AnnotationScope.Working);
            db.Annotations.Add(annotation);
        }

        var stored = await store.WriteAsync(
            ArtifactPaths.Mask(loop.Id, frameIndex, AnnotationScope.Working, null, annotation.CurrentRevisionNo + 1), codec.EncodePng(image), ct);
        try
        {
            var revision = annotation.SaveMask(RevisionOrigin.Manual, stored.Path, stored.Sha256, actor.Id, null, clock.GetUtcNow());
            db.AnnotationRevisions.Add(revision);
            annotation.MarkUpToDate();
            var anchors = await db.AnchorFrames.Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).OrderBy(f => f).ToListAsync(ct);
            if (anchors.Contains(frameIndex))
            {
                await Loops.MarkOutOfDateAsync(db, loop.Id, loop.FrameCount, anchors, [frameIndex], ct);
            }

            Audit.Record(db, clock.GetUtcNow(), actor, "MaskSaved", nameof(Annotation), annotation.Id, loop.Id,
                new { frame = frameIndex, revision = revision.RevisionNo });
            await db.SaveChangesAsync(ct);
            return new SavedMask(frameIndex, revision.RevisionNo);
        }
        catch
        {
            store.Delete(stored.Path);
            throw;
        }
    }
}
