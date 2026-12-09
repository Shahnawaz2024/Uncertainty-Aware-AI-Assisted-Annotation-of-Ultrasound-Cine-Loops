namespace EchoWaveFrontend;

public enum UserRole
{
    Manager,
    Annotator,
    ExpertReviewer
}

public sealed record ErrorBody(string Code, string Message, Dictionary<string, object?> Details);
public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt, UserView User);
public sealed record UserView(Guid Id, string Username, string DisplayName, UserRole Role, bool IsSuspended);

public sealed record DatasetView(
    Guid Id,
    string Name,
    string? Description,
    double LVCavityThreshold,
    double MyocardiumThreshold,
    double LeftAtriumThreshold,
    int MinimumAnchors,
    DateTimeOffset CreatedAt);

public sealed record TaskView(
    Guid Id,
    Guid DatasetId,
    string Name,
    string TargetStructure,
    string AnnotationType,
    double? ThresholdOverride,
    double EffectiveThreshold,
    Guid AnnotatorId,
    Guid ReviewerId,
    string Status,
    DateOnly? DueDate,
    IReadOnlyList<Guid> LoopIds);

public sealed record LoopView(
    Guid Id,
    Guid DatasetId,
    Guid? TaskId,
    string Name,
    int FrameCount,
    int Width,
    int Height,
    double? FrameRate,
    string Status,
    int LatestVersion,
    IReadOnlyList<int> Anchors);

public sealed record MaskView(int RevisionNo, string Origin, bool IsOutOfDate);
public sealed record ScoreView(Guid JobId, double? Uncertainty, double? Agreement, double? Score, bool IsFlagged, string? FlagReason);
public sealed record FrameView(int Index, bool IsAnchor, MaskView? Mask, ScoreView? Result);
public sealed record SavedMask(int FrameIndex, int RevisionNo);
/// <summary>An interval of a job; FramesDone counts its inner frames the model has finished, in frame order.</summary>
public sealed record IntervalView(int Start, int End, string Status, string? Error, int FramesDone = 0, int FramesTotal = 0, bool TrustedStart = true, bool TrustedEnd = true)
{
    /// <summary>The frames the model fills in, in order: all of them except the trusted ends (DECISIONS 36).</summary>
    public IReadOnlyList<int> FramesToFill => Enumerable.Range(Start, End - Start + 1)
        .Where(frame => !(frame == Start && TrustedStart) && !(frame == End && TrustedEnd)).ToList();
}
public sealed record JobView(
    Guid Id,
    Guid LoopId,
    string Purpose,
    string Status,
    int IntervalsDone,
    int IntervalsTotal,
    bool CancelRequested,
    IReadOnlyList<IntervalView> Intervals,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int FramesDone = 0,
    int FramesTotal = 0);
public sealed record VersionView(int Number, string Kind, int? BasedOn, PersonView CreatedBy, DateTimeOffset CreatedAt, int FrameCount);
public sealed record PersonView(Guid Id, string DisplayName);
public sealed record ReviewCheck(string Check, string Status, string Message, IReadOnlyList<int> Frames);
public sealed record ReviewCompleteness(string Status, int? Version, IReadOnlyList<ReviewCheck> Checks, bool CanSubmit, bool CanApprove);
public sealed record AnchorSuggestions(IReadOnlyList<int> Proposed);
public sealed record ReturnedReview(Guid Id, int Version, string Reason);
public sealed record ExportJob(Guid Id, string Status, string? Error);
public sealed record InferenceStatus(string ModelId, string ModelVersion, string Device, bool Ready);
public sealed record ReviewFrameView(
    int Index,
    bool IsAnchor,
    bool IsTrusted,
    string Origin,
    string Scope,
    int RevisionNo,
    double? Uncertainty,
    double? Agreement,
    double? Score,
    bool IsFlagged,
    string? FlagReason,
    string? Decision,
    PersonView? DecidedBy,
    DateTimeOffset? DecidedAt);
public sealed record ReviewQueueView(
    Guid LoopId,
    int Version,
    int Reviewed,
    int ToReview,
    IReadOnlyList<ReviewFrameView> Pending,
    IReadOnlyList<ReviewFrameView> Frames,
    JobView? ActiveJob);
public sealed record DecisionView(
    int FrameIndex,
    string Decision,
    bool IsTrusted,
    PersonView DecidedBy,
    DateTimeOffset DecidedAt,
    int? RevisionNo,
    int Reviewed,
    int ToReview);

public sealed record ReviewerLoopRow(
    Guid LoopId,
    Guid TaskId,
    string Task,
    string Case,
    string Version,
    int Flagged,
    string Progress,
    string Status);

public sealed record EvaluationSummary(
    DateTimeOffset GeneratedAt,
    EvaluationDataset Dataset,
    EvaluationModel Model,
    string EvaluationDevice,
    IReadOnlyList<EndpointMetric> EndpointMetrics,
    IReadOnlyList<PropagationMetric> PropagationMetrics,
    PropagationOverall PropagationOverall,
    IReadOnlyList<CalibrationMetric> Calibration,
    EvaluationTiming Timing,
    ReviewDemoMetric ReviewDemo,
    TemporalCalibration? TemporalCalibration = null,
    RobustnessReport? Robustness = null,
    IReadOnlyList<SegmentationMetric>? SegmentationMetrics = null,
    ExpertEndpointsReport? ExpertEndpoints = null);

// Structure-wise (pixel, mean ± SD over images) and lesion-wise (connected regions, BraTS matching) metrics on the test
// patients; null until detailed_metrics.py has run.
public sealed record MeanSd(double Mean, double Sd)
{
    public override string ToString() => $"{Mean:0.000} ± {Sd:0.000}";
}
public sealed record SegmentationMetric(string Kind, string Set, string Structure, string Display, int Images,
    MeanSd Dice, MeanSd Iou, MeanSd Sensitivity, MeanSd Specificity,
    int ReferenceRegions, int FalsePositiveRegions, int ImagesWithExtraRegions,
    double LesionDice, double LesionIou, double LesionSensitivity, double Detection)
{
    public string DetectionText => $"{100 * Detection:0.0}%";
    public string FalsePositiveText => $"{FalsePositiveRegions} (in {ImagesWithExtraRegions} images)";
}

// The anchor-tracking calibration; null until calibrate_threshold.py --temporal has a complete run.
public sealed record TemporalCalibration(string Method, double Weight, IReadOnlyList<TemporalMetric> Metrics, TemporalOverall? TestOverall = null)
{
    public IEnumerable<TemporalRow> Rows => Metrics.SelectMany(metric => new[]
    {
        new TemporalRow(metric.Display, "Validation", metric.Val),
        new TemporalRow(metric.Display, "Test", metric.Test),
    });
}
public sealed record TemporalMetric(string Structure, string Display, double Threshold, TemporalSplit Val, TemporalSplit Test);
public sealed record TemporalSplit(int Frames, double MeanDice, int Flagged, int Bad, int BadCaught, int Below085, int Below085Caught);
public sealed record TemporalRow(string Display, string Split, TemporalSplit Values)
{
    public string MeanDice => Values.MeanDice.ToString("0.000");
    public string Flagged => $"{Values.Flagged} / {Values.Frames} ({100.0 * Values.Flagged / Values.Frames:0.00}%)";
    public string BadCaught => Values.Bad == 0 ? "No cases" : $"{Values.BadCaught} / {Values.Bad}";
    public string Below085Caught => Values.Below085 == 0 ? "No cases" : $"{Values.Below085Caught} / {Values.Below085}";
}

public sealed record TemporalOverall(int Frames, int Flagged, int Bad, int BadCaught, double? CiLow, double? CiHigh, double MeanDice,
    int? PatientsWithBadMasks = null)
{
    public string CiText => CiLow is null || CiHigh is null ? "" : $"95% CI {100 * CiLow:0}–{100 * CiHigh:0}%";
}

// Baselines and degraded anchors on the test patients (robustness_eval.py); null until it has run.
public sealed record RobustnessReport(int Patients, IReadOnlyList<BaselineMetric> Baselines, IReadOnlyList<DegradedMetric> Degraded);
// CiLow / CiHigh: 95% interval from resampling patients; BadPatients: how many patients the frames below 0.80 come from.
public sealed record StructureDice(double MeanDice, int Bad, double? CiLow = null, double? CiHigh = null, int? BadPatients = null)
{
    public override string ToString() =>
        $"{MeanDice:0.000}" + (CiLow is null || CiHigh is null ? "" : $" ({CiLow:0.000}–{CiHigh:0.000})")
        + $"  [{Bad} below 0.80" + (BadPatients is null ? "]" : $" / {BadPatients} pt]");
}

// Propagation scored against the expert ED/ES masks only (expert_endpoint_eval.py); null until it has run.
public sealed record ExpertEndpointsReport(string Split, IReadOnlyList<BaselineMetric> Methods);
public sealed record BaselineMetric(string Method, string Display, StructureDice LVCavity, StructureDice Myocardium, StructureDice LeftAtrium);
public sealed record DegradedMetric(string Anchors, string Structure, string Display, double AnchorDice, double MeanDice, int Frames, int Flagged, int Bad, int BadCaught, double? CiLow, double? CiHigh, int? BadPatients = null)
{
    public string FlaggedText => $"{Flagged} / {Frames} ({100.0 * Flagged / Frames:0}%)";
    public string CaughtText => Bad == 0 ? "none below 0.80"
        : $"{BadCaught} / {Bad}" + (BadPatients is null ? "" : $" from {BadPatients} pt") + (CiLow is null || CiHigh is null ? "" : $" (95% CI {100 * CiLow:0}–{100 * CiHigh:0}%)");
}

public sealed record EvaluationDataset(
    string Name,
    int TotalPatients,
    IReadOnlyList<string> Views,
    IReadOnlyList<string> Structures,
    IReadOnlyList<DatasetSplitMetric> Splits,
    int TestPatients,
    int TestLoops,
    int TestFrames,
    int PropagatedFramesPerStructure);

public sealed record DatasetSplitMetric(string Name, string Key, string Range, int Patients, int Loops, int SequenceFrames, int EdEsImages, string Use);
public sealed record EvaluationModel(string Id, string Version, string Checkpoint, long Bytes, int SelectedEpoch, double ValidationDiceAtSelection, Dictionary<string, object> Config, string Method);
public sealed record EndpointMetric(string Structure, string Display, int Frames, double DiceMean, double DiceSd, double IouMean, double IouSd);
public sealed record PropagationMetric(string Structure, string Display, int Frames, double VideoDiceMean, double VideoDiceSd, double NiftiDiceMean, double NiftiDiceSd, int BadFrames, int FlaggedFrames, double MeanUncertainty, double MeanReliability,
    double? FlaggedThreshold = null, int? FlaggedAtDefault = null)
{
    // FlaggedFrames is at the validation-selected threshold; older reports without it counted at 0.80.
    public string FlaggedText => FlaggedThreshold is null
        ? $"{FlaggedFrames} / {Frames} at R < 0.80"
        : $"{FlaggedFrames} / {Frames} at R < {FlaggedThreshold:0.000}";
    public string FlaggedAtDefaultText => $"{FlaggedAtDefault ?? FlaggedFrames} / {Frames}";
}
public sealed record PropagationOverall(double OverallVideoDice, int ScoredValues);
public sealed record CalibrationMetric(string Structure, string Display, double Threshold, int TestBadFrames, double? TestCaughtPercent, double TestReviewedPercent,
    int? TestFrames = null, int? TestCaughtFrames = null, int? TestFlaggedFrames = null, int? TestFlaggedAtDefault = null)
{
    public string CaughtText => TestCaughtPercent is null ? "N/A (no bad frames)"
        : TestCaughtFrames is null ? $"{TestCaughtPercent:0}%" : $"{TestCaughtFrames} / {TestBadFrames} ({TestCaughtPercent:0}%)";
    public string FlaggedText => TestFlaggedFrames is null || TestFrames is null
        ? $"{TestReviewedPercent:0.00}%" : $"{TestFlaggedFrames} / {TestFrames} ({TestReviewedPercent:0.00}%)";
    public string FlaggedAtDefaultText => TestFlaggedAtDefault is null || TestFrames is null ? "-" : $"{TestFlaggedAtDefault} / {TestFrames}";
}
public sealed record EvaluationTiming(int Loops, string Meaning, double MeanSeconds, double MedianSeconds, double P95Seconds, double MinSeconds, double MaxSeconds, double TotalMinutes);
public sealed record ReviewDemoMetric(string Scope, int Runs, int PropagatedFrames, int FlaggedFrames, double MeanPropagationSeconds, double MeanDiceBeforeReview, double MeanDiceAfterReview, double MeanDiceImprovement);

public record TaskRow(
    string Name,
    string Id,
    string Annotator,
    string Reviewer,
    string Threshold,
    string Status,
    string Progress);

public record LoopRow(
    string Loop,
    string Progress,
    string Version,
    string Status,
    string Action);

public record LoopDashboardRow(
    Guid Id,
    string Task,
    string Loop,
    string Progress,
    string Version,
    string Status,
    string Action);

public record FlaggedFrame(
    int Frame,
    double Reliability,
    string Reason,
    string Status);

public static class DemoData
{
    public static readonly string[] Datasets =
    {
        "Cardiac A4C",
        "Cardiac A2C",
        "Carotid long axis"
    };

    public static readonly List<TaskRow> Tasks =
    [
        new("Batch 01 — segmentation mask", "task_01", "L. Fatima", "N. More", "0.80", "In progress", "4 of 12 loops approved"),
        new("Batch 02 — segmentation mask", "task_02", "R. Haque", "N. More", "0.85", "Pending", "not started"),
        new("Batch 03 — ROI box", "task_03", "S. Islam", "A. Rahman", "0.75", "Under review", "6 of 8 loops approved"),
        new("Pilot set — segmentation mask", "task_04", "L. Fatima", "N. More", "0.80", "Completed", "6 of 6 loops approved"),
        new("Batch 04 — segmentation mask", "task_05", "R. Haque", "A. Rahman", "0.80", "Returned for correction", "loop_002 sent back")
    ];

    public static readonly List<LoopRow> Loops =
    [
        new("loop_001", "4 anchors · 24 frames", "v2", "Approved", "View"),
        new("loop_002", "needs frame 15 redrawn", "v1", "Returned for correction", "Correct"),
        new("loop_003", "submitted · 3 flagged", "v1", "Under review", "View"),
        new("loop_004", "submitted · 4 flagged", "v1", "Under review", "View"),
        new("loop_005", "2 of 4 anchors annotated", "working", "In progress", "Continue"),
        new("loop_006", "4 anchors proposed", "—", "Not started", "Start")
    ];

    public static readonly List<FlaggedFrame> FlaggedFrames =
    [
        new(12, .68, "high model uncertainty and low forward–backward agreement", "Awaiting review"),
        new(11, .72, "high model uncertainty", "Corrected by you · verified"),
        new(19, .76, "low forward–backward agreement", "Awaiting review"),
        new(5, .79, "low forward–backward agreement", "Awaiting review")
    ];
}
