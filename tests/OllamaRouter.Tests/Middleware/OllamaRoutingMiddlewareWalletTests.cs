using System.IO.Pipelines;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Middleware;
using OllamaRouter.Options;
using OllamaRouter.ReverseProxy;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Wallets;
using OllamaRouter.Tests.TestHelpers;
using Yarp.ReverseProxy.Forwarder;

namespace OllamaRouter.Tests.Middleware;

/// <summary>
/// Task #199: the per-agent Virtual Wallet cloud-budget gate inside the completion routing
/// pipeline. Covers the wire contract pinned by the architecture review:
/// <list type="bullet">
/// <item>unlimited agents (no policy, no <c>"*"</c> wildcard) skip the gate entirely — no
/// headers, no reservation, no <c>429</c>;</item>
/// <item>the pre-flight estimate derives from the buffered body (~chars / 4) plus the live
/// <c>Wallets:EstimatedOutputTokens</c>, with the header/process/<c>_unattributed</c> identity
/// resolution;</item>
/// <item><c>Warn</c> telemetry (status/remaining/warning headers) with an always-accepted
/// reservation; <c>BlockCloud</c> graceful Local/Remote fallback (scoped decision, suppressed
/// relay tail) and its dead-end <c>429</c>s; <c>StrictBlock</c> refuse-instead-of-degrade
/// <c>429</c>s;</item>
/// <item>the in-flight <see cref="WalletReservationLease"/> lifecycle: acquired for paid-cloud
/// dispatches, held during dispatch, disposed immediately AFTER <c>agentStatistics?.Add</c>
/// (success, upstream failure and client abort alike — failures are never billed).</item>
/// </list>
/// The harness mirrors <c>OllamaRoutingMiddlewareTests.CreateSut</c> (private there — not
/// reusable) with the trailing <see cref="IAgentWalletService"/> argument, an in-test wallet
/// fake (recording every call; real idempotent leases via the internal constructor exposed by
/// <c>InternalsVisibleTo</c>) and a recording agent-statistics fake (captures the lease state
/// AT statistics-record time to pin the dispose-after-Add order).
/// </summary>
public class OllamaRoutingMiddlewareWalletTests
{
    private const string DoneBody = """{ "model": "llama3", "done": true }""";
    private const string RequestBody = """{ "model": "llama3", "prompt": "Bonjour" }""";

    // The CloudOverflow.DefaultModel that makes Cloud Overflow VIABLE for the request model
    // (availability = targets.json Cloud toggle AND CloudOverflow.Enabled AND a resolvable
    // cloud model — the permissive availability mock covers the first, Enabled defaults true).
    private const string CloudModel = "cloudllama";

    private static HttpContext BuildContext(string path, string body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadResponseBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    // ---- SUT builder (mirrors OllamaRoutingMiddlewareTests.CreateSut + the wallet seam) ----

    private static OllamaRoutingMiddleware CreateSut(
        RequestDelegate next,
        ITokenEstimator tokenEstimator,
        IRoutingDecisionService routingDecisionService,
        Mock<ITargetAvailabilityService>? targetAvailability = null,
        Mock<ITargetLivenessService>? targetLiveness = null,
        ModelCapabilityEngine? capabilityEngine = null,
        IHttpForwarder? forwarder = null,
        ITargetFailureStreakService? streakTracker = null,
        ILocalClientIdentityResolver? localClientIdentity = null,
        IAgentStatisticsService? agentStatistics = null,
        IAgentWalletService? agentWallet = null,
        OllamaRouterOptions? options = null) =>
        new OllamaRoutingMiddleware(
            next,
            tokenEstimator,
            routingDecisionService,
            new Mock<IModelCatalogCacheService>().Object,
            new Mock<IActivityMonitorService>().Object,
            new Mock<IActivityStatisticsService>().Object,
            new Mock<IInferenceRequestRecorder>().Object,
            (targetAvailability ?? PermissiveTargetAvailability()).Object,
            (targetLiveness ?? PermissiveTargetLiveness()).Object,
            capabilityEngine ?? DefaultCapabilityEngine(),
            new TestOptionsMonitor<OllamaRouterOptions>(options ?? DefaultOptions()),
            NullLogger<OllamaRoutingMiddleware>.Instance,
            (forwarder ?? TransparentForwarder(next).Object),
            streakTracker ?? new TargetFailureStreakService(),
            new Mock<ITargetExecutionTracker>().Object,
            contextShrinkManager: null,
            sessionAffinity: null,
            tokenMetricsRecorder: null,
            localClientIdentity: localClientIdentity,
            agentStatistics: agentStatistics,
            agentWallet: agentWallet);

    private static async Task SuccessNext(HttpContext context)
    {
        context.Response.StatusCode = 200;
        await context.Response.WriteAsync(DoneBody);
    }

    private static OllamaRouterOptions DefaultOptions() => new()
    {
        Targets =
        [
            new OllamaTargetOptions { Name = "Local", Url = "http://localhost:11435", MaxParallel = 1, Enabled = true },
            new OllamaTargetOptions { Name = "Remote", Url = "http://remote:11434", MaxParallel = 1, Enabled = true },
        ],
    };

    // The same fleet with Cloud Overflow made VIABLE (a resolvable cloud model) — the
    // precondition of every "Cloud was stripped solely by the wallet budget" dead-end rule.
    private static OllamaRouterOptions CloudAvailableOptions()
    {
        var options = DefaultOptions();
        options.CloudOverflow.DefaultModel = CloudModel;
        return options;
    }

    private static ModelCapabilityEngine DefaultCapabilityEngine() => new(
        new Mock<IOllamaModelCatalogClient>().Object,
        new MemoryCache(new MemoryCacheOptions()),
        NullLogger<ModelCapabilityEngine>.Instance);

    // Permissive defaults: everything is Online, the startup grace window has elapsed and
    // every target is administratively enabled — normal routing, never an accidental 503.
    private static Mock<ITargetAvailabilityService> PermissiveTargetAvailability()
    {
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(t => t.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);
        return availability;
    }

    private static Mock<ITargetLivenessService> PermissiveTargetLiveness()
    {
        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(t => t.EnsureKnownAsync(It.IsAny<RoutingTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TargetLivenessState.Online);
        liveness.Setup(t => t.IsOnline(It.IsAny<RoutingTarget>())).Returns(true);
        liveness.SetupGet(t => t.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow);
        liveness.Setup(t => t.GetFleetTargets())
            .Returns(new[] { RoutingTarget.Local, RoutingTarget.Remote });
        liveness.Setup(t => t.GetEntries())
            .Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
            {
                [RoutingTarget.Local] = new TargetLivenessEntry(RoutingTarget.Local, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, null),
                [RoutingTarget.Remote] = new TargetLivenessEntry(RoutingTarget.Remote, TargetLivenessState.Online, null, DateTimeOffset.UtcNow, null),
            });
        liveness.Setup(t => t.GetSnapshot()).Returns(new TargetLivenessSnapshot(new List<TargetLivenessEntry>()));
        return liveness;
    }

    // The all-offline fleet (the all-offline-gate handoff tests): every target definitively
    // Offline OUTSIDE the startup grace window.
    private static Mock<ITargetLivenessService> AllOfflineTargetLiveness()
    {
        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(t => t.EnsureKnownAsync(It.IsAny<RoutingTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TargetLivenessState.Offline);
        liveness.Setup(t => t.IsOnline(It.IsAny<RoutingTarget>())).Returns(false);
        liveness.SetupGet(t => t.ServiceStartTimeUtc).Returns(DateTimeOffset.UtcNow.AddHours(-1));
        liveness.Setup(t => t.GetFleetTargets())
            .Returns(new[] { RoutingTarget.Local, RoutingTarget.Remote });
        liveness.Setup(t => t.GetEntries())
            .Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>
            {
                [RoutingTarget.Local] = new TargetLivenessEntry(RoutingTarget.Local, TargetLivenessState.Offline, null, DateTimeOffset.UtcNow, null),
                [RoutingTarget.Remote] = new TargetLivenessEntry(RoutingTarget.Remote, TargetLivenessState.Offline, null, DateTimeOffset.UtcNow, null),
            });
        liveness.Setup(t => t.GetSnapshot()).Returns(new TargetLivenessSnapshot(new List<TargetLivenessEntry>()));
        return liveness;
    }

    // ---- Forwarder helpers -------------------------------------------------------------

    // A transparent proxy whose SendAsync invokes the test's `next` delegate (the historical
    // YARP-via-`next` behavior) — the success-path default.
    private static Mock<IHttpForwarder> TransparentForwarder(RequestDelegate next)
    {
        var forwarder = new Mock<IHttpForwarder>();
        forwarder
            .Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Callback<HttpContext, string, HttpMessageInvoker, ForwarderRequestConfig, HttpTransformer, CancellationToken>(
                (c, _, _, _, _, _) => next(c).GetAwaiter().GetResult())
            .Returns(new ValueTask<ForwarderError>(ForwarderError.None));
        return forwarder;
    }

    // The positional-script forwarder (mirrors OllamaRoutingMiddlewareTests.WireForwarder):
    // entry i handles attempt i (the last entry is reused beyond the list); a non-None error
    // is also published on context.Features. sentBodies (optional) captures the REQUEST body
    // of every attempt — the discriminator for "a cloud relay candidate was dispatched" (the
    // terminal Cloud step swaps in the cloud-rewritten body before forwarding).
    private static Mock<IHttpForwarder> WireForwarder(
        List<Func<HttpContext, string, ForwarderError>> script,
        List<string> sentUrls,
        List<string>? sentBodies = null)
    {
        var forwarder = new Mock<IHttpForwarder>();
        var idx = 0;
        forwarder
            .Setup(f => f.SendAsync(
                It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(), It.IsAny<HttpTransformer>(), It.IsAny<CancellationToken>()))
            .Returns<HttpContext, string, HttpMessageInvoker, ForwarderRequestConfig, HttpTransformer, CancellationToken>(
                (ctx, url, _, _, _, _) =>
                {
                    sentUrls.Add(url);
                    if (sentBodies is not null)
                    {
                        // leaveOpen: the request body stream is REWOUND and reused by the
                        // next failover attempt (and the terminal accounting) — the reader
                        // must never dispose it.
                        ctx.Request.Body.Position = 0;
                        using var reader = new StreamReader(
                            ctx.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                        sentBodies.Add(reader.ReadToEnd());
                    }

                    var i = idx < script.Count ? idx : script.Count - 1;
                    var result = script[i](ctx, url);
                    idx++;
                    if (result != ForwarderError.None)
                    {
                        ctx.Features.Set<IForwarderErrorFeature>(ErrorFeature(result));
                    }

                    return new ValueTask<ForwarderError>(result);
                });
        return forwarder;
    }

    private static IForwarderErrorFeature ErrorFeature(ForwarderError error)
    {
        var feature = new Mock<IForwarderErrorFeature>();
        feature.SetupGet(f => f.Error).Returns(error);
        return feature.Object;
    }

    private static ForwarderError Ok(HttpContext ctx, string url)
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.WriteAsync(DoneBody).GetAwaiter().GetResult();
        return ForwarderError.None;
    }

    private static ForwarderError Uncommitted(HttpContext ctx, string url) => ForwarderError.Request;

    // ---- Decision-service stubs ----------------------------------------------------------

    // The UNSCOPED detailed-decision overload (the wallet gate routes through it whenever
    // walletCloudExclusion is null — unlimited / Ok / Warn / StrictBlock).
    private static void StubUnscopedDecision(
        Mock<IRoutingDecisionService> decision,
        RoutingTarget target,
        List<bool>? unscopedCalls = null)
    {
        decision
            .Setup(r => r.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns<int, string, int?, string?, CancellationToken>(
                (tokens, model, numCtx, session, ct) =>
                {
                    unscopedCalls?.Add(true);
                    return Task.FromResult(new RoutingDecisionResult(target));
                });
    }

    // The SCOPED detailed-decision overload (BlockCloud's stripped decision scope), capturing
    // every allowedLocations set it receives.
    private static void StubScopedDecision(
        Mock<IRoutingDecisionService> decision,
        RoutingTarget target,
        List<IReadOnlySet<TargetLocation>?> scopedScopes)
    {
        decision
            .Setup(r => r.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlySet<TargetLocation>>(), It.IsAny<CancellationToken>()))
            .Returns<int, string, int?, string?, IReadOnlySet<TargetLocation>?, CancellationToken>(
                (tokens, model, numCtx, session, scope, ct) =>
                {
                    scopedScopes.Add(scope);
                    return Task.FromResult(new RoutingDecisionResult(target));
                });
    }

    private static void StubThrowingScopedDecision(Mock<IRoutingDecisionService> decision)
    {
        decision
            .Setup(r => r.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlySet<TargetLocation>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoAvailableTargetException("No enabled routing target is available."));
    }

    // ---- Assertions ----------------------------------------------------------------------

    // Asserts the pinned 429 wire contract: the structured body
    // {"error": "agent_budget_exceeded", "message": "...USD remaining...enforcement <name>..."}
    // and returns the message for further substring assertions.
    private static string AssertBudgetExceededBody(string body, string enforcement, string remaining = "0.0000")
    {
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("agent_budget_exceeded", doc.RootElement.GetProperty("error").GetString());
        var message = doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("USD remaining", message);
        Assert.Contains(remaining, message);
        Assert.Contains(enforcement, message);
        return message;
    }

    private static void AssertNoWalletHeaders(HttpContext context)
    {
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletStatusHeader));
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletRemainingHeader));
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletWarningHeader));
    }

    // A governed, fully exhausted WalletStatus for the 429 writer's GetStatus (BOTH caps
    // active — the message cap segments stay deterministic), parameterized by enforcement so
    // the fake's status and evaluation never disagree (the production service derives both
    // from the same policy source).
    private static WalletStatus GovernedStatus(WalletEnforcement enforcement) => new(
        "agent-1", Unlimited: false,
        new WalletPolicySnapshot(false, enforcement, 10.0, 1.0, 7),
        WalletEvaluationStatus.Blocked,
        CloudSpendUsd: 10.0, WindowSpendUsd: 1.0, InFlightUsd: 0.0,
        GlobalRemainingUsd: 0.0, WindowRemainingUsd: 0.0, RemainingUsd: 0.0,
        CreditAdjustmentUsd: 0.0, GlobalResetDate: null);

    // ---- Test doubles --------------------------------------------------------------------

    // Configurable wallet fake: records every call (estimate args, evaluate args, reserve
    // args + GetStatus ids), serves a configurable WalletEvaluation/WalletStatus and hands out
    // REAL idempotent WalletReservationLease instances (the internal constructor is visible to
    // the test assembly) with disposal-recording callbacks. Never throws.
    private sealed class FakeAgentWalletService : IAgentWalletService
    {
        public WalletEvaluation Evaluation { get; set; } = new(
            "agent-1", Unlimited: false, WalletEnforcement.Warn, WalletEvaluationStatus.Ok,
            EstimatedCostUsd: 0.0, RemainingUsd: null, GlobalRemainingUsd: null, WindowRemainingUsd: null);

        // The status served to the 429 writer (GetStatus): a governed, fully exhausted
        // BlockCloud policy with BOTH caps active — the message cap segments are deterministic.
        public WalletStatus Status { get; set; } = new(
            "agent-1", Unlimited: false,
            new WalletPolicySnapshot(false, WalletEnforcement.BlockCloud, 10.0, 1.0, 7),
            WalletEvaluationStatus.Blocked,
            CloudSpendUsd: 10.0, WindowSpendUsd: 1.0, InFlightUsd: 0.0,
            GlobalRemainingUsd: 0.0, WindowRemainingUsd: 0.0, RemainingUsd: 0.0,
            CreditAdjustmentUsd: 0.0, GlobalResetDate: null);

        public double EstimateCost { get; set; } = 0.5;

        // The TryReserveCloudBudget accept/reject toggle (false = the concurrent-drain race).
        public bool ReserveAccept { get; set; } = true;

        public List<(string? Target, string? Model, int Prompt, int Output)> EstimateCalls { get; } = [];
        public List<(string? AgentId, double Estimate)> EvaluateCalls { get; } = [];
        public List<(string? AgentId, double Estimate)> ReserveCalls { get; } = [];
        public List<string?> GetStatusCalls { get; } = [];

        public int LeaseDisposals { get; private set; }
        public int ActiveLeases { get; private set; }

        public double EstimateLlmCallCost(string? targetName, string? modelName, int estimatedPromptTokens, int estimatedOutputTokens)
        {
            EstimateCalls.Add((targetName, modelName, estimatedPromptTokens, estimatedOutputTokens));
            return EstimateCost;
        }

        public WalletEvaluation Evaluate(string? agentId, double estimatedCostUsd)
        {
            EvaluateCalls.Add((agentId, estimatedCostUsd));
            return Evaluation;
        }

        public WalletStatus GetStatus(string? agentId)
        {
            GetStatusCalls.Add(agentId);
            return Status;
        }

        public IReadOnlyList<WalletStatus> GetAllStatuses() => [Status];

        public bool HasWalletState(string agentId) => false;

        public void AdjustWallet(string agentId, double? adjustmentDeltaUsd, DateOnly? globalResetDate)
        {
        }

        public void ClearWallet(string agentId)
        {
        }

        public bool TryReserveCloudBudget(string? agentId, double estimatedCostUsd, out WalletReservationLease? lease)
        {
            ReserveCalls.Add((agentId, estimatedCostUsd));
            if (!ReserveAccept)
            {
                lease = null;
                return false;
            }

            ActiveLeases++;
            lease = new WalletReservationLease(
                AgentIdentity.KeyOf(agentId),
                estimatedCostUsd,
                _ =>
                {
                    LeaseDisposals++;
                    ActiveLeases--;
                });
            return true;
        }
    }

    // Records every statistics Add and — via the optional probe — captures the wallet lease
    // state AT statistics-record time (pins the spec's "dispose immediately AFTER Add" order).
    private sealed class RecordingAgentStatistics : IAgentStatisticsService
    {
        public List<ActivityLogEntry> Entries { get; } = [];

        public Func<(bool LeaseDisposed, int ActiveLeases)>? LeaseProbe { get; set; }

        public (bool LeaseDisposed, int ActiveLeases)? StateAtAdd { get; private set; }

        public void Add(ActivityLogEntry entry)
        {
            Entries.Add(entry);
            StateAtAdd = LeaseProbe?.Invoke();
        }

        public AgentStatisticsSnapshot GetSnapshot() => new([]);

        public AgentStatisticsDetail? TryGetAgent(string agentId) => null;

        public AgentUsageTotals? TryGetAgentTotals(string agentId, DateOnly from, DateOnly to) => null;

        public IReadOnlyList<AgentUsageTargetModels>? TryGetAgentWindowTargetModels(string agentId, DateOnly? from, DateOnly? to) => null;
    }

    // An HttpContext whose Response captures the registered OnStarting callbacks so a test can
    // fire them explicitly. DefaultHttpContext NEVER fires them (the production Kestrel stack
    // does when the response starts), which would leave the telemetry re-assert closure
    // (task #199 D7) unobservable. Everything except the Response delegates to an inner
    // DefaultHttpContext, so the middleware pipeline behaves identically.
    private sealed class OnStartingFiringHttpContext : HttpContext
    {
        private readonly DefaultHttpContext _inner = new();
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];
        private FiringHttpResponse? _response;

        /// <summary>Fires every registered OnStarting callback (the production "response starts" moment).</summary>
        public async Task FireOnStartingAsync()
        {
            foreach (var (callback, state) in _onStarting)
            {
                await callback(state);
            }
        }

        public override HttpRequest Request => _inner.Request;
        public override HttpResponse Response => _response ??= new FiringHttpResponse(_inner.Response, _onStarting);
        public override ConnectionInfo Connection => _inner.Connection;
        public override ClaimsPrincipal User { get => _inner.User; set => _inner.User = value; }
        public override string TraceIdentifier { get => _inner.TraceIdentifier; set => _inner.TraceIdentifier = value; }
        public override IFeatureCollection Features => _inner.Features;
        public override IDictionary<object, object?> Items { get => _inner.Items; set => _inner.Items = value; }
        public override WebSocketManager WebSockets => _inner.WebSockets;
        public override IServiceProvider RequestServices { get => _inner.RequestServices; set => _inner.RequestServices = value; }
        public override ISession Session { get => _inner.Session; set => _inner.Session = value; }
        public override CancellationToken RequestAborted { get => _inner.RequestAborted; set => _inner.RequestAborted = value; }
        public override void Abort() => _inner.Abort();
    }

    // The HttpResponse decorator of <see cref="OnStartingFiringHttpContext"/>: delegates every
    // member to the inner DefaultHttpResponse but records OnStarting registrations instead of
    // letting them die in the default store.
    private sealed class FiringHttpResponse : HttpResponse
    {
        private readonly HttpResponse _inner;
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting;

        public FiringHttpResponse(HttpResponse inner, List<(Func<object, Task> Callback, object State)> onStarting)
        {
            _inner = inner;
            _onStarting = onStarting;
        }

        public override Stream Body { get => _inner.Body; set => _inner.Body = value; }
        public override PipeWriter BodyWriter => _inner.BodyWriter;
        public override IHeaderDictionary Headers => _inner.Headers;
        public override int StatusCode { get => _inner.StatusCode; set => _inner.StatusCode = value; }
        public override long? ContentLength { get => _inner.ContentLength; set => _inner.ContentLength = value; }
        public override string? ContentType { get => _inner.ContentType; set => _inner.ContentType = value; }
        public override bool HasStarted => _inner.HasStarted;
        public override IResponseCookies Cookies => _inner.Cookies;
        public override HttpContext HttpContext => _inner.HttpContext;
        public override void Redirect(string location) => _inner.Redirect(location);
        public override void Redirect(string location, bool permanent) => _inner.Redirect(location, permanent);
        public override Task StartAsync(CancellationToken cancellationToken) => _inner.StartAsync(cancellationToken);
        public override Task CompleteAsync() => _inner.CompleteAsync();
        public override void OnStarting(Func<object, Task> callback, object state) => _onStarting.Add((callback, state));
        public override void OnCompleted(Func<object, Task> callback, object state) => _inner.OnCompleted(callback, state);
    }

    // ---- Tests: the unlimited skip + estimate derivation (AC1/AC2) -----------------------

    [Fact]
    public async Task UnlimitedAgent_SkipsGate_NoWalletHeaders_NoReservation()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", Unlimited: true, Enforcement: null, WalletEvaluationStatus.Ok,
                EstimatedCostUsd: 0.5, RemainingUsd: null, GlobalRemainingUsd: null, WindowRemainingUsd: null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet, agentStatistics: stats);

        await sut.InvokeAsync(context);

        // The request dispatches normally — the gate is observably skipped.
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("Local", context.Request.Headers[OllamaReverseProxyConfig.TargetHeader]);
        AssertNoWalletHeaders(context);
        Assert.Empty(wallet.ReserveCalls);
        Assert.Single(wallet.EstimateCalls); // the estimate is only the Evaluate input ...
        Assert.Single(wallet.EvaluateCalls); // ... a single trivial priced lookup.
        Assert.Single(sentUrls);
        Assert.Single(stats.Entries);
    }

    [Fact]
    public async Task GovernedAgent_EstimateDerivedFromBufferedBodyAndConfiguredOutputTokens()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-42";

        var wallet = new FakeAgentWalletService();
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var options = DefaultOptions();
        options.Wallets.EstimatedOutputTokens = 2048; // the LIVE read proves the option flows.

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: TransparentForwarder(SuccessNext).Object, agentWallet: wallet, options: options);

        await sut.InvokeAsync(context);

        // Target-agnostic (null targetName = conservative cloud rate), prompt = bodyChars / 4,
        // output = the configured Wallets:EstimatedOutputTokens.
        (string? Target, string? Model, int Prompt, int Output) expectedEstimate =
            (null, "llama3", RequestBody.Length / 4, 2048);
        Assert.Equal(expectedEstimate, wallet.EstimateCalls[0]);

        (string? AgentId, double Estimate) expectedEvaluate = ("agent-42", 0.5);
        Assert.Equal(expectedEvaluate, wallet.EvaluateCalls[0]);
    }

    [Fact]
    public async Task GovernedAgent_AgentIdentity_HeaderThenProcessFallbackThenUnattributed()
    {
        var wallet = new FakeAgentWalletService();
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var tokenEstimator = new Mock<ITokenEstimator>();

        // A: the explicit X-OllamaRouter-Agent-Id header value is passed through raw.
        var contextA = BuildContext("/api/chat", RequestBody);
        contextA.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-42";
        var sutA = CreateSut(SuccessNext, tokenEstimator.Object, decision.Object,
            forwarder: TransparentForwarder(SuccessNext).Object, agentWallet: wallet);
        await sutA.InvokeAsync(contextA);

        // B: no headers → the process:<Name> local fallback identity.
        var identity = new Mock<ILocalClientIdentityResolver>();
        identity.Setup(r => r.TryResolveClientIdentity(It.IsAny<IPAddress?>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns("process:Code");
        var contextB = BuildContext("/api/chat", RequestBody);
        var sutB = CreateSut(SuccessNext, tokenEstimator.Object, decision.Object,
            forwarder: TransparentForwarder(SuccessNext).Object, agentWallet: wallet, localClientIdentity: identity.Object);
        await sutB.InvokeAsync(contextB);

        // C: no headers + no resolver → the raw null identity (the wallet service itself
        // normalizes null/blank to the "_unattributed" row — the middleware passes raw).
        var contextC = BuildContext("/api/chat", RequestBody);
        var sutC = CreateSut(SuccessNext, tokenEstimator.Object, decision.Object,
            forwarder: TransparentForwarder(SuccessNext).Object, agentWallet: wallet);
        await sutC.InvokeAsync(contextC);

        Assert.Equal(3, wallet.EvaluateCalls.Count);
        Assert.Equal("agent-42", wallet.EvaluateCalls[0].AgentId);
        Assert.Equal("process:Code", wallet.EvaluateCalls[1].AgentId);
        Assert.Null(wallet.EvaluateCalls[2].AgentId);
    }

    // ---- Tests: Ok / Warn / no-caps telemetry (AC4 + the maintainer-confirmed sentinel) ---

    [Fact]
    public async Task OkAgent_EmitsOkAndRemaining_NoWarning_NoReservationForLocal()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Ok,
                0.5, 12.3456, 12.3456, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet);

        await sut.InvokeAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("ok", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("12.3456", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletWarningHeader));
        Assert.Empty(wallet.ReserveCalls); // Local target: no cloud reservation.
        Assert.Single(sentUrls);
    }

    [Fact]
    public async Task GovernedAgentWithoutCaps_RemainingHeaderCarriesUnlimitedSentinel()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            // A policy exists but configures NO caps: RemainingUsd == null, status always ok.
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Ok,
                0.5, null, null, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: TransparentForwarder(SuccessNext).Object, agentWallet: wallet);

        await sut.InvokeAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("ok", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        // Maintainer-confirmed 2026-12-16 (option A): the literal "unlimited" sentinel.
        Assert.Equal("unlimited", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
    }

    [Fact]
    public async Task WarnAgent_EmitsWarningHeaders_Proceeds_ReservesAndReleasesLease()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Warn,
                0.5, 0.25, 0.25, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud);
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // Warn NEVER blocks: the cloud dispatch proceeds with the full warning telemetry.
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("warn", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.2500", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        var warning = context.Response.Headers[OllamaReverseProxyConfig.WalletWarningHeader].ToString();
        Assert.Contains("USD remaining", warning);

        // The paid-cloud dispatch reserved the pre-flight estimate (Warn always accepts) and
        // the lease was released exactly once on success.
        (string? AgentId, double Estimate) expectedReserve = ("agent-1", 0.5);
        Assert.Equal(expectedReserve, wallet.ReserveCalls[0]);
        Assert.Equal(1, wallet.LeaseDisposals);
        Assert.Equal(0, wallet.ActiveLeases);
        Assert.Single(sentUrls);
    }

    // ---- Tests: BlockCloud graceful fallback (AC3) ---------------------------------------

    [Fact]
    public async Task BlockCloudAgent_GracefulFallback_ScopedDecisionWithoutCloud_ServesLocal()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        var scopedScopes = new List<IReadOnlySet<TargetLocation>?>();
        StubScopedDecision(decision, RoutingTarget.Local, scopedScopes);
        var unscopedCalls = new List<bool>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud, unscopedCalls);
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // Graceful degradation: the dynamic decision ran SCOPED (never unscoped) with a
        // non-Cloud location set and the request was served locally (200, not 429).
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Empty(unscopedCalls);
        Assert.Single(scopedScopes);
        var scope = scopedScopes[0];
        Assert.NotNull(scope);
        Assert.DoesNotContain(TargetLocation.Cloud, scope);
        Assert.Contains(TargetLocation.Local, scope);
        Assert.Contains(TargetLocation.Remote, scope);
        Assert.Equal("Local", context.Request.Headers[OllamaReverseProxyConfig.TargetHeader]);

        // Honest evaluation telemetry: the fallback response still reads "blocked" (the cloud
        // budget IS exhausted) with the remaining pair and NO warning header.
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletWarningHeader));
        Assert.Empty(wallet.ReserveCalls); // Local target: no cloud reservation.
        Assert.Single(sentUrls);
    }

    [Fact]
    public async Task BlockCloudAgent_CloudOnlyScopePin_Immediate429_NoDecisionNoDispatch()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        // "cloud,cloud" — the duplicate location keyword yields a {Cloud}-ONLY scope pin (a
        // single "cloud" token would be captured by TryParsePinnedTarget's exact-name
        // precedence instead, which the ExactCloudPin test covers).
        context.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "cloud,cloud";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        StubScopedDecision(decision, RoutingTarget.Local, new List<IReadOnlySet<TargetLocation>?>());
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions(), agentStatistics: stats);

        await sut.InvokeAsync(context);

        // The {cloud}-only pin intersects to the EMPTY set → the dead-end 429 fires BEFORE any
        // decision or dispatch, carrying the pinned header pair + structured body.
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        Assert.Empty(stats.Entries); // no activity/statistics entry for a 429.
        decision.Verify(r => r.DecideDetailedAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        decision.Verify(r => r.DecideDetailedAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlySet<TargetLocation>>(), It.IsAny<CancellationToken>()), Times.Never);

        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        var message = AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "BlockCloud");

        // The active-cap segments of the governing policy are appended (D9 contract).
        Assert.Contains("global limit 10.0000 USD", message);
        Assert.Contains("window limit 1.0000 USD over 7 days", message);
    }

    [Fact]
    public async Task BlockCloudAgent_MixedScopePin_IntersectionStripsCloud_DecisionSeesNonCloudScope()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        // "local,cloud" — a mixed location-scope pin (no exact target carries that name).
        context.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "local,cloud";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        var scopedScopes = new List<IReadOnlySet<TargetLocation>?>();
        StubScopedDecision(decision, RoutingTarget.Local, scopedScopes);
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // The NON-EMPTY intersection path (D5): the pin scope {local, cloud} is intersected
        // with the non-Cloud set → the scoped decision receives {local} ONLY and the request
        // is served locally (200) with the honest blocked telemetry.
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Single(scopedScopes);
        var scope = scopedScopes[0];
        Assert.NotNull(scope);
        Assert.Contains(TargetLocation.Local, scope);
        Assert.DoesNotContain(TargetLocation.Cloud, scope);
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletWarningHeader));
        Assert.Empty(wallet.ReserveCalls); // Local target: no cloud reservation.
        Assert.Single(sentUrls);
    }

    [Fact]
    public async Task BlockCloudAgent_ExactCloudPin_429_ForwarderNeverInvoked()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        context.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "Cloud";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions(), agentStatistics: stats);

        await sut.InvokeAsync(context);

        // The honored exact Cloud pin short-circuits at the post-decision gate: 429, no
        // dispatch, no decision (an exact pin bypasses it), no statistics entry.
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        Assert.Empty(stats.Entries);
        decision.Verify(r => r.DecideDetailedAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "BlockCloud");
    }

    [Fact]
    public async Task BlockCloudAgent_TerminalCloudRelaySuppressed_429WhenCloudViable()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubScopedDecision(decision, RoutingTarget.Local, new List<IReadOnlySet<TargetLocation>?>());
        var sentUrls = new List<string>();
        var sentBodies = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Uncommitted], sentUrls, sentBodies).Object,
            agentWallet: wallet, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // Both fleet candidates died uncommitted; the wallet-stripped scope SUPPRESSED the
        // terminal Cloud relay step (no cloud-rewritten body was ever forwarded) and Cloud was
        // otherwise viable → the D8-C dead-end 429.
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Equal(2, sentUrls.Count); // Local primary + Remote failover; no cloud tail.
        Assert.DoesNotContain(sentBodies, body => body.Contains(CloudModel, StringComparison.Ordinal));
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "BlockCloud");
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
    }

    [Fact]
    public async Task BlockCloudAgent_TerminalExhaustion_CloudUnavailable_503DiagnosticsNot429()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubScopedDecision(decision, RoutingTarget.Local, new List<IReadOnlySet<TargetLocation>?>());
        var sentUrls = new List<string>();

        // Cloud Overflow UNAVAILABLE: Cloud was not an option, so the wallet is not the cause
        // of the dead end — the existing 503 diagnostics stand (no wallet 429).
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Uncommitted], sentUrls).Object,
            agentWallet: wallet, options: DefaultOptions());

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal(2, sentUrls.Count);
        var body = await ReadResponseBodyAsync(context);
        using var doc = JsonDocument.Parse(body);
        Assert.NotEqual("agent_budget_exceeded", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal("All fleet targets are offline or disabled.", doc.RootElement.GetProperty("error").GetString());
        Assert.False(doc.RootElement.GetProperty("cloud_enabled").GetBoolean());
    }

    [Fact]
    public async Task BlockCloudAgent_DecisionThrows_CloudViable_429DeadEnd()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubThrowingScopedDecision(decision);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions(), agentStatistics: stats);

        await sut.InvokeAsync(context);

        // Site A: the scoped decision could not serve and Cloud WOULD have → the 429 preempts
        // the 503 diagnostics (no dispatch, no statistics entry).
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        Assert.Empty(stats.Entries);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "BlockCloud");
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
    }

    [Fact]
    public async Task BlockCloudAgent_DecisionThrows_CloudUnavailable_503Not429()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubThrowingScopedDecision(decision);
        var sentUrls = new List<string>();

        // Cloud NOT viable → the wallet is not the cause: the existing 503 stands.
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object,
            agentWallet: wallet, options: DefaultOptions());

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        var body = await ReadResponseBodyAsync(context);
        using var doc = JsonDocument.Parse(body);
        Assert.NotEqual("agent_budget_exceeded", doc.RootElement.GetProperty("error").GetString());
    }

    // ---- Tests: StrictBlock refuse-instead-of-degrade (AC4) -------------------------------

    [Fact]
    public async Task StrictBlockAgent_CloudDecisionWinner_429_NoDispatchNoReservation()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.StrictBlock, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
            Status = GovernedStatus(WalletEnforcement.StrictBlock),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions(), agentStatistics: stats);

        await sut.InvokeAsync(context);

        // StrictBlock does NOT degrade: the Cloud decision winner 429s immediately.
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        Assert.Empty(stats.Entries);
        Assert.Empty(wallet.ReserveCalls);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "StrictBlock");
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
    }

    [Fact]
    public async Task StrictBlockAgent_AllOfflineHandoff_CloudNeeded_429()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.StrictBlock, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
            Status = GovernedStatus(WalletEnforcement.StrictBlock),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        // The fleet is fully offline: the all-offline gate hands off to Cloud ("Cloud needed")
        // — under StrictBlock the handoff target 429s at the post-decision gate instead of
        // dispatching (StrictBlock refuses instead of degrading).
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            targetLiveness: AllOfflineTargetLiveness(),
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions(), agentStatistics: stats);

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        Assert.Empty(stats.Entries);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "StrictBlock");
    }

    [Fact]
    public async Task StrictBlockAgent_LocalServes_200WithBlockedTelemetryHeaders()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.StrictBlock, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // "429 whenever a Cloud dispatch is attempted": a LOCAL decision serves 200 with the
        // honest blocked telemetry (no 429, no reservation).
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        Assert.False(context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.WalletWarningHeader));
        Assert.Empty(wallet.ReserveCalls);
        Assert.Single(sentUrls);
    }

    [Fact]
    public async Task StrictBlockAgent_WithinBudget_LocalServes_200WithOkHeaders()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.StrictBlock, WalletEvaluationStatus.Ok,
                0.5, 5.0, 5.0, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: TransparentForwarder(SuccessNext).Object, agentWallet: wallet);

        await sut.InvokeAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("ok", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("5.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
    }

    [Fact]
    public async Task StrictBlockAgent_LocalTailSuppressed_429WhenCloudViable()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.StrictBlock, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
            Status = GovernedStatus(WalletEnforcement.StrictBlock),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();
        var sentBodies = new List<string>();

        // The decided Local target (and the Remote failover) die uncommitted; the loop scope
        // is wallet-stripped → no cloud relay tail → the D8-C dead-end 429 (Cloud viable).
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Uncommitted], sentUrls, sentBodies).Object,
            agentWallet: wallet, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Equal(2, sentUrls.Count);
        Assert.DoesNotContain(sentBodies, body => body.Contains(CloudModel, StringComparison.Ordinal));
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "StrictBlock");
    }

    // ---- Tests: the in-flight reservation lifecycle (AC5) ---------------------------------

    [Fact]
    public async Task Reservation_AcquiredForPaidCloud_HeldDuringDispatch_ReleasedAfterStatisticsAdd()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Ok,
                0.5, 5.0, 5.0, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud);
        var sentUrls = new List<string>();
        var activeDuringDispatch = new List<int>();
        var stats = new RecordingAgentStatistics
        {
            LeaseProbe = () => (wallet.LeaseDisposals > 0, wallet.ActiveLeases),
        };

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder(
                [(ctx, url) =>
                {
                    activeDuringDispatch.Add(wallet.ActiveLeases);
                    return Ok(ctx, url);
                }], sentUrls).Object,
            agentWallet: wallet, agentStatistics: stats);

        await sut.InvokeAsync(context);

        Assert.Equal(200, context.Response.StatusCode);

        // Acquired with the pre-flight estimate for the paid-cloud dispatch ...
        (string? AgentId, double Estimate) expectedReserve = ("agent-1", 0.5);
        Assert.Equal(expectedReserve, wallet.ReserveCalls[0]);

        // ... HELD during dispatch ...
        Assert.Equal([1], activeDuringDispatch);

        // ... and released IMMEDIATELY AFTER agentStatistics?.Add (the lease was still live at
        // record time — the #197 safe-order contract), exactly once overall.
        Assert.NotNull(stats.StateAtAdd);
        Assert.False(stats.StateAtAdd!.Value.LeaseDisposed);
        Assert.Equal(1, stats.StateAtAdd!.Value.ActiveLeases);
        Assert.Equal(1, wallet.LeaseDisposals);
        Assert.Equal(0, wallet.ActiveLeases);
        Assert.Single(stats.Entries);
    }

    [Fact]
    public async Task Reservation_ReleasedOnUpstreamFailure_FailedRequestNeverBilled()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Ok,
                0.5, 5.0, 5.0, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        // Every cloud relay candidate dies uncommitted → the terminal 503 path.
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Uncommitted], sentUrls).Object,
            agentWallet: wallet, agentStatistics: stats, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);

        // The lease was released exactly once (no leak) and the recorded entry carries
        // success=false → the wallet service never bills the failed request.
        Assert.Equal(1, wallet.LeaseDisposals);
        Assert.Equal(0, wallet.ActiveLeases);
        Assert.Single(stats.Entries);
        Assert.False(stats.Entries[0].Success);
    }

    [Fact]
    public async Task Reservation_ReleasedOnClientAbort_ExistingAbortSemanticsUnchanged()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Ok,
                0.5, 5.0, 5.0, null),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var cts = new CancellationTokenSource();
        ((DefaultHttpContext)context).RequestAborted = cts.Token;

        // The forwarder cancels the request mid-dispatch (the client disconnect shape) and
        // surfaces the OperationCanceledException — the middleware's abort path.
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder(
                [(ctx, url) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }], sentUrls).Object,
            agentWallet: wallet, agentStatistics: stats, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // The lease was released exactly once on the abort path ...
        Assert.Equal(1, wallet.LeaseDisposals);
        Assert.Equal(0, wallet.ActiveLeases);

        // ... and the existing client-abort semantics are unchanged (499, success=false).
        Assert.Single(stats.Entries);
        Assert.False(stats.Entries[0].Success);
        Assert.Equal(499, stats.Entries[0].StatusCode);
    }

    [Fact]
    public async Task Reservation_ConcurrentDrainRace_429_NoDispatchNoStatistics()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Ok,
                0.5, 5.0, 5.0, null),
            // The budget was drained by a concurrent request between pre-flight and dispatch:
            // the blocking-enforcement reservation is REJECTED.
            ReserveAccept = false,
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Cloud);
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            agentStatistics: stats, options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls);
        Assert.Empty(stats.Entries);

        // The 429 uniformly carries the header pair — the writer's "blocked" OVERWRITES the
        // eager "ok" telemetry set moments earlier.
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "BlockCloud");
    }

    // ---- Tests: the null-service no-op (AC6) ------------------------------------------------

    [Fact]
    public async Task NullWalletService_LegacyPipelineUnaffected_NoWalletHeaders()
    {
        var context = BuildContext("/api/chat", RequestBody);
        var decision = new Mock<IRoutingDecisionService>();
        StubUnscopedDecision(decision, RoutingTarget.Local);
        var sentUrls = new List<string>();

        // agentWallet omitted → the gate is a total no-op (byte-identical legacy pipeline).
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object);

        await sut.InvokeAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("Local", context.Request.Headers[OllamaReverseProxyConfig.TargetHeader]);
        AssertNoWalletHeaders(context);
        Assert.Single(sentUrls);
    }

    // ---- Tests: dispatch-scope strip, Site-B dead-end and the OnStarting re-assert ---------

    [Fact]
    public async Task StrictBlockAgent_ScopePinWithCloud_LoopScopeStripsCloud_NoCloudRelayFailover()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        // "local,cloud" — a location-SCOPE pin (no configured target carries that exact name;
        // a single "cloud"/"local" token would hit TryParsePinnedTarget's exact-name precedence).
        context.Request.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "local,cloud";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.StrictBlock, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
            Status = GovernedStatus(WalletEnforcement.StrictBlock),
        };
        var decision = new Mock<IRoutingDecisionService>();
        var scopedScopes = new List<IReadOnlySet<TargetLocation>?>();
        StubScopedDecision(decision, RoutingTarget.Local, scopedScopes);
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Uncommitted], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions());

        await sut.InvokeAsync(context);

        // StrictBlock keeps the DECISION scope intact (refuses instead of degrading): the
        // scoped decision still sees the full {local, cloud} pin. The DISPATCH-loop scope is
        // stripped of Cloud (WithoutCloud) — when the Local primary dies uncommitted there is
        // NO in-scope candidate left and the terminal Cloud relay tail is suppressed, so the
        // dead-end 429 fires with exactly ONE attempted URL (never a cloud relay dispatch).
        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Single(scopedScopes);
        Assert.Contains(TargetLocation.Cloud, scopedScopes[0]!);
        Assert.Single(sentUrls);
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "StrictBlock");
    }

    [Fact]
    public async Task BlockCloudAgent_AllOffline_CloudViable_429BeatsDiagnostics()
    {
        var context = BuildContext("/api/chat", RequestBody);
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";
        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.BlockCloud, WalletEvaluationStatus.Blocked,
                0.5, 0.0, 0.0, 0.0),
            Status = GovernedStatus(WalletEnforcement.BlockCloud),
        };
        var decision = new Mock<IRoutingDecisionService>();
        StubScopedDecision(decision, RoutingTarget.Local, new List<IReadOnlySet<TargetLocation>?>());
        var sentUrls = new List<string>();
        var stats = new RecordingAgentStatistics();

        // The fleet is fully offline AND Cloud Overflow is VIABLE: the BlockCloud-stripped
        // scope suppresses the all-offline Cloud handoff, so the Site-B dead-end rule fires —
        // the wallet 429 preempts the 503 all-offline diagnostics (a top-up retries cleanly).
        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            targetLiveness: AllOfflineTargetLiveness(),
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet,
            options: CloudAvailableOptions(), agentStatistics: stats);

        await sut.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Empty(sentUrls); // no dispatch — the 429 short-circuits before the loop.
        Assert.Empty(stats.Entries); // no activity/statistics entry for a 429.
        Assert.Equal("blocked", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        AssertBudgetExceededBody(await ReadResponseBodyAsync(context), "BlockCloud");
    }

    [Fact]
    public async Task WarnAgent_OnStartingClosure_ReAssertsWalletTelemetryAndServedTargetHeaders()
    {
        // DefaultHttpContext never fires OnStarting (the production Kestrel stack does at the
        // first response byte) — the firing double makes the D7 re-assert closure observable.
        var context = new OnStartingFiringHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/chat";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(RequestBody));
        context.Response.Body = new MemoryStream();
        context.Request.Headers[OllamaReverseProxyConfig.PublicAgentIdHeader] = "agent-1";

        var wallet = new FakeAgentWalletService
        {
            Evaluation = new WalletEvaluation(
                "agent-1", false, WalletEnforcement.Warn, WalletEvaluationStatus.Warn,
                0.5, 0.0, 0.0, 0.0),
        };
        var decision = new Mock<IRoutingDecisionService>();
        // A FALLBACK decision (IsFallback + TargetCMax) so the closure's else branch also
        // re-asserts the fallback/context-warning telemetry items.
        decision
            .Setup(r => r.DecideDetailedAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecisionResult(
                RoutingTarget.Local, IsFallback: true, FallbackStrategy: "LargestCapacityOverflow", TargetCMax: 65536));
        var sentUrls = new List<string>();

        var sut = CreateSut(SuccessNext, new Mock<ITokenEstimator>().Object, decision.Object,
            forwarder: WireForwarder([Ok], sentUrls).Object, agentWallet: wallet);

        await sut.InvokeAsync(context);

        // The eager post-decision-gate assignment already carries the Warn telemetry.
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("warn", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        Assert.Equal("Cloud budget exceeded: 0.0000 USD remaining.",
            context.Response.Headers[OllamaReverseProxyConfig.WalletWarningHeader].ToString());

        // Tamper with the headers, then fire the registered OnStarting callbacks (the
        // production "response starts" moment): the closure must re-assert the STABLE wallet
        // wire values plus the served-target/fallback telemetry.
        context.Response.Headers.Remove(OllamaReverseProxyConfig.WalletStatusHeader);
        context.Response.Headers.Remove(OllamaReverseProxyConfig.WalletRemainingHeader);
        context.Response.Headers.Remove(OllamaReverseProxyConfig.WalletWarningHeader);
        context.Response.Headers.Remove(OllamaReverseProxyConfig.FallbackHeader);
        context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = "Stale";

        await context.FireOnStartingAsync();

        Assert.Equal("warn", context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader]);
        Assert.Equal("0.0000", context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader]);
        Assert.Equal("Cloud budget exceeded: 0.0000 USD remaining.",
            context.Response.Headers[OllamaReverseProxyConfig.WalletWarningHeader].ToString());
        Assert.Equal("Local", context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader]);
        Assert.Equal("LargestCapacityOverflow", context.Response.Headers[OllamaReverseProxyConfig.FallbackHeader]);
    }
}
