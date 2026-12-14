using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;

namespace EchoWave.Domain.Anchors;

/// <summary>The anchor rules (LLD 3.2 and 9.4, with DECISIONS 36: anchors may be any frames).</summary>
public static class AnchorRules
{
    /// <summary>At least two anchors, anywhere in the loop.</summary>
    public const int MinimumAnchors = 2;

    /// <summary>Sorted, distinct anchors: at least two, each a frame of the loop.</summary>
    public static IReadOnlyList<int> Validate(int frameCount, IEnumerable<int> anchors)
    {
        if (frameCount < CineLoop.MinFrames)
        {
            throw DomainException.Invalid($"A cine loop needs at least {CineLoop.MinFrames} frames.");
        }

        var sorted = anchors.Distinct().Order().ToList();
        var outside = sorted.Where(anchor => anchor < 0 || anchor >= frameCount).ToList();
        if (outside.Count > 0)
        {
            throw DomainException.Invalid(
                $"Anchors must be frames 0 to {frameCount - 1}.",
                new Dictionary<string, object?> { ["outside"] = outside });
        }

        if (sorted.Count < MinimumAnchors)
        {
            throw DomainException.Invalid($"A cine loop needs at least {MinimumAnchors} anchors.");
        }

        return sorted;
    }

    /// <summary>A proposal stays within 20% of the frames, and never below two: 20 frames allow 4 anchors.</summary>
    public static int MaxProposed(int frameCount) => Math.Max(MinimumAnchors, frameCount / 5);
}

/// <summary>
/// Proposes anchors with an optimal algorithm (DECISIONS 38, after 36 let anchors go anywhere). The inference service
/// (POST /v1/change-scores) gives each frame's change against the previous frame: its share of the loop's change score
/// (optical-flow motion and 1 − SSIM, equal weight; DECISIONS 31) and its motion, the mean optical-flow length in pixels
/// of a 128 x 128 frame.
/// <list type="bullet">
/// <item>Distance: frame f lies D[f] motion pixels from frame 0, D[f] = sum of share x the loop's total motion (frames 1
/// to f), plus a tiny equal step per frame so that still stretches still count frames (<see cref="Distances"/>).</item>
/// <item>Cost of an anchor set: the largest distance from a frame to the anchor it is propagated from. Frames before the
/// first anchor and after the last are tracked from that one anchor; frames between two anchors from the nearer.</item>
/// <item>Positions: for k anchors, the set with the smallest cost, found exactly by dynamic programming; among sets with
/// that cost, the one with the smallest sum of every frame's distance (<see cref="Optimal"/>).</item>
/// <item>Number: the fewest anchors, at least two and at most 20% of the frames, whose cost is within
/// <see cref="MotionBudget"/>. When even the most anchors cannot get there (one frame-to-frame jump is larger than the
/// budget), the fewest that do as well as the most (<see cref="Propose"/>).</item>
/// </list>
/// services/inference/scripts/anchor_dp_eval.py holds the same algorithm and chose the budget on CAMUS validation.
/// </summary>
public static class AnchorProposal
{
    /// <summary>One anchor per this many frames: the count used when there are no change scores (<see cref="Even"/>).</summary>
    public const int FramesPerAnchor = 10;

    /// <summary>
    /// No frame should lie further than this from the anchor it is propagated from, in motion pixels of a 128 x 128 frame.
    /// Chosen on CAMUS validation by a rule fixed beforehand (2.395, rounded; DECISIONS 38). CAMUS half cycles move about
    /// 6.9 motion pixels in all (median), so nearly all of them get 2 anchors; longer or uneven loops get more where they move.
    /// </summary>
    public const double MotionBudget = 2.4;

    private const double Tolerance = 1e-9;

    /// <summary>The earlier rule's anchor count (DECISIONS 36): one per 10 frames, 2 to 20%. Kept as the comparison of
    /// services/inference/scripts/anchor_dp_eval.py; the proposal now takes its count from the motion (DECISIONS 38).</summary>
    public static int Count(int frameCount) =>
        Math.Clamp((int)Math.Ceiling(frameCount / (double)FramesPerAnchor), AnchorRules.MinimumAnchors, AnchorRules.MaxProposed(frameCount));

    /// <summary>The fewest anchors (2 to 20% of the frames) whose largest distance is within the budget (or as small as it can get), placed optimally.</summary>
    public static IReadOnlyList<int> Propose(IReadOnlyList<double> changeScores, IReadOnlyList<double> motion, double budget = MotionBudget)
    {
        var distances = Distances(changeScores, motion);
        var plan = new Plan(distances);
        var most = AnchorRules.MaxProposed(distances.Count);
        var target = Math.Max(budget, plan.Worst(most));
        var k = AnchorRules.MinimumAnchors;
        while (k < most && plan.Worst(k) > target + Tolerance * Math.Max(1.0, target))
        {
            k++;
        }

        var cost = plan.Worst(k);
        return plan.Closest(k, cost + Tolerance * Math.Max(1.0, cost));
    }

    /// <summary>D[f]: the change from frame 0 to frame f in motion pixels, with a tiny equal step per frame.</summary>
    public static IReadOnlyList<double> Distances(IReadOnlyList<double> changeScores, IReadOnlyList<double> motion)
    {
        var count = changeScores.Count;
        if (count < CineLoop.MinFrames)
        {
            throw DomainException.Invalid($"A cine loop needs at least {CineLoop.MinFrames} frames.");
        }

        if (motion.Count != count)
        {
            throw DomainException.Invalid("Every frame needs a change score and a motion.");
        }

        if (changeScores.Concat(motion).Any(value => double.IsNaN(value) || double.IsInfinity(value) || value < 0))
        {
            throw DomainException.Invalid("Change scores and motion must be 0 or more.");
        }

        var total = motion.Sum();
        var step = new double[count];
        for (var frame = 1; frame < count; frame++)
        {
            step[frame] = changeScores[frame] * total;
        }

        var moved = step.Sum();
        var floor = 1e-3 * (moved > 0 ? moved / (count - 1) : 1.0);
        var distances = new double[count];
        for (var frame = 1; frame < count; frame++)
        {
            distances[frame] = distances[frame - 1] + step[frame] + floor;
        }

        return distances;
    }

    /// <summary>The smallest possible cost of k anchors: the largest distance from a frame to the anchor it is propagated from.</summary>
    public static double Cost(IReadOnlyList<double> distances, int anchors) => new Plan(distances).Worst(Math.Clamp(anchors, 1, distances.Count));

    /// <summary>The k anchors with the smallest cost and, among those, the smallest sum of distances; and that cost.</summary>
    public static (IReadOnlyList<int> Anchors, double Cost) Optimal(IReadOnlyList<double> distances, int anchors)
    {
        var plan = new Plan(distances);
        var k = Math.Clamp(anchors, 1, distances.Count);
        var cost = plan.Worst(k);
        return (plan.Closest(k, cost + Tolerance * Math.Max(1.0, cost)), cost);
    }

    /// <summary>The middles of k equal parts of the loop: 18 frames and 2 anchors give frames 4 and 13.</summary>
    public static IReadOnlyList<int> Even(int frameCount, int? anchors = null)
    {
        var k = anchors ?? Count(frameCount);
        return Enumerable.Range(0, k).Select(j => Math.Min(frameCount - 1, (2 * j + 1) * frameCount / (2 * k))).Distinct().Order().ToList();
    }

    /// <summary>The change inside an interval: the change scores of its frames after the first.</summary>
    public static double Change(IReadOnlyList<double> changeScores, FrameInterval interval)
    {
        var sum = 0.0;
        for (var frame = interval.Start + 1; frame <= interval.End; frame++)
        {
            sum += changeScores[frame];
        }

        return sum;
    }
}

/// <summary>The dynamic programme behind <see cref="AnchorProposal.Optimal"/>, over one loop's distances.</summary>
internal sealed class Plan
{
    private readonly double[] d;
    private readonly double[] prefix; // prefix[i] = d[0] + ... + d[i - 1]
    private readonly List<double[]> worst = []; // worst[j][b]: frames 0..b with j + 1 anchors, the last at b

    public Plan(IReadOnlyList<double> distances)
    {
        d = [.. distances];
        prefix = new double[d.Length + 1];
        for (var i = 0; i < d.Length; i++)
        {
            prefix[i + 1] = prefix[i] + d[i];
        }
    }

    private int N => d.Length;

    /// <summary>Phase 1: the smallest cost of k anchors. The table grows row by row and is kept, so k + 1 costs one row.</summary>
    public double Worst(int k)
    {
        if (worst.Count == 0)
        {
            worst.Add(Enumerable.Range(0, N).Select(b => d[b] - d[0]).ToArray());
        }

        while (worst.Count < k)
        {
            var j = worst.Count;
            var previous = worst[j - 1];
            var row = Enumerable.Repeat(double.PositiveInfinity, N).ToArray();
            for (var b = j; b < N; b++)
            {
                for (var a = j - 1; a < b; a++)
                {
                    row[b] = Math.Min(row[b], Math.Max(previous[a], Between(a, b)));
                }
            }

            worst.Add(row);
        }

        var cost = double.PositiveInfinity;
        for (var b = k - 1; b < N; b++)
        {
            cost = Math.Min(cost, Math.Max(worst[k - 1][b], d[N - 1] - d[b]));
        }

        return cost;
    }

    /// <summary>Phase 2: among the sets of k anchors whose every part is within the cap, the smallest sum of distances.</summary>
    public IReadOnlyList<int> Closest(int k, double cap)
    {
        var total = new double[k][];
        var back = new int[k][];
        for (var j = 0; j < k; j++)
        {
            total[j] = Enumerable.Repeat(double.PositiveInfinity, N).ToArray();
            back[j] = Enumerable.Repeat(-1, N).ToArray();
        }

        for (var b = 0; b < N; b++)
        {
            if (d[b] - d[0] <= cap)
            {
                total[0][b] = b * d[b] - prefix[b]; // frames 0..b-1 tracked back from b
            }
        }

        for (var j = 1; j < k; j++)
        {
            for (var b = j; b < N; b++)
            {
                for (var a = j - 1; a < b; a++)
                {
                    if (double.IsPositiveInfinity(total[j - 1][a]) || Between(a, b) > cap)
                    {
                        continue;
                    }

                    var value = total[j - 1][a] + BetweenSum(a, b);
                    if (value < total[j][b] - 1e-9)
                    {
                        total[j][b] = value;
                        back[j][b] = a;
                    }
                }
            }
        }

        var end = -1;
        var best = double.PositiveInfinity;
        for (var b = k - 1; b < N; b++)
        {
            if (double.IsPositiveInfinity(total[k - 1][b]) || d[N - 1] - d[b] > cap)
            {
                continue;
            }

            var value = total[k - 1][b] + (prefix[N] - prefix[b + 1]) - (N - 1 - b) * d[b]; // frames after b tracked from b
            if (value < best - 1e-9)
            {
                (end, best) = (b, value);
            }
        }

        var anchors = new List<int>();
        for (int j = k - 1, b = end; j >= 0; b = back[j][b], j--)
        {
            anchors.Add(b);
        }

        anchors.Reverse();
        return anchors;
    }

    /// <summary>The first frame strictly between a and b at or past the middle distance (b if none).</summary>
    private int Middle(int a, int b)
    {
        var middle = (d[a] + d[b]) / 2;
        int lo = a + 1, hi = b;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (d[mid] < middle)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>The largest distance from a frame strictly between a and b to the nearer of the two.</summary>
    private double Between(int a, int b)
    {
        if (b - a < 2)
        {
            return 0;
        }

        var m = Middle(a, b);
        var best = 0.0;
        foreach (var g in new[] { m - 1, m })
        {
            if (g > a && g < b)
            {
                best = Math.Max(best, Math.Min(d[g] - d[a], d[b] - d[g]));
            }
        }

        return best;
    }

    /// <summary>The sum of those distances: frames before the middle measured from a, the rest from b.</summary>
    private double BetweenSum(int a, int b)
    {
        if (b - a < 2)
        {
            return 0;
        }

        var m = Middle(a, b);
        var fromA = (prefix[m] - prefix[a + 1]) - (m - a - 1) * d[a];
        var fromB = (b - m) * d[b] - (prefix[b] - prefix[m]);
        return fromA + fromB;
    }
}
