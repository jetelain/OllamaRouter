using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using OllamaRouter.Options;

namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// <see cref="IModelPricingDiscoveryService"/> implementation (task #177): an in-memory,
/// per-target, snapshot-swapping store of the per-model per-1M-token USD rates discovered in
/// OpenAI-compatible <c>/models</c> responses.
/// <para>
/// <b>Storage</b>: <c>ConcurrentDictionary&lt;targetName, snapshot&gt;</c> with
/// <see cref="StringComparer.OrdinalIgnoreCase"/> target keys (target names are
/// case-insensitive fleet-wide); each target maps to an IMMUTABLE snapshot
/// (<c>Dictionary&lt;modelId, OllamaCloudModelPricing&gt;</c>, OrdinalIgnoreCase model keys,
/// model ids normalized by <see cref="ModelPricingService.NormalizeForLookup"/>).
/// <see cref="RecordModels"/> builds a new inner snapshot (previous entries + this response's
/// upserts) and publishes it with a single atomic
/// <see cref="ConcurrentDictionary{TKey,TValue}.AddOrUpdate(TKey,TValue,Func{TKey,TValue,TValue})"/>
/// write — lock-free and re-entrancy-safe under the parallel per-target fan-out of
/// <c>FleetAggregationService.AggregateAsync</c> (<c>Task.WhenAll</c>), with no lost
/// same-target updates.
/// </para>
/// <para>
/// <b>Upsert-only, never-clear</b>: a successful response defines/updates only the models it
/// prices; models absent from it (or without usable pricing) keep their last recorded rates,
/// and a failed / empty fetch never touches the table (stale retention — the last good table
/// survives provider hiccups; decision D2). Tables are process-lifetime in-memory state (no
/// TTL, no persistence).
/// </para>
/// <para>
/// <b>Parser</b> (<see cref="TryExtractPricing"/>): reads the spec-named OpenRouter fields
/// <c>pricing.prompt</c> → Input, <c>pricing.completion</c> → Output,
/// <c>pricing.input_cache_read</c> → Cached (per-token → per-1M, decision D7). Each value
/// accepts a JSON string (parsed as <see cref="decimal"/> with
/// <see cref="NumberStyles.Float"/>, InvariantCulture, then
/// <c>(double)(d × 1_000_000)</c> — exact decimal math for the canonical OpenRouter string
/// shape) or a JSON number (<c>GetDouble() × 1_000_000</c>). Every field is then clamped by
/// <see cref="PricingOptions.ClampRate"/> (negative / non-finite → null; <c>0</c> is a valid
/// FREE rate and is kept). All three fields null → no entry. Unknown pricing properties
/// (<c>image</c>, <c>request</c>, <c>input_cache_write</c>, …) are ignored (forward-compatible).
/// </para>
/// <para>
/// Never-throw contract throughout (a pricing glitch must never break fleet aggregation).
/// </para>
/// </summary>
public sealed class ModelPricingDiscoveryService : IModelPricingDiscoveryService
{
    // Per-token → per-1M scaling factors (the OpenRouter /models shape is per SINGLE token).
    private const decimal PerTokenToPerMillionDecimal = 1_000_000m;
    private const double PerTokenToPerMillionDouble = 1_000_000.0;

    // targetName (OrdinalIgnoreCase) → immutable snapshot: modelId (normalized,
    // OrdinalIgnoreCase) → per-1M rates. The inner snapshot is never mutated after publication
    // (RecordModels copies it into a fresh dictionary), so concurrent TryGet readers never see
    // a torn dictionary.
    private readonly ConcurrentDictionary<string, Dictionary<string, OllamaCloudModelPricing>> _store =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ILogger<ModelPricingDiscoveryService>? _logger;

    /// <summary>
    /// Creates the service. The store starts empty (discovered on the first successful
    /// fleet <c>/models</c> harvest).
    /// </summary>
    /// <param name="logger">Optional logger (debug-logs parse skips); bare test hosts without
    /// logging resolve null.</param>
    public ModelPricingDiscoveryService(ILogger<ModelPricingDiscoveryService>? logger = null)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public void RecordModels(string? targetName, JsonArray? data)
    {
        if (string.IsNullOrWhiteSpace(targetName) || data is null)
        {
            return;
        }

        try
        {
            var upserts = new List<KeyValuePair<string, OllamaCloudModelPricing>>();
            var skipped = 0;

            foreach (var node in data)
            {
                if (node is not JsonObject modelNode)
                {
                    skipped++;
                    continue;
                }

                var key = TryGetModelIdKey(modelNode);
                var entry = key is not null ? TryExtractPricing(modelNode) : null;
                if (key is null || entry is null)
                {
                    // Missing / blank id, missing / wrong-shape pricing object, or no valid
                    // rate at all → no entry for this model (never clears the others).
                    skipped++;
                    continue;
                }

                // Duplicate ids in one payload: last wins (deterministic array order).
                upserts.Add(new KeyValuePair<string, OllamaCloudModelPricing>(key, entry));
            }

            if (upserts.Count == 0)
            {
                // Nothing usable in this response (or a provider without pricing at all):
                // the target's previous table survives UNTOUCHED (never-clear).
                if (skipped > 0)
                {
                    _logger?.LogDebug(
                        "Model pricing discovery: no usable pricing in the {Target} /models response ({Skipped} model entr{SkippedSingular} skipped).",
                        targetName, skipped, skipped == 1 ? "y" : "ies");
                }

                return;
            }

            var targetKey = targetName.Trim();
            _store.AddOrUpdate(
                targetKey,
                addValue: BuildSnapshot(upserts),
                updateValueFactory: (_, prev) =>
                {
                    var merged = new Dictionary<string, OllamaCloudModelPricing>(prev, StringComparer.OrdinalIgnoreCase);
                    foreach (var (key, entry) in upserts)
                    {
                        merged[key] = entry;
                    }

                    return merged;
                });
        }
        catch (Exception ex)
        {
            // Never-throw: a pricing glitch must never break fleet aggregation.
            _logger?.LogDebug(ex, "Model pricing discovery: failed to record the {Target} /models pricing (ignored).", targetName);
        }
    }

    /// <inheritdoc />
    public OllamaCloudModelPricing? TryGet(string? targetName, string? modelId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetName) || string.IsNullOrWhiteSpace(modelId))
            {
                return null;
            }

            var norm = ModelPricingService.NormalizeForLookup(modelId);
            if (norm is null)
            {
                return null;
            }

            if (_store.TryGetValue(targetName.Trim(), out var snapshot) && snapshot.TryGetValue(norm, out var entry))
            {
                return entry;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> TargetsWithPricing
    {
        get
        {
            try
            {
                return _store.Keys.ToArray();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }
    }

    /// <summary>
    /// Extracts the per-1M per-model rates from ONE model object of a OpenAI-compatible
    /// <c>/models</c> <c>data</c> array (static; directly unit-testable — see
    /// <c>ModelPricingDiscoveryServiceTests</c>).
    /// <para>
    /// Contract: <c>id</c> must be a non-blank JSON string, and <c>pricing</c> must be a JSON
    /// object (missing / null / wrong shape → no entry). Fields read: <c>prompt</c> →
    /// <see cref="OllamaCloudModelPricing.InputPricePerMillion"/>, <c>completion</c> →
    /// <see cref="OllamaCloudModelPricing.OutputPricePerMillion"/>,
    /// <c>input_cache_read</c> → <see cref="OllamaCloudModelPricing.CachedInputPricePerMillion"/>.
    /// Each value accepts a JSON string (<see cref="decimal"/> parse,
    /// <c>(double)(d × 1_000_000)</c> — exact for the canonical OpenRouter string shape) or a
    /// JSON number (<c>× 1_000_000</c>); every field is then clamped by
    /// <see cref="PricingOptions.ClampRate"/> (negative / non-finite → null; <c>0</c> kept as a
    /// valid FREE rate). All three fields null → returns null (the model has no usable pricing
    /// and is not stored). Unknown properties are ignored (forward-compatible). Never throws.
    /// </para>
    /// </summary>
    internal static OllamaCloudModelPricing? TryExtractPricing(JsonObject modelNode)
    {
        try
        {
            if (TryGetModelIdKey(modelNode) is null)
            {
                return null;
            }

            var pricing = modelNode["pricing"] as JsonObject;
            if (pricing is null)
            {
                return null;
            }

            var input = ParsePerTokenRate(pricing["prompt"]);
            var cached = ParsePerTokenRate(pricing["input_cache_read"]);
            var output = ParsePerTokenRate(pricing["completion"]);

            if (input is null && cached is null && output is null)
            {
                return null;
            }

            return new OllamaCloudModelPricing
            {
                InputPricePerMillion = input,
                CachedInputPricePerMillion = cached,
                OutputPricePerMillion = output,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The model's normalized storage/lookup key: <c>id</c> must be a non-blank JSON string,
    /// then <see cref="ModelPricingService.NormalizeForLookup"/> (trim + <c>:cloud</c> /
    /// <c>-cloud</c> stripped; other tags preserved). Null when absent / not a string / blank.
    /// </summary>
    private static string? TryGetModelIdKey(JsonObject modelNode)
    {
        if (modelNode["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) ||
            string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return ModelPricingService.NormalizeForLookup(id);
    }

    /// <summary>
    /// Parses one per-token pricing value to a clamped per-1M rate, or null: JSON string →
    /// <see cref="decimal"/> (<see cref="NumberStyles.Float"/>, InvariantCulture) ×
    /// 1_000_000 as decimal, cast to double (exact for the canonical OpenRouter shape);
    /// JSON number → double × 1_000_000; anything else (missing, null, bool, object, array,
    /// non-numeric string, "NaN") → null. The result is then clamped by
    /// <see cref="PricingOptions.ClampRate"/> (negative / non-finite → null; 0 kept = free).
    /// </summary>
    private static double? ParsePerTokenRate(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        double? perMillion = value.GetValueKind() switch
        {
            JsonValueKind.String when value.TryGetValue<string>(out var s) &&
                decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var perToken) =>
                (double)(perToken * PerTokenToPerMillionDecimal),
            JsonValueKind.Number when value.TryGetValue<double>(out var rate) =>
                rate * PerTokenToPerMillionDouble,
            _ => null,
        };

        return PricingOptions.ClampRate(perMillion);
    }

    /// <summary>Builds an immutable snapshot from the (already normalized-keyed) upserts.</summary>
    private static Dictionary<string, OllamaCloudModelPricing> BuildSnapshot(
        List<KeyValuePair<string, OllamaCloudModelPricing>> upserts)
    {
        var snapshot = new Dictionary<string, OllamaCloudModelPricing>(upserts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in upserts)
        {
            snapshot[key] = entry;
        }

        return snapshot;
    }
}
