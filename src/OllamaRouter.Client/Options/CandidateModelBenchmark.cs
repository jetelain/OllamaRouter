using System.Text.Json.Serialization;

namespace OllamaRouter.Options;

/// <summary>
/// Reference benchmark scorecard entry attached to a candidate model in <c>models.json</c>
/// (e.g. NightCodeForge suite runs). <see cref="InputTokens"/> is the uncached prompt token
/// count, separate from <see cref="CachedInputTokens"/>. Paired with
/// <see cref="Services.Benchmarking.BenchmarkPerformancePredictor"/> to estimate task/suite
/// duration on a user's measured hardware throughput.
/// </summary>
public sealed record CandidateModelBenchmark(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("inputTokens")] long InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] long? CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] long OutputTokens,
    [property: JsonPropertyName("durationSeconds")] double DurationSeconds,
    [property: JsonPropertyName("outputTokensPerSecond")] double OutputTokensPerSecond,
    [property: JsonPropertyName("hardware")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Hardware = null,
    [property: JsonPropertyName("inputTokensPerSecond")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? InputTokensPerSecond = null);
