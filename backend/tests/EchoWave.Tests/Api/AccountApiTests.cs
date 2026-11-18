using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using EchoWave.Infrastructure.Persistence;
using EchoWave.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EchoWave.Tests.Api;

/// <summary>Account management by the Manager (FR-UT-01, TC-EW-UT01).</summary>
[Collection("database")]
public sealed class AccountApiTests(ApiFactory factory) : ApiTestBase(factory), IClassFixture<ApiFactory>
{
    [DbFact]
    public async Task UT01_the_Manager_creates_edits_suspends_and_reactivates_an_account()
    {
        using var manager = await SignInAsync((await PeopleAsync()).Manager);
        var username = $"ut01-{Guid.NewGuid():N}"[..20];

        // Step 2: create an Annotator account.
        var response = await manager.PostAsJsonAsync("/api/users",
            new { username = username.ToUpperInvariant(), displayName = "New Annotator", role = "Annotator", password = "first-password-1" });
        var user = await ReadAsync(response, HttpStatusCode.Created);
        var id = user.GetProperty("id").GetGuid();
        Assert.Equal(($"/api/users/{id}", username, "Annotator", false), (response.Headers.Location!.ToString(),
            user.GetProperty("username").GetString(), user.GetProperty("role").GetString(), user.GetProperty("isSuspended").GetBoolean()));
        using var asAnnotator = await SignInAsAsync(username, "first-password-1");
        await ReadAsync(await asAnnotator.GetAsync("/api/tasks"), HttpStatusCode.OK);

        // Step 3: change its role to Expert Reviewer; a token with the old role stops working.
        var edited = await ReadAsync(await manager.PatchAsJsonAsync($"/api/users/{id}", new { role = "ExpertReviewer", displayName = "Dr Kim" }), HttpStatusCode.OK);
        Assert.Equal(("ExpertReviewer", "Dr Kim"), (edited.GetProperty("role").GetString(), edited.GetProperty("displayName").GetString()));
        Assert.Equal("ExpertReviewer", (await ReadAsync(await manager.GetAsync($"/api/users/{id}"), HttpStatusCode.OK)).GetProperty("role").GetString());
        await AssertErrorAsync(await asAnnotator.GetAsync("/api/tasks"), HttpStatusCode.Unauthorized, "E01", "Your role has changed. Sign in again.");
        using var asReviewer = await SignInAsAsync(username, "first-password-1");
        await ReadAsync(await asReviewer.GetAsync("/api/tasks"), HttpStatusCode.OK);

        // Step 4: suspend it; it cannot sign in, and its token is refused.
        var suspended = await ReadAsync(await manager.PostAsync($"/api/users/{id}/suspend", null), HttpStatusCode.OK);
        Assert.True(suspended.GetProperty("user").GetProperty("isSuspended").GetBoolean());
        Assert.Equal(0, suspended.GetProperty("unfinishedTasks").GetArrayLength());
        await AssertErrorAsync(await Factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username, password = "first-password-1" }),
            HttpStatusCode.Unauthorized, "E01", "Username or password is incorrect.");
        await AssertErrorAsync(await asReviewer.GetAsync("/api/tasks"), HttpStatusCode.Unauthorized, "E01", "Your account is not active. Sign in again.");

        // Reactivated, it signs in again; a reset password replaces the old one.
        Assert.False((await ReadAsync(await manager.PostAsync($"/api/users/{id}/reactivate", null), HttpStatusCode.OK)).GetProperty("isSuspended").GetBoolean());
        (await SignInAsAsync(username, "first-password-1")).Dispose();
        Assert.Equal(HttpStatusCode.NoContent, (await manager.PutAsJsonAsync($"/api/users/{id}/password", new { password = "second-password-2" })).StatusCode);
        await AssertErrorAsync(await Factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username, password = "first-password-1" }),
            HttpStatusCode.Unauthorized, "E01");
        (await SignInAsAsync(username, "second-password-2")).Dispose();

        // Every change left an audit row.
        using var scope = Factory.Services.CreateScope();
        var actions = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLog
            .Where(a => a.EntityId == id).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync();
        Assert.Equal(["UserCreated", "UserEdited", "UserSuspended", "UserReactivated", "PasswordReset"], actions);
    }

    [DbFact]
    public async Task Account_changes_that_break_a_rule_are_refused()
    {
        var people = await PeopleAsync();
        using var manager = await SignInAsync(people.Manager);
        using var annotator = await SignInAsync(people.Annotator);
        var users = await ReadAsync(await manager.GetAsync("/api/users"), HttpStatusCode.OK);
        Guid IdOf(string username) => users.EnumerateArray().Single(u => u.GetProperty("username").GetString() == username).GetProperty("id").GetGuid();

        await AssertErrorAsync(await manager.PostAsJsonAsync("/api/users", new { username = people.Annotator, displayName = "Again", role = "Annotator", password = "a-long-password" }),
            HttpStatusCode.Conflict, "Validation", $"An account named \"{people.Annotator}\" already exists.");
        await AssertErrorAsync(await manager.PostAsJsonAsync("/api/users", new { username = "short-pass", displayName = "X", role = "Annotator", password = "123" }),
            HttpStatusCode.BadRequest, "Validation", "A password needs 10 to 128 characters.");
        await AssertErrorAsync(await manager.PostAsJsonAsync("/api/users", new { username = "no spaces", displayName = "X", role = "Annotator", password = "a-long-password" }),
            HttpStatusCode.BadRequest, "Validation", "A username has 3 to 64 letters, digits, dots, dashes or underscores.");
        await AssertErrorAsync(await annotator.PostAsJsonAsync("/api/users", new { username = "sneaky", displayName = "X", role = "Manager", password = "a-long-password" }),
            HttpStatusCode.Forbidden, "E02");
        await AssertErrorAsync(await manager.PostAsync($"/api/users/{IdOf(people.Manager)}/suspend", null), HttpStatusCode.Conflict, "E02",
            "You cannot suspend your own account.");
        await AssertErrorAsync(await manager.GetAsync($"/api/users/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "NotFound");

        // An Annotator with an unfinished task keeps the role; suspending them lists the task.
        var dataset = await ReadAsync(await manager.PostAsJsonAsync("/api/datasets", new { name = $"Accounts {Guid.NewGuid():N}" }), HttpStatusCode.Created);
        var datasetId = dataset.GetProperty("id").GetGuid();
        var loop = await ReadAsync(await manager.PostAsync($"/api/datasets/{datasetId}/cine-loops", PngSequence(3)), HttpStatusCode.Created);
        var task = await ReadAsync(await manager.PostAsJsonAsync("/api/tasks", new
        {
            datasetId,
            name = "Accounts task",
            targetStructure = "LVCavity",
            annotationType = "Mask",
            annotatorId = IdOf(people.Annotator),
            reviewerId = IdOf(people.Reviewer),
            loopIds = new[] { loop.GetProperty("id").GetGuid() },
        }), HttpStatusCode.Created);
        await AssertErrorAsync(await manager.PatchAsJsonAsync($"/api/users/{IdOf(people.Annotator)}", new { role = "ExpertReviewer" }), HttpStatusCode.Conflict, "E02",
            "Annotator is the Annotator of 1 unfinished task; finish or reassign them before changing the role.");
        var renamed = await ReadAsync(await manager.PatchAsJsonAsync($"/api/users/{IdOf(people.Annotator)}", new { displayName = "Annotator Two" }), HttpStatusCode.OK);
        Assert.Equal(("Annotator Two", "Annotator"), (renamed.GetProperty("displayName").GetString(), renamed.GetProperty("role").GetString()));
        var suspended = await ReadAsync(await manager.PostAsync($"/api/users/{IdOf(people.Annotator)}/suspend", null), HttpStatusCode.OK);
        var listed = suspended.GetProperty("unfinishedTasks").EnumerateArray().Single();
        Assert.Equal((task.GetProperty("id").GetGuid(), "Pending"), (listed.GetProperty("id").GetGuid(), listed.GetProperty("status").GetString()));
        await AssertErrorAsync(await annotator.GetAsync("/api/tasks"), HttpStatusCode.Unauthorized, "E01");
    }

    private async Task<HttpClient> SignInAsAsync(string username, string password)
    {
        var client = Factory.CreateClient();
        var login = await ReadAsync(await client.PostAsJsonAsync("/api/auth/login", new { username, password }), HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }
}
