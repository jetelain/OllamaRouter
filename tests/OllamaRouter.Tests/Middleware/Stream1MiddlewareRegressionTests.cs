using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Middleware;
using OllamaRouter.Options;
using OllamaRouter.ReverseProxy;
using OllamaRouter.Services;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;
using Yarp.ReverseProxy.Forwarder;

namespace OllamaRouter.Tests.Middleware;

public class Stream1MiddlewareRegressionTests
{
    private const string LocalUrl = "http://127.0.0.1:11435";
    private const string RemoteUrl = "http://192.168.1.25:11434";
    private const string ChatBody = """{"model":"llama3","messages":[{"role":"user","content":"hello"}]}""";

    private static DefaultHttpContext BuildContext(string method, string path, string? body = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Request.Body = new MemoryStream(bytes);
            ctx.Request.ContentLength = bytes.Length;
            ctx.Request.ContentType = "application/json";
        }
        return ctx;
    }

    private static (Mock<ITargetAvailabilityService> Availability, Mock<ITargetLivenessService> Liveness) OnlineMocks(
        params RoutingTarget[] fleet)
    {
        var targets = fleet.Length > 0 ? fleet : [RoutingTarget.Local, RoutingTarget.Remote];
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);

        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddMinutes(-5));
        liveness.Setup(l => l.GetFleetTargets()).Returns(targets);
        liveness.Setup(l => l.IsOnline(It.IsAny<RoutingTarget>())).Returns(true);
        liveness.Setup(l => l.IsOnline(It.IsAny<RoutingTarget>(), It.IsAny<TimeSpan>())).Returns(true);
        liveness.Setup(l => l.EnsureKnownAsync(It.IsAny<RoutingTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TargetLivenessState.Online);
        liveness.Setup(l => l.GetEntries()).Returns(targets.ToDictionary(
            t => t,
            t => new TargetLivenessEntry(t, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, 1)));

        return (availability, liveness);
    }

    private static Mock<ITokenEstimator> Estimator(int tokens = 100)
    {
        var est = new Mock<ITokenEstimator>();
        est.Setup(e => e.EstimateTokens(It.IsAny<IReadOnlyList<string>>())).Returns(tokens);
        return est;
    }

    private static OllamaRouterOptions TwoTargetOptions(bool cloudEnabled = false, string? defaultCloudModel = null) => new()
    {
        Targets =
        [
            new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true },
            new OllamaTargetOptions { Name = "Remote", Url = RemoteUrl, Enabled = true }
        ],
        CloudOverflow = new CloudOverflowOptions { Enabled = cloudEnabled, DefaultModel = defaultCloudModel }
    };

    private static OllamaRouterOptions SingleTargetOptions() => new()
    {
        Targets =
        [
            new OllamaTargetOptions { Name = "Local", Url = LocalUrl, Enabled = true }
        ],
        CloudOverflow = new CloudOverflowOptions { Enabled = false }
    };

    private static OllamaRoutingMiddleware BuildMiddleware(
        OllamaRouterOptions options,
        Mock<IRoutingDecisionService> decision,
        Mock<ITargetAvailabilityService> availability,
        Mock<ITargetLivenessService> liveness,
        Mock<IHttpForwarder>? forwarder = null,
        ITargetFailureStreakService? streakTracker = null,
        ITargetExecutionTracker? executionTracker = null,
        IActivityMonitorService? activityMonitor = null,
        IModelCatalogCacheService? catalogCache = null,
        IContextAutoShrinkManager? contextShrinkManager = null,
        ISessionAffinityService? sessionAffinity = null,
        RequestDelegate? next = null)
    {
        forwarder ??= new Mock<IHttpForwarder>();
        if (forwarder.Invocations.Count == 0 && forwarder.Setups.Count == 0)
        {
            forwarder.Setup(f => f.SendAsync(
                    It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                    It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
                .Returns((HttpContext ctx, string _, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
                {
                    ctx.Response.StatusCode = 200;
                    return new ValueTask<ForwarderError>(ForwarderError.None);
                });
        }

        catalogCache ??= new Mock<IModelCatalogCacheService>().Object;
        var capEngine = new ModelCapabilityEngine(
            new Mock<IOllamaModelCatalogClient>().Object,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<ModelCapabilityEngine>.Instance);

        return new OllamaRoutingMiddleware(
            next ?? (_ => Task.CompletedTask),
            Estimator().Object,
            decision.Object,
            catalogCache,
            activityMonitor ?? new Mock<IActivityMonitorService>().Object,
            new Mock<IActivityStatisticsService>().Object,
            new Mock<IInferenceRequestRecorder>().Object,
            availability.Object,
            liveness.Object,
            capEngine,
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            NullLogger<OllamaRoutingMiddleware>.Instance,
            forwarder.Object,
            streakTracker ?? new TargetFailureStreakService(),
            executionTracker ?? new Mock<ITargetExecutionTracker>().Object,
            contextShrinkManager: contextShrinkManager,
            sessionAffinity: sessionAffinity);
    }

    // ---- R2: Open-circuit primary / pinned targets skipped in DispatchLoopAsync ----

    [Fact]
    public async Task R2_SingleNodeFleet_OpenCircuitPrimary_IsStillAttemptedInsteadOf503()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local);
        var options = SingleTargetOptions();
        options.MaxConsecutiveFailures = 3;
        options.FailureStreakCooldownSeconds = 60;

        var clock = new ManualTimeProvider();
        var streak = new TargetFailureStreakService(clock);
        for (var i = 0; i < 4; i++)
        {
            streak.RecordFailure(RoutingTarget.Local);
        }
        // Cooldown NOT elapsed -> circuit is Open.

        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Local));

        var sentUrls = new List<string>();
        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns(async (HttpContext ctx, string url, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                sentUrls.Add(url);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"done":true,"prompt_eval_count":5,"eval_count":2}""");
                return ForwarderError.None;
            });

        var sut = BuildMiddleware(options, decision, availability, liveness, forwarder, streak);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);

        await sut.InvokeAsync(ctx);

        Assert.Equal([LocalUrl], sentUrls);
        Assert.Equal(200, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task R2_PinnedTarget_OpenCircuit_IsStillAttemptedInsteadOf503()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var options = TwoTargetOptions();
        options.MaxConsecutiveFailures = 3;
        options.FailureStreakCooldownSeconds = 60;

        var clock = new ManualTimeProvider();
        var streak = new TargetFailureStreakService(clock);
        for (var i = 0; i < 4; i++)
        {
            streak.RecordFailure(RoutingTarget.Local);
        }
        // Cooldown NOT elapsed -> circuit is Open.

        var sentUrls = new List<string>();
        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns(async (HttpContext ctx, string url, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                sentUrls.Add(url);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"done":true,"prompt_eval_count":5,"eval_count":2}""");
                return ForwarderError.None;
            });

        var catalog = new Mock<IModelCatalogCacheService>();
        catalog.Setup(c => c.ModelExistsAsync(LocalUrl, "llama3", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var sut = BuildMiddleware(options, new Mock<IRoutingDecisionService>(), availability, liveness, forwarder, streak, catalogCache: catalog.Object);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);
        ctx.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "Local";

        await sut.InvokeAsync(ctx);

        Assert.Contains(LocalUrl, sentUrls);
        Assert.Equal(200, ctx.Response.StatusCode);
    }

    // ---- R3: 4 KB ResponseCapturingStream ring buffer truncation ----

    [Fact]
    public async Task R3_StreamingGenerate_FinalLineOver4KbWithContextArray_RecordsSuccessAndActualTokens()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local);
        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Local));

        // Large context array (>4 KB) placed between "done":true and the token counts.
        var contextIds = string.Join(",", Enumerable.Range(1000, 1200));
        var finalNdjsonLine = $$"""{"model":"llama3","response":"","done":true,"context":[{{contextIds}}],"prompt_eval_count":123,"eval_count":45}""" + "\n";

        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns(async (HttpContext ctx, string _, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/x-ndjson";
                await ctx.Response.WriteAsync("""{"model":"llama3","response":"hi","done":false}""" + "\n");
                await ctx.Response.WriteAsync(finalNdjsonLine);
                return ForwarderError.None;
            });

        ActivityLogEntry? recorded = null;
        var monitor = new Mock<IActivityMonitorService>();
        monitor.Setup(m => m.StartRequest(It.IsAny<RoutingTarget>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Guid.NewGuid());
        monitor.Setup(m => m.CompleteRequest(It.IsAny<Guid>(), It.IsAny<ActivityLogEntry>()))
            .Callback<Guid, ActivityLogEntry>((_, entry) => recorded = entry);

        var sut = BuildMiddleware(SingleTargetOptions(), decision, availability, liveness, forwarder, activityMonitor: monitor.Object);
        var ctx = BuildContext(HttpMethods.Post, "/api/generate", """{"model":"llama3","prompt":"hello"}""");

        await sut.InvokeAsync(ctx);

        Assert.NotNull(recorded);
        Assert.True(recorded!.Success);
        Assert.Equal(200, recorded.StatusCode);
        Assert.Equal(123, recorded.ActualPromptTokens);
        Assert.Equal(45, recorded.ActualResponseTokens);
    }

    [Fact]
    public async Task R3_NonStreamingChat_ResponseOver4Kb_ExtractsActualTokens()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local);
        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Local));

        var longContent = new string('x', 5000);
        var responseJson = $$"""{"model":"llama3","message":{"role":"assistant","content":"{{longContent}}"},"done":true,"prompt_eval_count":88,"eval_count":99}""";

        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns(async (HttpContext ctx, string _, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(responseJson);
                return ForwarderError.None;
            });

        ActivityLogEntry? recorded = null;
        var monitor = new Mock<IActivityMonitorService>();
        monitor.Setup(m => m.StartRequest(It.IsAny<RoutingTarget>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Guid.NewGuid());
        monitor.Setup(m => m.CompleteRequest(It.IsAny<Guid>(), It.IsAny<ActivityLogEntry>()))
            .Callback<Guid, ActivityLogEntry>((_, entry) => recorded = entry);

        var sut = BuildMiddleware(SingleTargetOptions(), decision, availability, liveness, forwarder, activityMonitor: monitor.Object);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);

        await sut.InvokeAsync(ctx);

        Assert.NotNull(recorded);
        Assert.Equal(88, recorded!.ActualPromptTokens);
        Assert.Equal(99, recorded.ActualResponseTokens);
    }

    // ---- R4 & R21: /api/embed, /v1/embeddings, ClassifyRequestProtocol ----

    [Theory]
    [InlineData("/api/embed", """{"model":"nomic-embed-text","input":"hello"}""")]
    [InlineData("/v1/embeddings", """{"model":"nomic-embed-text","input":"hello"}""")]
    public async Task R4_EmbedEndpoints_AreRoutedThroughCompletionPipeline(string path, string body)
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local);
        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Local));

        var nextCalled = false;
        var sut = BuildMiddleware(
            SingleTargetOptions(),
            decision,
            availability,
            liveness,
            next: _ => { nextCalled = true; return Task.CompletedTask; });
        var ctx = BuildContext(HttpMethods.Post, path, body);

        await sut.InvokeAsync(ctx);

        Assert.False(nextCalled);
        decision.Verify(d => d.DecideDetailedAsync(
            It.IsAny<int>(), "nomic-embed-text", It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("/api/embeddings/", "OllamaEmbeddings")]
    [InlineData("/API/EMBEDDINGS", "OllamaEmbeddings")]
    [InlineData("/api/generate/", "OllamaGenerate")]
    [InlineData("/API/GENERATE/", "OllamaGenerate")]
    public void R21_ClassifyRequestProtocol_NormalizesTrailingSlashAndMixedCase(
        string path,
        string expected)
    {
        Assert.Equal(expected, OllamaRoutingMiddleware.ClassifyRequestProtocol(path).ToString());
    }

    // ---- R6: RoutePinnedManagementRequestAsync with X-OllamaRouter-Target: Cloud ----

    [Theory]
    [InlineData("POST", "/api/pull")]
    [InlineData("DELETE", "/api/delete")]
    public async Task R6_PinnedManagement_CloudPin_FallsBackToFleetTarget(string method, string path)
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var sut = BuildMiddleware(TwoTargetOptions(cloudEnabled: true), new Mock<IRoutingDecisionService>(), availability, liveness);
        var ctx = BuildContext(method, path, """{"name":"llama3"}""");
        ctx.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "Cloud";

        await sut.InvokeAsync(ctx);

        var assignedTarget = ctx.Request.Headers[OllamaReverseProxyConfig.TargetHeader].ToString();
        Assert.NotEqual(RoutingTarget.Cloud.Value, assignedTarget);
        Assert.Equal("Local", assignedTarget);
    }

    // ---- R7: Exact X-OllamaRouter-Target: cloud bypasses CloudOverflow.Enabled = false ----

    [Fact]
    public async Task R7_ExactCloudPin_WhenCloudOverflowDisabled_FallsBackToDynamicRouting()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Remote));

        var sut = BuildMiddleware(
            TwoTargetOptions(cloudEnabled: false, defaultCloudModel: "cloud-llama3"),
            decision,
            availability,
            liveness);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);
        ctx.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "cloud";

        await sut.InvokeAsync(ctx);

        Assert.Equal("Remote", ctx.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader].ToString());
        decision.Verify(d => d.DecideDetailedAsync(
            It.IsAny<int>(), "llama3", It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ---- R8: Cloud relay failure bookkeeping targets physical relay node ----

    [Fact]
    public async Task R8_CloudRelay_UncommittedFailure_MarksPhysicalRelayNodeAndTriesNextRelay()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var options = TwoTargetOptions(cloudEnabled: true, defaultCloudModel: "cloud-llama3");
        options.MaxConsecutiveFailures = 3;
        options.FailureStreakCooldownSeconds = 60;
        options.CloudOverflow.PreferredRelayTarget = "Local";

        // Simulate Cloud previously tripped into HalfOpen so RecordFailure(Cloud) would block relay 2.
        var clock = new ManualTimeProvider();
        var streak = new TargetFailureStreakService(clock);
        for (var i = 0; i < 4; i++)
        {
            streak.RecordFailure(RoutingTarget.Cloud);
        }
        clock.Advance(TimeSpan.FromSeconds(61)); // Cloud is now HalfOpen.

        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Cloud));

        var sentUrls = new List<string>();
        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns((HttpContext ctx, string url, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                sentUrls.Add(url);
                if (url == LocalUrl)
                {
                    ctx.Features.Set<IForwarderErrorFeature>(new FakeForwarderErrorFeature(ForwarderError.Request));
                    return new ValueTask<ForwarderError>(ForwarderError.Request);
                }
                ctx.Response.StatusCode = 200;
                return new ValueTask<ForwarderError>(ForwarderError.None);
            });

        var sut = BuildMiddleware(options, decision, availability, liveness, forwarder, streak);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);

        await sut.InvokeAsync(ctx);

        // Should try Local relay (fails uncommitted), mark Local (NOT Cloud), and continue to Remote relay.
        Assert.Equal([LocalUrl, RemoteUrl], sentUrls);
        Assert.Equal(200, ctx.Response.StatusCode);
        liveness.Verify(l => l.MarkHardFailureAsync(RoutingTarget.Local), Times.Once);
        liveness.Verify(l => l.MarkHardFailureAsync(RoutingTarget.Cloud), Times.Never);
    }

    // ---- R10: Live in-flight counter swap during failover ----

    [Fact]
    public async Task R10_DispatchLoop_DuringSecondaryFailoverAttempt_SwapsInFlightCounter()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var options = TwoTargetOptions();
        var tracker = new TargetExecutionTracker(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            liveness.Object,
            availability.Object,
            new Mock<IOllamaModelCatalogClient>().Object,
            NullLogger<TargetExecutionTracker>.Instance);

        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Local));

        int? localInFlightDuringRemote = null;
        int? remoteInFlightDuringRemote = null;

        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns((HttpContext ctx, string url, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                if (url == LocalUrl)
                {
                    ctx.Features.Set<IForwarderErrorFeature>(new FakeForwarderErrorFeature(ForwarderError.Request));
                    return new ValueTask<ForwarderError>(ForwarderError.Request);
                }

                localInFlightDuringRemote = tracker.GetState(RoutingTarget.Local)?.InFlightRequests;
                remoteInFlightDuringRemote = tracker.GetState(RoutingTarget.Remote)?.InFlightRequests;
                ctx.Response.StatusCode = 200;
                return new ValueTask<ForwarderError>(ForwarderError.None);
            });

        var sut = BuildMiddleware(options, decision, availability, liveness, forwarder, executionTracker: tracker);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);

        await sut.InvokeAsync(ctx);

        Assert.Equal(0, localInFlightDuringRemote);
        Assert.Equal(1, remoteInFlightDuringRemote);
    }

    // ---- R12: GetDefaultHeaderValue() ignores target liveness ----

    [Fact]
    public async Task R12_NonCompletionRequest_LocalOfflineRemoteOnline_SetsRemoteHeader()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        liveness.Setup(l => l.IsOnline(RoutingTarget.Local)).Returns(false);
        liveness.Setup(l => l.IsOnline(RoutingTarget.Local, It.IsAny<TimeSpan>())).Returns(false);
        liveness.Setup(l => l.GetEntries()).Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
        {
            [RoutingTarget.Local] = new(RoutingTarget.Local, TargetLivenessState.Offline, "down", DateTimeOffset.UtcNow, null),
            [RoutingTarget.Remote] = new(RoutingTarget.Remote, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, 1)
        });

        var sut = BuildMiddleware(TwoTargetOptions(), new Mock<IRoutingDecisionService>(), availability, liveness);
        var ctx = BuildContext(HttpMethods.Get, "/api/version");

        await sut.InvokeAsync(ctx);

        Assert.Equal("Remote", ctx.Request.Headers[OllamaReverseProxyConfig.TargetHeader].ToString());
    }

    // ---- R17: IsPinnedManagementRequest omits push / blobs / POST delete ----

    [Theory]
    [InlineData("POST", "/api/push")]
    [InlineData("POST", "/api/blobs/sha256:abc")]
    [InlineData("HEAD", "/api/blobs/sha256:abc")]
    [InlineData("POST", "/api/delete")]
    public async Task R17_PinnedManagementRequest_HonorsRemotePin(string method, string path)
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var sut = BuildMiddleware(TwoTargetOptions(), new Mock<IRoutingDecisionService>(), availability, liveness);
        var ctx = BuildContext(method, path, method == "HEAD" ? null : """{"name":"llama3"}""");
        ctx.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "Remote";

        await sut.InvokeAsync(ctx);

        Assert.Equal("Remote", ctx.Request.Headers[OllamaReverseProxyConfig.TargetHeader].ToString());
    }

    [Fact]
    public async Task R8_CloudRelay_MidStreamFailure_RecordsStreakAgainstRelayNodeNotCloud()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var options = TwoTargetOptions(cloudEnabled: true, defaultCloudModel: "qwen3:cloud");
        options.CloudOverflow.PreferredRelayTarget = "Local";

        var streak = new TargetFailureStreakService();
        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Cloud));

        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns(async (HttpContext ctx, string _, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/x-ndjson";
                await ctx.Response.WriteAsync("""{"model":"qwen3:cloud","response":"part","done":false}""" + "\n");
                ctx.Features.Set<IForwarderErrorFeature>(new FakeForwarderErrorFeature(ForwarderError.ResponseBodyDestination));
                return ForwarderError.ResponseBodyDestination;
            });

        var sut = BuildMiddleware(options, decision, availability, liveness, forwarder, streak);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);

        await sut.InvokeAsync(ctx);

        Assert.Equal(1, streak.GetStreak(RoutingTarget.Local));
        Assert.Equal(0, streak.GetStreak(RoutingTarget.Cloud));
    }

    [Fact]
    public async Task R2_CloudRelay_SecondaryRelayWithOpenCircuit_IsSkippedByTrialGate()
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local, RoutingTarget.Remote);
        var options = TwoTargetOptions(cloudEnabled: true, defaultCloudModel: "qwen3:cloud");
        options.MaxConsecutiveFailures = 3;
        options.FailureStreakCooldownSeconds = 60;
        options.CloudOverflow.PreferredRelayTarget = "Local";

        var clock = new ManualTimeProvider();
        var streak = new TargetFailureStreakService(clock);
        for (var i = 0; i < 4; i++)
        {
            streak.RecordFailure(RoutingTarget.Remote);
        }
        // Remote circuit is Open (cooldown NOT elapsed).

        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Cloud));

        var sentUrls = new List<string>();
        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns((HttpContext ctx, string url, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                sentUrls.Add(url);
                ctx.Features.Set<IForwarderErrorFeature>(new FakeForwarderErrorFeature(ForwarderError.Request));
                return new ValueTask<ForwarderError>(ForwarderError.Request);
            });

        var sut = BuildMiddleware(options, decision, availability, liveness, forwarder, streak);
        var ctx = BuildContext(HttpMethods.Post, "/api/chat", ChatBody);

        await sut.InvokeAsync(ctx);

        // Local (primary relay) is attempted; Remote (secondary relay, Open circuit) must be skipped.
        Assert.Equal([LocalUrl], sentUrls);
        Assert.Equal(503, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("""...],"response":"\"eval_count\": 99","done":false}""")]
    [InlineData("""...],"eval_count":12abc,"done":false}""")]
    [InlineData("""...],"eval_count":12.34,"done":false}""")]
    public async Task R3_TruncatedNdjsonTail_RejectsEscapedOrMalformedCountsAndDoneFalse(string truncatedTail)
    {
        var (availability, liveness) = OnlineMocks(RoutingTarget.Local);
        var decision = new Mock<IRoutingDecisionService>();
        decision.Setup(d => d.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(RoutingTarget.Local));

        var forwarder = new Mock<IHttpForwarder>();
        forwarder.Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns(async (HttpContext ctx, string _, HttpMessageInvoker _, ForwarderRequestConfig _, HttpTransformer _, CancellationToken _) =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/x-ndjson";
                await ctx.Response.WriteAsync(truncatedTail + "\n");
                return ForwarderError.None;
            });

        ActivityLogEntry? recorded = null;
        var monitor = new Mock<IActivityMonitorService>();
        monitor.Setup(m => m.StartRequest(It.IsAny<RoutingTarget>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Guid.NewGuid());
        monitor.Setup(m => m.CompleteRequest(It.IsAny<Guid>(), It.IsAny<ActivityLogEntry>()))
            .Callback<Guid, ActivityLogEntry>((_, entry) => recorded = entry);

        var sut = BuildMiddleware(SingleTargetOptions(), decision, availability, liveness, forwarder, activityMonitor: monitor.Object);
        var ctx = BuildContext(HttpMethods.Post, "/api/generate", """{"model":"llama3","prompt":"hi"}""");

        await sut.InvokeAsync(ctx);

        Assert.NotNull(recorded);
        Assert.False(recorded!.Success);
        Assert.Null(recorded.ActualResponseTokens);
    }

    private sealed class FakeForwarderErrorFeature(ForwarderError error, Exception? exception = null) : IForwarderErrorFeature
    {
        public ForwarderError Error => error;
        public Exception? Exception => exception;
    }
}
