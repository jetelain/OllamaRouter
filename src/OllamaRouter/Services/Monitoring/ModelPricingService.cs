using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaRouter.Options;
using OllamaRouter.Serialization;

namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// <see cref="IModelPricingService"/> implementation (task #176, extended in task #177):
/// resolves the (Input, Cached, Output) per-1M-token USD rates for a model through the
/// per-field precedence cascade:
/// <c>PricingOptions.Models["{target}:{model}"]</c> (target-scoped config, only with a target
/// name) &gt; <c>PricingOptions.Models[model]</c> (config-file-only) &gt; discovered pricing for
/// (target, model) from the target's live OpenAI-compatible <c>/models</c> endpoint (task #177,
/// <see cref="IModelPricingDiscoveryService"/>) &gt; external
/// <c>config/ollama-cloud-pricing.json</c> (hot-reloaded on mtime change, fail-open) &gt;
/// embedded <c>Resources/ollama-cloud-pricing.json</c> (loaded once at construction, AOT-safe)
/// &gt; global <c>PricingOptions</c> fallback (mirrors <c>MonitorStateBuilder.EffectiveRates</c>).
/// The single-argument <see cref="ResolveModel(string?)"/> delegates with a null target — the
/// target-agnostic cascade is byte-identical to #176.
/// <para>
/// <b>Embedded table</b>: read ONCE from the manifest resource via the source-generated
/// <c>OllamaRouterJsonSerializerContext</c> (NEVER a reflection-based <c>Deserialize&lt;T&gt;</c>),
/// keyed by normalized name + <see cref="StringComparer.OrdinalIgnoreCase"/>. Missing / corrupt
/// resource → logged once, treated as an empty table (fail-open; the global fallback applies).
/// </para>
/// <para>
/// <b>External file</b>: an immutable snapshot <c>(lastWriteUtc, table?)</c>. Each resolve checks
/// <see cref="File.GetLastWriteTimeUtc"/> against the cached stamp (a cheap syscall); on change
/// the file is re-read + parsed under a lock and the reference swapped. Absent file → snapshot
/// cleared (embedded applies, silent); corrupt / invalid JSON → the LAST VALID snapshot is kept
/// and an error logged (fail-open — a botched hand-edit must never break routing).
/// </para>
/// </summary>
public sealed class ModelPricingService : IModelPricingService
{
    /// <summary>
    /// Manifest name of the embedded pricing resource (the <c>OllamaRouter.Resources.*</c> name
    /// derived from the csproj <c>&lt;EmbeddedResource Include="Resources\ollama-cloud-pricing.json"
    /// /&gt;</c> item).
    /// </summary>
    internal const string EmbeddedResourceName = "OllamaRouter.Resources.ollama-cloud-pricing.json";

    private readonly IOptionsMonitor<OllamaRouterOptions> _options;
    private readonly ILogger<ModelPricingService>? _logger;
    private readonly string? _externalPath;
    private readonly OllamaCloudPricingTable? _embeddedTable;
    private readonly IModelPricingDiscoveryService? _pricingDiscovery;

    private readonly object _externalGate = new();
    private DateTime? _externalStampUtc;
    private DateTime? _externalAttemptedUtc;
    private OllamaCloudPricingTable? _externalTable;

    /// <summary>
    /// Creates the service. The embedded table is loaded ONCE here (immutable snapshot).
    /// </summary>
    /// <param name="options">The live router options monitor (per-model config + global fallback).</param>
    /// <param name="externalPricingFilePath">
    /// Optional path of the user override file (<c>config/ollama-cloud-pricing.json</c>);
    /// <c>null</c> / whitespace disables the external source. Passed explicitly so unit tests
    /// point at temp directories.
    /// </param>
    /// <param name="logger">Optional logger (fail-open diagnostics).</param>
    /// <param name="pricingDiscovery">
    /// Optional OpenAI-compatible <c>/models</c> pricing discovery store (task #177); without
    /// one the cascade is exactly the #176 cascade (null-tolerant).
    /// </param>
    public ModelPricingService(
        IOptionsMonitor<OllamaRouterOptions> options,
        string? externalPricingFilePath,
        ILogger<ModelPricingService>? logger = null,
        IModelPricingDiscoveryService? pricingDiscovery = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
        _externalPath = string.IsNullOrWhiteSpace(externalPricingFilePath) ? null : externalPricingFilePath;
        _embeddedTable = LoadEmbeddedTable();
        _pricingDiscovery = pricingDiscovery;
    }

    /// <inheritdoc />
    public ModelPricingRates ResolveModel(string? modelName)
    {
        // Target-agnostic: exactly the #176 cascade (null target → the target-scoped config
        // keys and the discovered source are never consulted).
        return ResolveModel(null, modelName);
    }

    /// <inheritdoc />
    public ModelPricingRates ResolveModel(string? targetName, string? modelName)
    {
        var options = _options.CurrentValue;
        var norm = NormalizeForLookup(modelName);
        var targetKey = string.IsNullOrWhiteSpace(targetName) ? null : targetName.Trim();

        // Global fallback rates — EXACT mirror of MonitorStateBuilder.EffectiveRates
        // (input = Prompt ?? Flat ?? 0, output = Completion ?? Flat ?? 0, cached = Cached ?? input);
        // Pricing == null → all zeros.
        var pricing = options.Pricing;
        var globalInput = pricing?.PromptPricePerMillion ?? pricing?.PricePerMillion ?? 0.0;
        var globalOutput = pricing?.CompletionPricePerMillion ?? pricing?.PricePerMillion ?? 0.0;
        var globalCached = pricing?.CachedPromptPricePerMillion;

        ModelPricingOptions? configTargetEntry = null;
        ModelPricingOptions? configEntry = null;
        OllamaCloudModelPricing? externalEntry = null;
        OllamaCloudModelPricing? embeddedEntry = null;
        OllamaCloudModelPricing? discoveredEntry = null;

        if (norm is not null)
        {
            if (pricing?.Models is { } configModels)
            {
                configModels.TryGetValue(norm, out configEntry);

                // Target-scoped config override: the SAME normalized PricingOptions.Models
                // dictionary, plain "{target}:{model}" composite key (OrdinalIgnoreCase
                // comparer; keys are whole-normalized by OllamaRouterOptions.Normalize, and
                // NormalizeForLookup commutes with target+":"+model composition — decision D6).
                if (targetKey is not null)
                {
                    configModels.TryGetValue(targetKey + ":" + norm, out configTargetEntry);
                }
            }

            var externalTable = GetExternalTable();
            if (externalTable?.Models is { } externalModels && externalModels.TryGetValue(norm, out var ee))
            {
                externalEntry = ee;
            }

            if (_embeddedTable?.Models is { } embeddedModels && embeddedModels.TryGetValue(norm, out var be))
            {
                embeddedEntry = be;
            }

            if (targetKey is not null)
            {
                discoveredEntry = _pricingDiscovery?.TryGet(targetKey, norm);
            }
        }

        // Per-field cascade: the first non-null source in the chain wins (task #177 extends
        // the #176 chain with the target-scoped config entry and the discovered source;
        // offPeak is never consulted — peak rates are the conservative baseline, decision 1).
        var input = FirstNonNull(
                configTargetEntry?.InputPricePerMillion,
                configEntry?.InputPricePerMillion,
                discoveredEntry?.InputPricePerMillion,
                externalEntry?.InputPricePerMillion,
                embeddedEntry?.InputPricePerMillion)
            ?? globalInput;

        var cached = FirstNonNull(
                configTargetEntry?.CachedInputPricePerMillion,
                configEntry?.CachedInputPricePerMillion,
                discoveredEntry?.CachedInputPricePerMillion,
                externalEntry?.CachedInputPricePerMillion,
                embeddedEntry?.CachedInputPricePerMillion,
                globalCached)
            ?? input; // an unset cached rate values cached tokens at the resolved input rate

        var output = FirstNonNull(
                configTargetEntry?.OutputPricePerMillion,
                configEntry?.OutputPricePerMillion,
                discoveredEntry?.OutputPricePerMillion,
                externalEntry?.OutputPricePerMillion,
                embeddedEntry?.OutputPricePerMillion)
            ?? globalOutput;

        return new ModelPricingRates(input, cached, output);
    }

    /// <inheritdoc />
    public ModelPricingRates ResolveCloudBaseline()
    {
        var options = _options.CurrentValue;
        return ResolveModel(options.CloudOverflow?.DefaultModel);
    }

    /// <inheritdoc />
    public bool HasUsablePricing =>
        _options.CurrentValue.Pricing?.IsConfigured == true ||
        _embeddedTable?.Models is { Count: > 0 } ||
        // GetExternalTable() is the existing mtime-stamped accessor: one cheap syscall per
        // check, no re-parse on an unchanged file; never throws (fail-open).
        GetExternalTable()?.Models is { Count: > 0 } ||
        (_pricingDiscovery?.TargetsWithPricing.Count ?? 0) > 0;

    /// <summary>
    /// Normalizes a model name for pricing-table lookup (shared static; the resolver and
    /// <c>OllamaRouterOptions.Normalize</c> both use it, so keys and lookups always agree):
    /// <c>null</c> / whitespace-only → <c>null</c> (no table match → the caller falls back to the
    /// global rates); trim whitespace; strip a trailing <c>:cloud</c> (else <c>-cloud</c>) suffix
    /// case-insensitively. ALL other tags are PRESERVED (<c>gpt-oss:20b</c> keeps <c>:20b</c>;
    /// <c>beam:latest</c> does NOT match <c>beam</c>). Lookups then use
    /// <see cref="StringComparer.OrdinalIgnoreCase"/>.
    /// </summary>
    public static string? NormalizeForLookup(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        var name = modelName.Trim();

        if (name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^":cloud".Length];
        }
        else if (name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^"-cloud".Length];
        }

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>
    /// Returns the current external override table (hot-reloaded on mtime change), or
    /// <c>null</c> when the file is absent / has no models. Never throws (fail-open).
    /// </summary>
    private OllamaCloudPricingTable? GetExternalTable()
    {
        if (_externalPath is null)
        {
            return null;
        }

        lock (_externalGate)
        {
            if (!File.Exists(_externalPath))
            {
                // Absent → snapshot cleared (silent; absence is normal). The embedded table
                // (and lower sources) now apply.
                _externalTable = null;
                _externalStampUtc = null;
                _externalAttemptedUtc = null;
                return null;
            }

            var mtime = File.GetLastWriteTimeUtc(_externalPath);

            if (_externalAttemptedUtc is { } attempted && attempted == mtime)
            {
                // This exact version was already read (success or failure) → reuse the last
                // valid table without re-reading or re-logging.
                return _externalTable;
            }

            try
            {
                var json = File.ReadAllText(_externalPath);
                var parsed = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.OllamaCloudPricingTable);
                if (parsed is null || parsed.Models is null)
                {
                    // A valid-but-empty object (no "models") → an empty external table; the
                    // embedded table + lower sources apply for every field.
                    _externalTable = null;
                }
                else
                {
                    NormalizeTableInPlace(parsed);
                    _externalTable = parsed;
                }

                _externalStampUtc = mtime;
                _externalAttemptedUtc = mtime;
                return _externalTable;
            }
            catch (Exception ex)
            {
                // Corrupt / invalid JSON (incl. a non-object root) → keep the LAST VALID
                // snapshot and log an error (fail-open; a botched hand-edit never breaks
                // routing). The attempt stamp is recorded so the same version is not re-read
                // (or re-logged) on every resolve.
                _logger?.LogError(
                    "OllamaRouter: failed to parse the external Ollama Cloud pricing file {Path}; keeping the last valid snapshot. {Error}",
                    _externalPath,
                    ex.Message);
                _externalAttemptedUtc = mtime;
                return _externalTable;
            }
        }
    }

    /// <summary>
    /// Loads the embedded baseline table ONCE (manifest resource + source-generated context),
    /// normalizing its keys in place. Missing / corrupt resource → logged, <c>null</c> (fail-open
    /// → the global fallback applies).
    /// </summary>
    private OllamaCloudPricingTable? LoadEmbeddedTable()
    {
        try
        {
            using var stream = typeof(ModelPricingService).Assembly.GetManifestResourceStream(EmbeddedResourceName);
            if (stream is null)
            {
                _logger?.LogWarning(
                    "OllamaRouter: embedded Ollama Cloud pricing resource '{Resource}' was not found; using the global pricing fallback only.",
                    EmbeddedResourceName);
                return null;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var json = reader.ReadToEnd();
            var table = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.OllamaCloudPricingTable);
            if (table is null || table.Models is null)
            {
                _logger?.LogWarning(
                    "OllamaRouter: the embedded Ollama Cloud pricing resource '{Resource}' is empty; using the global pricing fallback only.",
                    EmbeddedResourceName);
                return null;
            }

            NormalizeTableInPlace(table);
            return table;
        }
        catch (Exception ex)
        {
            _logger?.LogError(
                "OllamaRouter: failed to load the embedded Ollama Cloud pricing resource '{Resource}': {Error}. Using the global pricing fallback only.",
                EmbeddedResourceName,
                ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Re-keys a parsed table's <c>Models</c> dictionary by normalized name (strip
    /// <c>:cloud</c> / <c>-cloud</c>, trim) with <see cref="StringComparer.OrdinalIgnoreCase"/> so
    /// lookups (already normalized) always match regardless of the file's original casing. Mutates
    /// the (newly deserialized, service-owned) table in place.
    /// </summary>
    private static void NormalizeTableInPlace(OllamaCloudPricingTable table)
    {
        if (table.Models is not { Count: > 0 } models)
        {
            return;
        }

        var normalized = new Dictionary<string, OllamaCloudModelPricing>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, entry) in models)
        {
            var key = NormalizeForLookup(rawKey);
            if (key is not null)
            {
                normalized[key] = entry ?? new OllamaCloudModelPricing();
            }
        }

        table.Models = normalized;
    }

    /// <summary>Returns the first non-null value in the chain, or <c>null</c>.</summary>
    private static double? FirstNonNull(params double?[] values)
    {
        foreach (var value in values)
        {
            if (value.HasValue)
            {
                return value.Value;
            }
        }

        return null;
    }
}
