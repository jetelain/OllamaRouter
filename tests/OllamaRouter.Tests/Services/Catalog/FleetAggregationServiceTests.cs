using OllamaRouter.Tests.TestHelpers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using FleetShowBestEntry = OllamaRouter.Services.Catalog.FleetAggregationService.FleetShowBestEntry;

namespace OllamaRouter.Tests.Services.Catalog;

public class FleetAggregationServiceTests : IDisposable
{
    public const string DesktopAuthority = "127.0.0.1:11435";
    public const string ServerAuthority = "192.168.1.25:11434";
    public const string LaptopAuthority = "10.0.0.9:11434";

    public const string DesktopUrl = $"http://{DesktopAuthority}";
    public const string ServerUrl = $"http://{ServerAuthority}";
    public const string LaptopUrl = $"http://{LaptopAuthority}";

    private readonly OllamaRouterOptions _options = new()
    {
        Targets =
        [
            new OllamaTargetOptions { Name = "Desktop", Url = DesktopUrl },
            new OllamaTargetOptions { Name = "Server", Url = ServerUrl },
            new OllamaTargetOptions { Name = "Laptop", Url = LaptopUrl }
        ]
    };

    private readonly ModelCapabilityEngine _capabilityEngine =
        new(new Mock<IOllamaModelCatalogClient>().Object, new MemoryCache(new MemoryCacheOptions()), NullLogger<ModelCapabilityEngine>.Instance);

    private readonly FakeOllamaHttpHandler _handler = new();
    private readonly HttpClient _httpClient;
    private readonly OllamaModelCatalogClient _catalogClient;
    private readonly MemoryCache _memoryCache = new(new MemoryCacheOptions());
    private readonly ModelCatalogCacheService _catalogCache;

    private readonly Mock<ITargetLivenessService> _liveness = new();
    private readonly Mock<ITargetAvailabilityService> _availability = new();

    public FleetAggregationServiceTests()
    {
        _httpClient = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(4) };
        _catalogClient = new OllamaModelCatalogClient(_httpClient);
        _catalogCache = new ModelCatalogCacheService(
            _catalogClient,
            _memoryCache,
            NullLogger<ModelCatalogCacheService>.Instance,
            new TestOptionsMonitor<OllamaRouterOptions>(_options));

        _liveness
            .Setup(t => t.EnsureKnownAsync(It.IsAny<RoutingTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TargetLivenessState.Online);
        _liveness.Setup(t => t.IsOnline(It.IsAny<RoutingTarget>())).Returns(true);
        _liveness.Setup(t => t.IsOnline(It.IsAny<RoutingTarget>(), It.IsAny<TimeSpan>())).Returns(true);
        _liveness.SetupGet(t => t.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddMinutes(1));
        _liveness
            .Setup(t => t.GetFleetTargets())
            .Returns(new[] { new RoutingTarget("Desktop"), new RoutingTarget("Server"), new RoutingTarget("Laptop") });
        _liveness
            .Setup(t => t.GetEntries())
            .Returns(OnlineEntries());

        _availability.Setup(t => t.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);
    }

    public void Dispose() => _httpClient.Dispose();

    private static RoutingTarget Dt = new("Desktop");
    private static RoutingTarget Sv = new("Server");
    private static RoutingTarget Lp = new("Laptop");

    private static Dictionary<RoutingTarget, TargetLivenessEntry> OnlineEntries() => new()
    {
        [Dt] = new(Dt, TargetLivenessState.Online, null, DateTimeOffset.UtcNow),
        [Sv] = new(Sv, TargetLivenessState.Online, null, DateTimeOffset.UtcNow),
        [Lp] = new(Lp, TargetLivenessState.Online, null, DateTimeOffset.UtcNow)
    };

    private FleetAggregationService CreateService(int? perTargetTimeoutMs = null)
    {
        var options = _options;
        if (perTargetTimeoutMs is not null)
        {
            options = new OllamaRouterOptions { Targets = _options.Targets };
            options.Aggregation.PerTargetTimeoutMs = perTargetTimeoutMs.Value;
        }

        return new FleetAggregationService(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            _catalogClient,
            _catalogCache,
            _liveness.Object,
            _availability.Object,
            _memoryCache,
            NullLogger<FleetAggregationService>.Instance,
            _capabilityEngine);
    }

    private static string TagsBody(params (string Name, int Size)[] models)
    {
        var arr = new JsonArray();
        foreach (var (name, size) in models)
        {
            arr.Add(new JsonObject { ["name"] = name, ["model"] = name, ["size"] = size });
        }

        return new JsonObject { ["models"] = arr }.ToJsonString();
    }

    private void SeedTags(string authority, params (string Name, int Size)[] models)
    {
        _handler.ForAuthority(authority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /api/tags"] = TagsBody(models) }
        });
    }

    [Fact]
    public async Task GetTagsFleet_ReturnsUnionInConfigOrder_WithoutDuplicates()
    {
        SeedTags(DesktopAuthority, ("llama3", 100), ("shared", 1));
        SeedTags(ServerAuthority, ("qwen3", 200), ("shared", 999));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        var service = CreateService();
        var merged = await service.GetTagsFleetAsync(null);

        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Equal(new[] { "llama3", "shared", "qwen3", "gemma3" }, names);

        // First-encountered (higher-priority) target wins on the duplicate key.
        var shared = merged.Single(m => m?["name"]?.GetValue<string>() == "shared");
        Assert.Equal(1, shared!["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task GetTagsFleet_SlowDaemon_ServedFromCache_WithinBudget()
    {
        // Seed the Lp's stale slot by serving it fast once.
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("qwen3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));
        var service = CreateService();
        await service.GetTagsFleetAsync(null);

        // Now the Lp becomes a slow (asleep) daemon: it misses the 500 ms budget.
        _handler.Behavior(LaptopAuthority).Latency = TimeSpan.FromSeconds(3);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var merged = await service.GetTagsFleetAsync(null);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"Aggregation took {sw.Elapsed.TotalMilliseconds:F0} ms; a slow daemon must not block beyond the budget + margin.");

        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        // The stale Lp catalog is still merged in (stale-while-revalidate).
        Assert.Contains("gemma3", names);
        Assert.Contains("llama3", names);
        Assert.Contains("qwen3", names);
    }

    [Fact]
    public async Task GetTagsFleet_NeverSeenSlowDaemon_ContributesNothing_WithoutHanging()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("qwen3", 200));
        _handler.ForAuthority(LaptopAuthority, new FakeOllamaHttpHandler.TargetBehavior { Hang = true });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var merged = await CreateService().GetTagsFleetAsync(null);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"Aggregation took {sw.Elapsed.TotalMilliseconds:F0} ms; an unresponsive daemon must not hang the response.");

        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Equal(new[] { "llama3", "qwen3" }, names);
    }

    [Fact]
    public async Task GetPsFleet_MergesEveryTarget_WithRouterTargetAndOwnVram()
    {
        // The same model ("llama3") runs on BOTH Dt and Sv with different pids/VRAM.
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /api/ps"] = """{"models":[{"name":"llama3","pid":100,"size_vram":1000},{"name":"gemma3","pid":101,"size_vram":500}]}"""
            }
        });
        _handler.ForAuthority(ServerAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /api/ps"] = """{"models":[{"name":"llama3","pid":900,"size_vram":4000},{"name":"qwen3","pid":901,"size_vram":2000}]}"""
            }
        });
        SeedTags(LaptopAuthority, ("asleep-model", 1)); // Lp contributes nothing live; no ps slot.

        var merged = await CreateService().GetPsFleetAsync();

        Assert.Equal(4, merged.Count);

        // No cross-target dedupe: llama3 appears twice, each with its own pid + VRAM + target.
        var llamaEntries = merged
            .Where(m => m?["name"]?.GetValue<string>() == "llama3")
            .Cast<JsonObject>()
            .ToList();
        Assert.Equal(2, llamaEntries.Count);
        var fromDesktop = llamaEntries.Single(e => e["pid"]!.GetValue<long>() == 100);
        var fromServer = llamaEntries.Single(e => e["pid"]!.GetValue<long>() == 900);
        Assert.Equal("Desktop", fromDesktop["router_target"]!.GetValue<string>());
        Assert.Equal(1000, fromDesktop["size_vram"]!.GetValue<long>());
        Assert.Equal("Server", fromServer["router_target"]!.GetValue<string>());
        Assert.Equal(4000, fromServer["size_vram"]!.GetValue<long>());

        // No invented field leaks; the internal marker is removed.
        Assert.DoesNotContain(merged, m => m?["__router_source_target"] is not null);
    }

    [Fact]
    public async Task GetTagsFleet_OfflineTarget_NeverContacted_ButStaleSlotStillContributes()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("qwen3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        // Populate the Lp's stale slot while it is online.
        await CreateService().GetTagsFleetAsync(null);

        // The Lp goes Offline: it must not be contacted, yet its cached catalog
        // (60 s stale slot) is still served.
        _liveness.Setup(t => t.IsOnline(Lp)).Returns(false);
        _liveness.Setup(t => t.IsOnline(Lp, It.IsAny<TimeSpan>())).Returns(false);
        _liveness.Setup(t => t.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [Dt] = new(Dt, TargetLivenessState.Online, null, DateTimeOffset.UtcNow),
            [Sv] = new(Sv, TargetLivenessState.Online, null, DateTimeOffset.UtcNow),
            [Lp] = new(Lp, TargetLivenessState.Offline, "connection error", DateTimeOffset.UtcNow)
        });
        _handler.Behavior(LaptopAuthority).Latency = TimeSpan.FromSeconds(5);

        var before = _handler.TotalCalls(LaptopAuthority);
        var merged = await CreateService().GetTagsFleetAsync(null);
        var after = _handler.TotalCalls(LaptopAuthority);

        Assert.Equal(before, after); // Offline target is never contacted.

        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Contains("gemma3", names); // Stale slot still contributes.
        Assert.Contains("llama3", names);
        Assert.Contains("qwen3", names);
    }

    [Fact]
    public async Task GetShowFleet_ModelOnTwoTargets_ReturnsLargestNumCtx_ThenServesFromCache()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200), ("qwen3", 10));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        // Dt declares a small pre-configured context; Sv declares a much larger one.
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 4096\n","details":{"family":"llama-on-desktop"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"modelfile":"# Modelfile\nPARAMETER num_ctx 262144\n","details":{"family":"llama-on-server"}}""";

        var service = CreateService();

        // First call: the fleet-wide scan contacts BOTH hosters and returns the payload of
        // the hoster with the largest declared num_ctx (Sv), not the highest-priority one.
        var result = await service.GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(result);
        Assert.Equal("llama-on-server", result!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(1, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));
        Assert.Equal(0, _handler.CountCalls(LaptopAuthority, "POST /api/show"));

        // White-box: the fleet best cache holds Sv's winning entry; the per-target
        // write-through keys of BOTH scanned hosters are populated.
        Assert.True(_memoryCache.TryGetValue<FleetShowBestEntry>("FleetAggregation:show-best:llama3", out var best));
        Assert.NotNull(best);
        Assert.Equal("Server", best!.TargetName);
        Assert.Equal(262144, best.NumCtx);
        Assert.True(_memoryCache.TryGetValue<JsonObject>("FleetAggregation:show:Desktop:llama3", out _));
        Assert.True(_memoryCache.TryGetValue<JsonObject>("FleetAggregation:show:Server:llama3", out _));

        // Second call within the 30 s window: served from the best cache with zero new I/O
        // of any kind (no /api/show, no /api/tags refresh — name sets + best cache both warm).
        var tagsBefore = _handler.CountCalls(DesktopAuthority, "GET /api/tags") +
                         _handler.CountCalls(ServerAuthority, "GET /api/tags") +
                         _handler.CountCalls(LaptopAuthority, "GET /api/tags");
        var result2 = await service.GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(result2);
        Assert.Equal("llama-on-server", result2!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(1, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));
        Assert.Equal(tagsBefore,
            _handler.CountCalls(DesktopAuthority, "GET /api/tags") +
            _handler.CountCalls(ServerAuthority, "GET /api/tags") +
            _handler.CountCalls(LaptopAuthority, "GET /api/tags"));
    }

    [Fact]
    public async Task GetShowFleet_NumCtxTie_EarlierConfigOrderHosterWins()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        // Both declare the SAME num_ctx: the earlier effective-target (config) order (Dt) wins.
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 16384\n","details":{"family":"llama-on-desktop"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 16384\n","details":{"family":"llama-on-server"}}""";

        var result = await CreateService().GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(result);
        Assert.Equal("llama-on-desktop", result!["details"]?["family"]?.GetValue<string>());
        Assert.True(_memoryCache.TryGetValue<FleetShowBestEntry>("FleetAggregation:show-best:llama3", out var best));
        Assert.Equal("Desktop", best!.TargetName);
        Assert.Equal(16384, best.NumCtx);
    }

    [Fact]
    public async Task GetShowFleet_AbsentNumCtxLosesToDeclared()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        // Dt's payload declares no num_ctx (score 0); Sv declares one ⇒ Sv wins even though
        // Dt is the higher-priority (earlier config-order) hoster.
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"modelfile":"# Modelfile","details":{"family":"llama-on-desktop"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 16384\n","details":{"family":"llama-on-server"}}""";

        var result = await CreateService().GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(result);
        Assert.Equal("llama-on-server", result!["details"]?["family"]?.GetValue<string>());
    }

    [Fact]
    public async Task GetShowFleet_AllAbsentNumCtx_HighestPriorityHosterWins()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        // Neither hoster declares a num_ctx: all scores are 0 ⇒ the earliest config-order
        // hoster (Dt) wins, preserving the legacy highest-priority behavior.
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"modelfile":"# Modelfile","details":{"family":"llama-on-desktop"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"modelfile":"# Modelfile","details":{"family":"llama-on-server"}}""";

        var result = await CreateService().GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(result);
        Assert.Equal("llama-on-desktop", result!["details"]?["family"]?.GetValue<string>());
    }

    [Fact]
    public async Task GetShowFleet_SlowHoster_MissedBudget_FastHosterWinsWithinBudget()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200), ("qwen3", 10));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 262144\n","details":{"family":"llama-on-desktop"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 4096\n","details":{"family":"llama-on-server"}}""";

        // Pre-warm the name-set caches of the hosters while all hosts are fast, so the
        // hoster enumeration below does NOT trigger an /api/tags refresh on the hanging host
        // (which would be bounded only by the 4 s client timeout, not the per-target budget).
        var service = CreateService();
        Assert.True(await _catalogCache.ModelExistsAsync(DesktopUrl, "llama3"));
        Assert.True(await _catalogCache.ModelExistsAsync(ServerUrl, "llama3"));

        // Dt (the larger num_ctx winner it would be) now hangs: it misses the 500 ms budget
        // and must not delay the response or block the winner selection.
        _handler.Behavior(DesktopAuthority).Hang = true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await service.GetShowFleetAsync("llama3", pinned: null);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"Fleet-wide scan took {sw.Elapsed.TotalMilliseconds:F0} ms; a hanging hoster must not block beyond the budget + margin.");
        Assert.NotNull(result);
        Assert.Equal("llama-on-server", result!["details"]?["family"]?.GetValue<string>());
        // Dt was contacted exactly once (cancelled at the budget); no fake/stale data served.
        Assert.Equal(1, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));
    }

    [Fact]
    public async Task GetShowFleet_NeverSeenHangingHoster_Bounded_AndStillServesFastHoster()
    {
        // Dt is NEVER seen: the hoster enumeration's /api/tags lookup reaches the hanging
        // daemon, bounded by the 4 s HttpClient timeout (no deadlock), so Dt is simply not
        // considered a hoster and Sv (the single hoster) serves.
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior { Hang = true });
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 4096\n","details":{"family":"llama-on-server"}}""";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await CreateService().GetShowFleetAsync("llama3", pinned: null);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(8000),
            $"Never-seen hanging hoster took {sw.Elapsed.TotalMilliseconds:F0} ms; the call must be bounded (client timeout + margin), never infinite.");
        Assert.NotNull(result);
        Assert.Equal("llama-on-server", result!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(0, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));
    }

    [Fact]
    public async Task GetShowFleet_PinnedTarget_HonoredOverPriority()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        const string serverShow = """{"details":{"family":"llama-on-server"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] = serverShow;

        var result = await CreateService().GetShowFleetAsync("llama3", pinned: Sv);
        Assert.NotNull(result);
        Assert.Equal("llama-on-server", result!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));

        // A pin NEVER fans out: no /api/show traffic to any other hoster.
        Assert.Equal(0, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(0, _handler.CountCalls(LaptopAuthority, "POST /api/show"));
        // And it never writes the fleet best cache.
        Assert.False(_memoryCache.TryGetValue<FleetShowBestEntry>("FleetAggregation:show-best:llama3", out _));
    }

    [Fact]
    public async Task GetShowFleet_PinnedTargetOffline_FallsBackToPrimary()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200));
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] = """{"details":{"family":"desktop"}}""";

        // The pinned target (Sv) is offline: the request must reach the primary target.
        // There is no "Local"-named target, so the primary is the first enabled effective
        // target, i.e. Dt.
        _liveness.Setup(t => t.IsOnline(Sv)).Returns(false);
        _liveness.Setup(t => t.IsOnline(Sv, It.IsAny<TimeSpan>())).Returns(false);
        _liveness.Setup(t => t.EnsureKnownAsync(Sv, It.IsAny<CancellationToken>())).ReturnsAsync(TargetLivenessState.Offline);

        var result = await CreateService().GetShowFleetAsync("llama3", pinned: Sv);
        Assert.NotNull(result);
        Assert.Equal("desktop", result!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(0, _handler.CountCalls(ServerAuthority, "POST /api/show"));
    }

    [Fact]
    public async Task GetShowFleet_NoHosterKnown_FallsBackToPrimary()
    {
        SeedTags(DesktopAuthority, ("gemma3", 300));
        SeedTags(ServerAuthority, ("qwen3", 200));
        SeedTags(LaptopAuthority, ("llama3", 100));
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] = """{"details":{"family":"desktop"}}""";

        // "mystery" is not in any cached catalog; primary (first effective target) = Dt.
        var result = await CreateService().GetShowFleetAsync("mystery", pinned: null);
        Assert.NotNull(result);
        Assert.Equal("desktop", result!["details"]?["family"]?.GetValue<string>());
    }

    [Fact]
    public async Task GetShowFleet_SingleHoster_ExactlyOneShowCall()
    {
        // The model is hosted by Sv only: the single-hoster path issues exactly one
        // /api/show, with no redundant calls to the other targets.
        SeedTags(DesktopAuthority, ("gemma3", 300));
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("qwen3", 10));
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 131072\n","details":{"family":"llama-on-server"}}""";

        var result = await CreateService().GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(result);
        Assert.Equal("llama-on-server", result!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));
        Assert.Equal(0, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(0, _handler.CountCalls(LaptopAuthority, "POST /api/show"));
        // The single-hoster path does not touch the fleet best cache.
        Assert.False(_memoryCache.TryGetValue<FleetShowBestEntry>("FleetAggregation:show-best:llama3", out _));
    }

    [Fact]
    public async Task GetShowFleet_PinnedNonWinningHoster_ReturnsPinnedPayload()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("llama3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 4096\n","details":{"family":"llama-on-desktop"}}""";
        _handler.Behavior(ServerAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 262144\n","details":{"family":"llama-on-server"}}""";

        var service = CreateService();

        // Unpinned: the fan-out scans both; Sv (larger num_ctx) wins the fleet best cache.
        var fleetResult = await service.GetShowFleetAsync("llama3", pinned: null);
        Assert.NotNull(fleetResult);
        Assert.Equal("llama-on-server", fleetResult!["details"]?["family"]?.GetValue<string>());

        // Pinned to Dt (the non-winning hoster): the pin bypasses the best cache and
        // returns Dt's own payload (served from the fan-out's per-target write-through,
        // so no further /api/show traffic to either daemon).
        var pinnedResult = await service.GetShowFleetAsync("llama3", pinned: Dt);
        Assert.NotNull(pinnedResult);
        Assert.Equal("llama-on-desktop", pinnedResult!["details"]?["family"]?.GetValue<string>());
        Assert.Equal(1, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(1, _handler.CountCalls(ServerAuthority, "POST /api/show"));
    }

    [Fact]
    public async Task GetTagsFleet_PerTargetBudgetOption_IsHonored()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedTags(ServerAuthority, ("qwen3", 200));
        SeedTags(LaptopAuthority, ("gemma3", 300));

        // Populate the Lp's stale slot first (all fast).
        var service = CreateService();
        await service.GetTagsFleetAsync(null);

        // Now shrink the budget so the (now slow) Lp definitely misses it.
        _handler.Behavior(LaptopAuthority).Latency = TimeSpan.FromMilliseconds(400);
        var fastService = CreateService(perTargetTimeoutMs: 300);

        var merged = await fastService.GetTagsFleetAsync(null);
        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Contains("gemma3", names); // Stale fallback after the lowered budget fired.
        Assert.Contains("llama3", names);
    }

    [Fact]
    public void GetFanOutTargets_ExcludesOfflineTargets()
    {
        _liveness.Setup(t => t.IsOnline(Lp)).Returns(false);
        _liveness.Setup(t => t.IsOnline(Lp, It.IsAny<TimeSpan>())).Returns(false);
        _liveness.Setup(t => t.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [Dt] = new(Dt, TargetLivenessState.Online, null, DateTimeOffset.UtcNow),
            [Sv] = new(Sv, TargetLivenessState.Online, null, DateTimeOffset.UtcNow),
            [Lp] = new(Lp, TargetLivenessState.Offline, "down", DateTimeOffset.UtcNow)
        });

        var fanOut = CreateService().GetFanOutTargets();
        Assert.Equal(new[] { "Desktop", "Server" }, fanOut.Select(t => t.Name));
    }

    [Fact]
    public void GetFanOutTargets_ToleratesProbeOlderThanDefaultTtl_WhenWithinTolerantWindow()
    {
        _liveness.Setup(t => t.IsOnline(It.IsAny<RoutingTarget>())).Returns(false);
        _liveness.Setup(t => t.IsOnline(It.IsAny<RoutingTarget>(), ITargetLivenessService.DefaultTolerantCacheTtl)).Returns(true);
        _liveness.Setup(t => t.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [Dt] = new(Dt, TargetLivenessState.Online, null, DateTimeOffset.UtcNow.AddSeconds(-6)),
            [Sv] = new(Sv, TargetLivenessState.Online, null, DateTimeOffset.UtcNow.AddSeconds(-6)),
            [Lp] = new(Lp, TargetLivenessState.Online, null, DateTimeOffset.UtcNow.AddSeconds(-6))
        });

        var fanOut = CreateService().GetFanOutTargets();
        Assert.Equal(new[] { "Desktop", "Server", "Laptop" }, fanOut.Select(t => t.Name));
    }

    // --- Mixed fleet: Desktop (Ollama) + Provider (OpenAI) — task #62 ------------------------

    public const string ProviderAuthority = "api.provider.example";
    public const string ProviderUrl = $"http://{ProviderAuthority}";

    private sealed class MixedFleet
    {
        public MemoryCache MemoryCache { get; init; } = null!;
        public FleetAggregationService Service { get; init; } = null!;
    }

    private MixedFleet CreateMixedFleet(params (string Name, int? Ctx, string? Quant)[] roster)
    {
        return CreateMixedFleet(roster, discovery: null);
    }

    private MixedFleet CreateMixedFleet(
        (string Name, int? Ctx, string? Quant)[] roster,
        ModelPricingDiscoveryService? discovery)
    {
        var provider = new OllamaTargetOptions
        {
            Name = "Provider",
            Url = ProviderUrl,
            Type = TargetType.OpenAI,
            ApiKey = "sk-test"
        };
        foreach (var (name, ctx, quant) in roster)
        {
            provider.Models.Add(new TargetModelConfig { Name = name, ContextLength = ctx, Quantization = quant });
        }

        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Desktop", Url = DesktopUrl },
                provider
            ]
        };
        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new ModelCatalogCacheService(
            _catalogClient,
            memoryCache,
            NullLogger<ModelCatalogCacheService>.Instance,
            new TestOptionsMonitor<OllamaRouterOptions>(options));
        var service = new FleetAggregationService(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            _catalogClient,
            cache,
            _liveness.Object,
            _availability.Object,
            memoryCache,
            NullLogger<FleetAggregationService>.Instance,
            _capabilityEngine,
            discovery);
        return new MixedFleet { MemoryCache = memoryCache, Service = service };
    }

    private static string ModelsDataBody(params (string Id, long Created)[] models)
    {
        var data = new JsonArray();
        foreach (var (id, created) in models)
        {
            data.Add(new JsonObject { ["id"] = id, ["object"] = "model", ["created"] = created, ["owned_by"] = "openai" });
        }

        return new JsonObject { ["object"] = "list", ["data"] = data }.ToJsonString();
    }

    private void SeedProviderModels(params (string Id, long Created)[] models)
    {
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = ModelsDataBody(models) }
        });
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_UnionInConfigOrder_OpenAiEntriesCanonical_BearerOnlyToProvider()
    {
        SeedTags(DesktopAuthority, ("llama3", 100), ("gpt-4o", 1));
        SeedProviderModels(("llama3", 1_700_000_000L), ("gpt-4o-mini", 1_700_000_001L), ("llama-3.3-70b", 1_690_000_000L));
        var fleet = CreateMixedFleet(("gpt-4o", 98_304, "none"));

        var merged = await fleet.Service.GetTagsFleetAsync(null);

        // Union in config order; the earlier (Ollama) entry wins on the shared names
        // ("llama3" and "gpt-4o" exist on both targets → first-encountered wins).
        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Equal(new[] { "llama3", "gpt-4o", "gpt-4o-mini", "llama-3.3-70b" }, names);
        Assert.Equal(100L, merged.Single(m => m?["name"]?.GetValue<string>() == "llama3")!["size"]!.GetValue<long>());
        Assert.Equal(1L, merged.Single(m => m?["name"]?.GetValue<string>() == "gpt-4o")!["size"]!.GetValue<long>());

        // Provider-only entries are canonical Ollama-shaped entries (strict IDE client shape).
        var gptMini = merged.Single(m => m?["name"]?.GetValue<string>() == "gpt-4o-mini")!.AsObject();
        Assert.Equal("gpt-4o-mini", gptMini["model"]?.GetValue<string>());
        Assert.Equal(0L, gptMini["size"]!.GetValue<long>());
        Assert.Equal("gpt", gptMini["details"]!["family"]?.GetValue<string>());
        Assert.Equal("cloud", gptMini["details"]!["quantization_level"]?.GetValue<string>());
        Assert.True(DateTimeOffset.TryParseExact(
            gptMini["modified_at"]!.GetValue<string>(), "o", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var modifiedAt));
        Assert.Equal(1_700_000_001L, modifiedAt.ToUnixTimeSeconds()); // created passthrough

        var llama33 = merged.Single(m => m?["name"]?.GetValue<string>() == "llama-3.3-70b")!.AsObject();
        Assert.Equal("llama", llama33["details"]!["family"]?.GetValue<string>());
        Assert.Equal("70.0B", llama33["details"]!["parameter_size"]?.GetValue<string>());
        Assert.Equal("cloud", llama33["details"]!["quantization_level"]?.GetValue<string>());

        // Bearer auth went to the OpenAI authority ONLY — never to the Ollama daemon.
        Assert.False(_handler.AuthorizationHeaders.ContainsKey(DesktopAuthority));
        Assert.Contains("Bearer sk-test", _handler.AuthorizationHeaders[ProviderAuthority]);
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_RosterMerge_LiveIsMembership_RosterHintsOnly_AppendsMissing()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedProviderModels(("gpt-4o", 1_700_000_000L), ("gpt-4o-mini", 1_700_000_001L));
        var fleet = CreateMixedFleet(("gpt-4o", 98_304, "none"), ("claude-3-5-sonnet", null, null));

        var merged = await fleet.Service.GetTagsFleetAsync(null);

        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        // Live ids all appear (the roster never hides a live model, e.g. gpt-4o-mini)...
        Assert.Contains("gpt-4o-mini", names);
        // ...roster-only entries are appended (static availability)...
        Assert.Contains("claude-3-5-sonnet", names);

        var gpt = merged.Single(m => m?["name"]?.GetValue<string>() == "gpt-4o")!;
        Assert.Equal("none", gpt["details"]?["quantization_level"]?.GetValue<string>());

        var claude = merged.Single(m => m?["name"]?.GetValue<string>() == "claude-3-5-sonnet")!;
        Assert.Equal("claude", claude["details"]?["family"]?.GetValue<string>());
        Assert.Equal(0L, claude["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_ProviderDown_RosterCatalogServed_WriteThrough()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = "401 {\"error\":\"unauthorized\"}" }
        });
        var fleet = CreateMixedFleet(("gpt-4o", 98_304, "none"));

        var merged = await fleet.Service.GetTagsFleetAsync(null);
        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();

        Assert.Contains("llama3", names);
        Assert.Contains("gpt-4o", names); // the static roster keeps the target visible

        // Write-through: the merged roster catalog was cached as the stale slot, so the next
        // call (provider still down) is served identically.
        var merged2 = await fleet.Service.GetTagsFleetAsync(null);
        Assert.Contains("gpt-4o", merged2.Select(m => m?["name"]?.GetValue<string>()));
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_ProviderHungEmptyRoster_StaleSlotServesPreviousCatalog_WithinBudget()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedProviderModels(("gpt-4o", 1_700_000_000L));
        var fleet = CreateMixedFleet(); // permissive (empty roster)

        var first = await fleet.Service.GetTagsFleetAsync(null);
        Assert.Contains("gpt-4o", first.Select(m => m?["name"]?.GetValue<string>()));

        // The provider now hangs: with an empty roster the live fetcher degrades to
        // (null, false) and the 60 s stale slot serves the previous merged catalog.
        _handler.Behavior(ProviderAuthority).Hang = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var second = await fleet.Service.GetTagsFleetAsync(null);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"Aggregation took {sw.Elapsed.TotalMilliseconds:F0} ms; a hung provider must not block.");
        Assert.Contains("gpt-4o", second.Select(m => m?["name"]?.GetValue<string>()));
        Assert.Contains("llama3", second.Select(m => m?["name"]?.GetValue<string>()));
    }

    [Fact]
    public async Task MixedFleet_GetV1Models_LiveDataVerbatim_RosterOnlyAppended_CreatedZero()
    {
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /v1/models"] = """{"object":"list","data":[{"id":"llama3","object":"model","created":5,"owned_by":"desktop"}]}""",
                ["GET /api/tags"] = """{"models":[{"name":"llama3"}]}"""
            }
        });
        SeedProviderModels(("gpt-4o", 1_700_000_000L));
        var fleet = CreateMixedFleet(("gpt-4o", 98_304, "none"), ("claude-3-5-sonnet", null, null));

        var merged = await fleet.Service.GetOpenAIModelsFleetAsync(null);

        var ids = merged.Select(m => m?["id"]?.GetValue<string>()).ToList();
        Assert.Equal(new[] { "llama3", "gpt-4o", "claude-3-5-sonnet" }, ids);

        // The live provider payload passes through verbatim (its own created/owned_by kept)...
        var gpt = merged.Single(m => m?["id"]?.GetValue<string>() == "gpt-4o")!;
        Assert.Equal(1_700_000_000L, gpt["created"]!.GetValue<long>());
        Assert.Equal("openai", gpt["owned_by"]?.GetValue<string>());
        // ...and the roster-only appendage uses the OpenAI shape with created = 0.
        var claude = merged.Single(m => m?["id"]?.GetValue<string>() == "claude-3-5-sonnet")!;
        Assert.Equal(0L, claude["created"]!.GetValue<long>());
        Assert.Equal("model", claude["object"]?.GetValue<string>());
        Assert.Equal("Provider", claude["owned_by"]?.GetValue<string>());
    }

    [Fact]
    public async Task MixedFleet_GetPsFleet_NeverContactsOpenAiAuthority()
    {
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /api/ps"] = """{"models":[{"name":"llama3","pid":10,"size_vram":1000}]}""" }
        });
        var fleet = CreateMixedFleet(("gpt-4o", null, null));

        var merged = await fleet.Service.GetPsFleetAsync();

        Assert.Single(merged);
        Assert.Equal("Desktop", merged[0]!["router_target"]?.GetValue<string>());
        Assert.Equal(0, _handler.TotalCalls(ProviderAuthority)); // never fetched, never contributes
    }

    [Fact]
    public async Task MixedFleet_GetShowFleet_PermissiveProvider_Synthesized_ZeroNetwork_Cached()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        var fleet = CreateMixedFleet(); // permissive: hosts every requested model name

        var result = await fleet.Service.GetShowFleetAsync("gpt-4o", pinned: null);

        Assert.NotNull(result);
        Assert.Equal(0, _handler.TotalCalls(ProviderAuthority)); // zero network I/O end-to-end
        Assert.Equal(128_000, ModelMetadataParser.ParseNumCtx(result)); // gpt-4o heuristic CMax
        Assert.Equal(128_000L, result!["model_info"]!["general.context_length"]!.GetValue<long>());
        Assert.Equal("gpt", result["details"]!["family"]?.GetValue<string>());
        // Same cache path as fetched payloads (per-target key, 30 s TTL).
        Assert.True(fleet.MemoryCache.TryGetValue<JsonObject>("FleetAggregation:show:Provider:gpt-4o", out _));
    }

    [Fact]
    public async Task MixedFleet_GetShowFleet_StrictRoster_ListedModelIsHoster_UnlistedIsNot()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        SeedProviderModels(("gpt-4o", 1_700_000_000L));
        var fleet = CreateMixedFleet(("gpt-4o", 98_304, null)); // strict roster

        var result = await fleet.Service.GetShowFleetAsync("gpt-4o", pinned: null);

        Assert.NotNull(result);
        Assert.Equal(0, _handler.TotalCalls(ProviderAuthority)); // roster check + synthesis: no HTTP
        Assert.Equal(98_304, ModelMetadataParser.ParseNumCtx(result)); // roster ContextLength tier

        // An unlisted model: no hoster anywhere → primary fallback fetch fails → null (502).
        var missing = await fleet.Service.GetShowFleetAsync("unlisted-model", pinned: null);
        Assert.Null(missing);
    }

    [Fact]
    public async Task MixedFleet_GetShowFleet_PinnedProvider_Synthesized_NoFanOut_BestCacheUntouched()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        var fleet = CreateMixedFleet(("gpt-4o", null, null));

        var result = await fleet.Service.GetShowFleetAsync("gpt-4o", pinned: new RoutingTarget("Provider"));

        Assert.NotNull(result);
        Assert.Equal(0, _handler.TotalCalls(ProviderAuthority));
        Assert.Equal(128_000, ModelMetadataParser.ParseNumCtx(result));
        Assert.True(fleet.MemoryCache.TryGetValue<JsonObject>("FleetAggregation:show:Provider:gpt-4o", out _));
        // Pinned requests never read or write the fleet best cache.
        Assert.False(fleet.MemoryCache.TryGetValue<FleetShowBestEntry>("FleetAggregation:show-best:gpt-4o", out _));
    }

    [Fact]
    public async Task MixedFleet_GetShowFleet_FleetWide_SynthesizedHosterWins_ThenBestCacheServesZeroNetwork()
    {
        SeedTags(DesktopAuthority, ("llama-3.3-70b", 100));
        _handler.Behavior(DesktopAuthority).Responses["POST /api/show"] =
            """{"parameters":"num_ctx 8192\n","details":{"family":"llama"}}""";
        SeedProviderModels(("llama-3.3-70b", 1_690_000_000L));
        var fleet = CreateMixedFleet(("llama-3.3-70b", null, null));

        // Two hosters (Desktop via /api/tags; Provider via the strict roster) → fleet-wide scan.
        var result = await fleet.Service.GetShowFleetAsync("llama-3.3-70b", pinned: null);

        // The synthesized hoster (llama-3.3-70b heuristic CMax 131 072) beats Ollama's 8 192.
        Assert.NotNull(result);
        Assert.Equal(131_072, ModelMetadataParser.ParseNumCtx(result));
        Assert.True(fleet.MemoryCache.TryGetValue<FleetShowBestEntry>("FleetAggregation:show-best:llama-3.3-70b", out var best));
        Assert.Equal("Provider", best!.TargetName);
        Assert.Equal(131_072, best.NumCtx);
        // Per-target write-through of the Ollama hoster's fetched payload.
        Assert.True(fleet.MemoryCache.TryGetValue<JsonObject>("FleetAggregation:show:Desktop:llama-3.3-70b", out _));
        Assert.Equal(1, _handler.CountCalls(DesktopAuthority, "POST /api/show"));
        Assert.Equal(0, _handler.TotalCalls(ProviderAuthority)); // synthesized: zero HTTP

        // Second call: served from the best cache with ZERO new network I/O of any kind.
        var callsBefore = _handler.TotalCalls(DesktopAuthority) + _handler.TotalCalls(ProviderAuthority);
        var result2 = await fleet.Service.GetShowFleetAsync("llama-3.3-70b", pinned: null);
        Assert.NotNull(result2);
        Assert.Equal(131_072, ModelMetadataParser.ParseNumCtx(result2));
        Assert.Equal(callsBefore, _handler.TotalCalls(DesktopAuthority) + _handler.TotalCalls(ProviderAuthority));
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_ProviderHung_RosterFallbackWithinBudget()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior { Hang = true });
        var fleet = CreateMixedFleet(("gpt-4o", 98_304, "none"));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var merged = await fleet.Service.GetTagsFleetAsync(null);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"Aggregation took {sw.Elapsed.TotalMilliseconds:F0} ms; a hung provider must not block.");
        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Contains("llama3", names);
        Assert.Contains("gpt-4o", names); // roster fallback kept the target visible
    }

    // ------------------------------------------------------------------
    //  Task #177: live-discovered per-model pricing from OpenAI /models
    // ------------------------------------------------------------------

    // OpenRouter-style /models body: per-token STRING pricing (incl. the unknown properties
    // OpenRouter sends), a free "0" model, and a model that omits pricing entirely.
    // NOTE: completion "0.0000015" → 1.5 per 1M (the AC1 fixture rates: 0.5 / 0.125 / 1.5).
    private const string OpenRouterModelsBody = """
        {
          "object": "list",
          "data": [
            {
              "id": "openai/gpt-4o",
              "name": "GPT-4o",
              "created": 1715558400,
              "owned_by": "openai",
              "pricing": {
                "prompt": "0.0000005",
                "completion": "0.0000015",
                "request": "0",
                "image": "null",
                "input_cache_read": "0.000000125",
                "input_cache_write": "0.000000625"
              }
            },
            {
              "id": "free-model",
              "name": "Free",
              "created": 1715558401,
              "owned_by": "someone",
              "pricing": { "prompt": "0", "completion": "0" }
            },
            { "id": "no-pricing-model", "name": "NoPricing", "created": 1715558402 }
          ]
        }
        """;

    private static ModelPricingService PricingService(IModelPricingDiscoveryService discovery)
    {
        return new ModelPricingService(
            new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions()),
            externalPricingFilePath: null,
            NullLogger<ModelPricingService>.Instance,
            discovery);
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_OpenRouterPricing_DiscoveredAndResolved()
    {
        SeedTags(DesktopAuthority, ("llama3", 100));
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = OpenRouterModelsBody }
        });
        var discovery = new ModelPricingDiscoveryService();
        var fleet = CreateMixedFleet([], discovery: discovery);

        var merged = await fleet.Service.GetTagsFleetAsync(null);

        // AC1: the fleet fetch recorded the provider-reported rates (per-token → per-1M)...
        var gpt = discovery.TryGet("Provider", "openai/gpt-4o");
        Assert.NotNull(gpt);
        Assert.Equal(0.5, gpt!.InputPricePerMillion);
        Assert.Equal(0.125, gpt.CachedInputPricePerMillion);
        Assert.Equal(1.5, gpt.OutputPricePerMillion);
        // ...AC3: the free model's exact-0 rates were stored...
        var free = discovery.TryGet("Provider", "free-model");
        Assert.NotNull(free);
        Assert.Equal(0.0, free!.InputPricePerMillion);
        Assert.Equal(0.0, free.OutputPricePerMillion);
        // ...and the no-pricing model yielded no entry (AC5 clean fallback).
        Assert.Null(discovery.TryGet("Provider", "no-pricing-model"));

        // The resolved cascade sees the discovered rates end-to-end (fetch → record → resolve).
        var rates = PricingService(discovery).ResolveModel("Provider", "openai/gpt-4o");
        Assert.Equal(0.5, rates.Input);
        Assert.Equal(0.125, rates.Cached);
        Assert.Equal(1.5, rates.Output);

        // The fleet catalog itself is unchanged: all live ids still present.
        var names = merged.Select(m => m?["name"]?.GetValue<string>()).ToList();
        Assert.Equal(new[] { "llama3", "openai/gpt-4o", "free-model", "no-pricing-model" }, names);
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_ProviderDownAfterSuccess_StaleRetention_ThenUpsert()
    {
        // AC7: a FAILED fetch after a success never touches the recorded table (stale
        // retention); a later successful fetch with changed rates overwrites (upsert).
        SeedTags(DesktopAuthority, ("llama3", 100));
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = OpenRouterModelsBody }
        });
        var discovery = new ModelPricingDiscoveryService();
        var fleet = CreateMixedFleet([], discovery: discovery); // permissive (empty) roster

        var first = await fleet.Service.GetTagsFleetAsync(null);
        Assert.Contains("openai/gpt-4o", first.Select(m => m?["name"]?.GetValue<string>()));
        Assert.Equal(0.5, discovery.TryGet("Provider", "openai/gpt-4o")!.InputPricePerMillion);

        // The provider now fails (401): with an empty roster the fetch degrades to
        // (null, false) → the stale slot serves; NOTHING new is recorded.
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = "401 {\"error\":\"unauthorized\"}" }
        });
        var second = await fleet.Service.GetTagsFleetAsync(null);
        Assert.Contains("openai/gpt-4o", second.Select(m => m?["name"]?.GetValue<string>())); // stale slot
        Assert.Equal(0.5, discovery.TryGet("Provider", "openai/gpt-4o")!.InputPricePerMillion); // retained

        // A later successful fetch with a re-priced model overwrites the entry.
        var rePriced = OpenRouterModelsBody.Replace("\"prompt\": \"0.0000005\"", "\"prompt\": \"0.0000010\"");
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = rePriced }
        });
        await fleet.Service.GetTagsFleetAsync(null);
        Assert.Equal(1.0, discovery.TryGet("Provider", "openai/gpt-4o")!.InputPricePerMillion); // upserted
        // A model absent from the newer response keeps its last recorded rates.
        Assert.Equal(0.0, discovery.TryGet("Provider", "free-model")!.InputPricePerMillion);
    }

    [Fact]
    public async Task MixedFleet_GetTagsFleet_RosterOnlyFallback_RecordsNothing()
    {
        // A provider that is down from the start (roster-only catalog fallback) must record
        // NOTHING — the fallback branches never touch the discovery store.
        SeedTags(DesktopAuthority, ("llama3", 100));
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = "401 {\"error\":\"unauthorized\"}" }
        });
        var discovery = new ModelPricingDiscoveryService();
        var fleet = CreateMixedFleet([("gpt-4o", 98_304, "none")], discovery: discovery);

        var merged = await fleet.Service.GetTagsFleetAsync(null);

        Assert.Contains("gpt-4o", merged.Select(m => m?["name"]?.GetValue<string>())); // roster serves
        Assert.Empty(discovery.TargetsWithPricing);
        Assert.Null(discovery.TryGet("Provider", "gpt-4o"));
    }

    [Fact]
    public async Task MixedFleet_GetV1Models_OpenRouterPricing_PassedThroughVerbatim_AndDiscovered()
    {
        // D5: the merged OpenAI-shape endpoint passes the provider payload VERBATIM (the
        // pricing object is already visible there), and the /v1/models hook records the same
        // discovered rates.
        SeedTags(DesktopAuthority, ("llama3", 100));
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /v1/models"] = """{"object":"list","data":[{"id":"llama3","object":"model","created":5,"owned_by":"desktop"}]}""",
                ["GET /api/tags"] = """{"models":[{"name":"llama3"}]}"""
            }
        });
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses = { ["GET /models"] = OpenRouterModelsBody }
        });
        var discovery = new ModelPricingDiscoveryService();
        var fleet = CreateMixedFleet([], discovery: discovery);

        var merged = await fleet.Service.GetOpenAIModelsFleetAsync(null);

        // Verbatim pass-through: the provider's pricing object is untouched on the wire.
        var gpt = merged.Single(m => m?["id"]?.GetValue<string>() == "openai/gpt-4o")!;
        Assert.Equal("0.0000005", gpt["pricing"]!["prompt"]?.GetValue<string>());
        Assert.Equal("0.000000125", gpt["pricing"]!["input_cache_read"]?.GetValue<string>());
        Assert.Equal("null", gpt["pricing"]!["image"]?.GetValue<string>()); // unknown props verbatim too

        // And the hook recorded the converted per-1M rates.
        Assert.Equal(0.5, discovery.TryGet("Provider", "openai/gpt-4o")!.InputPricePerMillion);
        Assert.Equal(0.125, discovery.TryGet("Provider", "openai/gpt-4o")!.CachedInputPricePerMillion);
        Assert.Equal(1.5, discovery.TryGet("Provider", "openai/gpt-4o")!.OutputPricePerMillion);
    }

    [Fact]
    public async Task MixedFleet_GetShow_UsesHarvestedOpenAiContextLength()
    {
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /v1/models"] = """{"object":"list","data":[]}""",
                ["GET /api/tags"] = """{"models":[]}"""
            }
        });
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /models"] = """{"object":"list","data":[{"id":"recursive/flint-v1.1:free","created":1700000000,"context_length":262144}]}"""
            }
        });

        var fleet = CreateMixedFleet([]);
        await fleet.Service.GetOpenAIModelsFleetAsync(null);

        var show = await fleet.Service.GetShowFleetAsync("recursive/flint-v1.1:free", new RoutingTarget("Provider"));
        Assert.NotNull(show);
        Assert.Equal(262_144, show!["details"]!["context_length"]!.GetValue<long>());
        Assert.Equal(262_144, show["model_info"]!["general.context_length"]!.GetValue<long>());
    }

    [Fact]
    public async Task MixedFleet_GetTagsThenUpdatedHarvest_InvalidatesStaleSynthesizedShowCache()
    {
        _handler.ForAuthority(DesktopAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /v1/models"] = """{"object":"list","data":[]}""",
                ["GET /api/tags"] = """{"models":[]}"""
            }
        });
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /models"] = """{"object":"list","data":[{"id":"new/ctx-model","created":1700000000}]}"""
            }
        });

        var fleet = CreateMixedFleet([]);
        // Warm /api/show BEFORE any context_length is harvested (caches 131_072 fallback).
        var initialShow = await fleet.Service.GetShowFleetAsync("new/ctx-model", new RoutingTarget("Provider"));
        Assert.Equal(131_072, initialShow!["details"]!["context_length"]!.GetValue<long>());

        // Now harvest via /api/tags with a real context_length — stale cache must be invalidated.
        _handler.ForAuthority(ProviderAuthority, new FakeOllamaHttpHandler.TargetBehavior
        {
            Responses =
            {
                ["GET /models"] = """{"object":"list","data":[{"id":"new/ctx-model","created":1700000000,"context_length":262144}]}"""
            }
        });
        await fleet.Service.GetTagsFleetAsync(null);

        var updatedShow = await fleet.Service.GetShowFleetAsync("new/ctx-model", new RoutingTarget("Provider"));
        Assert.Equal(262_144, updatedShow!["details"]!["context_length"]!.GetValue<long>());
        Assert.Equal(262_144, updatedShow["model_info"]!["general.context_length"]!.GetValue<long>());
    }
}
