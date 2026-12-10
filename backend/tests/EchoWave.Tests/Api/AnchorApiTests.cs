using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EchoWave.Domain.Anchors;
using EchoWave.Tests.Infrastructure;

namespace EchoWave.Tests.Api;

/// <summary>Anchor proposal and adjustment (TC-EW-KF01, TC-EW-KF02; brief M7).</summary>
[Collection("database")]
public sealed class AnchorApiTests : ApiTestBase, IClassFixture<ApiFactory>
{
    /// <summary>A 20-frame loop whose change gathers in frames 3–6 and 14–16.</summary>
    private static readonly double[] Scores =
        [0, 0.01, 0.02, 0.15, 0.15, 0.10, 0.05, 0.02, 0.02, 0.02, 0.02, 0.02, 0.02, 0.03, 0.12, 0.12, 0.08, 0.02, 0.03, 0.02];

    /// <summary>The stand-in service reports each frame's motion as 10 x its score (10.2 motion pixels in all).</summary>
    private static readonly double[] Motion = [.. Scores.Select(score => score * 10)];

    /// <summary>What <see cref="AnchorProposal.Propose"/> gives for these scores with the default budget (DECISIONS 38);
    /// checked against echowave_inference.anchors.propose.</summary>
    private static readonly int[] Expected = [2, 6, 15];

    public AnchorApiTests(ApiFactory factory)
        : base(factory)
    {
        factory.Model.Reset();
    }

    [DbFact]
    public async Task KF01_every_frame_gets_a_change_score_and_a_small_set_of_anchors_is_proposed()
    {
        using var s = await PropagatedLoopAsync(20, [0, 19], propagate: false);
        Factory.Model.ChangeScores = Scores;

        var proposal = await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/anchor-proposal"), HttpStatusCode.OK);

        // Every frame has a change score, matching the reference (here, the scores the stand-in service gave).
        var frames = proposal.GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal(Enumerable.Range(0, 20), frames.Select(f => f.GetProperty("index").GetInt32()));
        Assert.Equal(Scores, frames.Select(f => f.GetProperty("score").GetDouble()));
        Assert.Equal((0.5, 0.5), (proposal.GetProperty("motionWeight").GetDouble(), proposal.GetProperty("appearanceWeight").GetDouble()));

        // The fewest anchors that leave no frame more than the motion budget from the anchor it is filled in from, placed
        // optimally (DECISIONS 38). The first and last frames are not anchors.
        var proposed = proposal.GetProperty("proposed").EnumerateArray().Select(a => a.GetInt32()).ToList();
        Assert.Equal(Expected, proposed);
        Assert.Equal(AnchorProposal.Propose(Scores, Motion), proposed);
        Assert.Equal(4, proposal.GetProperty("maxAnchors").GetInt32());
        Assert.Equal(proposed, frames.Where(f => f.GetProperty("isProposed").GetBoolean()).Select(f => f.GetProperty("index").GetInt32()));
        var shares = proposal.GetProperty("intervals").EnumerateArray().Select(i => i.GetProperty("share").GetDouble()).ToList();
        Assert.Equal(proposed.Count + 1, shares.Count); // one-sided before the first and after the last anchor
        Assert.Equal(1.0, shares.Sum(), precision: 9);
        Assert.Equal(Scores.Skip(1).Take(proposed[0]).Sum() / Scores.Sum(), shares[0], precision: 9);
        Assert.Equal([0, 19], proposal.GetProperty("saved").EnumerateArray().Select(a => a.GetInt32()));

        // Nothing is saved, the Manager may look, someone outside the task may not, and without the service it is E07.
        Assert.Equal([0, 19], (await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}"), HttpStatusCode.OK))
            .GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));
        await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/anchor-proposal"), HttpStatusCode.OK);
        using var outsider = await OutsiderAsync();
        await AssertErrorAsync(await outsider.GetAsync($"/api/cine-loops/{s.LoopId}/anchor-proposal"), HttpStatusCode.Forbidden, "E02");
        Factory.Model.Ready = false;
        await AssertErrorAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/anchor-proposal"), HttpStatusCode.ServiceUnavailable, "E07",
            "Propagation service not available.");
    }

    [DbFact]
    public async Task KF02_the_Annotator_adds_and_removes_any_anchor_but_keeps_at_least_two()
    {
        using var s = await PropagatedLoopAsync(20, [0, 19], propagate: false);
        var url = $"/api/cine-loops/{s.LoopId}/anchors";

        var added = await ReadAsync(await s.Annotator.PutAsJsonAsync(url, new { anchors = new[] { 0, 10, 19 } }), HttpStatusCode.OK);
        Assert.Equal([0, 10, 19], added.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));
        var moved = await ReadAsync(await s.Annotator.PutAsJsonAsync(url, new { anchors = new[] { 13, 4 } }), HttpStatusCode.OK);
        Assert.Equal([4, 13], moved.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));
        await AssertErrorAsync(await s.Annotator.PutAsJsonAsync(url, new { anchors = new[] { 10 } }), HttpStatusCode.BadRequest, "Validation",
            "A cine loop needs at least 2 anchors.");
    }

    [DbFact]
    public async Task Opening_a_loop_saves_the_proposed_anchors_or_evenly_spaced_ones_without_the_service()
    {
        using var s = await PropagatedLoopAsync(20, [0, 19], propagate: false); // signs in the people and makes a task
        Factory.Model.ChangeScores = Scores;
        var proposed = await NewOpenedLoopAnchorsAsync(s);
        Assert.Equal(Expected, proposed);

        Factory.Model.ChangeScores = null;
        Factory.Model.Ready = false;
        try
        {
            Assert.Equal(AnchorProposal.Even(20), await NewOpenedLoopAnchorsAsync(s)); // [5, 15]
        }
        finally
        {
            Factory.Model.Ready = true;
        }
    }

    [DbFact]
    public async Task Anchors_inside_the_loop_fill_in_the_first_and_last_frames_from_one_side()
    {
        Factory.Model.AgreementByFrame[2] = 0.60; // one low frame in each kind of stretch
        Factory.Model.AgreementByFrame[8] = 0.60;
        using var s = await PropagatedLoopAsync(20, [4, 13], propagate: false);
        var started = await ReadAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/propagation-jobs", null), HttpStatusCode.Accepted);
        var job = await RunJobAsync(s.Annotator, started.GetProperty("id").GetGuid());
        Assert.Equal("Succeeded", job.GetProperty("status").GetString());
        var intervals = job.GetProperty("intervals").EnumerateArray()
            .Select(i => (i.GetProperty("start").GetInt32(), i.GetProperty("end").GetInt32(), i.GetProperty("trustedStart").GetBoolean(), i.GetProperty("trustedEnd").GetBoolean(), i.GetProperty("framesDone").GetInt32()))
            .ToList();
        Assert.Equal([(0, 4, false, true, 4), (4, 13, true, true, 8), (13, 19, true, false, 6)], intervals);
        Assert.Equal(18, job.GetProperty("framesTotal").GetInt32());

        var requests = Factory.Model.Requests.OrderBy(r => r.Start).ToList();
        Assert.Equal([[4], [4, 13], [13]], requests.Select(r => r.Trusted.Select(t => t.FrameIndex).ToArray()));

        var frames = (await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/frames"), HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.All(frames, f => Assert.True(f.GetProperty("mask").ValueKind == System.Text.Json.JsonValueKind.Object, $"frame {f.GetProperty("index")} has a mask"));
        bool Flagged(int index) => frames[index].GetProperty("result").GetProperty("isFlagged").GetBoolean();
        Assert.True(Flagged(2));
        Assert.Equal([false, false, true, false], new[] { 0, 1, 2, 3 }.Select(Flagged)); // one-sided: each frame keeps its own flag
        Assert.All(Enumerable.Range(5, 8), index => Assert.True(Flagged(index))); // between anchors: the whole stretch (DECISIONS 34)
    }

    [DbFact]
    public async Task A_propagated_frame_that_becomes_an_anchor_loses_its_old_score()
    {
        Factory.Model.AgreementByFrame[19] = 0.60; // flagged at first
        using var s = await PropagatedLoopAsync(20, [4, 13]);
        var url = $"/api/cine-loops/{s.LoopId}";
        JsonElement Frame(JsonElement frames, int index) => frames.EnumerateArray().Single(f => f.GetProperty("index").GetInt32() == index);

        var before = await ReadAsync(await s.Annotator.GetAsync($"{url}/frames"), HttpStatusCode.OK);
        Assert.True(Frame(before, 19).GetProperty("result").GetProperty("isFlagged").GetBoolean());

        await ReadAsync(await s.Annotator.PutAsJsonAsync($"{url}/anchors", new { anchors = new[] { 4, 13, 19 } }), HttpStatusCode.OK);
        var after = await ReadAsync(await s.Annotator.GetAsync($"{url}/frames"), HttpStatusCode.OK);
        Assert.True(Frame(after, 19).GetProperty("isAnchor").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Frame(after, 19).GetProperty("result").ValueKind); // not counted as flagged any more
    }

    /// <summary>A new 20-frame loop in a new dataset and task, opened by the Annotator; its saved anchors.</summary>
    private async Task<int[]> NewOpenedLoopAnchorsAsync(LoopSetup s)
    {
        var people = await PeopleAsync();
        var datasetId = (await ReadAsync(await s.Manager.PostAsJsonAsync("/api/datasets", new { name = $"Proposal {Guid.NewGuid():N}" }), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        var loop = await ReadAsync(await s.Manager.PostAsync($"/api/datasets/{datasetId}/cine-loops", PngSequence(20)), HttpStatusCode.Created);
        var loopId = loop.GetProperty("id").GetGuid();
        var users = await ReadAsync(await s.Manager.GetAsync("/api/users"), HttpStatusCode.OK);
        Guid IdOf(string username) => users.EnumerateArray().Single(u => u.GetProperty("username").GetString() == username).GetProperty("id").GetGuid();
        await ReadAsync(await s.Manager.PostAsJsonAsync("/api/tasks", new
        {
            datasetId,
            name = "Proposal",
            targetStructure = "LVCavity",
            annotationType = "Mask",
            annotatorId = IdOf(people.Annotator),
            loopIds = new[] { loopId },
        }), HttpStatusCode.Created);
        using var annotator = await SignInAsync(people.Annotator);
        var opened = await ReadAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/open", null), HttpStatusCode.OK);
        return opened.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()).ToArray();
    }
}
