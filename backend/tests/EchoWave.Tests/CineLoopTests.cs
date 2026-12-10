using EchoWave.Domain;
using EchoWave.Domain.Entities;

namespace EchoWave.Tests;

/// <summary>The cine loop state machine and version rules of LLD 6.3 (TC-EW-DC03, SH01, NF04, UT03).</summary>
public class CineLoopTests
{
    private const string Reason = "Anchor 0 cuts off the apex.";
    private static readonly DateTimeOffset Now = TestData.Now;

    public static TheoryData<LoopStatus, Role, LoopAction[]> PermittedActionCases => new()
    {
        { LoopStatus.NotStarted, Role.Annotator, [LoopAction.Open] },
        { LoopStatus.InProgress, Role.Annotator, [LoopAction.EditAnchorsAndMasks, LoopAction.Propagate, LoopAction.Submit] },
        { LoopStatus.UnderReview, Role.Annotator, [LoopAction.Accept, LoopAction.Correct, LoopAction.Repropagate] },
        { LoopStatus.UnderReview, Role.Manager, [LoopAction.Return, LoopAction.Approve] },
        { LoopStatus.ReturnedForCorrection, Role.Annotator, [LoopAction.Reopen] },
        { LoopStatus.Approved, Role.Manager, [LoopAction.Export] },
        { LoopStatus.InProgress, Role.Manager, [] },
        { LoopStatus.Approved, Role.Annotator, [] },
        { LoopStatus.NotStarted, Role.Manager, [] },
    };

    [Fact]
    public void DC03_a_new_loop_is_not_started_and_has_no_version()
    {
        var s = TestData.LoopInTask();

        Assert.Equal((LoopStatus.NotStarted, 0), (s.Loop.Status, s.Loop.LatestVersion));
        Assert.False(s.Loop.CanEdit(s.Annotator, s.Task));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(301)]
    public void IP02_a_loop_needs_2_to_300_frames(int frames)
    {
        Assert.Equal(ErrorCode.E03, TestData.Fails(() => TestData.NewLoop(TestData.NewDataset(), frames)).Code);
    }

    [Theory]
    [MemberData(nameof(PermittedActionCases))]
    public void Who_may_do_what_follows_the_table_of_LLD_6_3(LoopStatus status, Role role, LoopAction[] expected)
    {
        Assert.Equal(expected.Order(), CineLoop.PermittedActions(status, role).Order());
    }

    [Fact]
    public void The_annotator_opens_the_loop_and_can_then_edit_it()
    {
        var s = TestData.LoopInTask();

        s.Loop.Open(s.Annotator, s.Task);
        Assert.Equal(LoopStatus.InProgress, s.Loop.Status);
        Assert.True(s.Loop.CanEdit(s.Annotator, s.Task));
        s.Loop.EnsureEditableBy(s.Annotator, s.Task);

        s.Loop.Open(s.Annotator, s.Task); // opening again changes nothing
        Assert.Equal(LoopStatus.InProgress, s.Loop.Status);
    }

    [Fact]
    public void UT03_only_the_tasks_annotator_can_open_and_edit_the_loop()
    {
        var s = TestData.LoopInTask();
        var other = TestData.NewAnnotator("other");

        AssertForbidden(() => s.Loop.Open(s.Manager, s.Task));
        AssertForbidden(() => s.Loop.Open(other, s.Task));
        s.Loop.Open(s.Annotator, s.Task);
        AssertForbidden(() => s.Loop.EnsureEditableBy(other, s.Task));
        Assert.False(s.Loop.CanEdit(other, s.Task));
    }

    [Fact]
    public void UT01_a_suspended_annotator_cannot_act()
    {
        var s = TestData.LoopInTask();
        s.Annotator.Suspend();

        AssertForbidden(() => s.Loop.Open(s.Annotator, s.Task));
    }

    [Fact]
    public void SH01_submitting_writes_version_1_and_makes_the_working_set_read_only()
    {
        var s = Opened();

        var v1 = s.Loop.Submit(s.Annotator, s.Task, Now);

        Assert.Equal((1, VersionKind.Submitted, LoopStatus.UnderReview), (v1.Number, v1.Kind, s.Loop.Status));
        Assert.Equal($"loops/{s.Loop.Id}/versions/v1/manifest.json", v1.ManifestPath);
        Assert.False(s.Loop.CanEdit(s.Annotator, s.Task));
        var error = TestData.Fails(() => s.Loop.EnsureEditableBy(s.Annotator, s.Task));
        Assert.Equal((ErrorCode.E09, "This cine loop is read-only."), (error.Code, error.Message));
    }

    [Fact]
    public void The_tasks_annotator_checks_the_flags_and_a_manager_returns_or_approves()
    {
        var s = Submitted();

        s.Loop.EnsureReviewableBy(s.Annotator, s.Task);
        AssertForbidden(() => s.Loop.EnsureReviewableBy(s.Manager, s.Task));
        AssertForbidden(() => s.Loop.EnsureReviewableBy(TestData.NewAnnotator("other"), s.Task));
        AssertForbidden(() => s.Loop.Approve(s.Annotator, s.Task, Now));
        AssertForbidden(() => s.Loop.Return(s.Annotator, s.Task, Reason, Now));
        AssertForbidden(() => s.Loop.Submit(s.Manager, s.Task, Now));
    }

    [Fact]
    public void A_suspended_manager_cannot_approve()
    {
        var s = Submitted();
        s.Manager.Suspend();

        AssertForbidden(() => s.Loop.Approve(s.Manager, s.Task, Now));
    }

    [Fact]
    public void A_return_needs_a_reason_of_10_to_1000_characters_and_writes_no_version()
    {
        var s = Submitted();

        TestData.Fails(() => s.Loop.Return(s.Manager, s.Task, "too short", Now));
        TestData.Fails(() => s.Loop.Return(s.Manager, s.Task, new string('x', 1001), Now));
        Assert.Equal(LoopStatus.UnderReview, s.Loop.Status);

        var loopReturn = s.Loop.Return(s.Manager, s.Task, Reason, Now);

        Assert.Equal((LoopStatus.ReturnedForCorrection, 1, 1), (s.Loop.Status, s.Loop.LatestVersion, loopReturn.VersionNumber));
        AssertConflict(() => s.Loop.EnsureEditableBy(s.Annotator, s.Task)); // reopen first
    }

    [Fact]
    public void NF04_submit_return_resubmit_and_approve_write_versions_1_2_and_3()
    {
        var s = Submitted();
        s.Loop.Return(s.Manager, s.Task, Reason, Now);

        s.Loop.Reopen(s.Annotator, s.Task);
        s.Loop.EnsureEditableBy(s.Annotator, s.Task);
        var v2 = s.Loop.Submit(s.Annotator, s.Task, Now);
        var v3 = s.Loop.Approve(s.Manager, s.Task, Now);

        Assert.Equal((2, VersionKind.Submitted), (v2.Number, v2.Kind));
        Assert.Equal((3, VersionKind.Approved, 2), (v3.Number, v3.Kind, v3.BasedOnNumber));
        Assert.Equal((LoopStatus.Approved, 3), (s.Loop.Status, s.Loop.LatestVersion));
    }

    [Fact]
    public void NF04_an_approved_loop_is_final()
    {
        var s = Submitted();
        s.Loop.Approve(s.Manager, s.Task, Now);

        Assert.Equal(ErrorCode.E09, TestData.Fails(() => s.Loop.EnsureEditableBy(s.Annotator, s.Task)).Code);
        AssertConflict(() => s.Loop.Reopen(s.Annotator, s.Task));
        AssertConflict(() => s.Loop.Submit(s.Annotator, s.Task, Now));
        AssertConflict(() => s.Loop.Approve(s.Manager, s.Task, Now));
        AssertConflict(() => s.Loop.Return(s.Manager, s.Task, Reason, Now));
        AssertConflict(() => s.Loop.EnsureReviewableBy(s.Annotator, s.Task));
    }

    [Fact]
    public void Actions_in_the_wrong_status_are_refused_with_the_reason()
    {
        var s = TestData.LoopInTask();
        AssertConflict(() => s.Loop.Submit(s.Annotator, s.Task, Now));
        AssertConflict(() => s.Loop.EnsureEditableBy(s.Annotator, s.Task));

        s.Loop.Open(s.Annotator, s.Task);
        AssertConflict(() => s.Loop.Approve(s.Manager, s.Task, Now));
        AssertConflict(() => s.Loop.Reopen(s.Annotator, s.Task));

        s.Loop.Submit(s.Annotator, s.Task, Now);
        AssertConflict(() => s.Loop.Open(s.Annotator, s.Task));
        var error = TestData.Fails(() => s.Loop.Submit(s.Annotator, s.Task, Now));
        Assert.Equal("A cine loop that is Under review cannot be submitted.", error.Message);
    }

    [Fact]
    public void DC02_a_loop_joins_one_task_of_its_own_dataset_before_it_is_opened()
    {
        var s = TestData.LoopInTask();
        var otherDataset = TestData.NewDataset("Other");
        var otherTask = AnnotationTask.Create(
            otherDataset, "Other", TargetStructure.LVCavity, AnnotationType.Mask, s.Annotator, Now);
        var secondTask = AnnotationTask.Create(
            s.Dataset, "Second", TargetStructure.Myocardium, AnnotationType.Mask, s.Annotator, Now);

        TestData.Fails(() => s.Loop.AssignTo(otherTask));
        TestData.Fails(() => s.Loop.AssignTo(secondTask));
        s.Loop.AssignTo(s.Task); // the same task again changes nothing
        Assert.Equal(s.Task.Id, s.Loop.TaskId);
    }

    private static Setup Opened()
    {
        var s = TestData.LoopInTask();
        s.Loop.Open(s.Annotator, s.Task);
        return s;
    }

    private static Setup Submitted()
    {
        var s = Opened();
        s.Loop.Submit(s.Annotator, s.Task, Now);
        return s;
    }

    private static void AssertForbidden(Action action)
    {
        var error = TestData.Fails(action);
        Assert.Equal((ErrorCode.E02, ErrorKind.Forbidden), (error.Code, error.Kind));
        Assert.Equal("Your role cannot perform this action.", error.Message);
    }

    private static void AssertConflict(Action action) => Assert.Equal(ErrorKind.Conflict, TestData.Fails(action).Kind);
}
