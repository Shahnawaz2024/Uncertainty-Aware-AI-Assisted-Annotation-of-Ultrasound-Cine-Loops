namespace EchoWave.Domain.Quality;

/// <summary>A propagated frame's score R, whether it is flagged for review, and why.</summary>
public readonly record struct FrameAssessment(double? Score, bool IsFlagged, FlagReason? Reason);

/// <summary>The reliability score R and the flag rule of LLD 3.2.</summary>
public static class Reliability
{
    /// <summary>
    /// The weight w of uncertainty against agreement. LLD 3.2 starts at 0.5; the anchor-tracking calibration on CAMUS
    /// validation patients 401-450 chose 0 (R = A when A exists), because every share given to U made R rank frames
    /// worse (DECISIONS 33). U still scores frames without an agreement value.
    /// </summary>
    public const double StartingWeight = 0.0;

    /// <summary>The weight LLD 3.2 starts from, kept for its worked examples (TC-EW-QA01).</summary>
    public const double LldWeight = 0.5;

    /// <summary>The starting threshold. A dataset stores one per structure, and a task may override it.</summary>
    public const double StartingThreshold = 0.80;

    /// <summary>
    /// R from the normalised uncertainty U and the forward-backward agreement A (both 0 to 1).
    /// Both available: w(1 - U) + (1 - w)A. No A: 1 - U. No U: A. Neither: no score. An empty mask scores 0.
    /// </summary>
    public static double? Score(double? uncertainty, double? agreement, bool emptyMask, double weight = StartingWeight)
    {
        Check(uncertainty, agreement, weight);
        if (emptyMask)
        {
            return 0;
        }

        return (uncertainty, agreement) switch
        {
            ({ } u, { } a) => Round((weight * (1 - u)) + ((1 - weight) * a)),
            ({ } u, null) => Round(1 - u),
            (null, { } a) => Round(a),
            _ => null,
        };
    }

    /// <summary>Flagged when R is strictly below the threshold, and always when there is no score (TC-EW-QA04).</summary>
    public static bool IsFlagged(double? score, double threshold)
    {
        ValidateThreshold(threshold);
        return score is not { } value || value < threshold;
    }

    /// <summary>
    /// Score, flag and reason. A missing part of the score is named whether or not the frame is flagged
    /// (TC-EW-QA01 shows "Agreement unavailable" next to R = 0.90). With both parts, a flagged frame's reason
    /// is the weaker part (a tie counts as high uncertainty) and an unflagged frame has no reason. When the weight
    /// leaves one part out of R (w = 0 or 1), the reason is the part R is made of.
    /// </summary>
    public static FrameAssessment Assess(
        double? uncertainty,
        double? agreement,
        bool emptyMask,
        double threshold,
        double weight = StartingWeight)
    {
        var score = Score(uncertainty, agreement, emptyMask, weight);
        var flagged = IsFlagged(score, threshold);
        FlagReason? reason = (emptyMask, uncertainty, agreement) switch
        {
            (true, _, _) => FlagReason.EmptyMask,
            (_, null, null) => FlagReason.ScoreUnavailable,
            (_, not null, null) => FlagReason.AgreementUnavailable,
            (_, null, not null) => FlagReason.UncertaintyUnavailable,
            (_, not null, not null) when flagged && weight == 0 => FlagReason.LowAgreement,
            (_, not null, not null) when flagged && weight == 1 => FlagReason.HighUncertainty,
            (_, { } u, { } a) when flagged => 1 - u <= a ? FlagReason.HighUncertainty : FlagReason.LowAgreement,
            _ => null,
        };
        return new FrameAssessment(score, flagged, reason);
    }

    /// <summary>
    /// The stretch rule (DECISIONS 34): the untrusted frames between two trusted frames are flagged together. When any of
    /// them is flagged, every other one is flagged too, with the reason <see cref="FlagReason.WeakStretch"/>; its own
    /// score is kept. R = A is set by the pair of trusted frames a stretch is tracked from, so it barely changes inside a
    /// stretch and cannot single out one frame (on CAMUS 94-99% of A's variance lies between loops); flagging a stretch
    /// as a whole says what the score can actually tell the reviewer.
    /// </summary>
    public static IReadOnlyList<FrameAssessment> AssessStretch(IReadOnlyList<FrameAssessment> stretch)
    {
        ArgumentNullException.ThrowIfNull(stretch);
        if (!stretch.Any(frame => frame.IsFlagged))
        {
            return stretch;
        }

        return stretch.Select(frame => frame.IsFlagged ? frame : frame with { IsFlagged = true, Reason = FlagReason.WeakStretch }).ToList();
    }

    /// <summary>A threshold is greater than 0 and less than 1 (LLD 9.4).</summary>
    public static void ValidateThreshold(double threshold)
    {
        if (double.IsNaN(threshold) || threshold <= 0 || threshold >= 1)
        {
            throw DomainException.Invalid("A reliability threshold must be greater than 0 and less than 1.");
        }
    }

    // R keeps 6 decimals, so 1 - 0.20 is exactly 0.80 and is not flagged at a threshold of 0.80.
    private static double Round(double value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);

    private static void Check(double? uncertainty, double? agreement, double weight)
    {
        if (uncertainty is { } u)
        {
            Guard.Unit(u, "The uncertainty U");
        }

        if (agreement is { } a)
        {
            Guard.Unit(a, "The agreement A");
        }

        Guard.Unit(weight, "The weight w");
    }
}
