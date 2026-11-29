namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// Resolved per-1M-token USD rates for one model (task #176): the absolute USD values
/// (display-irrelevant — the currency symbol is a separate display concern). Each field is
/// resolved independently through the per-field precedence cascade:
/// <c>PricingOptions.Models[model]</c> &gt; external <c>config/ollama-cloud-pricing.json</c>
/// &gt; embedded <c>Resources/ollama-cloud-pricing.json</c> &gt; global <c>PricingOptions</c>
/// fallback. <see cref="Cached"/> falls back to the resolved <see cref="Input"/> when every
/// source (including the global <c>CachedPromptPricePerMillion</c>) is unset (mirrors
/// <c>MonitorStateBuilder.EffectiveRates</c>).
/// </summary>
/// <param name="Input">Input price per 1,000,000 tokens (never negative).</param>
/// <param name="Cached">Cached-input price per 1,000,000 tokens (never negative).</param>
/// <param name="Output">Output price per 1,000,000 tokens (never negative).</param>
public sealed record ModelPricingRates(double Input, double Cached, double Output);

/// <summary>
/// Resolves the per-model Ollama Cloud pricing (task #176). Because Ollama Cloud models have
/// different per-token prices (and no official pricing API exists on ollama.com), each model
/// resolves to its own rates from the embedded baseline table, overridable by an external file
/// and <c>Pricing:Models</c>, with a global <c>PricingOptions</c> fallback for unpriced models.
/// <para>
/// The service is target-agnostic by design: the per-model cloud rates are identical regardless
/// of which target serves the request (local execution costs electricity, not tokens; the
/// "cloud value" of model M's tokens is M's cloud price).
/// </para>
/// </summary>
public interface IModelPricingService
{
    /// <summary>
    /// Resolves the (Input, Cached, Output) per-1M-token USD rates for <paramref name="modelName"/>
    /// (normalized: <c>:cloud</c> / <c>-cloud</c> suffixes stripped case-insensitively, other tags
    /// like <c>gpt-oss:20b</c> preserved; <c>null</c> / whitespace / unpriced → the global
    /// <c>PricingOptions</c> fallback rates). Never throws.
    /// </summary>
    ModelPricingRates ResolveModel(string? modelName);

    /// <summary>
    /// Resolves the "cloud value" baseline rates from <c>CloudOverflow.DefaultModel</c> (the
    /// dedicated intent-named helper): <c>ResolveModel(CloudOverflow.DefaultModel)</c>. A null /
    /// empty / unpriced default model falls back to the global <c>PricingOptions</c> rates.
    /// </summary>
    ModelPricingRates ResolveCloudBaseline();
}
