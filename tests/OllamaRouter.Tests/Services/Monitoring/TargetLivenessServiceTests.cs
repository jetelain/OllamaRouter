using OllamaRouter.Tests.TestHelpers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Tests.Services.Monitoring;

public class TargetLivenessServiceTests : IDisposable
{
    private const string LocalUrl = "http://127.0.0.1:11991";
    private const string RemoteUrl = "http://127.0.0.1:11992";

    private readonly List<HttpClient> _clients = [];

    // Records every probe request and delegates to the responder (which may throw,
    // to simulate timeout / hard-error transport failures).
    private sealed class CountingFakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequest = request;
            return Task.Run(() => respond(request));
        }
    }

    // Tracks RefreshAsync calls so tests can assert the catalog sync on rejoin.
    private sealed class CountingCatalogCache : IModelCatalogCacheService
    {
        private readonly Lock _gate = new();
        public int RefreshCount { get; private set; }
        public List<string?> RefreshedUrls { get; } = [];

        public Task<bool> ModelExistsAsync(string? baseUrl, string modelName, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> HasAnyModelsAsync(string? baseUrl, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<IReadOnlyList<string>> RefreshAsync(string? baseUrl, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                RefreshCount++;
                RefreshedUrls.Add(baseUrl);
            }
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<(IReadOnlyList<string> Names, string Digest)> RefreshWithDigestAsync(string? baseUrl, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                RefreshCount++;
                RefreshedUrls.Add(baseUrl);
            }
            return Task.FromResult((new List<string>() as IReadOnlyList<string>, string.Empty));
        }

        public Task<string> GetCurrentDigestAsync(string? baseUrl, CancellationToken cancellationToken = default) => Task.FromResult("");

        public string CurrentDigest(string? baseUrl) => "";

        public void RegisterCapabilityCacheKeys(string baseUrl, IEnumerable<string> keys, string digest)
        {
        }

        public Task<JsonArray?> GetStaleTagsAsync(string url) => Task.FromResult<JsonArray?>(null);
        public void SetStaleTags(string url, JsonArray tags) { }
        public Task<JsonArray?> GetStaleV1ModelsAsync(string url) => Task.FromResult<JsonArray?>(null);
        public void SetStaleV1Models(string url, JsonArray data) { }
        public Task<JsonArray?> GetStalePsAsync(string url) => Task.FromResult<JsonArray?>(null);
        public void SetStalePs(string url, JsonArray models) { }
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("ok", Encoding.UTF8, "text/plain")
    };

    private static HttpRequestException Refused() =>
        new("Connection refused", new SocketException((int)SocketError.ConnectionRefused));

    private static TaskCanceledException Timeout() => new("The request was canceled due to the configured HttpClient.Timeout");

    private static (TargetLivenessService Sut, CountingFakeHttpMessageHandler Handler, CountingCatalogCache Catalog) CreateSut(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        TimeSpan? reprobeInterval = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? onlineCacheTtl = null,
        ITargetFailureStreakService? streakService = null,
        bool resetStreakOnLivenessRecovery = true)
    {
        var handler = new CountingFakeHttpMessageHandler(respond);
        var client = new HttpClient(handler) { Timeout = probeTimeout ?? TimeSpan.FromSeconds(2) };
        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl }
            ],
            ResetStreakOnLivenessRecovery = resetStreakOnLivenessRecovery
        });
        var catalog = new CountingCatalogCache();
        var sut = new TargetLivenessService(options, catalog, client, NullLogger<TargetLivenessService>.Instance, reprobeInterval, onlineCacheTtl, streakService);
        return (sut, handler, catalog);
    }

    private async Task<(TargetLivenessService Sut, CountingFakeHttpMessageHandler Handler, CountingCatalogCache Catalog)> CreateStartedSutAsync(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        TimeSpan reprobeInterval,
        TimeSpan? probeTimeout = null)
    {
        var (sut, handler, catalog) = CreateSut(respond, reprobeInterval, probeTimeout);
        await sut.StartAsync(CancellationToken.None);
        return (sut, handler, catalog);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
    }

    [Fact]
    public async Task BootProbe_ReachableTarget_MarksOnline()
    {
        var (sut, _, catalog) = await CreateStartedSutAsync(_ => Ok(), reprobeInterval: TimeSpan.FromSeconds(30));
        try
        {
            await AssertEventuallyAsync(() => sut.IsOnline(RoutingTarget.Local));
            Assert.True(sut.ServiceStartTimeUtc > DateTimeOffset.MinValue);
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BootProbe_ConnectionRefused_MarksOfflineImmediately()
    {
        var (sut, _, catalog) = CreateSut(_ => throw Refused());
        try
        {
            await sut.StartAsync(CancellationToken.None);
            await AssertEventuallyAsync(() =>
            {
                var entries = sut.GetEntries();
                return entries.TryGetValue(RoutingTarget.Local, out var local) && local.State == TargetLivenessState.Offline;
            });

            var entry = sut.GetEntries()[RoutingTarget.Local];
            Assert.Equal(TargetLivenessState.Offline, entry.State);
            Assert.Equal("connection error", entry.LastError);
            Assert.False(sut.IsOnline(RoutingTarget.Local));
            // A hard error never triggers a catalog refresh.
            Assert.Equal(0, catalog.RefreshCount);
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EnsureKnown_Success_MarksOnline()
    {
        var (sut, _, _) = CreateSut(_ => Ok());

        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Online, state);
        Assert.True(sut.IsOnline(RoutingTarget.Local));
    }

    // ------------------------------------------------------------------
    //  Task #61 (AC9) — OpenAI targets probe GET {base}/models with the target ApiKey
    // ------------------------------------------------------------------

    private static (TargetLivenessService Sut, CountingFakeHttpMessageHandler Handler) CreateOpenAiSut(
        string url,
        string? apiKey,
        Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new CountingFakeHttpMessageHandler(respond);
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Provider", Url = url, Type = TargetType.OpenAI, ApiKey = apiKey }
            ]
        });
        var sut = new TargetLivenessService(
            options,
            new CountingCatalogCache(),
            client,
            NullLogger<TargetLivenessService>.Instance);
        return (sut, handler);
    }

    [Fact]
    public async Task Probe_OpenAiTarget_PathsV1PrefixedBaseAndSendsBearerKey()
    {
        // A /v1-prefixed base resolves to {base}/models (never {host}/models), the Bearer
        // key rides the probe, and a 2xx puts the target Online.
        var (sut, handler) = CreateOpenAiSut("http://provider:8000/v1", "sk-probe-1", _ => Ok());

        var state = await sut.EnsureKnownAsync(new RoutingTarget("Provider"));

        Assert.Equal(TargetLivenessState.Online, state);
        var request = handler.LastRequest!;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://provider:8000/v1/models", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("sk-probe-1", request.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task Probe_OpenAiTarget_Keyless_NoAuthorizationHeader()
    {
        var (sut, handler) = CreateOpenAiSut("http://provider:8000", null, _ => Ok());

        await sut.EnsureKnownAsync(new RoutingTarget("Provider"));

        Assert.Equal("http://provider:8000/models", handler.LastRequest!.RequestUri!.ToString());
        Assert.Null(handler.LastRequest.Headers.Authorization);
    }

    [Fact]
    public async Task Probe_OpenAiTarget_ProviderAuthFailure_MarksOffline()
    {
        // A keyless (or wrong-key) OpenAI target that the provider rejects with 401 cannot
        // serve — the probe maps it to Offline (non-success ⇒ failure), exactly like a
        // refused Ollama daemon.
        var (sut, _) = CreateOpenAiSut(
            "http://provider:8000/v1",
            null,
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"bad key\"}}", Encoding.UTF8, "application/json")
            });

        var state = await sut.EnsureKnownAsync(new RoutingTarget("Provider"));

        Assert.Equal(TargetLivenessState.Offline, state);
        Assert.False(sut.IsOnline(new RoutingTarget("Provider")));
    }

    [Fact]
    public async Task EnsureKnown_ConnectionRefused_TripsOfflineImmediatelyOnSingleProbe()
    {
        var (sut, handler, _) = CreateSut(_ => throw Refused());

        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Offline, state);
        Assert.False(sut.IsOnline(RoutingTarget.Local));
        Assert.Equal(1, handler.RequestCount); // No hysteresis for hard errors: one probe trips it.
    }

    [Fact]
    public async Task EnsureKnown_SingleTimeout_DoesNotTripOffline_AndIsNotRoutable()
    {
        var (sut, handler, _) = CreateSut(_ => throw Timeout());

        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);

        // Unknown + 1 timeout strike: the 2-strike hysteresis keeps the state from tripping
        // to Offline, but the target is not routable (it never had a successful probe).
        Assert.NotEqual(TargetLivenessState.Offline, state);
        Assert.False(sut.IsOnline(RoutingTarget.Local));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task EnsureKnown_TwoConsecutiveTimeouts_TripOffline()
    {
        var (sut, handler, _) = CreateSut(_ => throw Timeout());

        await sut.EnsureKnownAsync(RoutingTarget.Local);
        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Offline, state);
        Assert.False(sut.IsOnline(RoutingTarget.Local));
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task EnsureKnown_TimeoutThenSuccess_ResetsCounter_StaysOnline()
    {
        var flips = 0;
        var (sut, _, _) = CreateSut(_ =>
        {
            flips++;
            return flips == 1 ? throw Timeout() : Ok();
        });

        await sut.EnsureKnownAsync(RoutingTarget.Local);
        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Online, state);
        Assert.True(sut.IsOnline(RoutingTarget.Local));
    }

    [Fact]
    public async Task EnsureKnown_HardErrorWhileOnline_TripsOfflineImmediately()
    {
        var flips = 0;
        // A zero TTL forces the second call to re-probe instead of short-circuiting on cache.
        var (sut, _, _) = CreateSut(_ =>
        {
            flips++;
            return flips == 1 ? Ok() : throw Refused();
        }, onlineCacheTtl: TimeSpan.Zero);

        await sut.EnsureKnownAsync(RoutingTarget.Local); // Online
        // Advance the clock a tick: the zero-TTL cache check is `now - CachedAt <= ttl`, so two
        // UtcNow reads in the same tick would short-circuit the very re-probe this test needs.
        await Task.Delay(1);
        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Offline, state);
        Assert.False(sut.IsOnline(RoutingTarget.Local));
        }

        [Fact]
        public async Task MarkHardFailure_OnlineTarget_TripsOfflineWithOneStrike()
        {
        var (sut, handler, _) = CreateSut(_ => Ok());

        await sut.EnsureKnownAsync(RoutingTarget.Local); // establish Online
        await sut.MarkHardFailureAsync(RoutingTarget.Local);

        // A hard transport failure applies a single HardError strike through the shared
        // hysteresis path, which trips an Online target to Offline immediately.
        Assert.False(sut.IsOnline(RoutingTarget.Local));
        Assert.Equal(TargetLivenessState.Offline, sut.GetEntries()[RoutingTarget.Local].State);
        // Exactly the one up-front probe; the hard-failure strike itself performs no probe.
        Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task MarkHardFailure_PerformsNoProbeAndNoCatalogRefresh()
        {
        var (sut, handler, catalog) = CreateSut(_ => Ok());

        // The target has never been probed (Unknown). MarkHardFailureAsync must apply the
        // strike synchronously without issuing a probe or a rejoin catalog refresh.
        await sut.MarkHardFailureAsync(RoutingTarget.Local);

        Assert.Equal(0, handler.RequestCount); // no probe fired by the hard-failure strike
        Assert.Equal(0, catalog.RefreshCount); // a hard failure is never a rejoin
        Assert.Equal(TargetLivenessState.Offline, sut.GetEntries()[RoutingTarget.Local].State);
        }

    [Fact]
    public async Task EnsureKnown_HealthyTargetIsNotReProbedWithinTtl()
    {
        var (sut, handler, _) = CreateSut(_ => Ok());

        await sut.EnsureKnownAsync(RoutingTarget.Local);
        await sut.EnsureKnownAsync(RoutingTarget.Local);
        await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(1, handler.RequestCount); // TTL (3 s) suppresses the follow-up probes.
    }

    [Fact]
    public async Task EnsureKnown_ConcurrentCallers_CoalesceIntoSingleProbe()
    {
        var flips = 0;
        var (sut, handler, _) = CreateSut(request =>
        {
            flips++;
            // The first probe lingers so the 7 sibling calls coalesce onto it;
            // all requests then complete successfully.
            if (flips == 1)
            {
                Thread.Sleep(400);
            }

            return Ok();
        });

        var tasks = Enumerable.Range(0, 8).Select(_ => sut.EnsureKnownAsync(RoutingTarget.Local)).ToList();
        // Let all callers start (they pile onto the in-flight probe).
        await Task.Delay(50);

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(TargetLivenessState.Online, r));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task ReProber_OfflineTargetRecovers_RejoinsWithinOneTickAndTriggersCatalogRefreshExactlyOnce()
    {
        var recovered = false;
        var stopped = false;
        var (sut, handler, catalog) = await CreateStartedSutAsync(request =>
        {
            // Only Local recovers; Remote stays refused so the catalog refresh count
            // is attributable solely to Local's rejoin.
            if (request.RequestUri?.ToString().StartsWith(LocalUrl, StringComparison.OrdinalIgnoreCase) == true)
            {
                return recovered ? Ok() : throw Refused();
            }

            throw Refused();
        }, reprobeInterval: TimeSpan.FromMilliseconds(100));
        try
        {
            // Let the boot probe (and first re-probe ticks) see the refused connection.
            await AssertEventuallyAsync(() =>
                sut.GetEntries().TryGetValue(RoutingTarget.Local, out var e) && e.State == TargetLivenessState.Offline);

            recovered = true;

            // Rejoin must be observed within one tick + generous margin, and the
            // rejoin transition must trigger the asynchronous catalog refresh.
            await AssertEventuallyAsync(
                () => sut.IsOnline(RoutingTarget.Local) && catalog.RefreshCount >= 1,
                timeoutMs: 3000);

            // Stop first so no further (non-existent) rejoin can add refreshes, then
            // assert the refresh happened exactly once, for Local's URL only.
            await sut.StopAsync(CancellationToken.None);
            stopped = true;

            Assert.Equal(1, catalog.RefreshCount);
            Assert.Single(catalog.RefreshedUrls);
            Assert.Equal(LocalUrl, catalog.RefreshedUrls[0]);
        }
        finally
        {
            if (!stopped)
            {
                await sut.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task GetEntries_NeverProbedFleetTargets_AppearAsUnknown()
    {
        var (sut, _, _) = CreateSut(_ => Ok());

        var entries = sut.GetEntries();

        Assert.Equal(TargetLivenessState.Unknown, entries[RoutingTarget.Local].State);
        Assert.Equal(TargetLivenessState.Unknown, entries[RoutingTarget.Remote].State);
        Assert.Null(entries[RoutingTarget.Local].LastError);
    }

    [Fact]
    public void GetFleetTargets_ExcludesCloud_AndDeduplicates()
    {
        var (sut, _, _) = CreateSut(_ => Ok());

        var fleet = sut.GetFleetTargets();

        Assert.DoesNotContain(fleet, t => t == RoutingTarget.Cloud);
        Assert.Contains(RoutingTarget.Local, fleet);
        Assert.Contains(RoutingTarget.Remote, fleet);
        Assert.Equal(fleet.Count, fleet.DistinctBy(t => t.Value).Count());
    }

    [Fact]
    public async Task GetFleetTargets_ExcludesConfigDisabledTargets()
    {
        // Task #214: a target with OllamaTargetOptions.Enabled == false is invisible to
        // liveness probing — no boot/re-prober probe traffic and no materialized entry
        // that would keep the middleware's IsFleetAllOffline() false. GetEffectiveTargets()
        // itself stays unfiltered (the gate is per-consumer); this test pins the service-side
        // consumer. The boot probe is AWAITED inside StartAsync, so the recorded-URL
        // assertion is deterministic (no background race).
        var probedUrls = new List<string>();
        var handler = new CountingFakeHttpMessageHandler(request =>
        {
            probedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Ok();
        });
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        _clients.Add(client);
        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = false }
            ]
        });
        var catalog = new CountingCatalogCache();
        var sut = new TargetLivenessService(
            options, catalog, client, NullLogger<TargetLivenessService>.Instance,
            reprobeInterval: TimeSpan.FromSeconds(30));

        try
        {
            await sut.StartAsync(CancellationToken.None);

            // The fleet list itself excludes the config-disabled target…
            var fleet = sut.GetFleetTargets();
            Assert.Contains(RoutingTarget.Local, fleet);
            Assert.DoesNotContain(RoutingTarget.Remote, fleet);

            // …the boot probe never touched it (only Local was probed)…
            Assert.DoesNotContain(probedUrls, u => u.StartsWith(RemoteUrl, StringComparison.Ordinal));
            Assert.Contains(probedUrls, u => u.StartsWith(LocalUrl, StringComparison.Ordinal));

            // …and no liveness entry materializes for the disabled daemon.
            Assert.False(sut.GetEntries().ContainsKey(RoutingTarget.Remote));
            Assert.True(sut.IsOnline(RoutingTarget.Local));
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Probe_Success_CapturesLatencyMs_OnEntry()
    {
        var (sut, _, _) = CreateSut(request =>
        {
            Thread.Sleep(25); // make the probe measurably non-zero
            return Ok();
        });

        await sut.EnsureKnownAsync(RoutingTarget.Local);

        var entry = sut.GetEntries()[RoutingTarget.Local];
        Assert.Equal(TargetLivenessState.Online, entry.State);
        Assert.NotNull(entry.LastProbeLatencyMs);
        Assert.True(entry.LastProbeLatencyMs >= 1, $"Expected a positive latency, got {entry.LastProbeLatencyMs}.");
    }

    [Fact]
    public async Task Probe_Failure_ClearsLatencyMs()
    {
        var flips = 0;
        var (sut, _, _) = CreateSut(_ =>
        {
            flips++;
            return flips == 1 ? Ok() : throw Refused();
        }, onlineCacheTtl: TimeSpan.Zero);

        await sut.EnsureKnownAsync(RoutingTarget.Local); // Online, latency captured
        Assert.NotNull(sut.GetEntries()[RoutingTarget.Local].LastProbeLatencyMs);

        // Advance the clock a tick so the zero-TTL cache check does not short-circuit the
        // re-probe (the `now - CachedAt <= 0` boundary is same-tick sensitive).
        await Task.Delay(1);
        await sut.EnsureKnownAsync(RoutingTarget.Local); // hard error → Offline, latency cleared

        var entry = sut.GetEntries()[RoutingTarget.Local];
        Assert.Equal(TargetLivenessState.Offline, entry.State);
        Assert.Null(entry.LastProbeLatencyMs);
    }

    [Fact]
    public void GetEntries_NeverProbedTargets_HaveNullLatency()
    {
        var (sut, _, _) = CreateSut(_ => Ok());

        var entry = sut.GetEntries()[RoutingTarget.Local];

        Assert.Equal(TargetLivenessState.Unknown, entry.State);
        Assert.Null(entry.LastProbeLatencyMs);
    }

    [Fact]
    public async Task RealSocket_ListeningButSilentDaemon_TwoProbeTimeoutsTripOffline_SingleTimeoutDoesNot()
    {
        // A real loopback listener that is never accepted from: the kernel accept
        // backlog completes the TCP handshake (connection establishment SUCCEEDS),
        // but no response ever comes, so each probe is a pure timeout — the
        // "slow (but connected) daemon" case.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var url = $"http://127.0.0.1:{port}";

        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "Local", Url = url }]
        });
        var catalog = new CountingCatalogCache();
        var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(300) };
        _clients.Add(client);
        var sut = new TargetLivenessService(options, catalog, client, NullLogger<TargetLivenessService>.Instance);

        var first = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.NotEqual(TargetLivenessState.Offline, first); // 1 strike: hysteresis holds.

        var second = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Offline, second);   // 2nd consecutive strike: trips.

        var entry = sut.GetEntries()[RoutingTarget.Local];
        Assert.Equal(TargetLivenessState.Offline, entry.State);
        Assert.Equal("timeout", entry.LastError);

        // One successful probe restores Online (via a real responding socket).
        using var okListener = new TcpListener(IPAddress.Loopback, 0);
        okListener.Start();
        var okPort = ((IPEndPoint)okListener.LocalEndpoint).Port;
        var stopOkDraining = false;
        var okDrain = Task.Run(async () =>
        {
            while (!stopOkDraining)
            {
                try
                {
                    using var socket = await okListener.AcceptSocketAsync();
                    using var stream = new NetworkStream(socket);
                    var body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                    await stream.WriteAsync(body);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception)
                {
                    // Socket reset while writing; keep draining.
                }
            }
        });

        var onlineOptions = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "Local", Url = $"http://127.0.0.1:{okPort}" }]
        });
        var onlineSut = new TargetLivenessService(onlineOptions, catalog, client, NullLogger<TargetLivenessService>.Instance);
        var state = await onlineSut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Online, state);
        Assert.True(onlineSut.IsOnline(RoutingTarget.Local));

        stopOkDraining = true;
        listener.Stop();
        okListener.Stop();
    }

    [Fact]
    public async Task IsOnline_WithMaxAge_AcceptsExpiredDefaultTtl_UntilMaxAge()
    {
        var (sut, _, _) = CreateSut(_ => Ok(), onlineCacheTtl: TimeSpan.FromMilliseconds(50));

        var state = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Online, state); // Online verdict == the strict-TTL predicate, fresh at probe time

        // Tolerant IsOnline right after a fresh probe: a 2 s maxAge is immune to the scheduling
        // latency between the awaited probe and this line (a strict 50 ms check used to flake
        // here when the continuation resumed > 50 ms late under parallel-load CI runs).
        Assert.True(sut.IsOnline(RoutingTarget.Local, TimeSpan.FromSeconds(2)));

        await Task.Delay(80);

        // Strict default IsOnline has expired (50ms)
        Assert.False(sut.IsOnline(RoutingTarget.Local));

        // Tolerant IsOnline with a generous maxAge still passes (2 s keeps the assertion immune
        // to thread-pool starvation stretching the 80 ms wait on loaded CI machines).
        Assert.True(sut.IsOnline(RoutingTarget.Local, TimeSpan.FromSeconds(2)));

        // Smaller maxAge fails
        Assert.False(sut.IsOnline(RoutingTarget.Local, TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task IsOnline_WithMaxAge_OfflineTarget_ReturnsFalseRegardlessOfMaxAge()
    {
        var (sut, _, _) = CreateSut(_ => throw Refused());

        await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.False(sut.IsOnline(RoutingTarget.Local));
        Assert.False(sut.IsOnline(RoutingTarget.Local, TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task StartAsync_AwaitsBootProbingAndPopulatesCatalogBeforeReturning()
    {
        var (sut, handler, catalog) = CreateSut(_ => Ok());

        // Target state before boot is Unknown
        var entriesBefore = sut.GetEntries();
        Assert.Equal(TargetLivenessState.Unknown, entriesBefore[RoutingTarget.Local].State);
        Assert.Equal(0, catalog.RefreshCount);

        // When StartAsync returns, the boot probe has completed and catalog is refreshed
        await sut.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(sut.IsOnline(RoutingTarget.Local));
            Assert.True(sut.IsOnline(RoutingTarget.Remote));
            Assert.True(catalog.RefreshCount >= 2);
            Assert.Contains(LocalUrl, catalog.RefreshedUrls);
            Assert.Contains(RemoteUrl, catalog.RefreshedUrls);
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EnsureKnownAsync_SocketTimedOutException_ClassifiedAsTimeoutSubjectToHysteresis()
    {
        var (sut, handler, _) = CreateSut(_ => throw new HttpRequestException("Socket timed out", new SocketException((int)SocketError.TimedOut)));

        // Strike 1: an Unknown target experiencing a timeout does NOT trip to Offline immediately (hysteresis)
        var state1 = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Unknown, state1);

        // Strike 2: second consecutive timeout trips to Offline. Each sequential call to a
        // non-Online target must run a FRESH probe (the first probe's in-flight entry must
        // already be released — a lingering entry makes the second call coalesce onto the
        // completed probe and silently skip its strike; task #130 addendum regression guard).
        var state2 = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Offline, state2);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task EnsureKnownAsync_WrappedTimeoutException_ClassifiedAsTimeoutSubjectToHysteresis()
    {
        var (sut, handler, _) = CreateSut(_ => throw new IOException("I/O timeout", new TimeoutException("operation timed out")));

        // Strike 1: preserved as Unknown (hysteresis)
        var state1 = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Unknown, state1);

        // Strike 2: trips to Offline (fresh probe — see the SocketTimedOut sibling test for
        // why a skipped re-probe must be impossible).
        var state2 = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Offline, state2);
        Assert.Equal(2, handler.RequestCount);
    }

    // ------------------------------------------------------------------
    // Task #94: liveness-recovery streak reconciliation (transition-only reset)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Rejoin_OfflineToOnline_WithActiveStreak_ClearsStreak()
    {
        // A node that went Offline (connection refused) carries a stale failure streak; when
        // it REJOINS as Online through a successful probe, the streak is reset (default
        // ResetStreakOnLivenessRecovery = true).
        var streaks = new TargetFailureStreakService();
        streaks.RecordFailure(RoutingTarget.Local);
        var online = false;
        var (sut, _, _) = CreateSut(
            _ => { var ok = online; online = true; return ok ? Ok() : throw Refused(); },
            onlineCacheTtl: TimeSpan.Zero,
            streakService: streaks);

        // Offline probe: the HardError transition never resets the streak.
        var state1 = await sut.EnsureKnownAsync(RoutingTarget.Local);
        Assert.Equal(TargetLivenessState.Offline, state1);
        Assert.Equal(1, streaks.GetStreak(RoutingTarget.Local));

        // Rejoin: Offline → Online clears the stale streak.
        online = true;
        var state2 = await sut.EnsureKnownAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Online, state2);
        Assert.Equal(0, streaks.GetStreak(RoutingTarget.Local));
        Assert.Null(streaks.GetLastFailureUtc(RoutingTarget.Local));
    }

    [Fact]
    public async Task Rejoin_WithResetStreakOnLivenessRecoveryFalse_KeepsStreak()
    {
        // The reconciliation is opt-out-able: with ResetStreakOnLivenessRecovery = false the
        // Offline → Online transition leaves the streak untouched (it still heals through a
        // completed success / the half-open trial only).
        var streaks = new TargetFailureStreakService();
        streaks.RecordFailure(RoutingTarget.Local);
        var online = false;
        var (sut, _, _) = CreateSut(
            _ => { var ok = online; online = true; return ok ? Ok() : throw Refused(); },
            onlineCacheTtl: TimeSpan.Zero,
            streakService: streaks,
            resetStreakOnLivenessRecovery: false);

        await sut.EnsureKnownAsync(RoutingTarget.Local); // Offline
        online = true;
        var state = await sut.EnsureKnownAsync(RoutingTarget.Local); // rejoin

        Assert.Equal(TargetLivenessState.Online, state);
        Assert.Equal(1, streaks.GetStreak(RoutingTarget.Local));
    }

    [Fact]
    public async Task SuccessfulProbe_AlreadyOnline_DoesNotClearStreak()
    {
        // Transition-ONLY by design: an already-Online target taking another successful probe
        // (Online → Online) NEVER resets the streak — the breaker exists precisely for
        // probe-healthy daemons whose model streams drop, and clearing on every re-probe tick
        // would neutralize it.
        var streaks = new TargetFailureStreakService();
        var (sut, _, _) = CreateSut(
            _ => Ok(),
            onlineCacheTtl: TimeSpan.Zero, // force a real re-probe on every call
            streakService: streaks);

        await sut.EnsureKnownAsync(RoutingTarget.Local); // Unknown → Online (no streak yet)
        streaks.RecordFailure(RoutingTarget.Local);
        streaks.RecordFailure(RoutingTarget.Local);

        // Advance the clock a tick: without it the zero-TTL cache can short-circuit the
        // re-probe this test is about (the Online → Online transition path).
        await Task.Delay(1);
        var state = await sut.EnsureKnownAsync(RoutingTarget.Local); // Online → Online

        Assert.Equal(TargetLivenessState.Online, state);
        Assert.Equal(2, streaks.GetStreak(RoutingTarget.Local));
        Assert.NotNull(streaks.GetLastFailureUtc(RoutingTarget.Local));
    }

    [Fact]
    public async Task HardError_WhileOnline_MarksOffline_AndDoesNotResetStreak()
    {
        // MarkHardFailureAsync (HardError ⇒ Offline) is never a rejoin: it must mark the
        // target Offline without touching the streak.
        var streaks = new TargetFailureStreakService();
        var flips = 0;
        var (sut, handler, _) = CreateSut(
            _ => { flips++; return flips == 1 ? Ok() : throw Refused(); },
            onlineCacheTtl: TimeSpan.Zero,
            streakService: streaks);

        await sut.EnsureKnownAsync(RoutingTarget.Local); // establish Online
        streaks.RecordFailure(RoutingTarget.Local);      // a stream drop while Online
        Assert.Equal(1, streaks.GetStreak(RoutingTarget.Local));

        await sut.MarkHardFailureAsync(RoutingTarget.Local);

        Assert.Equal(TargetLivenessState.Offline, sut.GetEntries()[RoutingTarget.Local].State);
        Assert.Equal(1, streaks.GetStreak(RoutingTarget.Local));
        Assert.NotNull(streaks.GetLastFailureUtc(RoutingTarget.Local));
        Assert.Equal(1, handler.RequestCount); // the hard-failure strike performs no probe
    }

    [Fact]
    public async Task R13_ApplyProbeResult_InvalidatesAutoShrinkAndSessionAffinityOnOfflineTransitions()
    {
        var shrinkManager = new Mock<IContextAutoShrinkManager>();
        var sessionAffinity = new Mock<ISessionAffinityService>();

        var step = 0;
        // 1: Ok (Unknown -> Online), 2: Ok (Online -> Online), 3: Refused (Online -> Offline), 4: Ok (Offline -> Online)
        var handler = new CountingFakeHttpMessageHandler(_ =>
        {
            step++;
            return step == 3 ? throw Refused() : Ok();
        });
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl }
            ]
        });
        var catalog = new CountingCatalogCache();
        var sut = new TargetLivenessService(
            options,
            catalog,
            client,
            NullLogger<TargetLivenessService>.Instance,
            onlineCacheTtl: TimeSpan.Zero,
            contextShrinkManager: shrinkManager.Object,
            sessionAffinity: sessionAffinity.Object);

        // Unknown -> Online
        Assert.Equal(TargetLivenessState.Online, await sut.EnsureKnownAsync(RoutingTarget.Local));
        shrinkManager.Verify(m => m.ResetTargetLeases(It.IsAny<RoutingTarget>()), Times.Never);
        sessionAffinity.Verify(s => s.InvalidateTarget(It.IsAny<RoutingTarget>()), Times.Never);

        // Online -> Online (no transition)
        Assert.Equal(TargetLivenessState.Online, await sut.EnsureKnownAsync(RoutingTarget.Local));
        shrinkManager.Verify(m => m.ResetTargetLeases(It.IsAny<RoutingTarget>()), Times.Never);
        sessionAffinity.Verify(s => s.InvalidateTarget(It.IsAny<RoutingTarget>()), Times.Never);

        // Online -> Offline (must reset auto-shrink leases AND invalidate session affinity)
        Assert.Equal(TargetLivenessState.Offline, await sut.EnsureKnownAsync(RoutingTarget.Local));
        shrinkManager.Verify(m => m.ResetTargetLeases(RoutingTarget.Local), Times.Once);
        sessionAffinity.Verify(s => s.InvalidateTarget(RoutingTarget.Local), Times.Once);

        // Offline -> Online (must reset auto-shrink leases again, must NOT re-invalidate session affinity)
        Assert.Equal(TargetLivenessState.Online, await sut.EnsureKnownAsync(RoutingTarget.Local));
        shrinkManager.Verify(m => m.ResetTargetLeases(RoutingTarget.Local), Times.Exactly(2));
        sessionAffinity.Verify(s => s.InvalidateTarget(RoutingTarget.Local), Times.Once);
    }

    private static async Task AssertEventuallyAsync(Func<bool> condition, int timeoutMs = 3000, int pollMs = 20)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                Assert.Fail("Condition was not met within the timeout.");
            }

            await Task.Delay(pollMs);
        }
    }
}
