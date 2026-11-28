using System.Text;
using EchoWave.Application.Abstractions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Datasets, cine-loop upload and tasks (modules M2 and M3 of LLD 5.2).</summary>
public sealed class CatalogService(IAppDbContext db, IArtifactStore store, IImageCodec codec, ILoopDecoder decoder, TimeProvider clock)
{
    public async Task<DatasetView> CreateDatasetAsync(User actor, string name, string? description, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        var dataset = new Dataset(name, description, clock.GetUtcNow());
        if (await db.Datasets.AnyAsync(d => d.Name == dataset.Name, ct))
        {
            throw new DomainException(ErrorCode.Validation, ErrorKind.Conflict, $"A dataset named \"{dataset.Name}\" already exists.");
        }

        db.Datasets.Add(dataset);
        Audit.Record(db, clock.GetUtcNow(), actor, "DatasetCreated", nameof(Dataset), dataset.Id);
        await db.SaveChangesAsync(ct);
        return DatasetView.From(dataset);
    }

    public async Task<IReadOnlyList<DatasetView>> ListDatasetsAsync(User actor, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        return (await db.Datasets.OrderBy(d => d.Name).ToListAsync(ct)).Select(DatasetView.From).ToList();
    }

    /// <summary>
    /// Stores one cine loop: a NIfTI or video file (MP4, MPEG, AVI; decoded by the inference service, which also gives a
    /// video's frame rate) or the PNG/JPEG frames of one loop, ordered by file name. Frames are kept as 8-bit grayscale
    /// PNG numbered from 0 (LLD 3.2); the original upload goes to source/. E03 for a file that cannot be decoded or a
    /// loop with fewer than 2 frames.
    /// </summary>
    public async Task<LoopView> UploadLoopAsync(User actor, Guid datasetId, string? name, IReadOnlyList<UploadedFile> files, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        var dataset = await db.Datasets.SingleOrDefaultAsync(d => d.Id == datasetId, ct) ?? throw DomainException.NotFound("The dataset");
        if (files.Count == 0)
        {
            throw DomainException.Invalid("Upload one NIfTI or video file, or the PNG or JPEG frames of one cine loop.");
        }

        var (frames, width, height, sourceHash, frameRate) = await DecodeAsync(files, ct);
        if (await db.CineLoops.AnyAsync(l => l.DatasetId == dataset.Id && l.SourceSha256 == sourceHash, ct))
        {
            throw new DomainException(ErrorCode.Validation, ErrorKind.Conflict, "This cine loop is already in the dataset.");
        }

        var loopId = Guid.CreateVersion7();
        var loopName = string.IsNullOrWhiteSpace(name) ? LoopName(files) : name;
        var sourcePath = files.Count == 1 ? ArtifactPaths.Source(loopId, files[0].FileName) : $"loops/{loopId}/source";
        var loop = new CineLoop(dataset.Id, loopName, sourcePath, sourceHash, frames.Count, width, height, frameRate, clock.GetUtcNow(), loopId);

        var written = new List<string>();
        try
        {
            foreach (var file in files)
            {
                written.Add((await store.WriteAsync(ArtifactPaths.Source(loopId, file.FileName), file.Content, ct)).Path);
            }

            for (var index = 0; index < frames.Count; index++)
            {
                var stored = await store.WriteAsync(ArtifactPaths.Frame(loopId, index), frames[index], ct);
                written.Add(stored.Path);
                db.Frames.Add(new Frame(loopId, index, stored.Path, stored.Sha256));
            }

            db.CineLoops.Add(loop);
            Audit.Record(db, clock.GetUtcNow(), actor, "LoopUploaded", nameof(CineLoop), loopId, loopId,
                new { files = files.Select(f => f.FileName), frames = frames.Count });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception error)
        {
            foreach (var path in written)
            {
                store.Delete(path);
            }

            db.ClearChanges();
            if (error is DbUpdateException)
            {
                throw new DomainException(ErrorCode.Validation, ErrorKind.Conflict, "This cine loop is already in the dataset.");
            }

            throw;
        }

        return await Loops.ViewAsync(db, loop, ct);
    }

    /// <summary>A Pending task with its loops. The Annotator and the Expert Reviewer must be active and different (LLD 9.4).</summary>
    public async Task<TaskView> CreateTaskAsync(User actor, CreateTaskCommand command, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        var dataset = await db.Datasets.SingleOrDefaultAsync(d => d.Id == command.DatasetId, ct) ?? throw DomainException.NotFound("The dataset");
        var annotator = await db.Users.SingleOrDefaultAsync(u => u.Id == command.AnnotatorId, ct) ?? throw DomainException.NotFound("The Annotator");
        var reviewer = await db.Users.SingleOrDefaultAsync(u => u.Id == command.ReviewerId, ct) ?? throw DomainException.NotFound("The Expert Reviewer");
        var loopIds = (command.LoopIds ?? []).Distinct().ToArray();
        if (loopIds.Length == 0)
        {
            throw DomainException.Invalid("A task needs at least one cine loop.");
        }

        var task = AnnotationTask.Create(
            dataset, command.Name, command.TargetStructure, command.AnnotationType, annotator, reviewer, clock.GetUtcNow(), command.ThresholdOverride, command.DueDate);
        var loops = await db.CineLoops.Where(l => loopIds.Contains(l.Id)).ToListAsync(ct);
        if (loops.Count != loopIds.Length)
        {
            throw DomainException.NotFound($"Cine loop {loopIds.Except(loops.Select(l => l.Id)).First()}");
        }

        foreach (var loop in loops)
        {
            loop.AssignTo(task);
        }

        db.Tasks.Add(task);
        Audit.Record(db, clock.GetUtcNow(), actor, "TaskCreated", nameof(AnnotationTask), task.Id, null, new { loops = loopIds });
        await db.SaveChangesAsync(ct);
        return View(task, dataset, loops.Select(l => l.Id).ToList());
    }

    /// <summary>The Manager sees every task; Annotators and Expert Reviewers see only their own (TC-EW-UT02).</summary>
    public async Task<IReadOnlyList<TaskView>> ListTasksAsync(User actor, CancellationToken ct)
    {
        var query = db.Tasks.AsQueryable();
        if (actor.Role != Role.Manager)
        {
            query = query.Where(t => t.AnnotatorId == actor.Id || t.ReviewerId == actor.Id);
        }

        var tasks = await query.OrderBy(t => t.CreatedAt).ToListAsync(ct);
        var taskIds = tasks.Select(t => t.Id).ToArray();
        var datasetIds = tasks.Select(t => t.DatasetId).Distinct().ToArray();
        var datasets = await db.Datasets.Where(d => datasetIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        var loops = await db.CineLoops.Where(l => l.TaskId != null && taskIds.Contains(l.TaskId.Value)).Select(l => new { l.Id, l.TaskId }).ToListAsync(ct);
        return tasks.Select(t => View(t, datasets[t.DatasetId], loops.Where(l => l.TaskId == t.Id).Select(l => l.Id).ToList())).ToList();
    }

    private static TaskView View(AnnotationTask t, Dataset dataset, IReadOnlyList<Guid> loopIds) => new(
        t.Id, t.DatasetId, t.Name, t.TargetStructure, t.AnnotationType, t.ThresholdOverride, t.EffectiveThreshold(dataset),
        t.AnnotatorId, t.ReviewerId, t.Status, t.DueDate, loopIds);

    private async Task<(IReadOnlyList<byte[]> Frames, int Width, int Height, string SourceHash, double? FrameRate)> DecodeAsync(
        IReadOnlyList<UploadedFile> files, CancellationToken ct)
    {
        if (files.Count == 1 && IsDecodedByService(files[0].FileName))
        {
            var decoded = await decoder.DecodeAsync(files[0].FileName, files[0].Content, ct);
            return (decoded.FramePngs, decoded.Width, decoded.Height, Hashing.Sha256(files[0].Content), decoded.FrameRate);
        }

        if (files.FirstOrDefault(file => !IsImage(file.FileName)) is { } unsupported)
        {
            var reason = IsDecodedByService(unsupported.FileName)
                ? $"{unsupported.FileName} must be uploaded on its own: one NIfTI or video file per cine loop."
                : $"{unsupported.FileName} is not a NIfTI file, a video (MP4, MPEG, AVI) or a PNG/JPEG frame.";
            throw new DomainException(ErrorCode.E03, ErrorKind.Invalid, reason);
        }

        var ordered = files.OrderBy(file => file.FileName, NaturalOrder.Instance).ToList();
        var frames = new List<byte[]>();
        int width = 0, height = 0;
        foreach (var file in ordered)
        {
            var image = codec.TryDecodeGray(file.Content)
                ?? throw new DomainException(ErrorCode.E03, ErrorKind.Invalid, $"{file.FileName} could not be decoded.");
            if (frames.Count == 0)
            {
                (width, height) = (image.Width, image.Height);
            }
            else if (image.Width != width || image.Height != height)
            {
                throw new DomainException(
                    ErrorCode.E03,
                    ErrorKind.Invalid,
                    $"{file.FileName} is {image.Width}x{image.Height}, but the first frame is {width}x{height}; all frames need the same size.");
            }

            frames.Add(codec.EncodePng(image));
        }

        var sourceHash = Hashing.Sha256(Encoding.ASCII.GetBytes(string.Join("\n", ordered.Select(f => Hashing.Sha256(f.Content)))));
        return (frames, width, height, sourceHash, null);
    }

    private static string LoopName(IReadOnlyList<UploadedFile> files)
    {
        static string Stem(string fileName)
        {
            var name = Path.GetFileName(fileName);
            foreach (var extension in new[] { ".nii.gz", ".nii", ".mp4", ".mpg", ".mpeg", ".avi", ".png", ".jpg", ".jpeg" })
            {
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return name[..^extension.Length];
                }
            }

            return name;
        }

        var ordered = files.Select(f => f.FileName).Order(NaturalOrder.Instance).ToList();
        return ordered.Count == 1 ? Stem(ordered[0]) : $"{Stem(ordered[0])} to {Stem(ordered[^1])}";
    }

    private static bool IsNifti(string name) =>
        name.EndsWith(".nii", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".nii.gz", StringComparison.OrdinalIgnoreCase);

    private static bool IsImage(string name) =>
        name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);

    private static bool IsVideo(string name) =>
        VideoExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>NIfTI and video files go to the inference service's /v1/decode (DECISIONS.md, decision 13).</summary>
    private static bool IsDecodedByService(string name) => IsNifti(name) || IsVideo(name);

    private static readonly string[] VideoExtensions = [".mp4", ".mpg", ".mpeg", ".avi"];
}
