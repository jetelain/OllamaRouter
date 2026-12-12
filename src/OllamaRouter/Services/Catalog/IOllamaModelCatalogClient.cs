using System.Text.Json.Nodes;
using OllamaRouter.Options;
using OllamaRouter.Services.ModelUninstall;
using OllamaRouter.Services.Preload;

namespace OllamaRouter.Services.Catalog;

/// <summary>
/// Fetches and merges Ollama model catalogs (local + remote), and allows checking whether a
/// given model is currently loaded in memory locally.
/// </summary>
public interface IOllamaModelCatalogClient
{
    /// <summary>
    /// Merges the models exposed via /api/tags by the local and remote instances.
    /// Local models take priority in case of duplicates.
    /// </summary>
    Task<JsonArray> GetMergedTagsAsync(string? localUrl, string? remoteUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges the models exposed via /v1/models (OpenAI format) by the local and remote instances.
    /// Local models take priority in case of duplicates.
    /// </summary>
    Task<JsonArray> GetMergedOpenAIModelsAsync(string? localUrl, string? remoteUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges the currently running models exposed via /api/ps by the local and remote instances.
    /// Local models take priority in case of duplicates.
    /// </summary>
    Task<JsonArray> GetMergedRunningModelsAsync(string? localUrl, string? remoteUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Indicates whether the given model already appears loaded (/api/ps) on the local instance.
    /// </summary>
    Task<bool> IsModelLoadedLocallyAsync(string localUrl, string modelName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the raw list of models exposed via /api/tags by a single instance (no merging).
    /// Returns an empty array if the instance is unreachable or not configured.
    /// </summary>
    Task<JsonArray> GetTagsAsync(string? baseUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the raw list of models exposed via /api/tags by a single instance (no merging)
    /// together with a SHA-256 hex digest of the raw response body. The digest identifies the
    /// exact catalog contents so digest-keyed capability caches can be invalidated when the
    /// catalog of this instance changes. Returns (empty array, "") for an empty/unreachable
    /// instance.
    /// </summary>
    Task<(JsonArray Tags, string Digest)> GetTagsWithDigestAsync(string? baseUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inspects a single model on the specified instance via POST /api/show and returns the
    /// parsed response (parameters block, Modelfile, details, model_info). Returns null when
    /// the instance is unconfigured/unreachable, the request fails, or the response is not
    /// valid JSON (fail-soft, matching <see cref="GetTagsAsync"/>).
    /// </summary>
    Task<JsonObject?> GetShowAsync(string? baseUrl, string modelName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the list of currently running model names on the specified instance via /api/ps.
    /// </summary>
    Task<IReadOnlyList<string>> GetRunningModelNamesAsync(string? baseUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests the specified instance to unload a model immediately by setting keep_alive to 0 via /api/generate.
    /// </summary>
    Task<bool> UnloadModelAsync(string? baseUrl, string modelName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Preloads (warms) a model on the specified instance via a bounded, non-streaming
    /// <c>POST /api/generate</c> with an empty prompt and an explicit <c>keep_alive</c>
    /// (seconds; -1 keeps the model resident indefinitely) and, when <paramref name="numCtx"/>
    /// is a positive value, <c>options.num_ctx</c> pinned to it (absent ⇒ the daemon keeps its
    /// Modelfile default, avoiding a needless KV reallocation); when
    /// <paramref name="useMmap"/> is <c>true</c> (task #184, SSD engram offloading),
    /// <c>options.use_mmap</c> is pinned to it as well. Fail-soft like
    /// <see cref="UnloadModelAsync"/>: returns <see cref="PreloadOutcome"/>(false, error) on
    /// missing url/model, non-2xx, or transport/parse failure — never throws. The call is
    /// bounded by the dedicated <c>"PreloadLoad"</c> client timeout
    /// (<see cref="OllamaRouterOptions.PreloadLoadTimeoutSeconds"/>, default 120 s, LIVE — a
    /// config change applies to the next load call without a restart); a large-model cold load
    /// that misses the bound is reported as not accepted (fail-soft), which the router surfaces
    /// without a 5xx. Every OTHER catalog call keeps the 4 s catalog client bound.
    /// See <c>POST /api/router/models/{*modelName}/preload</c> (task #44, #75).
    /// </summary>
    Task<PreloadOutcome> PreloadModelAsync(string? baseUrl, string modelName, int keepAliveSeconds, int? numCtx, bool? useMmap = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unloads all currently loaded models on the specified instance to free VRAM.
    /// Returns the list of model names that were unloaded.
    /// </summary>
    Task<IReadOnlyList<string>> StopRunningModelsAsync(string? baseUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a model from the specified instance via <c>DELETE {base}/api/delete</c> with a
    /// <c>{"model": "..."}</c> body (task #126 — the model cartography uninstall action).
    /// DELETE is the verb OllamaRouter's own pinned-management middleware forwards to a daemon
    /// (daemons accept both POST and DELETE), so bare daemons and router-port targets alike work.
    /// Fail-soft like <see cref="UnloadModelAsync"/> / <see cref="PreloadModelAsync"/>: never
    /// throws; blank url/model → (false, "no target url or model name"), 2xx → (true, null),
    /// non-2xx → (false, "http {status}" + the bounded daemon <c>error</c> property when the
    /// body carries one — the 404 "model not found" case), transport exception → (false, ex.Message).
    /// The call rides the injected 4 s catalog client (a delete is fast — no dedicated timeout
    /// client, unlike the preload load). After a successful delete the model disappears from
    /// the daemon's /api/tags and /api/ps, so the digest-keyed capability cache and the
    /// /api/ps execution tracker invalidate naturally.
    /// See <c>POST /api/router/models/uninstall</c> (task #126).
    /// </summary>
    Task<ModelDeleteOutcome> DeleteModelAsync(string? baseUrl, string modelName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches a JSON array endpoint of a single instance with an explicit per-target time
    /// budget (linked cancellation on top of the client's own timeout). Parses the
    /// <paramref name="arrayPropertyName"/> root property ("models" or "data") and returns
    /// (null, false) on timeout, error, or unconfigured URL — as distinct from a genuine
    /// empty catalog, which returns ([], true). Used by the parallel fleet aggregation so a
    /// slow target can fall back to its cached catalog instead of blocking the response.
    /// </summary>
    Task<(JsonArray? Array, bool Succeeded)> FetchArrayBoundedAsync(string? baseUrl, string path, string arrayPropertyName, TimeSpan budget, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the model roster of a NON-OLLAMA (OpenAI-compatible) target via an
    /// authenticated <c>GET {base}/models</c> (task #62) — the same URL convention as the
    /// task-#61 liveness probe, so path-prefixed bases compose correctly
    /// (<c>http://h:8000/v1</c> ⇒ <c>GET http://h:8000/v1/models</c>). The
    /// <c>Authorization: Bearer {ApiKey}</c> header is added ONLY when the target's
    /// <see cref="OllamaTargetOptions.ApiKey"/> is non-blank; the raw key appears in no log
    /// line or response. Parses the <c>data</c> array property. Failure contract identical to
    /// <see cref="FetchArrayBoundedAsync"/>: budget overrun / transport error / non-2xx /
    /// missing <c>data</c> property ⇒ (null, false); a caller-request cancellation (on the
    /// OUTER <paramref name="cancellationToken"/>) propagates; a budget-expiry cancellation is
    /// swallowed into (null, false).
    /// </summary>
    Task<(JsonArray? Data, bool Succeeded)> FetchOpenAiModelsAsync(
        OllamaTargetOptions target, TimeSpan budget, CancellationToken cancellationToken = default);
}
