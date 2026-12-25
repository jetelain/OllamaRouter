using OllamaRouter.Options;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace OllamaRouter.ReverseProxy;

/// <summary>
/// Builds the YARP configuration by code: one route/cluster per effective fleet target
/// (<see cref="OllamaRouterOptions.GetEffectiveTargets"/>), selected via the <c>X-Ollama-Target</c>
/// header set by <see cref="Middleware.OllamaRoutingMiddleware"/>. A legacy configuration
/// (LocalUrl/RemoteUrl, no Targets) synthesizes exactly the "Local" and "Remote" targets, so the
/// generated routes/clusters are byte-identical to the previous two-tier configuration.
/// No YARP route is generated for the Cloud pseudo-target (it is relayed through the local
/// instance by the middleware).
/// </summary>
public static class OllamaReverseProxyConfig
{
    /// <summary>
    /// The INTERNAL YARP cluster selector header. Set by the routing middleware to steer
    /// route selection / the dispatch forwarder, and NEVER honored from inbound clients:
    /// <see cref="Middleware.OllamaRoutingMiddleware"/> strips any client-supplied value on
    /// arrival so a client cannot force YARP onto a different cluster than the router's
    /// decision.
    /// </summary>
    public const string TargetHeader = "X-Ollama-Target";

    /// <summary>
    /// The PUBLIC client-facing header. Inbound: a request may carry it to PIN a specific
    /// fleet target for the request (honored when the target is configured, enabled, online
    /// and — for inference endpoints — capable of the requested model; otherwise the
    /// middleware falls back to the normal scoring pipeline). Outbound: the middleware echoes
    /// the finally-served target in the response as the first of the <c>X-OllamaRouter-*</c>
    /// telemetry headers.
    /// </summary>
    public const string PublicTargetHeader = "X-OllamaRouter-Target";

    /// <summary>
    /// The PUBLIC session/agent sticky-routing header. Inbound: a request may carry it to
    /// identify a logical caller session (e.g. an orchestrator agent) so the router keeps
    /// its consecutive turns on the same fleet target (KV-cache stickiness via the
    /// <see cref="Services.Routing.ISessionAffinityService"/> lease store). Outbound: the middleware
    /// echoes the recognized session ID back in the response.
    /// </summary>
    public const string PublicSessionIdHeader = "X-OllamaRouter-Session-Id";

    /// <summary>
    /// The PUBLIC agent sticky-routing header: a fallback identifier for callers that do
    /// not track explicit session IDs. When <see cref="PublicSessionIdHeader"/> is absent
    /// or blank, its value is used as the session ID (the session header always wins when
    /// both are present).
    /// </summary>
    public const string PublicAgentIdHeader = "X-OllamaRouter-Agent-Id";

    /// <summary>
    /// The maximum length of a public session/agent ID in characters: the cap
    /// <see cref="Middleware.OllamaRoutingMiddleware.TryExtractSessionId"/> enforces so a
    /// hostile header can never bloat the in-memory lease store (IDs above the cap are
    /// ignored for routing and can therefore never hold a session-affinity lease — the
    /// task #86 release endpoint takes the idempotent <c>released: false</c> path for them).
    /// </summary>
    public const int PublicSessionIdMaxLength = 256;

    /// <summary>Telemetry response header: the model name dispatched to the target.</summary>
    public const string TelemetryModelHeader = "X-OllamaRouter-Model";

    /// <summary>
    /// Telemetry response header (task #66): the virtual ROLE alias the request was
    /// addressed with (<c>basic</c> / <c>agentic_chat</c> / <c>software_architect</c> /
    /// <c>senior_developer</c> / <c>junior_developer</c>) when a translation to the native
    /// model happened. Absent when the request used a literal model name (no translation).
    /// </summary>
    public const string TelemetryRoleHeader = "X-OllamaRouter-Role";

    /// <summary>Telemetry response header: the estimated prompt token count for the request.</summary>
    public const string TelemetryEstimatedTokensHeader = "X-OllamaRouter-Estimated-Tokens";

    /// <summary>
    /// Telemetry response header (task #61): the dispatch path used for the finally-served
    /// candidate — <c>yarp</c> (same-protocol zero-copy forward) or <c>converter</c> (protocol
    /// translation through the target's IChatClient + response encoder).
    /// </summary>
    public const string DispatchModeHeader = "X-OllamaRouter-Dispatch-Mode";

    /// <summary>
    /// Telemetry response header: the effective <c>num_ctx</c> the router ASSIGNED to the
    /// request (dynamic context sizing injected/clamped a bucket, including any client-value
    /// clamping). Absent when no sizing decision rewrote the request.
    /// </summary>
    public const string TelemetryContextSizeHeader = "X-OllamaRouter-Context-Size";

    /// <summary>
    /// Telemetry response header: the Auto-Shrink lease mode of the request (retained /
    /// fresh-expanded / shrunk / baseline) when the Auto-Shrink Manager participates.
    /// </summary>
    public const string TelemetryContextModeHeader = "X-OllamaRouter-Context-Mode";

    /// <summary>
    /// Telemetry response header indicating an emergency fallback policy was applied (e.g. "LargestCapacityOverflow").
    /// </summary>
    public const string FallbackHeader = "X-OllamaRouter-Fallback";

    /// <summary>
    /// Telemetry response header warning that requested context exceeds capacity and was clamped to ceiling.
    /// </summary>
    public const string ContextWarningHeader = "X-OllamaRouter-Context-Warning";

    /// <summary>
    /// Telemetry response header (task #199): the agent's governing remaining paid-cloud
    /// budget in USD, invariant-culture <c>F4</c>-formatted (e.g. <c>12.3456</c>), or the
    /// literal <c>unlimited</c> when the agent's wallet policy configures NO caps at all
    /// (maintainer-confirmed 2026-12-16 — the wallet family's
    /// <c>ok|warn|blocked|unlimited</c> vocabulary of tasks #200/#204). Emitted ONLY for
    /// governed agents (an explicit <c>Wallets:Agents</c> policy or the <c>"*"</c>
    /// wildcard); unlimited agents emit no wallet headers at all.
    /// </summary>
    public const string WalletRemainingHeader = "X-OllamaRouter-Wallet-Remaining";

    /// <summary>
    /// Telemetry response header (task #199): the agent's wallet evaluation status —
    /// lowercase <c>ok</c> / <c>warn</c> / <c>blocked</c> (never <c>unlimited</c> —
    /// unlimited agents emit nothing). Emitted ONLY for governed agents, both on dispatched
    /// requests (via the pre-dispatch telemetry block + the OnStarting re-assert) and on the
    /// wallet <c>429</c> short-circuits (which carry ONLY this header pair).
    /// </summary>
    public const string WalletStatusHeader = "X-OllamaRouter-Wallet-Status";

    /// <summary>
    /// Telemetry response header (task #199): emitted ONLY under <c>Warn</c> enforcement
    /// when the request's estimated cloud cost exceeds the agent's remaining budget (cost
    /// visibility only — the request still dispatches normally). The blocking (<c>429</c>)
    /// paths carry the status header instead, never this warning.
    /// </summary>
    public const string WalletWarningHeader = "X-OllamaRouter-Wallet-Warning";

    public const string LocalTarget = "Local";
    public const string RemoteTarget = "Remote";

    public static (IReadOnlyList<RouteConfig> Routes, IReadOnlyList<ClusterConfig> Clusters) Build(OllamaRouterOptions options)
    {
        var routes = new List<RouteConfig>();
        var clusters = new List<ClusterConfig>();

        foreach (var target in options.GetEffectiveTargets())
        {
            // The header match value is the target name exactly as configured (the route
            // selector is case-sensitive), while the ids embed the name so each target gets
            // a distinct route/cluster/destination.
            routes.Add(BuildRoute($"{target.Name}Route", $"{target.Name}Cluster", target.Name!));
            clusters.Add(BuildCluster($"{target.Name}Cluster", $"{target.Name}Ollama", target.Url!));
        }

        return (routes, clusters);
    }

    private static RouteConfig BuildRoute(string routeId, string clusterId, string targetHeaderValue) => new()
    {
        RouteId = routeId,
        ClusterId = clusterId,
        Match = new RouteMatch
        {
            Path = "/{**catch-all}",
            Headers =
            [
                new RouteHeader
                {
                    Name = TargetHeader,
                    Values = [targetHeaderValue]
                }
            ]
        },
        Transforms =
        [
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RequestHeaderRemove"] = "Authorization"
            }
        ]
    };

    // Ollama can take a long time to respond (model cold start, long generations),
    // so the default 100s YARP activity timeout is extended to avoid the proxy
    // cancelling the request while the response body is still being streamed.
    private static readonly TimeSpan ActivityTimeout = TimeSpan.FromMinutes(15);

    private static ClusterConfig BuildCluster(string clusterId, string destinationId, string address) => new()
    {
        ClusterId = clusterId,
        HttpRequest = new ForwarderRequestConfig
        {
            ActivityTimeout = ActivityTimeout
        },
        Destinations = new Dictionary<string, DestinationConfig>
        {
            [destinationId] = new() { Address = address }
        }
    };
}
