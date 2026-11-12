using EchoWave.Application.Abstractions;
using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Opening a loop, anchors and masks (module M4 of LLD 5.2).</summary>
public sealed class AnnotationService(IAppDbContext db, IArtifactStore store, IImageCodec codec, TimeProvider clock)
{
    /// <summary>The Annotator opens the loop: Not started → In progress (decision 5 in docs/design/DECISIONS.md).</summary>
    public async Task<LoopView> OpenAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var (loop, task) = await Loops.LoadWithTaskAsync(db, loopId, ct);
        var before = loop.Status;
        loop.Open(actor, task);
        if (loop.Status != before)
        {
            var others = await db.CineLoops.Where(l => l.TaskId == task.Id && l.Id != loop.Id).Select(l => l.Status).ToListAsync(ct);
            task.UpdateStatus([.. others, loop.Status]);
            Audit.Record(db, clock.GetUtcNow(), actor, "LoopOpened", nameof(CineLoop), loop.Id, loop.Id);
            await db.SaveChangesAsync(ct);
        }

        return await Loops.ViewAsync(db, loop, ct);
    }

    /// <summary>Saves the anchor set; the first and last frames must be in it (TC-EW-KF02).</summary>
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
        await Loops.MarkOutOfDateAsync(db, loop.Id, wanted, changed, ct);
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

        var image = codec.TryDecodeGray(png) ?? throw new DomainException(
            ErrorCode.E04, ErrorKind.Invalid, "The annotation is empty or incomplete.",
            new Dictionary<string, object?> { ["reason"] = "The mask is not a PNG image." });
        long structurePixels = 0;
        var binary = true;
        foreach (var value in image.Pixels)
        {
            if (value == 255)
            {
                structurePixels++;
            }
            else if (value != 0)
            {
                binary = false;
            }
        }

        MaskRules.EnsureValid(image.Width, image.Height, loop.Width, loop.Height, binary, structurePixels);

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
                await Loops.MarkOutOfDateAsync(db, loop.Id, anchors, [frameIndex], ct);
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
