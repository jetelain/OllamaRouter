using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.ContextSizing;

public class Stream1ContextAndEvictionRegressionTests
{
    private static readonly RoutingTarget Local = RoutingTarget.Local;
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static DynamicContextOptions DynamicDefaults() => new()
    {
        Enabled = true,
        AutoShrinkCooldownTurns = 3,
        AutoShrinkIdleTimeoutSeconds = 60
    };

    private static ContextSizingDecision Decision(
        ContextSizingMode mode,
        int injectedNumCtx,
        int baselineBucket,
        int effectiveCeiling) =>
        new(
            ProfileName: "test",
            InjectedNumCtx: injectedNumCtx,
            EffectiveCeiling: effectiveCeiling,
            ClientRequestedClamped: false,
            Mode: mode,
            BaselineBucket: baselineBucket);

    // ---- R14a: RetainedExpanded clamps ActiveBucket when EffectiveCeiling lowered ----

    [Fact]
    public void R14_Decide_RetainedExpanded_ClampsToLoweredEffectiveCeiling()
    {
        var sut = new ContextAutoShrinkManager();
        var dynamic = DynamicDefaults();

        // Expand to 262_144 while ceiling is 262_144.
        var expanded = sut.Decide(
            Local,
            "qwen3:30b-a3b",
            Decision(ContextSizingMode.Expanded, injectedNumCtx: 262_144, baselineBucket: 65_536, effectiveCeiling: 262_144),
            dynamic,
            estimatedTokens: 200_000,
            nowUtc: T0);
        Assert.Equal(LeaseBucketState.FreshExpand, expanded.State);
        Assert.Equal(262_144, expanded.InjectedNumCtx);

        // Next turn: EffectiveCeiling lowered (e.g. recommendation clamp) to 131_072.
        // Still within cooldown (not shrunk to baseline), so RetainedExpanded must clamp to 131_072.
        var retained = sut.Decide(
            Local,
            "qwen3:30b-a3b",
            Decision(ContextSizingMode.Baseline, injectedNumCtx: 65_536, baselineBucket: 65_536, effectiveCeiling: 131_072),
            dynamic,
            estimatedTokens: 40_000,
            nowUtc: T0.AddSeconds(5));

        Assert.Equal(LeaseBucketState.RetainedExpanded, retained.State);
        Assert.Equal(131_072, retained.InjectedNumCtx);
    }

    // ---- R14b: Tag-isolated lease slots ----

    [Fact]
    public void R14_Decide_ExpandingOneTag_DoesNotContaminateDifferentTag()
    {
        var sut = new ContextAutoShrinkManager();
        var dynamic = DynamicDefaults();

        var smallExpand = sut.Decide(
            Local,
            "qwen3:30b-a3b",
            Decision(ContextSizingMode.Expanded, injectedNumCtx: 262_144, baselineBucket: 65_536, effectiveCeiling: 262_144),
            dynamic,
            estimatedTokens: 200_000,
            nowUtc: T0);
        Assert.Equal(LeaseBucketState.FreshExpand, smallExpand.State);

        // Different tag on the same base model name must have its own independent baseline slot.
        var largeBaseline = sut.Decide(
            Local,
            "qwen3:235b-a22b",
            Decision(ContextSizingMode.Baseline, injectedNumCtx: 65_536, baselineBucket: 65_536, effectiveCeiling: 131_072),
            dynamic,
            estimatedTokens: 40_000,
            nowUtc: T0.AddSeconds(5));

        Assert.Equal(LeaseBucketState.Baseline, largeBaseline.State);
        Assert.Equal(65_536, largeBaseline.InjectedNumCtx);
    }

    // ---- R14c: TargetExecutionTracker eviction diff preserves distinct tags ----

    [Fact]
    public async Task R14_TargetExecutionTracker_EvictionDiff_DistinguishesTagsWithSameBaseName()
    {
        const string localUrl = "http://127.0.0.1:11435";
        var options = new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "Local", Url = localUrl, Enabled = true }]
        };

        var refreshCount = 0;
        var catalog = new Mock<IOllamaModelCatalogClient>();
        catalog.Setup(c => c.FetchArrayBoundedAsync(localUrl, "/api/ps", "models", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                refreshCount++;
                var arr = refreshCount == 1
                    ? new JsonArray
                    {
                        new JsonObject { ["name"] = "qwen3:30b-a3b", ["size_vram"] = 1000L },
                        new JsonObject { ["name"] = "qwen3:8b", ["size_vram"] = 500L }
                    }
                    : new JsonArray
                    {
                        // qwen3:30b-a3b evicted; qwen3:8b stays loaded.
                        new JsonObject { ["name"] = "qwen3:8b", ["size_vram"] = 500L }
                    };
                return (arr, true);
            });

        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddMinutes(-5));
        liveness.Setup(l => l.GetFleetTargets()).Returns([Local]);
        liveness.Setup(l => l.IsOnline(Local)).Returns(true);
        liveness.Setup(l => l.IsOnline(Local, It.IsAny<TimeSpan>())).Returns(true);
        liveness.Setup(l => l.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [Local] = new(Local, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, 1)
        });

        var shrinkManager = new Mock<IContextAutoShrinkManager>();
        var sut = new TargetExecutionTracker(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            liveness.Object,
            new Mock<ITargetAvailabilityService>().Object,
            catalog.Object,
            NullLogger<TargetExecutionTracker>.Instance,
            refreshTtl: TimeSpan.Zero,
            contextShrinkManager: shrinkManager.Object);

        await sut.RefreshAsync();
        await sut.RefreshAsync();

        var evicted = sut.GetEvictedModelNames(Local);
        Assert.Contains("qwen3:30b-a3b", evicted);
        shrinkManager.Verify(m => m.ResetModelLease(Local, "qwen3:30b-a3b"), Times.Once);
    }

    [Fact]
    public async Task R14_EvictionWithRealAutoShrinkManager_ResetsOnlyEvictedTagLease()
    {
        const string localUrl = "http://127.0.0.1:11435";
        var options = new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "Local", Url = localUrl, Enabled = true }]
        };

        var refreshCount = 0;
        var catalog = new Mock<IOllamaModelCatalogClient>();
        catalog.Setup(c => c.FetchArrayBoundedAsync(localUrl, "/api/ps", "models", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                refreshCount++;
                var arr = refreshCount == 1
                    ? new JsonArray
                    {
                        new JsonObject { ["name"] = "qwen3:30b-a3b", ["size_vram"] = 1000L },
                        new JsonObject { ["name"] = "qwen3:235b-a22b", ["size_vram"] = 2000L },
                        new JsonObject { ["name"] = "qwen3:latest", ["size_vram"] = 500L }
                    }
                    : new JsonArray
                    {
                        // qwen3:30b-a3b evicted; qwen3:235b-a22b and qwen3:latest stay loaded.
                        new JsonObject { ["name"] = "qwen3:235b-a22b", ["size_vram"] = 2000L },
                        new JsonObject { ["name"] = "qwen3:latest", ["size_vram"] = 500L }
                    };
                return (arr, true);
            });

        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddMinutes(-5));
        liveness.Setup(l => l.GetFleetTargets()).Returns([Local]);
        liveness.Setup(l => l.IsOnline(Local)).Returns(true);
        liveness.Setup(l => l.IsOnline(Local, It.IsAny<TimeSpan>())).Returns(true);
        liveness.Setup(l => l.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [Local] = new(Local, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, 1)
        });

        var shrinkManager = new ContextAutoShrinkManager();
        var dynamic = DynamicDefaults();
        var expandDecision = Decision(ContextSizingMode.Expanded, injectedNumCtx: 262_144, baselineBucket: 65_536, effectiveCeiling: 262_144);
        var baselineDecision = Decision(ContextSizingMode.Baseline, injectedNumCtx: 65_536, baselineBucket: 65_536, effectiveCeiling: 262_144);

        shrinkManager.Decide(Local, "qwen3:30b-a3b", expandDecision, dynamic, estimatedTokens: 200_000, nowUtc: T0);
        shrinkManager.Decide(Local, "qwen3:235b-a22b", expandDecision, dynamic, estimatedTokens: 200_000, nowUtc: T0);
        shrinkManager.Decide(Local, "qwen3", expandDecision, dynamic, estimatedTokens: 200_000, nowUtc: T0);

        var sut = new TargetExecutionTracker(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            liveness.Object,
            new Mock<ITargetAvailabilityService>().Object,
            catalog.Object,
            NullLogger<TargetExecutionTracker>.Instance,
            refreshTtl: TimeSpan.Zero,
            contextShrinkManager: shrinkManager);

        await sut.RefreshAsync();
        await sut.RefreshAsync();

        var evictedTag = shrinkManager.Decide(Local, "qwen3:30b-a3b", baselineDecision, dynamic, estimatedTokens: 40_000, nowUtc: T0.AddSeconds(5));
        var otherTag = shrinkManager.Decide(Local, "qwen3:235b-a22b", baselineDecision, dynamic, estimatedTokens: 40_000, nowUtc: T0.AddSeconds(5));
        var untagged = shrinkManager.Decide(Local, "qwen3", baselineDecision, dynamic, estimatedTokens: 40_000, nowUtc: T0.AddSeconds(5));

        Assert.Equal(LeaseBucketState.Baseline, evictedTag.State);
        Assert.Equal(LeaseBucketState.RetainedExpanded, otherTag.State);
        Assert.Equal(LeaseBucketState.RetainedExpanded, untagged.State);
    }
}
