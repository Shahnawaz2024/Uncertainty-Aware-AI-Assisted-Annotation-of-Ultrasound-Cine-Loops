using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Quality;

namespace EchoWave.Tests;

/// <summary>The reliability score and flag rules of LLD 3.2, with the values of TC-EW-QA01 and TC-EW-QA04.</summary>
public class ReliabilityTests
{
    private const double Threshold = 0.80;

    [Fact]
    public void QA01_uncertainty_and_agreement_give_the_weighted_score()
    {
        var assessment = Reliability.Assess(uncertainty: 0.10, agreement: 0.66, emptyMask: false, Threshold, Reliability.LldWeight);

        AssertScore(0.78, assessment.Score); // 0.5 x 0.90 + 0.5 x 0.66
        Assert.True(assessment.IsFlagged);
        Assert.Equal(FlagReason.LowAgreement, assessment.Reason); // A = 0.66 is weaker than 1 - U = 0.90
    }

    [Fact]
    public void The_calibrated_default_weight_scores_by_agreement_alone()
    {
        Assert.Equal(0.0, Reliability.StartingWeight); // DECISIONS 33
        var assessment = Reliability.Assess(uncertainty: 0.40, agreement: 0.75, emptyMask: false, Threshold);

        AssertScore(0.75, assessment.Score); // R = A; U = 0.40 does not lower it
        Assert.True(assessment.IsFlagged);
        Assert.Equal(FlagReason.LowAgreement, assessment.Reason); // U is not part of R, so it is never the reason
        Assert.False(Reliability.Assess(uncertainty: 0.40, agreement: 0.85, emptyMask: false, Threshold).IsFlagged);
    }

    [Fact]
    public void QA01_without_agreement_the_score_is_one_minus_the_uncertainty()
    {
        var assessment = Reliability.Assess(uncertainty: 0.10, agreement: null, emptyMask: false, Threshold);

        AssertScore(0.90, assessment.Score);
        Assert.False(assessment.IsFlagged);
        Assert.Equal(FlagReason.AgreementUnavailable, assessment.Reason);
    }

    [Theory]
    [InlineData(0.79, true)]
    [InlineData(0.80, false)]
    [InlineData(0.85, false)]
    public void QA04_a_frame_is_flagged_only_strictly_below_the_threshold(double score, bool flagged)
    {
        Assert.Equal(flagged, Reliability.IsFlagged(score, Threshold));
    }

    [Theory]
    [InlineData(0.21, 0.79, true)]
    [InlineData(0.20, 0.80, false)]
    [InlineData(0.15, 0.85, false)]
    public void QA04_computed_scores_meet_the_threshold_exactly(double uncertainty, double score, bool flagged)
    {
        var assessment = Reliability.Assess(uncertainty, agreement: null, emptyMask: false, Threshold);

        AssertScore(score, assessment.Score);
        Assert.Equal(flagged, assessment.IsFlagged);
    }

    [Fact]
    public void Without_uncertainty_the_score_is_the_agreement()
    {
        var assessment = Reliability.Assess(uncertainty: null, agreement: 0.70, emptyMask: false, Threshold);

        AssertScore(0.70, assessment.Score);
        Assert.True(assessment.IsFlagged);
        Assert.Equal(FlagReason.UncertaintyUnavailable, assessment.Reason);
    }

    [Fact]
    public void Without_either_part_there_is_no_score_and_the_frame_is_always_flagged()
    {
        var assessment = Reliability.Assess(uncertainty: null, agreement: null, emptyMask: false, Threshold);

        Assert.Null(assessment.Score);
        Assert.True(assessment.IsFlagged);
        Assert.Equal(FlagReason.ScoreUnavailable, assessment.Reason);
    }

    [Fact]
    public void An_empty_mask_scores_zero_and_is_flagged()
    {
        var assessment = Reliability.Assess(uncertainty: 0.05, agreement: 0.95, emptyMask: true, Threshold);

        AssertScore(0.0, assessment.Score);
        Assert.True(assessment.IsFlagged);
        Assert.Equal(FlagReason.EmptyMask, assessment.Reason);
    }

    [Theory]
    [InlineData(0.40, 0.95, FlagReason.HighUncertainty)] // 1 - U = 0.60 is the weaker part
    [InlineData(0.05, 0.50, FlagReason.LowAgreement)] // A = 0.50 is the weaker part
    [InlineData(0.30, 0.70, FlagReason.HighUncertainty)] // a tie counts as uncertainty
    public void QA02_a_flagged_frame_names_the_weaker_part(double uncertainty, double agreement, FlagReason reason)
    {
        var assessment = Reliability.Assess(uncertainty, agreement, emptyMask: false, Threshold, Reliability.LldWeight);

        Assert.True(assessment.IsFlagged);
        Assert.Equal(reason, assessment.Reason);
    }

    [Fact]
    public void An_unflagged_frame_with_both_parts_has_no_reason()
    {
        var assessment = Reliability.Assess(uncertainty: 0.05, agreement: 0.95, emptyMask: false, Threshold);

        Assert.False(assessment.IsFlagged);
        Assert.Null(assessment.Reason);
    }

    [Fact]
    public void The_weight_moves_the_score_between_uncertainty_and_agreement()
    {
        AssertScore(0.90, Reliability.Score(0.10, 0.66, emptyMask: false, weight: 1));
        AssertScore(0.66, Reliability.Score(0.10, 0.66, emptyMask: false, weight: 0));
        Assert.Equal(FlagReason.HighUncertainty, Reliability.Assess(0.30, 0.50, emptyMask: false, Threshold, weight: 1).Reason);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    [InlineData(-0.1)]
    [InlineData(1.2)]
    [InlineData(double.NaN)]
    public void A_threshold_lies_strictly_between_0_and_1(double threshold)
    {
        Assert.Equal(ErrorCode.Validation, TestData.Fails(() => Reliability.ValidateThreshold(threshold)).Code);
    }

    [Fact]
    public void Uncertainty_and_agreement_lie_between_0_and_1()
    {
        TestData.Fails(() => Reliability.Score(1.2, null, emptyMask: false));
        TestData.Fails(() => Reliability.Score(null, -0.1, emptyMask: false));
    }

    [Fact]
    public void QA02_the_task_override_wins_over_the_dataset_threshold_for_its_structure()
    {
        var dataset = TestData.NewDataset();
        dataset.SetThreshold(TargetStructure.Myocardium, 0.70);
        var task = AnnotationTask.Create(
            dataset, "Myocardium", TargetStructure.Myocardium, AnnotationType.Mask, TestData.NewAnnotator(), TestData.NewReviewer(), TestData.Now);

        Assert.Equal(0.70, task.EffectiveThreshold(dataset));
        task.OverrideThreshold(0.65);
        Assert.Equal(0.65, task.EffectiveThreshold(dataset));
    }

    [Fact]
    public void A_stretch_with_one_flagged_frame_is_flagged_as_a_whole_and_keeps_its_scores()
    {
        var stretch = new[]
        {
            Reliability.Assess(uncertainty: 0.40, agreement: 0.86, emptyMask: false, Threshold),
            Reliability.Assess(uncertainty: 0.40, agreement: 0.79, emptyMask: false, Threshold),
            Reliability.Assess(uncertainty: 0.40, agreement: 0.90, emptyMask: false, Threshold),
        };

        var assessed = Reliability.AssessStretch(stretch);

        Assert.All(assessed, frame => Assert.True(frame.IsFlagged));
        Assert.Equal([FlagReason.WeakStretch, FlagReason.LowAgreement, FlagReason.WeakStretch], assessed.Select(f => f.Reason!.Value));
        Assert.Equal(stretch.Select(f => f.Score), assessed.Select(f => f.Score));
    }

    [Fact]
    public void A_stretch_with_no_flagged_frame_is_unchanged()
    {
        var stretch = new[]
        {
            Reliability.Assess(uncertainty: 0.40, agreement: 0.86, emptyMask: false, Threshold),
            Reliability.Assess(uncertainty: 0.10, agreement: null, emptyMask: false, Threshold),
        };

        var assessed = Reliability.AssessStretch(stretch);

        Assert.Equal(stretch, assessed);
        Assert.Equal(FlagReason.AgreementUnavailable, assessed[1].Reason); // a missing part is still named
    }

    [Fact]
    public void An_empty_mask_or_a_missing_score_flags_its_stretch_too()
    {
        var empty = Reliability.AssessStretch(
        [
            Reliability.Assess(0.40, 0.90, emptyMask: false, Threshold),
            Reliability.Assess(0.40, 0.90, emptyMask: true, Threshold),
        ]);
        var unscored = Reliability.AssessStretch(
        [
            Reliability.Assess(null, null, emptyMask: false, Threshold),
            Reliability.Assess(0.40, 0.90, emptyMask: false, Threshold),
        ]);

        Assert.Equal([FlagReason.WeakStretch, FlagReason.EmptyMask], empty.Select(f => f.Reason!.Value));
        Assert.Equal([FlagReason.ScoreUnavailable, FlagReason.WeakStretch], unscored.Select(f => f.Reason!.Value));
    }

    [Fact]
    public void Frame_results_of_one_stretch_are_flagged_together()
    {
        var job = Guid.NewGuid();
        FrameResult Result(int frame, double agreement) => new(
            job, frame, FusionMethod.BidirectionalOpticalFlow, $"loops/x/jobs/y/fused/{frame:000000}.png", null, null,
            uncertainty: 0.40, agreement, emptyMask: false, Threshold);
        var stretch = new[] { Result(1, 0.85), Result(2, 0.78), Result(3, 0.85) };

        FrameResult.FlagStretch(stretch);

        Assert.All(stretch, r => Assert.True(r.IsFlagged));
        Assert.Equal([FlagReason.WeakStretch, FlagReason.LowAgreement, FlagReason.WeakStretch], stretch.Select(r => r.FlagReason!.Value));
        AssertScore(0.85, stretch[0].Score);
    }

    [Fact]
    public void Frames_scored_without_agreement_keep_their_own_flags()
    {
        var job = Guid.NewGuid();
        FrameResult Result(int frame, double uncertainty) => new(
            job, frame, FusionMethod.Independent, $"loops/x/jobs/y/fused/{frame:000000}.png", null, null,
            uncertainty, agreement: null, emptyMask: false, Threshold);
        var stretch = new[] { Result(1, 0.10), Result(2, 0.45), Result(3, 0.10) }; // R = 0.90, 0.55, 0.90

        FrameResult.FlagStretch(stretch);

        Assert.Equal([false, true, false], stretch.Select(r => r.IsFlagged));
    }

    private static void AssertScore(double expected, double? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected, actual.Value, precision: 6);
    }
}
