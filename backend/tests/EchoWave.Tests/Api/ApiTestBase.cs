using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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

    /// <summary>Three new accounts, one per role, with a known password.</summary>
    protected async Task<(string Manager, string Annotator, string Reviewer)> PeopleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var scope = Factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        var people = ($"manager-{suffix}", $"annotator-{suffix}", $"reviewer-{suffix}");
        await accounts.EnsureUserAsync(people.Item1, "Manager", Role.Manager, Password, CancellationToken.None);
        await accounts.EnsureUserAsync(people.Item2, "Annotator", Role.Annotator, Password, CancellationToken.None);
        await accounts.EnsureUserAsync(people.Item3, "Expert Reviewer", Role.ExpertReviewer, Password, CancellationToken.None);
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
}
