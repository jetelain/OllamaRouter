using System.Buffers;
using System.Collections.Concurrent;
using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OllamaRouter.Converters;
using OllamaRouter.Endpoints;
using OllamaRouter.Options;
using OllamaRouter.Parsing;
using OllamaRouter.ReverseProxy;
using OllamaRouter.Serialization;
using OllamaRouter.Services;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Clients;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Recommendations;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Wallets;
using OllamaRouter.Transforms;
using OllamaSharp.Models.Exceptions;
using Yarp.ReverseProxy.Forwarder;

namespace OllamaRouter.Middleware;

/// <summary>
/// Inspects chat/generate/show requests to dynamically decide whether they should be routed to
/// the local or remote Ollama instance, by setting the <c>X-Ollama-Target</c> header consumed
/// by the YARP configuration.
/// </summary>
public sealed class OllamaRoutingMiddleware(
    RequestDelegate next,
    ITokenEstimator tokenEstimator,
    IRoutingDecisionService routingDecisionService,
    IModelCatalogCacheService modelCatalogCache,
    IActivityMonitorService activityMonitor,
    IActivityStatisticsService activityStatistics,
    IInferenceRequestRecorder inferenceRequestRecorder,
    ITargetAvailabilityService targetAvailability,
    ITargetLivenessService targetLiveness,
    ModelCapabilityEngine capabilityEngine,
    IOptionsMonitor<OllamaRouterOptions> options,
    ILogger<OllamaRoutingMiddleware> logger,
    IHttpForwarder forwarder,
    ITargetFailureStreakService streakTracker,
    ITargetExecutionTracker executionTracker = null!,
    IContextAutoShrinkManager? contextShrinkManager = null,
    ISessionAffinityService? sessionAffinity = null,
    ITokenMetricsRecorder? tokenMetricsRecorder = null,
    OllamaChatRequestParser? ollamaRequestParser = null,
    OpenAIChatRequestParser? openAiRequestParser = null,
    ITargetChatClientProvider? targetChatClientProvider = null,
    ISessionUsageStore? sessionUsage = null,
    ILocalClientIdentityResolver? localClientIdentity = null,
    IRecommendationStore? recommendations = null,
    IAgentStatisticsService? agentStatistics = null,
    IAgentWalletService? agentWallet = null)
    {
    // During the first 10 s after the liveness prober started, an unresolved (Unknown)
    // target is treated as routable rather than offline, so a request arriving before the
    // boot probe completes is never bounced to 503 merely because probing is slow.
    private static readonly TimeSpan StartupGracePeriod = TimeSpan.FromSeconds(10);

    // Per-candidate request transformer for the middleware-owned dispatch loop (task #61)
    // — see the DispatchHeaderTransformer nested class below. Replaces the previous shared
    // HttpTransformer.Default so the loop can (a) strip the inbound Authorization header,
    // (b) inject the target's own provider key for OpenAI-type targets, and (c) de-duplicate
    // a /v1 destination path prefix. For Ollama targets with no key it is behaviorally
    // identical to the old static pass-through except for the Authorization strip (a client
    // key must never reach an unrelated daemon — same spirit as the inbound X-Ollama-Target strip).

    // Per-request forwarding config: a 15 min activity timeout matching the existing YARP
    // cluster config (OllamaReverseProxyConfig.ActivityTimeout). The dedicated proxy client
    // below disables its client-level timeout so long generations survive this window rather
    // than being killed by SocketsHttpHandler's default 100 s.
    private static readonly ForwarderRequestConfig ForwarderRequestConfig = new() { ActivityTimeout = TimeSpan.FromMinutes(15) };

    // Dedicated proxy client for the dispatch loop: a SocketsHttpHandler with a 10 s
    // pooled-connection lifetime (mirrors the LivenessProbe client so sleeping-then-woken
    // machines with a changed IP do not keep hitting dead pooled sockets). No client-level
    // timeout is imposed — an HttpMessageInvoker has none (the 100 s default is an HttpClient
    // concept) — so long generations survive until the per-request 15 min
    // ForwarderRequestConfig.ActivityTimeout above. Shared (thread-safe) across requests; the
    // middleware is instantiated once.
    private static readonly HttpMessageInvoker ProxyClient = new(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) });

    // HttpContext.Items key under which the response capturing stream is stored so the
    // dispatch loop can reach its commit guard (HasWritten) even after the response body has
    // been re-assigned (YARP's DisableBuffering swaps it) or in the test host, where the
    // capturing stream IS the response body.
    internal const string CapturingStreamKey = "OllamaRouter.CapturingStream";

    // HttpContext.Items key under which the dispatch loop publishes the target it is CURRENTLY
    // attempting to forward. The pre-dispatch telemetry OnStarting closure reads it at the
    // moment the response commits (see the failover-telemetry note above) so a successful
    // fallback's flushed headers carry the served target, not the decided primary.
    internal const string CurrentServedTargetKey = "OllamaRouter.CurrentServedTarget";

    // Physical target key tracked for failure-streak accounting during dispatch (differs from
    // CurrentServedTargetKey for Cloud relays, where the logical target is Cloud but streak /
    // circuit-breaker bookkeeping must target the underlying relay node).
    internal const string CurrentServedTrackingTargetKey = "OllamaRouter.CurrentServedTrackingTarget";

    // HttpContext.Items key under which the dispatch loop publishes the dispatch PATH of the
    // candidate it is CURRENTLY attempting ("yarp" | "converter", task #61). The pre-dispatch
    // telemetry OnStarting closure reads it at commit time so the flushed headers carry the
    // path of the SERVED candidate, not the decided primary.
    internal const string CurrentServedDispatchModeKey = "OllamaRouter.CurrentServedDispatchMode";

    // Per-attempt context telemetry state for OnStarting + post-dispatch header reconciliation
    // when secondary failover clamps num_ctx or switches to a non-Ollama / Cloud target.
    internal const string CurrentContextSizeKey = "OllamaRouter.CurrentContextSize";
    internal const string CurrentContextModeKey = "OllamaRouter.CurrentContextMode";
    internal const string ClearContextHeadersKey = "OllamaRouter.ClearContextHeaders";

    /// <summary>
    /// The Auto-Shrink Manager (Phase 3, item 2): consulted after the stateless sizing decision
    /// to apply the KV-cache-hysteresis lease (retain an expanded bucket across the cooldown /
    /// idle window, inject a shrink when a trigger fires). Nullable for unit-test compatibility
    /// with the pre-lease pipeline: when null, the middleware keeps the exact stateless sizing
    /// behavior (no lease, no <c>X-OllamaRouter-Context-Mode</c> header, no lease resets).
    /// Registered as a singleton in production (see <c>Program.cs</c>); the execution tracker
    /// (model-eviction signal) and this middleware (offline/online liveness transitions) are the
    /// two components that invalidate leases.
    /// </summary>
    private readonly IContextAutoShrinkManager? _contextShrinkManager = contextShrinkManager;

    /// <summary>
    /// The multi-agent session/agent sticky-routing lease store (null-guarded for unit-test
    /// compatibility with the pre-affinity pipeline: when null, the middleware extracts no
    /// session lease — the request always uses the stateless DecideAsync overloads, no
    /// X-OllamaRouter-Session-Id response header is emitted, and no failover/liveness
    /// invalidation happens).
    /// </summary>
    private readonly ISessionAffinityService? _sessionAffinity = sessionAffinity;

    /// <summary>
    /// The best-effort token metrics CSV recorder (null-guarded for unit-test compatibility:
    /// when null, the middleware records no token metrics — existing unit tests that do not
    /// inject it keep the exact pre-recording behavior). Registered as a singleton in
    /// production; a no-op unless the TokenMetricsCsv export is enabled.
    /// </summary>
    private readonly ITokenMetricsRecorder? _tokenMetricsRecorder = tokenMetricsRecorder;

    /// <summary>
    /// The inbound Ollama-protocol request parser for the converter dispatch path (task #61):
    /// an Ollama client reaching a cross-protocol target (e.g. an OpenAI target) is translated
    /// canonical ChatMessage → IChatClient → Ollama NDJSON. Nullable for unit-test compatibility
    /// with the pre-converter pipeline: when null (or the client provider is null) the converter
    /// path degrades with a warning and the request skips the ineligible candidate (YARP-pure
    /// behavior is byte-identical).
    /// </summary>
    private readonly OllamaChatRequestParser? _ollamaRequestParser = ollamaRequestParser;

    /// <summary>
    /// The inbound OpenAI-protocol request parser for the converter dispatch path (task #61):
    /// an OpenAI client reaching an Ollama target (or a cloud relay daemon) is translated
    /// canonical ChatMessage → IChatClient → OpenAI SSE. Nullable (same degradation semantics as
    /// <see cref="_ollamaRequestParser"/>).
    /// </summary>
    private readonly OpenAIChatRequestParser? _openAiRequestParser = openAiRequestParser;

    /// <summary>
    /// Resolves the target's <see cref="IChatClient"/> by name for the converter dispatch path
    /// (task #61). Nullable for unit-test compatibility; when null the converter path degrades
    /// with a warning (every cross-protocol candidate is skipped as unconfigured).
    /// </summary>
    private readonly ITargetChatClientProvider? _targetChatClientProvider = targetChatClientProvider;

    /// <summary>
    /// The best-effort local client process identity resolver (task #106): for UNtagged loopback
    /// completion requests (no X-OllamaRouter-Session-Id AND no X-OllamaRouter-Agent-Id header) it
    /// attributes the request to the owning local process (<c>process:&lt;Name&gt;</c>) so local
    /// applications are visible in the activity monitor and per-session usage aggregates.
    /// NULLABLE FOR UNIT-TEST COMPATIBILITY: when null, untagged requests keep the exact
    /// pre-attribution anonymous behavior (no TCP-table lookup). Registered as a singleton in
    /// production (see <c>AddOllamaRouter</c>); display/attribution only — the sticky KV-cache
    /// lease (above) and the X-OllamaRouter-Session-Id response echo keep their
    /// explicit-headers-only semantics.
    /// </summary>
    private readonly ILocalClientIdentityResolver? _localClientIdentity = localClientIdentity;

    /// <summary>
    /// The live role recommendation matrix store (task #66): supplies the virtual role
    /// alias → native model translation and the per-node context ceilings (Stage-1 +
    /// dynamic sizing). NULLABLE FOR UNIT-TEST COMPATIBILITY (fail-open null = no
    /// ceilings, no translation — every existing behavior stays byte-identical). Registered
    /// as a singleton in production (see <c>AddOllamaRouter</c>); the <c>UseMiddleware</c> DI
    /// activation resolves it, and manual test constructions that omit it get null.
    /// </summary>
    private readonly IRecommendationStore? _recommendations = recommendations;

    /// <summary>
    /// The per-agent Virtual Wallet budget gate (task #199): evaluates the caller's cloud
    /// budget before routing (BlockCloud excludes Cloud from the decision / all-offline
    /// handoff / dispatch-loop scope for a graceful Local/Remote fallback; both blocking
    /// levels 429 honored Cloud pins, Cloud decision winners and the wallet dead-ends),
    /// reserves the in-flight estimate for paid-cloud dispatches and emits the
    /// X-OllamaRouter-Wallet-* telemetry headers for governed agents. NULLABLE FOR UNIT-TEST
    /// COMPATIBILITY: when null the ENTIRE wallet gate is a total no-op (the byte-identical
    /// legacy pipeline). Registered as a singleton in production (task #197); the
    /// UseMiddleware DI activation resolves it, and manual test constructions that omit it
    /// get null.
    /// </summary>
    private readonly IAgentWalletService? _agentWallet = agentWallet;

    // One-shot guard for the converter-degradation warning (the middleware is a singleton;
    // test hosts create fresh instances so each warns exactly once).
    private int _converterDegradationWarned;

    // Last-seen raw liveness state per target, used to detect offline/online TRANSITIONS so
    // the Auto-Shrink Manager's leases are reset exactly when a daemon (re)loads (its KV cache
    // is unknown at that point and no stale expanded bucket may be assigned to it).
    private readonly ConcurrentDictionary<RoutingTarget, TargetLivenessState> _lastLivenessState = new();

    public async Task InvokeAsync(HttpContext context)
    {
        // Inbound sanitization (security rule §2.6): the X-Ollama-Target header is the
        // INTERNAL YARP cluster selector. A client-supplied value must NEVER reach YARP
        // route selection or the dispatch forwarder (cluster spoofing), so it is stripped on
        // arrival; every branch below then assigns the router's own computed value.
        if (context.Request.Headers.Remove(OllamaReverseProxyConfig.TargetHeader, out var forgedTarget))
        {
            logger.LogWarning(
                "Stripped inbound {Header} header (value: '{Value}'): the internal cluster selector is set by the router and never honored from clients.",
                OllamaReverseProxyConfig.TargetHeader, forgedTarget.ToString());
        }

        if (IsCompletionRequest(context))
        {
            // The completion pipeline performs the forwarding (or a 503 short-circuit) itself.
            await RouteAndTrackCompletionRequestAsync(context);
        }
        else if (IsPinnedManagementRequest(context))
        {
            // Pinned class (pull/delete/create/copy): X-OllamaRouter-Target honored when valid +
            // enabled + online/grace, otherwise the primary target (the exact legacy default).
            // YARP forwards, so streams (pull progress) work unchanged.
            await RoutePinnedManagementRequestAsync(context);
            await next(context);
        }
        else
        {
            // Default (everything else, incl. the short-circuited hybrid GET endpoints whose
            // response never reaches YARP): target the local instance if enabled, otherwise remote.
            context.Request.Headers[OllamaReverseProxyConfig.TargetHeader] = GetDefaultHeaderValue();
            await next(context);
        }
    }

    // LIVE config enablement of a target (OllamaTargetOptions.Enabled), read from the current
    // options on every call so a Setup-API (task #19) enable/disable takes effect on the next
    // request without a restart. Used by the completion exact-pin gate (the pin bypasses
    // DecideAsync's own Enabled check). A name that is not an effective target cannot reach
    // this gate (TryParsePinnedTarget only matches effective names) and is treated as enabled.
    private bool IsTargetConfigEnabled(RoutingTarget target) =>
        options.CurrentValue.GetEffectiveTargets(logger)
            .FirstOrDefault(t => string.Equals(t.Name, target.Value, StringComparison.OrdinalIgnoreCase))
            is { } targetOptions
            ? targetOptions.Enabled
            : true;

    // The header value for non-inspected requests: the name of the target named "Local"
    // (case-insensitive) when enabled, otherwise the first other enabled effective target
    // (Remote in the legacy configuration, preserving the previous behavior exactly).
    // Task #214: the LIVE config Enabled flag (OllamaTargetOptions.Enabled) gates BOTH
    // preference steps alongside the targets.json administrative toggle — a config-disabled
    // target is never PREFERRED. The degenerate ALL-disabled fleet keeps the legacy
    // last-resort (first effective target name; the disabled daemon 502/504s via YARP):
    // YARP clusters are built from all effective targets regardless of Enabled, so an
    // unresolvable cluster name would degrade the 502 into a route-not-matched failure
    // (maintainer decision, task #214 review Q&A — Option A).
    private string GetDefaultHeaderValue()
    {
        var effectiveTargets = options.CurrentValue.GetEffectiveTargets(logger);
        if (effectiveTargets.Count == 0)
        {
            return OllamaReverseProxyConfig.LocalTarget;
        }

        // Prefer enabled + currently routable targets:
        // 1. "Local" (Ollama), 2. first Ollama target, 3. first target of any type.
        var routableLocal = effectiveTargets.FirstOrDefault(t =>
            t.Enabled &&
            t.Type == TargetType.Ollama &&
            string.Equals(t.Name, OllamaReverseProxyConfig.LocalTarget, StringComparison.OrdinalIgnoreCase) &&
            targetAvailability.IsEnabled(t.Name) &&
            IsRoutableNow((RoutingTarget)t.Name!));
        if (routableLocal is not null)
        {
            return routableLocal.Name!;
        }

        var routableOllama = effectiveTargets.FirstOrDefault(t =>
            t.Enabled &&
            t.Type == TargetType.Ollama &&
            t.Name is not null &&
            targetAvailability.IsEnabled(t.Name) &&
            IsRoutableNow((RoutingTarget)t.Name!));
        if (routableOllama is not null)
        {
            return routableOllama.Name!;
        }

        var routableAny = effectiveTargets.FirstOrDefault(t =>
            t.Enabled &&
            t.Name is not null &&
            targetAvailability.IsEnabled(t.Name) &&
            IsRoutableNow((RoutingTarget)t.Name!));
        if (routableAny is not null)
        {
            return routableAny.Name!;
        }

        var local = effectiveTargets.FirstOrDefault(t => t.Enabled && string.Equals(t.Name, OllamaReverseProxyConfig.LocalTarget, StringComparison.OrdinalIgnoreCase));
        if (local is not null && targetAvailability.IsEnabled(local.Name))
        {
            return local.Name!;
        }

        var fallback = effectiveTargets.FirstOrDefault(t => t.Enabled && t.Name is not null && targetAvailability.IsEnabled(t.Name));
        return fallback?.Name ?? effectiveTargets[0].Name!;
    }

    // Last-resort fallback when request inspection fails: prefer the "Remote" named target,
    // then the "Local" named target, then any other enabled effective target — mirroring
    // the legacy Remote-then-Local preference. Task #214: the config Enabled flag gates all
    // three preference steps; returns null when nothing is enabled (the caller maps null to
    // the 503 "No enabled routing target is available." path).
    private string? GetFallbackHeaderValue()
    {
        var effectiveTargets = options.CurrentValue.GetEffectiveTargets(logger);
        return effectiveTargets.FirstOrDefault(t => t.Enabled && string.Equals(t.Name, OllamaReverseProxyConfig.RemoteTarget, StringComparison.OrdinalIgnoreCase)
                && targetAvailability.IsEnabled(t.Name))?.Name
            ?? effectiveTargets.FirstOrDefault(t => t.Enabled && string.Equals(t.Name, OllamaReverseProxyConfig.LocalTarget, StringComparison.OrdinalIgnoreCase)
                && targetAvailability.IsEnabled(t.Name))?.Name
            ?? effectiveTargets.FirstOrDefault(t => t.Enabled && t.Name is not null && targetAvailability.IsEnabled(t.Name))?.Name;
    }

    // Cloud traffic is relayed through the "local" instance (signed in to ollama.com); the
    // X-Ollama-Target header therefore carries the relay target's name: a target named "Local"
    // (case-insensitive) when present, otherwise the first effective target. Any other target
    // is mapped to its own name.
    private string MapTargetToHeader(RoutingTarget target)
    {
        if (target == RoutingTarget.Cloud)
        {
            var effectiveTargets = options.CurrentValue.GetEffectiveTargets(logger);
            var relay = effectiveTargets.FirstOrDefault(t => string.Equals(t.Name, OllamaReverseProxyConfig.LocalTarget, StringComparison.OrdinalIgnoreCase))
                ?? (effectiveTargets.Count > 0 ? effectiveTargets[0] : null);
            if (relay is null)
            {
                logger.LogWarning("Cloud target requested but no effective targets are configured; falling back to '{LocalTarget}'.", OllamaReverseProxyConfig.LocalTarget);
                return OllamaReverseProxyConfig.LocalTarget;
            }

            logger.LogInformation("Cloud overflow request is relayed through target {RelayTarget}.", relay.Name);
            return relay.Name!;
        }

        return target.ToString();
    }

    // Resolves the X-OllamaRouter-Target client pin, in strict precedence order:
    // 1. BLANK header ⇒ false (existing fallback applies).
    // 2. EXACT-NAME precedence: the whole trimmed value naming the Cloud pseudo-target or any
    //    configured effective target (OrdinalIgnoreCase) ⇒ exact pin — so a target LITERALLY
    //    NAMED e.g. "remote" still exact-pins, never falls through to the location scope.
    // 3. LOCATION SCOPE: the value splits on ',' and every token (individually trimmed) must be
    //    a non-blank location keyword (local / remote / cloud, OrdinalIgnoreCase; duplicates
    //    collapse into a set) ⇒ a scope pin. ANY unknown or empty token (e.g. "local,,remote"
    //    or "banana") invalidates the whole header ⇒ parse fails (existing dynamic /
    //    pinned-management fallback, no scope).
    private bool TryParsePinnedTarget(string? headerValue, out PinnedTargetPin pin)
    {
        pin = new PinnedTargetPin(null, null);
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return false;
        }

        var value = headerValue.Trim();

        // 2. Exact-name precedence (checked BEFORE scope parsing).
        if (string.Equals(value, RoutingTarget.Cloud.Value, StringComparison.OrdinalIgnoreCase))
        {
            pin = new PinnedTargetPin(RoutingTarget.Cloud, null);
            return true;
        }

        var exactMatch = options.CurrentValue.GetEffectiveTargets(logger)
            .FirstOrDefault(t => string.Equals(t.Name, value, StringComparison.OrdinalIgnoreCase));
        if (exactMatch is not null && !string.IsNullOrWhiteSpace(exactMatch.Name))
        {
            pin = new PinnedTargetPin((RoutingTarget)exactMatch.Name!, null);
            return true;
        }

        // 3. Location-scope allow-list (single keyword or comma-separated list).
        var locations = new HashSet<TargetLocation>();
        foreach (var rawToken in value.Split(','))
        {
            if (!PinnedTargetLocationKeyword.TryMap(rawToken, out var location))
            {
                return false; // unknown/blank token: the whole header is unrecognized.
            }

            locations.Add(location);
        }

        pin = new PinnedTargetPin(null, locations);
        return true;
    }

    // Logs a location scope as a stable comma-joined keyword list (local,remote,cloud order).
    private static string FormatScope(IReadOnlySet<TargetLocation> allowedLocations)
    {
        var names = new[] { "local", "remote", "cloud" };
        return string.Join(",",
            Enumerable.Range(0, 3).Where(i => allowedLocations.Contains((TargetLocation)i)).Select(i => names[i]));
    }

    // A pinned target is routable when its liveness is Online, or — during the 10 s startup
    // grace window — still Unknown (the boot probe may simply not have completed yet). After
    // the grace window an unresolved Unknown is treated as Offline.
    private bool IsPinnedTargetRoutable(TargetLivenessState state)
    {
        if (state == TargetLivenessState.Online)
        {
            return true;
        }

        return state == TargetLivenessState.Unknown &&
               DateTimeOffset.UtcNow - targetLiveness.ServiceStartTimeUtc < StartupGracePeriod;
    }

    // All-offline predicate: no ENABLED fleet target is routable. A target is routable when
    // the TTL-aware IsOnline is true, OR — during the 10 s startup grace window — when its
    // raw state is still Unknown (the boot probe has not definitively resolved it yet, so we
    // do not bounce a request to 503 merely because probing is slow). A TTL-expired stale
    // Online entry is NOT routable (so the 10 s re-prober keeps trying to bring it back).
    // Task #214: the LIVE config Enabled flag is part of the routability conjunct
    // (defense-in-depth over the TargetLivenessService.GetFleetTargets filter — the middleware
    // stays independently testable with a mocked ITargetLivenessService): a config-disabled
    // target never keeps IsFleetAllOffline() false.
    private bool IsFleetAllOffline()
    {
        var fleetTargets = targetLiveness.GetFleetTargets();
        if (fleetTargets.Count == 0)
        {
            return true;
        }

        var withinGrace = IsWithinStartupGrace();
        var entries = targetLiveness.GetEntries();
        return !fleetTargets.Any(t =>
            IsTargetConfigEnabled(t) &&
            targetAvailability.IsEnabled(t) &&
            (targetLiveness.IsOnline(t) ||
             (withinGrace && entries.TryGetValue(t, out var entry) && entry.State == TargetLivenessState.Unknown)));
    }

    // True while the liveness prober is within its 10 s startup grace window. A zero/MinValue
    // ServiceStartTimeUtc (service never started) is NOT a grace window.
    private bool IsWithinStartupGrace()
    {
        var start = targetLiveness.ServiceStartTimeUtc;
        return start != DateTimeOffset.MinValue &&
               DateTimeOffset.UtcNow - start < StartupGracePeriod;
    }

    // Cloud Overflow availability for this request (shared with CloudRoutingTargetHandler
    // via CloudRelayResolver): the targets.json Cloud toggle AND the static
    // CloudOverflow.Enabled switch AND a resolvable cloud model (per-model CloudModel wins
    // over CloudOverflow.DefaultModel).
    private bool IsCloudOverflowAvailable(string modelName)
    {
        return CloudRelayResolver.IsCloudOverflowAvailable(targetAvailability, options.CurrentValue, modelName);
    }

    // Whether the given fleet target can receive a request right now: enabled in targets.json,
    // enabled in the live config (task #214: OllamaTargetOptions.Enabled — a config-disabled
    // target is invisible to EVERY request-routing consumer; this is the single choke point
    // inherited by the failover loop and AddCloudRelayCandidates), AND (online, or still
    // Unknown within the 10 s startup grace window).
    // Mirrors IsPinnedTargetRoutable / IsFleetAllOffline; does NOT force a new probe (the
    // dispatch loop itself is the probe).
    private bool IsRoutableNow(RoutingTarget target)
    {
        if (!targetAvailability.IsEnabled(target))
        {
            return false;
        }

        if (!IsTargetConfigEnabled(target))
        {
            return false;
        }

        if (targetLiveness.IsOnline(target))
        {
            return true;
        }

        var entries = targetLiveness.GetEntries();
        return IsWithinStartupGrace() &&
               entries is not null &&
               entries.TryGetValue(target, out var entry) &&
               entry.State == TargetLivenessState.Unknown;
    }

    /// <summary>
    /// Refreshes the liveness of every ENABLED fleet target whose TTL-aware
    /// <see cref="ITargetLivenessService.IsOnline"/> verdict is currently false, by running one
    /// on-demand probe per such target in parallel (bounded by the 3.5 s probe timeout; a probe failure
    /// leaves the prior state). Called BEFORE a dynamic routing decision so a continuously
    /// healthy target whose Online verdict merely LAPSED (raw state still Online) between the
    /// background re-prober's last tick and this decision is not misrouted: without this, the
    /// decision reads a stale <c>IsOnline == false</c>, disqualifies the target as offline, and
    /// silently routes its hot model to a lower-scoring fallback (task #12 hot-affinity defect).
    /// Targets already Online within TTL are untouched (a no-op probe would be wasted work), and
    /// each target's probe is best-effort so one slow/blackholed daemon cannot stall the whole
    /// decision (the per-target probe timeout bounds it).
    /// </summary>
    private async Task RefreshFleetLivenessAsync(CancellationToken cancellationToken)
    {
        // Task #214: never probe a config-disabled daemon (defense-in-depth over the
        // GetFleetTargets filter — the middleware stays independently testable with a mocked
        // ITargetLivenessService).
        var targetsToProbe = targetLiveness.GetFleetTargets()
            .Where(t => IsTargetConfigEnabled(t) && targetAvailability.IsEnabled(t) && !targetLiveness.IsOnline(t))
            .ToList();

        if (targetsToProbe.Count == 0)
        {
            return;
        }

        await Task.WhenAll(targetsToProbe.Select(async fleetTarget =>
        {
            try
            {
                await targetLiveness.EnsureKnownAsync(fleetTarget, cancellationToken);
            }
            catch
            {
                // Best-effort: a probe failure leaves the prior (offline/unknown) state, which is
                // itself the correct liveness signal for the decision (the target stays unroutable
                // and the decision fails over).
            }
        }));
    }

    // Whether any response bytes have already been committed to the client: the real
    // HttpResponse.HasStarted flag, OR (in the DefaultHttpContext test host, where HasStarted
    // never flips after a write) the first-write marker on the capturing stream installed by
    // this middleware.
    private static bool IsResponseCommitted(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            return true;
        }

        return context.Items[CapturingStreamKey] is ResponseCapturingStream { HasWritten: true };
        }

        // Reset an UNCOMMITTED response so the next dispatch-loop candidate can be forwarded
        // (called only after an uncommitted failure — no byte reached the client). YARP's
        // SendAsync throws InvalidOperationException when RequestUtilities.IsResponseSet is true
        // (StatusCode != 200 || HasStarted); its failure path sets StatusCode = 502 WITHOUT
        // flushing (HasStarted stays false). Left in place, the NEXT candidate's forward throws
        // before it can fail over, so the client sees a bare 500 instead of a completed response
        // from a healthy target. The ONLY thing that blocks IsResponseSet is a non-200 status,
        // so restore it to 200 WITHOUT clearing the pre-dispatch telemetry headers (which in the
        // test host are not re-asserted, since the response may never commit before the test
        // reads them). IForwarderErrorFeature is also cleared because ResetUncommittedResponse
        // is ONLY called on uncommitted TransportFailure (or before a new converter attempt),
        // never on ClientAborted or MidStreamFailure; leaving a prior candidate's error feature
        // on context.Features causes the post-dispatch block to misclassify a terminal 503 or a
        // succeeding fallback target as a mid-stream drop and record a duplicate failure streak.
        private static void ResetUncommittedResponse(HttpContext context)
        {
            if (IsResponseCommitted(context))
            {
                return; // Bytes already flushed: never mutate a committed response.
            }
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Features.Set<IForwarderErrorFeature>(null);
        }

    // The client-abort classification (binding): the five client-side ForwarderError values (or a
    // canceled request token) mean the client went away. Client aborts never retry, never feed the
    // failure streak, and never apply a liveness strike.
    private static bool IsClientAbort(ForwarderError error)
        => error is ForwarderError.RequestCanceled
            or ForwarderError.ResponseBodyCanceled
            or ForwarderError.ResponseBodyClient
            or ForwarderError.RequestBodyCanceled
            or ForwarderError.RequestBodyClient;

    /// <summary>
    /// Client-abort detection for destination-classified MID-STREAM errors (task #96).
    /// Returns true ONLY for ForwarderError.ResponseBodyDestination where the client's
    /// request-aborted token is the evident initiator of the stream break.
    /// </summary>
    private static bool IsClientAbortedDestinationDrop(IForwarderErrorFeature forwarderError, HttpContext context)
    {
        // Deliberately scoped to ResponseBodyDestination: a request-body destination failure is
        // a genuine destination fault (the request body here is a seekable in-memory stream whose
        // reads cannot fail), and every other ForwarderError value keeps its prior semantics.
        if (forwarderError.Error != ForwarderError.ResponseBodyDestination)
        {
            return false;
        }

        // Client still connected ⇒ the destination dropped first; record the failure.
        if (!context.RequestAborted.IsCancellationRequested)
        {
            return false;
        }

        // Walk the exception chain: cancellation evidence (an OperationCanceledException in the
        // chain — the request token or YARP's linked activity token — or a 995/
        // WSA_OPERATION_ABORTED socket code) marks the client as the initiator; any genuine
        // transport-reset evidence wins over the canceled token (D2), preserving the anti-masking
        // invariant that a daemon reset propagating into the request token must still count as a
        // failure. Socket codes are matched via the SocketError enum (D1), so Windows WSA codes
        // and Linux errnos normalize into the same classification.
        var cancellationEvidence = false;
        var resetEvidence = false;
        for (Exception? ex = forwarderError.Exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is OperationCanceledException)
            {
                // Covers TaskCanceledException. The request token is already confirmed canceled
                // above; this is the cancellation that ran on our side of the socket.
                cancellationEvidence = true;
            }
            else if (ex is SocketException se)
            {
                // Peer-side reset (ECONNRESET/ECONNABORTED/network reset/not connected).
                resetEvidence |= se.SocketErrorCode is SocketError.ConnectionReset
                    or SocketError.ConnectionAborted
                    or SocketError.NetworkReset
                    or SocketError.NotConnected;
                // Aborted BY US (995/WSA_OPERATION_ABORTED): our cancellation landed on
                // in-flight I/O — the transport's way of surfacing the cancel.
                cancellationEvidence |= se.SocketErrorCode == SocketError.OperationAborted;
            }
            else if (ex is HttpRequestException)
            {
                resetEvidence = true;
            }
            else if (ex is IOException)
            {
                // An IOException wrapping a SocketException is the transport re-wrapping the
                // socket result — the inner socket code above classifies it (OperationAborted ⇒
                // cancellation evidence, reset family ⇒ reset evidence). A BARE IOException
                // (unexpected EOF, "connection reset by peer") is a genuine destination reset.
                resetEvidence |= ex.InnerException is not SocketException;
            }
        }

        // Null/unknown-shape Exception with a canceled token is conservative (record): YARP always
        // populates the exception for copy failures (D3).
        return cancellationEvidence && !resetEvidence;
    }

    // Session/agent sticky-routing extraction: X-OllamaRouter-Session-Id first, then the
    // X-OllamaRouter-Agent-Id fallback (whitespace trimmed; empty ⇒ absent). The ID is opaque
    // to the router (any string); values longer than 256 chars are ignored with a warning so
    // a hostile header can never bloat the in-memory lease store. Returns null when no
    // (valid) session/agent ID is present.
    private string? TryExtractSessionId(HttpContext context)
    {
        string? sessionId = null;
        var sourceHeader = OllamaReverseProxyConfig.PublicSessionIdHeader;
        if (context.Request.Headers.TryGetValue(OllamaReverseProxyConfig.PublicSessionIdHeader, out var sessionHeader))
        {
            sessionId = sessionHeader.ToString()?.Trim();
        }

        if (string.IsNullOrWhiteSpace(sessionId) &&
            context.Request.Headers.TryGetValue(OllamaReverseProxyConfig.PublicAgentIdHeader, out var agentHeader))
        {
            sessionId = agentHeader.ToString()?.Trim();
            sourceHeader = OllamaReverseProxyConfig.PublicAgentIdHeader;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        if (sessionId!.Length > OllamaReverseProxyConfig.PublicSessionIdMaxLength)
        {
            logger.LogWarning(
                "Ignoring {Header} session ID longer than {MaxLength} characters (routing stateless).",
                sourceHeader, OllamaReverseProxyConfig.PublicSessionIdMaxLength);
            return null;
        }

        return sessionId;
    }

    // Display-only capture of the two public sticky-routing headers as INDEPENDENT raw values
    // (trimmed; empty/whitespace ⇒ null) for the monitoring UI: no 256-char cap, no logging,
    // and unconditional — monitoring must show the ids even where sticky routing itself is not
    // wired (no ISessionAffinityService). Routing/lease semantics live solely in
    // TryExtractSessionId above and are untouched.
    private static void TryExtractSessionAndAgentIds(HttpContext context, out string? sessionId, out string? agentId)
    {
        sessionId = null;
        agentId = null;

        if (context.Request.Headers.TryGetValue(OllamaReverseProxyConfig.PublicSessionIdHeader, out var sessionHeader))
        {
            var raw = sessionHeader.ToString()?.Trim();
            sessionId = string.IsNullOrEmpty(raw) ? null : raw;
        }

        if (context.Request.Headers.TryGetValue(OllamaReverseProxyConfig.PublicAgentIdHeader, out var agentHeader))
        {
            var raw = agentHeader.ToString()?.Trim();
            agentId = string.IsNullOrEmpty(raw) ? null : raw;
        }
    }

    private Task<RoutingTarget> DecideWithSessionAsync(
        int tokenCount, string modelName, int? clientNumCtx, string? sessionId, HttpContext context)
    {
        return sessionId is null
            ? routingDecisionService.DecideAsync(tokenCount, modelName, clientNumCtx, context.RequestAborted)
            : routingDecisionService.DecideAsync(tokenCount, modelName, clientNumCtx, sessionId, context.RequestAborted);
    }

    private async Task<RoutingDecisionResult> DecideDetailedWithSessionAsync(
        int tokenCount, string modelName, int? clientNumCtx, string? sessionId, HttpContext context)
    {
        var result = await routingDecisionService.DecideDetailedAsync(tokenCount, modelName, clientNumCtx, sessionId, context.RequestAborted);
        if (result != null)
        {
            return result;
        }

        var decidedTarget = await DecideWithSessionAsync(tokenCount, modelName, clientNumCtx, sessionId, context);
        return new RoutingDecisionResult(decidedTarget);
    }

    // Location-scoped decision (X-OllamaRouter-Target scope pin): the candidate set is
    // restricted to the allowed TargetLocations before Stage 1 (out-of-scope targets emit no
    // artifacts and can never win; the Cloud pseudo-target and the
    // DispatchToLargestCapacityOnOverflow escape hatch are restricted the same way, so a
    // privacy scope fails with NoAvailableTargetException instead of leaking to ollama.com).
    private async Task<RoutingDecisionResult> DecideDetailedWithSessionScopedAsync(
        int tokenCount, string modelName, int? clientNumCtx, string? sessionId,
        IReadOnlySet<TargetLocation>? allowedLocations, HttpContext context)
    {
        var result = await routingDecisionService.DecideDetailedAsync(
            tokenCount, modelName, clientNumCtx, sessionId, allowedLocations, context.RequestAborted);
        if (result != null)
        {
            return result;
        }

        var decidedTarget = await DecideWithSessionAsync(tokenCount, modelName, clientNumCtx, sessionId, context);
        return new RoutingDecisionResult(decidedTarget);
    }

    // ---- Per-agent Virtual Wallet gate helpers (task #199) --------------------------------

    // The location set excluding TargetLocation.Cloud (the BlockCloud decision scope and the
    // unified scope-intersection baseline).
    private static HashSet<TargetLocation> NonCloudLocations() =>
        Enum.GetValues<TargetLocation>().Where(l => l != TargetLocation.Cloud).ToHashSet();

    // Scope minus Cloud: a null scope (no pin) becomes the explicit non-Cloud set; an
    // already-Cloud-free scope passes through untouched (idempotent — the BlockCloud pin-branch
    // intersection and the unified post-decision intersect may both run for one request).
    private static IReadOnlySet<TargetLocation> WithoutCloud(IReadOnlySet<TargetLocation>? scope) =>
        scope is null
            ? NonCloudLocations()
            : scope.Contains(TargetLocation.Cloud)
                ? scope.Where(l => l != TargetLocation.Cloud).ToHashSet()
                : scope;

    // Wallet-aware decision wrapper (task #199, D5): the five unscoped completion-decision
    // call sites route through the SCOPED overload when BlockCloud stripped Cloud (the
    // decision then qualifies Local/Remote candidates only — graceful degradation); when the
    // wallet gate did not fire (null exclusion) the call is byte-identical to the plain
    // unscoped DecideDetailedWithSessionAsync.
    private Task<RoutingDecisionResult> DecideDetailedWithWalletAsync(
        int tokenCount, string modelName, int? clientNumCtx, string? sessionId,
        IReadOnlySet<TargetLocation>? walletCloudExclusion, HttpContext context) =>
        walletCloudExclusion is null
            ? DecideDetailedWithSessionAsync(tokenCount, modelName, clientNumCtx, sessionId, context)
            : DecideDetailedWithSessionScopedAsync(tokenCount, modelName, clientNumCtx, sessionId, walletCloudExclusion, context);

    // The lowercase wire vocabulary of the wallet evaluation status (task #199 contract):
    // ok | warn | blocked. "unlimited" NEVER appears — unlimited agents are gate-skipped
    // (the evaluation is nulled) and emit no wallet headers at all.
    private static string WalletStatusWire(WalletEvaluationStatus status) => status switch
    {
        WalletEvaluationStatus.Warn => "warn",
        WalletEvaluationStatus.Blocked => "blocked",
        _ => "ok",
    };

    // Formats the X-OllamaRouter-Wallet-Remaining wire value (task #199): invariant-culture
    // F4 USD (e.g. "12.3456") when a governing remaining budget exists; the literal
    // "unlimited" when the agent's policy configures NO caps (RemainingUsd == null —
    // maintainer-confirmed 2026-12-16, option A; matches the wallet family's
    // ok|warn|blocked|unlimited vocabulary of tasks #200/#204).
    private static string FormatWalletRemaining(double? remainingUsd) =>
        remainingUsd is { } remaining
            ? remaining.ToString("F4", CultureInfo.InvariantCulture)
            : "unlimited";

    // The single 429 writer for every wallet blocked path (task #199, D9): the empty
    // {cloud}-pin intersection, the three dead-end sites (decision throw / all-offline gate /
    // dispatch-loop terminal exhaustion), the post-decision "Cloud selected" gate and the
    // reservation race. Sets the wallet header pair (blocked + remaining — idempotent with
    // the eager D6 telemetry, so EVERY 429 uniformly carries the pair and overwrites any
    // earlier ok/warn status value), writes the structured
    // {"error": "agent_budget_exceeded", "message": "...USD remaining..."} body and logs.
    // Callers return immediately: no dispatch, and — for the pre-StartRequest short-circuits
    // — no activity/statistics entry (the failures-are-never-billed semantics).
    private async Task WriteWalletBudgetExceededAsync(HttpContext context, string? agentId)
    {
        // Defensive: every reachable call site ran the wallet gate (which requires the
        // service), so _agentWallet is non-null here. A null service is a total no-op —
        // expressed as a positive guard so the legacy pipeline stays byte-identical.
        if (_agentWallet is not null)
        {
            var status = _agentWallet.GetStatus(agentId);
            var remaining = FormatWalletRemaining(status.RemainingUsd);
            var enforcement = status.Policy?.Enforcement ?? WalletEnforcement.Warn;

            // Pinned wire contract (tests assert substrings, not the full sentence): the message
            // starts with the governing remaining USD + the enforcement name, then appends ONLY
            // the active-cap segments.
            var message = $"Cloud budget exceeded: {remaining} USD remaining; enforcement {enforcement}.";
            if (status.Policy is { } policy)
            {
                if (policy.GlobalLimitUsd is { } globalLimit)
                {
                    message += $", global limit {globalLimit.ToString("F4", CultureInfo.InvariantCulture)} USD";
                }

                if (policy.WindowLimitUsd is { } windowLimit)
                {
                    message += $", window limit {windowLimit.ToString("F4", CultureInfo.InvariantCulture)} USD over {policy.WindowDays?.ToString(CultureInfo.InvariantCulture) ?? "?"} days";
                }
            }

            context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader] = "blocked";
            context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader] = remaining;
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(
                new OllamaErrorResponse("agent_budget_exceeded", message),
                OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse));
            logger.LogWarning(
                "Agent {AgentId} blocked from cloud routing (budget exceeded): {Message}",
                agentId ?? AgentIdentity.UnattributedKey, message);
        }
    }

    // Diagnostics payload for the all-offline 503: enumerates the ENABLED fleet targets
    // in fleet order with their raw (non-TTL) state lowercased and the last probe error.
    // <paramref name="cloudEnabled"/> is false on the pre-dispatch gate (Cloud was NOT
    // available) and true on the dispatch-loop terminal path (every candidate died at
    // runtime AFTER the Cloud relay step was attempted/available).
    private AllOfflineDiagnostics BuildAllOfflineDiagnostics(bool cloudEnabled)
    {
        var entries = targetLiveness.GetEntries() ?? new Dictionary<RoutingTarget, TargetLivenessEntry>();
        var targets = (targetLiveness.GetFleetTargets() ?? Array.Empty<RoutingTarget>())
            .Where(t => targetAvailability.IsEnabled(t))
            .Select(t =>
            {
                var entry = entries.TryGetValue(t, out var found) ? found : default;
                return new OfflineTargetInfo(
                    t.ToString(),
                    entry is null ? "unknown" : entry.State.ToString().ToLowerInvariant(),
                    entry?.LastError);
            })
            .ToList();

        return new AllOfflineDiagnostics(
            "All fleet targets are offline or disabled.",
            targets,
            CloudEnabled: cloudEnabled);
    }

    // Auto-Shrink lease invalidation on liveness TRANSITIONS: the KV cache of a daemon that
    // went offline (or came back online and reloaded its models) is unknown, so no stale
    // expanded bucket may be assigned to a freshly loaded model. The transition is detected
    // against the last state this middleware observed for the target; a null first observation
    // is NOT a transition (the prober may simply have resolved the target for the first time).
    private void ResetLeasesOnLivenessTransition(RoutingTarget target, TargetLivenessState newState)
    {
        if (target == RoutingTarget.Cloud)
        {
            return;
        }

        if (_lastLivenessState.TryGetValue(target, out var previous) && previous != newState)
        {
            if (newState == TargetLivenessState.Offline || previous == TargetLivenessState.Offline)
            {
                logger.LogInformation("Target {Target} liveness transitioned {Previous} -> {New}; resetting its auto-shrink context leases.", target.Value, previous, newState);
                _contextShrinkManager?.ResetTargetLeases(target);
                if (newState == TargetLivenessState.Offline)
                {
                    // The KV cache of a target that just went offline is gone: release every
                    // session/agent lease pinned to it immediately (the decision service's
                    // next turn re-binds the session to a live target) rather than waiting
                    // for the lease TTL to lapse.
                    _sessionAffinity?.InvalidateTarget(target);
                }
            }
        }

        _lastLivenessState[target] = newState;
    }

    private static bool IsCompletionRequest(HttpContext context)
    {
        return context.Request.Method == HttpMethods.Post &&
               (context.Request.Path.StartsWithSegments("/api/chat") ||
                context.Request.Path.StartsWithSegments("/api/generate") ||
                context.Request.Path.StartsWithSegments("/v1/chat/completions") ||
                context.Request.Path.StartsWithSegments("/v1/completions") ||
                context.Request.Path.StartsWithSegments("/api/embed") ||
                context.Request.Path.StartsWithSegments("/api/embeddings") ||
                context.Request.Path.StartsWithSegments("/v1/embeddings"));
    }

    // The pinned-management class: model lifecycle endpoints that are directed at a single
    // daemon (the X-OllamaRouter-Target pin, or the primary target when absent).
    private static bool IsPinnedManagementRequest(HttpContext context)
    {
        return (context.Request.Method == HttpMethods.Post &&
                (context.Request.Path.StartsWithSegments("/api/pull") ||
                 context.Request.Path.StartsWithSegments("/api/push") ||
                 context.Request.Path.StartsWithSegments("/api/create") ||
                 context.Request.Path.StartsWithSegments("/api/copy") ||
                 context.Request.Path.StartsWithSegments("/api/delete"))) ||
               (context.Request.Method == HttpMethods.Delete &&
                context.Request.Path.StartsWithSegments("/api/delete")) ||
               ((context.Request.Method == HttpMethods.Head || context.Request.Method == HttpMethods.Post) &&
                context.Request.Path.StartsWithSegments("/api/blobs"));
    }

    // Pinned-management routing: honor the X-OllamaRouter-Target pin when it names a real,
    // enabled, online/grace target; otherwise fall back to the primary target
    // (GetDefaultHeaderValue — "Local" when present+enabled, else first enabled effective
    // target, else first effective target). The served target is echoed in the response
    // telemetry header X-OllamaRouter-Target. Unlike completions, there is no token parsing,
    // no dynamic DecideAsync and no all-offline gate: a pinned lifecycle request always goes
    // somewhere (YARP will report 502/504 if that daemon is unreachable).
    private async Task RoutePinnedManagementRequestAsync(HttpContext context)
    {
        RoutingTarget? pinned = null;
        if (context.Request.Headers.TryGetValue(OllamaReverseProxyConfig.PublicTargetHeader, out var requestedTargetHeader) &&
            TryParsePinnedTarget(requestedTargetHeader.ToString(), out var pin))
        {
            if (pin.ExactTarget is { } requestedTarget)
            {
                if (requestedTarget == RoutingTarget.Cloud)
                {
                    logger.LogWarning("Pinned target Cloud is not valid for management requests; routing the management request to the primary target.");
                }
                // Task #214: BOTH enablement gates apply to a pinned management request — the
                // targets.json administrative toggle AND the live config Enabled flag (mirrors
                // the completion exact-pin gate): a config-disabled daemon never receives a
                // pinned lifecycle request (it falls through to the primary target below).
                else if (targetAvailability.IsEnabled(requestedTarget) && IsTargetConfigEnabled(requestedTarget))
                {
                    var pinnedState = await targetLiveness.EnsureKnownAsync(requestedTarget, context.RequestAborted);

                    if (IsPinnedTargetRoutable(pinnedState))
                    {
                        pinned = requestedTarget;
                        logger.LogInformation("Pinned management request routed to pinned target: {Target}", pinned);
                    }
                    else
                    {
                        logger.LogWarning("Pinned target {Target} is offline (liveness {State}); routing the management request to the primary target.", requestedTarget, pinnedState);
                    }
                }
                else
                {
                    logger.LogWarning("Pinned target {Target} is disabled; routing the management request to the primary target.", requestedTarget);
                }
            }
            else if (pin.AllowedLocations is { } allowedLocations)
            {
                // Location-scope management routing: the first enabled + routable (online or
                // within the 10 s startup grace) target of an allowed location in declaration
                // order wins; none routable ⇒ the primary target fallback below (with warning).
                // Cloud is a relay with no management concept: a scope containing Cloud simply
                // contributes no management candidate. The response header ALWAYS echoes the
                // concrete target name, never a scope keyword.
                foreach (var t in options.CurrentValue.GetEffectiveTargets(logger))
                {
                    if (!allowedLocations.Contains(TargetLocationClassifier.Classify(t)) ||
                        string.IsNullOrWhiteSpace(t.Name))
                    {
                        continue;
                    }

                    var candidate = (RoutingTarget)t.Name!;
                    // Task #214: a config-disabled in-scope target is skipped alongside the
                    // targets.json-disabled ones (the "disabled or not routable" warning below
                    // covers both cases for the liveness-unroutable ones).
                    if (!t.Enabled || !targetAvailability.IsEnabled(candidate))
                    {
                        continue;
                    }

                    var state = await targetLiveness.EnsureKnownAsync(candidate, context.RequestAborted);
                    if (IsPinnedTargetRoutable(state))
                    {
                        pinned = candidate;
                        logger.LogInformation("Pinned management request with location scope '{Scope}' routed to in-scope target: {Target}", FormatScope(allowedLocations), pinned);
                        break;
                    }

                    logger.LogWarning("In-scope management target {Target} is disabled or not routable (liveness {State}); trying the next in-scope target.", candidate, state);
                }

                if (pinned is null)
                {
                    logger.LogWarning(
                        "Pinned location scope '{Scope}' has no enabled+routable target; routing the management request to the primary target.",
                        FormatScope(allowedLocations));
                }
            }
        }

        var served = pinned ?? (RoutingTarget)GetDefaultHeaderValue();
        context.Request.Headers[OllamaReverseProxyConfig.TargetHeader] = served.ToString();

        // Response telemetry header (mirrors the completion path: set eagerly so it is visible
        // before the response starts, and re-asserted in OnStarting so streamed pull progress
        // responses carry it too).
        context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = served.ToString();
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = served.ToString();
            return Task.CompletedTask;
        });
    }

    // Target capability gate (two call sites, task #214): the requested model must exist in
    // the target's catalog. A KNOWN catalog (non-empty digest) that genuinely lacks the
    // model disqualifies the target — for the completion pipeline that falls the pin back to
    // scoring; for the dispatch loop's SECONDARY failover candidates it skips the candidate
    // (no streak, no liveness effect — the same skip semantics as the protocol-eligibility
    // gate). A degraded lookup (empty/unknown digest, or the probe throwing) is PERMISSIVE:
    // the target is honored, so a capability-discovery outage never blocks a valid pin nor a
    // best-effort failover (task #7 Q4 permissive-unknown policy, maintainer-confirmed for
    // the failover gate in task #214 review Q&A — two-tier pin-gate parity). Cloud is a relay
    // and never probed, so it is exempt; a BLANK model name (unparseable body reaching the
    // failover loop) is permissive — nothing to check against (the pin path never passes
    // blank, so the pin behavior is byte-identical).
    private async Task<bool> IsTargetCapableForModelAsync(RoutingTarget pinned, string modelName, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return true; // nothing to check against: permissive.
        }

        if (pinned == RoutingTarget.Cloud)
        {
            return true;
        }

        OllamaTargetOptions? pinnedOptions = null;
        foreach (var t in options.CurrentValue.GetEffectiveTargets(logger))
        {
            if (string.Equals(t.Name, pinned.Value, StringComparison.OrdinalIgnoreCase))
            {
                pinnedOptions = t;
                break;
            }
        }

        // Non-Ollama targets with an EMPTY declared model roster are permissive (task #61):
        // the synthetic-catalog short-circuit shared with the decision service (a strict
        // roster is served by the catalog cache itself, so the lookup below still applies).
        if (NonOllamaCatalogPolicy.IsPermissive(pinnedOptions))
        {
            return true;
        }

        var pinnedUrl = pinnedOptions?.Url;
        if (string.IsNullOrWhiteSpace(pinnedUrl) || string.Equals(modelName, "unknown", StringComparison.Ordinal))
        {
            return true; // nothing to check against: permissive.
        }

        try
        {
            var exists = await modelCatalogCache.ModelExistsAsync(pinnedUrl, modelName, context.RequestAborted);
            if (exists)
            {
                return true;
            }

            var digest = await modelCatalogCache.GetCurrentDigestAsync(pinnedUrl, context.RequestAborted);
            return string.IsNullOrEmpty(digest); // empty digest ⇒ catalog unknown ⇒ permissive.
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Capability probe failed for {Model} on {Target}; honoring the target (permissive).", modelName, pinned.Value);
            return true;
        }
    }

    // Task #214 (secondary-candidate hardware gate): best-effort capability resolution for a
    // failover candidate — the same discovery chain as TryApplyDynamicContextSizingAsync
    // (catalog digest → /api/show metadata → thresholds → DeriveCapability over the CANDIDATE's
    // own options). Returns null (PERMISSIVE — failover is never blocked on capability
    // discovery) when the model name or the candidate URL is blank, the catalog digest is
    // unknown, or ANY lookup throws; mirrors the decision service's permissive
    // unknown-capability path and the dynamic-sizing skip. A request-aborted cancellation
    // propagates (the outer handler classifies it) — the gate runs BEFORE the trial
    // reservation, so no HalfOpen lease can leak from it.
    private async Task<TargetModelCapability?> TryResolveCandidateCapabilityAsync(
        OllamaTargetOptions targetOptions,
        RoutingTarget candidate,
        string? modelName,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(modelName) || string.IsNullOrWhiteSpace(targetOptions.Url))
        {
            return null;
        }

        try
        {
            var digest = await modelCatalogCache.GetCurrentDigestAsync(targetOptions.Url, context.RequestAborted);
            if (string.IsNullOrEmpty(digest))
            {
                return null; // catalog unknown ⇒ permissive.
            }

            var metadata = await capabilityEngine.GetMetadataAsync(targetOptions.Url, modelName, digest, context.RequestAborted);

            ModelThresholds? thresholds = null;
            options.CurrentValue.Models.TryGetValue(RoutingDecisionService.NormalizeModelName(modelName), out thresholds);

            return capabilityEngine.DeriveCapability(metadata, candidate.Value, targetOptions, thresholds?.Architecture);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Candidate capability probe failed for {Model} on {Target}; failover proceeds permissively.", modelName, candidate.Value);
            return null;
        }
    }

    private async Task RouteAndTrackCompletionRequestAsync(HttpContext context)
    {
        var body = await ReadBodyAsync(context.Request);
        var endpoint = context.Request.Path.Value ?? "/";
        // Inbound protocol family (task #61 dual-path dispatch): classified ONCE per request;
        // each dispatch-loop candidate is then resolved against it — same-protocol pairs take
        // the YARP fast path, cross-protocol pairs the converter path (IChatClient + encoder).
        var protocol = ClassifyRequestProtocol(endpoint);

        // Detach the request body from the client's (network) content stream immediately: the
        // dispatch loop buffers and forwards the body ASYNCHRONOUSLY, and the client is free to
        // dispose its own request content (HttpClient.Dispose on the request) as soon as
        // SendAsync returns. Reading/rewinding the original network stream after that disposal
        // would surface as an ObjectDisposedException, so the body is held in an in-memory
        // stream from the first byte onward. The dynamic-context sizing step below may replace
        // it with a rewritten (but still in-memory) stream.
        var initialBodyBytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(initialBodyBytes);
        context.Request.ContentLength = initialBodyBytes.Length;
        context.Request.Body.Position = 0;

        // The target that actually produced the response (may differ from the decided primary
        // after an uncommitted failover), or the last attempted one on terminal failure.
        RoutingTarget? servedTarget = null;

        // The request's session/agent sticky-routing ID (X-OllamaRouter-Session-Id with the
        // X-OllamaRouter-Agent-Id fallback); null when absent. Used for the Stage-2
        // SessionAffinityBonus + lease rebinding and echoed back in the response telemetry.
        var sessionId = _sessionAffinity is not null ? TryExtractSessionId(context) : null;

        // The request's display-only raw header values for the monitor (X-OllamaRouter-Session-Id
        // and X-OllamaRouter-Agent-Id captured INDEPENDENTLY; trimmed; empty ⇒ null). Never
        // participates in routing — the merged sticky-routing id above keeps its own semantics.
        TryExtractSessionAndAgentIds(context, out var rawSessionId, out var rawAgentId);

        // Fallback display identity (task #106): ONLY when no explicit session/agent header is
        // present — explicit headers always take precedence and never trigger the TCP-table lookup.
        // Display/attribution only: the sticky-routing sessionId above and the response echo keep
        // their explicit-headers-only semantics (two windows of one IDE share a usage aggregate
        // but never a sticky KV-cache lease).
        if (rawSessionId is null && rawAgentId is null && _localClientIdentity is not null)
        {
            var processIdentity = _localClientIdentity.TryResolveClientIdentity(
                context.Connection.RemoteIpAddress, context.Connection.RemotePort, context.Connection.LocalPort);
            if (processIdentity is not null)
            {
                rawSessionId = processIdentity;
                rawAgentId = processIdentity;
            }
        }

        // The target currently holding an in-flight accounting slot (the decided primary);
        // reassigned to the finally-served target after the dispatch loop so a request that
        // fails over Remote→Local is counted against Local, never against an exhausted candidate.
        RoutingTarget? inFlightTarget = null;

        var modelName = "unknown";
        var tokenCount = 0;
        var rawTokenCount = 0;
        string? reasoningEffort = null;
        // Unassigned-safe default: every routing branch below assigns the real decision (the
        // pin branches and the dynamic branch cover all reachable paths); the default value
        // merely satisfies definite-assignment in the branch topology.
        RoutingTarget target = default;
        RoutingDecisionResult? detailedDecision = null;
        // The request's location scope (X-OllamaRouter-Target scope pin), or null when the
        // request is unscooped (no pin, exact pin, or an invalid/unrecognized header). The
        // decision, the all-offline-gate cloud hand-off and the dispatch-loop failover must
        // all respect it: a privacy scope never leaks to an out-of-scope relay.
        IReadOnlySet<TargetLocation>? allowedLocations = null;

        // ---- Per-agent Virtual Wallet gate state (task #199, D3) ------------------------
        // Declared BEFORE the routing try so the post-catch code, the dispatch call and the
        // finally block all see them; the generic catch fallback path leaves them at defaults
        // (the gate is a total no-op when the wallet service is null or the agent is
        // unlimited — walletEvaluation stays null).
        // The pre-flight evaluation result: null = no service / unlimited / gate skipped.
        WalletEvaluation? walletEvaluation = null;
        // Non-null ONLY for BlockCloud + Blocked: the non-Cloud location scope applied to
        // the routing decision / all-offline handoff (graceful Local/Remote fallback).
        IReadOnlySet<TargetLocation>? walletCloudExclusion = null;
        // True for BlockCloud OR StrictBlock + Blocked (the dead-end 429 rule keys off
        // "Cloud was stripped solely because of the wallet budget").
        bool walletCloudStripped = false;
        // The pre-flight estimated cost in USD (reused as the in-flight reservation amount).
        double walletEstimatedCostUsd = 0;
        // The in-flight reservation lease for paid-cloud dispatches (disposed in the finally
        // block immediately after agentStatistics?.Add — see the #197 lease contract).
        WalletReservationLease? walletLease = null;
        // The wallet telemetry wire values (task #199, D7): computed once for the governed
        // agent at the post-decision gate and re-asserted in the OnStarting closure so
        // streamed NDJSON/SSE responses carry the stable values (null for unlimited /
        // no-service agents — they emit nothing).
        string? walletStatusWire = null;
        string? walletRemainingWire = null;
        string? walletWarningWire = null;

        try
        {
            var requestInfo = OllamaRequestParser.ParseCompletionRequest(body);
            modelName = string.IsNullOrEmpty(requestInfo.ModelName) ? "unknown" : requestInfo.ModelName;
            reasoningEffort = requestInfo.ReasoningEffort;

            // Virtual role translation (task #66): a request addressed by one of the FIVE
            // canonical virtual role aliases (case-insensitive) is transparently rewritten to
            // its recommended NATIVE model name BEFORE token estimation, the routing decision,
            // the pin capability gate, context sizing and telemetry — Ollama only ever sees
            // the native name, so roles sharing a model (e.g. AgenticChat / SoftwareArchitect
            // / SeniorDeveloper → qwen3.8:27b) reuse the exact same resident model with ZERO
            // evictions. Permissive: no active matrix / role absent / store null → the name
            // is a literal model name forwarded untouched (a model genuinely named "basic"
            // keeps working when no recommendations are active). All five completion shapes
            // flow through this one method and reuse the translated <c>body</c> string, so the
            // converter path translates for free.
            if (_recommendations is not null &&
                _recommendations.GetRole(modelName) is { Model: { Length: > 0 } roleModel })
            {
                var requestedRole = modelName;
                var translatedBody = OllamaRequestParser.ReplaceModelName(body, roleModel);
                if (!string.Equals(translatedBody, body, StringComparison.Ordinal))
                {
                    // Re-buffer the swapped request body (bytes + ContentLength + Position 0),
                    // mirroring the buffer-swap pattern above.
                    body = translatedBody;
                    var translatedBytes = Encoding.UTF8.GetBytes(translatedBody);
                    context.Request.Body = new MemoryStream(translatedBytes);
                    context.Request.ContentLength = translatedBytes.Length;
                    context.Request.Body.Position = 0;

                    modelName = roleModel;
                    // Echoes the requested virtual role ONLY when a translation happened; the
                    // native name is echoed by X-OllamaRouter-Model (the rewritten modelName).
                    context.Response.Headers[OllamaReverseProxyConfig.TelemetryRoleHeader] = requestedRole;
                    logger.LogInformation(
                        "Virtual role {Role} translated to native model {Model} (role recommendation matrix active).",
                        requestedRole, roleModel);
                }
            }

            rawTokenCount = tokenEstimator.EstimateTokens(requestInfo.ContextParts, modelName)
                + requestInfo.PriorContextTokenCount;
            tokenCount = (int)Math.Ceiling(rawTokenCount * options.CurrentValue.TokenEstimationOverheadFactor);
            // The client's static options.num_ctx (upper-bound preference, never a disqualifier):
            // fed to the routing pipeline's context-fit clamp (plan §2.2) and reused by the
            // dynamic context sizing rewrite below.
            var clientNumCtx = DynamicContextPayloadTransformer.ExtractClientNumCtx(body);

            // ---- Per-agent Virtual Wallet pre-flight (task #199, D4) ---------------------
            // Evaluate the caller's cloud budget BEFORE routing so a blocking enforcement can
            // strip Cloud from the decision scope (BlockCloud: graceful Local/Remote fallback)
            // and the post-decision gate can 429 Cloud selections. UNLIMITED agents (no
            // policy, no "*" wildcard) are observably skipped: the evaluation is nulled, so
            // no gate, no scope change, no reservation and no X-OllamaRouter-Wallet-* headers
            // apply. The estimate is target-agnostic (null targetName = the conservative
            // CLOUD rate — the dispatch target is not decided yet): prompt tokens from the
            // buffered body (~bodyChars / 4, the spec-pinned approximation; post role-
            // translation, pre dynamic-context-sizing by design) and output tokens from the
            // LIVE Wallets:EstimatedOutputTokens (#197 normalizer guarantees >= 1).
            if (_agentWallet is not null)
            {
                walletEstimatedCostUsd = _agentWallet.EstimateLlmCallCost(
                    null,
                    modelName,
                    Math.Max(0, body.Length / 4),
                    options.CurrentValue.Wallets.EstimatedOutputTokens);

                // rawAgentId: the X-OllamaRouter-Agent-Id header value, the process:<Name>
                // local fallback, or null — the wallet service normalizes via
                // AgentIdentity.KeyOf (null → "_unattributed"), aligning with the #179
                // statistics keys.
                var evaluation = _agentWallet.Evaluate(rawAgentId, walletEstimatedCostUsd);
                walletEvaluation = evaluation.Unlimited ? null : evaluation;

                if (walletEvaluation is { Status: WalletEvaluationStatus.Blocked })
                {
                    // Both blocking levels: Cloud is stripped SOLELY because of the wallet
                    // budget (the dead-end 429 rule keys off this flag).
                    walletCloudStripped = true;
                    if (walletEvaluation.Enforcement == WalletEnforcement.BlockCloud)
                    {
                        // Graceful degradation: exclude Cloud from the decision scope so the
                        // decision / all-offline handoff / dispatch loop serve Local/Remote
                        // candidates instead. StrictBlock refuses instead: NO decision-scope
                        // change here — its Cloud selections 429 at the post-decision gate.
                        walletCloudExclusion = NonCloudLocations();
                    }

                    logger.LogWarning(
                        "Agent {AgentId} cloud budget exceeded (estimate {Estimated:F4} USD, remaining {Remaining} USD, enforcement {Enforcement}); Cloud routing restricted for this request.",
                        walletEvaluation.AgentId,
                        walletEstimatedCostUsd,
                        FormatWalletRemaining(walletEvaluation.RemainingUsd),
                        walletEvaluation.Enforcement);
                }
                else if (walletEvaluation is { Status: WalletEvaluationStatus.Warn })
                {
                    // Warn is cost visibility only — traffic proceeds unchanged; the warning
                    // header is emitted with the telemetry block at the post-decision gate.
                    logger.LogWarning(
                        "Agent {AgentId} cloud budget exceeded (estimate {Estimated:F4} USD, remaining {Remaining} USD, enforcement {Enforcement}); routing proceeds with a wallet warning.",
                        walletEvaluation.AgentId,
                        walletEstimatedCostUsd,
                        FormatWalletRemaining(walletEvaluation.RemainingUsd),
                        walletEvaluation.Enforcement);
                }
            }

            if (context.Request.Headers.TryGetValue(OllamaReverseProxyConfig.PublicTargetHeader, out var requestedTargetHeader) &&
                TryParsePinnedTarget(requestedTargetHeader.ToString(), out var requestedPin))
            {
                if (requestedPin.ExactTarget is { } requestedTarget)
                {
                    // Two independent enablement gates for a pinned completion:
                    // 1. targetAvailability (the state-file targets.json administrative toggle),
                    // 2. the LIVE config Enabled flag (OllamaTargetOptions.Enabled) — checked
                    //    here (not only in the decision service) because an exact pin bypasses
                    //    DecideAsync; a Setup-API (task #19) disable must take effect on the very
                    //    next pinned request without a restart.
                    // For Cloud exact pin, require both CloudOverflow.Enabled and the Cloud
                    // administrative toggle (do not reject solely because no model is configured).
                    var pinEnabled = requestedTarget == RoutingTarget.Cloud
                        ? options.CurrentValue.CloudOverflow.Enabled && targetAvailability.IsEnabled(RoutingTarget.Cloud)
                        : targetAvailability.IsEnabled(requestedTarget) && IsTargetConfigEnabled(requestedTarget);
                    if (pinEnabled)
                    {
                        // Pinned-target liveness gate: never forward to a dead daemon. Cloud is a
                        // relay (never probed); fleet targets are probed on demand (bounded at
                        // the 1.5 s probe timeout) before being trusted.
                        var pinnedState = requestedTarget == RoutingTarget.Cloud
                            ? TargetLivenessState.Online
                            : await targetLiveness.EnsureKnownAsync(requestedTarget, context.RequestAborted);

                        if (IsPinnedTargetRoutable(pinnedState))
                        {
                            // Pinned-target capability gate: the model must exist on the target.
                            // A known catalog lacking the model falls back to scoring; a degraded
                            // lookup (empty digest / probe failure) is permissive (honored).
                            if (await IsTargetCapableForModelAsync(requestedTarget, modelName, context))
                            {
                                target = requestedTarget;
                                detailedDecision = new RoutingDecisionResult(target);
                                logger.LogInformation("Routing target explicitly pinned via request header: {Target}", target);
                                // Session stickiness (Q1 resolution): an HONORED pin explicitly
                                // sets/refreshes the session lease to the pinned target, so the
                                // caller's subsequent NON-pinned turns stay sticky on it. (Cloud
                                // pins are never leased: SetAffinity ignores the pseudo-target.)
                                if (sessionId is not null)
                                {
                                    _sessionAffinity?.SetAffinity(sessionId, target);
                                }
                            }
                            else
                            {
                                logger.LogWarning("Pinned target {Target} does not host model {Model}; falling back to dynamic routing.", requestedTarget, modelName);
                                // Task #214: refresh fleet liveness before the fallback decision
                                // (mirrors every other dynamic path) so a healthy target whose
                                // 15 s Online TTL merely lapsed is not disqualified as offline.
                                await RefreshFleetLivenessAsync(context.RequestAborted);
                                detailedDecision = await DecideDetailedWithWalletAsync(tokenCount, modelName, clientNumCtx, sessionId, walletCloudExclusion, context);
                                target = detailedDecision.Target;
                            }
                        }
                        else
                        {
                            logger.LogWarning("Requested target {Target} is offline (liveness {State}). Falling back to dynamic routing.", requestedTarget, pinnedState);
                            // Task #214: refresh fleet liveness before the fallback decision
                            // (mirrors every other dynamic path) so a healthy target whose
                            // 15 s Online TTL merely lapsed is not disqualified as offline.
                            await RefreshFleetLivenessAsync(context.RequestAborted);
                            detailedDecision = await DecideDetailedWithWalletAsync(tokenCount, modelName, clientNumCtx, sessionId, walletCloudExclusion, context);
                            target = detailedDecision.Target;
                        }
                    }
                    else
                    {
                        logger.LogWarning("Requested target {Target} is disabled. Falling back to dynamic routing.", requestedTarget);
                        // Task #214: refresh fleet liveness before the fallback decision
                        // (mirrors every other dynamic path) so a healthy target whose
                        // 15 s Online TTL merely lapsed is not disqualified as offline.
                        await RefreshFleetLivenessAsync(context.RequestAborted);
                        detailedDecision = await DecideDetailedWithWalletAsync(tokenCount, modelName, clientNumCtx, sessionId, walletCloudExclusion, context);
                        target = detailedDecision.Target;
                    }
                }
                else if (requestedPin.AllowedLocations is { } pinLocations)
                {
                    // Location-scope pin: a pure candidate filter (no exact-name liveness or
                    // capability gate — the decision service's own Stage-1 checks qualify the
                    // chosen in-scope target). A {Cloud}-only scope with Cloud Overflow
                    // unavailable mirrors today's pinned-Cloud behavior: warn + unscooped
                    // dynamic routing (NOT a hard 503).
                    if (pinLocations.Count == 1 && pinLocations.Contains(TargetLocation.Cloud) &&
                        !IsCloudOverflowAvailable(modelName))
                    {
                        logger.LogWarning(
                            "Requested location scope 'cloud' cannot be honored: Cloud Overflow is unavailable; falling back to unscooped dynamic routing.");
                        allowedLocations = null;
                    }
                    else
                    {
                        allowedLocations = pinLocations;

                        // Wallet BlockCloud (task #199, D5): intersect the client's pin scope
                        // with the non-Cloud set — a budget-blocked agent never reaches Cloud,
                        // not even an explicitly pinned one.
                        if (walletCloudExclusion is not null)
                        {
                            allowedLocations = pinLocations.Intersect(walletCloudExclusion).ToHashSet();
                            if (allowedLocations.Count == 0)
                            {
                                // The client pinned {cloud} ONLY (Cloud is viable here — the
                                // unscooped-fallback branch above did not fire) and Cloud was
                                // stripped solely by the wallet budget: no in-scope candidate
                                // can serve → the dead-end 429 BEFORE any decision/dispatch.
                                await WriteWalletBudgetExceededAsync(context, rawAgentId);
                                return;
                            }
                        }
                    }
                }

                if (allowedLocations is not null)
                {
                    // Scoped dynamic routing: refresh fleet liveness (a scope pin must not
                    // route onto a merely-stale-online target), then decide with the scope as
                    // a Stage-1 candidate filter. NO explicit SetAffinity here (Q5b): only the
                    // decision service's final-winner lease write applies.
                    await RefreshFleetLivenessAsync(context.RequestAborted);
                    detailedDecision = await DecideDetailedWithSessionScopedAsync(tokenCount, modelName, clientNumCtx, sessionId, allowedLocations, context);
                    target = detailedDecision.Target;
                }
                else if (detailedDecision is null)
                {
                    // Dynamic routing: refresh every enabled target's TTL-aware liveness verdict first
                    // (see RefreshFleetLivenessAsync) so a healthy target whose Online verdict merely
                    // lapsed between re-probe ticks is not disqualified as offline and misrouted.
                    await RefreshFleetLivenessAsync(context.RequestAborted);
                    detailedDecision = await DecideDetailedWithWalletAsync(tokenCount, modelName, clientNumCtx, sessionId, walletCloudExclusion, context);
                    target = detailedDecision.Target;
                }
            }
            else
            {
                // Dynamic routing: refresh every enabled target's TTL-aware liveness verdict first
                // (see RefreshFleetLivenessAsync) so a healthy target whose Online verdict merely
                // lapsed between re-probe ticks is not disqualified as offline and misrouted.
                await RefreshFleetLivenessAsync(context.RequestAborted);
                detailedDecision = await DecideDetailedWithWalletAsync(tokenCount, modelName, clientNumCtx, sessionId, walletCloudExclusion, context);
                target = detailedDecision.Target;
            }

            logger.LogInformation("{ModelName} - Tokens: {TokenCount} => {Target}", modelName, tokenCount, target);
        }
        catch (NoAvailableTargetException ex)
        {
            // Wallet dead-end rule (task #199, Site A): Cloud WOULD have served this request
            // (it is viable) but was stripped SOLELY by the BlockCloud wallet budget and no
            // in-scope local/remote candidate can — the 429 preempts the 503 diagnostics (a
            // client that tops up its budget retries successfully). When Cloud was NOT viable
            // the wallet is not the cause: the existing diagnostics paths stand unchanged.
            if (walletCloudExclusion is not null && IsCloudOverflowAvailable(modelName))
            {
                await WriteWalletBudgetExceededAsync(context, rawAgentId);
                return;
            }

            logger.LogWarning(ex, "No target could handle the request: {Message}", ex.Message);

            // All-fleet-dead fast path: the routability check inside DecideAsync disqualifies
            // every OFFLINE target (stage 2), so when the WHOLE fleet is offline the decision
            // throws BEFORE the post-decision all-offline gate below can run. Handle the
            // all-dead case HERE so the client gets the rich diagnostics payload (targets[] with
            // per-target states) instead of a bare 503. (When Cloud Overflow is available it is
            // already a ranked candidate in DecideAsync and is returned as the decision — this
            // throw only fires when Cloud is disabled/unavailable, so the cloudEnabled flag here
            // is false by construction.)
            // Force a fresh on-demand probe of each enabled target (the post-decision gate's
            // EnsureKnownAsync pattern) so the all-dead verdict reflects a hard kill even when
            // the background re-prober has not yet caught up; then emit the rich diagnostics.
            foreach (var fleetTarget in targetLiveness.GetFleetTargets())
            {
                if (!targetAvailability.IsEnabled(fleetTarget))
                {
                    continue;
                }

                try
                {
                    await targetLiveness.EnsureKnownAsync(fleetTarget, context.RequestAborted);
                }
                catch
                {
                    // Best-effort: a probe failure leaves the prior state (still an offline signal).
                }
            }

            if (IsFleetAllOffline())
            {
                logger.LogWarning("All fleet targets are offline or disabled and Cloud Overflow is unavailable; returning 503 with diagnostics for {ModelName}.", modelName);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(
                    BuildAllOfflineDiagnostics(cloudEnabled: false),
                    OllamaRouterJsonSerializerContext.Default.AllOfflineDiagnostics));
                return;
            }

            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new OllamaErrorResponse(ex.Message), OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse));
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error while inspecting the request. Falling back to default routing.");
            var fallback = GetFallbackHeaderValue();
            if (fallback is null)
            {
                logger.LogWarning("No enabled routing target available for fallback.");
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new OllamaErrorResponse("No enabled routing target is available."), OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse));
                return;
            }

            target = (RoutingTarget)fallback;
        }

        // Wallet BlockCloud (task #199, D5): normalize the handoff + failover scope to
        // exclude Cloud — (a) the all-offline handoff below skips Cloud (the gate's else
        // branch fires the wallet dead-end 429 when Cloud was otherwise viable) and
        // (b) the dispatch loop's cloudAvailable gate suppresses the terminal Cloud relay
        // tail and filters out-of-scope configured-Cloud failover candidates. StrictBlock
        // intentionally keeps the handoff scope intact: its all-offline Cloud handoff is
        // the "Cloud needed" case the post-decision gate converts into a 429 (StrictBlock
        // refuses instead of degrading); its LOOP scope is stripped at the dispatch call.
        if (walletCloudExclusion is not null)
        {
            allowedLocations = WithoutCloud(allowedLocations);
        }

        // All-offline gate (completion requests only): runs AFTER the pinned/dynamic decision
        // is resolved (and a final on-demand probe of the chosen fleet target, bounded at the
        // 1.5 s probe timeout) and BEFORE the target header, response telemetry headers and
        // activity statistics — the 503 path performs no forwarding and records nothing.
        // Cloud is a relay and is never gated by liveness (the Q4-A resolution: hand off to
        // Cloud whenever Cloud is available, regardless of relay-target liveness).
        if (target != RoutingTarget.Cloud)
        {
            var preDispatchState = await targetLiveness.EnsureKnownAsync(target, context.RequestAborted);
            ResetLeasesOnLivenessTransition(target, preDispatchState);

            if (IsFleetAllOffline())
            {
                // A location scope that excludes Cloud must never hand off to the Cloud relay:
                // when the in-scope fleet cannot serve, the existing 503 diagnostics fire
                // instead (a privacy scope never silently leaks to ollama.com).
                if (IsCloudOverflowAvailable(modelName) &&
                    (allowedLocations is null || allowedLocations.Contains(TargetLocation.Cloud)))
                {
                    logger.LogWarning("All fleet targets are offline; handing {ModelName} off to Cloud Overflow.", modelName);
                    target = RoutingTarget.Cloud;
                }
                else
                {
                    // Wallet dead-end rule (task #199, Site B): the Cloud handoff was
                    // suppressed by the stripped scope — when Cloud WOULD have served and
                    // Cloud was stripped solely by the wallet budget, the 429 preempts the
                    // 503 diagnostics.
                    if (walletCloudExclusion is not null && IsCloudOverflowAvailable(modelName))
                    {
                        await WriteWalletBudgetExceededAsync(context, rawAgentId);
                        return;
                    }

                    logger.LogWarning("All fleet targets are offline or disabled and Cloud Overflow is unavailable; returning 503 for {ModelName}.", modelName);
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(JsonSerializer.Serialize(
                        BuildAllOfflineDiagnostics(cloudEnabled: false),
                        OllamaRouterJsonSerializerContext.Default.AllOfflineDiagnostics));
                    return;
                }
            }
        }

        // ---- Per-agent Virtual Wallet post-decision gate (task #199, D6) ------------------
        // Runs after the all-offline gate and BEFORE the target header / telemetry / activity
        // registration: every 429 short-circuit here (and the pin-branch / dead-end guards
        // above) precedes activityMonitor.StartRequest, so a 429 records no activity or
        // statistics entry and never dispatches (failures are never billed).
        if (walletEvaluation is not null)
        {
            // W3 — "Cloud selected/needed": an honored exact Cloud / configured-Cloud pin (both
            // blocking levels), a StrictBlock dynamic decision winner on Cloud, or a StrictBlock
            // all-offline handoff. BlockCloud can no longer select Cloud here (its decision,
            // handoff and loop scopes are stripped), so this fires only for honored Cloud pins.
            if (walletEvaluation.Status == WalletEvaluationStatus.Blocked &&
                (target == RoutingTarget.Cloud ||
                 MonitorEndpointsExtensions.IsPaidCloudTarget(target, options.CurrentValue.GetEffectiveTargets())))
            {
                await WriteWalletBudgetExceededAsync(context, rawAgentId);
                return;
            }

            // Telemetry (D7): the status/remaining pair for EVERY governed agent, eagerly here
            // and re-asserted in the OnStarting closure below; the Warning header ONLY under
            // Warn enforcement (Blocked carries the 429/blocked status signal instead —
            // including BlockCloud fallback requests served locally).
            walletStatusWire = WalletStatusWire(walletEvaluation.Status);
            walletRemainingWire = FormatWalletRemaining(walletEvaluation.RemainingUsd);
            context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader] = walletStatusWire;
            context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader] = walletRemainingWire;
            if (walletEvaluation.Status == WalletEvaluationStatus.Warn)
            {
                walletWarningWire = $"Cloud budget exceeded: {FormatWalletRemaining(walletEvaluation.RemainingUsd)} USD remaining.";
                context.Response.Headers[OllamaReverseProxyConfig.WalletWarningHeader] = walletWarningWire;
            }

            // In-flight reservation (D10): a paid-cloud dispatch holds the pre-flight estimate
            // so parallel requests cannot overdraft the cap. Warn always accepts (the lease is
            // tracked for in-flight telemetry); a false under blocking enforcement means a
            // concurrent request drained the budget between pre-flight and dispatch → 429.
            if (target == RoutingTarget.Cloud ||
                MonitorEndpointsExtensions.IsPaidCloudTarget(target, options.CurrentValue.GetEffectiveTargets()))
            {
                if (!_agentWallet!.TryReserveCloudBudget(rawAgentId, walletEstimatedCostUsd, out var lease))
                {
                    await WriteWalletBudgetExceededAsync(context, rawAgentId);
                    return;
                }

                walletLease = lease;
            }
        }

        context.Request.Headers[OllamaReverseProxyConfig.TargetHeader] = MapTargetToHeader(target);

        int? injectedNumCtx = null;
        string? sizedBody = null;

        if (detailedDecision is { IsFallback: true, TargetCMax: not null } && target != RoutingTarget.Cloud && detailedDecision.Target == target)
        {
            var cMax = detailedDecision.TargetCMax.Value;
            var warning = $"Requested {tokenCount} exceeds capacity {cMax}; clamped to ceiling.";
            context.Response.Headers[OllamaReverseProxyConfig.FallbackHeader] = detailedDecision.FallbackStrategy ?? "LargestCapacityOverflow";
            context.Response.Headers[OllamaReverseProxyConfig.ContextWarningHeader] = warning;
            context.Items[OllamaReverseProxyConfig.FallbackHeader] = detailedDecision.FallbackStrategy ?? "LargestCapacityOverflow";
            context.Items[OllamaReverseProxyConfig.ContextWarningHeader] = warning;

            var (rewrittenBody, injectedNum) = DynamicContextPayloadTransformer.ApplyExplicitNumCtx(body, cMax);
            injectedNumCtx = injectedNum ?? cMax;
            sizedBody = rewrittenBody;
            var rewrittenBytes = Encoding.UTF8.GetBytes(rewrittenBody);
            context.Request.Body = new MemoryStream(rewrittenBytes);
            context.Request.ContentLength = rewrittenBytes.Length;
            context.Request.Body.Position = 0;
        }
        else if (target != RoutingTarget.Cloud)
        {
            // Non-Ollama targets have no num_ctx semantics and no /api/tags: skip the sizing
            // pass entirely (task #61) — the body goes to the dispatch loop unmodified (no
            // wasted catalog probe either). Null options (unknown target) keeps the legacy
            // behavior byte-identical.
            var sizingTargetOptions = FindTargetOptions(target.Value);
            if (sizingTargetOptions is null || sizingTargetOptions.Type == TargetType.Ollama)
            {
                (injectedNumCtx, sizedBody) = await TryApplyDynamicContextSizingAsync(context, target, modelName, tokenCount, body);
            }
        }

        var contextModeHeader = context.Response.Headers.ContainsKey(OllamaReverseProxyConfig.TelemetryContextModeHeader)
            ? context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextModeHeader].ToString()
            : null;
        if (sizedBody is not null)
        {
            body = sizedBody; // Record the payload actually sent to the target.
        }

        // Response telemetry headers: the target header tracks the FINALLY-SERVED target —
        // after an uncommitted failover the dispatch loop may have served a different target
        // than the decided primary, so `telemetryTarget` is updated below when the response
        // had not yet been committed. `telemetryTarget` (not `target`) is captured by the
        // OnStarting closure so streamed responses (NDJSON/SSE) re-assert the served target
        // before the first body byte.
        var telemetryTarget = target;
        // Share the CURRENTLY-ATTEMPTED target with the OnStarting closure below. The dispatch
        // loop updates this slot before each candidate's forward, so when a successful fallback
        // commits the response MID-loop (YARP flushes headers → OnStarting fires inside that
        // SendAsync), the closure reads the SERVED target — not the decided primary captured at
        // registration. Without this, a streamed uncommitted-failover response carries the stale
        // primary header (the outer post-dispatch update is skipped once the response committed).
        context.Items[CurrentServedTargetKey] = target;
        // Dispatch-mode telemetry (task #61): the eager value reflects the DECIDED primary's
        // resolved path; the dispatch loop re-asserts it per candidate and the OnStarting
        // closure below re-emits the SERVED value, so a failover that changes the protocol
        // pair (e.g. YARP OpenAI target dies, converter Ollama target serves) reports the
        // path actually used.
        var decidedDispatchMode = ResolveDispatchMode(protocol, FindTargetOptions(target.Value));
        context.Items[CurrentServedDispatchModeKey] = decidedDispatchMode;
        context.Response.Headers[OllamaReverseProxyConfig.DispatchModeHeader] = decidedDispatchMode;
        context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = telemetryTarget.ToString();
        context.Response.Headers[OllamaReverseProxyConfig.TelemetryModelHeader] = modelName;
        context.Response.Headers[OllamaReverseProxyConfig.TelemetryEstimatedTokensHeader] = tokenCount.ToString();
        if (sessionId is not null)
        {
            // Echo the recognized session/agent ID back (telemetry + client bookkeeping), both
            // eagerly and re-asserted in the OnStarting closure so streamed NDJSON/SSE
            // responses carry it too.
            context.Response.Headers[OllamaReverseProxyConfig.PublicSessionIdHeader] = sessionId;
        }
        if (injectedNumCtx.HasValue)
        {
            context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextSizeHeader] = injectedNumCtx.Value.ToString();
        }

        context.Items[CurrentContextSizeKey] = injectedNumCtx;
        context.Items[CurrentContextModeKey] = contextModeHeader;
        context.Items[ClearContextHeadersKey] = target == RoutingTarget.Cloud;

        context.Response.OnStarting(() =>
        {
            var effectiveServed = context.Items[CurrentServedTargetKey] as RoutingTarget? ?? telemetryTarget;
            context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = effectiveServed.ToString();
            context.Response.Headers[OllamaReverseProxyConfig.TelemetryModelHeader] = modelName;
            context.Response.Headers[OllamaReverseProxyConfig.TelemetryEstimatedTokensHeader] = tokenCount.ToString();
            if (context.Items[CurrentServedDispatchModeKey] is string servedDispatchMode)
            {
                context.Response.Headers[OllamaReverseProxyConfig.DispatchModeHeader] = servedDispatchMode;
            }
            if (sessionId is not null)
            {
                context.Response.Headers[OllamaReverseProxyConfig.PublicSessionIdHeader] = sessionId;
            }
            if (walletStatusWire is not null)
            {
                // Wallet telemetry re-assert (task #199, D7): the stable wire values captured
                // from the pre-flight evaluation — streamed NDJSON/SSE responses carry the
                // status/remaining pair (and the Warn-only warning header) before the first
                // body byte, mirroring the eager post-decision-gate assignment.
                context.Response.Headers[OllamaReverseProxyConfig.WalletStatusHeader] = walletStatusWire;
            }
            if (walletRemainingWire is not null)
            {
                context.Response.Headers[OllamaReverseProxyConfig.WalletRemainingHeader] = walletRemainingWire;
            }
            if (walletWarningWire is not null)
            {
                context.Response.Headers[OllamaReverseProxyConfig.WalletWarningHeader] = walletWarningWire;
            }
            var clearContextHeaders = effectiveServed == RoutingTarget.Cloud || context.Items[ClearContextHeadersKey] is true;
            if (clearContextHeaders)
            {
                context.Response.Headers.Remove(OllamaReverseProxyConfig.FallbackHeader);
                context.Response.Headers.Remove(OllamaReverseProxyConfig.ContextWarningHeader);
                context.Response.Headers.Remove(OllamaReverseProxyConfig.TelemetryContextSizeHeader);
                context.Response.Headers.Remove(OllamaReverseProxyConfig.TelemetryContextModeHeader);
            }
            else
            {
                var effectiveContextSize = context.Items.TryGetValue(CurrentContextSizeKey, out var sizeObj) && sizeObj is int s
                    ? (int?)s
                    : injectedNumCtx;
                var effectiveContextMode = context.Items.TryGetValue(CurrentContextModeKey, out var modeObj) && modeObj is string m
                    ? m
                    : contextModeHeader;

                if (effectiveContextSize.HasValue)
                {
                    context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextSizeHeader] = effectiveContextSize.Value.ToString();
                }
                if (effectiveContextMode is not null)
                {
                    context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextModeHeader] = effectiveContextMode;
                }
                if (context.Items[OllamaReverseProxyConfig.FallbackHeader] is string fallback)
                {
                    context.Response.Headers[OllamaReverseProxyConfig.FallbackHeader] = fallback;
                }
                if (context.Items[OllamaReverseProxyConfig.ContextWarningHeader] is string contextWarning)
                {
                    context.Response.Headers[OllamaReverseProxyConfig.ContextWarningHeader] = contextWarning;
                }
            }

            return Task.CompletedTask;
        });

        var originalBody = context.Response.Body;
        var capturingStream = new ResponseCapturingStream(originalBody);
        context.Response.Body = capturingStream;
        // Expose the capturing stream so IsResponseCommitted can read its commit guard even
        // after the response body has been re-assigned (YARP's DisableBuffering) or in the
        // test host, where the capturing stream is the response body.
        context.Items[CapturingStreamKey] = capturingStream;

        // In-flight accounting (Cloud is a relay and is never counted): exactly one
        // increment per real dispatch; the matching decrement lives in the finally block
        // below, keyed on the finally-served target.
        if (target != RoutingTarget.Cloud)
        {
            inFlightTarget = target;
            executionTracker.IncrementInFlight(target);
        }

        var requestId = activityMonitor.StartRequest(target, modelName, tokenCount, reasoningEffort, rawSessionId, rawAgentId);
        var stopwatch = Stopwatch.StartNew();
        var success = false;
        var isClientAborted = false;

        try
        {
            // Middleware-owned dispatch loop (Phase 3): forward the buffered body to the
            // decided primary and, on uncommitted failure, rewind the body and fail over to
            // the next eligible candidate (then the terminal Cloud relay step). Replaces the
            // previous `await next(context)` YARP hand-off for completion requests; the
            // forwarder sets the same IForwarderErrorFeature on context.Features that YARP
            // did, so the response-completeness / token-extraction logic below is unchanged.
            // Wallet (task #199): when Cloud was stripped solely by the wallet budget the
            // loop scope is normalized to non-Cloud (idempotent for BlockCloud — already
            // stripped at the unified intersect; the load-bearing strip for StrictBlock, whose
            // handoff scope stays intact on purpose) and the dead-end 429 rule is armed.
            void SwapInFlightTarget(RoutingTarget attemptingTarget)
            {
                if (attemptingTarget == inFlightTarget)
                {
                    return;
                }
                if (inFlightTarget is { } previous)
                {
                    executionTracker.DecrementInFlight(previous);
                }
                if (attemptingTarget != RoutingTarget.Cloud)
                {
                    executionTracker.IncrementInFlight(attemptingTarget);
                    inFlightTarget = attemptingTarget;
                }
                else
                {
                    inFlightTarget = null;
                }
            }

            (servedTarget, body) = await DispatchLoopAsync(
                context, body, target, protocol,
                walletCloudStripped ? WithoutCloud(allowedLocations) : allowedLocations,
                walletCloudStripped, rawAgentId,
                onAttemptStarting: SwapInFlightTarget);
            if (servedTarget is not null && servedTarget != target && !context.Response.HasStarted)
            {
                // Telemetry failover-correctness: the dispatch loop served a DIFFERENT target
                // than the decided primary (an uncommitted failover — the first attempt died
                // before any byte was written) and the response had not been committed yet,
                // so the telemetry target header reports the served target. The OnStarting
                // closure reads the updated telemetryTarget when it fires; if the response
                // WAS committed, mid-stream failover is impossible (HTTP forbids switching
                // targets) and the decided-target value stands (already flushed).
                telemetryTarget = servedTarget.Value;
                context.Response.Headers[OllamaReverseProxyConfig.PublicTargetHeader] = telemetryTarget.ToString();
                if (telemetryTarget == RoutingTarget.Cloud || context.Items[ClearContextHeadersKey] is true)
                {
                    context.Response.Headers.Remove(OllamaReverseProxyConfig.FallbackHeader);
                    context.Response.Headers.Remove(OllamaReverseProxyConfig.ContextWarningHeader);
                    context.Response.Headers.Remove(OllamaReverseProxyConfig.TelemetryContextSizeHeader);
                    context.Response.Headers.Remove(OllamaReverseProxyConfig.TelemetryContextModeHeader);
                }
                else if (context.Items.TryGetValue(CurrentContextSizeKey, out var servedSizeObj) && servedSizeObj is int servedSize)
                {
                    context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextSizeHeader] = servedSize.ToString();
                    if (context.Items.TryGetValue(CurrentContextModeKey, out var servedModeObj) && servedModeObj is string servedMode)
                    {
                        context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextModeHeader] = servedMode;
                    }
                }
            }
            if (servedTarget is not null && servedTarget != inFlightTarget)
            {
                // Reassign in-flight accounting to the finally-served target (binding §7):
                // a failover Remote→Local is counted against Local, never against the
                // exhausted candidate that produced the uncommitted failure.
                if (inFlightTarget is { } inFlight)
                {
                    executionTracker.DecrementInFlight(inFlight);
                }
                if (servedTarget != RoutingTarget.Cloud)
                {
                    executionTracker.IncrementInFlight(servedTarget.Value);
                    inFlightTarget = servedTarget;
                }
                else
                {
                    inFlightTarget = null; // Cloud is a relay; never counted in-flight.
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            isClientAborted = true;
            servedTarget ??= target;
        }
        finally
        {
            stopwatch.Stop();
            context.Response.Body = originalBody;

            // In-flight accounting is keyed on the finally-served target (or null if the
            // request was served through the Cloud relay, which is never counted).
            if (inFlightTarget is { } inFlightDecrement)
            {
                executionTracker.DecrementInFlight(inFlightDecrement);
            }

            isClientAborted = isClientAborted || context.RequestAborted.IsCancellationRequested;

            var forwarderError = context.Features.Get<IForwarderErrorFeature>();
            if (forwarderError is not null && IsClientAbort(forwarderError.Error))
            {
                isClientAborted = true;
            }



            var (actualPromptTokens, actualCachedInputTokens, actualResponseTokens) = TryExtractActualTokens(capturingStream.CapturedTail);
            var isStreamCompleted = IsResponseComplete(context, capturingStream.CapturedTail, actualResponseTokens);

            var isInterrupted = !isStreamCompleted;
            success = context.Response.StatusCode < 400 && !isInterrupted;

            // Mid-stream failure (§7): the response had already started (bytes committed) and
            // then ended in a forwarder error. Do NOT loop — increment the served target's
            // failure streak so the next request avoids a flapping target. Client aborts
            // (isClientAborted) never feed streaks, and a complete HTTP error response from an
            // alive daemon (headers flushed, stream intact) never does either (Q4: streaks
            // track transport reliability only — only a transport-level uncommitted failure or
            // a mid-stream drop counts).
            //
            // The client-abort gate below keys off the authoritative ForwarderError value
            // rather than the request token: a destination-side drop (ForwarderError =
            // ResponseBody/RequestBody Destination) is the daemon resetting the connection
            // mid-stream, and that same reset can propagate to cancel the router's request
            // token, which would otherwise misclassify the daemon drop as a client abort and
            // suppress the streak. Only a genuinely client-initiated cancellation suppresses it.
            //
            // Task #96 addendum: ResponseBodyDestination is ADDITIONALLY treated as client-
            // initiated when the request token is canceled AND the exception chain evidences a
            // cancellation-side break (OperationCanceledException/TaskCanceledException, or
            // SocketException(995/WSA_OPERATION_ABORTED) — a client disconnect / client timeout
            // racing YARP's activity timeout); genuine reset evidence in the chain always wins
            // (record the failure).
            var midStreamClientAbort = isClientAborted
                && (forwarderError is null
                    || IsClientAbort(forwarderError.Error)
                    || IsClientAbortedDestinationDrop(forwarderError, context));
            if (servedTarget is { } midStreamTarget
                && forwarderError is not null
                && forwarderError.Error != ForwarderError.None
                && IsResponseCommitted(context))
            {
                var streakTarget = context.Items[CurrentServedTrackingTargetKey] is RoutingTarget tracked
                    ? tracked
                    : midStreamTarget;
                if (midStreamClientAbort)
                {
                    logger.LogWarning(
                        "Target {Target} response stream canceled by client disconnect; suppressing failure streak.",
                        streakTarget);
                }
                else
                {
                    logger.LogWarning(forwarderError.Exception,
                        "Target {Target} dropped the response stream mid-stream ({Error}); recording failure streak.",
                        streakTarget, forwarderError.Error);
                    streakTracker.RecordFailure(streakTarget);
                }
            }

            var recordedStatusCode = context.Response.StatusCode;
            if (context.Response.StatusCode < 400 && isInterrupted)
            {
                recordedStatusCode = isClientAborted ? 499 : StatusCodes.Status502BadGateway;
            }

            var entry = new ActivityLogEntry(
                DateTimeOffset.UtcNow,
                servedTarget ?? target,
                modelName,
                tokenCount,
                actualPromptTokens,
                actualResponseTokens,
                stopwatch.ElapsedMilliseconds,
                recordedStatusCode,
                success,
                rawTokenCount,
                reasoningEffort,
                rawSessionId,
                rawAgentId,
                actualCachedInputTokens);


            activityMonitor.CompleteRequest(requestId, entry);
            activityStatistics.Add(entry);
            sessionUsage?.Record(entry);
            // Task #179: durable per-agent daily statistics (success-only; the entry's
            // AgentId already carries the header value or the process:<Name> local fallback).
            agentStatistics?.Add(entry);
            // Wallet reservation release (task #199, D10): the in-flight hold is released
            // IMMEDIATELY AFTER the statistics Add — the safe order per the #197 lease
            // contract (the success-only actual spend replaces the hold without
            // double-counting; Dispose is idempotent, so success, uncommitted failover,
            // transport error and client abort all release exactly once). Failed/aborted
            // entries carry success=false → the wallet service never bills them.
            walletLease?.Dispose();
            inferenceRequestRecorder.Record(entry, endpoint, body);

            // Token metrics CSV export (dispatch-path only — pre-dispatch 503 short-circuits
            // never reach this block). Best-effort: Record never throws, and the metrics
            // computation is gated on IsEnabled so the disabled path costs nothing beyond a
            // null/bool check. The payload is the FINAL forwarded body (post dynamic-context
            // sizing rewrite), so the recorded metrics match what was actually sent.
            if (_tokenMetricsRecorder is { IsEnabled: true } metricsRecorder)
            {
                var info = OllamaRequestParser.ParseCompletionRequest(body);
                var aggregate = HeuristicTokenEstimator.Analyze(info.ContextParts);
                metricsRecorder.Record(new TokenMetricsCsvRecord(
                    entry.Timestamp, requestId, entry.Model, entry.Target.ToString(), endpoint,
                    aggregate, info.PriorContextTokenCount, rawTokenCount,
                    actualPromptTokens, actualResponseTokens,
                    entry.ElapsedMilliseconds, entry.StatusCode, success));
            }
        }
    }

    // The middleware-owned uncommitted-retry dispatch loop (§1–§3, §6–§8), extended by the
    // task #61 dual-path engine: every candidate is resolved against the request's
    // RequestProtocol — same-protocol pairs (Ollama client ↔ Ollama target, OpenAI client ↔
    // OpenAI target) take the YARP fast path (zero-copy forward), cross-protocol pairs take
    // the converter path (request parser → target IChatClient → protocol encoder, inside the
    // SAME loop so every telemetry/booking/failover semantic applies uniformly).
    //
    // Builds the ranked candidate list — the decided primary, then the remaining
    // enabled + routable + streak-ok fleet targets in configuration order, then (when Cloud
    // Overflow is available) the terminal Cloud relay step — buffers the request body as a
    // seekable stream, and dispatches to each candidate in order. A candidate that cannot
    // serve the protocol family (OsNative — no client yet; /api/embeddings vs a non-Ollama
    // target) is skipped with NO streak/liveness side effects. An uncommitted failure (either
    // path) rewinds the body, records the failure streak, applies one best-effort liveness
    // strike, and fails over. A committed failure (response already started) is terminal: no
    // loop. Exhausting every candidate uncommitted produces the terminal 503 all-offline
    // diagnostics (cloud_enabled reports whether the Cloud relay step was available).
    // Wallet (task #199): walletCloudStripped arms the terminal dead-end 429 rule (Site C —
    // when the stripped scope suppressed a Cloud relay step that WOULD have served, the 429
    // preempts the 503 diagnostics); walletAgentId identifies the caller for the writer.
    private async Task<(RoutingTarget? Served, string Body)> DispatchLoopAsync(HttpContext context, string body, RoutingTarget target, RequestProtocol protocol, IReadOnlySet<TargetLocation>? allowedLocations = null, bool walletCloudStripped = false, string? walletAgentId = null, Action<RoutingTarget>? onAttemptStarting = null)
    {
        var effectiveTargets = options.CurrentValue.GetEffectiveTargets(logger);
        var targetsByOptions = new Dictionary<string, OllamaTargetOptions>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in effectiveTargets)
        {
            if (!string.IsNullOrWhiteSpace(t.Name))
            {
                targetsByOptions[t.Name] = t;
            }
        }

        var isCloud = target == RoutingTarget.Cloud;
        // Task #184: ONE model-name parse hoisted at the dispatch-loop top — shared by the
        // cloud-availability check, the cloud relay body rewrite and the per-candidate mmap
        // resolution (all read the PRE-swap body; every fleet candidate precedes the cloud tail).
        var loopModelName = OllamaRequestParser.ParseCompletionRequest(body).ModelName;
        var cloudAvailable = (isCloud || IsCloudOverflowAvailable(loopModelName ?? string.Empty))
            // A location scope that excludes Cloud never takes the terminal Cloud relay step:
            // exhausting the in-scope candidates produces the existing terminal 503 instead.
            && (allowedLocations is null || allowedLocations.Contains(TargetLocation.Cloud));

        // ---- Failure-streak circuit breaker (task #94): resolved ONCE per dispatch loop. ----
        // A tripped (streak above threshold) candidate is a failover candidate while its
        // circuit is HalfOpen (cooldown elapsed); the per-attempt trial reservation below then
        // bounds the in-flight trial requests to one. A non-positive window normalizes to 0
        // (Normalize resets negatives to 60) and disables the Open phase.
        var maxFailures = options.CurrentValue.MaxConsecutiveFailures;
        var streakCooldown = TimeSpan.FromSeconds(Math.Max(0, options.CurrentValue.FailureStreakCooldownSeconds));

        // Ranked candidate list: (routing target, live target options — carrying Type,
        // ApiKey and Url; the Cloud relay entries carry the relay NODE's options).
        var candidates = new List<(RoutingTarget Target, OllamaTargetOptions Options)>();
        string? resolvedPreferredRelay = null;
        string? disabledPreferredRelay = null;
        if (isCloud)
        {
            // All-offline gate handoff (or pinned Cloud): the fleet nodes are the relays
            // carrying the cloud-rewritten body (preferred relay first, then online fallbacks).
            (resolvedPreferredRelay, disabledPreferredRelay) = AddCloudRelayCandidates(effectiveTargets, candidates);
        }
        else
        {
            // Decided primary first (always attempted, even if liveness says offline — the
            // loop itself is the probe). A resolved-but-nameless decision degrades gracefully
            // to the remaining ranked fleet candidates (no candidate ⇒ terminal 503 below).
            var primaryName = target.ToString();
            if (!string.IsNullOrWhiteSpace(primaryName) &&
                targetsByOptions.TryGetValue(primaryName, out var primaryOptions))
            {
                candidates.Add((target, primaryOptions));
            }
            // Remaining eligible fleet targets in configuration order (streak-skipped and
            // offline/disabled targets are excluded).
            foreach (var t in effectiveTargets)
            {
                if (string.IsNullOrWhiteSpace(t.Name))
                {
                    continue;
                }
                if (allowedLocations is not null &&
                    !allowedLocations.Contains(TargetLocationClassifier.Classify(t)))
                {
                    continue; // out of the request's location scope: never a failover candidate.
                }
                var candidate = (RoutingTarget)t.Name!;
                if (candidate == target)
                {
                    continue;
                }
                if (!IsRoutableNow(candidate)
                    || streakTracker.ShouldSkip(candidate, maxFailures, streakCooldown))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(t.Url))
                {
                    candidates.Add((candidate, t));
                }
            }
            // Terminal Cloud relay step (Q1: a pinned/decided fleet target that fails
            // uncommitted falls through to Cloud before the terminal 503).
            if (cloudAvailable)
            {
                (resolvedPreferredRelay, disabledPreferredRelay) = AddCloudRelayCandidates(effectiveTargets, candidates);
            }
        }

        // Buffer the (possibly dynamically-sized) body as a seekable stream; it is rewound to
        // position 0 before each attempt. The cloud-rewritten bytes replace it only when the
        // terminal Cloud step begins (binding §6). Task #184 (SSD engram offloading): the
        // per-candidate mmap variant (options.use_mmap = true injected through the shared
        // transformer) is computed lazily ONCE per loop; the original bytes stay untouched so
        // every non-mmap attempt remains byte-for-byte identical.
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var bodyStream = new MemoryStream(bodyBytes);
        byte[]? mmapBodyBytes = null;
        Stream? mmapBodyStream = null;
        context.Request.Body = bodyStream;
        context.Request.ContentLength = bodyStream.Length;
        bodyStream.Position = 0;

        var initialContextSize = context.Items.TryGetValue(CurrentContextSizeKey, out var initSizeObj) && initSizeObj is int initSize
            ? (int?)initSize
            : null;
        var initialContextMode = context.Items[CurrentContextModeKey] as string;

        var lastAttempted = target;
        var cloudBodySwapped = false;
        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var (candidate, targetOptions) = candidates[candidateIndex];
            var isPrimaryCandidate = candidateIndex == 0;
            context.Items[CurrentContextSizeKey] = initialContextSize;
            context.Items[CurrentContextModeKey] = initialContextMode;
            context.Items[ClearContextHeadersKey] = isCloud || candidate == RoutingTarget.Cloud || targetOptions.Type != TargetType.Ollama;
            if (candidate == RoutingTarget.Cloud && !cloudBodySwapped)
            {
                if (resolvedPreferredRelay is not null)
                {
                    logger.LogDebug("Cloud relay resolved to preferred target {Target}.", resolvedPreferredRelay);
                    resolvedPreferredRelay = null;
                }
                if (disabledPreferredRelay is not null)
                {
                    logger.LogWarning(
                        "Preferred cloud relay {Target} is disabled; falling back to online fleet nodes.",
                        disabledPreferredRelay);
                    disabledPreferredRelay = null;
                }
                // Cloud terminal step: swap in the cloud-rewritten body (per-model CloudModel
                // precedence over CloudOverflow.DefaultModel) and never restore it afterwards.
                // Task #214 (AC5): EVERY cloud dispatch ALSO strips the fleet/client
                // options.num_ctx — ollama.com has no local KV window (the OnStarting closure
                // already removes the cloud context telemetry headers). RemoveNumCtx is
                // tolerant (an unparseable payload is never broken); the request body is
                // rebuilt ONLY when the model swap OR the strip changed it (byte-identical
                // when neither fires).
                var requestedModel = loopModelName ?? string.Empty;
                var cloudModel = CloudRelayResolver.ResolveCloudModel(options.CurrentValue, requestedModel);
                var cloudBodyChanged = false;
                if (!string.IsNullOrEmpty(cloudModel))
                {
                    body = OllamaRequestParser.ReplaceModelName(body, cloudModel);
                    cloudBodyChanged = true;
                }

                var stripped = DynamicContextPayloadTransformer.RemoveNumCtx(body);
                if (stripped.Removed)
                {
                    body = stripped.NewBody;
                    cloudBodyChanged = true;
                }

                if (cloudBodyChanged)
                {
                    bodyBytes = Encoding.UTF8.GetBytes(body);
                    bodyStream = new MemoryStream(bodyBytes);
                    context.Request.Body = bodyStream;
                    context.Request.ContentLength = bodyBytes.Length;
                }
                cloudBodySwapped = true;
            }

            // Task #184 (SSD engram offloading): PER-CANDIDATE mmap resolution — the
            // recommendation store reports whether this (target, model) pair's only viable
            // configuration runs with mmap-offloaded weights (SSD engram); the injection then
            // rides THIS candidate's attempt only (YARP: per-attempt body stream; converter:
            // requestOptions option). This closes both failover gaps: a RAM-primary →
            // mmap-failover attempt still gets use_mmap (the exact OOM this prevents), and an
            // mmap-primary → RAM-failover attempt is NOT needlessly forced to mmap. Excluded:
            // the isCloud loop, the Cloud relay entries and the post-rewrite cloud tail (cloud
            // models are never in the recommendation matrix). Fail-open: no store / no profile /
            // no matching node → false (the body stays byte-for-byte untouched).
            var candidateRequiresMmap = !isCloud
                && candidate != RoutingTarget.Cloud
                && !cloudBodySwapped
                && targetOptions.Type == TargetType.Ollama
                && !string.IsNullOrWhiteSpace(targetOptions.Name)
                && _recommendations is not null
                && _recommendations.TryGetNodeUseMmap(targetOptions.Name, loopModelName ?? string.Empty);

            Stream attemptStream;
            if (candidateRequiresMmap)
            {
                // Lazily compute the mmap body variant ONCE per loop (the pre-loop `body` string
                // stays UNTOUCHED — sizing-derived num_ctx and every other property survive;
                // an unparseable body is returned unchanged by ApplyOptionFlags: tolerant,
                // never blocks).
                mmapBodyBytes ??= Encoding.UTF8.GetBytes(
                    DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: null, useMmap: true).NewBody);
                mmapBodyStream ??= new MemoryStream(mmapBodyBytes);
                attemptStream = mmapBodyStream;
            }
            else
            {
                attemptStream = bodyStream;
            }

            if (attemptStream.CanSeek)
            {
                attemptStream.Position = 0; // rewind before every attempt (acceptance criterion).
            }

            // Re-assign the request body per attempt (the cloud-swap block already re-assigns
            // mid-loop, so this is the established pattern; the rewind above becomes a no-op
            // on the fresh per-attempt streams).
            context.Request.Body = attemptStream;
            context.Request.ContentLength = attemptStream.Length;

            // Protocol-eligibility gate (task #61): a candidate that CANNOT serve this
            // request's protocol family is skipped WITHOUT streak or liveness side effects —
            // the target is healthy, it simply cannot take this request (OsNative has no
            // client implementation until tasks #63/#64; no embeddings converter exists, so
            // /api/embeddings is Ollama-only). Failover continues to the next candidate.
            if (!IsDispatchEligible(protocol, targetOptions.Type))
            {
                logger.LogWarning(
                    "Candidate {Target} (type {Type}) is ineligible for {Endpoint}; skipping (no streak, no liveness effect).",
                    candidate.ToString(), targetOptions.Type, context.Request.Path.Value);
                continue;
            }

            // ---- Task #214: secondary-candidate hardening (fleet SECONDARIES only) ----
            // A failover candidate is filtered by model presence (two-tier pin-gate parity:
            // skip only on a KNOWN-catalog miss — degraded/throwing lookups stay permissive)
            // and by hardware suitability (best-effort, permissive when the capability is
            // undiscoverable) — skip semantics identical to the protocol gate above (NO
            // streak, NO liveness side effects). When the candidate's capability IS
            // resolvable and the target speaks Ollama, an oversized carried options.num_ctx
            // (the primary's dynamically-sized value or the client's own) is clamped DOWN to
            // min(capability.CMax, active recommendation ceiling) — failover protects against
            // KV-cache OOM on smaller secondaries; it NEVER expands or injects a context
            // window. The decided primary and the Cloud relay entries are exempt (relay nodes
            // are transport for the cloud-rewritten body; the primary was already sized and
            // qualified by the decision pipeline).
            string? clampedBody = null;
            if (candidate != target && candidate != RoutingTarget.Cloud)
            {
                if (!string.IsNullOrWhiteSpace(loopModelName) &&
                    !await IsTargetCapableForModelAsync(candidate, loopModelName, context))
                {
                    logger.LogWarning(
                        "Candidate {Target} does not host model {Model} (known catalog); skipping failover (no streak, no liveness effect).",
                        candidate.ToString(), loopModelName);
                    continue;
                }

                var candidateCapability = await TryResolveCandidateCapabilityAsync(targetOptions, candidate, loopModelName, context);
                if (candidateCapability is not null && !DynamicContextSizingEngine.IsHardwareSuitable(candidateCapability))
                {
                    logger.LogWarning(
                        "Candidate {Target} is not hardware-suitable for {Model}; skipping failover (no streak, no liveness effect).",
                        candidate.ToString(), loopModelName ?? "(unknown)");
                    continue;
                }

                if (candidateCapability is not null && targetOptions.Type == TargetType.Ollama)
                {
                    // Clamp-only (never expand): the carried value exceeds the candidate's
                    // effective ceiling — min(capability.CMax, the active per-node
                    // recommendation ceiling) — so rewrite it down. ApplyExplicitNumCtx
                    // ignores DynamicContext.Enabled (the established emergency-clamp
                    // precedent); an unparseable body is returned unchanged (permissive), and
                    // a body carrying NO num_ctx is never rewritten (no injection).
                    var carriedNumCtx = DynamicContextPayloadTransformer.ExtractClientNumCtx(body);
                    int? recommendationCeiling = null;
                    if (_recommendations is not null &&
                        _recommendations.TryGetNodeContextCeiling(candidate.Value, loopModelName ?? string.Empty, out var nodeCeiling))
                    {
                        recommendationCeiling = nodeCeiling;
                    }

                    var effectiveCeiling = Math.Min(candidateCapability.CMax, recommendationCeiling ?? int.MaxValue);
                    if (carriedNumCtx is { } carried && carried > effectiveCeiling && effectiveCeiling > 0)
                    {
                        var clampResult = DynamicContextPayloadTransformer.ApplyExplicitNumCtx(body, effectiveCeiling);
                        if (clampResult.InjectedNumCtx is not null)
                        {
                            clampedBody = clampResult.NewBody;
                            context.Items[CurrentContextSizeKey] = effectiveCeiling;
                            context.Items[CurrentContextModeKey] = "clamped";
                        }
                    }
                }
                else if (targetOptions.Type != TargetType.Ollama &&
                    (protocol == RequestProtocol.OpenAIChat || initialContextSize.HasValue))
                {
                    // Non-Ollama secondaries (e.g. OpenAI targets reached via /v1/chat/completions
                    // YARP fast path after an Ollama primary failed) must not receive router-injected
                    // Ollama `options.num_ctx` (or an empty `options: {}` shell).
                    var stripped = DynamicContextPayloadTransformer.RemoveNumCtx(body, removeEmptyOptions: true);
                    if (stripped.Removed)
                    {
                        clampedBody = stripped.NewBody;
                    }
                }
            }

            // Task #214 (§3(d)): the attempt payload for THIS iteration. Without a clamp the
            // shared bodyStream / lazily-computed mmapBodyStream and bodyBytes above stand
            // (byte-identical invariant for every unclamped attempt, including the decided
            // primary). With a clamp the clamped body is the base: the YARP stream is a fresh
            // per-attempt stream (the mmap variant when THIS candidate requires it — the clamp
            // rewrite happens at most once per clamped candidate; failover is rare, so no
            // cross-candidate caching), and the converter receives the clamped bytes (mmap
            // rides through requestOptions, never through the converter body bytes).
            var attemptBodyBytes = bodyBytes;
            if (clampedBody is not null)
            {
                attemptBodyBytes = Encoding.UTF8.GetBytes(clampedBody);
                attemptStream = candidateRequiresMmap
                    ? new MemoryStream(Encoding.UTF8.GetBytes(
                        DynamicContextPayloadTransformer.ApplyOptionFlags(clampedBody, injectedNumCtx: null, useMmap: true).NewBody))
                    : new MemoryStream(attemptBodyBytes);
                context.Request.Body = attemptStream;
                context.Request.ContentLength = attemptStream.Length;
            }

            // R8: Cloud relay attempts track health/breaker/liveness against the underlying
            // relay node (targetOptions.Name), while keeping candidate (RoutingTarget.Cloud)
            // for telemetry, CurrentServedTargetKey, return value, and in-flight accounting.
            var trackingTarget = candidate == RoutingTarget.Cloud && !string.IsNullOrWhiteSpace(targetOptions.Name)
                ? (RoutingTarget)targetOptions.Name!
                : candidate;

            // ---- Half-open trial reservation (task #94): the single in-flight trial slot is
            // owned by the DISPATCH attempt (not the decision — a decision may name a
            // half-open target the loop never reaches). A tripped candidate that passed the
            // cooldown-aware gate is HalfOpen (or flipped there between list build and
            // attempt): exactly one in-flight trial may reach it. A busy slot skips this
            // candidate with NO streak/liveness side effects (mirrors the protocol-ineligible
            // skip). The lease is released after the outcome on every path below. ----
            // R2: When this is the primary candidate (intentionally kept last-resort winner or
            // explicit pin / preferred Cloud relay) and its circuit state is Open, attempt it
            // directly instead of returning a false 503. Secondary candidates (including secondary
            // Cloud relays when target == RoutingTarget.Cloud) are always gated by TryReserveTrial.
            var trialLeased = false;
            if (maxFailures > 0 && streakTracker.GetStreak(trackingTarget) > maxFailures)
            {
                var circuitState = streakTracker.GetCircuitState(trackingTarget, maxFailures, streakCooldown);
                if (circuitState != FailureStreakCircuitState.Open || !isPrimaryCandidate)
                {
                    if (!streakTracker.TryReserveTrial(trackingTarget, maxFailures, streakCooldown))
                    {
                        logger.LogInformation(
                            "Target {Target} half-open trial already in flight; skipping.",
                            trackingTarget.ToString());
                        continue;
                    }
                    trialLeased = true;
                }
            }

            // R10: Swap live in-flight accounting to the candidate right before dispatching,
            // after all eligibility/skip/trial gates have passed.
            onAttemptStarting?.Invoke(candidate);

            lastAttempted = candidate;
            ConverterOutcome outcome;
            try
            {
                // Publish the candidate AND the dispatch path being attempted so a successful
                // fallback's committed response (headers flushed mid-attempt → OnStarting) reports
                // THIS target and THIS path (yarp | converter).
                context.Items[CurrentServedTargetKey] = candidate;
                context.Items[CurrentServedTrackingTargetKey] = trackingTarget;
                var useConverter = ShouldUseConverterPath(protocol, targetOptions.Type) && ConverterAvailable(protocol);
                if (!useConverter && ShouldUseConverterPath(protocol, targetOptions.Type) &&
                    System.Threading.Interlocked.Exchange(ref _converterDegradationWarned, 1) == 0)
                {
                    // The dispatch matrix wants the converter path but its dependencies are not wired
                    // (test hosts / degraded configuration): one warning, then the byte-identical
                    // YARP fast path for every such request (spec §6 constructor note).
                    logger.LogWarning(
                        "The converter dispatch path is not configured; cross-protocol requests ({Protocol} to a {Type} target) fall back to the YARP fast path.",
                        protocol, targetOptions.Type);
                }
                context.Items[CurrentServedDispatchModeKey] = useConverter ? "converter" : "yarp";
                if (!context.Response.HasStarted)
                {
                    context.Response.Headers[OllamaReverseProxyConfig.DispatchModeHeader] = (string)context.Items[CurrentServedDispatchModeKey]!;
                }

                outcome = useConverter
                    ? await TryConverterDispatchAsync(context, attemptBodyBytes, protocol, targetOptions, context.RequestAborted, candidateRequiresMmap)
                    : await TryYarpDispatchAsync(context, targetOptions);

                if (outcome == ConverterOutcome.FallbackToYarp)
                {
                    // Defensive degradation (dependency vanished mid-flight, client not resolvable,
                    // or body unparseable) BEFORE any byte was committed: retry this same candidate
                    // through the YARP fast path — and re-assert the served-path telemetry so the
                    // flushed Dispatch-Mode header reports the path ACTUALLY taken (yarp).
                    logger.LogWarning(
                        "Converter dispatch to {Target} ({Protocol}) could not be applied; degrading to the YARP fast path for this candidate.",
                        targetOptions.Name, protocol);
                    context.Items[CurrentServedDispatchModeKey] = "yarp";
                    if (!context.Response.HasStarted)
                    {
                        context.Response.Headers[OllamaReverseProxyConfig.DispatchModeHeader] = "yarp";
                    }
                    outcome = await TryYarpDispatchAsync(context, targetOptions);
                }

                // Record 2xx/3xx success or uncommitted transport failure inside try so
                // TrialLeased is cleared atomically with re-arming LastFailureUtc before
                // finally runs (closing the concurrent half-open trial window).
                if (outcome == ConverterOutcome.Served && context.Response.StatusCode is >= 200 and < 400)
                {
                    streakTracker.RecordSuccess(trackingTarget);
                    trialLeased = false;
                }
                else if (outcome == ConverterOutcome.TransportFailure)
                {
                    streakTracker.RecordFailure(trackingTarget);
                    trialLeased = false;
                }
            }
            finally
            {
                // Task #214: the dispatch outcome for this attempt is determined — OR an
                // exception/cancellation is in flight (TryConverterDispatchAsync RETHROWS a
                // body-parse OperationCanceledException; TryYarpDispatchAsync has no catch, so
                // an unexpected YARP exception escapes) — so the single-trial slot is released
                // on EVERY path: a failed trial must never leak the HalfOpen lease and strand
                // the target until a liveness transition resets its streak. Idempotent — the
                // RecordFailure/RecordSuccess safety nets double-release harmlessly (task #94).
                // Exceptions keep propagating exactly as before; only the release is guaranteed.
                if (trialLeased)
                {
                    streakTracker.ReleaseTrial(trackingTarget);
                    trialLeased = false;
                }
            }

            switch (outcome)
            {
                case ConverterOutcome.Served:
                    // Committed (or error-free): this candidate produced the response. A
                    // completed success already reset the target's failure streak above; a complete
                    // HTTP error response from an ALIVE daemon (4xx — headers flushed, transport
                    // reliable) does NOT, per Q4 (converter parity: upstream HTTP errors never
                    // reach this outcome — they surface as UpstreamHttpError below).
                    // Task #214: post-dispatch recording reflects the payload ACTUALLY sent
                    // (the clamped body when this attempt's secondary clamp fired).
                    return (candidate, clampedBody ?? body);

                case ConverterOutcome.ClientAborted:
                    // Client abort (client disconnected / request canceled): terminal, never
                    // retry, never strike the streak, never feed liveness (§7).
                    logger.LogWarning(
                        "Target {Target} aborted by the client; not failing over.", candidate.ToString());
                    return (candidate, clampedBody ?? body);

                case ConverterOutcome.UpstreamHttpError:
                case ConverterOutcome.MidStreamFailure:
                    // Terminal committed-equivalent failures: an upstream HTTP error mirrors
                    // the YARP "complete HTTP error from an alive daemon" rule (never a
                    // streak); a mid-stream drop carries IForwarderErrorFeature so the
                    // post-dispatch mid-stream streak classification fires uniformly.
                    return (candidate, clampedBody ?? body);
            }

            // Uncommitted failure (TransportFailure) — identical semantics for both dispatch
            // paths: rewind (next iteration), streak already recorded atomically above, and apply
            // one best-effort liveness strike through the existing hysteresis (Q2).
            // Release every session/agent lease pinned to the dying target immediately (the
            // decision service's next turn re-binds those sessions to live targets) rather
            // than waiting for the lease TTL or the liveness prober. Null-guarded, best-effort.
            _sessionAffinity?.InvalidateTarget(trackingTarget);
            ResetUncommittedResponse(context);
            try
            {
                await targetLiveness.MarkHardFailureAsync(trackingTarget);
            }
            catch
            {
                // Best-effort: never block failover on liveness bookkeeping.
            }
            logger.LogWarning(
                "Target {Target} failed uncommitted; failing over.", trackingTarget.ToString());
        }

            if (disabledPreferredRelay is not null)
            {
                logger.LogWarning(
                    "Preferred cloud relay {Target} is disabled; falling back to online fleet nodes.",
                    disabledPreferredRelay);
                disabledPreferredRelay = null;
            }

            // Wallet dead-end rule (task #199, Site C): every candidate died uncommitted and
            // the terminal Cloud relay step was suppressed by the wallet-stripped scope — when
            // Cloud WOULD have served and Cloud was stripped solely by the wallet budget, the
            // 429 preempts the 503 diagnostics. Covers BOTH blocking levels (BlockCloud
            // stripped at decision + loop; StrictBlock stripped at the loop only — its Cloud
            // decision winners 429 earlier at the post-decision gate instead).
            if (walletCloudStripped && IsCloudOverflowAvailable(loopModelName ?? string.Empty))
            {
                await WriteWalletBudgetExceededAsync(context, walletAgentId);
                return (lastAttempted, body);
            }

            // Every candidate failed uncommitted (dead at runtime): terminal 503 with diagnostics.
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            var diagnostics = BuildAllOfflineDiagnostics(cloudEnabled: cloudAvailable);
            await context.Response.WriteAsync(JsonSerializer.Serialize(
                diagnostics,
                OllamaRouterJsonSerializerContext.Default.AllOfflineDiagnostics));
            return (lastAttempted, body);
        }

        // Appends the Cloud relay candidates (§6): the preferred relay (when it names an existing,
        // enabled effective target — task #214: the LIVE config Enabled flag gates it alongside
        // the targets.json toggle, so a config-disabled node is never THE cloud relay — tried
        // first even when offline, per the Q3 regression lock), then the remaining enabled +
        // routable fleet nodes in configuration order (the fallback loop inherits the task
        // #214 config gate through IsRoutableNow). All candidates carry the logical Cloud
        // routing target (telemetry and in-flight accounting treat them as the relay); the
        // options carry the relay NODE's identity (Url/Type/ApiKey), so a
        // cross-protocol request reaching the terminal Cloud step takes the converter branch
        // against the relay daemon (e.g. OpenAI client → OllamaChatClient → SSE) with no
        // special-casing (task #61).
        private (string? ResolvedPreferredRelay, string? DisabledPreferredRelay) AddCloudRelayCandidates(
            IReadOnlyList<OllamaTargetOptions> effectiveTargets,
            List<(RoutingTarget Target, OllamaTargetOptions Options)> candidates)
        {
            var preferred = options.CurrentValue.CloudOverflow.PreferredRelayTarget;
            var preferredEntry = effectiveTargets
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name) &&
                                      string.Equals(t.Name, preferred, StringComparison.OrdinalIgnoreCase));
            var preferredName = preferredEntry is not null
                && preferredEntry.Enabled
                && targetAvailability.IsEnabled((RoutingTarget)preferredEntry.Name!)
                ? preferredEntry.Name!
                : null;
            string? resolvedPreferredRelay = null;
            string? disabledPreferredRelay = null;
            if (preferredName is not null && !string.IsNullOrWhiteSpace(preferredEntry!.Url))
            {
                candidates.Add((RoutingTarget.Cloud, preferredEntry));
                resolvedPreferredRelay = preferredName;
            }
            else if (preferredEntry is not null)
            {
                disabledPreferredRelay = preferred;
            }

            foreach (var t in effectiveTargets)
            {
                if (string.IsNullOrWhiteSpace(t.Name))
                {
                    continue;
                }
                if (preferredName is not null && string.Equals(t.Name, preferredName, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // already added as the preferred relay.
                }
                var candidate = (RoutingTarget)t.Name!;
                if (!targetAvailability.IsEnabled(candidate) || !IsRoutableNow(candidate))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(t.Url))
                {
                    candidates.Add((RoutingTarget.Cloud, t));
                }
            }

            return (resolvedPreferredRelay, disabledPreferredRelay);
        }

    // ─── Task #61: dual-path (YARP / converter) dispatch engine ───────────────────────────────

    /// <summary>
    /// The inbound wire protocol family of a completion-class request. Classified once per
    /// request by the middleware and resolved per candidate against the target's
    /// <see cref="TargetType"/> into a dispatch path (YARP fast path vs converter path).
    /// </summary>
    internal enum RequestProtocol
    {
        /// <summary>POST /api/chat (Ollama NDJSON wire, chat response shape).</summary>
        OllamaChat,
        /// <summary>POST /api/generate (Ollama NDJSON wire, generate response shape — task #213).</summary>
        OllamaGenerate,
        /// <summary>POST /v1/chat/completions (OpenAI SSE wire).</summary>
        OpenAIChat,
        /// <summary>POST /v1/completions (legacy completions; same-protocol family only, NEVER translated).</summary>
        OpenAICompletions,
        /// <summary>POST /api/embed or /api/embeddings (Ollama-only in v1; no embeddings converter exists).</summary>
        OllamaEmbeddings,
        /// <summary>POST /v1/embeddings (OpenAI embeddings; YARP fast path, Ollama &amp; OpenAI targets eligible).</summary>
        OpenAIEmbeddings
    }

    /// <summary>
    /// Maps the inbound path to its protocol family. Unknown completion-class paths degrade to
    /// the Ollama family (every Ollama target stays eligible — the legacy behavior).
    /// </summary>
    internal static RequestProtocol ClassifyRequestProtocol(string? path) => path?.TrimEnd('/').ToLowerInvariant() switch
    {
        "/api/chat" => RequestProtocol.OllamaChat,
        "/api/generate" => RequestProtocol.OllamaGenerate,
        "/v1/chat/completions" => RequestProtocol.OpenAIChat,
        "/v1/completions" => RequestProtocol.OpenAICompletions,
        "/api/embed" or "/api/embeddings" => RequestProtocol.OllamaEmbeddings,
        "/v1/embeddings" => RequestProtocol.OpenAIEmbeddings,
        _ => RequestProtocol.OllamaChat
    };

    /// <summary>
    /// Whether the candidate needs protocol translation for the request's protocol family
    /// (the converter path): an Ollama client reaching an OpenAI target, or an OpenAI client
    /// reaching an Ollama target (incl. cloud relay daemons). Same-protocol pairs and the
    /// never-translated endpoints (/v1/completions, /api/embeddings) take the YARP fast path.
    /// <c>/api/generate</c> → Ollama target is SAME protocol (YARP fast path — task #213).
    /// </summary>
    internal static bool ShouldUseConverterPath(RequestProtocol protocol, TargetType targetType) => protocol switch
    {
        RequestProtocol.OllamaChat => targetType == TargetType.OpenAI,
        RequestProtocol.OllamaGenerate => targetType == TargetType.OpenAI,
        RequestProtocol.OpenAIChat => targetType == TargetType.Ollama,
        _ => false
    };

    /// <summary>
    /// Whether the candidate can serve the request's protocol family AT ALL: OsNative targets
    /// are never dispatch candidates (no client implementation until tasks #63/#64), and
    /// /api/embeddings is Ollama-only (no embeddings converter in v1). Ineligible candidates
    /// are skipped without streak or liveness side effects.
    /// </summary>
    internal static bool IsDispatchEligible(RequestProtocol protocol, TargetType targetType) => (protocol, targetType) switch
    {
        (_, TargetType.OsNative) => false,
        (RequestProtocol.OllamaEmbeddings, not TargetType.Ollama) => false,
        _ => true
    };

    /// <summary>
    /// The dispatch-mode telemetry value ("yarp" | "converter") for a target (unknown targets
    /// default to the Ollama type — the config binder's enum default).
    /// </summary>
    internal static string ResolveDispatchMode(RequestProtocol protocol, OllamaTargetOptions? options)
        => ShouldUseConverterPath(protocol, options?.Type ?? TargetType.Ollama) ? "converter" : "yarp";

    /// <summary>
    /// Whether the converter dispatch path can run at all for the request's protocol family
    /// (task #61 §6): the client provider AND the matching inbound parser must be wired. When
    /// false, cross-protocol candidates degrade to the YARP fast path (byte-identical
    /// pure-Ollama behavior on converter-less hosts — existing unit-test harnesses).
    /// </summary>
    private bool ConverterAvailable(RequestProtocol protocol)
        => _targetChatClientProvider is not null &&
           (IChatRequestConverter?)(protocol is RequestProtocol.OllamaChat or RequestProtocol.OllamaGenerate
               ? _ollamaRequestParser
               : _openAiRequestParser) is not null;

    /// <summary>
    /// Looks up the live options of a named target (case-insensitive); null for unknown names
    /// (incl. the Cloud pseudo-target). Used for the dynamic-sizing early return (non-Ollama
    /// targets have no num_ctx semantics) and the dispatch-mode telemetry.
    /// </summary>
    private OllamaTargetOptions? FindTargetOptions(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        foreach (var t in options.CurrentValue.GetEffectiveTargets(logger))
        {
            if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }
        }

        return null;
    }

    // Outcome of a single dispatch attempt (YARP or converter); the loop maps each outcome to
    // the SAME streak/liveness/failover semantics for both paths (task #61 failover parity).
    private enum ConverterOutcome
    {
        /// <summary>Response complete and accepted — return the candidate as served.</summary>
        Served,
        /// <summary>Complete HTTP error from an alive upstream (committed-equivalent) — terminal, NO streak.</summary>
        UpstreamHttpError,
        /// <summary>Cancelled by the client — terminal, never retry, never streak.</summary>
        ClientAborted,
        /// <summary>Bytes were committed then the stream broke — terminal + IForwarderErrorFeature.</summary>
        MidStreamFailure,
        /// <summary>Failed before the first byte — rewind, streak, liveness strike, fail over.</summary>
        TransportFailure,
        /// <summary>
        /// The converter path could not take this candidate (dependency not wired, client not
        /// resolvable, body unparseable) — BEFORE any byte was written; the loop degrades this
        /// candidate to the YARP fast path (spec: converter-less hosts keep the byte-identical
        /// pure-Ollama behavior).
        /// </summary>
        FallbackToYarp
    }

    // The YARP fast-path attempt (same-protocol pair): zero-copy forward through the shared
    // proxy client. The per-candidate DispatchHeaderTransformer strips the inbound
    // Authorization header, injects the target's provider key (OpenAI targets) and
    // de-duplicates a /v1 destination path prefix.
    private async Task<ConverterOutcome> TryYarpDispatchAsync(HttpContext context, OllamaTargetOptions targetOptions)
    {
        var transformer = new DispatchHeaderTransformer(targetOptions.Type, targetOptions.ApiKey);
        var error = await forwarder
            .SendAsync(context, targetOptions.Url!, ProxyClient, ForwarderRequestConfig, transformer, context.RequestAborted)
            .AsTask();

        if (error == ForwarderError.None)
        {
            return ConverterOutcome.Served;
        }

        if (IsResponseCommitted(context))
        {
            // Mid-stream committed failure: YARP already set IForwarderErrorFeature, so the
            // post-dispatch mid-stream streak classification fires exactly as before.
            return ConverterOutcome.MidStreamFailure;
        }

        if (IsClientAbort(error) || context.RequestAborted.IsCancellationRequested)
        {
            return ConverterOutcome.ClientAborted;
        }

        return ConverterOutcome.TransportFailure;
    }

    // The converter dispatch attempt (cross-protocol pair), executed inside the dispatch loop
    // so every existing failover/telemetry/booking semantic applies uniformly (task #61):
    //   1. rewind the buffered body, select the request parser by INBOUND protocol, parse to
    //      canonical (IList<ChatMessage>, ChatOptions, ModelName);
    //   2. resolve the target's IChatClient (null ⇒ YARP degradation);
    //   3. set the response Content-Type BEFORE the first byte; the per-attempt encoder writes
    //      into a StreamPipeWriter over the response capturing stream installed loop-upstream
    //      (token-tail extraction, IsResponseComplete and TryExtractActualTokens work on both
    //      encoders' terminal frames: NDJSON done:true + counts / SSE usage + [DONE]);
    //   4. streaming: GetStreamingResponseAsync → WriteStreamChunkAsync per update (usage is
    //      carried as UsageContent inside update.Contents); non-streaming: GetResponseAsync →
    //      WriteNonStreamingResponseAsync; the terminal frame carries model/duration/finish;
    //   5. failure semantics (parity with the YARP branch): upstream HTTP error ⇒ terminal
    //      committed-equivalent (status + protocol-shaped error body, NO streak); transport
    //      failure before the first byte ⇒ uncommitted (rewind/strike/failover); failure
    //      after the first byte ⇒ terminal + IForwarderErrorFeature.Exception; client abort
    //      ⇒ terminal, never retry, never streak.
    private async Task<ConverterOutcome> TryConverterDispatchAsync(HttpContext context, byte[] bodyBytes, RequestProtocol protocol, OllamaTargetOptions targetOptions, CancellationToken ct, bool useMmap)
    {
        IChatRequestConverter parser = protocol is RequestProtocol.OllamaChat or RequestProtocol.OllamaGenerate
            ? _ollamaRequestParser!
            : _openAiRequestParser!;
        if (parser is null || _targetChatClientProvider is null)
        {
            logger.LogWarning(
                "The converter dispatch path is not configured (missing parser/client provider); target {Target} degrades to the YARP fast path for {Endpoint}.",
                targetOptions.Name, context.Request.Path.Value);
            return ConverterOutcome.FallbackToYarp;
        }

        if (!_targetChatClientProvider.TryResolve(targetOptions.Name!, out var client) || client is null)
        {
            logger.LogWarning(
                "No chat client available for target {Target} (type {Type}); degrading to the YARP fast path.",
                targetOptions.Name, targetOptions.Type);
            return ConverterOutcome.FallbackToYarp;
        }

        var isStreaming = ExtractStreamFlag(bodyBytes, protocol);
        IChatResponseEncoder encoder = protocol is RequestProtocol.OllamaChat or RequestProtocol.OllamaGenerate
            ? new OllamaNdjsonResponseEncoder(generateShape: protocol == RequestProtocol.OllamaGenerate)
            : new OpenAiSseResponseEncoder();

        IList<ChatMessage> messages;
        ChatOptions requestOptions;
        string modelName;
        try
        {
            (messages, requestOptions, modelName) = await parser.ParseChatRequestAsync(new MemoryStream(bodyBytes), ct);
        }
        catch (OperationCanceledException)
        {
            throw; // client abort: the outer handler classifies it.
        }
        catch (Exception ex)
        {
            // A structurally valid body should have parsed (the decision pipeline already saw it);
            // a parse failure here degrades to the YARP fast path (uncommitted — nothing was
            // written), which answers the request the way a native same-protocol forward would.
            logger.LogWarning(ex, "Failed to parse the {Protocol} request body for converter dispatch to {Target}; degrading to the YARP fast path.", protocol, targetOptions.Name);
            return ConverterOutcome.FallbackToYarp;
        }

        // The target's IChatClient resolves the model from ChatOptions.ModelId (or its own
        // default — none here): the INBOUND request's model name is the fleet-consistent one
        // (the routing catalog already qualified it against this target).
        if (string.IsNullOrWhiteSpace(modelName))
        {
            modelName = string.Empty;
        }
        requestOptions.ModelId = modelName;

        // Task #184 (SSD engram offloading): the converter-path injection seam — a BOXED bool
        // true (NEVER a JsonElement: OllamaSharp 5.5.2's native option mapper casts (bool?)v
        // on the raw AdditionalProperties value, so a JsonElement would throw). The request
        // parsers store JsonElements for client-sent options; this overwrites any client-sent
        // use_mmap with the authoritative boxed value. BuildNarrowedOptions copies exactly this
        // key (plus the sibling boxed-int num_ctx key, task #213) through the narrowing;
        // OllamaSharp then emits options.use_mmap on the outgoing /api/chat wire body.
        // num_ctx needs NO injection here: the dynamic-sizing / overflow-clamp paths already
        // rewrote options.num_ctx into the request BODY before the dispatch loop, and the
        // parsers extract it (boxed int) from the body — one gap-free source of truth.
        if (useMmap)
        {
            requestOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            requestOptions.AdditionalProperties["use_mmap"] = true;
        }

        // Content type BEFORE the first byte (the terminal error path may still set the status
        // while uncommitted — headers are not yet flushed). A non-streaming OpenAI-family
        // response is a plain JSON object, not an SSE stream: reporting it as
        // text/event-stream would make the post-dispatch completeness check wait for a
        // [DONE] marker that never arrives and misreport a complete response as a 502.
        context.Response.ContentType = protocol == RequestProtocol.OpenAIChat && !isStreaming
            ? "application/json"
            : encoder.ContentType;
        // Clear a 502 left by a PREVIOUS candidate's failed YARP attempt (ResetUncommittedResponse
        // restores 200 only on its own path); the capturing stream is already installed loop-upstream.
        ResetUncommittedResponse(context);

        var capturing = context.Items[CapturingStreamKey] as ResponseCapturingStream
            ?? new ResponseCapturingStream(context.Response.Body);
        var watch = Stopwatch.StartNew();
        try
        {
            if (isStreaming)
            {
                // .NET 10 replaced StreamPipeWriter with the PipeWriter.Create factory; LeaveOpen keeps
                // the middleware's capturing stream alive (it owns/restores the response body).
                var writer = PipeWriter.Create(capturing, new StreamPipeWriterOptions(leaveOpen: true));
                UsageDetails? usage = null;
                ChatFinishReason? finishReason = null;
                await foreach (var update in client.GetStreamingResponseAsync(messages, requestOptions, ct))
                {
                    if (update.FinishReason is { } reason)
                    {
                        finishReason = reason;
                    }
                    foreach (var content in update.Contents)
                    {
                        if (content is UsageContent usageContent)
                        {
                            usage = usageContent.Details; // carried inside the update — not re-fetched.
                        }
                    }
                    await encoder.WriteStreamChunkAsync(writer, update, modelName, ct);
                }
                await encoder.WriteStreamEndAsync(writer, modelName, usage, watch.Elapsed, finishReason, ct);
                await writer.CompleteAsync();
            }
            else
            {
                var response = await client.GetResponseAsync(messages, requestOptions, ct);
                await encoder.WriteNonStreamingResponseAsync(capturing, response, modelName, watch.Elapsed, ct);
                await capturing.FlushAsync(ct);
            }

            return ConverterOutcome.Served;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client abort: terminal, never retry, never streak (existing isClientAborted flow
            // in the post-dispatch block reads IForwarderErrorFeature).
            logger.LogWarning(
                "Converter dispatch to {Target} was cancelled by the client before completion.", targetOptions.Name);
            context.Features.Set<IForwarderErrorFeature>(new ConverterForwarderErrorFeature(ForwarderError.RequestCanceled, null));
            return ConverterOutcome.ClientAborted;
        }
        // Upstream-HTTP filter: the native OpenAI client's ClientResultException (task #112: it
        // wraps ALL of that client's failures — non-2xx before the first byte carries Status =
        // HTTP code + the full body on GetRawResponse(); a transport failure carries Status == 0
        // with a null raw response, the exact analogue of the deleted OpenAiHttpException's
        // status-less "endpoint unreachable" case) plus the OllamaSharp OllamaException family.
        // In OllamaSharp 5.5.2 OllamaException/ModelDoesNotSupportToolsException are only ever
        // thrown for daemon HTTP 400 (the status is implicit — the type carries none), so
        // classify them as 400. Terminal committed-equivalent: protocol-shaped error envelope in
        // the legacy message formats (detail = error.message or ≤200-char raw body snippet), NO
        // streak, NO failover.
        catch (Exception ex) when (ex is ClientResultException or OllamaException)
        {
            // (a Status == 0 ClientResultException is transport-level and falls through to the
            // mid-stream/transport tail below, exactly as the status-less OpenAiHttpException did;
            // an OllamaException is classified as 400 — mirroring the old non-OpenAiHttpException
            // branch, since the daemon always answers 400 for the OllamaSharp error family).
            var upstreamStatus = ex switch
            {
                ClientResultException cre when cre.Status > 0 => (HttpStatusCode?)(HttpStatusCode)(int)cre.Status,
                OllamaException => (HttpStatusCode?)HttpStatusCode.BadRequest,
                _ => null,
            };
            if (upstreamStatus is not null && !IsResponseCommitted(context))
            {
                // Upstream HTTP error (404 model-not-found, 401, 429, …): the provider ANSWERED —
                // committed-equivalent, mirroring the YARP "complete HTTP error from an alive
                // daemon" rule. Terminal with the upstream status + a protocol-shaped error body;
                // NO streak, NO liveness strike (transport was reliable).
                context.Response.StatusCode = (int)upstreamStatus.Value;
                var message = ex is ClientResultException cre2 ? ComposeOpenAiErrorMessage(cre2, upstreamStatus.Value) : ex.Message;
                await WriteProtocolShapedErrorBodyAsync(context, protocol, message);
                return ConverterOutcome.UpstreamHttpError;
            }

            // Same exception type but no status (transport-level, e.g. connection refused for a
            // ClientResultException) or bytes already committed (mid-stream break).
            if (IsResponseCommitted(context))
            {
                context.Features.Set<IForwarderErrorFeature>(new ConverterForwarderErrorFeature(ForwarderError.ResponseBodyDestination, ex));
                logger.LogWarning(ex, "Converter stream to {Target} broke mid-stream ({Message}).", targetOptions.Name, ex.Message);
                return ConverterOutcome.MidStreamFailure;
            }

            logger.LogWarning(ex, "Converter transport failure to {Target} before the first byte; failing over.", targetOptions.Name);
            return ConverterOutcome.TransportFailure;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Split (task #111): an HttpRequestException WITH a StatusCode is a real upstream
            // HTTP error — the Ollama daemons' 401/404/409/5xx path (surfaced with the body
            // snippet by RouterOllamaApiClient's SendToOllamaAsync override) — committed-equivalent
            // terminal, no streak, no failover. A status-less HttpRequestException (transport
            // failure: connect/DNS/read, or a router-side image-fetch failure deliberately
            // stripped to null status) or a bare IOException is the uncommitted failover path —
            // unchanged semantics.
            if ((ex as HttpRequestException)?.StatusCode is { } httpStatus && !IsResponseCommitted(context))
            {
                context.Response.StatusCode = (int)httpStatus;
                await WriteProtocolShapedErrorBodyAsync(context, protocol, ex.Message);
                return ConverterOutcome.UpstreamHttpError;
            }

            if (IsResponseCommitted(context))
            {
                context.Features.Set<IForwarderErrorFeature>(new ConverterForwarderErrorFeature(ForwarderError.ResponseBodyDestination, ex));
                logger.LogWarning(ex, "Converter stream to {Target} broke mid-stream ({Message}).", targetOptions.Name, ex.Message);
                return ConverterOutcome.MidStreamFailure;
            }

            logger.LogWarning(ex, "Converter transport failure to {Target} before the first byte; failing over.", targetOptions.Name);
            return ConverterOutcome.TransportFailure;
        }
        catch (Exception ex)
        {
            // Safety net for unexpected encoder/client faults: classify by commit state so the
            // loop's uniform semantics always apply (never an unhandled 500 mid-failover).
            if (IsResponseCommitted(context))
            {
                context.Features.Set<IForwarderErrorFeature>(new ConverterForwarderErrorFeature(ForwarderError.ResponseBodyDestination, ex));
                logger.LogError(ex, "Unexpected converter failure to {Target} after the first byte; marking mid-stream.", targetOptions.Name);
                return ConverterOutcome.MidStreamFailure;
            }

            logger.LogError(ex, "Unexpected converter failure to {Target} before the first byte; failing over.", targetOptions.Name);
            return ConverterOutcome.TransportFailure;
        }
    }

    // Composes the user-facing message for a native OpenAI-client upstream error (task #112)
    // in the EXACT legacy OpenAiHttpException formats (byte-equivalent — the 401 key-locked
    // detail surfaced to App/CLI remote mode depends on it): status-specific prefix +
    // (error.message when parseable, else a ≤200-char raw body snippet) + error.type for the
    // generic 4xx/5xx case. Parsed via the source-generated context (AOT-safe).
    private static string ComposeOpenAiErrorMessage(ClientResultException exception, HttpStatusCode status)
    {
        const int ErrorBodySnippetLength = 200;

        var rawBody = exception.GetRawResponse()?.Content?.ToString() ?? string.Empty;
        string? payloadMessage = null;
        string? errorType = null;
        try
        {
            var errorDto = JsonSerializer.Deserialize(rawBody, OllamaRouterJsonSerializerContext.Default.OpenAiErrorResponseDto);
            payloadMessage = errorDto?.Error?.Message;
            errorType = errorDto?.Error?.Type;
        }
        catch (JsonException)
        {
            // Unparseable/empty error body: fall back to the raw snippet below.
        }

        var statusCode = (int)status;
        var detail = !string.IsNullOrWhiteSpace(payloadMessage)
            ? payloadMessage!
            : (rawBody.Length > ErrorBodySnippetLength ? rawBody[..ErrorBodySnippetLength] : rawBody);

        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                => $"OpenAI-compatible endpoint authentication failed (HTTP {statusCode}): {detail}",
            HttpStatusCode.TooManyRequests
                => $"OpenAI-compatible endpoint rate limited (HTTP {statusCode}): {detail}",
            HttpStatusCode.ServiceUnavailable
                => $"OpenAI-compatible endpoint unavailable/overloaded (HTTP {statusCode}): {detail}",
            _ => $"OpenAI-compatible endpoint error (HTTP {statusCode}, type={errorType ?? "unknown"}): {detail}",
        };
    }

    /// <summary>
    /// The request's <c>stream</c> flag from the raw buffered body (top-level property only).
    /// Default: true for the Ollama endpoints (/api/chat, /api/generate), false for the OpenAI
    /// endpoint (/v1/chat/completions) — matching the protocol defaults (the task #59 parser
    /// contract itself is NOT extended for this flag).
    /// </summary>
    internal static bool ExtractStreamFlag(byte[] body, RequestProtocol protocol)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("stream", out var value) &&
                value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }
        }
        catch (JsonException)
        {
            // Malformed body — the protocol default below applies (the parser will report it).
        }

        return protocol switch
        {
            RequestProtocol.OpenAIChat => false,
            _ => true
        };
    }

    // Writes the protocol-shaped error body for a converter-path upstream HTTP error
    // (task #61): compact single-line Ollama NDJSON {"error":"..."}\n for the Ollama-family
    // endpoints, or the OpenAI {"error": {"message", "type", "code"}} envelope for the
    // OpenAI-family endpoints.
    private static async Task WriteProtocolShapedErrorBodyAsync(HttpContext context, RequestProtocol protocol, string message)
    {
        if (protocol is RequestProtocol.OllamaChat or RequestProtocol.OllamaGenerate)
        {
            context.Response.ContentType = "application/x-ndjson";
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("error", message);
                writer.WriteEndObject();
            }
            buffer.Write("\n"u8);
            await context.Response.Body.WriteAsync(buffer.WrittenMemory, context.RequestAborted);
            return;
        }

        context.Response.ContentType = "application/json";
        var payload = JsonSerializer.Serialize(
            new OpenAiErrorResponseDto
            {
                Error = new OpenAiErrorDetailDto { Message = message, Type = "upstream_error" }
            },
            OllamaRouterJsonSerializerContext.Default.OpenAiErrorResponseDto);
        await context.Response.WriteAsync(payload, context.RequestAborted);
    }

    // YARP 2.3.0's ForwarderErrorFeature class is INTERNAL (only IForwarderErrorFeature is
    // public), so the converter dispatch path publishes its classification through this tiny
    // public implementation — the post-dispatch block reads IForwarderErrorFeature.Error
    // (mid-stream streaks fire for any Error != None that is not a client-abort value) and
    // consults its Exception for the task #96 ResponseBodyDestination client-drop
    // classification (IsClientAbortedDestinationDrop).
    private sealed class ConverterForwarderErrorFeature(ForwarderError error, Exception? exception) : IForwarderErrorFeature
    {
        public ForwarderError Error { get; } = error;
        public Exception? Exception { get; } = exception;
    }

    // Per-candidate YARP request transformer (task #61). YARP 2.3.0's HttpTransformer base
    // implementation copies every inbound request header into the outgoing message (skipping
    // protocol headers); this override then (a) CLEARS the inbound Host header (so
    // SocketsHttpHandler derives Host/TLS SNI from the destination URI rather than the local
    // router authority), (b) REMOVES the Authorization header (a client key must never reach an
    // unrelated daemon — same spirit as the inbound X-Ollama-Target strip), (c) re-adds
    // Authorization: Bearer {ApiKey} for OpenAI-type targets (the same-protocol fast path is
    // the only auth-injecting path in the router), and (d) rewrites the request URI so a
    // path-prefixed OpenAI base address (e.g. /api/v1, /openai/v1, /v1beta/openai) does not
    // duplicate the /v1 segment (base https://openrouter.ai/api/v1 + request
    // /v1/chat/completions ⇒ forwarded https://openrouter.ai/api/v1/chat/completions).
    // YARP composes the RequestUri AFTER this callback when it is still null, so setting it
    // here is honored; leaving it null keeps the default composition.
    private sealed class DispatchHeaderTransformer(TargetType targetType, string? apiKey) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(
            HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);

            // Clear inbound Host so SocketsHttpHandler computes Host and TLS SNI from the
            // destination URI (otherwise HTTPS targets like OpenRouter see Host: 127.0.0.1:11499).
            proxyRequest.Headers.Host = null;
            proxyRequest.Headers.Authorization = null;
            if (targetType == TargetType.OpenAI && !string.IsNullOrWhiteSpace(apiKey))
            {
                proxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            RewritePathPrefix(httpContext, proxyRequest, destinationPrefix);
        }

        private void RewritePathPrefix(HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix)
        {
            var prefixPath = Uri.UnescapeDataString(new Uri(destinationPrefix, UriKind.Absolute).AbsolutePath).TrimEnd('/');
            if (prefixPath.Length == 0)
            {
                return; // scheme://host[:port] only — YARP's default composition is already correct.
            }

            var inboundPath = httpContext.Request.Path.Value ?? "/";
            string? stripped = null;

            if (inboundPath.Equals(prefixPath, StringComparison.OrdinalIgnoreCase) ||
                inboundPath.StartsWith(prefixPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                // Rule 1: the inbound path already carries the destination's full path prefix:
                // strip it so the composed URI does not duplicate the prefix.
                stripped = inboundPath[prefixPath.Length..];
            }
            else if (targetType == TargetType.OpenAI &&
                     (inboundPath.Equals("/v1", StringComparison.OrdinalIgnoreCase) ||
                      inboundPath.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)))
            {
                // Rule 2: consistent with OpenAiChatClientFactory's Endpoint contract, a non-empty
                // base path on a TargetType.OpenAI URL (e.g. /api/v1, /openai/v1, /v1beta/openai)
                // is treated as the API version root. Strip the inbound "/v1" segment so
                // /v1/chat/completions composes onto {destinationPrefix}/chat/completions.
                stripped = inboundPath["/v1".Length..];
            }

            if (stripped is not null)
            {
                proxyRequest.RequestUri = RequestUtilities.MakeDestinationAddress(
                    destinationPrefix,
                    stripped.Length == 0 ? "/" : stripped,
                    httpContext.Request.QueryString);
            }
        }
    }

    private static bool IsResponseComplete(HttpContext context, string capturedTail, int? actualResponseTokens)
    {
        if (actualResponseTokens is not null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(capturedTail))
        {
            return false;
        }

        var contentType = context.Response.ContentType ?? "";

        bool isSse = contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            || capturedTail.Contains("data:", StringComparison.Ordinal);

        if (isSse)
        {
            return capturedTail.Contains("[DONE]", StringComparison.Ordinal);
        }

        bool isNdjson = contentType.Contains("application/x-ndjson", StringComparison.OrdinalIgnoreCase)
            || capturedTail.Contains("\"done\":false", StringComparison.Ordinal)
            || capturedTail.Contains("\"done\": false", StringComparison.Ordinal);

        if (isNdjson)
        {
            return capturedTail.Contains("\"done\":true", StringComparison.Ordinal) ||
                   capturedTail.Contains("\"done\": true", StringComparison.Ordinal) ||
                   HasTruncatedTerminalMarker(capturedTail);
        }

        return capturedTail.TrimEnd().EndsWith('}');
    }

    private static bool HasTruncatedTerminalMarker(string tail)
    {
        var trimmed = tail.AsSpan().TrimEnd();
        if (trimmed.IsEmpty || trimmed[^1] != '}')
        {
            return false;
        }

        var lastNewline = trimmed.LastIndexOf('\n');
        var lastLine = lastNewline >= 0 ? trimmed[(lastNewline + 1)..].TrimStart() : trimmed;
        if (lastLine.IsEmpty || HasUnescapedDoneFalse(lastLine))
        {
            return false;
        }

        return HasUnescapedJsonKey(lastLine, "\"done_reason\"") ||
               HasUnescapedJsonKey(lastLine, "\"total_duration\"") ||
               HasUnescapedJsonKey(lastLine, "\"eval_count\"");
    }

    private static bool HasUnescapedJsonKey(ReadOnlySpan<char> text, ReadOnlySpan<char> quotedFieldName)
    {
        var searchStart = 0;
        while (searchStart < text.Length)
        {
            var relIdx = text[searchStart..].IndexOf(quotedFieldName, StringComparison.Ordinal);
            if (relIdx < 0)
            {
                return false;
            }

            var absIdx = searchStart + relIdx;
            if (absIdx > 0 && text[absIdx - 1] == '\\')
            {
                searchStart = absIdx + 1;
                continue;
            }

            var pos = absIdx + quotedFieldName.Length;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }

            if (pos < text.Length && text[pos] == ':')
            {
                return true;
            }

            searchStart = pos;
        }

        return false;
    }

    private static bool HasUnescapedDoneFalse(ReadOnlySpan<char> text)
    {
        const string quotedDone = "\"done\"";
        var searchStart = 0;
        while (searchStart < text.Length)
        {
            var relIdx = text[searchStart..].IndexOf(quotedDone, StringComparison.Ordinal);
            if (relIdx < 0)
            {
                return false;
            }

            var absIdx = searchStart + relIdx;
            if (absIdx > 0 && text[absIdx - 1] == '\\')
            {
                searchStart = absIdx + 1;
                continue;
            }

            var pos = absIdx + quotedDone.Length;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }

            if (pos < text.Length && text[pos] == ':')
            {
                pos++;
                while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                {
                    pos++;
                }

                if (text[pos..].StartsWith("false", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            searchStart = pos;
        }

        return false;
    }

    private static (int? PromptTokens, int? CachedInputTokens, int? ResponseTokens) TryExtractActualTokens(string capturedTail)
    {
        if (string.IsNullOrWhiteSpace(capturedTail))
        {
            return (null, null, null);
        }

        // The last NDJSON line of /api/chat and /api/generate responses carries "prompt_eval_count"
        // (total prompt size, cached tokens INCLUSIVE per Ollama docs), "prompt_eval_cached_count"
        // (absent ⇒ 0 cached) and "eval_count". OpenAI-compatible (SSE) responses instead carry a
        // "usage" object with "prompt_tokens" (cached INCLUSIVE),
        // "prompt_tokens_details.cached_tokens" (absent ⇒ 0 cached) and "completion_tokens" in the
        // final "data:" block before "data: [DONE]".
        foreach (var line in capturedTail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            var json = line;
            if (json.StartsWith("data:", StringComparison.Ordinal))
            {
                // OpenAI-compatible SSE responses prefix each payload with "data:".
                json = json["data:".Length..].TrimStart();
            }

            if (json.Length == 0)
            {
                continue;
            }

            if (json[0] != '{')
            {
                // R3: Front-truncated tail (line exceeded ResponseCapturingStream.MaxTailLength);
                // scan directly for terminal token-count fields (AOT-safe, zero reflection).
                if (TryExtractTokensFromTruncatedTail(json, out var truncatedTokens))
                {
                    return truncatedTokens;
                }

                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;

                int? promptTokens = null;
                int? cachedInputTokens = null;
                int? responseTokens = null;

                if (root.TryGetProperty("prompt_eval_count", out var promptEvalCount) && promptEvalCount.TryGetInt32(out var promptCount))
                {
                    promptTokens = promptCount;
                }

                if (root.TryGetProperty("prompt_eval_cached_count", out var promptEvalCachedCount) && promptEvalCachedCount.TryGetInt32(out var cachedCount))
                {
                    cachedInputTokens = cachedCount;
                }

                if (root.TryGetProperty("eval_count", out var evalCount) && evalCount.TryGetInt32(out var count))
                {
                    responseTokens = count;
                }

                if (root.TryGetProperty("usage", out var usage))
                {
                    if (promptTokens is null && usage.TryGetProperty("prompt_tokens", out var promptTokensProp) && promptTokensProp.TryGetInt32(out var promptTokensValue))
                    {
                        promptTokens = promptTokensValue;
                    }

                    if (responseTokens is null && usage.TryGetProperty("completion_tokens", out var completionTokens) && completionTokens.TryGetInt32(out var completionCount))
                    {
                        responseTokens = completionCount;
                    }

                    if (cachedInputTokens is null &&
                        usage.TryGetProperty("prompt_tokens_details", out var promptTokensDetails) &&
                        promptTokensDetails.ValueKind == JsonValueKind.Object &&
                        promptTokensDetails.TryGetProperty("cached_tokens", out var cachedTokens) &&
                        cachedTokens.TryGetInt32(out var cachedTokensValue))
                    {
                        cachedInputTokens = cachedTokensValue;
                    }
                }

                if (promptTokens is not null || responseTokens is not null)
                {
                    // A line that yields prompt/response counts is the terminal usage frame:
                    // an ABSENT cached count means the target saw 0 cached tokens.
                    cachedInputTokens ??= 0;
                    // Defensively clamp cached ≤ total (cached is a subset of the total input).
                    if (promptTokens is not null && cachedInputTokens > promptTokens)
                    {
                        cachedInputTokens = promptTokens;
                    }

                    return (promptTokens, cachedInputTokens, responseTokens);
                }
            }
            catch (JsonException)
            {
                // Not a complete/valid JSON line (e.g. truncated tail); ignore and keep looking.
            }
        }

        return (null, null, null);
    }

    private static bool TryExtractTokensFromTruncatedTail(
        string text,
        out (int? PromptTokens, int? CachedInputTokens, int? ResponseTokens) tokens)
    {
        var span = text.AsSpan();
        int? promptTokens = TryExtractJsonIntField(span, "\"prompt_eval_count\"")
            ?? TryExtractJsonIntField(span, "\"prompt_tokens\"");
        int? cachedInputTokens = TryExtractJsonIntField(span, "\"prompt_eval_cached_count\"")
            ?? TryExtractJsonIntField(span, "\"cached_tokens\"");
        int? responseTokens = TryExtractJsonIntField(span, "\"eval_count\"")
            ?? TryExtractJsonIntField(span, "\"completion_tokens\"");

        if (promptTokens is null && responseTokens is null)
        {
            tokens = default;
            return false;
        }

        cachedInputTokens ??= 0;
        if (promptTokens is not null && cachedInputTokens > promptTokens)
        {
            cachedInputTokens = promptTokens;
        }

        tokens = (promptTokens, cachedInputTokens, responseTokens);
        return true;
    }

    private static int? TryExtractJsonIntField(ReadOnlySpan<char> text, ReadOnlySpan<char> quotedFieldName)
    {
        var searchStart = 0;
        while (searchStart < text.Length)
        {
            var relIdx = text[searchStart..].IndexOf(quotedFieldName, StringComparison.Ordinal);
            if (relIdx < 0)
            {
                return null;
            }

            var absIdx = searchStart + relIdx;
            if (absIdx > 0 && text[absIdx - 1] == '\\')
            {
                searchStart = absIdx + 1;
                continue;
            }

            var pos = absIdx + quotedFieldName.Length;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }

            if (pos >= text.Length || text[pos] != ':')
            {
                searchStart = pos;
                continue;
            }

            pos++;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }

            var numStart = pos;
            while (pos < text.Length && text[pos] >= '0' && text[pos] <= '9')
            {
                pos++;
            }

            var hasValidDelimiter = pos == text.Length ||
                                    char.IsWhiteSpace(text[pos]) ||
                                    text[pos] is ',' or '}' or ']';
            if (pos > numStart && hasValidDelimiter &&
                int.TryParse(text[numStart..pos], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }

            searchStart = pos;
        }

        return null;
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        request.Body.Position = 0;
        return body;
    }

    /// <summary>
    /// Resolves the decided fleet target's derived capability, computes the dynamic context
    /// sizing decision for this request, and rewrites the request body with the selected
    /// bucket. Returns (injected <c>num_ctx</c>, rewritten body) when a rewrite happened,
    /// otherwise (null, null) (disabled, unresolvable URL/digest, capability discovery
    /// failure, or not hardware capable) - the permissive pass-through never blocks the
    /// request.
    /// </summary>
    private async Task<(int? InjectedNumCtx, string? RewrittenBody)> TryApplyDynamicContextSizingAsync(
        HttpContext context,
        RoutingTarget target,
        string modelName,
        int tokenCount,
        string body)
    {
        var dynamicOptions = options.CurrentValue.DynamicContext;
        if (!dynamicOptions.Enabled)
        {
            return (null, null);
        }

        var normalizedName = RoutingDecisionService.NormalizeModelName(modelName);
        OllamaTargetOptions? targetOptions = null;
        foreach (var t in options.CurrentValue.GetEffectiveTargets(logger))
        {
            if (string.Equals(t.Name, target.Value, StringComparison.OrdinalIgnoreCase))
            {
                targetOptions = t;
                break;
            }
        }

        var targetUrl = targetOptions?.Url;

        if (targetOptions is null || string.IsNullOrWhiteSpace(targetUrl) || string.Equals(modelName, "unknown", StringComparison.Ordinal))
        {
            return (null, null);
        }

        try
        {
            var digest = await modelCatalogCache.GetCurrentDigestAsync(targetUrl, context.RequestAborted);
            if (string.IsNullOrEmpty(digest))
            {
                return (null, null);
            }

            var metadata = await capabilityEngine.GetMetadataAsync(targetUrl, modelName, digest, context.RequestAborted);

            ModelThresholds? thresholds = null;
            options.CurrentValue.Models.TryGetValue(normalizedName, out thresholds);

            var capability = capabilityEngine.DeriveCapability(metadata, target.Value, targetOptions, thresholds?.Architecture);
            if (!DynamicContextSizingEngine.IsHardwareSuitable(capability))
            {
                // Stage-1 hard veto (e.g. LargeDense on < 12 GB): never size/rewrite for a
                // hardware-incapable target (the veto ignores activity state entirely).
                logger.LogInformation(
                    "Dynamic context sizing skipped: {Model} is not hardware-suitable on target {Target}.",
                    modelName, target.Value);
                return (null, null);
            }

            var clientNumCtx = DynamicContextPayloadTransformer.ExtractClientNumCtx(body);
            var margin = Math.Max(0, options.CurrentValue.ContextFitMarginTokens);

            // Active per-node recommendation (task #66): the ceiling can only LOWER the
            // effective capacities; the MoE recommended baseline lowers the two-bucket
            // "optimal" bucket (the Auto-Shrink shrink target inherits it). No store /
            // no active pair → both null → every existing decision is byte-identical.
            int? activeCeiling = null;
            if (_recommendations is not null &&
                _recommendations.TryGetNodeContextCeiling(target.Value, modelName, out var recommendationCeiling))
            {
                activeCeiling = recommendationCeiling;
            }

            int? recommendedBaselineTokens = null;
            if (_recommendations is not null &&
                _recommendations.TryGetModelProfile(modelName, out var recommendationProfile))
            {
                foreach (var node in recommendationProfile.Nodes)
                {
                    if (string.Equals(node.Target, target.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        recommendedBaselineTokens = node.BaselineContext;
                        break;
                    }
                }
            }

            var decision = DynamicContextSizingEngine.Decide(
                dynamicOptions,
                capability,
                tokenCount,
                clientNumCtx,
                margin,
                thresholds?.MaxContextTokens,
                activeCeiling,
                recommendedBaselineTokens);

            // Dense clamp-only / ceiling-inject pass-through (task #26 + task #66): the
            // Auto-Shrink Manager is skipped entirely (dense is never bucketed or leased —
            // a dense KV refill costs 300 s+). Clamped / RecommendedCeiling → rewrite
            // options.num_ctx down to the effective ceiling exactly once; PassThrough →
            // the payload is byte-identical, no mode header.
            if (decision.Mode is ContextSizingMode.Clamped or ContextSizingMode.PassThrough or ContextSizingMode.RecommendedCeiling)
            {
                if (decision.Mode is ContextSizingMode.Clamped or ContextSizingMode.RecommendedCeiling)
                {
                    var (clampedBody, clampedInjected) = DynamicContextPayloadTransformer.ApplyExplicitNumCtx(body, decision.InjectedNumCtx);
                    if (clampedInjected is null)
                    {
                        // Unparseable payload: permissive pass-through (never break the body).
                        return (null, null);
                    }

                    var clampedBytes = System.Text.Encoding.UTF8.GetBytes(clampedBody);
                    context.Request.Body = new MemoryStream(clampedBytes);
                    context.Request.ContentLength = clampedBytes.Length;
                    context.Request.Body.Position = 0; // Ready for the forwarder (and the recorder) to read.

                    context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextModeHeader] = decision.Mode.ToString();
                    logger.LogInformation(
                        "Dynamic context sizing (dense {Mode}): {Model} on {Target} - client num_ctx {ClientNumCtx}, effective ceiling {Injected}.",
                        decision.Mode,
                        modelName,
                        target.Value,
                        clientNumCtx?.ToString() ?? "none",
                        clampedInjected.Value);
                    return (clampedInjected, clampedBody);
                }

                return (null, null);
            }

            // MoE two-bucket ladder + Auto-Shrink Manager (Phase 3, item 2): apply the
            // KV-cache-hysteresis lease on top of the stateless engine decision - it may
            // RETAIN an expanded bucket (KV prefix cache preserved) or fire a shrink back
            // to the pre-configured baseline bucket. When the manager is absent (null,
            // pre-lease test pipeline) the engine decision stands.
            int injectedValue = decision.InjectedNumCtx;
            LeaseBucketState? leaseState = null;
            if (_contextShrinkManager is { } shrinkManager)
            {
                var leaseDecision = shrinkManager.Decide(target, normalizedName, decision, dynamicOptions, tokenCount, DateTimeOffset.UtcNow);
                injectedValue = leaseDecision.InjectedNumCtx;
                leaseState = leaseDecision.State;
                if (leaseDecision.State is LeaseBucketState.FreshExpand or LeaseBucketState.ShrunkToBaseline)
                {
                    logger.LogInformation(
                        "Auto-shrink lease {State}: {Model} on {Target} - injected bucket {Injected} (engine wanted {EngineBucket}; trigger: {Trigger}).",
                        leaseDecision.State,
                        modelName,
                        target.Value,
                        injectedValue,
                        decision.InjectedNumCtx,
                        leaseDecision.Trigger?.ToString() ?? "n/a");
                }
            }

            var (rewritten, injected) = DynamicContextPayloadTransformer.Apply(body, injectedValue, dynamicOptions);
            if (injected is null)
            {
                return (null, null);
            }

            var bodyBytes = System.Text.Encoding.UTF8.GetBytes(rewritten);
            context.Request.Body = new MemoryStream(bodyBytes);
            context.Request.ContentLength = bodyBytes.Length;
            context.Request.Body.Position = 0; // Ready for the forwarder (and the recorder) to read.

            // Informational response header: the superset mode vocabulary (task #26) — the
            // lease state when the Auto-Shrink Manager participates (Baseline/FreshExpand/
            // RetainedExpanded/ShrunkToBaseline), otherwise the engine mode (Baseline for
            // the MoE baseline bucket; Expanded when the engine expanded the context).
            var mode = leaseState is { } leaseMode ? leaseMode.ToString() : decision.Mode.ToString();
            context.Response.Headers[OllamaReverseProxyConfig.TelemetryContextModeHeader] = mode;

            logger.LogInformation(
                "Dynamic context sizing: {Model} on {Target} - {Tokens} estimated tokens, client num_ctx {ClientNumCtx}, injected bucket {Injected} (mode {Mode}, baseline {Baseline}, ceiling {Ceiling}, clamped {Clamped}).",
                modelName,
                target.Value,
                tokenCount,
                clientNumCtx?.ToString() ?? "none",
                injected.Value,
                mode,
                decision.BaselineBucket,
                decision.EffectiveCeiling,
                decision.ClientRequestedClamped);

            return (injected, rewritten);
        }
        catch (Exception ex)
        {
            // Permissive pass-through: a sizing miss (network, parse, anything) never blocks
            // inference - the request is forwarded with its original body.
            logger.LogDebug(ex, "Dynamic context sizing failed for {Model} on {Target}; forwarding the request unchanged.", modelName, target.Value);
            return (null, null);
        }
    }
}
