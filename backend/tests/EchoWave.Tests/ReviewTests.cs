using EchoWave.Domain;
using EchoWave.Domain.Propagation;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Quality;
using EchoWave.Domain.Review;

namespace EchoWave.Tests;

/// <summary>Reject and re-propagate (LLD 3.2), with the case of TC-EW-RC03.</summary>
public class RepropagationTests
{
    // TC-EW-RC03: a 20-frame loop with anchors 0 and 19; the reviewer corrected frame 4 and accepted frame 14.
    private static readonly IReadOnlySet<int> Rc03Trusted = new HashSet<int> { 0, 4, 14, 19 };

    [Fact]
    public void RC03_rejecting_frame_8_regenerates_only_frames_5_to_13()
    {
        var plan = Repropagation.Plan(20, Rc03Trusted, rejectedFrame: 8);

        Assert.Equal((4, 14), (plan.Interval.Start, plan.Interval.End));
        Assert.Equal(Enumerable.Range(5, 9), plan.FramesToRegenerate);
    }

    [Fact]
    public void With_only_the_two_anchors_trusted_every_inner_frame_is_regenerated()
    {
        var plan = Repropagation.Plan(20, new HashSet<int> { 0, 19 }, rejectedFrame: 1);

        Assert.Equal((0, 19), (plan.Interval.Start, plan.Interval.End));
        Assert.Equal(18, plan.FramesToRegenerate.Count);
    }

    [Fact]
    public void A_trusted_frame_cannot_be_rejected()
    {
        var error = TestData.Fails(() => Repropagation.Plan(20, Rc03Trusted, rejectedFrame: 14));

        Assert.Equal((ErrorCode.E02, ErrorKind.Conflict), (error.Code, error.Kind));
    }

    [Fact]
    public void Without_a_trusted_frame_on_one_side_the_rejection_runs_to_that_end_of_the_loop()
    {
        var after = Repropagation.Plan(20, new HashSet<int> { 0 }, rejectedFrame: 8);
        Assert.Equal(new FrameInterval(0, 19, trustedEnd: false), after.Interval);
        Assert.Equal(Enumerable.Range(1, 19), after.FramesToRegenerate);

        var before = Repropagation.Plan(20, new HashSet<int> { 12, 17 }, rejectedFrame: 3);
        Assert.Equal(new FrameInterval(0, 12, trustedStart: false), before.Interval);
        Assert.Equal(Enumerable.Range(0, 12), before.FramesToRegenerate);
    }

    [Fact]
    public void A_rejection_needs_a_trusted_frame_and_a_frame_of_the_loop()
    {
        TestData.Fails(() => Repropagation.Plan(20, new HashSet<int>(), rejectedFrame: 8));
        TestData.Fails(() => Repropagation.Plan(20, Rc03Trusted, rejectedFrame: 20));
    }

    [Fact]
    public void RC03_a_successful_run_changes_only_the_interval_and_frame_8_returns_to_the_queue()
    {
        var before = Rc03Review();
        var plan = Repropagation.Plan(20, ReviewQueue.TrustedFrames([0, 19], before), rejectedFrame: 8);
        var results = plan.FramesToRegenerate.ToDictionary(
            frame => frame,
            frame => Assessment(frame switch { 6 => 0.55, 9 => 0.60, _ => 0.90 }));

        var after = Repropagation.Apply(before, plan, results);

        foreach (var (old, current) in before.Zip(after).Where(pair => !plan.FramesToRegenerate.Contains(pair.First.FrameIndex)))
        {
            Assert.Equal(old, current); // frames outside the interval and its trusted ends keep masks, scores and decisions
        }

        var frame8 = after.Single(item => item.FrameIndex == 8);
        Assert.Equal((DecisionType.Repropagated, false), (frame8.Decision, frame8.IsFlagged));
        Assert.Equal(new[] { 6, 9, 17, 8 }, ReviewQueue.Pending(after)); // new flags join in score order; 8 always returns
    }

    [Fact]
    public void RC03_a_failed_or_cancelled_run_changes_nothing()
    {
        var before = Rc03Review();
        var plan = Repropagation.Plan(20, ReviewQueue.TrustedFrames([0, 19], before), rejectedFrame: 8);

        Assert.Same(before, Repropagation.Apply(before, plan, results: null));
    }

    [Fact]
    public void Results_must_cover_exactly_the_regenerated_frames()
    {
        var before = Rc03Review();
        var plan = Repropagation.Plan(20, ReviewQueue.TrustedFrames([0, 19], before), rejectedFrame: 8);
        var partial = new Dictionary<int, FrameAssessment> { [5] = Assessment(0.90) };

        Assert.Throws<ArgumentException>(() => Repropagation.Apply(before, plan, partial));
    }

    /// <summary>The review of frames 1 to 18 just before frame 8 is rejected.</summary>
    private static List<ReviewItem> Rc03Review() =>
        Enumerable.Range(1, 18).Select(frame => frame switch
        {
            2 => new ReviewItem(2, 0.60, true, DecisionType.Accepted),
            4 => new ReviewItem(4, 0.50, true, DecisionType.Corrected),
            8 => new ReviewItem(8, 0.40, true),
            14 => new ReviewItem(14, 0.70, true, DecisionType.Accepted),
            17 => new ReviewItem(17, 0.65, true),
            _ => new ReviewItem(frame, 0.90, false),
        }).ToList();

    /// <summary>A U-Net result: no agreement, so R = 1 - U.</summary>
    private static FrameAssessment Assessment(double score) => Reliability.Assess(1 - score, null, emptyMask: false, threshold: 0.80);
}

/// <summary>The reviewer's queue, progress and approval check (TC-EW-RC01, RC02, RC04).</summary>
public class ReviewQueueTests
{
    [Fact]
    public void RC01_flagged_frames_come_lowest_score_first_and_unscored_frames_before_all()
    {
        ReviewItem[] items =
        [
            new(3, 0.70, true),
            new(5, null, true),
            new(7, 0.40, true),
            new(9, 0.40, true),
            new(11, 0.95, false),
        ];

        Assert.Equal(new[] { 5, 7, 9, 3 }, ReviewQueue.Pending(items));
    }

    [Fact]
    public void RC02_decided_frames_leave_the_queue_and_re_propagated_frames_come_back()
    {
        ReviewItem[] items =
        [
            new(1, 0.50, true, DecisionType.Accepted),
            new(2, 0.55, true, DecisionType.Corrected),
            new(3, 0.92, false, DecisionType.Repropagated),
            new(4, 0.60, true),
        ];

        Assert.Equal(new[] { 4, 3 }, ReviewQueue.Pending(items));
    }

    [Fact]
    public void RC01_progress_counts_decided_frames_against_frames_to_review()
    {
        ReviewItem[] items =
        [
            new(1, 0.50, true, DecisionType.Accepted),
            new(2, 0.55, true, DecisionType.Corrected),
            new(3, 0.60, true),
            new(4, 0.65, true),
            new(5, 0.70, true),
            new(6, 0.95, false),
        ];

        Assert.Equal((2, 5), ReviewQueue.Progress(items));
    }

    [Fact]
    public void RC02_trusted_frames_are_the_anchors_plus_accepted_and_corrected_frames()
    {
        ReviewItem[] items =
        [
            new(4, 0.50, true, DecisionType.Corrected),
            new(8, 0.40, true, DecisionType.Repropagated),
            new(14, 0.70, true, DecisionType.Accepted),
        ];

        Assert.Equal(new[] { 0, 4, 14, 19 }, ReviewQueue.TrustedFrames([0, 19], items).Order());
    }

    [Fact]
    public void RC04_approval_waits_for_a_decision_on_every_flagged_frame()
    {
        var error = TestData.Fails(() => ReviewQueue.EnsureAllDecided([new(3, 0.60, true), new(4, 0.70, true, DecisionType.Accepted)]));
        Assert.Equal((ErrorCode.E10, "1 flagged frame has no decision."), (error.Code, error.Message));

        var three = Enumerable.Range(1, 3).Select(frame => new ReviewItem(frame, 0.50, true));
        Assert.Equal("3 flagged frames have no decision.", TestData.Fails(() => ReviewQueue.EnsureAllDecided(three)).Message);

        ReviewQueue.EnsureAllDecided([new(3, 0.60, true, DecisionType.Corrected)]);
    }

    [Fact]
    public void RC02_an_accepted_frame_stays_trusted_and_a_re_propagated_frame_gets_a_new_decision()
    {
        var accepted = new ReviewDecision(Guid.NewGuid(), 1, 14, DecisionType.Accepted, Guid.NewGuid(), TestData.Now);
        Assert.True(accepted.IsTrusted);
        Assert.Equal(ErrorCode.E02, TestData.Fails(() => accepted.Change(DecisionType.Repropagated, Guid.NewGuid(), TestData.Now)).Code);

        var rejected = new ReviewDecision(Guid.NewGuid(), 1, 8, DecisionType.Repropagated, Guid.NewGuid(), TestData.Now);
        Assert.False(rejected.IsTrusted);
        rejected.Change(DecisionType.Accepted, Guid.NewGuid(), TestData.Now);
        Assert.True(rejected.IsTrusted);
    }
}
