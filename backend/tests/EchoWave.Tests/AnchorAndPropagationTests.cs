using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;

namespace EchoWave.Tests;

/// <summary>The anchor rules and proposal (LLD 3.2 with DECISIONS 36: anchors anywhere; TC-EW-KF01, KF02).</summary>
public class AnchorTests
{
    [Fact]
    public void Anchors_are_sorted_and_listed_once()
    {
        Assert.Equal(new[] { 0, 10, 19 }, AnchorRules.Validate(20, [19, 10, 0, 10]));
    }

    [Fact]
    public void Anchors_can_be_any_frames_but_there_are_at_least_two()
    {
        Assert.Equal(new[] { 4, 13 }, AnchorRules.Validate(20, [13, 4])); // neither the first nor the last frame
        Assert.Equal(new[] { 0, 10 }, AnchorRules.Validate(20, [0, 10]));
        var error = TestData.Fails(() => AnchorRules.Validate(20, [10, 10]));
        Assert.Equal("A cine loop needs at least 2 anchors.", error.Message);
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

    [Theory]
    [InlineData(10, 2)]
    [InlineData(18, 2)]
    [InlineData(20, 2)]
    [InlineData(21, 3)]
    [InlineData(30, 3)]
    [InlineData(113, 12)]
    [InlineData(5, 2)]
    public void Without_change_scores_a_loop_gets_one_anchor_per_10_frames_and_at_least_two(int frames, int anchors)
    {
        Assert.Equal(anchors, AnchorProposal.Count(frames));
        Assert.Equal(new[] { 5, 15 }, AnchorProposal.Even(20));
        Assert.Equal(new[] { 4, 13 }, AnchorProposal.Even(18));
    }

    // Each frame's share of the change (frame 0 has none), and its motion: share x the loop's total motion.
    private static (double[] Scores, double[] Motion) Change(double[] weights, double totalMotion)
    {
        var sum = weights.Sum();
        var scores = weights.Select(w => sum > 0 ? w / sum : 0).ToArray();
        return (scores, scores.Select(s => s * totalMotion).ToArray());
    }

    private static double[] Steady(int frames) => Enumerable.Range(0, frames).Select(f => f == 0 ? 0.0 : 1.0).ToArray();

    // The expected anchors and costs below come from services/inference/echowave_inference/anchors.py, so the two
    // copies of the algorithm are checked against each other.
    [Fact]
    public void KF01_little_motion_needs_two_anchors_placed_in_the_middles_of_the_motion()
    {
        var (scores, motion) = Change(Steady(20), totalMotion: 1);

        Assert.Equal(new[] { 4, 14 }, AnchorProposal.Propose(scores, motion, budget: 1.5));
    }

    [Fact]
    public void KF01_more_motion_needs_more_anchors_up_to_20_percent_of_the_frames()
    {
        var (scores, motion) = Change(Steady(20), totalMotion: 10);
        var distances = AnchorProposal.Distances(scores, motion);

        Assert.Equal(new[] { 4, 14 }, AnchorProposal.Optimal(distances, 2).Anchors);
        Assert.Equal(1001.0 / 380, AnchorProposal.Cost(distances, 2), precision: 9); // 5 frames x (10 / 19 + 0.001 x 10 / 19)
        Assert.Equal(new[] { 2, 9, 16 }, AnchorProposal.Optimal(distances, 3).Anchors);
        Assert.Equal(3003.0 / 1900, AnchorProposal.Cost(distances, 3), precision: 9); // 3 frames
        Assert.Equal(new[] { 2, 7, 12, 17 }, AnchorProposal.Propose(scores, motion, budget: 1.5)); // 3 anchors leave 1.58 > 1.5
        var (fast, fastMotion) = Change(Steady(20), totalMotion: 30);
        Assert.Equal(4, AnchorProposal.Propose(fast, fastMotion, budget: 1.5).Count); // the cap: 20% of 20 frames
    }

    [Fact]
    public void KF01_anchors_follow_the_motion()
    {
        var (scores, motion) = Change(Enumerable.Range(0, 20).Select(f => f >= 15 ? 5.0 : 0.0).ToArray(), totalMotion: 1);

        Assert.Equal(new[] { 15, 18 }, AnchorProposal.Propose(scores, motion, budget: 1.5)); // all motion in frames 15 to 19
    }

    [Fact]
    public void KF01_a_still_loop_gets_two_evenly_spread_anchors()
    {
        Assert.Equal(new[] { 4, 14 }, AnchorProposal.Propose(new double[20], new double[20], budget: 1.5));
        Assert.Equal(new[] { 2, 7 }, AnchorProposal.Propose(new double[10], new double[10], budget: 1.5));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 3)]
    public void KF01_no_other_set_of_anchors_leaves_a_frame_closer_to_its_anchor(int seed, int k)
    {
        // Brute force over every set of k anchors of a 12-frame loop with random motion.
        var random = new Random(seed);
        var weights = Enumerable.Range(0, 12).Select(f => f == 0 ? 0 : random.NextDouble()).ToArray();
        var (scores, motion) = Change(weights, totalMotion: 6);
        var d = AnchorProposal.Distances(scores, motion);
        double CostOf(int[] anchors) => Enumerable.Range(0, d.Count).Where(f => !anchors.Contains(f)).Select(f =>
            f < anchors[0] ? d[anchors[0]] - d[f]
            : f > anchors[^1] ? d[f] - d[anchors[^1]]
            : Math.Min(d[f] - d[anchors.Last(a => a < f)], d[anchors.First(a => a > f)] - d[f])).DefaultIfEmpty(0).Max();
        IEnumerable<int[]> Sets(int start, int left) => left == 0 ? [[]]
            : Enumerable.Range(start, d.Count - start).SelectMany(first => Sets(first + 1, left - 1).Select(rest => (int[])[first, .. rest]));

        var best = Sets(0, k).Min(CostOf);
        var (anchors, cost) = AnchorProposal.Optimal(d, k);

        Assert.Equal(best, cost, precision: 9);
        Assert.Equal(best, CostOf([.. anchors]), precision: 9);
        Assert.Equal(k, anchors.Distinct().Count());
    }

    [Fact]
    public void KF01_scores_and_motion_must_cover_every_frame_and_be_0_or_more()
    {
        TestData.Fails(() => AnchorProposal.Propose([0, 1, 2], [0, 1]));
        TestData.Fails(() => AnchorProposal.Propose([0, -1, 2], [0, 1, 2]));
        TestData.Fails(() => AnchorProposal.Propose([0, 1, 2], [0, double.NaN, 2]));
    }

    [Fact]
    public void Intervals_run_between_consecutive_anchors()
    {
        var intervals = FrameInterval.BetweenAnchors([19, 0, 8]);

        Assert.Equal(new[] { new FrameInterval(0, 8), new FrameInterval(8, 19) }, intervals);
        Assert.Equal(Enumerable.Range(1, 7), intervals[0].FramesToFill);
    }

    [Fact]
    public void The_frames_before_the_first_and_after_the_last_anchor_are_one_sided_intervals()
    {
        var intervals = FrameInterval.Covering([12, 3], 18);

        Assert.Equal(
            new[] { new FrameInterval(0, 3, trustedStart: false), new FrameInterval(3, 12), new FrameInterval(12, 17, trustedEnd: false) },
            intervals);
        Assert.Equal(new[] { 0, 1, 2 }, intervals[0].FramesToFill);
        Assert.Equal(Enumerable.Range(4, 8), intervals[1].FramesToFill);
        Assert.Equal(new[] { 13, 14, 15, 16, 17 }, intervals[2].FramesToFill);
        Assert.Equal((true, false, true), (intervals[0].IsOneSided, intervals[1].IsOneSided, intervals[2].IsOneSided));
        Assert.Equal(new[] { new FrameInterval(0, 17) }, FrameInterval.Covering([0, 17], 18)); // anchors at both ends: nothing one-sided
        TestData.Fails(() => new FrameInterval(0, 5, trustedStart: false, trustedEnd: false));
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
