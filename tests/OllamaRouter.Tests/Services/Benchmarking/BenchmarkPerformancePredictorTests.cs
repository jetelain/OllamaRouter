using OllamaRouter.Options;
using OllamaRouter.Services.Benchmarking;

namespace OllamaRouter.Tests.Services.Benchmarking;

public sealed class BenchmarkPerformancePredictorTests
{
    private static CandidateModelBenchmark SampleBenchmark(double? inputTokensPerSecond = null) => new(
        Name: "NightCodeForge-v1",
        Score: 0.78,
        InputTokens: 120_000,
        CachedInputTokens: 850_000,
        OutputTokens: 45_000,
        DurationSeconds: 1_800.0,
        OutputTokensPerSecond: 50.0,
        Hardware: "Evo-X2 96GB ROCm",
        InputTokensPerSecond: inputTokensPerSecond);

    [Fact]
    public void Predict_SameThroughputAsReference_ReturnsExactReferenceDurationAndRatioOne()
    {
        // Reference decode = 45,000 / 50 = 900s; fixed overhead = 1,800 - 900 = 900s.
        var benchmark = SampleBenchmark();
        var prediction = BenchmarkPerformancePredictor.Predict(benchmark, measuredOutputTokensPerSecond: 50.0);

        Assert.Equal("NightCodeForge-v1", prediction.BenchmarkName);
        Assert.Equal(0.78, prediction.Score);
        Assert.Equal(1_800.0, prediction.ReferenceDurationSeconds, precision: 6);
        Assert.Equal(1_800.0, prediction.PredictedDurationSeconds, precision: 6);
        Assert.Equal(1.0, prediction.SpeedRatio, precision: 6);
        Assert.Equal(900.0, prediction.ReferenceGenerationSeconds, precision: 6);
        Assert.Equal(900.0, prediction.PredictedGenerationSeconds, precision: 6);
        Assert.Equal(900.0, prediction.OverheadSeconds, precision: 6);
        Assert.False(prediction.UsedPrefillScaling);
    }

    [Fact]
    public void Predict_TwiceDecodeSpeed_HalvesGenerationTimeWhilePreservingFixedOverhead()
    {
        // Reference decode = 900s, overhead = 900s.
        // At 100 t/s (2x reference): decode becomes 450s, total = 900 + 450 = 1,350s.
        var prediction = BenchmarkPerformancePredictor.Predict(SampleBenchmark(), measuredOutputTokensPerSecond: 100.0);

        Assert.Equal(450.0, prediction.PredictedGenerationSeconds, precision: 6);
        Assert.Equal(900.0, prediction.OverheadSeconds, precision: 6);
        Assert.Equal(1_350.0, prediction.PredictedDurationSeconds, precision: 6);
        Assert.Equal(1_800.0 / 1_350.0, prediction.SpeedRatio, precision: 6);
        Assert.InRange(prediction.SpeedRatio, 1.0, 2.0);
    }

    [Fact]
    public void Predict_HalfDecodeSpeed_DoublesGenerationTimeWhilePreservingFixedOverhead()
    {
        // Reference decode = 900s, overhead = 900s.
        // At 25 t/s (0.5x reference): decode becomes 1,800s, total = 900 + 1,800 = 2,700s.
        var prediction = BenchmarkPerformancePredictor.Predict(SampleBenchmark(), measuredOutputTokensPerSecond: 25.0);

        Assert.Equal(1_800.0, prediction.PredictedGenerationSeconds, precision: 6);
        Assert.Equal(900.0, prediction.OverheadSeconds, precision: 6);
        Assert.Equal(2_700.0, prediction.PredictedDurationSeconds, precision: 6);
        Assert.Equal(1_800.0 / 2_700.0, prediction.SpeedRatio, precision: 6);
    }

    [Fact]
    public void Predict_WithPrefillThroughput_ScalesBothDecodeAndPrefillTime()
    {
        // Reference decode = 45,000 / 50 = 900s.
        // Reference prefill = 120,000 / 200 = 600s.
        // Fixed overhead = 1,800 - 900 - 600 = 300s.
        // On user GPU at 100 t/s decode (2x) and 400 t/s prefill (2x):
        // predGen = 450s, predPrefill = 300s, total = 300 + 450 + 300 = 1,050s.
        var benchmark = SampleBenchmark(inputTokensPerSecond: 200.0);
        var prediction = BenchmarkPerformancePredictor.Predict(
            benchmark,
            measuredOutputTokensPerSecond: 100.0,
            measuredInputTokensPerSecond: 400.0);

        Assert.True(prediction.UsedPrefillScaling);
        Assert.Equal(900.0, prediction.ReferenceGenerationSeconds, precision: 6);
        Assert.Equal(450.0, prediction.PredictedGenerationSeconds, precision: 6);
        Assert.Equal(600.0, prediction.ReferencePrefillSeconds, precision: 6);
        Assert.Equal(300.0, prediction.PredictedPrefillSeconds, precision: 6);
        Assert.Equal(300.0, prediction.OverheadSeconds, precision: 6);
        Assert.Equal(1_050.0, prediction.PredictedDurationSeconds, precision: 6);
    }

    [Fact]
    public void Predict_WithoutReferencePrefillThroughput_IgnoresUserPrefillThroughput()
    {
        var benchmark = SampleBenchmark(inputTokensPerSecond: null);
        var prediction = BenchmarkPerformancePredictor.Predict(
            benchmark,
            measuredOutputTokensPerSecond: 100.0,
            measuredInputTokensPerSecond: 400.0);

        Assert.False(prediction.UsedPrefillScaling);
        Assert.Equal(0.0, prediction.ReferencePrefillSeconds);
        Assert.Equal(0.0, prediction.PredictedPrefillSeconds);
        Assert.Equal(1_350.0, prediction.PredictedDurationSeconds, precision: 6);
    }

    [Fact]
    public void Predict_NoisyTokensExceedingDuration_ClampsOverheadToZero()
    {
        var benchmark = new CandidateModelBenchmark(
            Name: "NoisySuite",
            Score: 0.5,
            InputTokens: 50_000,
            CachedInputTokens: 0,
            OutputTokens: 100_000,
            DurationSeconds: 1_000.0,
            OutputTokensPerSecond: 50.0, // 100k / 50 = 2,000s > 1,000s duration
            InputTokensPerSecond: 100.0);

        var prediction = BenchmarkPerformancePredictor.Predict(
            benchmark,
            measuredOutputTokensPerSecond: 100.0,
            measuredInputTokensPerSecond: 200.0);

        Assert.Equal(1_000.0, prediction.ReferenceGenerationSeconds, precision: 6);
        Assert.Equal(0.0, prediction.ReferencePrefillSeconds, precision: 6);
        Assert.Equal(0.0, prediction.PredictedPrefillSeconds, precision: 6);
        Assert.False(prediction.UsedPrefillScaling);
        Assert.Equal(0.0, prediction.OverheadSeconds, precision: 6);
        Assert.Equal(500.0, prediction.PredictedDurationSeconds, precision: 6);
    }

    [Fact]
    public void TryPredict_WithBenchmarkContextResult_ExtractsDecodeAndPrefillThroughput()
    {
        var benchmark = SampleBenchmark(inputTokensPerSecond: 200.0);
        var row = new BenchmarkContextResult(
            Model: "jetelain/Flint:q4",
            Role: UsageRole.AgenticChat,
            NumCtx: 131_072,
            EvalCount: 64,
            EvalDurationNs: 640_000_000,
            DecodeTokensPerSecond: 100.0,
            PrefillTokensPerSecond: 400.0,
            Viable: true,
            Reason: null);

        Assert.True(BenchmarkPerformancePredictor.TryPredict(benchmark, row, out var prediction));
        Assert.NotNull(prediction);
        Assert.True(prediction!.UsedPrefillScaling);
        Assert.Equal(1_050.0, prediction.PredictedDurationSeconds, precision: 6);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-10.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void TryPredict_InvalidUserThroughput_ReturnsFalse(double throughput)
    {
        Assert.False(BenchmarkPerformancePredictor.TryPredict(SampleBenchmark(), throughput, out var prediction));
        Assert.Null(prediction);
    }

    [Fact]
    public void TryPredict_NullInputs_ReturnsFalse()
    {
        Assert.False(BenchmarkPerformancePredictor.TryPredict(null, 50.0, out _));
        Assert.False(BenchmarkPerformancePredictor.TryPredict(SampleBenchmark(), (BenchmarkContextResult?)null, out _));
    }

    [Fact]
    public void TryPredict_OverflowingThroughputRatio_ReturnsFalse()
    {
        // Zero output tokens + huge throughput ratio must not produce NaN (0 * Infinity).
        var zeroOutput = new CandidateModelBenchmark(
            Name: "ZeroOut",
            Score: 0.5,
            InputTokens: 1_000,
            CachedInputTokens: null,
            OutputTokens: 0,
            DurationSeconds: 100.0,
            OutputTokensPerSecond: 1e308);
        Assert.True(BenchmarkPerformancePredictor.TryPredict(zeroOutput, measuredOutputTokensPerSecond: 1e-308, out var zeroOutPred));
        Assert.Equal(100.0, zeroOutPred!.PredictedDurationSeconds, precision: 6);

        // Overflowing positive output duration scaling must return false rather than Infinity.
        var overflowing = new CandidateModelBenchmark(
            Name: "Overflow",
            Score: 0.5,
            InputTokens: 1_000,
            CachedInputTokens: null,
            OutputTokens: 100_000,
            DurationSeconds: 1e300,
            OutputTokensPerSecond: 1e200);
        Assert.False(BenchmarkPerformancePredictor.TryPredict(overflowing, measuredOutputTokensPerSecond: 1e-200, out var overflowPred));
        Assert.Null(overflowPred);
    }
}
