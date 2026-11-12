using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EchoWave.Application.Services;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EchoWave.Api;

public static class Limits
{
    /// <summary>The largest upload (LLD 9.4).</summary>
    public const long UploadBytes = 500L * 1024 * 1024;

    /// <summary>The largest mask PNG.</summary>
    public const long MaskBytes = 20L * 1024 * 1024;
}

/// <summary>The body of every error: { code, message, details } (LLD 10.3). Codes are E01 to E10, Validation or NotFound.</summary>
public sealed record ErrorBody(string Code, string Message, IReadOnlyDictionary<string, object?> Details);

public static class Errors
{
    public static readonly JsonSerializerOptions Json = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static int StatusFor(ErrorKind kind) => kind switch
    {
        ErrorKind.Invalid => StatusCodes.Status400BadRequest,
        ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
        ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        ErrorKind.NotFound => StatusCodes.Status404NotFound,
        ErrorKind.Conflict => StatusCodes.Status409Conflict,
        ErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };

    public static Task WriteAsync(HttpContext context, int status, string code, string message, IReadOnlyDictionary<string, object?>? details = null)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ErrorBody(code, message, details ?? new Dictionary<string, object?>()), Json);
    }

    /// <summary>A body that does not match the endpoint's model: missing fields or wrong types.</summary>
    public static IActionResult InvalidModelState(ActionContext context)
    {
        var problems = context.ModelState
            .Where(entry => entry.Value?.Errors.Count > 0)
            .ToDictionary(entry => entry.Key, entry => (object?)entry.Value!.Errors.Select(e => e.ErrorMessage).ToList());
        return new BadRequestObjectResult(new ErrorBody("Validation", "The request is missing fields or has fields of the wrong type.", problems));
    }
}

/// <summary>Turns domain errors into their HTTP status and { code, message, details }; anything else is a logged 500.</summary>
public sealed class ErrorHandler(ILogger<ErrorHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        switch (exception)
        {
            case DomainException error:
                await Errors.WriteAsync(context, Errors.StatusFor(error.Kind), error.Code.ToString(), error.Message, error.Details);
                break;
            case BadHttpRequestException error:
                await Errors.WriteAsync(context, error.StatusCode, "Validation", error.Message);
                break;
            default:
                logger.LogError(exception, "Unhandled error in {Method} {Path}", context.Request.Method, context.Request.Path);
                await Errors.WriteAsync(
                    context,
                    StatusCodes.Status500InternalServerError,
                    "Internal",
                    "Something went wrong. The API log has the details under this request id.",
                    new Dictionary<string, object?> { ["requestId"] = context.TraceIdentifier });
                break;
        }

        return true;
    }
}

public sealed class JwtOptions
{
    public string Issuer { get; set; } = "echowave-api";

    public string Audience { get; set; } = "echowave-client";

    /// <summary>At least 32 characters; set it with dotnet user-secrets.</summary>
    public string SigningKey { get; set; } = "";

    public int LifetimeMinutes { get; set; } = 480;

    public void Validate()
    {
        if (SigningKey.Length < 32 || SigningKey.Contains("set-with-dotnet-user-secrets", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Jwt:SigningKey is not set (at least 32 characters). Set it with: dotnet user-secrets set \"Jwt:SigningKey\" \"<random text>\"");
        }
    }
}

/// <summary>Issues the JWT bearer tokens the client sends with every request; the role claim drives authorization.</summary>
public sealed class TokenService(JwtOptions options, TimeProvider clock)
{
    private readonly JsonWebTokenHandler handler = new();

    public (string Token, DateTimeOffset ExpiresAt) Issue(User user)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(options.LifetimeMinutes);
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = user.Id.ToString(),
                ["name"] = user.Username,
                ["role"] = user.Role.ToString(),
            },
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SigningKey)), SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }
}

/// <summary>Development only: applies the migrations and creates the three seeded accounts from user secrets.</summary>
public static class DevelopmentSetup
{
    private static readonly (string Username, string DisplayName, Role Role, string Key)[] Accounts =
    [
        ("manager", "Manager", Role.Manager, "Manager"),
        ("annotator", "Annotator", Role.Annotator, "Annotator"),
        ("reviewer", "Expert Reviewer", Role.ExpertReviewer, "Reviewer"),
    ];

    public static async Task RunAsync(IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        foreach (var (username, displayName, role, key) in Accounts)
        {
            var password = configuration[$"Seed:Passwords:{key}"];
            if (string.IsNullOrWhiteSpace(password) || password.Contains("set-with-dotnet-user-secrets", StringComparison.Ordinal))
            {
                logger.LogWarning("Seed:Passwords:{Key} is not set; the {Username} account is not created", key, username);
                continue;
            }

            if (await accounts.EnsureUserAsync(username, displayName, role, password, CancellationToken.None))
            {
                logger.LogInformation("Created the development account {Username} ({Role})", username, role);
            }
        }
    }
}
