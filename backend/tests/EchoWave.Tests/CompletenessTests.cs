using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Review;

namespace EchoWave.Tests;

/// <summary>The five completeness checks before submission and approval (UC-16, TC-EW-SH02, TC-EW-RC04).</summary>
public class CompletenessTests
{
    private static readonly int[] Anchors = [0, 5, 9];

    [Fact]
    public void A_complete_working_set_can_be_submitted_and_decisions_wait_for_review()
    {
        var report = Completeness.Evaluate(Working());

        Assert.True(report.CanSubmit);
        Assert.False(report.CanApprove);
        Assert.Equal(
            [CheckStatus.Passed, CheckStatus.Passed, CheckStatus.Passed, CheckStatus.Passed, CheckStatus.NotApplicable],
            report.Checks.Select(c => c.Status));
        report.EnsureCanSubmit();
    }

    [Fact]
    public void Frames_left_without_a_mask_by_a_failed_interval_block_submission_with_E08()
    {
        var report = Completeness.Evaluate(Working(masks: [0, 1, 2, 3, 4, 5, 9]));

        var check = report[CompletenessCheck.EveryFrameHasMask];
        Assert.Equal((CheckStatus.Failed, "Frames 6–8 have no mask yet. Run propagation again for frames 5–9."), (check.Status, check.Message));
        Assert.Equal([6, 7, 8], check.Frames);
        var error = TestData.Fails(report.EnsureCanSubmit);
        Assert.Equal((ErrorCode.E08, ErrorKind.Conflict, "Run propagation again for frames 5–9."), (error.Code, error.Kind, error.Message));
    }

    [Fact]
    public void SH02_an_out_of_date_interval_blocks_submission_with_the_LLD_message()
    {
        var report = Completeness.Evaluate(Working(outOfDate: [1, 2, 3, 4, 6, 7, 8]));

        var error = TestData.Fails(report.EnsureCanSubmit);

        Assert.Equal((ErrorCode.E08, "Run propagation again for frames 0–5 and 5–9."), (error.Code, error.Message));
        var failed = Assert.IsType<List<Dictionary<string, object?>>>(error.Details["failed"]);
        Assert.Equal("NothingOutOfDate", Assert.Single(failed)["check"]);
    }

    [Fact]
    public void An_anchor_without_a_drawn_mask_is_E05_and_an_active_job_is_E06_first()
    {
        var anchorError = TestData.Fails(Completeness.Evaluate(Working(drawn: [0, 9])).EnsureCanSubmit);
        Assert.Equal((ErrorCode.E05, "Frame 5 has no mask yet."), (anchorError.Code, anchorError.Message));

        var jobError = TestData.Fails(Completeness.Evaluate(Working(drawn: [0, 9], jobActive: true)).EnsureCanSubmit);
        Assert.Equal((ErrorCode.E06, "A propagation job is already running."), (jobError.Code, jobError.Message));
    }

    [Fact]
    public void RC04_approval_is_refused_while_one_flagged_frame_has_no_decision()
    {
        var review = new List<ReviewItem>
        {
            new(1, 0.62, true, DecisionType.Accepted),
            new(2, 0.70, true),
            new(3, 0.91, false),
        };

        var report = Completeness.Evaluate(Working() with { Review = review });

        Assert.False(report.CanApprove);
        Assert.Equal([2], report[CompletenessCheck.FlagsDecided].Frames);
        var error = TestData.Fails(report.EnsureCanApprove);
        Assert.Equal((ErrorCode.E10, ErrorKind.Conflict, "1 flagged frame has no decision."), (error.Code, error.Kind, error.Message));
    }

    [Fact]
    public void A_re_propagated_frame_waits_for_a_new_decision_and_a_running_job_blocks_approval()
    {
        var review = new List<ReviewItem> { new(1, 0.95, false, DecisionType.Repropagated), new(2, 0.70, true, DecisionType.Corrected) };
        Assert.Equal("1 flagged frame has no decision.", TestData.Fails(Completeness.Evaluate(Working() with { Review = review }).EnsureCanApprove).Message);

        var decided = new List<ReviewItem> { new(1, 0.95, false, DecisionType.Accepted), new(2, 0.70, true, DecisionType.Corrected) };
        Completeness.Evaluate(Working() with { Review = decided }).EnsureCanApprove();
        var running = TestData.Fails(Completeness.Evaluate(Working(jobActive: true) with { Review = decided }).EnsureCanApprove);
        Assert.Equal((ErrorCode.E10, "A propagation job is already running."), (running.Code, running.Message));
    }

    private static CompletenessInput Working(int[]? masks = null, int[]? drawn = null, int[]? outOfDate = null, bool jobActive = false) => new(
        10,
        Anchors,
        (masks ?? Enumerable.Range(0, 10).ToArray()).ToHashSet(),
        (drawn ?? Anchors).ToHashSet(),
        (outOfDate ?? []).ToHashSet(),
        jobActive);
}

/// <summary>Re-propagation jobs and export packages.</summary>
public class ReviewJobAndExportTests
{
    [Fact]
    public void RC03_a_rejection_queues_one_job_over_the_interval_between_the_nearest_trusted_frames()
    {
        var loopId = Guid.NewGuid();
        var reviewer = Guid.NewGuid();
        var plan = Repropagation.Plan(20, new HashSet<int> { 0, 4, 14, 19 }, rejectedFrame: 8);

        var job = PropagationJob.QueueRepropagation(loopId, plan, 1, "camus-unet", reviewer, [], TestData.Now);

        Assert.Equal((JobPurpose.Repropagation, 1, 8, reviewer), (job.Purpose, job.VersionNumber, job.RejectedFrame, job.RequestedBy));
        var interval = Assert.Single(job.Intervals);
        Assert.Equal((4, 14), (interval.Start, interval.End));
        var second = TestData.Fails(() => PropagationJob.QueueRepropagation(loopId, plan, 1, "camus-unet", reviewer, [job], TestData.Now));
        Assert.Equal(ErrorCode.E06, second.Code);
        TestData.Fails(() => PropagationJob.QueueRepropagation(loopId, plan, 0, "camus-unet", reviewer, [], TestData.Now));
    }

    [Fact]
    public void An_export_runs_once_and_ends_with_its_ZIP_or_its_error()
    {
        var loops = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var export = new ExportJob(Guid.NewGuid(), ExportScope.Loops, null, loops, TestData.Now);
        Assert.Equal((ExportStatus.Queued, 2), (export.Status, export.LoopIds.Count));

        export.Start();
        export.Succeed($"exports/{export.Id}.zip", 1234, TestData.Now);
        Assert.Equal((ExportStatus.Succeeded, 1234L), (export.Status, export.SizeBytes));
        Assert.Throws<InvalidOperationException>(() => export.Fail("late", TestData.Now));

        var failed = new ExportJob(Guid.NewGuid(), ExportScope.Task, Guid.NewGuid(), loops, TestData.Now);
        failed.Start();
        failed.Fail("A mask file is missing.", TestData.Now);
        Assert.Equal((ExportStatus.Failed, "A mask file is missing."), (failed.Status, failed.Error));
    }

    [Fact]
    public void An_export_needs_loops_and_names_its_task_or_dataset()
    {
        TestData.Fails(() => new ExportJob(Guid.NewGuid(), ExportScope.Loops, null, [], TestData.Now));
        TestData.Fails(() => new ExportJob(Guid.NewGuid(), ExportScope.Dataset, null, [Guid.NewGuid()], TestData.Now));
        TestData.Fails(() => new ExportJob(Guid.NewGuid(), ExportScope.Loops, Guid.NewGuid(), [Guid.NewGuid()], TestData.Now));
    }

    [Fact]
    public void NF04_reviewing_an_approved_loop_is_refused_as_read_only()
    {
        var s = TestData.LoopInTask();
        s.Loop.Open(s.Annotator, s.Task);
        s.Loop.Submit(s.Annotator, s.Task, TestData.Now);
        s.Loop.Approve(s.Reviewer, s.Task, TestData.Now);

        var error = TestData.Fails(() => s.Loop.EnsureReviewableBy(s.Reviewer, s.Task));

        Assert.Equal((ErrorCode.E09, "This cine loop is read-only."), (error.Code, error.Message));
    }
}
