using System.Text.Json;
using System.Text.Json.Serialization;
using EchoWave.Application.Abstractions;
using EchoWave.Domain;

namespace EchoWave.Application.Versions;

/// <summary>
/// versions/v{n}/manifest.json (LLD 9.1): a complete, read-only snapshot of a submitted or approved set. Each frame
/// names its mask file in the version folder, its origin and revision, and the score of its last propagated mask.
/// </summary>
public sealed record VersionManifest(
    Guid LoopId,
    string LoopName,
    int Version,
    VersionKind Kind,
    int? BasedOn,
    PersonView CreatedBy,
    DateTimeOffset CreatedAt,
    Guid TaskId,
    TargetStructure Structure,
    int Label,
    AnnotationType AnnotationType,
    double Threshold,
    int FrameCount,
    int Width,
    int Height,
    double? FrameRate,
    IReadOnlyList<ManifestFrame> Frames);

/// <summary>
/// One frame of a version. Uncertainty, agreement, score, flag and reason describe the frame's last propagated mask
/// (null for an anchor); for a corrected frame the mask itself is the expert's. Decision fields are set in approved versions.
/// </summary>
public sealed record ManifestFrame(
    int Index,
    bool IsAnchor,
    string Mask,
    string Sha256,
    RevisionOrigin Origin,
    AnnotationScope Scope,
    int RevisionNo,
    Guid? AuthorId,
    Guid? ModelVersionId,
    double? Uncertainty,
    double? Agreement,
    double? Score,
    bool IsFlagged,
    FlagReason? FlagReason,
    DecisionType? Decision = null,
    Guid? DecidedBy = null,
    DateTimeOffset? DecidedAt = null);

public static class ManifestJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static byte[] Write<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Read<T>(byte[] json) => JsonSerializer.Deserialize<T>(json, Options)
        ?? throw new InvalidDataException($"The JSON does not hold a {typeof(T).Name}.");

    public static async Task<VersionManifest> ReadAsync(IArtifactStore store, Guid loopId, int version, CancellationToken ct) =>
        Read<VersionManifest>(await store.ReadAsync(ArtifactPaths.VersionManifest(loopId, version), ct));
}

/// <summary>
/// Writes a version folder: each frame's mask copied to masks/{frame}.png, then manifest.json. The caller holds the
/// loop's lock and commits the version row afterwards; on failure it deletes the returned paths.
/// </summary>
internal static class VersionFolder
{
    /// <param name="sources">For each frame, the stored mask to copy and its expected SHA-256.</param>
    public static async Task WriteAsync(
        IArtifactStore store,
        VersionManifest manifest,
        IReadOnlyDictionary<int, (string Path, string Sha256)> sources,
        List<string> written,
        CancellationToken ct)
    {
        // With the loop locked and no row for this number, files already here are left by a run that never committed.
        var targets = manifest.Frames.Select(f => ArtifactPaths.VersionMask(manifest.LoopId, manifest.Version, f.Index))
            .Append(ArtifactPaths.VersionManifest(manifest.LoopId, manifest.Version));
        foreach (var target in targets)
        {
            store.Delete(target);
        }

        foreach (var frame in manifest.Frames)
        {
            var (path, sha256) = sources[frame.Index];
            var bytes = await store.ReadAsync(path, ct);
            var target = ArtifactPaths.VersionMask(manifest.LoopId, manifest.Version, frame.Index);
            var stored = await store.WriteAsync(target, bytes, ct);
            written.Add(target);
            if (stored.Sha256 != sha256)
            {
                throw new InvalidDataException($"The mask of frame {frame.Index} ({path}) does not match its recorded hash.");
            }
        }

        var manifestPath = ArtifactPaths.VersionManifest(manifest.LoopId, manifest.Version);
        await store.WriteAsync(manifestPath, ManifestJson.Write(manifest), ct);
        written.Add(manifestPath);
    }
}
