using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Preload;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Catalog;

public class Stream1TagAndCatalogRegressionTests : IDisposable
{
    private const string LocalUrl = "http://127.0.0.1:11435";
    private const string RemoteUrl = "http://192.168.1.25:11434";

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose() => _cache.Dispose();

    // ---- R1: Implicit :latest tag matching ----

    [Fact]
    public async Task R1_ModelCatalogCacheService_ModelExistsAsync_MatchesImplicitLatest()
    {
        var client = new Mock<IOllamaModelCatalogClient>();
        client.Setup(c => c.GetTagsAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray
            {
                new JsonObject { ["name"] = "llama3.2:latest", ["model"] = "llama3.2:latest", ["size"] = 2_000_000_000L }
            });

        var sut = new ModelCatalogCacheService(client.Object, _cache);

        var exists = await sut.ModelExistsAsync(LocalUrl, "llama3.2");

        Assert.True(exists);
    }

    [Fact]
    public void R1_ModelMetadataParser_ResolvesWeightSizeAndQuantization_ForImplicitLatest()
    {
        var tags = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "llama3.2:latest",
                ["model"] = "llama3.2:latest",
                ["size"] = 2_019_393_189L,
                ["details"] = new JsonObject { ["quantization_level"] = "Q4_K_M" }
            }
        };

        var metadata = ModelMetadataParser.ParseModelMetadata("llama3.2", tags, show: null);

        Assert.Equal(2_019_393_189L, metadata.WeightSizeBytes);
        Assert.Equal("Q4_K_M", metadata.QuantizationLevel);
    }

    [Fact]
    public async Task R1_ModelPreloadService_ResidencyConfirmedAndIsResident_MatchImplicitLatest()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, MaxVramMB = 24_000, Enabled = true }
            ]
        };

        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsWithDigestAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync((new JsonArray
            {
                new JsonObject { ["name"] = "llama3.2", ["model"] = "llama3.2", ["size"] = 2_000_000_000L }
            }, "digest-1"));
        catalogClient.Setup(c => c.GetShowAsync(LocalUrl, "llama3.2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject
            {
                ["model_info"] = new JsonObject { ["general.parameter_count"] = 3_000_000_000L },
                ["details"] = new JsonObject { ["family"] = "llama" }
            });
        catalogClient.Setup(c => c.PreloadModelAsync(LocalUrl, "llama3.2", It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PreloadOutcome(true, null));
        catalogClient.Setup(c => c.GetRunningModelNamesAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["llama3.2:latest"]);

        var catalogCache = new Mock<IModelCatalogCacheService>();
        catalogCache.Setup(c => c.RefreshAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["llama3.2"]);
        catalogCache.Setup(c => c.ModelExistsAsync(LocalUrl, "llama3.2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogCache.Setup(c => c.GetCurrentDigestAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync("digest-1");

        var tracker = new Mock<ITargetExecutionTracker>();
        tracker.Setup(t => t.GetState(RoutingTarget.Local))
            .Returns(new TargetExecutionState(
                RoutingTarget.Local,
                InFlightRequests: 0,
                LoadedModels: [new TargetLoadedModel("llama3.2:latest", 2_000_000_000L)],
                TotalVramBytes: 2_000_000_000L,
                LastRefreshedAtUtc: DateTimeOffset.UtcNow,
                Stale: false));

        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddMinutes(-5));
        liveness.Setup(l => l.IsOnline(RoutingTarget.Local)).Returns(true);
        liveness.Setup(l => l.IsOnline(RoutingTarget.Local, It.IsAny<TimeSpan>())).Returns(true);
        liveness.Setup(l => l.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [RoutingTarget.Local] = new(RoutingTarget.Local, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, 1)
        });

        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);

        var capabilityEngine = new ModelCapabilityEngine(catalogClient.Object, _cache, NullLogger<ModelCapabilityEngine>.Instance);
        var sut = new ModelPreloadService(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            catalogClient.Object,
            catalogCache.Object,
            capabilityEngine,
            liveness.Object,
            availability.Object,
            tracker.Object,
            fleetHardware: null,
            NullLogger<ModelPreloadService>.Instance);

        var result = await sut.PreloadAsync("llama3.2", keepAliveSeconds: 60, contextIntentTokens: null, pinnedTarget: null);

        Assert.NotNull(result);
        Assert.True(result!.ResidencyConfirmed);
        Assert.Single(result.Candidates);
        Assert.True(result.Candidates[0].IsResident);
    }

    // ---- R11: Concurrent RegisterCapabilityCacheKeys + RefreshWithDigestAsync ----

    [Fact]
    public async Task R11_RegisterCapabilityCacheKeys_ConcurrentWithRefreshDigest_DoesNotThrow()
    {
        var client = new Mock<IOllamaModelCatalogClient>();
        var call = 0;
        client.Setup(c => c.GetTagsWithDigestAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var id = Interlocked.Increment(ref call);
                var tags = new JsonArray
                {
                    new JsonObject { ["name"] = $"m{id % 3}:latest", ["size"] = 100 }
                };
                return (tags, $"digest-{id % 2}");
            });

        var sut = new ModelCatalogCacheService(client.Object, _cache);
        await sut.RefreshWithDigestAsync(LocalUrl);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var exceptions = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var tasks = new List<Task>();
        for (var i = 0; i < 4; i++)
        {
            var workerId = i;
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    for (var j = 0; j < 2000 && !cts.IsCancellationRequested; j++)
                    {
                        sut.RegisterCapabilityCacheKeys(LocalUrl, [$"k-{workerId}-{j}"], $"digest-{j % 2}");
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            }));
        }

        for (var i = 0; i < 2; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    for (var j = 0; j < 500 && !cts.IsCancellationRequested; j++)
                    {
                        await sut.RefreshWithDigestAsync(LocalUrl);
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            }));
        }

        await Task.WhenAll(tasks);

        Assert.Empty(exceptions);
    }

    // ---- R15: FleetAggregationService ignores ITargetAvailabilityService.IsEnabled & /api/show pin hygiene ----

    [Fact]
    public void R15_GetFanOutTargets_ExcludesAdministrativelyDisabledTarget()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
            ]
        };
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(RoutingTarget.Local)).Returns(false);
        availability.Setup(a => a.IsEnabled(RoutingTarget.Remote)).Returns(true);

        var sut = BuildAggregationService(options, availability, new Mock<IOllamaModelCatalogClient>());

        var targets = sut.GetFanOutTargets();

        Assert.Equal(["Remote"], targets.Select(t => t.Name!).ToArray());
    }

    [Fact]
    public async Task R15_GetTagsFleetAsync_ExcludesAdministrativelyDisabledTarget()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
            ]
        };
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(RoutingTarget.Local)).Returns(false);
        availability.Setup(a => a.IsEnabled(RoutingTarget.Remote)).Returns(true);

        var client = new Mock<IOllamaModelCatalogClient>();
        client.Setup(c => c.FetchArrayBoundedAsync(LocalUrl, "/api/tags", "models", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new JsonArray { new JsonObject { ["name"] = "local-only:latest" } }, true));
        client.Setup(c => c.FetchArrayBoundedAsync(RemoteUrl, "/api/tags", "models", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new JsonArray { new JsonObject { ["name"] = "remote-model:latest" } }, true));

        var sut = BuildAggregationService(options, availability, client);

        var tags = await sut.GetTagsFleetAsync(cloudSyntheses: null);
        var names = tags.Select(t => t?["name"]?.GetValue<string>()).ToArray();

        Assert.DoesNotContain("local-only:latest", names);
        Assert.Contains("remote-model:latest", names);
    }

    [Fact]
    public async Task R15_GetTagsFleetAsync_ExcludesCloudSyntheses_WhenCloudTargetDisabled()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
            ]
        };
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(RoutingTarget.Remote)).Returns(true);
        availability.Setup(a => a.IsEnabled(RoutingTarget.Cloud)).Returns(false);

        var client = new Mock<IOllamaModelCatalogClient>();
        client.Setup(c => c.FetchArrayBoundedAsync(RemoteUrl, "/api/tags", "models", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new JsonArray { new JsonObject { ["name"] = "remote-model:latest" } }, true));

        var sut = BuildAggregationService(options, availability, client);
        var cloudSyntheses = new JsonNode[]
        {
            new JsonObject { ["name"] = "cloud-synth", ["model"] = "cloud-synth" }
        };

        var tags = await sut.GetTagsFleetAsync(cloudSyntheses);
        var names = tags.Select(t => t?["name"]?.GetValue<string>()).ToArray();

        Assert.DoesNotContain("cloud-synth", names);
        Assert.Contains("remote-model:latest", names);
    }

    [Fact]
    public async Task R15_GetShowFleetAsync_IgnoresConfigDisabledPinnedTarget()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = false },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
            ]
        };
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);

        var client = new Mock<IOllamaModelCatalogClient>();
        client.Setup(c => c.GetTagsAsync(RemoteUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray { new JsonObject { ["name"] = "llama3" } });
        client.Setup(c => c.GetShowAsync(LocalUrl, "llama3", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["details"] = new JsonObject { ["family"] = "from-disabled-local" } });
        client.Setup(c => c.GetShowAsync(RemoteUrl, "llama3", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["details"] = new JsonObject { ["family"] = "from-enabled-remote" } });

        var sut = BuildAggregationService(options, availability, client);

        var result = await sut.GetShowFleetAsync("llama3", RoutingTarget.Local);

        Assert.NotNull(result);
        Assert.Equal("from-enabled-remote", result!["details"]?["family"]?.GetValue<string>());
        client.Verify(c => c.GetShowAsync(LocalUrl, "llama3", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task R15_GetShowFleetAsync_PrimaryFallback_SkipsAdminDisabledLocal()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true },
                new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
            ]
        };
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(RoutingTarget.Local)).Returns(false);
        availability.Setup(a => a.IsEnabled(RoutingTarget.Remote)).Returns(true);

        var client = new Mock<IOllamaModelCatalogClient>();
        // Neither target hosts "unknown-model" -> step (3) primary fallback.
        client.Setup(c => c.GetTagsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray());
        client.Setup(c => c.GetShowAsync(RemoteUrl, "unknown-model", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["details"] = new JsonObject { ["family"] = "from-remote-fallback" } });

        var sut = BuildAggregationService(options, availability, client);

        var result = await sut.GetShowFleetAsync("unknown-model", pinned: null);

        Assert.NotNull(result);
        Assert.Equal("from-remote-fallback", result!["details"]?["family"]?.GetValue<string>());
        client.Verify(c => c.GetShowAsync(LocalUrl, "unknown-model", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task R1_ModelCatalogCacheService_ModelExistsAsync_MatchesLatestAgainstUntagged()
    {
        var client = new Mock<IOllamaModelCatalogClient>();
        client.Setup(c => c.GetTagsAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray { new JsonObject { ["name"] = "llama3" } });

        var sut = new ModelCatalogCacheService(client.Object, _cache);

        Assert.True(await sut.ModelExistsAsync(LocalUrl, "llama3:latest"));
        Assert.False(await sut.ModelExistsAsync(LocalUrl, "llama3:8b"));
    }

    [Fact]
    public void R1_ModelMetadataParser_MatchesLatestAgainstUntagged()
    {
        var tags = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "llama3",
                ["size"] = 4_200_000_000L,
                ["details"] = new JsonObject { ["quantization_level"] = "Q4_K_M" }
            }
        };

        var metadata = ModelMetadataParser.ParseModelMetadata("llama3:latest", tags, show: null);

        Assert.Equal(4_200_000_000L, metadata.WeightSizeBytes);
        Assert.Equal("Q4_K_M", metadata.QuantizationLevel);
    }

    private FleetAggregationService BuildAggregationService(
        OllamaRouterOptions options,
        Mock<ITargetAvailabilityService> availability,
        Mock<IOllamaModelCatalogClient> client)
    {
        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddMinutes(-5));
        liveness.Setup(l => l.IsOnline(It.IsAny<RoutingTarget>())).Returns(true);
        liveness.Setup(l => l.IsOnline(It.IsAny<RoutingTarget>(), It.IsAny<TimeSpan>())).Returns(true);
        liveness.Setup(l => l.GetEntries()).Returns(
            options.GetEffectiveTargets().ToDictionary(
                t => new RoutingTarget(t.Name!),
                t => new TargetLivenessEntry(new RoutingTarget(t.Name!), TargetLivenessState.Online, null, DateTimeOffset.UtcNow, 1)));

        var catalogCache = new ModelCatalogCacheService(client.Object, _cache);
        var capabilityEngine = new ModelCapabilityEngine(client.Object, _cache, NullLogger<ModelCapabilityEngine>.Instance);
        return new FleetAggregationService(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            client.Object,
            catalogCache,
            liveness.Object,
            availability.Object,
            _cache,
            NullLogger<FleetAggregationService>.Instance,
            capabilityEngine);
    }
}
