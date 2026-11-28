namespace EchoWave.Domain;

/// <summary>The error scenarios of LLD 11.1, plus Validation for any other broken input rule (LLD 9.4).</summary>
public enum ErrorCode
{
    /// <summary>Input that breaks a validation rule not covered by E01 to E10.</summary>
    Validation,

    /// <summary>Wrong credentials or a suspended account.</summary>
    E01,

    /// <summary>The action is not allowed for the role or the state.</summary>
    E02,

    /// <summary>An upload that cannot be decoded, or has fewer than 2 frames.</summary>
    E03,

    /// <summary>An empty mask, or a box outside the frame.</summary>
    E04,

    /// <summary>Propagation while an anchor has no mask.</summary>
    E05,

    /// <summary>A second propagation job while one is active.</summary>
    E06,

    /// <summary>The model service is down, not ready or timed out.</summary>
    E07,

    /// <summary>Submission while an interval is out of date.</summary>
    E08,

    /// <summary>An edit on a submitted or approved loop.</summary>
    E09,

    /// <summary>A failing approval check, or an export before approval.</summary>
    E10,

    /// <summary>The dataset, loop, frame, task, user or job does not exist.</summary>
    NotFound,
}

/// <summary>What kind of failure it is, so the API can choose the HTTP status.</summary>
public enum ErrorKind
{
    Invalid,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    Unavailable,
}

/// <summary>A broken domain rule. The API returns it as { code, message, details }.</summary>
public sealed class DomainException(
    ErrorCode code,
    ErrorKind kind,
    string message,
    IReadOnlyDictionary<string, object?>? details = null) : Exception(message)
{
    public ErrorCode Code { get; } = code;

    public ErrorKind Kind { get; } = kind;

    public IReadOnlyDictionary<string, object?> Details { get; } = details ?? new Dictionary<string, object?>();

    public static DomainException Invalid(string message, IReadOnlyDictionary<string, object?>? details = null) =>
        new(ErrorCode.Validation, ErrorKind.Invalid, message, details);

    public static DomainException NotFound(string what) => new(ErrorCode.NotFound, ErrorKind.NotFound, $"{what} was not found.");

    /// <summary>E07, with the LLD's message and the cause in the details.</summary>
    public static DomainException ServiceUnavailable(string reason) =>
        new(ErrorCode.E07, ErrorKind.Unavailable, "Propagation service not available.",
            new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>E02 for the wrong person or role (403), with the LLD's message.</summary>
    public static DomainException RoleNotAllowed(string? reason = null) =>
        new(ErrorCode.E02, ErrorKind.Forbidden, "Your role cannot perform this action.",
            reason is null ? null : new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>E02 for an action the loop's status does not allow (409).</summary>
    public static DomainException StateNotAllowed(string action, LoopStatus status) =>
        new(ErrorCode.E02, ErrorKind.Conflict, $"A cine loop that is {status.Display()} cannot be {action}.",
            new Dictionary<string, object?> { ["status"] = status.ToString() });

    /// <summary>E09: the Annotator's working set is locked while the loop is under review or approved.</summary>
    public static DomainException ReadOnly(LoopStatus status) =>
        new(ErrorCode.E09, ErrorKind.Conflict, "This cine loop is read-only.",
            new Dictionary<string, object?> { ["status"] = status.ToString() });
}
