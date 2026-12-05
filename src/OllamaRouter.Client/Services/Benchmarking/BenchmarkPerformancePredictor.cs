using OllamaRouter.Options;

namespace OllamaRouter.Services.Benchmarking;

/// <summary>
/// Predicted duration and throughput breakdown for a reference <see cref="CandidateModelBenchmark"/>
/// scaled to a user's measured hardware decode (and optionally prefill) speed.
/// </summary>
public sealed record PredictedBenchmarkPerformance(
    string BenchmarkName,
    double Score,
    double ReferenceDurationSeconds,
    double PredictedDurationSeconds,
    double SpeedRatio,
    double ReferenceOutputTokensPerSecond,
    double MeasuredOutputTokensPerSecond,
    double ReferenceGenerationSeconds,
    double PredictedGenerationSeconds,
    double ReferencePrefillSeconds,
    double PredictedPrefillSeconds,
    double OverheadSeconds,
    bool UsedPrefillScaling);

/// <summary>
/// Pure, deterministic performance predictor (no I/O) that scales a reference
/// <see cref="CandidateModelBenchmark"/> run's LLM decode/prefill time to the user's measured
/// throughput while preserving fixed non-LLM harness/tool/test overhead.
/// </summary>
public static class BenchmarkPerformancePredictor
{
    /// <summary>
    /// Computes predicted performance for <paramref name="benchmark"/> at
    /// <paramref name="measuredOutputTokensPerSecond"/> (and optionally
    /// <paramref name="measuredInputTokensPerSecond"/>).
    /// </summary>
    public static PredictedBenchmarkPerformance Predict(
        CandidateModelBenchmark benchmark,
        double measuredOutputTokensPerSecond,
        double? measuredInputTokensPerSecond = null)
    {
        ArgumentNullException.ThrowIfNull(benchmark);

        if (!TryPredict(benchmark, measuredOutputTokensPerSecond, out var prediction, measuredInputTokensPerSecond) ||
            prediction is null)
        {
            throw new ArgumentOutOfRangeException(
                nameof(measuredOutputTokensPerSecond),
                "Benchmark metrics and measured throughput must be finite positive values.");
        }

        return prediction;
    }

    /// <summary>
    /// Attempts to compute predicted performance for <paramref name="benchmark"/> at
    /// <paramref name="measuredOutputTokensPerSecond"/> (and optionally
    /// <paramref name="measuredInputTokensPerSecond"/>). Returns <c>false</c> when inputs are
    /// null, non-finite, or out of range.
    /// </summary>
    public static bool TryPredict(
        CandidateModelBenchmark? benchmark,
        double measuredOutputTokensPerSecond,
        out PredictedBenchmarkPerformance? prediction,
        double? measuredInputTokensPerSecond = null)
    {
        prediction = null;

        if (benchmark is null ||
            string.IsNullOrWhiteSpace(benchmark.Name) ||
            !double.IsFinite(benchmark.Score) || benchmark.Score < 0 ||
            benchmark.InputTokens < 0 ||
            (benchmark.CachedInputTokens is { } cached && cached < 0) ||
            benchmark.OutputTokens < 0 ||
            !double.IsFinite(benchmark.DurationSeconds) || benchmark.DurationSeconds <= 0 ||
            !double.IsFinite(benchmark.OutputTokensPerSecond) || benchmark.OutputTokensPerSecond <= 0 ||
            !double.IsFinite(measuredOutputTokensPerSecond) || measuredOutputTokensPerSecond <= 0)
        {
            return false;
        }

        var refGen = Math.Min(benchmark.DurationSeconds, benchmark.OutputTokens / benchmark.OutputTokensPerSecond);

        var usedPrefill = false;
        var refPrefill = 0.0;
        var predPrefill = 0.0;

        if (benchmark.InputTokens > 0 &&
            benchmark.InputTokensPerSecond is { } refInTps &&
            double.IsFinite(refInTps) && refInTps > 0 &&
            measuredInputTokensPerSecond is { } userInTps &&
            double.IsFinite(userInTps) && userInTps > 0)
        {
            var remainingAfterGen = Math.Max(0.0, benchmark.DurationSeconds - refGen);
            refPrefill = Math.Min(remainingAfterGen, benchmark.InputTokens / refInTps);
            if (refPrefill > 0)
            {
                usedPrefill = true;
                predPrefill = refPrefill * (refInTps / userInTps);
            }
        }

        var overhead = Math.Max(0.0, benchmark.DurationSeconds - refGen - refPrefill);
        var predGen = refGen > 0
            ? refGen * (benchmark.OutputTokensPerSecond / measuredOutputTokensPerSecond)
            : 0.0;
        var predictedDuration = overhead + predGen + predPrefill;
        var speedRatio = predictedDuration > 0 ? benchmark.DurationSeconds / predictedDuration : 1.0;

        if (!double.IsFinite(predGen) ||
            !double.IsFinite(predPrefill) ||
            !double.IsFinite(predictedDuration) ||
            !double.IsFinite(speedRatio))
        {
            return false;
        }

        prediction = new PredictedBenchmarkPerformance(
            BenchmarkName: benchmark.Name,
            Score: benchmark.Score,
            ReferenceDurationSeconds: benchmark.DurationSeconds,
            PredictedDurationSeconds: predictedDuration,
            SpeedRatio: speedRatio,
            ReferenceOutputTokensPerSecond: benchmark.OutputTokensPerSecond,
            MeasuredOutputTokensPerSecond: measuredOutputTokensPerSecond,
            ReferenceGenerationSeconds: refGen,
            PredictedGenerationSeconds: predGen,
            ReferencePrefillSeconds: refPrefill,
            PredictedPrefillSeconds: predPrefill,
            OverheadSeconds: overhead,
            UsedPrefillScaling: usedPrefill);
        return true;
    }

    /// <summary>
    /// Attempts to compute predicted performance from a measured micro-benchmark
    /// <see cref="BenchmarkContextResult"/> (using its decode and, if positive, prefill
    /// throughput).
    /// </summary>
    public static bool TryPredict(
        CandidateModelBenchmark? benchmark,
        BenchmarkContextResult? measuredResult,
        out PredictedBenchmarkPerformance? prediction)
    {
        prediction = null;
        if (measuredResult is null)
        {
            return false;
        }

        double? measuredPrefill = measuredResult.PrefillTokensPerSecond > 0
            ? measuredResult.PrefillTokensPerSecond
            : null;

        return TryPredict(
            benchmark,
            measuredResult.DecodeTokensPerSecond,
            out prediction,
            measuredPrefill);
    }
}
