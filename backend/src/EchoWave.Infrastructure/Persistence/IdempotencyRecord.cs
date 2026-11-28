namespace EchoWave.Infrastructure.Persistence;

/// <summary>
/// One Idempotency-Key of one user (table idempotency_keys, LLD 11.2). Written as pending when the request starts;
/// completed with the response when it succeeds, or deleted when it fails, so the key can be tried again.
/// </summary>
public sealed class IdempotencyRecord
{
    private IdempotencyRecord()
    {
    }

    public IdempotencyRecord(Guid userId, string key, string requestHash, string method, string path, DateTimeOffset createdAt)
    {
        UserId = userId;
        Key = key;
        RequestHash = requestHash;
        Method = method;
        Path = path;
        CreatedAt = createdAt;
    }

    public Guid UserId { get; private set; }

    public string Key { get; private set; } = "";

    /// <summary>SHA-256 of method, path, query, media type and body: the same key must come with the same request.</summary>
    public string RequestHash { get; private set; } = "";

    public string Method { get; private set; } = "";

    public string Path { get; private set; } = "";

    public bool IsComplete { get; private set; }

    public int? StatusCode { get; private set; }

    public string? ContentType { get; private set; }

    public string? Location { get; private set; }

    public byte[]? Body { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }
}
