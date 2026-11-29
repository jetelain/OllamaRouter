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
/// The single-argument resolution is target-agnostic by design: the per-model cloud rates are
/// identical regardless of which target serves the request (local execution costs electricity,
/// not tokens; the "cloud value" of model M's tokens is M's cloud price). The
/// <see cref="ResolveModel(string?, string?)"/> overload (task #177) ADDITIONALLY consults the
/// provider-reported pricing discovered from the named OpenAI-compatible target's live
/// <c>/models</c> endpoint (see <see cref="IModelPricingDiscoveryService"/>) — for that target
/// the provider's own rates are the correct provider prices.
/// </para>
/// </summary>
public interface IModelPricingService
{
    /// <summary>
    /// Resolves the (Input, Cached, Output) per-1M-token USD rates for <paramref name="modelName"/>
    /// (normalized: <c>:cloud</c> / <c>-cloud</c> suffixes stripped case-insensitively, other tags
    /// like <c>gpt-oss:20b</c> preserved; <c>null</c> / whitespace / unpriced → the global
    /// <c>PricingOptions</c> fallback rates). Target-agnostic (delegates to
    /// <see cref="ResolveModel(string?, string?)"/> with a null target). Never throws.
    /// </summary>
    ModelPricingRates ResolveModel(string? modelName);

    /// <summary>
    /// Resolves the (Input, Cached, Output) per-1M-token USD rates for
    /// <paramref name="modelName"/> on <paramref name="targetName"/> (task #177) through the
    /// EXTENDED per-field precedence cascade (each field independently; a <c>null</c> field in a
    /// source means "not overridden" for that field):
    /// <c>PricingOptions.Models["{targetName}:{model}"]</c> &gt;
    /// <c>PricingOptions.Models[model]</c> &gt; discovered pricing for (target, model) from the
    /// target's live <c>/models</c> endpoint &gt; external
    /// <c>config/ollama-cloud-pricing.json</c> &gt; embedded
    /// <c>Resources/ollama-cloud-pricing.json</c> &gt; global <c>PricingOptions</c> fallback.
    /// <para>
    /// <paramref name="targetName"/> is trimmed and matched case-insensitively; when it is
    /// <c>null</c> / blank the cascade is exactly the target-agnostic
    /// <see cref="ResolveModel(string?)"/> cascade (the <c>target:model</c> config keys and the
    /// discovered source are simply not consulted). A target with no discovered entries (e.g.
    /// an Ollama target, or a provider whose <c>/models</c> omits <c>pricing</c>) falls through
    /// to the unchanged lower sources. Never throws.
    /// </para>
    /// </summary>
    ModelPricingRates ResolveModel(string? targetName, string? modelName);

    /// <summary>
    /// Resolves the "cloud value" baseline rates from <c>CloudOverflow.DefaultModel</c> (the
    /// dedicated intent-named helper): <c>ResolveModel(CloudOverflow.DefaultModel)</c>. A null /
    /// empty / unpriced default model falls back to the global <c>PricingOptions</c> rates.
    /// </summary>
    ModelPricingRates ResolveCloudBaseline();

    /// <summary>
    /// Task #178 (D2): true when ANY pricing source is usable — the global
    /// <c>PricingOptions.IsConfigured</c> OR the embedded Ollama Cloud table is non-empty OR
    /// the external override file is non-empty OR the pricing discovery store has ≥1 target.
    /// Endpoints gate the cost-section visibility on this (falling back to
    /// <c>PricingOptions.IsConfigured</c> when the service is not registered), so the cost
    /// section surfaces even when the user never set a global token price (the embedded
    /// baseline ships with the product; <c>PricingOptions.IsConfigured</c> itself is
    /// deliberately NOT modified). Never throws.
    /// </summary>
    bool HasUsablePricing { get; }
}
