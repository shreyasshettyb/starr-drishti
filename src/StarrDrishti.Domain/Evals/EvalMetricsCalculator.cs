namespace StarrDrishti.Domain.Evals;

/// <summary>
/// Pure domain helpers for computing evaluation and operational metrics consistently.
/// </summary>
public static class EvalMetricsCalculator
{
    /// <summary>
    /// Computes true micro-averaged F1 score from exact TP/FP/FN field counts.
    /// F1 = 2*TP / (2*TP + FP + FN).
    /// </summary>
    public static decimal ComputeMicroF1(int truePositives, int falsePositives, int falseNegatives)
    {
        var denom = (2L * truePositives) + falsePositives + falseNegatives;
        if (denom <= 0)
            return 0m;

        return Math.Round((2m * truePositives) / denom, 4);
    }

    /// <summary>
    /// Computes MAE strictly over claims that were actually found in the database,
    /// avoiding distortion from missing claims.
    /// </summary>
    public static decimal ComputePayableMae(IEnumerable<(bool Found, decimal AbsError)> comparisons)
    {
        var foundErrors = comparisons.Where(c => c.Found).Select(c => c.AbsError).ToList();
        if (foundErrors.Count == 0)
            return 0m;

        return Math.Round(foundErrors.Sum() / foundErrors.Count, 2);
    }

    /// <summary>
    /// Sums stage timings (ms) to produce actual AI processing latency without queue wait or retry delays.
    /// </summary>
    public static decimal? ComputeTotalStageLatencyMs(IReadOnlyDictionary<string, decimal>? stageTimingsMs)
    {
        if (stageTimingsMs is null || stageTimingsMs.Count == 0)
            return null;

        return Math.Round(stageTimingsMs.Values.Sum(), 1);
    }

    /// <summary>
    /// Computes Straight-Through Processing (STP) rate percentage:
    /// ready claims with final auto decision (approve/partial/reject), no override, and no fraud flags.
    /// </summary>
    public static decimal ComputeStpRatePct(int stpClaims, int readyClaims) =>
        readyClaims > 0 ? Math.Round((decimal)stpClaims * 100m / readyClaims, 2) : 0m;

    /// <summary>
    /// Computes officer override rate percentage over REVIEWED claims (not all ready claims).
    /// </summary>
    public static decimal ComputeOverrideRatePct(int overriddenClaims, int reviewedClaims) =>
        reviewedClaims > 0 ? Math.Round((decimal)overriddenClaims * 100m / reviewedClaims, 2) : 0m;
}
