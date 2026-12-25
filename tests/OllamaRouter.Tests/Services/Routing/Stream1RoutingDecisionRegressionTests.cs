using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Routing;

public class Stream1RoutingDecisionRegressionTests
{
    private const string LocalUrl = "http://127.0.0.1:11435";

    // ---- R1: EvaluateFleetTargetAsync affinity + eviction with implicit :latest ----

    [Fact]
    public async Task R1_EvaluateFleetTargetAsync_GrantsAffinityAndAvoidsEviction_WhenLoadedModelHasImplicitLatest()
    {
        var options = new OllamaRouterOptions
        {
            ContextFitMarginTokens = 0,
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = LocalUrl, MaxVramMB = 8_192, Enabled = true }
            ]
        };

        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsWithDigestAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync((new JsonArray
            {
                new JsonObject { ["name"] = "llama3.2:latest", ["size"] = 4_000L * 1_048_576L }
            }, "digest-1"));
        catalogClient.Setup(c => c.GetShowAsync(LocalUrl, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject
            {
                ["model_info"] = new JsonObject { ["general.parameter_count"] = 3_000_000_000L, ["llama.context_length"] = 131_072 },
                ["details"] = new JsonObject { ["family"] = "llama" }
            });

        var catalogCache = new Mock<IModelCatalogCacheService>();
        catalogCache.Setup(c => c.ModelExistsAsync(LocalUrl, "llama3.2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogCache.Setup(c => c.GetCurrentDigestAsync(LocalUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync("digest-1");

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

        var tracker = new Mock<ITargetExecutionTracker>();
        tracker.Setup(t => t.GetState(RoutingTarget.Local))
            .Returns(new TargetExecutionState(
                RoutingTarget.Local,
                InFlightRequests: 0,
                // VRAM nearly full so a missed affinity check triggers the -80 eviction penalty too.
                LoadedModels: [new TargetLoadedModel("llama3.2:latest", 6_000L * 1_048_576L)],
                TotalVramBytes: 6_000L * 1_048_576L,
                LastRefreshedAtUtc: DateTimeOffset.UtcNow,
                Stale: false));

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var capabilityEngine = new ModelCapabilityEngine(catalogClient.Object, memoryCache, NullLogger<ModelCapabilityEngine>.Instance);
        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(options);
        var cloudHandler = new CloudRoutingTargetHandler(availability.Object, monitor);

        var sut = new RoutingDecisionService(
            monitor,
            catalogCache.Object,
            liveness.Object,
            availability.Object,
            tracker.Object,
            capabilityEngine,
            cloudHandler,
            NullLogger<RoutingDecisionService>.Instance);

        var evaluations = new List<RoutingCandidateEvaluation>();
        await sut.DecideWithEvaluationsAsync(
            tokenCount: 100,
            modelName: "llama3.2",
            clientRequestedNumCtx: null,
            evaluations.Add);

        var localEval = Assert.Single(evaluations, e => e.Target == RoutingTarget.Local);
        Assert.True(localEval.Qualified);
        Assert.Equal(100, localEval.AffinityBonus);
        Assert.Equal(0, localEval.EvictionPenalty);
    }

    // ---- R16: OllamaRouterOptions.Models case-insensitive lookup ----

    [Fact]
    public void R16_OllamaRouterOptions_Models_LookupIsCaseInsensitive()
    {
        var thresholds = new ModelThresholds { MaxContextTokens = 65_536 };
        var options = new OllamaRouterOptions
        {
            Models =
            {
                ["Qwen3:8b"] = thresholds
            }
        };

        Assert.True(options.Models.TryGetValue("qwen3:8b", out var found));
        Assert.Same(thresholds, found);
    }
}
