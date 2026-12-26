using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Recommendations;

namespace OllamaRouter.Options;

/// <summary>
/// Model class tier for downstream hardware-aware role selection (task #168).
/// <see cref="MoE"/> gates <see cref="UsageRole.BasicModel"/> and
/// <see cref="UsageRole.JuniorDeveloper"/> eligibility, while expert roles rank eligible
/// <see cref="MoE"/> and <see cref="Expert"/> models by <see cref="CandidateModel.QualityRank"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CandidateModelClass>))]
public enum CandidateModelClass
{
    /// <summary>Lightweight-active MoE tier (per-model CPU-offload eligibility via <see cref="CandidateModel.AllowCpuOffload"/>).</summary>
    MoE = 0,

    /// <summary>Dense/flagship expert tier (ineligible for BasicModel and JuniorDeveloper roles).</summary>
    Expert = 1
}

/// <summary>
/// A single candidate model entry in the curated benchmark catalog.
/// One record per (name, quantization) pair; roles are data, not exclusive.
/// The trailing optional parameters (task #166) default to conservative values so every
/// pre-existing positional/named caller keeps compiling: unknown/synthetic models stay
/// dense-strict (<see cref="CandidateModelClass.Expert"/>, no CPU offload) and fall back
/// to the parametric sizing formulas (<see cref="EstimatedWeightsMB"/> /
/// <see cref="KvBytesPerToken"/> null).
/// <para>
/// <see cref="MmapOffloadableWeightsMB"/> (task #182, SSD Engram offloading) declares the
/// SSD-offloadable Engram weights (<c>per_layer_token_embd.weight</c> in Qwen4-series
/// <c>qwen4exp</c> models) in MiB: <c>null</c> means the model has no offloadable Engram
/// weights (all non-Qwen4 entries and synthetic models). When set it must be positive,
/// finite and strictly smaller than the effective full-weights size, so the resident core
/// weights always stay positive.
/// </para>
/// </summary>
public sealed record CandidateModel(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("roles")] IReadOnlyList<UsageRole> Roles,
    [property: JsonPropertyName("architecture")] string Architecture,
    [property: JsonPropertyName("totalParams")] long TotalParams,
    [property: JsonPropertyName("activeParams")] long? ActiveParams,
    [property: JsonPropertyName("quantization")] string Quantization,
    [property: JsonPropertyName("bitsPerWeight")] int BitsPerWeight,
    [property: JsonPropertyName("layers")] int Layers,
    [property: JsonPropertyName("kvHeads")] int KvHeads,
    [property: JsonPropertyName("headDim")] int HeadDim,
    [property: JsonPropertyName("nativeContext")] int NativeContext,
    [property: JsonPropertyName("defaultContext")] int DefaultContext,
    [property: JsonPropertyName("modelClass")] CandidateModelClass ModelClass = CandidateModelClass.Expert,
    [property: JsonPropertyName("allowCpuOffload")] bool AllowCpuOffload = false,
    [property: JsonPropertyName("estimatedWeightsMB")] double? EstimatedWeightsMB = null,
    [property: JsonPropertyName("kvBytesPerToken")] double? KvBytesPerToken = null,
    [property: JsonPropertyName("family")] string Family = "",
    [property: JsonPropertyName("qualityRank")] int QualityRank = 0,
    [property: JsonPropertyName("benchmarks")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<CandidateModelBenchmark>? Benchmarks = null,
    [property: JsonPropertyName("mmapOffloadableWeightsMB")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? MmapOffloadableWeightsMB = null);

/// <summary>
/// Wire/file schema v1 for an externalized candidate model catalog (<c>models.json</c> hosted
/// remotely, cached in AppData for air-gapped deployments, or embedded as fallback).
/// </summary>
public sealed record CandidateModelCatalogDocument(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion = 1,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt = null,
    [property: JsonPropertyName("benchmarkContextLadder")] IReadOnlyList<int>? BenchmarkContextLadder = null,
    [property: JsonPropertyName("roleFamilyPreference")] Dictionary<string, IReadOnlyList<string>>? RoleFamilyPreference = null,
    [property: JsonPropertyName("models")] IReadOnlyList<CandidateModel>? Models = null);

/// <summary>
/// Options for the candidate model catalog used by the micro-benchmark engine (task #28) and
/// hardware-aware capability/recommendation services. Loaded dynamically from the remote
/// catalog URL (with AppData <c>models.json</c> cache/override and embedded fallback).
/// </summary>
public sealed class CandidateModelCatalogOptions
{
    /// <summary>Viability floor for decode throughput. Frozen constant, not user-configurable.</summary>
    public const double MinViableTokensPerSecond = 20.0;

    /// <summary>Role-eligibility floor: a (model, node) pair only contributes when its largest
    /// viable (≥ MinViableTokensPerSecond) measured context is ≥ this many tokens (task #168).</summary>
    public const int MinEligibleContextTokens = 131_072;

    /// <summary>Fast-memory occupancy ceiling: weights + KV must stay ≤ 92% of TotalFastMemoryMB.</summary>
    public const double FastMemoryOccupancyLimit = 0.92;

    /// <summary>Fixed working-set reserve (MiB) for the lazy-mmap (<c>use_mmap: true</c>)
    /// residency model (task #182; CR 2026-12-09 decision: no scaling fraction, no DeltaNet
    /// headroom term). Applied as <c>min(reserve, MmapOffloadableWeightsMB)</c> — an entry
    /// whose offloadable weights are smaller than the reserve only "saves" the difference,
    /// never a negative amount.</summary>
    public const double MmapWorkingSetReserveMB = 2048.0;

    /// <summary>Default KV-cache dtype assumption (Ollama default); bytes per KV element.</summary>
    public const int KvCacheBytesPerElement = 2; // f16

    /// <summary>
    /// Default benchmark context ladder (tokens), ascending — the empirical breakpoints of the
    /// curated <c>jetelain/*</c> catalog (task #167): 32k / 48k / 64k / 96k / 128k / 160k /
    /// 192k / 256k. <c>131072</c> (128k) is the downstream role-eligibility floor
    /// (hardware-aware role selection requires ≥ 128k viable context).
    /// </summary>
    public static readonly IReadOnlyList<int> DefaultBenchmarkContextLadder =
        new[] { 32768, 49152, 65536, 98304, 131072, 163840, 196608, 262144 };

    /// <summary>
    /// Default role-specific family preference used by <see cref="RecommendationEngine"/> when
    /// tie-breaking equally ranked candidates.
    /// </summary>
    public static readonly IReadOnlyDictionary<UsageRole, IReadOnlyList<string>> DefaultRoleFamilyPreference =
        new Dictionary<UsageRole, IReadOnlyList<string>>
        {
            [UsageRole.BasicModel] = new[] { "Qwen4-35B-A3B", "Qwen3.6-35B-A3B", "Muse-Glimmer-1.5", "Inkling-2-Mini", "Qwen3.8-27B", "Flint" },
            [UsageRole.AgenticChat] = new[] { "Muse-Glimmer-1.5", "Inkling-2-Mini", "Qwen4-35B-A3B", "Qwen3.8-27B", "Qwen3.6-35B-A3B", "Flint" },
            [UsageRole.JuniorDeveloper] = new[] { "Qwen4-35B-A3B", "Qwen3.6-35B-A3B", "Muse-Glimmer-1.5", "Inkling-2-Mini", "Qwen3.8-27B", "Flint" },
            [UsageRole.SoftwareArchitect] = new[] { "Muse-Glimmer-1.5", "Inkling-2-Mini", "Qwen4-35B-A3B", "Qwen3.8-27B", "Qwen3.6-35B-A3B", "Flint" },
            [UsageRole.SeniorDeveloper] = new[] { "Muse-Glimmer-1.5", "Inkling-2-Mini", "Qwen4-35B-A3B", "Qwen3.8-27B", "Qwen3.6-35B-A3B", "Flint" },
        };

    private static readonly Lazy<CandidateModelCatalogDocument> EmbeddedDocument = new(LoadEmbeddedDocumentCore);

    public CandidateModelCatalogOptions()
    {
        BenchmarkContextLadder = DefaultBenchmarkContextLadder;
        RoleFamilyPreference = DefaultRoleFamilyPreference;
        Models = DefaultModels;
    }

    private CandidateModelCatalogOptions(bool _)
    {
    }

    /// <summary>
    /// Default benchmark context ladder (tokens), ascending.
    /// </summary>
    public IReadOnlyList<int> BenchmarkContextLadder { get; set; } = DefaultBenchmarkContextLadder;

    /// <summary>
    /// Role-specific family preference order (Ordinal match on <see cref="CandidateModel.Family"/>).
    /// </summary>
    public IReadOnlyDictionary<UsageRole, IReadOnlyList<string>> RoleFamilyPreference { get; set; } = DefaultRoleFamilyPreference;

    /// <summary>
    /// The curated candidate model list. Defaults to <see cref="DefaultModels"/> (loaded from the
    /// embedded <c>Options/models.json</c> resource).
    /// </summary>
    public IReadOnlyList<CandidateModel> Models { get; set; } = Array.Empty<CandidateModel>();

    /// <summary>
    /// The curated default catalog loaded from the embedded <c>Options/models.json</c> resource
    /// (11 verified <c>jetelain/*</c> models). CPU-offload eligibility is encoded per model via
    /// <see cref="CandidateModel.AllowCpuOffload"/> rather than assumed for all MoE architectures.
    /// </summary>
    public static IReadOnlyList<CandidateModel> DefaultModels =>
        EmbeddedDocument.Value.Models
        ?? throw new InvalidOperationException("Embedded models.json resource contains no models.");

    /// <summary>
    /// Loads the embedded <c>Options/models.json</c> catalog document (AOT-safe via
    /// <see cref="Assembly.GetManifestResourceStream(string)"/> and
    /// <see cref="OllamaRouterJsonSerializerContext.Default"/>).
    /// </summary>
    public static CandidateModelCatalogOptions LoadEmbeddedCatalog(out DateTimeOffset? updatedAt)
    {
        var doc = EmbeddedDocument.Value;
        if (!TryValidateDocument(doc, out var catalog, out updatedAt, out var error) || catalog is null)
        {
            throw new InvalidOperationException($"Embedded models.json resource is invalid: {error}");
        }

        return catalog;
    }

    /// <summary>
    /// Parses and validates a raw <c>models.json</c> payload using the source-generated AOT JSON
    /// context. Returns false with a diagnostic message on invalid JSON or invariant violations.
    /// </summary>
    public static bool TryParseAndValidateDocument(
        string json,
        out CandidateModelCatalogOptions? catalog,
        out DateTimeOffset? updatedAt,
        out string? error)
    {
        catalog = null;
        updatedAt = null;
        error = null;

        if (string.IsNullOrEmpty(json))
        {
            error = "Catalog JSON payload is empty.";
            return false;
        }

        if (json[0] == '\uFEFF')
        {
            json = json[1..];
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Catalog JSON payload is empty.";
            return false;
        }

        CandidateModelCatalogDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.CandidateModelCatalogDocument);
        }
        catch (JsonException ex)
        {
            error = $"Invalid catalog JSON: {ex.Message}";
            return false;
        }

        return TryValidateDocument(doc, out catalog, out updatedAt, out error);
    }

    internal static bool TryValidateDocument(
        CandidateModelCatalogDocument? doc,
        out CandidateModelCatalogOptions? catalog,
        out DateTimeOffset? updatedAt,
        out string? error)
    {
        catalog = null;
        updatedAt = null;
        error = null;

        if (doc is null)
        {
            error = "Catalog document deserialized to null.";
            return false;
        }

        if (doc.SchemaVersion != 1)
        {
            error = $"Unsupported catalog schemaVersion '{doc.SchemaVersion}' (expected 1).";
            return false;
        }

        if (doc.Models is null || doc.Models.Count == 0)
        {
            error = "Catalog 'models' array is missing or empty.";
            return false;
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < doc.Models.Count; i++)
        {
            var model = doc.Models[i];
            if (model is null)
            {
                error = $"Catalog entry at index {i} is null.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(model.Name))
            {
                error = $"Catalog entry at index {i} has an empty name.";
                return false;
            }

            var trimmedName = model.Name.Trim();
            if (!seenNames.Add(trimmedName))
            {
                error = $"Duplicate catalog model name '{model.Name}'.";
                return false;
            }

            if (model.Roles is null || model.Roles.Count == 0)
            {
                error = $"Catalog model '{model.Name}' has no roles.";
                return false;
            }

            if (model.Roles.Any(r => !Enum.IsDefined(r)))
            {
                error = $"Catalog model '{model.Name}' contains an undefined role.";
                return false;
            }

            if (!Enum.IsDefined(model.ModelClass))
            {
                error = $"Catalog model '{model.Name}' has an undefined modelClass.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(model.Architecture))
            {
                error = $"Catalog model '{model.Name}' has an empty architecture.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(model.Quantization))
            {
                error = $"Catalog model '{model.Name}' has an empty quantization.";
                return false;
            }

            if (model.TotalParams <= 0 ||
                model.BitsPerWeight <= 0 ||
                model.Layers <= 0 ||
                model.KvHeads <= 0 ||
                model.HeadDim <= 0 ||
                model.NativeContext <= 0 ||
                model.DefaultContext <= 0)
            {
                error = $"Catalog model '{model.Name}' has non-positive structural sizing parameters.";
                return false;
            }

            if (model.ActiveParams is { } active && active <= 0)
            {
                error = $"Catalog model '{model.Name}' has non-positive activeParams.";
                return false;
            }

            if (model.EstimatedWeightsMB is { } weights && (!double.IsFinite(weights) || weights <= 0))
            {
                error = $"Catalog model '{model.Name}' has invalid estimatedWeightsMB.";
                return false;
            }

            if (model.KvBytesPerToken is { } kv && (!double.IsFinite(kv) || kv <= 0))
            {
                error = $"Catalog model '{model.Name}' has invalid kvBytesPerToken.";
                return false;
            }

            if (model.MmapOffloadableWeightsMB is { } mmapWeightsMB &&
                (!double.IsFinite(mmapWeightsMB) || mmapWeightsMB <= 0 ||
                 mmapWeightsMB >= CandidateSizingCalculator.ComputeEffectiveWeightsMB(model)))
            {
                error = $"Catalog model '{model.Name}' has invalid mmapOffloadableWeightsMB.";
                return false;
            }

            if (model.QualityRank < 0)
            {
                error = $"Catalog model '{model.Name}' has negative qualityRank.";
                return false;
            }

            if (model.Benchmarks is not null)
            {
                var seenBenchmarks = new HashSet<(string Name, string Hardware)>();
                for (var bIdx = 0; bIdx < model.Benchmarks.Count; bIdx++)
                {
                    var benchmark = model.Benchmarks[bIdx];
                    if (benchmark is null)
                    {
                        error = $"Catalog model '{model.Name}' has a null benchmark entry at index {bIdx}.";
                        return false;
                    }

                    if (string.IsNullOrWhiteSpace(benchmark.Name))
                    {
                        error = $"Catalog model '{model.Name}' has a benchmark entry with an empty name.";
                        return false;
                    }

                    var key = (benchmark.Name.Trim().ToUpperInvariant(), (benchmark.Hardware ?? string.Empty).Trim().ToUpperInvariant());
                    if (!seenBenchmarks.Add(key))
                    {
                        error = $"Catalog model '{model.Name}' has duplicate benchmark '{benchmark.Name}' for hardware '{benchmark.Hardware ?? ""}'.";
                        return false;
                    }

                    if (!double.IsFinite(benchmark.Score) || benchmark.Score < 0)
                    {
                        error = $"Catalog model '{model.Name}' benchmark '{benchmark.Name}' has invalid score.";
                        return false;
                    }

                    if (benchmark.InputTokens < 0 ||
                        (benchmark.CachedInputTokens is { } cached && cached < 0) ||
                        benchmark.OutputTokens < 0)
                    {
                        error = $"Catalog model '{model.Name}' benchmark '{benchmark.Name}' has negative token counts.";
                        return false;
                    }

                    if (!double.IsFinite(benchmark.DurationSeconds) || benchmark.DurationSeconds <= 0)
                    {
                        error = $"Catalog model '{model.Name}' benchmark '{benchmark.Name}' has non-positive durationSeconds.";
                        return false;
                    }

                    if (!double.IsFinite(benchmark.OutputTokensPerSecond) || benchmark.OutputTokensPerSecond <= 0)
                    {
                        error = $"Catalog model '{model.Name}' benchmark '{benchmark.Name}' has non-positive outputTokensPerSecond.";
                        return false;
                    }

                    if (benchmark.InputTokensPerSecond is { } inTps && (!double.IsFinite(inTps) || inTps <= 0))
                    {
                        error = $"Catalog model '{model.Name}' benchmark '{benchmark.Name}' has invalid inputTokensPerSecond.";
                        return false;
                    }
                }
            }
        }

        IReadOnlyList<int> ladder;
        if (doc.BenchmarkContextLadder is null)
        {
            ladder = DefaultBenchmarkContextLadder;
        }
        else
        {
            if (doc.BenchmarkContextLadder.Count == 0 || doc.BenchmarkContextLadder.Any(v => v <= 0))
            {
                error = "Catalog 'benchmarkContextLadder' must be non-empty and contain only positive integers.";
                return false;
            }

            ladder = doc.BenchmarkContextLadder.Distinct().Order().ToArray();
        }

        IReadOnlyDictionary<UsageRole, IReadOnlyList<string>> rolePreference;
        if (doc.RoleFamilyPreference is null)
        {
            rolePreference = DefaultRoleFamilyPreference;
        }
        else
        {
            var parsed = new Dictionary<UsageRole, IReadOnlyList<string>>();
            foreach (var (key, families) in doc.RoleFamilyPreference)
            {
                if (families is null)
                {
                    continue;
                }

                if (Enum.TryParse<UsageRole>(key, ignoreCase: true, out var role) && Enum.IsDefined(role) ||
                    RoleAlias.TryFromAlias(key, out role))
                {
                    parsed[role] = families
                        .Where(f => !string.IsNullOrWhiteSpace(f))
                        .Select(f => f.Trim())
                        .ToArray();
                }
            }

            rolePreference = parsed;
        }

        updatedAt = doc.UpdatedAt;
        catalog = new CandidateModelCatalogOptions(false)
        {
            BenchmarkContextLadder = ladder,
            RoleFamilyPreference = rolePreference,
            Models = doc.Models
        };
        return true;
    }

    private static CandidateModelCatalogDocument LoadEmbeddedDocumentCore()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(".models.json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                "The embedded candidate model catalog resource (models.json) is missing from the OllamaRouter assembly.");

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        var doc = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.CandidateModelCatalogDocument)
            ?? throw new InvalidOperationException("Embedded models.json resource deserialized to null.");

        if (!TryValidateDocument(doc, out _, out _, out var error))
        {
            throw new InvalidOperationException($"Embedded models.json resource failed validation: {error}");
        }

        return doc;
    }
}
