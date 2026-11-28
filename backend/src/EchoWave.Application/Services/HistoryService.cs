using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Versions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Versions (FR-SH-10), the audit trail and each frame's stored record (FR-SH-03, 04, 06). Read-only.</summary>
public sealed class HistoryService(IAppDbContext db, IArtifactStore store)
{
    /// <summary>Every version of the loop, oldest first, with who wrote it (TC-EW-SH05).</summary>
    public async Task<IReadOnlyList<VersionView>> VersionsAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        var versions = await db.SetVersions.AsNoTracking().Where(v => v.LoopId == loop.Id).OrderBy(v => v.Number).ToListAsync(ct);
        var people = await Sets.PeopleAsync(db, versions.Select(v => v.CreatedBy), ct);
        return versions.Select(v => new VersionView(v.Number, v.Kind, v.BasedOnNumber, people[v.CreatedBy], v.CreatedAt, loop.FrameCount)).ToList();
    }

    /// <summary>One version's manifest: frames, origins, revisions, scores and (approved) decisions. Versions never change.</summary>
    public async Task<VersionManifest> VersionAsync(User actor, Guid loopId, int number, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        await EnsureVersionAsync(loop, number, ct);
        return await ManifestJson.ReadAsync(store, loop.Id, number, ct);
    }

    /// <summary>A frame's mask as it was in that version.</summary>
    public async Task<byte[]> VersionMaskAsync(User actor, Guid loopId, int number, int frameIndex, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        await EnsureVersionAsync(loop, number, ct);
        Loops.EnsureFrame(loop, frameIndex);
        return await store.ReadAsync(ArtifactPaths.VersionMask(loop.Id, number, frameIndex), ct);
    }

    /// <summary>The loop's audit rows in the order they were written: who did what and when (TC-EW-SH03).</summary>
    public async Task<IReadOnlyList<HistoryEntryView>> HistoryAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        var rows = await db.AuditLog.AsNoTracking().Where(a => a.LoopId == loop.Id).OrderBy(a => a.Id).ToListAsync(ct);
        var people = await Sets.PeopleAsync(db, rows.Where(r => r.UserId is not null).Select(r => r.UserId!.Value), ct);
        return rows.Select(r => new HistoryEntryView(
            r.Id,
            r.At,
            r.UserId is { } id ? people.GetValueOrDefault(id) : null,
            r.Action,
            r.EntityType,
            r.EntityId,
            r.DetailsJson is null ? null : JsonSerializer.Deserialize<JsonElement>(r.DetailsJson))).ToList();
    }

    /// <summary>
    /// Everything stored about one frame's annotation (TC-EW-SH03): the task's annotation type, structure and label,
    /// and every revision in the working set and in each review, with origin, author or model, and file hash.
    /// </summary>
    public async Task<FrameRecordView> FrameRecordAsync(User actor, Guid loopId, int frameIndex, CancellationToken ct)
    {
        var loop = await LoadAsync(actor, loopId, ct);
        Loops.EnsureFrame(loop, frameIndex);
        var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == loop.TaskId, ct);
        var isAnchor = await db.AnchorFrames.AnyAsync(a => a.LoopId == loop.Id && a.FrameIndex == frameIndex, ct);
        var annotations = await db.Annotations.AsNoTracking().Include(a => a.Revisions)
            .Where(a => a.LoopId == loop.Id && a.FrameIndex == frameIndex)
            .ToListAsync(ct);
        var revisions = annotations.SelectMany(a => a.Revisions.Select(r => (Annotation: a, Revision: r))).ToList();
        var people = await Sets.PeopleAsync(db, revisions.Where(x => x.Revision.AuthorId is not null).Select(x => x.Revision.AuthorId!.Value), ct);
        var modelIds = revisions.Where(x => x.Revision.ModelVersionId is not null).Select(x => x.Revision.ModelVersionId!.Value).Distinct().ToList();
        var models = await db.ModelVersions.AsNoTracking().Where(m => modelIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => $"{m.ModelId} {m.Version}", ct);

        return new FrameRecordView(
            frameIndex,
            task.AnnotationType,
            task.TargetStructure,
            task.TargetStructure.CamusLabel(),
            isAnchor,
            revisions
                .OrderBy(x => x.Revision.CreatedAt).ThenBy(x => x.Annotation.Scope).ThenBy(x => x.Revision.RevisionNo)
                .Select(x => new RevisionView(
                    x.Annotation.Scope,
                    x.Annotation.VersionNumber,
                    x.Revision.RevisionNo,
                    x.Revision.Origin,
                    x.Revision.AuthorId is { } author ? people.GetValueOrDefault(author) : null,
                    x.Revision.ModelVersionId is { } model ? models.GetValueOrDefault(model) : null,
                    x.Revision.MaskSha256,
                    x.Revision.CreatedAt,
                    x.Revision.RevisionNo == x.Annotation.CurrentRevisionNo))
                .ToList());
    }

    private async Task EnsureVersionAsync(CineLoop loop, int number, CancellationToken ct)
    {
        if (!await db.SetVersions.AnyAsync(v => v.LoopId == loop.Id && v.Number == number, ct))
        {
            throw DomainException.NotFound($"Version {number}");
        }
    }

    private async Task<CineLoop> LoadAsync(User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);
        return loop;
    }
}
