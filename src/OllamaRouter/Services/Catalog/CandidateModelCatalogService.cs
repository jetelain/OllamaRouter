using System.Net;
using System.Security;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaRouter.Options;

namespace OllamaRouter.Services.Catalog;

/// <summary>
/// Live <see cref="ICandidateModelCatalogProvider"/> and background refresher (remote-first with
/// AppData <c>models.json</c> cache / air-gapped override and embedded <c>models.json</c> fallback).
/// <para>
/// Startup initialization is synchronous and network-free: it loads the AppData <c>models.json</c>
/// if present and valid, otherwise the embedded fallback. <see cref="StartAsync"/> launches a
/// non-blocking background loop that fetches the remote catalog and periodically refreshes it.
/// </para>
/// </summary>
public sealed class CandidateModelCatalogService : ICandidateModelCatalogProvider, IHostedService, IDisposable
{
    internal const int MaxCatalogBytes = 2 * 1024 * 1024; // 2 MiB guard

    private readonly IOptionsMonitor<OllamaRouterOptions> _routerOptions;
    private readonly HttpClient _httpClient;
    private readonly ILogger<CandidateModelCatalogService> _logger;
    private readonly string _defaultLocalFilePath;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private readonly CandidateCatalogSnapshot _embeddedSnapshot;
    private CandidateCatalogSnapshot _snapshot;
    private string? _lastETag;
    private string? _lastFetchedUrl;
    private string? _lastLocalPath;
    private string? _lastLocalContent;

    private CancellationTokenSource? _stoppingCts;
    private Task? _backgroundTask;
    private int _disposed;

    public CandidateModelCatalogService(
        IOptionsMonitor<OllamaRouterOptions> routerOptions,
        HttpClient httpClient,
        ILogger<CandidateModelCatalogService> logger,
        string defaultLocalFilePath,
        TimeProvider? timeProvider = null)
    {
        _routerOptions = routerOptions ?? throw new ArgumentNullException(nameof(routerOptions));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _defaultLocalFilePath = !string.IsNullOrWhiteSpace(defaultLocalFilePath)
            ? defaultLocalFilePath
            : throw new ArgumentException("Default local catalog path must be non-empty.", nameof(defaultLocalFilePath));
        _timeProvider = timeProvider ?? TimeProvider.System;

        var embeddedCatalog = CandidateModelCatalogOptions.LoadEmbeddedCatalog(out var embeddedUpdatedAt);
        _embeddedSnapshot = new CandidateCatalogSnapshot(
            embeddedCatalog,
            CandidateCatalogSource.Embedded,
            _timeProvider.GetUtcNow(),
            "embedded:models.json",
            embeddedUpdatedAt);

        var initialLocalPath = EffectiveLocalFilePath(_routerOptions.CurrentValue.ModelCatalog);
        if (TryLoadFromLocalFile(initialLocalPath, out var localSnapshot, out var localContent, out var fileExists, out var localError) &&
            localSnapshot is not null)
        {
            _snapshot = localSnapshot;
            _lastLocalPath = initialLocalPath;
            _lastLocalContent = localContent;
            _logger.LogInformation(
                "Loaded candidate model catalog from local file {Path} ({Count} models).",
                initialLocalPath, localSnapshot.Catalog.Models.Count);
        }
        else
        {
            _snapshot = _embeddedSnapshot;
            if (fileExists && !string.IsNullOrEmpty(localError))
            {
                _logger.LogWarning(
                    "Local candidate model catalog {Path} is invalid ({Error}); using embedded fallback.",
                    initialLocalPath, localError);
            }
        }
    }

    /// <inheritdoc/>
    public CandidateModelCatalogOptions Current => Volatile.Read(ref _snapshot).Catalog;

    /// <inheritdoc/>
    public CandidateCatalogSnapshot GetSnapshot() => Volatile.Read(ref _snapshot);

    /// <inheritdoc/>
    public CandidateModel? FindModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        var models = Current.Models;
        if (models.Count == 0)
        {
            return null;
        }

        var trimmed = modelName.Trim();

        // 1. Exact case-insensitive match.
        foreach (var model in models)
        {
            if (string.Equals(model.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return model;
            }
        }

        // 2. Implicit :latest tag match (when caller omitted tag).
        if (!HasModelTag(trimmed))
        {
            var withLatest = trimmed + ":latest";
            foreach (var model in models)
            {
                if (string.Equals(model.Name, withLatest, StringComparison.OrdinalIgnoreCase))
                {
                    return model;
                }
            }
        }

        // 3. Namespace-stripped exact match (with tag or implicit :latest).
        var strippedInput = StripNamespace(trimmed);
        var strippedInputLatest = HasModelTag(strippedInput) ? null : strippedInput + ":latest";
        CandidateModel? strippedMatch = null;
        foreach (var model in models)
        {
            var strippedCandidate = StripNamespace(model.Name);
            if (string.Equals(strippedCandidate, strippedInput, StringComparison.OrdinalIgnoreCase) ||
                (strippedInputLatest is not null &&
                 string.Equals(strippedCandidate, strippedInputLatest, StringComparison.OrdinalIgnoreCase)))
            {
                if (strippedMatch is not null)
                {
                    return null; // Ambiguous across namespaces.
                }

                strippedMatch = model;
            }
        }

        return strippedMatch;
    }

    /// <inheritdoc/>
    public bool TryResolveCpuOffload(string? modelName, out bool allowCpuOffload, out CandidateModel? matchedModel)
    {
        allowCpuOffload = false;
        matchedModel = null;

        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        var exact = FindModel(modelName);
        if (exact is not null)
        {
            allowCpuOffload = exact.AllowCpuOffload;
            matchedModel = exact;
            return true;
        }

        var models = Current.Models;
        if (models.Count == 0)
        {
            return false;
        }

        var baseInput = StripTag(StripNamespace(modelName.Trim()));
        if (baseInput.Length == 0)
        {
            return false;
        }

        // 4. Family / base-name match (including delimited alias suffixes like "Inkling-2-Mini-Q8"
        // or "Qwen3.6-35B-A3B-Code", while rejecting undelimited extensions like "Flintstone").
        var bestKeyLength = 0;
        var matched = new List<CandidateModel>();

        foreach (var model in models)
        {
            var candidateBase = StripTag(StripNamespace(model.Name));
            var keyLen = Math.Max(
                MatchKeyLength(baseInput, candidateBase),
                string.IsNullOrWhiteSpace(model.Family) ? 0 : MatchKeyLength(baseInput, model.Family.Trim()));

            if (keyLen <= 0)
            {
                continue;
            }

            if (keyLen > bestKeyLength)
            {
                bestKeyLength = keyLen;
                matched.Clear();
                matched.Add(model);
            }
            else if (keyLen == bestKeyLength)
            {
                matched.Add(model);
            }
        }

        if (matched.Count == 0)
        {
            return false;
        }

        if (matched.Count == 1)
        {
            matchedModel = matched[0];
            allowCpuOffload = matched[0].AllowCpuOffload;
            return true;
        }

        // Multiple quantization variants of the same family (e.g. :q4 and :q8): resolve only if
        // every variant agrees on AllowCpuOffload; otherwise treat as ambiguous.
        var firstAllow = matched[0].AllowCpuOffload;
        for (var i = 1; i < matched.Count; i++)
        {
            if (matched[i].AllowCpuOffload != firstAllow)
            {
                return false;
            }
        }

        allowCpuOffload = firstAllow;
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var options = _routerOptions.CurrentValue.ModelCatalog ?? new ModelCatalogOptions();
            var localPath = EffectiveLocalFilePath(options);
            var remoteUrl = string.IsNullOrWhiteSpace(options.Url) ? null : options.Url.Trim();

            if (remoteUrl is not null)
            {
                var remoteResult = await TryFetchRemoteAsync(
                    remoteUrl,
                    localPath,
                    options.HttpTimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                if (remoteResult.Updated)
                {
                    return true;
                }

                if (remoteResult.NotModified)
                {
                    return false;
                }
            }

            // Remote disabled (air-gapped) or unreachable/invalid: check local AppData file.
            var current = Volatile.Read(ref _snapshot);
            if (remoteUrl is not null && current.Source == CandidateCatalogSource.Remote)
            {
                // Keep the already-active remote snapshot instead of downgrading to a potentially
                // older local cache when a remote refresh fails.
                return false;
            }

            if (TryLoadFromLocalFile(localPath, out var localSnapshot, out var localContent, out var fileExists, out var localError) &&
                localSnapshot is not null)
            {
                // Activate when transitioning from Embedded/Remote to LocalFile, or when the local
                // file path or content changed.
                var changed = current.Source != CandidateCatalogSource.LocalFile ||
                              !string.Equals(_lastLocalPath, localPath, StringComparison.OrdinalIgnoreCase) ||
                              !string.Equals(_lastLocalContent, localContent, StringComparison.Ordinal);
                if (changed)
                {
                    Volatile.Write(ref _snapshot, localSnapshot);
                    _lastLocalPath = localPath;
                    _lastLocalContent = localContent;
                    _lastETag = null;
                    _lastFetchedUrl = null;
                    _logger.LogInformation(
                        "Activated candidate model catalog from local file {Path} ({Count} models).",
                        localPath, localSnapshot.Catalog.Models.Count);
                    return true;
                }

                return false;
            }

            if (fileExists && !string.IsNullOrEmpty(localError))
            {
                _logger.LogWarning(
                    "Local candidate model catalog {Path} is invalid ({Error}); keeping active {Source} catalog.",
                    localPath, localError, current.Source);
            }
            else if (!fileExists && remoteUrl is null && current.Source != CandidateCatalogSource.Embedded)
            {
                Volatile.Write(ref _snapshot, _embeddedSnapshot);
                _lastETag = null;
                _lastFetchedUrl = null;
                _lastLocalPath = null;
                _lastLocalContent = null;
                _logger.LogInformation(
                    "Local candidate model catalog {Path} no longer exists; fell back to embedded catalog.",
                    localPath);
                return true;
            }

            return false;
        }
        finally
        {
            try
            {
                _refreshGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _backgroundTask is not null)
            {
                return Task.CompletedTask;
            }

            _stoppingCts = new CancellationTokenSource();
            var ct = _stoppingCts.Token;
            _backgroundTask = Task.Run(() => RunBackgroundRefreshLoopAsync(ct), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_lifecycleLock)
        {
            cts = _stoppingCts;
            task = _backgroundTask;
        }

        if (cts is null || task is null)
        {
            return;
        }

        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? cts;
        lock (_lifecycleLock)
        {
            cts = _stoppingCts;
            _stoppingCts = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _refreshGate.Dispose();
    }

    private async Task RunBackgroundRefreshLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Initial candidate model catalog refresh failed; keeping local/embedded catalog.");
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                var intervalHours = (_routerOptions.CurrentValue.ModelCatalog ?? new ModelCatalogOptions()).RefreshIntervalHours;
                if (intervalHours <= 0)
                {
                    return;
                }

                var clampedHours = Math.Min(intervalHours, ModelCatalogOptions.MaxRefreshIntervalHours);

                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromHours(clampedHours), _timeProvider);
                    if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Periodic candidate model catalog refresh failed; keeping active catalog.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Candidate model catalog background refresh loop terminated unexpectedly.");
        }
    }

    private async Task<(bool Updated, bool NotModified)> TryFetchRemoteAsync(
        string remoteUrl,
        string localPath,
        int httpTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogWarning(
                "Candidate model catalog URL '{Url}' is not a valid http/https URI; skipping remote fetch.",
                remoteUrl);
            return (false, false);
        }

        try
        {
            var effectiveTimeoutSeconds = httpTimeoutSeconds <= 0
                ? ModelCatalogOptions.DefaultHttpTimeoutSeconds
                : Math.Min(httpTimeoutSeconds, ModelCatalogOptions.MaxHttpTimeoutSeconds);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeoutSeconds), _timeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (Volatile.Read(ref _snapshot).Source == CandidateCatalogSource.Remote &&
                _lastETag is not null &&
                string.Equals(_lastFetchedUrl, uri.AbsoluteUri, StringComparison.Ordinal))
            {
                request.Headers.IfNoneMatch.TryParseAdd(_lastETag);
            }

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                _logger.LogDebug("Remote candidate model catalog {Url} returned 304 Not Modified.", uri.AbsoluteUri);
                return (false, true);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Remote candidate model catalog {Url} returned HTTP {StatusCode}; keeping local/embedded catalog.",
                    uri.AbsoluteUri, (int)response.StatusCode);
                return (false, false);
            }

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > MaxCatalogBytes)
            {
                _logger.LogWarning(
                    "Remote candidate model catalog {Url} exceeds {MaxBytes} bytes ({Length}); ignoring response.",
                    uri.AbsoluteUri, MaxCatalogBytes, contentLength);
                return (false, false);
            }

            var json = await ReadBoundedStringAsync(response.Content, MaxCatalogBytes, linkedCts.Token)
                .ConfigureAwait(false);
            if (json is null)
            {
                _logger.LogWarning(
                    "Remote candidate model catalog {Url} exceeded {MaxBytes} bytes while streaming; ignoring response.",
                    uri.AbsoluteUri, MaxCatalogBytes);
                return (false, false);
            }

            if (!CandidateModelCatalogOptions.TryParseAndValidateDocument(
                    json, out var parsedCatalog, out var updatedAt, out var error) ||
                parsedCatalog is null)
            {
                _logger.LogWarning(
                    "Remote candidate model catalog {Url} failed validation ({Error}); keeping local/embedded catalog.",
                    uri.AbsoluteUri, error);
                return (false, false);
            }

            _lastFetchedUrl = uri.AbsoluteUri;
            _lastETag = response.Headers.ETag?.ToString();
            _lastLocalPath = null;
            _lastLocalContent = null;

            TryPersistAtomically(localPath, json);

            var snapshot = new CandidateCatalogSnapshot(
                parsedCatalog,
                CandidateCatalogSource.Remote,
                _timeProvider.GetUtcNow(),
                uri.AbsoluteUri,
                updatedAt);
            Volatile.Write(ref _snapshot, snapshot);

            _logger.LogInformation(
                "Updated candidate model catalog from {Url} ({Count} models).",
                uri.AbsoluteUri, parsedCatalog.Models.Count);
            return (true, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch remote candidate model catalog from {Url}; using local/embedded catalog.",
                uri.AbsoluteUri);
            return (false, false);
        }
    }

    private static async Task<string?> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        var text = Encoding.UTF8.GetString(buffer.ToArray());
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        return text;
    }

    private bool TryLoadFromLocalFile(
        string filePath,
        out CandidateCatalogSnapshot? snapshot,
        out string? rawJson,
        out bool fileExists,
        out string? error)
    {
        snapshot = null;
        rawJson = null;
        error = null;

        try
        {
            if (!File.Exists(filePath))
            {
                fileExists = false;
                return false;
            }

            fileExists = true;
            var info = new FileInfo(filePath);
            if (info.Length > MaxCatalogBytes)
            {
                error = $"file size {info.Length} bytes exceeds {MaxCatalogBytes} bytes";
                return false;
            }

            var json = File.ReadAllText(filePath, Encoding.UTF8);
            if (json.Length > 0 && json[0] == '\uFEFF')
            {
                json = json[1..];
            }

            if (!CandidateModelCatalogOptions.TryParseAndValidateDocument(
                    json, out var catalog, out var updatedAt, out error) ||
                catalog is null)
            {
                return false;
            }

            rawJson = json;
            snapshot = new CandidateCatalogSnapshot(
                catalog,
                CandidateCatalogSource.LocalFile,
                _timeProvider.GetUtcNow(),
                filePath,
                updatedAt);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            fileExists = false;
            error = ex.Message;
            return false;
        }
    }

    private void TryPersistAtomically(string localPath, string json)
    {
        string? tempPath = null;
        try
        {
            var fullPath = Path.GetFullPath(localPath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            tempPath = Path.Combine(directory ?? ".", $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }

            _logger.LogWarning(ex, "Failed to persist candidate model catalog cache to {Path}.", localPath);
        }
    }

    private string EffectiveLocalFilePath(ModelCatalogOptions? options) =>
        string.IsNullOrWhiteSpace(options?.LocalFilePath) ? _defaultLocalFilePath : options.LocalFilePath.Trim();

    private static bool HasModelTag(string modelName)
    {
        var slash = modelName.LastIndexOf('/');
        var colon = modelName.LastIndexOf(':');
        return colon > slash;
    }

    private static string StripNamespace(string modelName)
    {
        var slash = modelName.LastIndexOf('/');
        return slash >= 0 && slash + 1 < modelName.Length ? modelName[(slash + 1)..] : modelName;
    }

    private static string StripTag(string modelName)
    {
        var colon = modelName.LastIndexOf(':');
        return colon > 0 ? modelName[..colon] : modelName;
    }

    private static int MatchKeyLength(string inputBase, string candidateKey)
    {
        if (string.IsNullOrEmpty(candidateKey))
        {
            return 0;
        }

        if (string.Equals(inputBase, candidateKey, StringComparison.OrdinalIgnoreCase))
        {
            return candidateKey.Length;
        }

        if (inputBase.Length > candidateKey.Length &&
            inputBase.StartsWith(candidateKey, StringComparison.OrdinalIgnoreCase) &&
            (inputBase[candidateKey.Length] == '-' || inputBase[candidateKey.Length] == '_'))
        {
            return candidateKey.Length;
        }

        return 0;
    }
}

/// <summary>
/// Live <see cref="IOptions{CandidateModelCatalogOptions}"/> adapter backed by
/// <see cref="ICandidateModelCatalogProvider"/> so consumers reading <c>IOptions.Value</c>
/// automatically observe remote or local catalog refreshes without a restart.
/// </summary>
internal sealed class LiveCandidateModelCatalogOptions(ICandidateModelCatalogProvider provider)
    : IOptions<CandidateModelCatalogOptions>
{
    public CandidateModelCatalogOptions Value => provider.Current;
}
