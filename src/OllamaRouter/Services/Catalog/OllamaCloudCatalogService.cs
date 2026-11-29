namespace OllamaRouter.Services.Catalog;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using OllamaRouter.Endpoints.RouterApi.Models;

/// <summary>
/// Task #180 — fail-soft Ollama Cloud catalog with layered caching:
/// <list type="bullet">
/// <item><c>Live</c> — a fresh successful <c>GET https://ollama.com/api/tags</c> (30-minute TTL for
/// a non-empty fetch; a successful 200 with a zero-entry <c>models</c> array is a valid but
/// degenerate upstream response and is cached shorter — 5 minutes — with
/// <see cref="OllamaCloudCatalogSource.Empty"/>, so the endpoint's fleet merge still fills the list),</item>
/// <item><c>Stale</c> — after a fetch failure (timeout, transport error, non-2xx, malformed JSON,
/// missing/non-array <c>models</c>), the previous successful catalog is served for up to 24 hours, then</item>
/// <item><c>Empty</c> — <c>([], Empty)</c> when there is nothing usable left.</item>
/// </list>
/// Never throws on upstream failure — only caller cancellation propagates
/// (<see cref="OperationCanceledException"/>). A <see cref="SemaphoreSlim"/>(1,1) single-flight gate
/// with a freshness re-check inside the gate prevents a thundering-herd re-fetch when the TTL
/// lapses under concurrent callers (the Setup Wizard re-fetches on entry, on toggle, and on
/// target-add).
///
/// All TTL decisions are made against the injectable <see cref="TimeProvider"/> (deterministic in
/// tests). The <see cref="IMemoryCache"/> is used as the storage for the two cache slots; its
/// built-in expiration clock is the process wall clock and is deliberately NOT relied on, so the
/// slot TTLs above are enforced explicitly by comparing the stored fetch timestamp against
/// <see cref="TimeProvider.GetUtcNow()"/>.
///
/// Registered as a singleton with the dedicated "OllamaCloudCatalog" HttpClient (5 s timeout,
/// 10 s pooled-connection lifetime — the same dedicated-client convention as "LivenessProbe" /
/// "HardwareProbe" / "ModelPull").
/// </summary>
public sealed class OllamaCloudCatalogService : IOllamaCloudCatalogService
{
    private const string LiveKey = "ollama-cloud-catalog:live";
    private const string StaleKey = "ollama-cloud-catalog:stale";

    /// <summary>Live TTL for a successful non-empty fetch (within the task's 15–60 min band).</summary>
    private static readonly TimeSpan LiveTtl = TimeSpan.FromMinutes(30);

    /// <summary>Short TTL for a successful-but-empty (degenerate) upstream response.</summary>
    private static readonly TimeSpan EmptyResponseTtl = TimeSpan.FromMinutes(5);

    /// <summary>How long a previous successful catalog survives after fetch failures.</summary>
    private static readonly TimeSpan StaleTtl = TimeSpan.FromHours(24);

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _memoryCache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    /// <summary>One cache slot: the fetched names + when the underlying live fetch succeeded.</summary>
    private sealed record CacheEntry(IReadOnlyList<string> Models, DateTimeOffset FetchedAtUtc);

    /// <summary>
    /// Creates the service. <paramref name="timeProvider"/> defaults to <see cref="TimeProvider.System"/>
    /// (the exact optional-<see cref="TimeProvider"/> convention of <c>TargetFailureStreakService</c>)
    /// and <paramref name="logger"/> to a null logger when not provided.
    /// </summary>
    public OllamaCloudCatalogService(
        HttpClient httpClient,
        IMemoryCache memoryCache,
        TimeProvider? timeProvider = null,
        ILogger<OllamaCloudCatalogService>? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _memoryCache = memoryCache ?? throw new ArgumentNullException(nameof(memoryCache));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<OllamaCloudCatalogResult> GetCloudModelsAsync(CancellationToken cancellationToken = default)
    {
        // Fast path: a fresh live-slot entry — no network at all.
        if (TryGetLive(out var live))
        {
            return Task.FromResult(live);
        }

        return FetchWithSingleFlightAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the live slot when its manual TTL has not lapsed (non-empty entries live 30 min,
    /// degenerate empty entries 5 min) — all TTL math against the injected clock.
    /// </summary>
    private bool TryGetLive(out OllamaCloudCatalogResult result)
    {
        result = default!;
        var now = _timeProvider.GetUtcNow();
        if (_memoryCache.TryGetValue<CacheEntry>(LiveKey, out var entry)
            && entry is not null
            && now - entry.FetchedAtUtc < (entry.Models.Count > 0 ? LiveTtl : EmptyResponseTtl))
        {
            result = new OllamaCloudCatalogResult(
                entry.Models,
                entry.Models.Count > 0 ? OllamaCloudCatalogSource.Live : OllamaCloudCatalogSource.Empty,
                entry.FetchedAtUtc);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Single-flight live fetch: the gate serializes refetchers (thundering-herd protection) and a
    /// freshness re-check inside the gate lets late arrivals take the fast path instead of
    /// refetching.
    /// </summary>
    private async Task<OllamaCloudCatalogResult> FetchWithSingleFlightAsync(CancellationToken cancellationToken)
    {
        await _fetchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check under the gate — an earlier waiter may have just refreshed the slot.
            if (TryGetLive(out var fresh))
            {
                return fresh;
            }

            try
            {
                var fetchedAt = _timeProvider.GetUtcNow();
                var names = await FetchLiveModelsAsync(cancellationToken).ConfigureAwait(false);

                var liveEntry = new CacheEntry(names, fetchedAt);
                _memoryCache.Set(LiveKey, liveEntry);
                if (names.Count > 0)
                {
                    // Refresh the longer-lived fallback slot on every successful non-empty fetch.
                    _memoryCache.Set(StaleKey, liveEntry);
                }

                if (names.Count > 0)
                {
                    _logger?.LogDebug(
                        "Fetched Ollama Cloud catalog: {ModelCount} models (source: live).", names.Count);
                    return new OllamaCloudCatalogResult(names, OllamaCloudCatalogSource.Live, fetchedAt);
                }

                // A valid but degenerate upstream response: cache short, fleet merge fills the gap.
                _logger?.LogDebug(
                    "Ollama Cloud catalog came back empty (HTTP 200, zero models) — cached for {EmptyTtlMinutes} minutes.",
                    EmptyResponseTtl.TotalMinutes);
                return new OllamaCloudCatalogResult(names, OllamaCloudCatalogSource.Empty, fetchedAt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The caller's own cancellation propagates (rethrown); everything else — the
                // HttpClient 5 s timeout surfacing as an OperationCanceledException without caller
                // cancellation, HttpRequestException, non-2xx, malformed JSON, missing `models` —
                // is a fetch failure: fail soft to the stale slot or empty.
                _logger?.LogWarning(
                    "Ollama Cloud catalog fetch failed ({ExceptionType}: {Message}) — serving stale or empty fallback.",
                    ex.GetType().Name, ex.Message);
                return GetStaleOrEmpty();
            }
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    /// <summary>Stale fallback: the previous successful catalog for up to 24 h, else <c>([], Empty)</c>.</summary>
    private OllamaCloudCatalogResult GetStaleOrEmpty()
    {
        var now = _timeProvider.GetUtcNow();
        if (_memoryCache.TryGetValue<CacheEntry>(StaleKey, out var stale)
            && stale is not null
            && stale.Models.Count > 0
            && now - stale.FetchedAtUtc < StaleTtl)
        {
            return new OllamaCloudCatalogResult(stale.Models, OllamaCloudCatalogSource.Stale, stale.FetchedAtUtc);
        }

        return new OllamaCloudCatalogResult([], OllamaCloudCatalogSource.Empty, now);
    }

    /// <summary>
    /// GET https://ollama.com/api/tags and parse the normalized cloud names. Non-2xx, malformed
    /// JSON, and a missing or non-array <c>models</c> property all throw (treated as fetch
    /// failures by the caller). Each <c>models[]</c> entry's <c>name</c> is read with a fallback to
    /// <c>model</c> (live shape: both carry the same value); blank names are skipped.
    /// </summary>
    private async Task<IReadOnlyList<string>> FetchLiveModelsAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient
            .GetAsync("https://ollama.com/api/tags", cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            throw new InvalidOperationException($"ollama.com/api/tags returned {(int)response.StatusCode} {response.StatusCode}.");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // JsonNode.Parse — the established pattern in OllamaModelCatalogClient /
        // ModelCatalogCacheService (the server assembly is exempt from strict AOT JSON context
        // rules via its existing NoWarn set; this service adds no reflection).
        var root = System.Text.Json.Nodes.JsonNode.Parse(body);
        if (root is not System.Text.Json.Nodes.JsonObject obj
            || obj["models"] is not System.Text.Json.Nodes.JsonArray models)
        {
            throw new InvalidOperationException("ollama.com/api/tags response has no `models` array.");
        }

        var names = new List<string>(models.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in models)
        {
            // `name` with a fallback to `model` (live shape carries both with the same value).
            var rawName = entry?["name"]?.ToString() ?? entry?["model"]?.ToString();
            var cloudName = CloudModelNaming.ToCloudModelName(rawName);
            if (cloudName is not null && seen.Add(cloudName))
            {
                names.Add(cloudName); // dedupe case-insensitively, first-seen (catalog) order
            }
        }

        return names;
    }
}
