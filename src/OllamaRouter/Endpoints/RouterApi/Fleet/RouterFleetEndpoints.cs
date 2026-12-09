using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaRouter.Middleware;
using OllamaRouter.Endpoints.RouterApi.Shared;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Preload;
using OllamaRouter.Services.Routing;
using System.Text.Json;
using static OllamaRouter.Endpoints.RouterApi.Shared.RouterApiSharedHelpers;

namespace OllamaRouter.Endpoints.RouterApi.Fleet;

/// <summary>
/// The fleet topology + hardware profiling endpoints of the OllamaRouter programmatic
/// management API:
/// <list type="bullet">
/// <item><c>GET /api/router/fleet</c> — the full fleet hardware topology: every configured
/// target (in configuration order) plus the Cloud pseudo-target (last), with real-time
/// liveness state, last-probe latency, detected GPU hardware (local workstation only),
/// in-flight request count, the resident model list (active model = first, full list in
/// <c>execution.residentModels</c>), the best-effort daemon-observed keep-alive of the first
/// resident model, the CONFIGURED effective preload keep-alive policy + source
/// (<c>preload.keepAliveSeconds</c> / <c>preload.keepAliveSource</c>; the Cloud row carries none),
/// the active KV-cache context lease and the active-session count within the reservation window
/// (task #77).</item>
/// </list>
/// </summary>

public static class RouterFleetEndpoints
{
    /// <summary>
    /// Maps the fleet topology endpoints (<c>/api/router/fleet</c>, <c>/api/router/hardware</c>, <c>/api/router/fleet/hardware</c>).
    /// </summary>
    public static WebApplication MapRouterFleetEndpoints(this WebApplication app)
    {
        app.MapGet("/api/router/fleet", async (
            IOptionsMonitor<OllamaRouterOptions> options,
            ITargetAvailabilityService targetAvailability,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken) =>
        {
            var response = await BuildFleetResponseAsync(options, targetAvailability, serviceProvider, cancellationToken);
            return Results.Json(response, OllamaRouterJsonSerializerContext.Default.RouterFleetResponse);
        })
        .WithName("GetRouterFleet")
        .WithTags("Identity & Fleet")
        .WithSummary("Full fleet hardware topology with real-time liveness, execution and preload-keep-alive residency state.")
        .WithDescription("Every configured target (configuration order) plus the Cloud pseudo-target (last), each with real-time "
            + "liveness state (Online/Offline/Probing), last-probe latency, detected GPU hardware (local workstation only), "
            + "in-flight request count, the resident model list (execution.activeModel = FIRST loaded model, "
            + "execution.residentModels = the FULL in-memory tracker-snapshot list, [] when idle), the best-effort daemon-observed "
            + "keep-alive of the first resident model (execution.activeKeepAliveSeconds, omitted when the daemon does not report "
            + "it — observed ≠ configured), the CONFIGURED router-owned effective preload keep-alive policy "
            + "(preload.keepAliveSeconds; -1 = resident indefinitely) and its source discriminator (preload.keepAliveSource: "
            + "explicit/class/default; omitted for the Cloud row, which never hosts models), the active KV-cache context lease "
            + "and activeSessions (the sessions active on the target within the SessionReservationWindowSeconds window, task #77). "
            + "The Cloud pseudo-target is never probed or tracked: 'Online' iff cloud overflow is enabled, it never carries a "
            + "loaded model (residentModels: []), an in-flight request, an active session, a context lease, a preload policy or a "
            + "latency measurement. The full model→node→footprint read is GET /api/router/cartography (loadedModels[]). "
            + "Snapshot-only: no /api/ps or other daemon HTTP calls on this path (never 5xx, never hangs; stale data flagged as today). "
            + "Read-only — no key required in default mode.");
        // Fleet hardware profiling engine: the local node's own profile (cached after the
        // first probe), the full fleet topology (parallel peer probes, fail-soft per node),
        // and the manual profile push (for bare Ollama targets without a router daemon).
        app.MapGet("/api/router/hardware", async (IHardwareProfileProvider provider, CancellationToken cancellationToken) =>
        {
            var profile = await provider.GetLocalProfileAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(profile, OllamaRouterJsonSerializerContext.Default.NodeHardwareProfile);
        })
        .WithName("GetRouterHardware")
        .WithTags("Hardware Profiling")
        .WithSummary("The local node's own hardware profile.")
        .WithDescription("Fleet hardware profiling engine: the local node's own profile (CPU/system-memory/GPU probe, "
            + "cached after the first probe). Read-only — no key required in default mode.");
        app.MapGet("/api/router/fleet/hardware", async (IFleetHardwareService fleetHardware, CancellationToken cancellationToken) =>
        {
            var nodes = await fleetHardware.GetFleetHardwareAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(new RouterFleetHardwareResponse(nodes), OllamaRouterJsonSerializerContext.Default.RouterFleetHardwareResponse);
        })
        .WithName("GetRouterFleetHardware")
        .WithTags("Hardware Profiling")
        .WithSummary("Fleet hardware topology of every fleet node.")
        .WithDescription("The full fleet topology: parallel peer probes of the remote router daemons (their own local profile "
            + "endpoints), fail-soft per node (unreachable nodes degrade to their last stored profile or are absent). "
            + "The 'source' discriminator of each row is the profile provenance: \"local\" (the daemon's own local probe), "
            + "\"ssh\" (the daemon-side ssh probe of task #143), \"manual\" (an externally pushed profile), \"persisted\" (a "
            + "stored profile served from disk), \"peer\" (a live peer-daemon probe) or \"none\" (nothing known). "
            + "The Cloud pseudo-target is never a fleet hardware node (it has no Ollama daemon to probe). Read-only — no key "
            + "required in default mode.");
        app.MapPut("/api/router/fleet/hardware/{targetName}", async (HttpRequest request, string targetName, IFleetHardwareService fleetHardware, CancellationToken cancellationToken) =>
        {
            NodeHardwareProfile? profile = null;
            try
            {
                profile = await JsonSerializer.DeserializeAsync(
                    request.Body,
                    OllamaRouterJsonSerializerContext.Default.NodeHardwareProfile,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                // Malformed JSON body → 400 below.
            }

            if (profile is null || string.IsNullOrWhiteSpace(profile.NodeName))
            {
                return Results.Json(
                    new OllamaErrorResponse("invalid or missing hardware profile body"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var stored = await fleetHardware.UpsertProfileAsync(targetName, profile, cancellationToken).ConfigureAwait(false);
            if (!stored)
            {
                return Results.Json(
                    new OllamaErrorResponse($"target not found: {targetName}"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }

            return Results.Json(profile, OllamaRouterJsonSerializerContext.Default.NodeHardwareProfile);
        })
        .WithName("PutRouterFleetHardwareProfile")
        .WithTags("Hardware Profiling")
        .WithSummary("Manually store a hardware profile for a target (protected: API key required).")
        .WithDescription("Manual profile push for bare Ollama targets without a router daemon. Request body: a NodeHardwareProfile "
            + "JSON with a non-empty 'nodeName' (missing → 400 OllamaErrorResponse); unknown targetName → 404. On success the "
            + "stored profile is echoed (200). Protected by the API-key middleware (default protected set).");
        // Task #143: the daemon-side EXPLICIT hardware probe — on LINUX the single embedded bash
        // probe script (the only bash collector) run locally via `bash` (stdin) for the local
        // workstation target, or base64-over-ssh (key-based, BatchMode, 30 s bound) for remote
        // targets with a configured sshUser; the digest result is stored with the provenance
        // label "local"/"ssh" and REPLACES whatever was stored (an explicit probe is
        // authoritative — it overwrites even "manual" profiles). Task #212: on NON-Linux local
        // hosts (Windows/macOS) there is NO bash probe script — the local target is instead
        // refreshed through the native IHardwareProfileProvider (the same source
        // FleetHardwareService serves for local rows on every OS), never the bash script and
        // never zeroed Linux telemetry. The store is only touched AFTER a successful probe (a
        // probe failure never clobbers the stored state).
        app.MapPost("/api/router/fleet/hardware/{targetName}/probe", async (
            IOptionsMonitor<OllamaRouterOptions> options,
            LinuxHardwareProbeExecutor probeExecutor,
            IHardwareProfileProvider localProfileProvider,
            IFleetHardwareService fleetHardware,
            string targetName,
            CancellationToken cancellationToken) =>
        {
            var targets = options.CurrentValue.GetEffectiveTargets();
            var target = targets.FirstOrDefault(t =>
                string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                return Results.Json(
                    new OllamaErrorResponse($"target not found: {targetName}"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }

            LinuxProbeResult outcome;
            string source;
            if (FleetHardwareService.IsLocalWorkstationTarget(target))
            {
                source = "local";
                outcome = await ProbeLocalTargetAsync(
                    probeExecutor, localProfileProvider, OperatingSystem.IsLinux(), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(target.SshUser))
                {
                    return Results.Json(
                        new OllamaErrorResponse(
                            $"target '{targetName}' has no sshUser configured; set sshUser via PUT /api/router/targets/{targetName} before probing"),
                        OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                        statusCode: StatusCodes.Status400BadRequest);
                }

                source = "ssh";
                outcome = await probeExecutor.ProbeRemoteAsync(target, cancellationToken).ConfigureAwait(false);
            }

            if (outcome.Profile is not { } profile)
            {
                // Probe failure (launch failure / unreachable host / ssh auth failure / timeout /
                // missing markers): 502 with the readable cause; the stored profile is UNTOUCHED
                // (the store is only written after a successful digest).
                return Results.Json(
                    new OllamaErrorResponse(outcome.Error ?? "the hardware probe failed"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status502BadGateway);
            }

            var stored = await fleetHardware.StoreProbeProfileAsync(targetName, profile, source, cancellationToken)
                .ConfigureAwait(false);
            if (!stored)
            {
                // Defensive: the membership check above already passed; a concurrent target
                // removal can drop it in between the check and the store.
                return Results.Json(
                    new OllamaErrorResponse($"target not found: {targetName}"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }

            return Results.Json(profile, OllamaRouterJsonSerializerContext.Default.NodeHardwareProfile);
        })
        .WithName("PostRouterFleetHardwareProbe")
        .WithTags("Hardware Profiling")
        .WithSummary("Runs the daemon-side explicit hardware probe for a target (protected: API key required).")
        .WithDescription("Runs the daemon-side explicit hardware probe (task #143). On a Linux host the single embedded bash probe script "
            + "is digested with the shared C# digest engine; the local workstation target runs the script via `bash` and stores the result with "
            + "provenance \"local\". On a NON-Linux host (Windows/macOS) the local workstation target is refreshed through the native "
            + "IHardwareProfileProvider instead — the bash probe script never runs there (task #212). A remote target requires a configured "
            + "'sshUser' (missing → 400) and runs the script over "
            + "ssh to {sshUser}@{host} on sshPort (default 22) with KEY-BASED authentication only (the ssh user's installed "
            + "private key — no password support), BatchMode non-interactive hardening and a 30 s bound, storing the result with "
            + "provenance \"ssh\". An explicit probe is AUTHORITATIVE: it replaces the stored profile (including \"manual\" ones). "
            + "On success (200) the stored profile is echoed (a NodeHardwareProfile). Failures: 404 unknown target, 400 remote "
            + "target without sshUser, 502 probe failure (unreachable host, ssh auth failure, timeout, non-Linux remote, missing "
            + "marker frame — the stored profile is untouched). Protected by the API-key middleware (default protected set — "
            + "it launches an outbound ssh). No request body.");
        return app;
    }

    /// <summary>
    /// Local-workstation-target probe dispatch (task #212 seam; internal for unit testing).
    /// On Linux the embedded bash probe script runs via <see cref="LinuxHardwareProbeExecutor"/>;
    /// on Windows/macOS there is NO bash probe script — the native
    /// <see cref="IHardwareProfileProvider"/> profile is the authoritative local source (the same
    /// source <see cref="FleetHardwareService"/> serves for local rows on every OS), so the bash
    /// script never runs and zeroed Linux telemetry is never stored. The provider is fail-soft by
    /// contract (never throws, never returns null), so no error mapping is needed here.
    /// </summary>
    /// <param name="isLinuxHost">Passed explicitly (rather than calling
    /// <see cref="OperatingSystem.IsLinux()"/> inline) so tests exercise both branches on any host.</param>
    internal static async Task<LinuxProbeResult> ProbeLocalTargetAsync(
        LinuxHardwareProbeExecutor probeExecutor,
        IHardwareProfileProvider localProfileProvider,
        bool isLinuxHost,
        CancellationToken cancellationToken)
    {
        if (!isLinuxHost)
        {
            return LinuxProbeResult.Success(await localProfileProvider
                .GetLocalProfileAsync(cancellationToken).ConfigureAwait(false));
        }

        return await probeExecutor.ProbeLocalAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    //  GET /api/router/fleet
    // ------------------------------------------------------------------

    private static async Task<RouterFleetResponse> BuildFleetResponseAsync(
        IOptionsMonitor<OllamaRouterOptions> options,
        ITargetAvailabilityService targetAvailability,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        var opt = options.CurrentValue;
        var effectiveTargets = opt.GetEffectiveTargets();
        var availability = targetAvailability.GetSnapshot();
        var liveness = serviceProvider.GetService<ITargetLivenessService>();
        var livenessEntries = liveness?.GetEntries();
        var executionTracker = serviceProvider.GetService<ITargetExecutionTracker>();
        var leaseSnapshot = serviceProvider.GetService<IContextAutoShrinkManager>()?.GetLeaseSnapshot();
        var modelCatalogCache = serviceProvider.GetService<IModelCatalogCacheService>();
        var fleetHardware = serviceProvider.GetService<IFleetHardwareService>();

        // Active-session reservation window (task #77): per-target active-session counts within
        // the window; the null-safe service resolution keeps the endpoint live when the store
        // is not registered (count 0).
        var sessionAffinity = serviceProvider.GetService<ISessionAffinityService>();
        var reservationWindow = TimeSpan.FromSeconds(Math.Max(0, opt.SessionReservationWindowSeconds));

        // Task #95 (failure-streak observability): resolve the shared singleton ONCE (the same
        // instance the routing middleware gates on); null-tolerant — hosts without the service
        // degrade to the 0/"Closed"/omitted defaults via FailureStreakWire.Describe.
        var streakService = serviceProvider.GetService<ITargetFailureStreakService>();

        var targets = new List<RouterTargetItem>(effectiveTargets.Count + 1);
        foreach (var target in effectiveTargets)
        {
            var name = target.Name!;
            var routingTarget = (RoutingTarget)name;
            var enabled = availability.Flags.TryGetValue(routingTarget, out var targetEnabled) ? targetEnabled : true;

            // Liveness: prefer the raw (non-TTL) liveness state machine; fall back to the
            // catalog-based check when the liveness service is not registered.
            string livenessText;
            long? latencyMs = null;
            if (livenessEntries is { } entries && entries.TryGetValue(routingTarget, out var entry))
            {
                livenessText = entry.State switch
                {
                    TargetLivenessState.Online => "Online",
                    TargetLivenessState.Offline => "Offline",
                    _ => "Probing"
                };
                latencyMs = entry.State == TargetLivenessState.Online ? entry.LastProbeLatencyMs : null;
            }
            else
            {
                livenessText = await CatalogHasAnyModelsAsync(modelCatalogCache, target.Url, cancellationToken)
                    ? "Online"
                    : "Offline";
            }

            var executionState = executionTracker?.GetState(routingTarget);
            var activeModel = executionState?.LoadedModels.FirstOrDefault()?.Name;
            var inFlight = executionState?.InFlightRequests ?? 0;
            var activeSessions = sessionAffinity is not null ? sessionAffinity.GetActiveSessionCount(routingTarget, reservationWindow) : 0;

            // Task #45 (residency visibility): the FULL resident model list (tracker order, [] when
            // idle) and the best-effort daemon-observed keep-alive of the FIRST resident model
            // (null → omitted); snapshot-only reads, no new HTTP calls.
            var residentModels = executionState?.LoadedModels is { } loaded
                ? loaded.Select(m => m.Name).ToArray()
                : [];
            var activeKeepAliveSeconds = executionState?.LoadedModels.FirstOrDefault()?.KeepAliveSeconds;

            // Task #45: the CONFIGURED (router-owned) effective preload keep-alive policy + source
            // (shared single source of truth with the preload load path).
            var preloadResolution = PreloadKeepAlivePolicy.ResolvePreloadKeepAlive(target, opt, fleetHardware);

            // Task #95: the failure-streak read model (streak / wire circuit state / remaining
            // cooldown seconds; degraded defaults when the streak service is not registered).
            var (streak, circuitState, cooldownRemainingSeconds) = FailureStreakWire.Describe(
                streakService, routingTarget, opt.MaxConsecutiveFailures, opt.FailureStreakCooldownSeconds);

            // speedFactor: always present; null when the effective factor is 1.0 (unset/default),
            // consistent with maxVramMB's nullable semantics.
            var speedFactor = target.GetEffectiveSpeedFactor();

            // Hardware details served directly from the cached fleet hardware store
            // (all targets, including local, without initiating redundant local probes).
            NodeHardwareProfile? nodeProfile = null;
            try
            {
                nodeProfile = fleetHardware?.GetProfile(name);
            }
            catch
            {
                nodeProfile = null;
            }

            string gpuVendor = "Unknown";
            string? gpuName = null;
            IReadOnlyList<string> devices = Array.Empty<string>();

            if (nodeProfile is not null)
            {
                if (nodeProfile.Gpus.Count > 0)
                {
                    gpuVendor = nodeProfile.Gpus[0].Vendor;
                    gpuName = nodeProfile.Gpus[0].ModelName;
                    devices = nodeProfile.Gpus.Select(FormatGpuDevice).ToArray();
                }
                else if (nodeProfile.IsUnifiedMemory)
                {
                    gpuVendor = string.Equals(nodeProfile.Architecture, "arm64", StringComparison.OrdinalIgnoreCase)
                        ? "Apple"
                        : "Unified";
                    gpuName = $"{nodeProfile.Architecture} Unified Memory";
                    devices = [nodeProfile.SystemRamMB > 0 ? $"{gpuName} ({nodeProfile.SystemRamMB} MB)" : gpuName];
                }
            }

            targets.Add(new RouterTargetItem(
                Name: name,
                Url: target.Url,
                Enabled: enabled,
                Liveness: livenessText,
                LatencyMs: latencyMs,
                Location: TargetLocationClassifier.ToWireValue(TargetLocationClassifier.Classify(target)),
                Hardware: new RouterTargetHardware(
                    GpuVendor: gpuVendor,
                    Devices: devices,
                    MaxVramMB: target.GetEffectiveMaxVramMB(fleetHardware),
                    MaxParallel: target.MaxParallel,
                    SpeedFactor: speedFactor == 1.0 ? null : speedFactor,
                    IsUnifiedMemory: nodeProfile?.IsUnifiedMemory ?? false,
                    SystemRamMB: nodeProfile?.SystemRamMB is { } ram and > 0 ? ram : null,
                    MemoryType: nodeProfile is null ? null : DescribeMemoryTier(nodeProfile),
                    BandwidthGBs: nodeProfile?.EffectiveBandwidthGBs is { } bw and > 0 ? bw : null,
                    GpuName: gpuName),
                Execution: new RouterTargetExecution(
                    InFlightRequests: inFlight,
                    ActiveModel: activeModel,
                    ContextAllocation: FormatContextAllocation(routingTarget, leaseSnapshot),
                    ActiveSessions: activeSessions,
                    ResidentModels: residentModels,
                    ActiveKeepAliveSeconds: activeKeepAliveSeconds),
                Preload: new RouterTargetPreload(
                    KeepAliveSeconds: preloadResolution.Seconds,
                    KeepAliveSource: preloadResolution.Source),
                // Task #95: the circuit-breaker read model of the target's failure streak
                // (FailureStreakWire = the single source of truth shared by fleet / cartography /
                // monitor).
                FailureStreak: streak,
                CircuitState: circuitState,
                CooldownRemainingSeconds: cooldownRemainingSeconds));
        }

        // The Cloud pseudo-target is never probed/tracked: it is "Online" iff cloud is
        // enabled, never has a loaded model or in-flight requests, and never carries a
        // context lease, an active session (it is never leased) or a latency measurement.
        var cloudEnabled = opt.CloudOverflow.Enabled;
        var cloudFlag = availability.Flags.TryGetValue(RoutingTarget.Cloud, out var cloudEnabledFlag) ? cloudEnabledFlag : cloudEnabled;
        targets.Add(new RouterTargetItem(
            Name: RoutingTarget.Cloud.Value,
            Url: null,
            Enabled: cloudFlag,
            Liveness: cloudEnabled ? "Online" : "Offline",
            LatencyMs: null,
            Location: TargetLocationClassifier.ToWireValue(TargetLocation.Cloud),
            Hardware: new RouterTargetHardware(
                GpuVendor: "Cloud",
                Devices: new[] { "Cloud Overflow" },
                MaxVramMB: null,
                MaxParallel: 10,
                SpeedFactor: null,
                GpuName: "Cloud Overflow"),
            Execution: new RouterTargetExecution(
                InFlightRequests: 0,
                ActiveModel: null,
                ContextAllocation: "baseline",
                ActiveSessions: 0,
                ResidentModels: []), // Cloud never hosts models (no policy, no observed keep-alive).
            Preload: null));

        return new RouterFleetResponse(targets);
    }

    private static string FormatGpuDevice(GpuDeviceProfile gpu)
    {
        var displayName = gpu.ModelName.StartsWith(gpu.Vendor, StringComparison.OrdinalIgnoreCase)
            ? gpu.ModelName
            : $"{gpu.Vendor} {gpu.ModelName}";
        return gpu.VramMB > 0 ? $"{displayName} ({gpu.VramMB} MB)" : displayName;
    }

    /// <summary>
    /// Human-readable memory tier label for the fleet view: the system RAM tier wins
    /// ("DDR5", "LPDDR5X", "AppleUnified"), falling back to the fastest GPU VRAM tier
    /// ("GDDR6X", "HBM3") and finally "Unknown".
    /// </summary>
    private static string DescribeMemoryTier(NodeHardwareProfile profile)
    {
        // Canonical tier labels (spec examples: "DDR5", "LPDDR5X", "AppleUnified", "GDDR6X").
        var ramLabel = profile.SystemRamType switch
        {
            SystemRamType.Ddr3 => "DDR3",
            SystemRamType.Ddr4 => "DDR4",
            SystemRamType.Ddr5 => "DDR5",
            SystemRamType.LpDdr5X => "LPDDR5X",
            SystemRamType.AppleUnified => "AppleUnified",
            _ => null
        };
        if (ramLabel is not null)
        {
            return ramLabel;
        }

        if (profile.Gpus is { Count: > 0 })
        {
            var types = profile.Gpus.Select(g => g.VramType)
                .Where(t => !string.IsNullOrWhiteSpace(t) && !string.Equals(t, "Unknown", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .ToList();
            if (types.Count > 0)
            {
                return string.Join("/", types);
            }
        }

        return "Unknown";
    }
}
