using System.Security.Cryptography;
using System.Text.RegularExpressions;
using EchoWave.Application.Abstractions;
using Microsoft.Extensions.Options;

namespace EchoWave.Infrastructure.Storage;

public sealed class StorageOptions
{
    /// <summary>The artifact root; a leading ~ means the user's home folder.</summary>
    public string ArtifactRoot { get; set; } = "~/.echowave/artifacts";
}

/// <summary>
/// The artifact store on the local disk (LLD 9.5). Each file is written under a temporary name and renamed into
/// place, so a reader never sees half a file, and a stored file is never overwritten.
/// </summary>
public sealed partial class FileArtifactStore : IArtifactStore
{
    public FileArtifactStore(IOptions<StorageOptions> options)
    {
        Root = Path.GetFullPath(ExpandHome(options.Value.ArtifactRoot));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public async Task<StoredFile> WriteAsync(string relativePath, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var target = Resolve(relativePath);
        if (File.Exists(target))
        {
            throw new IOException($"{relativePath} already exists; stored files are never changed.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await stream.WriteAsync(content, ct);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, target, overwrite: false);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }

        return new StoredFile(relativePath, Convert.ToHexStringLower(SHA256.HashData(content.Span)), content.Length);
    }

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken ct) => File.ReadAllBytesAsync(Resolve(relativePath), ct);

    public bool Exists(string relativePath) => File.Exists(Resolve(relativePath));

    public void Delete(string relativePath)
    {
        var path = Resolve(relativePath);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    internal static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~', '/'))
            : path;

    /// <summary>Only relative paths of safe characters, without . or .. parts, that stay under the root.</summary>
    private string Resolve(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || !SafePath().IsMatch(relativePath)
            || relativePath.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new ArgumentException($"Not a valid artifact path: {relativePath}", nameof(relativePath));
        }

        var full = Path.GetFullPath(Path.Combine(Root, relativePath));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Not a valid artifact path: {relativePath}", nameof(relativePath));
        }

        return full;
    }

    [GeneratedRegex("^[A-Za-z0-9._/-]+$")]
    private static partial Regex SafePath();
}
