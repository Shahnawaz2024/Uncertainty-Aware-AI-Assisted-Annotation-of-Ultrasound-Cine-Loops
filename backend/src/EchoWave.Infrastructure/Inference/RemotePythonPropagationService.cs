using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EchoWave.Infrastructure.Inference;

public sealed class InferenceServiceOptions
{
    /// <summary>Where the inference service runs; later this can point at the school server.</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:8000";

    /// <summary>The shared key sent in X-Service-Key. Set it with dotnet user-secrets.</summary>
    public string ServiceKey { get; set; } = "";

    /// <summary>The longest one interval may take; on a CPU this is longer than on a GPU.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    public int HealthTimeoutSeconds { get; set; } = 5;

    public string ModelId { get; set; } = "camus-unet";
}

/// <summary>
/// IPropagationService over HTTP (LLD 5.5, 10.2). The API and the inference service share no folder, so the frames and
/// trusted masks are read from the artifact store and sent in one multipart request; the reply carries each frame's
/// mask with U and A. Every request carries the service key and a request id that the service also logs.
/// </summary>
public sealed class RemotePythonPropagationService(
    HttpClient http,
    IArtifactStore store,
    IOptions<InferenceServiceOptions> options,
    ILogger<RemotePythonPropagationService> logger) : IPropagationService, ILoopDecoder, IChangeScoreService
{
    public const string KeyHeader = "X-Service-Key";
    public const string RequestIdHeader = "X-Request-Id";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<PropagationResult> PropagateAsync(PropagationRequest request, IProgress<PropagationProgress>? progress, CancellationToken ct)
    {
        var parameters = new
        {
            start = request.Start,
            end = request.End,
            target_structure = request.Structure.ToString(),
            model_id = request.ModelId,
            trusted_indices = request.Trusted.Select(mask => mask.FrameIndex).ToArray(),
        };
        using var content = new MultipartFormDataContent { { new StringContent(JsonSerializer.Serialize(parameters)), "params" } };
        foreach (var frame in request.Frames.OrderBy(frame => frame.FrameIndex))
        {
            content.Add(Png(await store.ReadAsync(frame.Path, ct)), "frames", $"{frame.FrameIndex:D6}.png");
        }

        foreach (var mask in request.Trusted)
        {
            content.Add(Png(await store.ReadAsync(mask.Path, ct)), "masks", $"{mask.FrameIndex:D6}.png");
        }

        var watch = Stopwatch.StartNew();
        var requestId = request.RequestId.ToString("N");
        using var message = Request(HttpMethod.Post, "v1/propagate", requestId, content);
        using var stopWatching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watching = progress is null ? Task.CompletedTask : WatchProgressAsync(requestId, progress, stopWatching.Token);
        PropagateReply body;
        try
        {
            using var response = await SendAsync(message, timeout: null, ct);
            body = await ReadAsync<PropagateReply>(response, ct, "propagate");
        }
        finally
        {
            await stopWatching.CancelAsync();
            await watching;
        }

        logger.LogInformation(
            "Propagated frames {Start}-{End} with {Model} {Version} on {Device} in {Seconds:F2} s (request {RequestId})",
            request.Start, request.End, body.ModelId, body.ModelVersion, body.Device, watch.Elapsed.TotalSeconds, request.RequestId.ToString("N"));
        var segmented = body.Frames.Count(frame => !frame.Trusted);
        progress?.Report(new PropagationProgress(segmented, segmented));
        return new PropagationResult(
            body.ModelId,
            body.ModelVersion,
            body.Device,
            body.Method switch
            {
                "distance_weighted" => FusionMethod.DistanceWeighted,
                "bidirectional-optical-flow-unet" => FusionMethod.BidirectionalOpticalFlow,
                "one-sided-optical-flow-unet" => FusionMethod.OneSidedOpticalFlow,
                _ => FusionMethod.Independent,
            },
            body.Frames.Select(f => new PropagatedFrame(f.Index, f.Trusted, Convert.FromBase64String(f.MaskPng), f.Area, f.Uncertainty, f.Agreement)).ToList(),
            watch.Elapsed);
    }

    public async Task<PropagationServiceStatus> GetStatusAsync(CancellationToken ct)
    {
        try
        {
            using var message = Request(HttpMethod.Get, "v1/health", Guid.NewGuid().ToString("N"), null);
            using var response = await SendAsync(message, TimeSpan.FromSeconds(options.Value.HealthTimeoutSeconds), ct);
            var body = await ReadAsync<HealthReply>(response, ct, "health");
            return new PropagationServiceStatus(body.ModelId, body.ModelVersion, body.Device, body.Ready, body.Busy);
        }
        catch (DomainException error)
        {
            logger.LogWarning("The inference service is not available: {Reason}", error.Details.GetValueOrDefault("reason"));
            return new PropagationServiceStatus(options.Value.ModelId, "", "", Ready: false, Busy: false);
        }
    }

    public async Task<DecodedLoop> DecodeAsync(string fileName, byte[] content, CancellationToken ct)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { file, "file", fileName } };
        using var message = Request(HttpMethod.Post, "v1/decode", Guid.NewGuid().ToString("N"), form);
        using var response = await SendAsync(message, timeout: null, ct);
        if ((int)response.StatusCode == 422)
        {
            // The service names the file and the problem ("loop_07.nii.gz could not be decoded as NIfTI.").
            var error = await TryReadErrorAsync(response, ct);
            throw new DomainException(ErrorCode.E03, ErrorKind.Invalid, error?.Message ?? $"{fileName} could not be decoded.");
        }

        var body = await ReadAsync<DecodeReply>(response, ct, "decode");
        return new DecodedLoop(
            body.Width, body.Height, body.Frames.OrderBy(f => f.Index).Select(f => Convert.FromBase64String(f.Png)).ToList(), body.FrameRate);
    }

    public async Task<ChangeScoreResult> ScoreAsync(Guid loopId, IReadOnlyList<FrameFile> frames, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent();
        foreach (var frame in frames.OrderBy(frame => frame.FrameIndex))
        {
            content.Add(Png(await store.ReadAsync(frame.Path, ct)), "frames", $"{frame.FrameIndex:D6}.png");
        }

        var requestId = Guid.NewGuid().ToString("N");
        var watch = Stopwatch.StartNew();
        using var message = Request(HttpMethod.Post, "v1/change-scores", requestId, content);
        using var response = await SendAsync(message, timeout: null, ct);
        var body = await ReadAsync<ChangeScoresReply>(response, ct, "change-scores");
        logger.LogInformation("Change scores of loop {LoopId}: {Frames} frames in {Seconds:F2} s (request {RequestId})",
            loopId, body.FrameCount, watch.Elapsed.TotalSeconds, requestId);
        return new ChangeScoreResult(
            body.Frames.OrderBy(f => f.Index).Select(f => new FrameChange(f.Index, f.Motion, f.Appearance, f.Score)).ToList(),
            body.Weights.GetValueOrDefault("motion"),
            body.Weights.GetValueOrDefault("appearance"),
            body.Size,
            watch.Elapsed);
    }

    /// <summary>
    /// Asks GET /v1/progress every half second while the propagate request runs and reports each change. Progress only
    /// informs the user, so a failed poll is skipped and never fails the propagation.
    /// </summary>
    private async Task WatchProgressAsync(string requestId, IProgress<PropagationProgress> progress, CancellationToken ct)
    {
        var reported = -1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ProgressInterval, ct);
                using var message = Request(HttpMethod.Get, $"v1/progress/{requestId}", requestId, null);
                using var response = await SendAsync(message, TimeSpan.FromSeconds(options.Value.HealthTimeoutSeconds), ct);
                if (!response.IsSuccessStatusCode)
                {
                    continue; // not registered yet (the frames are still being uploaded)
                }

                var body = await response.Content.ReadFromJsonAsync<ProgressReply>(Json, ct);
                if (body is not null && body.FramesDone.Count != reported)
                {
                    reported = body.FramesDone.Count;
                    progress.Report(new PropagationProgress(reported, body.FramesTotal));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is DomainException or HttpRequestException or JsonException)
            {
                logger.LogDebug("Progress of request {RequestId} not available: {Reason}", requestId, error.Message);
            }
        }
    }

    /// <summary>How often progress is asked for while an interval runs.</summary>
    public static TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    private static ByteArrayContent Png(byte[] data)
    {
        var part = new ByteArrayContent(data);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return part;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string requestId, HttpContent? content)
    {
        var message = new HttpRequestMessage(method, new Uri(new Uri(options.Value.BaseUrl.TrimEnd('/') + "/"), path)) { Content = content };
        message.Headers.Add(KeyHeader, options.Value.ServiceKey);
        message.Headers.Add(RequestIdHeader, requestId);
        return message;
    }

    /// <summary>Sends the request; an unreachable service or a timeout becomes E07.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, TimeSpan? timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(options.Value.TimeoutSeconds));
        try
        {
            return await http.SendAsync(message, limit.Token);
        }
        catch (HttpRequestException error)
        {
            throw DomainException.ServiceUnavailable($"The inference service at {options.Value.BaseUrl} could not be reached ({error.Message}).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw DomainException.ServiceUnavailable("The inference service did not answer in time.");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct, string what)
    {
        if (!response.IsSuccessStatusCode)
        {
            var error = await TryReadErrorAsync(response, ct);
            throw DomainException.ServiceUnavailable(
                $"The inference service refused {what} with {(int)response.StatusCode}: {error?.Message ?? response.ReasonPhrase}");
        }

        return await response.Content.ReadFromJsonAsync<T>(Json, ct)
            ?? throw DomainException.ServiceUnavailable($"The inference service sent an empty {what} reply.");
    }

    private static async Task<ErrorReply?> TryReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<ErrorReply>(Json, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record HealthReply(string ModelId, string ModelVersion, string Device, bool Ready, bool Busy);

    private sealed record PropagateReply(string ModelId, string ModelVersion, string Device, string Method, List<FrameReply> Frames);

    private sealed record FrameReply(int Index, bool Trusted, string MaskPng, long Area, double? Uncertainty, double? Agreement);

    private sealed record DecodeReply(int FrameCount, int Width, int Height, double? FrameRate, List<DecodedFrameReply> Frames);

    private sealed record DecodedFrameReply(int Index, string Png);

    private sealed record ChangeScoresReply(int FrameCount, int Size, Dictionary<string, double> Weights, List<FrameChangeReply> Frames);

    private sealed record FrameChangeReply(int Index, double Motion, double Appearance, double Score);

    private sealed record ErrorReply(string Code, string Message);

    private sealed record ProgressReply(string State, int FramesTotal, List<int> FramesDone);
}
