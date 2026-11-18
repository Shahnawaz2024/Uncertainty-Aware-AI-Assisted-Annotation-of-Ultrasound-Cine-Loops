using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EchoWave.Application;
using EchoWave.Application.Abstractions;
using EchoWave.Tests.Infrastructure;

namespace EchoWave.Tests.Api;

/// <summary>
/// Submission, review, return, approval, versions and export through the API (brief M5), one test per test case:
/// TC-EW-RC01 to RC04 and TC-EW-SH01 to SH05, with the version history of TC-EW-NF04.
/// </summary>
[Collection("database")]
public sealed class ReviewApiTests : ApiTestBase, IClassFixture<ApiFactory>
{
    /// <summary>TC-EW-RC01's loop: 10 frames, anchors 0 and 9, five flagged frames with different scores (R = 1 − U).</summary>
    private static readonly Dictionary<int, double> Rc01Uncertainty = new()
    {
        [1] = 0.10, [2] = 0.45, [3] = 0.25, [4] = 0.35, [5] = 0.05, [6] = 0.30, [7] = 0.40, [8] = 0.15,
    };

    public ReviewApiTests(ApiFactory factory)
        : base(factory)
    {
        factory.Model.Reset();
    }

    [DbFact]
    public async Task RC01_flagged_frames_are_listed_lowest_score_first_with_progress()
    {
        using var s = await SubmittedLoopAsync(10, [0, 9], Rc01Uncertainty);

        var queue = await QueueAsync(s.Reviewer, s.LoopId);
        Assert.Equal((1, 0, 5), (queue.GetProperty("version").GetInt32(), queue.GetProperty("reviewed").GetInt32(), queue.GetProperty("toReview").GetInt32()));
        Assert.Equal([2, 7, 4, 6, 3], Pending(queue));
        var scores = queue.GetProperty("pending").EnumerateArray().Select(f => f.GetProperty("score").GetDouble()).ToList();
        Assert.Equal(scores.Order(), scores);
        Assert.False(Frame(queue, 1).GetProperty("isFlagged").GetBoolean());
        Assert.Equal(10, queue.GetProperty("frames").GetArrayLength());

        await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, 2, "accept"), HttpStatusCode.OK);
        var corrected = await ReadAsync(await CorrectAsync(s.Reviewer, s.LoopId, 7, LeftHalfMask()), HttpStatusCode.OK);
        Assert.Equal((2, 5), (corrected.GetProperty("reviewed").GetInt32(), corrected.GetProperty("toReview").GetInt32()));

        queue = await QueueAsync(s.Manager, s.LoopId); // the Manager may look too
        Assert.Equal("2 of 5", $"{queue.GetProperty("reviewed").GetInt32()} of {queue.GetProperty("toReview").GetInt32()}");
        Assert.Equal([4, 6, 3], Pending(queue));
    }

    [DbFact]
    public async Task RC02_accepted_and_corrected_frames_are_trusted_review_revisions_and_v1_does_not_change()
    {
        using var s = await SubmittedLoopAsync(10, [0, 9], Rc01Uncertainty);
        var v1 = await TextAsync(s.Reviewer, $"/api/cine-loops/{s.LoopId}/versions/1");

        var accepted = await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, 2, "accept"), HttpStatusCode.OK);
        Assert.Equal(("Accepted", true, "Expert Reviewer"), (accepted.GetProperty("decision").GetString(), accepted.GetProperty("isTrusted").GetBoolean(),
            accepted.GetProperty("decidedBy").GetProperty("displayName").GetString()));
        Assert.True(accepted.GetProperty("decidedAt").GetDateTimeOffset() > DateTimeOffset.UnixEpoch);

        var corrected = await ReadAsync(await CorrectAsync(s.Reviewer, s.LoopId, 7, LeftHalfMask()), HttpStatusCode.OK);
        Assert.Equal(("Corrected", 1), (corrected.GetProperty("decision").GetString(), corrected.GetProperty("revisionNo").GetInt32()));

        // A frame that was not flagged can be corrected too, here through PUT .../mask (LLD 10.3: Annotator, Reviewer).
        var saved = await ReadAsync(await PutMaskAsync(s.Reviewer, s.LoopId, 1, LeftHalfMask()), HttpStatusCode.OK);
        Assert.Equal((1, 1), (saved.GetProperty("frameIndex").GetInt32(), saved.GetProperty("revisionNo").GetInt32()));

        var queue = await QueueAsync(s.Reviewer, s.LoopId);
        foreach (var index in new[] { 1, 7 })
        {
            var frame = Frame(queue, index);
            Assert.Equal(("ExpertCorrected", "Review", "Corrected", true), (frame.GetProperty("origin").GetString(), frame.GetProperty("scope").GetString(),
                frame.GetProperty("decision").GetString(), frame.GetProperty("isTrusted").GetBoolean()));
        }

        Assert.Equal(("Propagated", "Working", "Accepted"), (Frame(queue, 2).GetProperty("origin").GetString(), Frame(queue, 2).GetProperty("scope").GetString(),
            Frame(queue, 2).GetProperty("decision").GetString()));
        Assert.Equal((3, 6), (queue.GetProperty("reviewed").GetInt32(), queue.GetProperty("toReview").GetInt32()));

        // The submitted version is unchanged; the loop's current mask is the correction.
        Assert.Equal(v1, await TextAsync(s.Reviewer, $"/api/cine-loops/{s.LoopId}/versions/1"));
        Assert.Equal(Pixels(Images.Mask(32, 24)), Pixels(await BytesAsync(s.Reviewer, $"/api/cine-loops/{s.LoopId}/versions/1/frames/7/mask")));
        Assert.Equal(Pixels(LeftHalfMask()), Pixels(await BytesAsync(s.Annotator, $"/api/cine-loops/{s.LoopId}/frames/7/mask")));

        // Refused: the wrong role, an anchor, a correction without its mask, an unknown decision, an empty mask, no such frame.
        await AssertErrorAsync(await DecideAsync(s.Annotator, s.LoopId, 3, "accept"), HttpStatusCode.Forbidden, "E02");
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 0, "accept"), HttpStatusCode.Conflict, "E02",
            "Frame 0 is an anchor drawn by the Annotator; return the set to have it changed.");
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 3, "correct"), HttpStatusCode.BadRequest, "Validation",
            "A correction needs its mask: send multipart/form-data with decision=correct and the PNG in the field mask.");
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 3, "maybe"), HttpStatusCode.BadRequest, "Validation", "The decision is accept, correct or reject.");
        await AssertErrorAsync(await CorrectAsync(s.Reviewer, s.LoopId, 3, Images.Mask(32, 24, empty: true)), HttpStatusCode.BadRequest, "E04");
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 42, "accept"), HttpStatusCode.NotFound, "NotFound");
    }

    [DbFact]
    public async Task RC03_rejecting_frame_8_re_propagates_only_frames_5_to_13_between_the_nearest_trusted_frames()
    {
        using var s = await SubmittedLoopAsync(20, [0, 19]);
        var v1 = await TextAsync(s.Reviewer, $"/api/cine-loops/{s.LoopId}/versions/1");
        await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, 14, "accept"), HttpStatusCode.OK);
        await ReadAsync(await CorrectAsync(s.Reviewer, s.LoopId, 4, LeftHalfMask()), HttpStatusCode.OK);
        var before = await QueueAsync(s.Reviewer, s.LoopId);

        // The second run scores frames 5-13 higher, except frame 9.
        foreach (var index in Enumerable.Range(5, 9))
        {
            Factory.Model.UncertaintyByFrame[index] = index == 9 ? 0.40 : 0.05;
        }

        var response = await DecideAsync(s.Reviewer, s.LoopId, 8, "reject");
        var job = await ReadAsync(response, HttpStatusCode.Accepted);
        var jobId = job.GetProperty("id").GetGuid();
        Assert.Equal($"/api/propagation-jobs/{jobId}", response.Headers.Location!.ToString());
        Assert.Equal(("Repropagation", 4, 14), (job.GetProperty("purpose").GetString(),
            job.GetProperty("intervals")[0].GetProperty("start").GetInt32(), job.GetProperty("intervals")[0].GetProperty("end").GetInt32()));

        // While it runs: no second job, no decisions inside the interval; frames outside it can still be decided (LLD 8.4).
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 10, "reject"), HttpStatusCode.Conflict, "E06", "A propagation job is already running.");
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 6, "accept"), HttpStatusCode.Conflict, "E02",
            "Frames 5–13 are being re-propagated; decide them when the job ends.");
        await AssertErrorAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Conflict, "E10",
            "A propagation job is already running.");
        await AssertErrorAsync(await s.Reviewer.PostAsJsonAsync($"/api/cine-loops/{s.LoopId}/returns", new { reason = "The anchor at frame 0 is wrong." }),
            HttpStatusCode.Conflict, "E02");
        Assert.Equal(jobId, (await QueueAsync(s.Reviewer, s.LoopId)).GetProperty("activeJob").GetProperty("id").GetGuid());
        await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, 2, "accept"), HttpStatusCode.OK);

        Assert.Equal("Succeeded", (await RunJobAsync(s.Reviewer, jobId)).GetProperty("status").GetString());
        var request = Factory.Model.Requests[^1];
        Assert.Equal((4, 14), (request.Start, request.End));
        Assert.Equal([4, 14], request.Trusted.Select(t => t.FrameIndex));
        Assert.EndsWith("/masks/4/v1/r0001.png", request.Trusted[0].Path, StringComparison.Ordinal); // the correction is the trusted mask

        var after = await QueueAsync(s.Reviewer, s.LoopId);
        foreach (var index in Enumerable.Range(0, 20))
        {
            var frame = Frame(after, index);
            if (index is >= 5 and <= 13)
            {
                Assert.Equal(("Propagated", "Review", index == 9 ? 0.60 : 0.95, index == 9),
                    (frame.GetProperty("origin").GetString(), frame.GetProperty("scope").GetString(),
                        Math.Round(frame.GetProperty("score").GetDouble(), 6), frame.GetProperty("isFlagged").GetBoolean()));
            }
            else if (index != 2)
            {
                Assert.Equal(Frame(before, index).GetRawText(), frame.GetRawText()); // trusted frames and everything outside keep their state
            }
        }

        Assert.Equal("Repropagated", Frame(after, 8).GetProperty("decision").GetString());
        Assert.Equal([9, 1, 3, 15, 16, 17, 18, 8], Pending(after));
        Assert.Equal((3, 11), (after.GetProperty("reviewed").GetInt32(), after.GetProperty("toReview").GetInt32()));
        Assert.Equal(v1, await TextAsync(s.Reviewer, $"/api/cine-loops/{s.LoopId}/versions/1"));

        var history = await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/history"), HttpStatusCode.OK);
        var rows = history.EnumerateArray().ToList();
        var rejected = rows.Single(r => r.GetProperty("action").GetString() == "FrameRejected");
        Assert.Equal("Expert Reviewer", rejected.GetProperty("user").GetProperty("displayName").GetString());
        var finished = rows.Single(r => r.GetProperty("action").GetString() == "RepropagationFinished");
        Assert.Equal((JsonValueKind.Null, "Succeeded"), (finished.GetProperty("user").ValueKind, finished.GetProperty("details").GetProperty("status").GetString()));
        Assert.Superset(new HashSet<string> { "FrameAccepted", "FrameCorrected", "FrameRejected", "RepropagationStarted" },
            rows.Select(r => r.GetProperty("action").GetString()!).ToHashSet());

        // With the service stopped, the rejection is refused and frames 5-13 keep their masks.
        Factory.Model.Ready = false;
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 9, "reject"), HttpStatusCode.ServiceUnavailable, "E07", "Propagation service not available.");
        Factory.Model.Ready = true;
        Assert.Equal(after.GetProperty("frames").GetRawText(), (await QueueAsync(s.Reviewer, s.LoopId)).GetProperty("frames").GetRawText());

        // A run that fails part-way changes nothing either: no masks, no scores, no decisions.
        Factory.Model.FailOnCall = Factory.Model.Requests.Count + 1;
        var failedJob = await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, 9, "reject"), HttpStatusCode.Accepted);
        var failed = await RunJobAsync(s.Reviewer, failedJob.GetProperty("id").GetGuid());
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Contains("Propagation service not available.", failed.GetProperty("intervals")[0].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(after.GetProperty("frames").GetRawText(), (await QueueAsync(s.Reviewer, s.LoopId)).GetProperty("frames").GetRawText());
    }

    [DbFact]
    public async Task RC04_SH02_out_of_date_intervals_block_submission_and_an_undecided_flag_blocks_approval()
    {
        using var s = await PropagatedLoopAsync(10, [0, 5, 9]);

        // SH02 step 1: editing an anchor after propagation puts both of its intervals out of date.
        await ReadAsync(await PutMaskAsync(s.Annotator, s.LoopId, 5, Images.Mask(32, 24)), HttpStatusCode.OK);
        var completeness = await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/completeness"), HttpStatusCode.OK);
        Assert.False(completeness.GetProperty("canSubmit").GetBoolean());
        var checks = completeness.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("check").GetString()!);
        Assert.Equal(["EveryFrameHasMask", "AnchorsAnnotated", "NothingOutOfDate", "NoActiveJob", "FlagsDecided"], checks.Keys);
        Assert.Equal("Failed", checks["NothingOutOfDate"].GetProperty("status").GetString());
        Assert.Equal([1, 2, 3, 4, 6, 7, 8], checks["NothingOutOfDate"].GetProperty("frames").EnumerateArray().Select(f => f.GetInt32()));
        Assert.Equal("NotApplicable", checks["FlagsDecided"].GetProperty("status").GetString());
        await AssertErrorAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/submissions", null), HttpStatusCode.Conflict, "E08",
            "Run propagation again for frames 0–5 and 5–9.");

        await PropagateAsync(s);
        await ReadAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/submissions", null), HttpStatusCode.Created);

        // SH02 step 3 and RC04: approval needs a decision on every flagged frame.
        await AssertErrorAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Conflict, "E10",
            "7 flagged frames have no decision.");
        var pending = Pending(await QueueAsync(s.Reviewer, s.LoopId));
        foreach (var frame in pending.SkipLast(1))
        {
            await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, frame, "accept"), HttpStatusCode.OK);
        }

        completeness = await ReadAsync(await s.Reviewer.GetAsync($"/api/cine-loops/{s.LoopId}/completeness"), HttpStatusCode.OK);
        var decided = completeness.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("check").GetString() == "FlagsDecided");
        Assert.Equal((false, "1 flagged frame has no decision.", pending[^1]), (completeness.GetProperty("canApprove").GetBoolean(),
            decided.GetProperty("message").GetString(), decided.GetProperty("frames")[0].GetInt32()));
        var refused = await ReadAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Conflict);
        Assert.Equal(("E10", "1 flagged frame has no decision.", "FlagsDecided"), (refused.GetProperty("code").GetString(),
            refused.GetProperty("message").GetString(), refused.GetProperty("details").GetProperty("failed")[0].GetProperty("check").GetString()));
        Assert.Equal("UnderReview", (await ReadAsync(await s.Reviewer.GetAsync($"/api/cine-loops/{s.LoopId}"), HttpStatusCode.OK)).GetProperty("status").GetString());

        await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, pending[^1], "accept"), HttpStatusCode.OK);
        Assert.True((await ReadAsync(await s.Reviewer.GetAsync($"/api/cine-loops/{s.LoopId}/completeness"), HttpStatusCode.OK)).GetProperty("canApprove").GetBoolean());
        await ReadAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Created);
    }

    [DbFact]
    public async Task SH01_SH05_NF04_submit_return_resubmit_and_approve_write_versions_1_2_and_3()
    {
        using var s = await PropagatedLoopAsync(10, [0, 5, 9]);

        // SH01 step 1: version 1 with the Annotator's name; the loop is Under review.
        var submitted = await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/submissions", null);
        var v1 = await ReadAsync(submitted, HttpStatusCode.Created);
        Assert.Equal($"/api/cine-loops/{s.LoopId}/versions/1", submitted.Headers.Location!.ToString());
        Assert.Equal((1, "Submitted", "Annotator", 10), (v1.GetProperty("number").GetInt32(), v1.GetProperty("kind").GetString(),
            v1.GetProperty("createdBy").GetProperty("displayName").GetString(), v1.GetProperty("frameCount").GetInt32()));
        Assert.Equal(("UnderReview", 1), await StatusAsync(s));
        var v1Manifest = await TextAsync(s.Annotator, $"/api/cine-loops/{s.LoopId}/versions/1");
        var v1Frame3 = await BytesAsync(s.Annotator, $"/api/cine-loops/{s.LoopId}/versions/1/frames/3/mask");

        // SH01 step 2 and NF04: no edits while Under review.
        await AssertErrorAsync(await PutMaskAsync(s.Annotator, s.LoopId, 2, Images.Mask(32, 24)), HttpStatusCode.Conflict, "E09", "This cine loop is read-only.");
        await AssertErrorAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/propagation-jobs", null), HttpStatusCode.Conflict, "E09");
        await AssertErrorAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/submissions", null), HttpStatusCode.Conflict, "E09");

        // The reviewer corrects frame 3 and returns the set with a reason (10 to 1000 characters).
        await ReadAsync(await CorrectAsync(s.Reviewer, s.LoopId, 3, LeftHalfMask()), HttpStatusCode.OK);
        await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, 1, "accept"), HttpStatusCode.OK);
        await AssertErrorAsync(await s.Reviewer.PostAsJsonAsync($"/api/cine-loops/{s.LoopId}/returns", new { reason = "short" }), HttpStatusCode.BadRequest,
            "Validation", "A return reason needs 10 to 1000 characters; this one has 5.");
        const string reason = "Frame 5 cuts off the apex; please redraw it.";
        var returned = await ReadAsync(await s.Reviewer.PostAsJsonAsync($"/api/cine-loops/{s.LoopId}/returns", new { reason }), HttpStatusCode.Created);
        Assert.Equal((1, reason), (returned.GetProperty("version").GetInt32(), returned.GetProperty("reason").GetString()));
        Assert.Equal([3], returned.GetProperty("correctedFramesCopied").EnumerateArray().Select(f => f.GetInt32()));
        Assert.Equal(("ReturnedForCorrection", 1), await StatusAsync(s));
        var returns = await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/returns"), HttpStatusCode.OK);
        Assert.Equal(reason, returns[0].GetProperty("reason").GetString());
        await AssertErrorAsync(await s.Reviewer.GetAsync($"/api/cine-loops/{s.LoopId}/review-queue"), HttpStatusCode.Conflict, "E02");

        // SH01 step 3: reopened, the correction is in the working set as a trusted anchor; its intervals need propagation.
        var reopened = await ReadAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/open", null), HttpStatusCode.OK);
        Assert.Equal("InProgress", reopened.GetProperty("status").GetString());
        Assert.Equal([0, 3, 5, 9], reopened.GetProperty("anchors").EnumerateArray().Select(a => a.GetInt32()));
        var frames = (await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/frames"), HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.Equal(("ExpertCorrected", true), (frames[3].GetProperty("mask").GetProperty("origin").GetString(), frames[3].GetProperty("isAnchor").GetBoolean()));
        Assert.True(frames[2].GetProperty("mask").GetProperty("isOutOfDate").GetBoolean());
        await AssertErrorAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/submissions", null), HttpStatusCode.Conflict, "E08",
            "Run propagation again for frames 0–3 and 3–5.");
        await ReadAsync(await PutMaskAsync(s.Annotator, s.LoopId, 5, Images.Mask(32, 24)), HttpStatusCode.OK);
        await PropagateAsync(s);
        var v2 = await ReadAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/submissions", null), HttpStatusCode.Created);
        Assert.Equal(2, v2.GetProperty("number").GetInt32());

        // Version 1 is unchanged; version 2 holds the correction as an anchor.
        Assert.Equal(v1Manifest, await TextAsync(s.Annotator, $"/api/cine-loops/{s.LoopId}/versions/1"));
        Assert.Equal(v1Frame3, await BytesAsync(s.Annotator, $"/api/cine-loops/{s.LoopId}/versions/1/frames/3/mask"));
        var v2Frame3 = (await ReadAsync(await s.Annotator.GetAsync($"/api/cine-loops/{s.LoopId}/versions/2"), HttpStatusCode.OK)).GetProperty("frames")[3];
        Assert.Equal(("ExpertCorrected", true), (v2Frame3.GetProperty("origin").GetString(), v2Frame3.GetProperty("isAnchor").GetBoolean()));
        Assert.Equal(Pixels(LeftHalfMask()), Pixels(await BytesAsync(s.Annotator, $"/api/cine-loops/{s.LoopId}/versions/2/frames/3/mask")));

        // NF04: approval writes version 3; the loop is final.
        await AcceptPendingAsync(s);
        var v3 = await ReadAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Created);
        Assert.Equal((3, "Approved", 2), (v3.GetProperty("number").GetInt32(), v3.GetProperty("kind").GetString(), v3.GetProperty("basedOn").GetInt32()));
        Assert.Equal(("Approved", 3), await StatusAsync(s));
        await AssertErrorAsync(await PutMaskAsync(s.Annotator, s.LoopId, 2, Images.Mask(32, 24)), HttpStatusCode.Conflict, "E09");
        await AssertErrorAsync(await DecideAsync(s.Reviewer, s.LoopId, 2, "accept"), HttpStatusCode.Conflict, "E09", "This cine loop is read-only.");
        await AssertErrorAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Conflict, "E09");
        Assert.Equal(Pixels(LeftHalfMask()), Pixels(await BytesAsync(s.Reviewer, $"/api/cine-loops/{s.LoopId}/frames/3/mask")));

        // SH05: the history lists versions 1, 2 and 3; version 1 opens with its masks as first submitted.
        var versions = (await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/versions"), HttpStatusCode.OK)).EnumerateArray()
            .Select(v => (v.GetProperty("number").GetInt32(), v.GetProperty("kind").GetString(), v.GetProperty("createdBy").GetProperty("displayName").GetString()))
            .ToList();
        Assert.Equal([(1, "Submitted", "Annotator"), (2, "Submitted", "Annotator"), (3, "Approved", "Expert Reviewer")], versions);
        Assert.Equal(Pixels(Images.Mask(32, 24)), Pixels(v1Frame3));
        await AssertErrorAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/versions/9"), HttpStatusCode.NotFound, "NotFound");

        // DC03: the task completes when its only loop is approved.
        var tasks = await ReadAsync(await s.Manager.GetAsync("/api/tasks"), HttpStatusCode.OK);
        Assert.Equal("Completed", tasks.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == s.TaskId).GetProperty("status").GetString());
    }

    [DbFact]
    public async Task SH03_each_frame_record_and_the_audit_trail_show_origin_user_and_time()
    {
        using var s = await SubmittedLoopAsync(10, [0, 5, 9]);
        await ReadAsync(await CorrectAsync(s.Reviewer, s.LoopId, 7, LeftHalfMask()), HttpStatusCode.OK);

        var anchor = await RecordAsync(s, 0);
        Assert.Equal(("Mask", "LVCavity", 1, true), (anchor.GetProperty("annotationType").GetString(), anchor.GetProperty("structure").GetString(),
            anchor.GetProperty("label").GetInt32(), anchor.GetProperty("isAnchor").GetBoolean()));
        var drawn = anchor.GetProperty("revisions").EnumerateArray().Single();
        Assert.Equal(("Working", "Manual", "Annotator", 64, true), (drawn.GetProperty("scope").GetString(), drawn.GetProperty("origin").GetString(),
            drawn.GetProperty("author").GetProperty("displayName").GetString(), drawn.GetProperty("sha256").GetString()!.Length, drawn.GetProperty("isCurrent").GetBoolean()));

        var propagated = (await RecordAsync(s, 3)).GetProperty("revisions").EnumerateArray().Single();
        Assert.Equal(("Propagated", "camus-unet testmodel001", JsonValueKind.Null), (propagated.GetProperty("origin").GetString(),
            propagated.GetProperty("model").GetString(), propagated.GetProperty("author").ValueKind));

        var corrected = (await RecordAsync(s, 7)).GetProperty("revisions").EnumerateArray().ToList();
        Assert.Equal([("Working", "Propagated"), ("Review", "ExpertCorrected")],
            corrected.Select(r => (r.GetProperty("scope").GetString(), r.GetProperty("origin").GetString())));
        Assert.Equal((1, "Expert Reviewer"), (corrected[1].GetProperty("version").GetInt32(), corrected[1].GetProperty("author").GetProperty("displayName").GetString()));

        var rows = (await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/history"), HttpStatusCode.OK)).EnumerateArray().ToList();
        var actions = rows.Select(r => r.GetProperty("action").GetString()).ToList();
        Assert.Equal(
            ["LoopUploaded", "LoopOpened", "AnchorsSaved", "MaskSaved", "MaskSaved", "MaskSaved", "PropagationStarted", "PropagationFinished", "LoopSubmitted", "FrameCorrected"],
            actions);
        Assert.Equal(["Manager", "Annotator", "Annotator", "Expert Reviewer"],
            new[] { "LoopUploaded", "LoopOpened", "LoopSubmitted", "FrameCorrected" }.Select(a => rows.First(r => r.GetProperty("action").GetString() == a)
                .GetProperty("user").GetProperty("displayName").GetString()));
        Assert.All(rows, r => Assert.True(r.GetProperty("at").GetDateTimeOffset() > DateTimeOffset.UnixEpoch));
        await AssertErrorAsync(await (await OutsiderAsync()).GetAsync($"/api/cine-loops/{s.LoopId}/history"), HttpStatusCode.Forbidden, "E02");
    }

    [DbFact]
    public async Task SH04_an_approved_set_exports_as_a_ZIP_and_unapproved_loops_are_refused()
    {
        using var s = await SubmittedLoopAsync(10, [0, 5, 9]);
        var name = (await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}"), HttpStatusCode.OK)).GetProperty("name").GetString()!;

        // Step 3: a loop that is not approved cannot be exported.
        await AssertErrorAsync(await s.Reviewer.PostAsJsonAsync("/api/export-jobs", new { loopIds = new[] { s.LoopId } }), HttpStatusCode.Conflict, "E10",
            $"Only approved cine loops can be exported; {name} is Under review.");
        await AssertErrorAsync(await s.Manager.PostAsJsonAsync("/api/export-jobs", new { datasetId = s.DatasetId }), HttpStatusCode.Conflict, "E10",
            "The dataset has no approved cine loop to export.");

        await ReadAsync(await CorrectAsync(s.Reviewer, s.LoopId, 2, LeftHalfMask()), HttpStatusCode.OK);
        await AcceptPendingAsync(s);
        await ReadAsync(await s.Reviewer.PostAsync($"/api/cine-loops/{s.LoopId}/approval", null), HttpStatusCode.Created);

        // Steps 1 and 2: export and open the package.
        var created = await s.Reviewer.PostAsJsonAsync("/api/export-jobs", new { loopIds = new[] { s.LoopId } });
        var job = await ReadAsync(created, HttpStatusCode.Created);
        var jobId = job.GetProperty("id").GetGuid();
        Assert.Equal(($"/api/export-jobs/{jobId}", "Succeeded", "Loops", $"/api/export-jobs/{jobId}/file"), (created.Headers.Location!.ToString(),
            job.GetProperty("status").GetString(), job.GetProperty("scope").GetString(), job.GetProperty("fileUrl").GetString()));
        var file = await s.Reviewer.GetAsync($"/api/export-jobs/{jobId}/file");
        Assert.Equal(("application/zip", job.GetProperty("sizeBytes").GetInt64()), (file.Content.Headers.ContentType!.MediaType, file.Content.Headers.ContentLength!.Value));

        using var zip = new ZipArchive(new MemoryStream(await file.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        var folder = ArtifactPaths.SafeName(name);
        var expected = new[] { "manifest.json", "review_log.csv" }.Concat(Enumerable.Range(0, 10).Select(i => $"masks/{folder}/{i:D6}.png")).Order();
        Assert.Equal(expected, zip.Entries.Select(e => e.FullName).Order());

        using var manifest = JsonDocument.Parse(Entry(zip, "manifest.json"));
        var loop = manifest.RootElement.GetProperty("loops").EnumerateArray().Single();
        Assert.Equal((s.LoopId, 2, 1, "LVCavity", 1), (loop.GetProperty("loopId").GetGuid(), loop.GetProperty("approvedVersion").GetInt32(),
            loop.GetProperty("basedOn").GetInt32(), loop.GetProperty("structure").GetString(), loop.GetProperty("label").GetInt32()));
        var exported = loop.GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal(Enumerable.Range(0, 10), exported.Select(f => f.GetProperty("index").GetInt32()));
        Assert.All(exported, f => Assert.Equal(1, f.GetProperty("label").GetInt32()));
        Assert.Equal(("Manual", true, JsonValueKind.Null), (exported[0].GetProperty("origin").GetString(), exported[0].GetProperty("isAnchor").GetBoolean(),
            exported[0].GetProperty("score").ValueKind));
        Assert.Equal(("Propagated", 0.70, "Accepted"), (exported[1].GetProperty("origin").GetString(), Math.Round(exported[1].GetProperty("score").GetDouble(), 6),
            exported[1].GetProperty("decision").GetString()));
        Assert.Equal(("ExpertCorrected", "Corrected"), (exported[2].GetProperty("origin").GetString(), exported[2].GetProperty("decision").GetString()));
        Assert.Equal(Pixels(LeftHalfMask()), Pixels(Entry(zip, $"masks/{folder}/000002.png")));

        var log = Encoding.UTF8.GetString(Entry(zip, "review_log.csv")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("at,loop,loop_id,version,frame,action,user,details", log[0]);
        var logActions = log.Skip(1).Select(line => line.Split(',')[5]).ToList();
        Assert.Equal(("LoopSubmitted", "LoopApproved"), (logActions[0], logActions[^1]));
        Assert.Equal(1, logActions.Count(a => a == "FrameCorrected"));
        Assert.Equal(6, logActions.Count(a => a == "FrameAccepted"));
        Assert.Contains(log, line => line.Contains(",FrameCorrected,Expert Reviewer,", StringComparison.Ordinal) && line.Split(',')[4] == "2");

        // A whole task, by the Manager; the Manager and the requester can open the job.
        var byTask = await ReadAsync(await s.Manager.PostAsJsonAsync("/api/export-jobs", new { taskId = s.TaskId }), HttpStatusCode.Created);
        Assert.Equal(("Task", s.LoopId), (byTask.GetProperty("scope").GetString(), byTask.GetProperty("loopIds")[0].GetGuid()));
        await ReadAsync(await s.Manager.GetAsync($"/api/export-jobs/{jobId}"), HttpStatusCode.OK);

        // Refused: the Annotator, a reviewer of another task, a request naming two scopes or none, an unknown loop.
        using var outsider = await OutsiderAsync();
        await AssertErrorAsync(await s.Annotator.PostAsJsonAsync("/api/export-jobs", new { loopIds = new[] { s.LoopId } }), HttpStatusCode.Forbidden, "E02");
        await AssertErrorAsync(await outsider.PostAsJsonAsync("/api/export-jobs", new { loopIds = new[] { s.LoopId } }), HttpStatusCode.Forbidden, "E02");
        await AssertErrorAsync(await outsider.GetAsync($"/api/export-jobs/{jobId}"), HttpStatusCode.Forbidden, "E02");
        await AssertErrorAsync(await s.Manager.PostAsJsonAsync("/api/export-jobs", new { loopIds = new[] { s.LoopId }, taskId = s.TaskId }), HttpStatusCode.BadRequest, "Validation");
        await AssertErrorAsync(await s.Manager.PostAsJsonAsync("/api/export-jobs", new { }), HttpStatusCode.BadRequest, "Validation");
        await AssertErrorAsync(await s.Manager.PostAsJsonAsync("/api/export-jobs", new { loopIds = new[] { Guid.NewGuid() } }), HttpStatusCode.NotFound, "NotFound");
    }

    // --- Setup -----------------------------------------------------------------------------------------------------

    private sealed record LoopSetup(HttpClient Manager, HttpClient Annotator, HttpClient Reviewer, Guid DatasetId, Guid TaskId, Guid LoopId) : IDisposable
    {
        public void Dispose()
        {
            Manager.Dispose();
            Annotator.Dispose();
            Reviewer.Dispose();
        }
    }

    /// <summary>An uploaded PNG loop (32 x 24) in an LV-cavity task, opened, anchors drawn, and propagated once.</summary>
    private async Task<LoopSetup> PropagatedLoopAsync(int frameCount, int[] anchors, IReadOnlyDictionary<int, double>? uncertainty = null)
    {
        foreach (var (frame, value) in uncertainty ?? new Dictionary<int, double>())
        {
            Factory.Model.UncertaintyByFrame[frame] = value;
        }

        var people = await PeopleAsync();
        var manager = await SignInAsync(people.Manager);
        var annotator = await SignInAsync(people.Annotator);
        var reviewer = await SignInAsync(people.Reviewer);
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
            reviewerId = IdOf(people.Reviewer),
            loopIds = new[] { loopId },
        }), HttpStatusCode.Created);

        await ReadAsync(await annotator.PostAsync($"/api/cine-loops/{loopId}/open", null), HttpStatusCode.OK);
        await ReadAsync(await annotator.PutAsJsonAsync($"/api/cine-loops/{loopId}/anchors", new { anchors }), HttpStatusCode.OK);
        foreach (var anchor in anchors)
        {
            await ReadAsync(await PutMaskAsync(annotator, loopId, anchor, Images.Mask(32, 24)), HttpStatusCode.OK);
        }

        var setup = new LoopSetup(manager, annotator, reviewer, datasetId, task.GetProperty("id").GetGuid(), loopId);
        await PropagateAsync(setup);
        return setup;
    }

    private async Task<LoopSetup> SubmittedLoopAsync(int frameCount, int[] anchors, IReadOnlyDictionary<int, double>? uncertainty = null)
    {
        var setup = await PropagatedLoopAsync(frameCount, anchors, uncertainty);
        await ReadAsync(await setup.Annotator.PostAsync($"/api/cine-loops/{setup.LoopId}/submissions", null), HttpStatusCode.Created);
        return setup;
    }

    private async Task PropagateAsync(LoopSetup s)
    {
        var job = await ReadAsync(await s.Annotator.PostAsync($"/api/cine-loops/{s.LoopId}/propagation-jobs", null), HttpStatusCode.Accepted);
        Assert.Equal("Succeeded", (await RunJobAsync(s.Annotator, job.GetProperty("id").GetGuid())).GetProperty("status").GetString());
    }

    private async Task AcceptPendingAsync(LoopSetup s)
    {
        foreach (var frame in Pending(await QueueAsync(s.Reviewer, s.LoopId)))
        {
            await ReadAsync(await DecideAsync(s.Reviewer, s.LoopId, frame, "accept"), HttpStatusCode.OK);
        }
    }

    /// <summary>An Expert Reviewer who is not on the task.</summary>
    private async Task<HttpClient> OutsiderAsync() => await SignInAsync((await PeopleAsync()).Reviewer);

    // --- Requests and replies --------------------------------------------------------------------------------------

    private static async Task<JsonElement> QueueAsync(HttpClient client, Guid loopId) =>
        await ReadAsync(await client.GetAsync($"/api/cine-loops/{loopId}/review-queue"), HttpStatusCode.OK);

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid loopId, int frame, string decision) =>
        client.PostAsJsonAsync($"/api/cine-loops/{loopId}/frames/{frame}/decision", new { decision });

    private static Task<HttpResponseMessage> CorrectAsync(HttpClient client, Guid loopId, int frame, byte[] png)
    {
        var mask = new ByteArrayContent(png);
        mask.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var form = new MultipartFormDataContent { { new StringContent("correct"), "decision" }, { mask, "mask", "mask.png" } };
        return client.PostAsync($"/api/cine-loops/{loopId}/frames/{frame}/decision", form);
    }

    private static async Task<JsonElement> RecordAsync(LoopSetup s, int frame) =>
        await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}/frames/{frame}/revisions"), HttpStatusCode.OK);

    private static async Task<(string, int)> StatusAsync(LoopSetup s)
    {
        var loop = await ReadAsync(await s.Manager.GetAsync($"/api/cine-loops/{s.LoopId}"), HttpStatusCode.OK);
        return (loop.GetProperty("status").GetString()!, loop.GetProperty("latestVersion").GetInt32());
    }

    private static async Task<string> TextAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<byte[]> BytesAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static List<int> Pending(JsonElement queue) => queue.GetProperty("pending").EnumerateArray().Select(f => f.GetProperty("index").GetInt32()).ToList();

    private static JsonElement Frame(JsonElement queue, int index) => queue.GetProperty("frames").EnumerateArray().Single(f => f.GetProperty("index").GetInt32() == index);

    private static byte[] Entry(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>A correction that differs from the fake model's rectangle: the left half of the frame.</summary>
    private static byte[] LeftHalfMask()
    {
        var pixels = new byte[32 * 24];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = i % 32 < 16 ? (byte)255 : (byte)0;
        }

        return Images.Codec.EncodePng(new GrayImage(32, 24, pixels));
    }

    private static byte[] Pixels(byte[] png) => Images.Codec.TryDecodeGray(png)!.Pixels;
}
