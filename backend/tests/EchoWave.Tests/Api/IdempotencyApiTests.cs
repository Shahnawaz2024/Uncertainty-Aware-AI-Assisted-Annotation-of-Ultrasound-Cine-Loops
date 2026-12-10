using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EchoWave.Api;
using EchoWave.Infrastructure.Persistence;
using EchoWave.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EchoWave.Tests.Api;

/// <summary>Idempotency-Key on job start, submission, approval, export, decisions and returns (LLD 11.2, brief M6).</summary>
[Collection("database")]
public sealed class IdempotencyApiTests : ApiTestBase, IClassFixture<ApiFactory>
{
    public IdempotencyApiTests(ApiFactory factory)
        : base(factory)
    {
        factory.Model.Reset();
    }

    [DbFact]
    public async Task The_same_key_and_request_run_once_and_replay_the_first_response()
    {
        using var s = await PropagatedLoopAsync(10, [0, 5, 9], propagate: false);

        // Job start: the retry gets the same job, not E06.
        var start = $"/api/cine-loops/{s.LoopId}/propagation-jobs";
        var first = await PostAsync(s.Annotator, start, null, "job-1");
        var job = await ReadAsync(first, HttpStatusCode.Accepted);
        var retry = await PostAsync(s.Annotator, start, null, "job-1");
        Assert.Equal(job.GetRawText(), (await ReadAsync(retry, HttpStatusCode.Accepted)).GetRawText());
        Assert.Equal(first.Headers.Location, retry.Headers.Location);
        Assert.False(first.Headers.Contains(IdempotencyMiddleware.ReplayedHeader));
        Assert.Equal("true", retry.Headers.GetValues(IdempotencyMiddleware.ReplayedHeader).Single());
        await AssertErrorAsync(await s.Annotator.PostAsync(start, null), HttpStatusCode.Conflict, "E06"); // without the key it runs, and is refused
        Assert.Equal(1, await CountAsync(db => db.PropagationJobs.CountAsync(j => j.LoopId == s.LoopId)));
        await RunJobAsync(s.Annotator, job.GetProperty("id").GetGuid());

        // Submission: one version 1.
        var submissions = $"/api/cine-loops/{s.LoopId}/submissions";
        var v1 = await ReadAsync(await PostAsync(s.Annotator, submissions, null, "submit-1"), HttpStatusCode.Created);
        Assert.Equal(v1.GetRawText(), (await ReadAsync(await PostAsync(s.Annotator, submissions, null, "submit-1"), HttpStatusCode.Created)).GetRawText());
        Assert.Equal(1, (await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/versions"), HttpStatusCode.OK)).GetArrayLength());

        // Reject (it starts a job) and return the same job.
        var decision = $"/api/cine-loops/{s.LoopId}/frames/3/decision";
        var rejection = await ReadAsync(await PostAsync(s.Annotator, decision, JsonContent.Create(new { decision = "reject" }), "reject-3"), HttpStatusCode.Accepted);
        var again = await ReadAsync(await PostAsync(s.Annotator, decision, JsonContent.Create(new { decision = "reject" }), "reject-3"), HttpStatusCode.Accepted);
        Assert.Equal(rejection.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        await RunJobAsync(s.Annotator, rejection.GetProperty("id").GetGuid());

        // Approval: one version 2.
        await AcceptPendingAsync(s);
        var approval = $"/api/cine-loops/{s.LoopId}/approval";
        var v2 = await ReadAsync(await PostAsync(s.Manager, approval, null, "approve-1"), HttpStatusCode.Created);
        Assert.Equal(v2.GetRawText(), (await ReadAsync(await PostAsync(s.Manager, approval, null, "approve-1"), HttpStatusCode.Created)).GetRawText());
        Assert.Equal(2, (await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/versions"), HttpStatusCode.OK)).GetArrayLength());

        // Export: one package; the same key with another body, or on another endpoint, is refused.
        var body = new { loopIds = new[] { s.LoopId } };
        var export = await ReadAsync(await PostAsync(s.Manager, "/api/export-jobs", JsonContent.Create(body), "export-1"), HttpStatusCode.Created);
        var exportAgain = await ReadAsync(await PostAsync(s.Manager, "/api/export-jobs", JsonContent.Create(body), "export-1"), HttpStatusCode.Created);
        Assert.Equal(export.GetProperty("id").GetGuid(), exportAgain.GetProperty("id").GetGuid());
        var managerId = export.GetProperty("requestedBy").GetProperty("id").GetGuid();
        Assert.Equal(1, await CountAsync(db => db.ExportJobs.CountAsync(j => j.RequestedBy == managerId)));
        const string different = "This Idempotency-Key was used for a different request; use a new key for a new request.";
        await AssertErrorAsync(await PostAsync(s.Manager, "/api/export-jobs", JsonContent.Create(new { taskId = s.TaskId }), "export-1"),
            HttpStatusCode.Conflict, "Validation", different);
        // Keys belong to one user, so "another endpoint" is checked with the Annotator's own submission key.
        await AssertErrorAsync(await PostAsync(s.Annotator, decision, JsonContent.Create(new { decision = "accept" }), "submit-1"),
            HttpStatusCode.Conflict, "Validation", different);
    }

    [DbFact]
    public async Task A_failed_request_keeps_no_key_keys_belong_to_one_user_and_bad_keys_are_refused()
    {
        using var s = await PropagatedLoopAsync(10, [0, 5, 9], propagate: false);
        var submissions = $"/api/cine-loops/{s.LoopId}/submissions";

        // Refused before propagation (E08): nothing is kept, so the same key works once the set is complete.
        await AssertErrorAsync(await PostAsync(s.Annotator, submissions, null, "submit-x"), HttpStatusCode.Conflict, "E08");
        await PropagateAsync(s);
        var submitted = await PostAsync(s.Annotator, submissions, null, "submit-x");
        await ReadAsync(submitted, HttpStatusCode.Created);
        Assert.False(submitted.Headers.Contains(IdempotencyMiddleware.ReplayedHeader));

        // Another user's identical key is a different key: the Manager's approval runs (and is refused, flags are open).
        var approval = await PostAsync(s.Manager, $"/api/cine-loops/{s.LoopId}/approval", null, "submit-x");
        await AssertErrorAsync(approval, HttpStatusCode.Conflict, "E10");
        Assert.False(approval.Headers.Contains(IdempotencyMiddleware.ReplayedHeader));

        const string bad = "An Idempotency-Key has 1 to 200 visible ASCII characters.";
        await AssertErrorAsync(await PostAsync(s.Annotator, submissions, null, new string('k', 201)), HttpStatusCode.BadRequest, "Validation", bad);
        await AssertErrorAsync(await PostAsync(s.Annotator, submissions, null, "has space"), HttpStatusCode.BadRequest, "Validation", bad);
    }

    [DbFact]
    public async Task A_key_in_use_is_refused_abandoned_and_expired_keys_run_again_and_a_retried_form_replays()
    {
        using var s = await SubmittedLoopAsync(10, [0, 5, 9]);
        var tasks = await ReadAsync(await s.Manager.GetAsync("/api/tasks"), HttpStatusCode.OK);
        var annotatorId = tasks.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == s.TaskId).GetProperty("annotatorId").GetGuid();
        var accept = JsonContent.Create(new { decision = "accept" });
        string Decision(int frame) => $"/api/cine-loops/{s.LoopId}/frames/{frame}/decision";

        // Still running (a pending key from moments ago): refused.
        await AddKeyAsync(annotatorId, "busy", DateTimeOffset.UtcNow, complete: false);
        await AssertErrorAsync(await PostAsync(s.Annotator, Decision(1), accept, "busy"), HttpStatusCode.Conflict, "Validation",
            "A request with this Idempotency-Key is still being processed; try again in a moment.");

        // Pending for longer than 2 minutes (the API stopped mid-request), or completed more than 24 hours ago: runs again.
        await AddKeyAsync(annotatorId, "stale", DateTimeOffset.UtcNow.AddMinutes(-3), complete: false);
        await ReadAsync(await PostAsync(s.Annotator, Decision(1), JsonContent.Create(new { decision = "accept" }), "stale"), HttpStatusCode.OK);
        await AddKeyAsync(annotatorId, "old", DateTimeOffset.UtcNow.AddHours(-25), complete: true);
        var fresh = await PostAsync(s.Annotator, Decision(4), JsonContent.Create(new { decision = "accept" }), "old");
        await ReadAsync(fresh, HttpStatusCode.OK);
        Assert.False(fresh.Headers.Contains(IdempotencyMiddleware.ReplayedHeader));
        Assert.Equal(0, await CountAsync(db => db.IdempotencyKeys.CountAsync(k => k.CreatedAt < DateTimeOffset.UtcNow.AddHours(-24))));

        // A correction retried with a new multipart boundary is the same request: one review revision.
        var first = await ReadAsync(await PostAsync(s.Annotator, Decision(2), CorrectionForm(), "fix-2"), HttpStatusCode.OK);
        var retry = await PostAsync(s.Annotator, Decision(2), CorrectionForm(), "fix-2");
        Assert.Equal(first.GetRawText(), (await ReadAsync(retry, HttpStatusCode.OK)).GetRawText());
        Assert.Equal("true", retry.Headers.GetValues(IdempotencyMiddleware.ReplayedHeader).Single());
        var record = await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/frames/2/revisions"), HttpStatusCode.OK);
        Assert.Single(record.GetProperty("revisions").EnumerateArray(), r => r.GetProperty("scope").GetString() == "Review");
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, HttpContent? content, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Add(IdempotencyMiddleware.Header, key);
        return client.SendAsync(request);
    }

    private static MultipartFormDataContent CorrectionForm()
    {
        var mask = new ByteArrayContent(LeftHalfMask());
        mask.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return new MultipartFormDataContent { { new StringContent("correct"), "decision" }, { mask, "mask", "mask.png" } };
    }

    private async Task AddKeyAsync(Guid userId, string key, DateTimeOffset createdAt, bool complete)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.IdempotencyKeys.Add(new IdempotencyRecord(userId, key, "not-this-request", "POST", "/api/elsewhere", createdAt));
        await db.SaveChangesAsync();
        if (complete)
        {
            await db.IdempotencyKeys.Where(k => k.UserId == userId && k.Key == key).ExecuteUpdateAsync(set => set
                .SetProperty(k => k.IsComplete, true)
                .SetProperty(k => k.StatusCode, 200)
                .SetProperty(k => k.Body, JsonSerializer.SerializeToUtf8Bytes(new { stale = true })));
        }
    }

    private async Task<int> CountAsync(Func<AppDbContext, Task<int>> query)
    {
        using var scope = Factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
