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
        .AddScoped<PropagationJobService>()
        .AddScoped<LoopQueryService>();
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
        db.AuditLog.Add(new AuditLogEntry(at, actor.Id, action, entityType, entityId, loopId, details is null ? null : JsonSerializer.Serialize(details)));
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
