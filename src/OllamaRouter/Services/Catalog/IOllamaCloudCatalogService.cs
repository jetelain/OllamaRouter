namespace OllamaRouter.Services.Catalog;

/// <summary>
/// Provenance of an <see cref="OllamaCloudCatalogResult"/> (task #180): <see cref="Live"/> —
/// the list came from a fresh <c>https://ollama.com/api/tags</c> fetch; <see cref="Stale"/> —
/// the previous successful catalog is served after a failed fetch (up to 24 h);
/// <see cref="Empty"/> — no usable catalog at all (fresh empty upstream or no successful
/// fetch ever): the endpoint's fleet merge then fills the wire list.
/// </summary>
public enum OllamaCloudCatalogSource
{
    Live,
    Stale,
    Empty
}

/// <summary>
/// One resolved full-cloud-catalog read (task #180). <see cref="Models"/> are normalized
/// cloud names (every entry passes
/// <c>OllamaRouter.Endpoints.RouterApi.Models.CloudModelNaming.IsCloudModelName</c>), in
/// catalog order, deduplicated (OrdinalIgnoreCase, first-seen wins).
/// </summary>
public sealed record OllamaCloudCatalogResult(
    IReadOnlyList<string> Models,
    OllamaCloudCatalogSource Source,
    DateTimeOffset FetchedAtUtc);

/// <summary>
/// Server-side fetcher of the full public Ollama Cloud catalog (task #180): GET
/// <c>https://ollama.com/api/tags</c> with in-memory caching and fail-soft fallback.
/// <para>
/// Contract: <see cref="GetCloudModelsAsync"/> NEVER throws on transport / timeout / HTTP /
/// parse failures — it degrades fresh-miss → previous cache (<see cref="OllamaCloudCatalogSource.Stale"/>,
/// up to 24 h) → <c>([], Empty)</c>. Caller cancellation (the passed
/// <see cref="CancellationToken"/>) DOES propagate as <see cref="OperationCanceledException"/>
/// (the client-timeout cancellation of the dedicated 5 s HttpClient is a failure, not a
/// caller cancellation).
/// </para>
/// </summary>
public interface IOllamaCloudCatalogService
{
    /// <summary>
    /// The full Ollama Cloud catalog with the caching / fallback semantics documented on
    /// <see cref="IOllamaCloudCatalogService"/> (30-min live TTL, 5-min empty-response TTL,
    /// 24-h stale fallback, single-flight).
    /// </summary>
    Task<OllamaCloudCatalogResult> GetCloudModelsAsync(CancellationToken cancellationToken = default);
}
