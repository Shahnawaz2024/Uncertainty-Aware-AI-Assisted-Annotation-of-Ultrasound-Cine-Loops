using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Infrastructure.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EchoWave.Tests.Infrastructure;

/// <summary>The artifact store (LLD 9.5): temporary name then rename, never overwrite, paths stay under the root.</summary>
public class FileArtifactStoreTests
{
    [Fact]
    public async Task A_written_file_can_be_read_back_with_its_hash()
    {
        using var temp = new TempStore();
        byte[] content = [1, 2, 3, 4];

        var stored = await temp.Store.WriteAsync("loops/a/frames/000000.png", content, CancellationToken.None);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), stored.Sha256);
        Assert.Equal(content, await temp.Store.ReadAsync("loops/a/frames/000000.png", CancellationToken.None));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_stored_file_is_never_overwritten()
    {
        using var temp = new TempStore();
        await temp.Store.WriteAsync("loops/a/masks/0/r0001.png", new byte[] { 1 }, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => temp.Store.WriteAsync("loops/a/masks/0/r0001.png", new byte[] { 2 }, CancellationToken.None));
        Assert.Equal(new byte[] { 1 }, await temp.Store.ReadAsync("loops/a/masks/0/r0001.png", CancellationToken.None));
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("/etc/passwd")]
    [InlineData("loops//a.png")]
    [InlineData("loops/./a.png")]
    [InlineData("loops\\a.png")]
    [InlineData("")]
    public async Task Paths_stay_inside_the_artifact_root(string path)
    {
        using var temp = new TempStore();

        await Assert.ThrowsAsync<ArgumentException>(() => temp.Store.WriteAsync(path, new byte[] { 1 }, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_removes_a_file_whose_row_was_never_committed()
    {
        using var temp = new TempStore();
        await temp.Store.WriteAsync("loops/a/jobs/b/fused/000003.png", new byte[] { 1 }, CancellationToken.None);

        temp.Store.Delete("loops/a/jobs/b/fused/000003.png");

        Assert.False(temp.Store.Exists("loops/a/jobs/b/fused/000003.png"));
    }
}

public class ImageCodecTests
{
    [Fact]
    public void A_grayscale_png_round_trips()
    {
        var png = Images.Frame(31, 17, seed: 4);

        var image = Images.Codec.TryDecodeGray(png);

        Assert.NotNull(image);
        Assert.Equal((31, 17), (image.Width, image.Height));
        Assert.Equal(png, Images.Codec.EncodePng(image));
    }

    [Fact]
    public void Bytes_that_are_not_an_image_give_null()
    {
        Assert.Null(Images.Codec.TryDecodeGray(Encoding.UTF8.GetBytes("a text file renamed to .png")));
    }
}

/// <summary>The inference-service client (LLD 10.2) against a stub HTTP handler.</summary>
public class RemotePythonPropagationServiceTests
{
    private const string Key = "test-service-key-0123456789";

    [Fact]
    public async Task Propagate_sends_frames_and_trusted_masks_in_order_with_key_and_request_id()
    {
        using var temp = new TempStore();
        var frames = new List<FrameFile>();
        for (var index = 4; index <= 6; index++)
        {
            var stored = await temp.Store.WriteAsync($"loops/l/frames/{index:D6}.png", Images.Frame(8, 6, index), CancellationToken.None);
            frames.Add(new FrameFile(index, stored.Path));
        }

        var start = await temp.Store.WriteAsync("loops/l/masks/4/r0001.png", Images.Mask(8, 6), CancellationToken.None);
        var end = await temp.Store.WriteAsync("loops/l/masks/6/r0001.png", Images.Mask(8, 6), CancellationToken.None);
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, new
        {
            request_id = "x",
            model_id = "camus-unet",
            model_version = "127de63ece61",
            device = "mps",
            method = "independent",
            frames = new object[]
            {
                new { index = 4, trusted = true, mask_png = "AAE=", area = 1, uncertainty = (double?)null, agreement = (double?)null },
                new { index = 5, trusted = false, mask_png = "AgM=", area = 9, uncertainty = (double?)0.42, agreement = (double?)null },
                new { index = 6, trusted = true, mask_png = "AAE=", area = 1, uncertainty = (double?)null, agreement = (double?)null },
            },
        }));
        var request = new PropagationRequest(
            Guid.NewGuid(), Guid.NewGuid(), 4, 6, frames, [new TrustedMask(4, start.Path), new TrustedMask(6, end.Path)], "camus-unet", TargetStructure.Myocardium);

        var result = await Client(handler, temp).PropagateAsync(request, null, CancellationToken.None);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("http://inference.test/v1/propagate", sent.Uri);
        Assert.Equal(Key, sent.Headers["X-Service-Key"]);
        Assert.Equal(request.RequestId.ToString("N"), sent.Headers["X-Request-Id"]);
        var parameters = JsonDocument.Parse(sent.Parts.Single(p => p.Name == "params").Text).RootElement;
        Assert.Equal("Myocardium", parameters.GetProperty("target_structure").GetString());
        Assert.Equal(new[] { 4, 6 }, parameters.GetProperty("trusted_indices").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(new[] { "000004.png", "000005.png", "000006.png" }, sent.Parts.Where(p => p.Name == "frames").Select(p => p.FileName));
        Assert.Equal(new[] { "000004.png", "000006.png" }, sent.Parts.Where(p => p.Name == "masks").Select(p => p.FileName));

        Assert.Equal(("127de63ece61", FusionMethod.Independent), (result.ModelVersion, result.Method));
        var middle = result.Frames[1];
        Assert.Equal((5, false, 0.42, (double?)null), (middle.FrameIndex, middle.Trusted, middle.Uncertainty!.Value, middle.Agreement));
        Assert.Equal(new byte[] { 2, 3 }, middle.MaskPng);
    }

    [Fact]
    public async Task Progress_is_read_while_the_propagate_request_runs()
    {
        using var temp = new TempStore();
        var frames = new List<FrameFile>();
        for (var index = 0; index <= 4; index++)
        {
            var stored = await temp.Store.WriteAsync($"loops/p/frames/{index:D6}.png", Images.Frame(8, 6, index), CancellationToken.None);
            frames.Add(new FrameFile(index, stored.Path));
        }

        var first = await temp.Store.WriteAsync("loops/p/masks/0/r0001.png", Images.Mask(8, 6), CancellationToken.None);
        var last = await temp.Store.WriteAsync("loops/p/masks/4/r0001.png", Images.Mask(8, 6), CancellationToken.None);
        var polls = 0;
        var answered = new SemaphoreSlim(0);
        var handler = new ConcurrentStub(async request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(Key, request.Headers.GetValues("X-Service-Key").Single());
                var poll = Interlocked.Increment(ref polls);
                answered.Release();
                return Json(HttpStatusCode.OK, new { request_id = "x", state = "running", start = 0, end = 4, frames_total = 3, frames_done = poll == 1 ? new[] { 1 } : new[] { 1, 2 } });
            }

            for (var i = 0; i < 2; i++)
            {
                Assert.True(await answered.WaitAsync(TimeSpan.FromSeconds(10))); // the propagate reply waits for two progress polls
            }

            var inner = Enumerable.Range(0, 5).Select(i => new
            {
                index = i, trusted = i is 0 or 4, mask_png = "AAE=", area = 1, uncertainty = (double?)null, agreement = (double?)null,
            });
            return Json(HttpStatusCode.OK, new { request_id = "x", model_id = "camus-unet", model_version = "v", device = "cpu", method = "independent", frames = inner });
        });
        var reports = new List<PropagationProgress>();
        var progress = new SynchronousProgress(report => { lock (reports) { reports.Add(report); } });
        var request = new PropagationRequest(
            Guid.NewGuid(), Guid.NewGuid(), 0, 4, frames, [new TrustedMask(0, first.Path), new TrustedMask(4, last.Path)], "camus-unet", TargetStructure.LVCavity);
        var client = new RemotePythonPropagationService(
            new HttpClient(handler), temp.Store,
            Options.Create(new InferenceServiceOptions { BaseUrl = "http://inference.test", ServiceKey = Key, TimeoutSeconds = 30 }),
            NullLogger<RemotePythonPropagationService>.Instance);

        await client.PropagateAsync(request, progress, CancellationToken.None);

        Assert.Contains($"http://inference.test/v1/progress/{request.RequestId:N}", handler.Uris);
        Assert.Equal(new[] { new PropagationProgress(1, 3), new PropagationProgress(2, 3), new PropagationProgress(3, 3) }, reports);
    }

    /// <summary>IProgress that reports on the calling thread (Progress&lt;T&gt; posts to the thread pool).</summary>
    private sealed class SynchronousProgress(Action<PropagationProgress> report) : IProgress<PropagationProgress>
    {
        public void Report(PropagationProgress value) => report(value);
    }

    /// <summary>Answers requests that arrive at the same time; the propagate call is open while progress is polled.</summary>
    private sealed class ConcurrentStub(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Uris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!.ToString());
            return respond(request);
        }
    }

    [Fact]
    public async Task An_unreachable_service_is_E07()
    {
        using var temp = new TempStore();
        var handler = new StubHandler(_ => throw new HttpRequestException("Connection refused"));
        var request = new PropagationRequest(Guid.NewGuid(), Guid.NewGuid(), 0, 1, [], [], "camus-unet", TargetStructure.LVCavity);

        var error = await Assert.ThrowsAsync<DomainException>(() => Client(handler, temp).PropagateAsync(request, null, CancellationToken.None));

        Assert.Equal((ErrorCode.E07, ErrorKind.Unavailable, "Propagation service not available."), (error.Code, error.Kind, error.Message));
    }

    [Fact]
    public async Task A_service_that_is_down_reports_not_ready()
    {
        using var temp = new TempStore();
        var handler = new StubHandler(_ => throw new HttpRequestException("Connection refused"));

        var status = await Client(handler, temp).GetStatusAsync(CancellationToken.None);

        Assert.False(status.Ready);
    }

    [Fact]
    public async Task A_file_the_service_cannot_decode_is_E03_with_its_message()
    {
        using var temp = new TempStore();
        var handler = new StubHandler(_ => Json(HttpStatusCode.UnprocessableEntity, new
        {
            code = "invalid_request",
            message = "loop_07.nii.gz could not be decoded as NIfTI.",
            details = new { },
        }));

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            Client(handler, temp).DecodeAsync("loop_07.nii.gz", Encoding.UTF8.GetBytes("text"), CancellationToken.None));

        Assert.Equal((ErrorCode.E03, "loop_07.nii.gz could not be decoded as NIfTI."), (error.Code, error.Message));
    }

    [Fact]
    public async Task A_decoded_video_comes_back_in_frame_order_with_its_frame_rate()
    {
        using var temp = new TempStore();
        var first = Images.Frame(4, 2, 1);
        var second = Images.Frame(4, 2, 2);
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, new
        {
            request_id = "r1",
            frame_count = 2,
            width = 4,
            height = 2,
            frame_rate = 55.4,
            frames = new[] { new { index = 1, png = Convert.ToBase64String(second) }, new { index = 0, png = Convert.ToBase64String(first) } },
        }));

        var loop = await Client(handler, temp).DecodeAsync("patient0451_4CH.mp4", [1, 2, 3], CancellationToken.None);

        Assert.Equal((4, 2, 55.4), (loop.Width, loop.Height, loop.FrameRate));
        Assert.Equal([first, second], loop.FramePngs);
        var sent = Assert.Single(handler.Requests);
        Assert.EndsWith("/v1/decode", sent.Uri);
        Assert.Equal("patient0451_4CH.mp4", Assert.Single(sent.Parts).FileName);
    }

    [Fact]
    public async Task Change_scores_send_every_frame_in_order_and_come_back_per_frame()
    {
        using var temp = new TempStore();
        var paths = new List<FrameFile>();
        for (var index = 0; index < 3; index++)
        {
            var stored = await temp.Store.WriteAsync($"loops/x/frames/{index:D6}.png", Images.Frame(4, 2, index), CancellationToken.None);
            paths.Add(new FrameFile(index, stored.Path));
        }

        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, new
        {
            request_id = "r1",
            frame_count = 3,
            size = 128,
            weights = new { motion = 0.5, appearance = 0.5 },
            seconds = 0.01,
            frames = new[]
            {
                new { index = 2, motion = 0.3, appearance = 0.02, score = 0.75 },
                new { index = 0, motion = 0.0, appearance = 0.0, score = 0.0 },
                new { index = 1, motion = 0.1, appearance = 0.01, score = 0.25 },
            },
        }));

        var result = await Client(handler, temp).ScoreAsync(Guid.NewGuid(), [paths[2], paths[0], paths[1]], CancellationToken.None);

        Assert.Equal([0, 1, 2], result.Frames.Select(f => f.FrameIndex));
        Assert.Equal((0.25, 0.1, 0.01), (result.Frames[1].Score, result.Frames[1].Motion, result.Frames[1].Appearance));
        Assert.Equal((0.5, 0.5, 128), (result.MotionWeight, result.AppearanceWeight, result.Size));
        var sent = Assert.Single(handler.Requests);
        Assert.EndsWith("/v1/change-scores", sent.Uri);
        Assert.Equal(["000000.png", "000001.png", "000002.png"], sent.Parts.Select(part => part.FileName));
        Assert.All(sent.Parts, part => Assert.Equal("frames", part.Name));
    }

    private static RemotePythonPropagationService Client(StubHandler handler, TempStore temp) =>
        new(
            new HttpClient(handler),
            temp.Store,
            Options.Create(new InferenceServiceOptions { BaseUrl = "http://inference.test", ServiceKey = Key, TimeoutSeconds = 5 }),
            NullLogger<RemotePythonPropagationService>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed record SentPart(string Name, string? FileName, string Text);

    private sealed record SentRequest(string Uri, Dictionary<string, string> Headers, List<SentPart> Parts);

    /// <summary>Records each request (headers and multipart parts) and answers with the given function.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var parts = new List<SentPart>();
            if (request.Content is MultipartFormDataContent form)
            {
                foreach (var part in form)
                {
                    var disposition = part.Headers.ContentDisposition ?? new ContentDispositionHeaderValue("form-data");
                    parts.Add(new SentPart(disposition.Name!.Trim('"'), disposition.FileName?.Trim('"'), await part.ReadAsStringAsync(cancellationToken)));
                }
            }

            Requests.Add(new SentRequest(
                request.RequestUri!.ToString(),
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
                parts));
            return respond(request);
        }
    }
}
