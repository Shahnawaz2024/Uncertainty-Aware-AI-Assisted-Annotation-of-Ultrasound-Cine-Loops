using System.Security.Cryptography;
using System.Text;
using EchoWave.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Npgsql;

namespace EchoWave.Api;

/// <summary>Marks an endpoint whose requests may carry an Idempotency-Key (LLD 11.2).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute : Attribute;

/// <summary>
/// Idempotency-Key on the endpoints marked [Idempotent] (LLD 11.2: job, submission and approval requests; brief M6:
/// and export). The same user sending the same key with the same request gets the first response again, with
/// Idempotent-Replayed: true, and the action runs once. The same key with a different request is refused (409). Only
/// successful responses are kept, for 24 hours; a request that fails changed nothing, so its key can be tried again.
/// </summary>
public sealed class IdempotencyMiddleware(RequestDelegate next, IServiceScopeFactory scopes, TimeProvider clock, ILogger<IdempotencyMiddleware> logger)
{
    public const string Header = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";
    public const int MaxKeyLength = 200;

    /// <summary>How long a completed key is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    /// <summary>A pending key older than this belongs to a request that never finished (the API stopped); it may be taken over.</summary>
    public static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(2);

    private const int MaxStoredBody = 1024 * 1024;

    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<IdempotentAttribute>() is null
            || !context.Request.Headers.TryGetValue(Header, out var values)
            || !Guid.TryParse(context.User.FindFirst("sub")?.Value, out var userId))
        {
            await next(context);
            return;
        }

        var key = values.ToString();
        if (key.Length is 0 or > MaxKeyLength || key.Any(c => c is < '!' or > '~'))
        {
            await Errors.WriteAsync(context, StatusCodes.Status400BadRequest, "Validation",
                $"An {Header} has 1 to {MaxKeyLength} visible ASCII characters.");
            return;
        }

        // The body is read here, before the action, so the endpoint's own size limit has to be applied here too.
        if (endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize is { } limit
            && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = limit;
        }

        var request = context.Request;
        request.EnableBuffering();
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, context.RequestAborted);
        request.Body.Position = 0;
        var hash = Fingerprint(request.Method, request.Path, request.QueryString.Value, request.ContentType, body.ToArray());

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (outcome, stored) = await ClaimAsync(db, userId, key, hash, request.Method, request.Path, context.RequestAborted);
        switch (outcome)
        {
            case Outcome.InProgress:
                await Errors.WriteAsync(context, StatusCodes.Status409Conflict, "Validation",
                    $"A request with this {Header} is still being processed; try again in a moment.");
                return;
            case Outcome.Mismatch:
                await Errors.WriteAsync(context, StatusCodes.Status409Conflict, "Validation",
                    $"This {Header} was used for a different request; use a new key for a new request.");
                return;
            case Outcome.Replay:
                await ReplayAsync(context, stored!);
                return;
        }

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
        }
        catch
        {
            context.Response.Body = original;
            await ReleaseAsync(db, userId, key);
            throw;
        }

        context.Response.Body = original;
        var status = context.Response.StatusCode;
        if (status is >= 200 and < 300 && buffer.Length <= MaxStoredBody)
        {
            var content = buffer.ToArray();
            var contentType = context.Response.ContentType;
            var location = context.Response.Headers.Location.ToString();
            var now = clock.GetUtcNow();
            await db.IdempotencyKeys.Where(r => r.UserId == userId && r.Key == key).ExecuteUpdateAsync(set => set
                .SetProperty(r => r.IsComplete, true)
                .SetProperty(r => r.StatusCode, status)
                .SetProperty(r => r.ContentType, contentType)
                .SetProperty(r => r.Location, location.Length == 0 ? null : location)
                .SetProperty(r => r.Body, content)
                .SetProperty(r => r.CompletedAt, now), CancellationToken.None);
        }
        else
        {
            await ReleaseAsync(db, userId, key);
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, CancellationToken.None);
    }

    /// <summary>
    /// SHA-256 over the method, path, query, media type and body. A multipart body's boundary is random per request,
    /// so it is left out: a client that retries the same form gets the same fingerprint.
    /// </summary>
    public static string Fingerprint(string method, string path, string? query, string? contentType, byte[] body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        MediaTypeHeaderValue.TryParse(contentType, out var mediaType);
        hash.AppendData(Encoding.UTF8.GetBytes($"{method.ToUpperInvariant()}\n{path}\n{query}\n{mediaType?.MediaType.Value?.ToLowerInvariant()}\n"));
        var boundary = mediaType?.Boundary.Value?.Trim('"');
        if (string.IsNullOrEmpty(boundary))
        {
            hash.AppendData(body);
        }
        else
        {
            var marker = Encoding.UTF8.GetBytes(boundary);
            var rest = body.AsSpan();
            for (var at = rest.IndexOf(marker); at >= 0; at = rest.IndexOf(marker))
            {
                hash.AppendData(rest[..at]);
                hash.AppendData("\0boundary\0"u8);
                rest = rest[(at + marker.Length)..];
            }

            hash.AppendData(rest);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async Task<(Outcome, IdempotencyRecord?)> ClaimAsync(
        AppDbContext db, Guid userId, string key, string hash, string method, string path, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = clock.GetUtcNow();
            db.IdempotencyKeys.Add(new IdempotencyRecord(userId, key, hash, method, path, now));
            try
            {
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                var expired = now - Retention;
                await db.IdempotencyKeys.Where(r => r.CreatedAt < expired).ExecuteDeleteAsync(ct);
                return (Outcome.Claimed, null);
            }
            catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                db.ChangeTracker.Clear();
            }

            var existing = await db.IdempotencyKeys.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == userId && r.Key == key, ct);
            if (existing is null)
            {
                continue; // removed meanwhile; claim again
            }

            var stale = existing.CreatedAt < now - Retention || (!existing.IsComplete && existing.CreatedAt < now - Abandoned);
            if (stale)
            {
                logger.LogInformation("Idempotency-Key of user {UserId} from {CreatedAt} expired; the request runs again", userId, existing.CreatedAt);
                await db.IdempotencyKeys.Where(r => r.UserId == userId && r.Key == key && r.CreatedAt == existing.CreatedAt).ExecuteDeleteAsync(ct);
                continue;
            }

            if (!existing.IsComplete)
            {
                return (Outcome.InProgress, null);
            }

            return existing.RequestHash == hash ? (Outcome.Replay, existing) : (Outcome.Mismatch, null);
        }

        return (Outcome.InProgress, null);
    }

    private static async Task ReplayAsync(HttpContext context, IdempotencyRecord stored)
    {
        context.Response.StatusCode = stored.StatusCode ?? StatusCodes.Status200OK;
        if (stored.ContentType is not null)
        {
            context.Response.ContentType = stored.ContentType;
        }

        if (stored.Location is not null)
        {
            context.Response.Headers.Location = stored.Location;
        }

        context.Response.Headers[ReplayedHeader] = "true";
        if (stored.Body is { Length: > 0 } content)
        {
            await context.Response.Body.WriteAsync(content, context.RequestAborted);
        }
    }

    private static Task ReleaseAsync(AppDbContext db, Guid userId, string key) =>
        db.IdempotencyKeys.Where(r => r.UserId == userId && r.Key == key && !r.IsComplete).ExecuteDeleteAsync(CancellationToken.None);

    private enum Outcome
    {
        Claimed,
        Replay,
        Mismatch,
        InProgress,
    }
}
