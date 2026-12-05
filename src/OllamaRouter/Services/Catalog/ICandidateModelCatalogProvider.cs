using OllamaRouter.Options;

namespace OllamaRouter.Services.Catalog;

/// <summary>
/// Provenance of the currently active candidate model catalog snapshot.
/// </summary>
public enum CandidateCatalogSource
{
    /// <summary>Loaded from the embedded <c>Options/models.json</c> fallback resource.</summary>
    Embedded = 0,

    /// <summary>Loaded from the local AppData <c>models.json</c> file (cached or air-gapped).</summary>
    LocalFile = 1,

    /// <summary>Fetched from the configured remote <c>models.json</c> endpoint.</summary>
    Remote = 2
}

/// <summary>
/// Immutable snapshot of the active candidate model catalog and its provenance.
/// </summary>
public sealed record CandidateCatalogSnapshot(
    CandidateModelCatalogOptions Catalog,
    CandidateCatalogSource Source,
    DateTimeOffset LoadedAt,
    string? SourceDetail = null,
    DateTimeOffset? CatalogUpdatedAt = null);

/// <summary>
/// Provides the live curated candidate model catalog (remote-first with AppData cache/air-gapped
/// file and embedded <c>models.json</c> fallback) for benchmarking, recommendations, and runtime
/// CPU-offload capability checks.
/// </summary>
public interface ICandidateModelCatalogProvider
{
    /// <summary>The currently active catalog options.</summary>
    CandidateModelCatalogOptions Current { get; }

    /// <summary>The current immutable catalog snapshot including provenance metadata.</summary>
    CandidateCatalogSnapshot GetSnapshot();

    /// <summary>
    /// Looks up a single unambiguous <see cref="CandidateModel"/> by exact name, implicit
    /// <c>:latest</c> tag, or namespace-stripped name. Returns <c>null</c> when uncataloged or
    /// ambiguous across multiple quantizations.
    /// </summary>
    CandidateModel? FindModel(string? modelName);

    /// <summary>
    /// Resolves whether a model supports CPU offload according to the active catalog (matching
    /// exact name, namespace-stripped name, or family/alias prefix). Returns <c>false</c> when
    /// uncataloged or when matching variants disagree on <see cref="CandidateModel.AllowCpuOffload"/>.
    /// </summary>
    bool TryResolveCpuOffload(string? modelName, out bool allowCpuOffload, out CandidateModel? matchedModel);

    /// <summary>
    /// Attempts to refresh the active catalog from the configured remote URL (persisting valid
    /// payloads to AppData <c>models.json</c>) or from the local AppData file when remote fetch
    /// is disabled or unreachable. Returns <c>true</c> if the active catalog snapshot was updated.
    /// </summary>
    Task<bool> RefreshAsync(CancellationToken cancellationToken = default);
}
