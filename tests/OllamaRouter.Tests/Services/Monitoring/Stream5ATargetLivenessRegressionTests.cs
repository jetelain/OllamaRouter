using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Monitoring;

public sealed class Stream5ATargetLivenessRegressionTests
{
    private const string LocalUrl = "http://127.0.0.1:12991";
    private const string RemoteUrl = "http://127.0.0.1:12992";

    private sealed class ToggleProbeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class NoOpCatalogCache : IModelCatalogCacheService
    {
        public Task<bool> ModelExistsAsync(string? baseUrl, string modelName, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> HasAnyModelsAsync(string? baseUrl, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> RefreshAsync(string? baseUrl, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<(IReadOnlyList<string> Names, string Digest)> RefreshWithDigestAsync(string? baseUrl, CancellationToken cancellationToken = default) => Task.FromResult((Array.Empty<string>() as IReadOnlyList<string>, string.Empty));
        public Task<string> GetCurrentDigestAsync(string? baseUrl, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public string CurrentDigest(string? baseUrl) => string.Empty;
        public void RegisterCapabilityCacheKeys(string baseUrl, IEnumerable<string> keys, string digest) { }
        public Task<JsonArray?> GetStaleTagsAsync(string url) => Task.FromResult<JsonArray?>(null);
        public void SetStaleTags(string url, JsonArray tags) { }
        public Task<JsonArray?> GetStaleV1ModelsAsync(string url) => Task.FromResult<JsonArray?>(null);
        public void SetStaleV1Models(string url, JsonArray data) { }
        public Task<JsonArray?> GetStalePsAsync(string url) => Task.FromResult<JsonArray?>(null);
        public void SetStalePs(string url, JsonArray models) { }
    }

    private static TargetLivenessService CreateService(HttpClient httpClient, TimeSpan? onlineCacheTtl = null)
    {
        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
            ]
        });

        return new TargetLivenessService(
            options,
            new NoOpCatalogCache(),
            httpClient,
            NullLogger<TargetLivenessService>.Instance,
            reprobeInterval: TimeSpan.FromMinutes(10),
            onlineCacheTtl: onlineCacheTtl ?? TimeSpan.Zero);
    }

    private static ConcurrentDictionary<RoutingTarget, Task<TargetLivenessState>> GetInFlightProbes(TargetLivenessService service)
    {
        var field = typeof(TargetLivenessService).GetField("_inFlightProbes", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var value = field.GetValue(service) as ConcurrentDictionary<RoutingTarget, Task<TargetLivenessState>>;
        Assert.NotNull(value);
        return value;
    }

    // R19: TargetSlot.ToEntry() and EnsureKnownAsync/ReadState do not acquire lock(slot),
    // so concurrent ApplyProbeResult updates (Success vs HardError) can expose torn
    // TargetLivenessEntry snapshots (e.g., Online with non-null LastError or Offline with
    // non-null LastProbeLatencyMs). Note: race reproduction is inherently timing-dependent
    // and may be non-deterministic on unfixed code.
    [Fact]
    public async Task Stream5A_R19_GetEntries_UnderConcurrentProbeTransitions_NeverReturnsTornEntry()
    {
        var toggle = 0;
        using var httpClient = new HttpClient(new ToggleProbeHandler(_ =>
        {
            if ((Interlocked.Increment(ref toggle) & 1) == 0)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[]}""", Encoding.UTF8, "application/json")
                };
            }

            throw new HttpRequestException("simulated connection error");
        }));

        var sut = CreateService(httpClient, onlineCacheTtl: TimeSpan.Zero);
        var target = new RoutingTarget("Local");
        var tornObservations = new ConcurrentBag<string>();
        using var cts = new CancellationTokenSource();

        var writerTasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 1500; i++)
            {
                if ((i & 1) == 0)
                {
                    await sut.EnsureKnownAsync(target);
                }
                else
                {
                    await sut.MarkHardFailureAsync(target);
                }
            }
        })).ToArray();

        var readerTasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var entries = sut.GetEntries();
                if (!entries.TryGetValue(target, out var entry))
                {
                    continue;
                }

                // Success sets: State=Online, LastError=null, LastProbeLatencyMs>=0.
                // HardError sets: State=Offline, LastError="connection error", LastProbeLatencyMs=null.
                if (entry.State == TargetLivenessState.Online &&
                    (entry.LastError is not null || entry.LastProbeLatencyMs is null))
                {
                    tornObservations.Add($"Online with LastError='{entry.LastError}', Latency={entry.LastProbeLatencyMs}");
                }
                else if (entry.State == TargetLivenessState.Offline &&
                    (entry.LastError != "connection error" || entry.LastProbeLatencyMs is not null))
                {
                    tornObservations.Add($"Offline with LastError='{entry.LastError}', Latency={entry.LastProbeLatencyMs}");
                }
            }
        })).ToArray();

        await Task.WhenAll(writerTasks);
        cts.Cancel();
        await Task.WhenAll(readerTasks);

        Assert.Empty(tornObservations);
        Assert.Empty(GetInFlightProbes(sut));
    }

    // R19: After concurrent EnsureKnownAsync calls settle, the atomic probe removal
    // (TryRemove(KeyValuePair.Create(target, probeTask))) must leave no stale entries
    // in _inFlightProbes.
    [Fact]
    public async Task Stream5A_R19_ConcurrentEnsureKnownAsync_DoesNotLeakInFlightProbes()
    {
        using var httpClient = new HttpClient(new ToggleProbeHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"models":[]}""", Encoding.UTF8, "application/json")
            }));

        var sut = CreateService(httpClient, onlineCacheTtl: TimeSpan.Zero);
        var targets = new[] { new RoutingTarget("Local"), new RoutingTarget("Remote") };

        for (var round = 0; round < 50; round++)
        {
            var calls = Enumerable.Range(0, 16)
                .Select(i => sut.EnsureKnownAsync(targets[i % targets.Length]));
            var states = await Task.WhenAll(calls);
            Assert.All(states, s => Assert.Equal(TargetLivenessState.Online, s));
            Assert.Empty(GetInFlightProbes(sut));
        }
    }
}
