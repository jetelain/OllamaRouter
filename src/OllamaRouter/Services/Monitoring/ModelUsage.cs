namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// Per-model usage tracking helpers (task #178). The daily statistics and the session store
/// keep the EXISTING per-target counters authoritative for display and
/// additionally accumulate the same raw counters broken down by the model that produced the
/// tokens; the per-model dictionaries are the source of truth for the cost/savings math.
/// </summary>
public static class ModelUsage
{
    /// <summary>
    /// Legacy file migration / empty model name: the fallback model key for target-level
    /// counters whose producing model is unknown (pre-task-#178 persisted files carry no
    /// per-model entries, and an empty/whitespace-only log-entry model name cannot be priced).
    /// A statistics target's counters are migrated into <c>Models[FallbackKey]</c> exactly
    /// once at load; the next save rewrites the file in the upgraded shape (no data loss).
    /// The middleware's <c>"unknown"</c> parse-fallback model name is a legitimate, separate
    /// key and is NEVER merged into this one.
    /// </summary>
    public const string FallbackKey = "*";

    /// <summary>
    /// Derives the per-model dictionary key from a raw log-entry model name: the RAW trimmed
    /// name, case-SENSITIVE (pricing lookups normalize via
    /// <see cref="ModelPricingService.NormalizeForLookup"/> + OrdinalIgnoreCase, so both
    /// casings of the same model still price identically); an empty/whitespace-only name maps
    /// to <see cref="FallbackKey"/>. Single derivation point shared by both stores.
    /// </summary>
    public static string KeyOf(string? model)
    {
        var trimmed = (model ?? string.Empty).Trim();
        return trimmed.Length == 0 ? FallbackKey : trimmed;
    }
}
