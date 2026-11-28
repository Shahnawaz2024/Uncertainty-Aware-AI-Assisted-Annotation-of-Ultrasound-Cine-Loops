using System.Security.Cryptography;
using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EchoWave.Application.Services;

public static class ApplicationServices
{
    public static IServiceCollection AddApplication(this IServiceCollection services) => services
        .AddScoped<AccountService>()
        .AddScoped<CatalogService>()
        .AddScoped<AnnotationService>()
        .AddScoped<AnchorSelectionService>()
        .AddScoped<PropagationJobService>()
        .AddScoped<LoopQueryService>()
        .AddScoped<SubmissionService>()
        .AddScoped<ReviewService>()
        .AddScoped<ApprovalService>()
        .AddScoped<HistoryService>()
        .AddScoped<ExportService>();
}

/// <summary>Who may act: active accounts in the right role, and only the people of a loop's task.</summary>
internal static class Access
{
    public static void RequireRole(User actor, params Role[] roles)
    {
        if (!actor.IsActive || !roles.Contains(actor.Role))
        {
            throw DomainException.RoleNotAllowed();
        }
    }

    /// <summary>The Manager, and the task's Annotator and Expert Reviewer, can see a loop (LLD 10.3: assigned users).</summary>
    public static void EnsureCanView(User actor, AnnotationTask? task)
    {
        if (actor.IsActive && (actor.Role == Role.Manager || (task is not null && (task.AnnotatorId == actor.Id || task.ReviewerId == actor.Id))))
        {
            return;
        }

        throw DomainException.RoleNotAllowed("Only the Manager and the task's Annotator and Expert Reviewer can see this cine loop.");
    }
}

/// <summary>Every state change adds an append-only audit row (LLD 11.3).</summary>
internal static class Audit
{
    public static void Record(IAppDbContext db, DateTimeOffset at, User actor, string action, string entityType, Guid entityId, Guid? loopId = null, object? details = null) =>
        Record(db, at, actor.Id, action, entityType, entityId, loopId, details);

    /// <summary>A row with no user is the system's own (a background job finishing).</summary>
    public static void Record(IAppDbContext db, DateTimeOffset at, Guid? userId, string action, string entityType, Guid entityId, Guid? loopId = null, object? details = null) =>
        db.AuditLog.Add(new AuditLogEntry(at, userId, action, entityType, entityId, loopId, details is null ? null : JsonSerializer.Serialize(details)));
}

/// <summary>The mask rules of LLD 9.4 for an uploaded PNG: E04 unless it is frame-sized, holds only 0 and 255, and is not empty.</summary>
internal static class MaskInput
{
    public static GrayImage Validate(IImageCodec codec, byte[] png, CineLoop loop)
    {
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
        return image;
    }
}

internal static class Loops
{
    /// <summary>The loop and its task, tracked; E02 when the loop belongs to no task yet.</summary>
    public static async Task<(CineLoop Loop, AnnotationTask Task)> LoadWithTaskAsync(IAppDbContext db, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        if (loop.TaskId is not { } taskId)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, "This cine loop is not part of a task yet.");
        }

        var task = await db.Tasks.SingleAsync(t => t.Id == taskId, ct);
        return (loop, task);
    }

    /// <summary>NotFound for a frame number outside the loop.</summary>
    public static void EnsureFrame(CineLoop loop, int frameIndex)
    {
        if (frameIndex < 0 || frameIndex >= loop.FrameCount)
        {
            throw DomainException.NotFound($"Frame {frameIndex}");
        }
    }

    /// <summary>The task's status from all its loops: Completed once every loop is approved (UC-22).</summary>
    public static async Task UpdateTaskStatusAsync(IAppDbContext db, AnnotationTask task, CineLoop changed, CancellationToken ct)
    {
        var others = await db.CineLoops.Where(l => l.TaskId == task.Id && l.Id != changed.Id).Select(l => l.Status).ToListAsync(ct);
        task.UpdateStatus([.. others, changed.Status]);
    }

    public static async Task<LoopView> ViewAsync(IAppDbContext db, CineLoop loop, CancellationToken ct)
    {
        var anchors = await db.AnchorFrames.Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).OrderBy(i => i).ToListAsync(ct);
        return new LoopView(loop.Id, loop.DatasetId, loop.TaskId, loop.Name, loop.FrameCount, loop.Width, loop.Height, loop.FrameRate, loop.Status, loop.LatestVersion, anchors);
    }

    /// <summary>
    /// When an anchor changes after propagation, the propagated masks of its neighbouring intervals go out of date
    /// (LLD 3.2) until propagation runs again.
    /// </summary>
    public static async Task MarkOutOfDateAsync(IAppDbContext db, Guid loopId, IReadOnlyList<int> anchors, IEnumerable<int> changedFrames, CancellationToken ct)
    {
        if (anchors.Count < 2)
        {
            return;
        }

        var intervals = FrameInterval.BetweenAnchors(anchors);
        var frames = changedFrames
            .SelectMany(frame => intervals.Where(i => i.Start == frame || i.End == frame || (i.Start < frame && frame < i.End)))
            .SelectMany(i => i.InnerFrames)
            .ToHashSet();
        if (frames.Count == 0)
        {
            return;
        }

        var annotations = await db.Annotations.Include(a => a.Revisions)
            .Where(a => a.LoopId == loopId && a.Scope == AnnotationScope.Working && frames.Contains(a.FrameIndex))
            .ToListAsync(ct);
        foreach (var annotation in annotations.Where(a => a.Current?.Origin == RevisionOrigin.Propagated))
        {
            annotation.MarkOutOfDate();
        }
    }
}

internal static class Hashing
{
    public static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}

/// <summary>Orders file names the way people do: frame_2 before frame_10.</summary>
internal sealed class NaturalOrder : IComparer<string>
{
    public static readonly NaturalOrder Instance = new();

    public int Compare(string? x, string? y)
    {
        x ??= "";
        y ??= "";
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                var startX = i;
                var startY = j;
                while (i < x.Length && char.IsAsciiDigit(x[i]))
                {
                    i++;
                }

                while (j < y.Length && char.IsAsciiDigit(y[j]))
                {
                    j++;
                }

                var numberX = x[startX..i].TrimStart('0');
                var numberY = y[startY..j].TrimStart('0');
                var order = numberX.Length != numberY.Length ? numberX.Length.CompareTo(numberY.Length) : string.CompareOrdinal(numberX, numberY);
                if (order != 0)
                {
                    return order;
                }
            }
            else
            {
                var order = char.ToLowerInvariant(x[i]).CompareTo(char.ToLowerInvariant(y[j]));
                if (order != 0)
                {
                    return order;
                }

                i++;
                j++;
            }
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }
}
