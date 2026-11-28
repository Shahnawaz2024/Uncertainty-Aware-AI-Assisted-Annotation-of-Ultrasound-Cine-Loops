using EchoWave.Domain;
using EchoWave.Domain.Entities;

namespace EchoWave.Tests;

/// <summary>Validation rules of LLD 9.4 on tasks, datasets, annotations, ROI boxes, masks and accounts.</summary>
public class EntityTests
{
    private static readonly DateTimeOffset Now = TestData.Now;

    [Fact]
    public void UT02_a_task_needs_an_active_annotator_and_a_different_active_reviewer()
    {
        var dataset = TestData.NewDataset();
        var annotator = TestData.NewAnnotator();
        var reviewer = TestData.NewReviewer();

        var task = AnnotationTask.Create(dataset, "LV cavity", TargetStructure.LVCavity, AnnotationType.Mask, annotator, reviewer, Now);
        Assert.Equal(AnnotationTaskStatus.Pending, task.Status);

        TestData.Fails(() => AnnotationTask.Create(
            dataset, "Same person", TargetStructure.LVCavity, AnnotationType.Mask, annotator, annotator, Now));
        TestData.Fails(() => AnnotationTask.Create(
            dataset, "No reviewer", TargetStructure.LVCavity, AnnotationType.Mask, annotator, TestData.NewAnnotator("second"), Now));
        reviewer.Suspend();
        TestData.Fails(() => AnnotationTask.Create(
            dataset, "Suspended reviewer", TargetStructure.LVCavity, AnnotationType.Mask, annotator, reviewer, Now));
    }

    [Fact]
    public void A_task_override_is_a_valid_threshold()
    {
        TestData.Fails(() => AnnotationTask.Create(
            TestData.NewDataset(), "LV cavity", TargetStructure.LVCavity, AnnotationType.Mask,
            TestData.NewAnnotator(), TestData.NewReviewer(), Now, thresholdOverride: 1.5));
    }

    [Fact]
    public void DC03_a_task_completes_when_all_its_loops_are_approved()
    {
        var task = TestData.LoopInTask().Task;

        task.UpdateStatus([LoopStatus.NotStarted, LoopStatus.NotStarted]);
        Assert.Equal(AnnotationTaskStatus.Pending, task.Status);
        task.UpdateStatus([LoopStatus.InProgress, LoopStatus.NotStarted]);
        Assert.Equal(AnnotationTaskStatus.InProgress, task.Status);
        task.UpdateStatus([LoopStatus.Approved, LoopStatus.Approved]);
        Assert.Equal(AnnotationTaskStatus.Completed, task.Status);
    }

    [Fact]
    public void AN02_an_roi_box_task_does_not_propagate()
    {
        var task = AnnotationTask.Create(
            TestData.NewDataset(), "ROI", TargetStructure.LVCavity, AnnotationType.RoiBox, TestData.NewAnnotator(), TestData.NewReviewer(), Now);

        Assert.False(task.UsesPropagation);
    }

    [Fact]
    public void A_dataset_keeps_one_threshold_per_structure_and_at_least_two_anchors()
    {
        var dataset = TestData.NewDataset();
        Assert.All(Enum.GetValues<TargetStructure>(), structure => Assert.Equal(0.80, dataset.ThresholdFor(structure)));

        dataset.SetThreshold(TargetStructure.Myocardium, 0.70);

        Assert.Equal((0.70, 0.80), (dataset.ThresholdFor(TargetStructure.Myocardium), dataset.ThresholdFor(TargetStructure.LVCavity)));
        TestData.Fails(() => dataset.SetThreshold(TargetStructure.LeftAtrium, 0));
        TestData.Fails(() => dataset.SetMinimumAnchors(1));
    }

    [Fact]
    public void AN03_every_save_adds_a_revision_and_keeps_the_earlier_ones()
    {
        var annotation = new Annotation(Guid.NewGuid(), 0, AnnotationScope.Working);
        var author = Guid.NewGuid();

        var first = annotation.SaveMask(RevisionOrigin.Manual, "loops/x/masks/0/r0001.png", TestData.Hash, author, null, Now);
        var second = annotation.SaveMask(RevisionOrigin.Manual, "loops/x/masks/0/r0002.png", TestData.Hash, author, null, Now);

        Assert.Equal((1, 2, 2), (first.RevisionNo, second.RevisionNo, annotation.CurrentRevisionNo));
        Assert.Same(second, annotation.Current);
        Assert.Equal("loops/x/masks/0/r0001.png", annotation.Revisions[0].MaskPath);
    }

    [Fact]
    public void SH03_a_revision_names_its_author_or_the_model_that_made_it()
    {
        var annotation = new Annotation(Guid.NewGuid(), 5, AnnotationScope.Working);

        TestData.Fails(() => annotation.SaveMask(RevisionOrigin.Propagated, "m.png", TestData.Hash, Guid.NewGuid(), null, Now));
        TestData.Fails(() => annotation.SaveMask(RevisionOrigin.Manual, "m.png", TestData.Hash, null, null, Now));
        var propagated = annotation.SaveMask(RevisionOrigin.Propagated, "m.png", TestData.Hash, null, Guid.NewGuid(), Now);

        Assert.Equal((RevisionOrigin.Propagated, null), (propagated.Origin, propagated.AuthorId));
    }

    [Fact]
    public void Review_revisions_belong_to_a_submitted_version_and_are_never_manual()
    {
        TestData.Fails(() => new Annotation(Guid.NewGuid(), 8, AnnotationScope.Review));
        TestData.Fails(() => new Annotation(Guid.NewGuid(), 8, AnnotationScope.Working, versionNumber: 1));
        var review = new Annotation(Guid.NewGuid(), 8, AnnotationScope.Review, versionNumber: 1);

        TestData.Fails(() => review.SaveMask(RevisionOrigin.Manual, "m.png", TestData.Hash, Guid.NewGuid(), null, Now));
        review.SaveMask(RevisionOrigin.ExpertCorrected, "m.png", TestData.Hash, Guid.NewGuid(), null, Now);
    }

    [Theory]
    [InlineData(10, 10, 3, 20)] // narrower than 4 px
    [InlineData(-1, 10, 20, 20)] // starts left of the frame
    [InlineData(620, 10, 20, 20)] // runs past the right edge of a 630 px frame
    public void AN02_an_roi_box_is_at_least_4_px_and_inside_the_frame(int x, int y, int width, int height)
    {
        var annotation = new Annotation(Guid.NewGuid(), 0, AnnotationScope.Working);

        var error = TestData.Fails(() =>
            annotation.SaveRoiBox(new RoiBox(x, y, width, height), 630, 519, RevisionOrigin.Manual, Guid.NewGuid(), Now));

        Assert.Equal((ErrorCode.E04, "The annotation is empty or incomplete."), (error.Code, error.Message));
    }

    [Fact]
    public void E04_a_mask_has_the_frame_size_only_0_and_255_and_something_drawn()
    {
        Assert.Equal(ErrorCode.E04, TestData.Fails(() => MaskRules.EnsureValid(256, 256, 630, 519, true, 100)).Code);
        Assert.Equal(ErrorCode.E04, TestData.Fails(() => MaskRules.EnsureValid(630, 519, 630, 519, false, 100)).Code);
        Assert.Equal(ErrorCode.E04, TestData.Fails(() => MaskRules.EnsureValid(630, 519, 630, 519, true, 0)).Code);
        MaskRules.EnsureValid(630, 519, 630, 519, true, 100);
    }

    [Fact]
    public void UT01_usernames_are_case_insensitive_and_a_suspended_account_is_inactive()
    {
        var user = new User("Annotator.One", "Annotator One", Role.Annotator, "hash", Now);
        Assert.Equal("annotator.one", user.Username);

        user.Suspend();
        Assert.False(user.IsActive);
        user.Reinstate();
        Assert.True(user.IsActive);
    }
}
