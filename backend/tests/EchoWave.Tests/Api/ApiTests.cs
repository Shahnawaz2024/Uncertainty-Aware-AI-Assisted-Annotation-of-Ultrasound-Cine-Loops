using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Application.Services;
using EchoWave.Domain;
using EchoWave.Infrastructure.Persistence;
using EchoWave.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EchoWave.Tests.Api;

/// <summary>The API host with the PostgreSQL test database, a temporary artifact store and stand-ins for the model and decoder.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public FakePropagationService Model { get; } = new(SeededLoop.Width, SeededLoop.Height);

    public FakeLoopDecoder Decoder { get; } = new();

    public TempStore Temp { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:EchoWave", TestDatabase.ConnectionString ?? "Host=localhost;Database=none");
        builder.UseSetting("Storage:ArtifactRoot", Temp.Root);
        builder.UseSetting("Jwt:SigningKey", "test-signing-key-0123456789-0123456789-abcdef");
        // The background worker stays off: it would also pick up jobs queued by other test classes sharing the database.
        // The tests run queued jobs themselves through the same PropagationJobRunner.
        builder.UseSetting("PropagationWorker:Enabled", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPropagationService>();
            services.AddSingleton<IPropagationService>(Model);
            services.RemoveAll<ILoopDecoder>();
            services.AddSingleton<ILoopDecoder>(Decoder);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Temp.Dispose();
    }
}

/// <summary>
/// Stands in for /v1/decode: a loop of 12 frames (at 55.4 fps for a video, with no frame rate for NIfTI), or E03 for a
/// file whose name contains "broken".
/// </summary>
public sealed class FakeLoopDecoder : ILoopDecoder
{
    public const double VideoFrameRate = 55.4;

    public Task<DecodedLoop> DecodeAsync(string fileName, byte[] content, CancellationToken ct)
    {
        var isVideo = !fileName.Contains(".nii", StringComparison.OrdinalIgnoreCase);
        if (fileName.Contains("broken", StringComparison.Ordinal))
        {
            throw new DomainException(ErrorCode.E03, ErrorKind.Invalid, $"{fileName} could not be decoded as {(isVideo ? "video" : "NIfTI")}.");
        }

        var frames = Enumerable.Range(0, 12).Select(i => Images.Frame(SeededLoop.Width, SeededLoop.Height, 100 + i)).ToList();
        return Task.FromResult(new DecodedLoop(SeededLoop.Width, SeededLoop.Height, frames, isVideo ? VideoFrameRate : null));
    }
}

/// <summary>The first API slice (LLD 7.3, brief M4) end to end, with the error cases of LLD 11.1 that apply to it.</summary>
[Collection("database")]
public sealed class ApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Password = "test-password-123";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [DbFact]
    public async Task E01_a_wrong_password_is_refused_with_the_LLD_message()
    {
        var people = await PeopleAsync();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new { username = people.Manager, password = "wrong" });

        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "E01", "Username or password is incorrect.");
    }

    [DbFact]
    public async Task UT03_requests_without_a_token_are_refused()
    {
        using var client = factory.CreateClient();

        await AssertErrorAsync(await client.GetAsync("/api/tasks"), HttpStatusCode.Unauthorized, "E01", "Sign in to continue.");
    }

    [DbFact]
    public async Task E02_an_annotator_cannot_create_a_dataset()
    {
        var people = await PeopleAsync();
        using var annotator = await SignInAsync(people.Annotator);

        var response = await annotator.PostAsJsonAsync("/api/datasets", new { name = "Not allowed" });

        await AssertErrorAsync(response, HttpStatusCode.Forbidden, "E02", "Your role cannot perform this action.");
    }

    [DbFact]
    public async Task The_first_slice_runs_from_upload_to_scored_masks()
    {
        var people = await PeopleAsync();
        using var manager = await SignInAsync(people.Manager);
        using var annotator = await SignInAsync(people.Annotator);
        using var reviewer = await SignInAsync(people.Reviewer);

        // Manager: dataset (duplicate names refused), a 10-frame PNG upload (frame_10 sorts after frame_9), and the task.
        var datasetName = $"CAMUS test {Guid.NewGuid():N}";
        var dataset = await ReadAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = datasetName }), HttpStatusCode.Created);
        await AssertErrorAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = datasetName }), HttpStatusCode.Conflict, "Validation");
        var datasetId = dataset.GetProperty("id").GetGuid();

        var loop = await ReadAsync(await manager.PostAsync($"/api/datasets/{datasetId}/cine-loops", PngSequence(10)), HttpStatusCode.Created);
        Assert.Equal((10, 32, 24, "NotStarted"), (loop.GetProperty("frameCount").GetInt32(), loop.GetProperty("width").GetInt32(),
            loop.GetProperty("height").GetInt32(), loop.GetProperty("status").GetString()));
        var loopId = loop.GetProperty("id").GetGuid();
        await AssertErrorAsync(
            await manager.PostAsync($"/api/datasets/{datasetId}/cine-loops", Files(("notes.png", Encoding.UTF8.GetBytes("not an image")), ("b.png", Images.Frame(32, 24, 1)))),
            HttpStatusCode.BadRequest, "E03", "notes.png could not be decoded.");

        var users = await ReadAsync(await manager.GetAsync("/api/users"), HttpStatusCode.OK);
        Guid IdOf(string username) => users.EnumerateArray().Single(u => u.GetProperty("username").GetString() == username).GetProperty("id").GetGuid();
        var task = await ReadAsync(await manager.PostAsJsonAsync("/api/tasks", new
        {
            datasetId,
            name = "LV cavity",
            targetStructure = "LVCavity",
            annotationType = "Mask",
            annotatorId = IdOf(people.Annotator),
            reviewerId = IdOf(people.Reviewer),
            loopIds = new[] { loopId },
        }), HttpStatusCode.Created);
        Assert.Equal(("Pending", 0.80), (task.GetProperty("status").GetString(), task.GetProperty("effectiveThreshold").GetDouble()));

        // Annotator: sees the task, opens the loop, sets anchors and masks.
        var myTasks = await ReadAsync(await annotator.GetAsync("/api/tasks"), HttpStatusCode.OK);
        Assert.Contains(myTasks.EnumerateArray(), t => t.GetProperty("id").GetGuid() == task.GetProperty("id").GetGuid());
        await AssertErrorAsync(await annotator.PutAsJsonAsync($"/api/cine-loops/{loopId}/anchors", new { anchors = new[] { 0, 9 } }), HttpStatusCode.Conflict, "E02");
        Assert.Equal("InProgress", (await ReadAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/open", null), HttpStatusCode.OK)).GetProperty("status").GetString());
        await AssertErrorAsync(await annotator.PutAsJsonAsync($"/api/cine-loops/{loopId}/anchors", new { anchors = new[] { 0, 5 } }),
            HttpStatusCode.BadRequest, "Validation", "The first and last frames (0 and 9) are always anchors and cannot be removed.");
        var anchors = await ReadAsync(await annotator.PutAsJsonAsync($"/api/cine-loops/{loopId}/anchors", new { anchors = new[] { 9, 0, 5 } }), HttpStatusCode.OK);
        Assert.Equal(new[] { 0, 5, 9 }, anchors.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));

        await AssertErrorAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/propagation-jobs", null),
            HttpStatusCode.Conflict, "E05", "Frames 0, 5 and 9 have no mask yet.");
        await AssertErrorAsync(await PutMaskAsync(annotator, loopId, 0, Images.Mask(16, 16)), HttpStatusCode.BadRequest, "E04", "The annotation is empty or incomplete.");
        await AssertErrorAsync(await PutMaskAsync(annotator, loopId, 0, Images.Mask(32, 24, empty: true)), HttpStatusCode.BadRequest, "E04");
        foreach (var frame in new[] { 0, 5, 9 })
        {
            var saved = await ReadAsync(await PutMaskAsync(annotator, loopId, frame, Images.Mask(32, 24)), HttpStatusCode.OK);
            Assert.Equal(1, saved.GetProperty("revisionNo").GetInt32());
        }

        // Propagation: 202 with the job; a second start while it runs is E06.
        var started = await annotator.PostAsync($"/api/cine-loops/{loopId}/propagation-jobs", null);
        var job = await ReadAsync(started, HttpStatusCode.Accepted);
        var jobId = job.GetProperty("id").GetGuid();
        Assert.Equal(("Queued", $"/api/propagation-jobs/{jobId}"), (job.GetProperty("status").GetString(), started.Headers.Location!.ToString()));
        await AssertErrorAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/propagation-jobs", null),
            HttpStatusCode.Conflict, "E06", "A propagation job is already running.");
        job = await RunJobAsync(annotator, jobId);
        Assert.Equal(("Succeeded", 2, 2), (job.GetProperty("status").GetString(), job.GetProperty("intervalsDone").GetInt32(), job.GetProperty("intervalsTotal").GetInt32()));

        // Frames: anchors keep their manual masks; every other frame has a propagated, scored mask.
        var frames = (await ReadAsync(await annotator.GetAsync($"/api/cine-loops/{loopId}/frames"), HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.Equal(10, frames.Count);
        foreach (var frame in frames)
        {
            var index = frame.GetProperty("index").GetInt32();
            var mask = frame.GetProperty("mask");
            if (index is 0 or 5 or 9)
            {
                Assert.True(frame.GetProperty("isAnchor").GetBoolean());
                Assert.Equal("Manual", mask.GetProperty("origin").GetString());
                Assert.Equal(JsonValueKind.Null, frame.GetProperty("result").ValueKind);
                continue;
            }

            var result = frame.GetProperty("result");
            Assert.Equal("Propagated", mask.GetProperty("origin").GetString());
            Assert.Equal(0.70, result.GetProperty("score").GetDouble(), precision: 6);
            Assert.Equal(0.30, result.GetProperty("uncertainty").GetDouble(), precision: 6);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("agreement").ValueKind);
            Assert.True(result.GetProperty("isFlagged").GetBoolean());
            Assert.Equal("AgreementUnavailable", result.GetProperty("flagReason").GetString());
        }

        var maskResponse = await annotator.GetAsync($"/api/cine-loops/{loopId}/frames/3/mask");
        Assert.Equal("image/png", maskResponse.Content.Headers.ContentType!.MediaType);
        Assert.NotNull(Images.Codec.TryDecodeGray(await maskResponse.Content.ReadAsByteArrayAsync()));
        var image = Images.Codec.TryDecodeGray(await (await annotator.GetAsync($"/api/cine-loops/{loopId}/frames/0/image")).Content.ReadAsByteArrayAsync());
        Assert.Equal((32, 24), (image!.Width, image.Height));

        // The task's reviewer may look; another annotator may not.
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync($"/api/cine-loops/{loopId}/frames")).StatusCode);
        using var outsider = await SignInAsync((await PeopleAsync()).Annotator);
        await AssertErrorAsync(await outsider.GetAsync($"/api/cine-loops/{loopId}/frames"), HttpStatusCode.Forbidden, "E02");

        // Every state change left an audit row.
        using var scope = factory.Services.CreateScope();
        var actions = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLog
            .Where(a => a.LoopId == loopId).Select(a => a.Action).ToListAsync();
        Assert.Superset(new HashSet<string> { "LoopUploaded", "LoopOpened", "AnchorsSaved", "MaskSaved", "PropagationStarted" }, actions.ToHashSet());
    }

    [DbFact]
    public async Task E07_propagation_waits_for_a_ready_model_service()
    {
        var (_, annotator, loopId) = await OpenedLoopWithAnchorMasksAsync();
        factory.Model.Ready = false;
        try
        {
            await AssertErrorAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/propagation-jobs", null),
                HttpStatusCode.ServiceUnavailable, "E07", "Propagation service not available.");
        }
        finally
        {
            factory.Model.Ready = true;
        }
    }

    [DbFact]
    public async Task A_NIfTI_upload_is_decoded_by_the_inference_service()
    {
        var people = await PeopleAsync();
        using var manager = await SignInAsync(people.Manager);
        var dataset = await ReadAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = $"NIfTI {Guid.NewGuid():N}" }), HttpStatusCode.Created);
        var url = $"/api/datasets/{dataset.GetProperty("id").GetGuid()}/cine-loops";

        var loop = await ReadAsync(await manager.PostAsync(url, Files(("patient0451_4CH_half_sequence.nii.gz", [1, 2, 3]))), HttpStatusCode.Created);
        Assert.Equal(("patient0451_4CH_half_sequence", 12), (loop.GetProperty("name").GetString(), loop.GetProperty("frameCount").GetInt32()));
        Assert.Equal(JsonValueKind.Null, loop.GetProperty("frameRate").ValueKind);

        await AssertErrorAsync(await manager.PostAsync(url, Files(("broken.nii.gz", [4, 5]))), HttpStatusCode.BadRequest, "E03",
            "broken.nii.gz could not be decoded as NIfTI.");
    }

    [DbFact]
    public async Task A_video_upload_is_decoded_by_the_inference_service_and_keeps_its_frame_rate()
    {
        var people = await PeopleAsync();
        using var manager = await SignInAsync(people.Manager);
        var dataset = await ReadAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = $"Video {Guid.NewGuid():N}" }), HttpStatusCode.Created);
        var url = $"/api/datasets/{dataset.GetProperty("id").GetGuid()}/cine-loops";

        foreach (var (file, name) in new[] { ("patient0451_4CH.mp4", "patient0451_4CH"), ("loop_02.MPG", "loop_02"), ("loop_03.mpeg", "loop_03"), ("loop_04.avi", "loop_04") })
        {
            var loop = await ReadAsync(await manager.PostAsync(url, Files((file, Encoding.UTF8.GetBytes(file)))), HttpStatusCode.Created);
            Assert.Equal((name, 12, FakeLoopDecoder.VideoFrameRate),
                (loop.GetProperty("name").GetString(), loop.GetProperty("frameCount").GetInt32(), loop.GetProperty("frameRate").GetDouble()));

            // The frame rate is stored on the cine loop, not only echoed.
            await using var scope = factory.Services.CreateAsyncScope();
            var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().CineLoops.SingleAsync(l => l.Id == loop.GetProperty("id").GetGuid());
            Assert.Equal(FakeLoopDecoder.VideoFrameRate, stored.FrameRate);
        }

        await AssertErrorAsync(await manager.PostAsync(url, Files(("broken.mp4", [4, 5]))), HttpStatusCode.BadRequest, "E03",
            "broken.mp4 could not be decoded as video.");
        await AssertErrorAsync(await manager.PostAsync(url, Files(("a.mp4", [1]), ("b.png", Images.Frame(32, 24, 1)))), HttpStatusCode.BadRequest, "E03",
            "a.mp4 must be uploaded on its own: one NIfTI or video file per cine loop.");
        await AssertErrorAsync(await manager.PostAsync(url, Files(("loop.mov", [1]))), HttpStatusCode.BadRequest, "E03",
            "loop.mov is not a NIfTI file, a video (MP4, MPEG, AVI) or a PNG/JPEG frame.");
    }

    private async Task<(HttpClient Manager, HttpClient Annotator, Guid LoopId)> OpenedLoopWithAnchorMasksAsync()
    {
        var people = await PeopleAsync();
        var manager = await SignInAsync(people.Manager);
        var annotator = await SignInAsync(people.Annotator);
        var dataset = await ReadAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = $"E07 {Guid.NewGuid():N}" }), HttpStatusCode.Created);
        var loop = await ReadAsync(await manager.PostAsync($"/api/datasets/{dataset.GetProperty("id").GetGuid()}/cine-loops", PngSequence(4)), HttpStatusCode.Created);
        var users = await ReadAsync(await manager.GetAsync("/api/users"), HttpStatusCode.OK);
        Guid IdOf(string username) => users.EnumerateArray().Single(u => u.GetProperty("username").GetString() == username).GetProperty("id").GetGuid();
        var loopId = loop.GetProperty("id").GetGuid();
        await ReadAsync(await manager.PostAsJsonAsync("/api/tasks", new
        {
            datasetId = dataset.GetProperty("id").GetGuid(),
            name = "LV cavity",
            targetStructure = "LVCavity",
            annotationType = "Mask",
            annotatorId = IdOf(people.Annotator),
            reviewerId = IdOf(people.Reviewer),
            loopIds = new[] { loopId },
        }), HttpStatusCode.Created);
        await ReadAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/open", null), HttpStatusCode.OK);
        foreach (var frame in new[] { 0, 3 })
        {
            await ReadAsync(await PutMaskAsync(annotator, loopId, frame, Images.Mask(32, 24)), HttpStatusCode.OK);
        }

        return (manager, annotator, loopId);
    }

    /// <summary>Three new accounts, one per role, with a known password.</summary>
    private async Task<(string Manager, string Annotator, string Reviewer)> PeopleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var scope = factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        var people = ($"manager-{suffix}", $"annotator-{suffix}", $"reviewer-{suffix}");
        await accounts.EnsureUserAsync(people.Item1, "Manager", Role.Manager, Password, CancellationToken.None);
        await accounts.EnsureUserAsync(people.Item2, "Annotator", Role.Annotator, Password, CancellationToken.None);
        await accounts.EnsureUserAsync(people.Item3, "Expert Reviewer", Role.ExpertReviewer, Password, CancellationToken.None);
        return people;
    }

    private async Task<HttpClient> SignInAsync(string username)
    {
        var client = factory.CreateClient();
        var login = await ReadAsync(await client.PostAsJsonAsync("/api/auth/login", new { username, password = Password }), HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> PutMaskAsync(HttpClient client, Guid loopId, int frame, byte[] png)
    {
        var content = new ByteArrayContent(png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return client.PutAsync($"/api/cine-loops/{loopId}/frames/{frame}/mask", content);
    }

    /// <summary>Runs queued jobs, oldest first, as the background worker would, until this one has finished.</summary>
    private async Task<JsonElement> RunJobAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var job = await ReadAsync(await client.GetAsync($"/api/propagation-jobs/{jobId}"), HttpStatusCode.OK);
            if (job.GetProperty("status").GetString() is not ("Queued" or "Running"))
            {
                return job;
            }

            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<PropagationJobRunner>().RunNextJobAsync(CancellationToken.None);
        }

        throw new TimeoutException("The propagation job did not finish.");
    }

    private static MultipartFormDataContent PngSequence(int frames) =>
        Files(Enumerable.Range(1, frames).Select(i => ($"frame_{i}.png", Images.Frame(32, 24, i))).ToArray());

    private static MultipartFormDataContent Files(params (string Name, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, content) in files)
        {
            form.Add(new ByteArrayContent(content), "files", name);
        }

        return form;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
        return string.IsNullOrEmpty(body) ? default : JsonSerializer.Deserialize<JsonElement>(body, Json);
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string? message = null)
    {
        var body = await ReadAsync(response, status);
        Assert.Equal(code, body.GetProperty("code").GetString());
        if (message is not null)
        {
            Assert.Equal(message, body.GetProperty("message").GetString());
        }

        Assert.Equal(JsonValueKind.Object, body.GetProperty("details").ValueKind);
    }
}
