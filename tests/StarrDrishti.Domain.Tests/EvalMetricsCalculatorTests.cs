using StarrDrishti.Domain.Evals;
using Xunit;

namespace StarrDrishti.Domain.Tests;

public sealed class EvalMetricsCalculatorTests
{
    [Fact]
    public void ComputeMicroF1_AllExactMatches_ReturnsOne()
    {
        Assert.Equal(1.0m, EvalMetricsCalculator.ComputeMicroF1(truePositives: 10, falsePositives: 0, falseNegatives: 0));
    }

    [Fact]
    public void ComputeMicroF1_MissingPredictionsCountOnlyAsFn_ComputesTrueHarmonicMean()
    {
        // TP=4, FP=1, FN=3 -> 2*4 / (8 + 1 + 3) = 8/12 = 0.6667
        var f1 = EvalMetricsCalculator.ComputeMicroF1(truePositives: 4, falsePositives: 1, falseNegatives: 3);
        Assert.Equal(0.6667m, f1);
    }

    [Fact]
    public void ComputeMicroF1_ZeroDenominator_ReturnsZero()
    {
        Assert.Equal(0m, EvalMetricsCalculator.ComputeMicroF1(0, 0, 0));
    }

    [Fact]
    public void ComputePayableMae_ExcludesMissingClaims()
    {
        var mae = EvalMetricsCalculator.ComputePayableMae(
        [
            (Found: true, AbsError: 100m),
            (Found: true, AbsError: 300m),
            (Found: false, AbsError: 50000m) // must NOT skew MAE
        ]);

        Assert.Equal(200m, mae);
    }

    [Fact]
    public void ComputePayableMae_NoFoundClaims_ReturnsZero()
    {
        Assert.Equal(0m, EvalMetricsCalculator.ComputePayableMae([(false, 1000m)]));
    }

    [Fact]
    public void ComputeTotalStageLatencyMs_SumsStages()
    {
        var timings = new Dictionary<string, decimal>
        {
            ["downloading"] = 120.4m,
            ["extracting"] = 3500.2m,
            ["adjudicating"] = 14.3m
        };

        Assert.Equal(3634.9m, EvalMetricsCalculator.ComputeTotalStageLatencyMs(timings));
        Assert.Null(EvalMetricsCalculator.ComputeTotalStageLatencyMs(null));
        Assert.Null(EvalMetricsCalculator.ComputeTotalStageLatencyMs(new Dictionary<string, decimal>()));
    }

    [Fact]
    public void ComputeOverrideRatePct_UsesReviewedClaimsDenominator()
    {
        // 2 overrides out of 4 reviewed claims = 50% (even if 100 claims are ready)
        Assert.Equal(50.00m, EvalMetricsCalculator.ComputeOverrideRatePct(overriddenClaims: 2, reviewedClaims: 4));
        Assert.Equal(0m, EvalMetricsCalculator.ComputeOverrideRatePct(0, 0));
    }

    [Fact]
    public void ComputeStpRatePct_UsesReadyClaimsDenominator()
    {
        Assert.Equal(75.00m, EvalMetricsCalculator.ComputeStpRatePct(stpClaims: 15, readyClaims: 20));
        Assert.Equal(0m, EvalMetricsCalculator.ComputeStpRatePct(0, 0));
    }
}
