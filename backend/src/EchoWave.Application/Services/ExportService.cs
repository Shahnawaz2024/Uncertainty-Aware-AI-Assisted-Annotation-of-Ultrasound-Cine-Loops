using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Versions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>
/// Export of approved sets (module M9 of LLD 5.2; UC-23, FR-SH-09). The ZIP holds manifest.json, one mask per frame
/// under masks/{loop}/ and review_log.csv. It reads approved versions only, so an unapproved loop is refused (E10).
/// </summary>
public sealed class ExportService(IAppDbContext db, IArtifactStore store, TimeProvider clock)
{
    /// <summary>The review actions that go into review_log.csv, in the order they happened.</summary>
    private static readonly string[] ReviewActions =
    [
        "LoopSubmitted", "FrameAccepted", "FrameCorrected", "FrameRejected", "RepropagationStarted", "RepropagationFinished",
        "LoopReturned", "LoopReopened", "LoopApproved",
    ];

    /// <summary>
    /// Builds the package in the request and returns the finished job. Exactly one of the loops, a task or a dataset:
    /// named loops must all be approved; for a task or dataset its approved loops are exported (E10 if there are none).
    /// The Manager may export anything; an Expert Reviewer only the loops of tasks they review.
    /// </summary>
    public async Task<ExportJobView> CreateAsync(User actor, ExportRequest request, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager, Role.ExpertReviewer);
        var (scope, scopeId, loops) = await ResolveAsync(actor, request, ct);

        var now = clock.GetUtcNow();
        var job = new ExportJob(actor.Id, scope, scopeId, loops.Select(l => l.Id).ToList(), now);
        job.Start();
        db.ExportJobs.Add(job);
        var path = ArtifactPaths.Export(job.Id);
        try
        {
            var zip = await BuildAsync(job, actor, loops, ct);
            store.Delete(path); // nothing was committed for this new id
            var stored = await store.WriteAsync(path, zip, ct);
            job.Succeed(stored.Path, stored.Length, clock.GetUtcNow());
            Audit.Record(db, now, actor, "ExportCreated", nameof(ExportJob), job.Id, null,
                new { scope = scope.ToString(), scopeId, loops = job.LoopIds, sizeBytes = stored.Length });
            foreach (var loop in loops)
            {
                Audit.Record(db, now, actor, "LoopExported", nameof(ExportJob), job.Id, loop.Id, new { version = loop.LatestVersion });
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception error) when (error is not DomainException && !ct.IsCancellationRequested)
        {
            // The job row stays as Failed with the reason; the half-built file is removed.
            store.Delete(path);
            db.ClearChanges();
            if (job.Status == ExportStatus.Running)
            {
                job.Fail(error.Message, clock.GetUtcNow());
                db.ExportJobs.Add(job);
                await db.SaveChangesAsync(ct);
            }

            throw;
        }

        return View(job, new PersonView(actor.Id, actor.DisplayName));
    }

    public async Task<ExportJobView> GetAsync(User actor, Guid exportId, CancellationToken ct)
    {
        var job = await LoadAsync(actor, exportId, ct);
        var people = await Sets.PeopleAsync(db, [job.RequestedBy], ct);
        return View(job, people[job.RequestedBy]);
    }

    public async Task<(byte[] Zip, string FileName)> FileAsync(User actor, Guid exportId, CancellationToken ct)
    {
        var job = await LoadAsync(actor, exportId, ct);
        if (job.Status != ExportStatus.Succeeded || job.ZipPath is null)
        {
            throw new DomainException(ErrorCode.E10, ErrorKind.Conflict, $"The export is {job.Status}; it has no file.");
        }

        return (await store.ReadAsync(job.ZipPath, ct), $"echowave_export_{job.Id:N}.zip");
    }

    private async Task<(ExportScope Scope, Guid? ScopeId, List<CineLoop> Loops)> ResolveAsync(User actor, ExportRequest request, CancellationToken ct)
    {
        var given = (request.LoopIds is { Count: > 0 } ? 1 : 0) + (request.TaskId is null ? 0 : 1) + (request.DatasetId is null ? 0 : 1);
        if (given != 1)
        {
            throw DomainException.Invalid("Name the cine loops, a task or a dataset to export: exactly one of loopIds, taskId and datasetId.");
        }

        var reviewerOnly = actor.Role == Role.ExpertReviewer;
        if (request.LoopIds is { Count: > 0 } ids)
        {
            var wanted = ids.Distinct().ToList();
            var loops = await db.CineLoops.AsNoTracking().Where(l => wanted.Contains(l.Id)).ToListAsync(ct);
            if (loops.Count != wanted.Count)
            {
                throw DomainException.NotFound("A cine loop");
            }

            if (reviewerOnly)
            {
                var taskIds = loops.Select(l => l.TaskId).Distinct().ToList();
                var mine = await db.Tasks.AsNoTracking().Where(t => taskIds.Contains(t.Id) && t.ReviewerId == actor.Id).Select(t => t.Id).ToListAsync(ct);
                if (loops.Any(l => l.TaskId is not { } t || !mine.Contains(t)))
                {
                    throw DomainException.RoleNotAllowed("An Expert Reviewer can export only the cine loops of the tasks they review.");
                }
            }

            var unapproved = loops.Where(l => l.Status != LoopStatus.Approved).ToList();
            if (unapproved.Count > 0)
            {
                var first = unapproved[0];
                throw new DomainException(ErrorCode.E10, ErrorKind.Conflict,
                    $"Only approved cine loops can be exported; {first.Name} is {first.Status.Display()}.",
                    new Dictionary<string, object?> { ["notApproved"] = unapproved.Select(l => l.Id).ToList() });
            }

            return (ExportScope.Loops, null, loops.OrderBy(l => l.Name, StringComparer.Ordinal).ToList());
        }

        List<CineLoop> candidates;
        ExportScope scope;
        Guid scopeId;
        if (request.TaskId is { } taskId)
        {
            var task = await db.Tasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct) ?? throw DomainException.NotFound("The task");
            if (reviewerOnly && task.ReviewerId != actor.Id)
            {
                throw DomainException.RoleNotAllowed("An Expert Reviewer can export only the tasks they review.");
            }

            (scope, scopeId) = (ExportScope.Task, task.Id);
            candidates = await db.CineLoops.AsNoTracking().Where(l => l.TaskId == task.Id).ToListAsync(ct);
        }
        else
        {
            var datasetId = request.DatasetId!.Value;
            if (!await db.Datasets.AnyAsync(d => d.Id == datasetId, ct))
            {
                throw DomainException.NotFound("The dataset");
            }

            (scope, scopeId) = (ExportScope.Dataset, datasetId);
            var query = db.CineLoops.AsNoTracking().Where(l => l.DatasetId == datasetId);
            if (reviewerOnly)
            {
                query = query.Where(l => db.Tasks.Any(t => t.Id == l.TaskId && t.ReviewerId == actor.Id));
            }

            candidates = await query.ToListAsync(ct);
        }

        var approved = candidates.Where(l => l.Status == LoopStatus.Approved).OrderBy(l => l.Name, StringComparer.Ordinal).ToList();
        if (approved.Count == 0)
        {
            throw new DomainException(ErrorCode.E10, ErrorKind.Conflict, $"The {scope.ToString().ToLowerInvariant()} has no approved cine loop to export.");
        }

        return (scope, scopeId, approved);
    }

    private async Task<byte[]> BuildAsync(ExportJob job, User actor, IReadOnlyList<CineLoop> loops, CancellationToken ct)
    {
        var folders = Folders(loops);
        var entries = new List<object>();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var log = new StringBuilder("at,loop,loop_id,version,frame,action,user,details\n");
            foreach (var loop in loops)
            {
                var manifest = await ManifestJson.ReadAsync(store, loop.Id, loop.LatestVersion, ct);
                if (manifest.Kind != VersionKind.Approved)
                {
                    throw new InvalidOperationException($"{loop.Name} has no approved version.");
                }

                var folder = folders[loop.Id];
                foreach (var frame in manifest.Frames.OrderBy(f => f.Index))
                {
                    var entry = zip.CreateEntry($"masks/{folder}/{frame.Index:D6}.png", CompressionLevel.NoCompression);
                    await using var stream = entry.Open();
                    await stream.WriteAsync(await store.ReadAsync(ArtifactPaths.VersionMask(loop.Id, manifest.Version, frame.Index), ct), ct);
                }

                entries.Add(new
                {
                    loopId = loop.Id,
                    name = loop.Name,
                    datasetId = loop.DatasetId,
                    taskId = manifest.TaskId,
                    structure = manifest.Structure,
                    label = manifest.Label,
                    annotationType = manifest.AnnotationType,
                    threshold = manifest.Threshold,
                    frameCount = manifest.FrameCount,
                    width = manifest.Width,
                    height = manifest.Height,
                    frameRate = manifest.FrameRate,
                    approvedVersion = manifest.Version,
                    basedOn = manifest.BasedOn,
                    approvedBy = manifest.CreatedBy,
                    approvedAt = manifest.CreatedAt,
                    frames = manifest.Frames.OrderBy(f => f.Index).Select(f => new
                    {
                        index = f.Index,
                        label = manifest.Label,
                        isAnchor = f.IsAnchor,
                        origin = f.Origin,
                        revision = f.RevisionNo,
                        mask = $"masks/{folder}/{f.Index:D6}.png",
                        sha256 = f.Sha256,
                        uncertainty = f.Uncertainty,
                        agreement = f.Agreement,
                        score = f.Score,
                        isFlagged = f.IsFlagged,
                        flagReason = f.FlagReason,
                        decision = f.Decision,
                        decidedBy = f.DecidedBy,
                        decidedAt = f.DecidedAt,
                    }),
                });

                await AppendReviewLogAsync(log, loop, ct);
            }

            var manifestJson = new
            {
                exportId = job.Id,
                createdAt = job.CreatedAt,
                requestedBy = new PersonView(actor.Id, actor.DisplayName),
                scope = job.Scope,
                scopeId = job.ScopeId,
                maskFormat = "8-bit one-channel PNG at frame size: 0 background, 255 the task's structure",
                loops = entries,
            };
            await WriteEntryAsync(zip, "manifest.json", ManifestJson.Write(manifestJson), ct);
            await WriteEntryAsync(zip, "review_log.csv", new UTF8Encoding(false).GetBytes(log.ToString()), ct);
        }

        return buffer.ToArray();
    }

    private async Task AppendReviewLogAsync(StringBuilder log, CineLoop loop, CancellationToken ct)
    {
        var rows = await db.AuditLog.AsNoTracking()
            .Where(a => a.LoopId == loop.Id && ReviewActions.Contains(a.Action))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);
        var people = await Sets.PeopleAsync(db, rows.Where(r => r.UserId is not null).Select(r => r.UserId!.Value), ct);
        foreach (var row in rows)
        {
            int? version = null;
            int? frame = null;
            if (row.DetailsJson is not null)
            {
                using var details = JsonDocument.Parse(row.DetailsJson);
                version = Int(details.RootElement, "version");
                frame = Int(details.RootElement, "frame") ?? Int(details.RootElement, "rejectedFrame");
            }

            var user = row.UserId is { } id && people.TryGetValue(id, out var person) ? person.DisplayName : "system";
            log.Append(string.Join(',',
                row.At.ToString("O", CultureInfo.InvariantCulture),
                Csv(loop.Name),
                loop.Id,
                version?.ToString(CultureInfo.InvariantCulture) ?? "",
                frame?.ToString(CultureInfo.InvariantCulture) ?? "",
                row.Action,
                Csv(user),
                Csv(row.DetailsJson ?? ""))).Append('\n');
        }
    }

    private static int? Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    /// <summary>Quotes a CSV field when it holds a comma, quote or line break.</summary>
    private static string Csv(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) < 0 ? value : $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>One folder per loop, named after it; two loops with the same name get the start of their id added.</summary>
    private static Dictionary<Guid, string> Folders(IReadOnlyList<CineLoop> loops)
    {
        var names = loops.GroupBy(l => ArtifactPaths.SafeName(l.Name)).ToList();
        return names.SelectMany(group => group.Count() == 1
                ? group.Select(l => (l.Id, Folder: group.Key))
                : group.Select(l => (l.Id, Folder: $"{group.Key}_{l.Id.ToString("N")[..8]}")))
            .ToDictionary(x => x.Id, x => x.Folder);
    }

    private static async Task WriteEntryAsync(ZipArchive zip, string name, byte[] content, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await stream.WriteAsync(content, ct);
    }

    private async Task<ExportJob> LoadAsync(User actor, Guid exportId, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager, Role.ExpertReviewer);
        var job = await db.ExportJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == exportId, ct) ?? throw DomainException.NotFound("The export");
        if (actor.Role != Role.Manager && job.RequestedBy != actor.Id)
        {
            throw DomainException.RoleNotAllowed("Only the Manager and the person who asked for an export can open it.");
        }

        return job;
    }

    private static ExportJobView View(ExportJob job, PersonView requestedBy) => new(
        job.Id, job.Scope, job.ScopeId, job.LoopIds, job.Status, requestedBy, job.CreatedAt, job.FinishedAt, job.SizeBytes, job.Error,
        job.Status == ExportStatus.Succeeded ? $"/api/export-jobs/{job.Id}/file" : null);
}
