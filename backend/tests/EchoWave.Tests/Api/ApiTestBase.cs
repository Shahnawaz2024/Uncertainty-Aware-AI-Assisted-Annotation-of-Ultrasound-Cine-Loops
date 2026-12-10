using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Application.Services;
using EchoWave.Domain;
using EchoWave.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EchoWave.Tests.Api;

/// <summary>Signing in, uploading, propagating and reading replies, shared by the API test classes.</summary>
public abstract class ApiTestBase(ApiFactory factory)
{
    protected const string Password = "test-password-123";
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected ApiFactory Factory { get; } = factory;

    /// <summary>Three new accounts with a known password: a Manager, an Annotator, and a second Annotator (Other) who is on no task.</summary>
    protected async Task<(string Manager, string Annotator, string Other)> PeopleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var scope = Factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        var people = ($"manager-{suffix}", $"annotator-{suffix}", $"other-{suffix}");
        await accounts.EnsureUserAsync(people.Item1, "Manager", Role.Manager, Password, CancellationToken.None);
        await accounts.EnsureUserAsync(people.Item2, "Annotator", Role.Annotator, Password, CancellationToken.None);
        await accounts.EnsureUserAsync(people.Item3, "Other Annotator", Role.Annotator, Password, CancellationToken.None);
        return people;
    }

    protected async Task<HttpClient> SignInAsync(string username)
    {
        var client = Factory.CreateClient();
        var login = await ReadAsync(await client.PostAsJsonAsync("/api/auth/login", new { username, password = Password }), HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }

    protected static Task<HttpResponseMessage> PutMaskAsync(HttpClient client, Guid loopId, int frame, byte[] png)
    {
        var content = new ByteArrayContent(png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return client.PutAsync($"/api/cine-loops/{loopId}/frames/{frame}/mask", content);
    }

    /// <summary>Runs queued jobs, oldest first, as the background worker would, until this one has finished.</summary>
    protected async Task<JsonElement> RunJobAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var job = await ReadAsync(await client.GetAsync($"/api/propagation-jobs/{jobId}"), HttpStatusCode.OK);
            if (job.GetProperty("status").GetString() is not ("Queued" or "Running"))
            {
                return job;
            }

            using var scope = Factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<PropagationJobRunner>().RunNextJobAsync(CancellationToken.None);
        }

        throw new TimeoutException("The propagation job did not finish.");
    }

    protected static MultipartFormDataContent PngSequence(int frames) =>
        Files(Enumerable.Range(1, frames).Select(i => ($"frame_{i}.png", Images.Frame(32, 24, i))).ToArray());

    protected static MultipartFormDataContent Files(params (string Name, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, content) in files)
        {
            form.Add(new ByteArrayContent(content), "files", name);
        }

        return form;
    }

    protected static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
        return string.IsNullOrEmpty(body) ? default : JsonSerializer.Deserialize<JsonElement>(body, Json);
    }

    protected static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string? message = null)
    {
        var body = await ReadAsync(response, status);
        Assert.Equal(code, body.GetProperty("code").GetString());
        if (message is not null)
        {
            Assert.Equal(message, body.GetProperty("message").GetString());
        }

        Assert.Equal(JsonValueKind.Object, body.GetProperty("details").ValueKind);
    }

    // --- Setup -----------------------------------------------------------------------------------------------------

    /// <summary>The task's Annotator draws, propagates, submits and checks the flagged frames; the Manager approves or returns (DECISIONS 37).</summary>
    protected sealed record LoopSetup(HttpClient Manager, HttpClient Annotator, Guid DatasetId, Guid TaskId, Guid LoopId) : IDisposable
    {
        public void Dispose()
        {
            Manager.Dispose();
            Annotator.Dispose();
        }
    }

    /// <summary>An uploaded PNG loop (32 x 24) in an LV-cavity task, opened, anchors drawn, and (unless told not to) propagated once.</summary>
    protected async Task<LoopSetup> PropagatedLoopAsync(int frameCount, int[] anchors, IReadOnlyDictionary<int, double>? uncertainty = null, bool propagate = true)
    {
        foreach (var (frame, value) in uncertainty ?? new Dictionary<int, double>())
        {
            Factory.Model.UncertaintyByFrame[frame] = value;
        }

        var people = await PeopleAsync();
        var manager = await SignInAsync(people.Manager);
        var annotator = await SignInAsync(people.Annotator);
        var dataset = await ReadAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = $"Review {Guid.NewGuid():N}" }), HttpStatusCode.Created);
        var datasetId = dataset.GetProperty("id").GetGuid();
        var loop = await ReadAsync(await manager.PostAsync($"/api/datasets/{datasetId}/cine-loops", PngSequence(frameCount)), HttpStatusCode.Created);
        var loopId = loop.GetProperty("id").GetGuid();
        var users = await ReadAsync(await manager.GetAsync("/api/users"), HttpStatusCode.OK);
        Guid IdOf(string username) => users.EnumerateArray().Single(u => u.GetProperty("username").GetString() == username).GetProperty("id").GetGuid();
        var task = await ReadAsync(await manager.PostAsJsonAsync("/api/tasks", new
        {
            datasetId,
            name = "LV cavity",
            targetStructure = "LVCavity",
            annotationType = "Mask",
            annotatorId = IdOf(people.Annotator),
            loopIds = new[] { loopId },
        }), HttpStatusCode.Created);

        await ReadAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/open", null), HttpStatusCode.OK);
        await ReadAsync(await annotator.PutAsJsonAsync($"/api/cine-loops/{loopId}/anchors", new { anchors }), HttpStatusCode.OK);
        foreach (var anchor in anchors)
        {
            await ReadAsync(await PutMaskAsync(annotator, loopId, anchor, Images.Mask(32, 24)), HttpStatusCode.OK);
        }

        var setup = new LoopSetup(manager, annotator, datasetId, task.GetProperty("id").GetGuid(), loopId);
        if (propagate)
        {
            await PropagateAsync(setup);
        }

        return setup;
    }

    protected async Task<LoopSetup> SubmittedLoopAsync(int frameCount, int[] anchors, IReadOnlyDictionary<int, double>? uncertainty = null)
    {
        var setup = await PropagatedLoopAsync(frameCount, anchors, uncertainty);
        await ReadAsync(await setup.Annotator.PostAsync($"/api/cine-loops/{setup.LoopId}/submissions", null), HttpStatusCode.Created);
        return setup;
    }

    protected async Task PropagateAsync(LoopSetup s)
    {
        var job = await ReadAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/propagation-jobs", null), HttpStatusCode.Accepted);
        Assert.Equal("Succeeded", (await RunJobAsync(s.Annotator, job.GetProperty("id").GetGuid())).GetProperty("status").GetString());
    }

    protected async Task AcceptPendingAsync(LoopSetup s)
    {
        foreach (var frame in Pending(await QueueAsync(s.Annotator, s.LoopId)))
        {
            await ReadAsync(await DecideAsync(s.Annotator, s.LoopId, frame, "accept"), HttpStatusCode.OK);
        }
    }

    /// <summary>An Annotator who is not on the task.</summary>
    protected async Task<HttpClient> OutsiderAsync() => await SignInAsync((await PeopleAsync()).Other);

    // --- Requests and replies --------------------------------------------------------------------------------------

    protected static async Task<JsonElement> QueueAsync(HttpClient client, Guid loopId) =>
        await ReadAsync(await client.GetAsync($"/api/cine-loops/{loopId}/review-queue"), HttpStatusCode.OK);

    protected static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid loopId, int frame, string decision) =>
        client.PostAsJsonAsync($"/api/cine-loops/{loopId}/frames/{frame}/decision", new { decision });

    protected static Task<HttpResponseMessage> CorrectAsync(HttpClient client, Guid loopId, int frame, byte[] png)
    {
        var mask = new ByteArrayContent(png);
        mask.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var form = new MultipartFormDataContent { { new StringContent("correct"), "decision" }, { mask, "mask", "mask.png" } };
        return client.PostAsync($"/api/cine-loops/{loopId}/frames/{frame}/decision", form);
    }


    protected static List<int> Pending(JsonElement queue) => queue.GetProperty("pending").EnumerateArray().Select(f => f.GetProperty("index").GetInt32()).ToList();

    /// <summary>A correction that differs from the fake model's rectangle: the left half of the frame.</summary>
    protected static byte[] LeftHalfMask()
    {
        var pixels = new byte[32 * 24];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = i % 32 < 16 ? (byte)255 : (byte)0;
        }

        return Images.Codec.EncodePng(new GrayImage(32, 24, pixels));
    }
}
