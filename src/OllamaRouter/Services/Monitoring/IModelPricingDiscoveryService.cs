using System.Text.Json.Nodes;

namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// Per-model pricing discovery for OpenAI-compatible <c>/models</c> endpoints (task #177):
/// records the per-model per-1M-token USD rates a provider reports in its live
/// <c>GET /models</c> response (e.g. OpenRouter's <c>pricing.prompt</c> /
/// <c>pricing.completion</c> / <c>pricing.input_cache_read</c>, per-token) and exposes them
/// for the target-scoped <see cref="IModelPricingService.ResolveModel(string?, string?)"/>
/// cascade.
/// <para>
/// Discovery is a pure side effect of the EXISTING fleet fetches:
/// <c>FleetAggregationService</c> calls <see cref="RecordModels"/> after every SUCCESSFUL
/// <c>/models</c> harvest of a non-Ollama target (merged <c>/api/tags</c> /
/// <c>/v1/models</c> / router model catalog — the App dashboard polls these continuously), so
/// no extra network I/O and no background service exist.
/// </para>
/// <para>
/// Storage is in-memory for the process lifetime (upsert-only, never cleared — stale
/// retention: a failed or empty fetch never touches the last good table, matching the
/// stale-slot behavior of <c>ModelCatalogCacheService</c>). All members are null/blank
/// tolerant and NEVER throw (a pricing glitch must never break fleet aggregation).
/// </para>
/// </summary>
public interface IModelPricingDiscoveryService
{
    /// <summary>
    /// Records the per-model per-1M rates from ONE successful OpenAI-compatible
    /// <c>GET /models</c> <c>data</c> array for the named target.
    /// <para>
    /// UPSERT-ONLY semantics: every model in <paramref name="data"/> whose
    /// <c>pricing</c> object yields at least one valid rate inserts/replaces that target's
    /// entry; models absent from <paramref name="data"/> (or without usable pricing) keep
    /// their previously recorded entry. A successful response therefore never CLEARS a
    /// target's table, and a failed fetch never touches it. <c>null</c> / blank
    /// <paramref name="targetName"/> or <c>null</c> <paramref name="data"/> is a no-op.
    /// Never throws.
    /// </para>
    /// </summary>
    void RecordModels(string? targetName, JsonArray? data);

    /// <summary>
    /// Returns the last-discovered rates for (target, model), or <c>null</c> when the target
    /// was never recorded, the model has no usable pricing, or either argument is
    /// <c>null</c> / blank. The model id is matched after
    /// <see cref="ModelPricingService.NormalizeForLookup"/> (trim + <c>:cloud</c> /
    /// <c>-cloud</c> stripped) with <see cref="StringComparer.OrdinalIgnoreCase"/>; the target
    /// name with <see cref="StringComparison.OrdinalIgnoreCase"/> (target names are
    /// case-insensitive fleet-wide). Never throws.
    /// </summary>
    OllamaCloudModelPricing? TryGet(string? targetName, string? modelId);

    /// <summary>
    /// The names of all targets with a non-empty discovered-pricing table (diagnostics /
    /// test aid). A defensive copy — mutation of the returned collection never affects the
    /// store.
    /// </summary>
    IReadOnlyCollection<string> TargetsWithPricing { get; }
}
