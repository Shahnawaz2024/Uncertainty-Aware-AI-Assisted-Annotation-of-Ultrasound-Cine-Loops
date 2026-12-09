using EchoWave.Domain;

namespace EchoWave.Application.Propagation;

/// <summary>
/// The model behind propagation (LLD 5.5). RemotePythonPropagationService implements it in Infrastructure by calling
/// the inference service; an ONNX Runtime implementation can be added later behind the same interface.
/// </summary>
public interface IPropagationService
{
    /// <summary>
    /// Propagates one interval. Trusted masks come back unchanged and are never overwritten. While the model works,
    /// <paramref name="progress"/> (if given) hears how many frames are done; it is called from another thread.
    /// </summary>
    Task<PropagationResult> PropagateAsync(PropagationRequest request, IProgress<PropagationProgress>? progress, CancellationToken ct);

    /// <summary>Model, version, device and readiness, from GET /v1/health. Run propagation stays disabled until ready.</summary>
    Task<PropagationServiceStatus> GetStatusAsync(CancellationToken ct);
}

/// <summary>
/// One interval to propagate. Frames and trusted masks are paths in the artifact store; the implementation reads them
/// and sends them inside the request, because the API and the inference service share no folder.
/// </summary>
public sealed record PropagationRequest(
    Guid RequestId,
    Guid LoopId,
    int Start,
    int End,
    IReadOnlyList<FrameFile> Frames,
    IReadOnlyList<TrustedMask> Trusted,
    string ModelId,
    TargetStructure Structure);

/// <summary>A frame of the interval: an 8-bit grayscale PNG in the artifact store.</summary>
public sealed record FrameFile(int FrameIndex, string Path);

/// <summary>A trusted frame's mask (0/255 PNG) in the artifact store: an anchor, or an accepted or corrected frame.</summary>
public sealed record TrustedMask(int FrameIndex, string Path);

/// <summary>What the inference service returned for one interval.</summary>
public sealed record PropagationResult(
    string ModelId,
    string ModelVersion,
    string Device,
    FusionMethod Method,
    IReadOnlyList<PropagatedFrame> Frames,
    TimeSpan Duration);

/// <summary>A frame's mask (8-bit PNG, 0/255) with its uncertainty U and agreement A; either is null when unavailable.</summary>
public sealed record PropagatedFrame(int FrameIndex, bool Trusted, byte[] MaskPng, long Area, double? Uncertainty, double? Agreement);

/// <summary>The frames of one interval the model has finished so far (in frame order) and how many it will do.</summary>
public sealed record PropagationProgress(int FramesDone, int FramesTotal);

/// <summary>GET /v1/health: model, version, device, ready, and whether a request is running.</summary>
public sealed record PropagationServiceStatus(string ModelId, string ModelVersion, string Device, bool Ready, bool Busy);

/// <summary>
/// Change scores of a loop's frames for the anchor proposal (brief M7, FR-KF-01, FR-KF-03): POST /v1/change-scores.
/// Each score is the frame's share of the loop's change (motion and appearance, equal weight); they add up to 1.
/// </summary>
public interface IChangeScoreService
{
    Task<ChangeScoreResult> ScoreAsync(Guid loopId, IReadOnlyList<FrameFile> frames, CancellationToken ct);
}

/// <summary>Frame i against frame i − 1: mean optical-flow length (px at the service's size), 1 − SSIM, and the score.</summary>
public sealed record FrameChange(int FrameIndex, double Motion, double Appearance, double Score);

public sealed record ChangeScoreResult(IReadOnlyList<FrameChange> Frames, double MotionWeight, double AppearanceWeight, int Size, TimeSpan Duration);
