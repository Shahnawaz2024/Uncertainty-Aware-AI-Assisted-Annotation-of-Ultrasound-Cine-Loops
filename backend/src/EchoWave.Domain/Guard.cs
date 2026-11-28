using System.Text.RegularExpressions;

namespace EchoWave.Domain;

/// <summary>Input checks shared by the entities.</summary>
internal static partial class Guard
{
    public static string Text(string? value, string what, int maxLength = 200)
    {
        var trimmed = value?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            throw DomainException.Invalid($"{what} is required.");
        }

        if (trimmed.Length > maxLength)
        {
            throw DomainException.Invalid($"{what} can have at most {maxLength} characters.");
        }

        return trimmed;
    }

    public static string? OptionalText(string? value, string what, int maxLength = 2000) =>
        string.IsNullOrWhiteSpace(value) ? null : Text(value, what, maxLength);

    /// <summary>A SHA-256 hash as 64 hex digits, stored in lower case.</summary>
    public static string Sha256(string? value, string what)
    {
        var hash = value?.Trim().ToLowerInvariant() ?? "";
        if (!Sha256Pattern().IsMatch(hash))
        {
            throw DomainException.Invalid($"{what} must be a SHA-256 hash (64 hex digits).");
        }

        return hash;
    }

    /// <summary>A value from 0 to 1, such as U, A or the weight w.</summary>
    public static double Unit(double value, string what)
    {
        if (double.IsNaN(value) || value < 0 || value > 1)
        {
            throw DomainException.Invalid($"{what} must be between 0 and 1.");
        }

        return value;
    }

    public static int FrameIndex(int index, int frameCount)
    {
        if (index < 0 || index >= frameCount)
        {
            throw DomainException.Invalid($"Frame {index} does not exist; the cine loop has frames 0 to {frameCount - 1}.");
        }

        return index;
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();
}
