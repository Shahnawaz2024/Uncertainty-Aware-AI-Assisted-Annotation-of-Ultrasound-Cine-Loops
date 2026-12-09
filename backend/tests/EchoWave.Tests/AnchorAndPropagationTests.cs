using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;

namespace EchoWave.Tests;

/// <summary>The anchor rules and proposal of LLD 3.2 (TC-EW-KF01, KF02).</summary>
public class AnchorTests
{
    [Fact]
    public void Anchors_are_sorted_and_listed_once()
    {
        Assert.Equal(new[] { 0, 10, 19 }, AnchorRules.Validate(20, [19, 10, 0, 10]));
    }

    [Fact]
    public void KF02_the_first_and_last_frames_cannot_be_removed()
    {
        var error = TestData.Fails(() => AnchorRules.Validate(20, [0, 10]));

        Assert.Equal("The first and last frames (0 and 19) are always anchors and cannot be removed.", error.Message);
        TestData.Fails(() => AnchorRules.Validate(20, [10, 19]));
    }

    [Fact]
    public void Anchors_are_frames_of_the_loop()
    {
        TestData.Fails(() => AnchorRules.Validate(20, [0, 19, 20]));
        TestData.Fails(() => AnchorRules.Validate(20, [-1, 0, 19]));
    }

    [Theory]
    [InlineData(20, 4)]
    [InlineData(23, 4)]
    [InlineData(10, 2)]
    [InlineData(5, 2)]
    [InlineData(300, 60)]
    public void KF01_a_proposal_stays_within_20_percent_of_the_frames(int frames, int max)
    {
        Assert.Equal(max, AnchorRules.MaxProposed(frames));
    }

    [Fact]
    public void KF01_with_even_change_the_interval_with_most_change_is_split_first()
    {
        var scores = Enumerable.Range(0, 20).Select(frame => frame == 0 ? 0.0 : 1.0).ToList();

        Assert.Equal(new[] { 0, 5, 10, 19 }, AnchorProposal.Propose(scores));
    }

    [Fact]
    public void KF01_extra_anchors_go_where_half_of_an_intervals_change_has_built_up()
    {
        var scores = Enumerable.Range(0, 20).Select(frame => frame >= 15 ? 5.0 : 0.0).ToList(); // all motion in frames 15 to 19

        Assert.Equal(new[] { 0, 16, 17, 19 }, AnchorProposal.Propose(scores));
    }

    [Fact]
    public void KF01_no_anchor_is_added_without_change_or_room()
    {
        Assert.Equal(new[] { 0, 19 }, AnchorProposal.Propose(new double[20])); // a still loop
        Assert.Equal(new[] { 0, 9 }, AnchorProposal.Propose(Enumerable.Repeat(1.0, 10).ToList())); // 20% of 10 frames is 2
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void KF01_a_20_frame_proposal_keeps_both_ends_and_at_most_4_anchors(int seed)
    {
        var random = new Random(seed);
        var scores = Enumerable.Range(0, 20).Select(frame => frame == 0 ? 0 : random.NextDouble()).ToList();

        var anchors = AnchorProposal.Propose(scores);

        Assert.Equal((0, 19), (anchors[0], anchors[^1]));
        Assert.InRange(anchors.Count, 2, 4);
    }

    [Fact]
    public void Intervals_run_between_consecutive_anchors()
    {
        var intervals = FrameInterval.BetweenAnchors([19, 0, 8]);

        Assert.Equal(new[] { new FrameInterval(0, 8), new FrameInterval(8, 19) }, intervals);
        Assert.Equal(Enumerable.Range(1, 7), intervals[0].InnerFrames);
    }

    [Fact]
    public void Changing_an_anchor_puts_its_neighbouring_intervals_out_of_date()
    {
        int[] anchors = [0, 8, 19];

        Assert.Equal(new[] { new FrameInterval(0, 8), new FrameInterval(8, 19) }, FrameInterval.Touching(anchors, 8));
        Assert.Equal(new[] { new FrameInterval(0, 8) }, FrameInterval.Touching(anchors, 0));
    }
}

/// <summary>The propagation gate, jobs and frame results (TC-EW-AP01, AP04, SH02, QA01; E05, E06, E08).</summary>
public class PropagationTests
{
    private static readonly DateTimeOffset Now = TestData.Now;

    [Fact]
    public void AP01_propagation_waits_for_every_anchor_mask()
    {
        var error = TestData.Fails(() => PropagationGate.EnsureAnchorsAnnotated([0, 15, 23, 30], new HashSet<int> { 0, 30 }));
        Assert.Equal((ErrorCode.E05, "Frames 15 and 23 have no mask yet."), (error.Code, error.Message));

        Assert.Equal(
            "Frame 15 has no mask yet.",
            TestData.Fails(() => PropagationGate.EnsureAnchorsAnnotated([0, 15, 30], new HashSet<int> { 0, 30 })).Message);
        Assert.Equal(
            "Frames 3, 15 and 23 have no mask yet.",
            TestData.Fails(() => PropagationGate.EnsureAnchorsAnnotated([0, 3, 15, 23], new HashSet<int> { 0 })).Message);
        PropagationGate.EnsureAnchorsAnnotated([0, 19], new HashSet<int> { 0, 19 });
    }

    [Fact]
    public void SH02_submission_waits_while_an_interval_is_out_of_date()
    {
        var error = TestData.Fails(() => PropagationGate.EnsureNothingOutOfDate([new FrameInterval(7, 15)]));

        Assert.Equal((ErrorCode.E08, "Run propagation again for frames 7–15."), (error.Code, error.Message));
        PropagationGate.EnsureNothingOutOfDate([]);
    }

    [Fact]
    public void E06_a_loop_runs_one_job_at_a_time()
    {
        var loopId = Guid.NewGuid();
        var first = Job(loopId);

        var error = TestData.Fails(() => Job(loopId, [first]));
        Assert.Equal((ErrorCode.E06, "A propagation job is already running."), (error.Code, error.Message));

        Job(Guid.NewGuid(), [first]); // another loop's job does not block this one
        first.RequestCancel(Now); // a queued job is cancelled at once
        Assert.Equal(JobStatus.Cancelled, first.Status);
        Job(loopId, [first]);
    }

    [Fact]
    public void A_job_succeeds_when_every_interval_does()
    {
        var job = Job(Guid.NewGuid());
        job.Start(Now);

        while (job.NextInterval() is { } interval)
        {
            job.IntervalSucceeded(interval.Frames);
        }

        job.Finish(Now);
        Assert.Equal((JobStatus.Succeeded, 2), (job.Status, job.IntervalsDone));
        Assert.True(job.FramesTotal > 0);
        Assert.Equal(job.FramesTotal, job.FramesDone); // every inner frame counts as done
        Assert.All(job.Intervals, interval => Assert.Equal(interval.End - interval.Start - 1, interval.FramesDone));
    }

    [Fact]
    public void AP04_a_failed_interval_fails_the_job_and_keeps_its_error()
    {
        var job = Job(Guid.NewGuid());
        job.Start(Now);

        job.IntervalSucceeded(new FrameInterval(0, 8));
        job.IntervalFailed(new FrameInterval(8, 19), "Propagation service not available.");
        job.Finish(Now);

        Assert.Equal((JobStatus.Failed, 1), (job.Status, job.IntervalsDone));
        Assert.Equal("Propagation service not available.", job.Intervals[1].Error);
    }

    [Fact]
    public void A_cancel_takes_effect_between_intervals()
    {
        var job = Job(Guid.NewGuid());
        job.Start(Now);
        job.IntervalSucceeded(job.NextInterval()!.Frames);

        job.RequestCancel(Now);

        Assert.Null(job.NextInterval());
        job.Finish(Now);
        Assert.Equal((JobStatus.Cancelled, 1), (job.Status, job.IntervalsDone));
    }

    [Fact]
    public void A_job_left_running_by_a_crash_is_marked_failed_at_start_up()
    {
        var running = Job(Guid.NewGuid());
        running.Start(Now);
        var queued = Job(Guid.NewGuid());

        running.FailAfterRestart(Now);
        queued.FailAfterRestart(Now);

        Assert.Equal(JobStatus.Failed, running.Status);
        Assert.NotNull(running.Error);
        Assert.Equal(JobStatus.Queued, queued.Status); // a queued job simply runs after the restart
    }

    [Fact]
    public void QA01_a_frame_result_is_scored_as_it_is_stored()
    {
        var result = new FrameResult(
            Guid.NewGuid(), 5, FusionMethod.Independent, "loops/x/jobs/y/fused/000005.png", null, null,
            uncertainty: 0.10, agreement: null, emptyMask: false, threshold: 0.80);

        Assert.Equal(0.90, result.Score!.Value, precision: 6);
        Assert.False(result.IsFlagged);
        Assert.Equal(FlagReason.AgreementUnavailable, result.FlagReason);
    }

    private static PropagationJob Job(Guid loopId, IEnumerable<PropagationJob>? existing = null) =>
        PropagationJob.Queue(
            loopId,
            JobPurpose.Propagation,
            [new FrameInterval(0, 8), new FrameInterval(8, 19)],
            "camus-unet",
            Guid.NewGuid(),
            existing ?? Array.Empty<PropagationJob>(),
            Now);
}
