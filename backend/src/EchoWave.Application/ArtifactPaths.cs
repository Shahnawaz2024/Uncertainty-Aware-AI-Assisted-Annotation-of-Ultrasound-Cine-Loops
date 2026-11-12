using System.Text.RegularExpressions;
using EchoWave.Domain;

namespace EchoWave.Application;

/// <summary>The file layout under {ArtifactRoot} (LLD 9.5). Paths are relative and use forward slashes.</summary>
public static partial class ArtifactPaths
{
    public static string Source(Guid loopId, string fileName) => $"loops/{loopId}/source/{SafeName(fileName)}";

    public static string Frame(Guid loopId, int frame) => $"loops/{loopId}/frames/{frame:D6}.png";

    /// <summary>
    /// A saved mask revision. Working-set revisions follow the LLD (masks/{frame}/r0001.png); review revisions of
    /// version vN go one level down (masks/{frame}/v{n}/r0001.png), so the two never share a path.
    /// </summary>
    public static string Mask(Guid loopId, int frame, AnnotationScope scope, int? versionNumber, int revision) =>
        scope == AnnotationScope.Working
            ? $"loops/{loopId}/masks/{frame}/r{revision:D4}.png"
            : $"loops/{loopId}/masks/{frame}/v{versionNumber}/r{revision:D4}.png";

    /// <summary>A propagation output: kind is fused, fwd or bwd.</summary>
    public static string JobMask(Guid loopId, Guid jobId, string kind, int frame) => $"loops/{loopId}/jobs/{jobId}/{kind}/{frame:D6}.png";

    /// <summary>A file name reduced to letters, digits, dots, dashes and underscores.</summary>
    public static string SafeName(string fileName)
    {
        var name = UnsafeCharacters().Replace(Path.GetFileName(fileName), "_").Trim('.');
        return name.Length == 0 ? "upload" : name;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacters();
}
