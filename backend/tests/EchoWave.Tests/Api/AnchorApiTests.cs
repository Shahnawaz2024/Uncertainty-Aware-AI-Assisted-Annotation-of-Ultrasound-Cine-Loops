using System.Net;
using System.Net.Http.Json;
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

        // Frames 0 and 19 and at most 4 frames (20%), as the rule gives them; each extra one splits a stretch of more than 25%.
        var proposed = proposal.GetProperty("proposed").EnumerateArray().Select(a => a.GetInt32()).ToList();
        Assert.Equal([0, 4, 8, 19], proposed);
        Assert.Equal(AnchorProposal.Propose(Scores), proposed);
        Assert.Equal(4, proposal.GetProperty("maxAnchors").GetInt32());
        Assert.Equal(proposed, frames.Where(f => f.GetProperty("isProposed").GetBoolean()).Select(f => f.GetProperty("index").GetInt32()));
        var shares = proposal.GetProperty("intervals").EnumerateArray().Select(i => i.GetProperty("share").GetDouble()).ToList();
        Assert.Equal(1.0, shares.Sum(), precision: 9);
        Assert.Equal(0.33 / 1.02, shares[0], precision: 9);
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
    public async Task KF02_the_Annotator_adds_and_removes_anchors_but_not_the_first_or_last()
    {
        using var s = await PropagatedLoopAsync(20, [0, 19], propagate: false);
        var url = $"/api/cine-loops/{s.LoopId}/anchors";

        var added = await ReadAsync(await s.Annotator.PutAsJsonAsync(url, new { anchors = new[] { 0, 10, 19 } }), HttpStatusCode.OK);
        Assert.Equal([0, 10, 19], added.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));
        var removed = await ReadAsync(await s.Annotator.PutAsJsonAsync(url, new { anchors = new[] { 0, 19 } }), HttpStatusCode.OK);
        Assert.Equal([0, 19], removed.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));
        await AssertErrorAsync(await s.Annotator.PutAsJsonAsync(url, new { anchors = new[] { 0, 10 } }), HttpStatusCode.BadRequest, "Validation",
            "The first and last frames (0 and 19) are always anchors and cannot be removed.");
    }
}
