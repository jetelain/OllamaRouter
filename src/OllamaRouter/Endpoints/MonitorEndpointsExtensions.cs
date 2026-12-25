using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaRouter.Middleware;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Process;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Wallets;

namespace OllamaRouter.Endpoints;

/// <summary>
/// Lightweight, dependency-free monitoring UI: shows the multi-target fleet (per-target
/// liveness, active model, in-flight requests, hardware profile, and the actual context size
/// (daemon-reported via /api/ps <c>context_length</c>)) plus requests currently in progress
/// and the recent request history with model, estimated and actual tokens, and elapsed time.
/// It reads in-memory state from
/// <see cref="IActivityMonitorService"/> and aggregated token statistics (persisted, current day
/// and last 7 days) from <see cref="IActivityStatisticsService"/>, so it has no impact on VRAM.
/// </summary>
public static partial class MonitorEndpointsExtensions
{
    public static WebApplication MapOllamaMonitorEndpoints(this WebApplication app)
    {
        app.MapGet("/monitor/api", async (
            IActivityMonitorService activityMonitor,
            IActivityStatisticsService activityStatistics,
            IOptionsMonitor<OllamaRouterOptions> options,
            ITargetAvailabilityService targetAvailability,
            IModelCatalogCacheService modelCatalogCache,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken) =>
        {
            // Optional enrichment services: null-tolerant so minimal (test) apps that do not
            // register them keep working with the reduced (catalog-only) liveness view.
            var monitorResponse = await BuildMonitorStateResponseAsync(
                activityMonitor,
                activityStatistics,
                options,
                targetAvailability,
                modelCatalogCache,
                cancellationToken,
                includeOverhead: true,
                liveness: serviceProvider.GetService<ITargetLivenessService>(),
                executionTracker: serviceProvider.GetService<ITargetExecutionTracker>(),
                // Task #95: the failure-streak service (null-tolerant; degraded defaults when
                // the service is not registered).
                fleetHardware: serviceProvider.GetService<IFleetHardwareService>(),
                streakService: serviceProvider.GetService<ITargetFailureStreakService>(),
                // Task #178: the per-model pricing service (null-tolerant; minimal test hosts
                // that do not register it keep the legacy global-rate cost math + gate).
                modelPricing: serviceProvider.GetService<IModelPricingService>(),
                // Task #204: the wallet service (null-tolerant; the wallets block is omitted
                // when the service is not registered or no agent has an effective policy).
                agentWallet: serviceProvider.GetService<IAgentWalletService>());

            return Results.Json(monitorResponse, OllamaRouterJsonSerializerContext.Default.MonitorStateResponse);
        });

        app.MapPost("/targets", (TargetsUpdateRequest request, ITargetAvailabilityService targetAvailability) =>
        {
            if (!request.TryAsFlags(out var flags, out var error))
            {
                return Results.Json(
                    new OllamaErrorResponse(error),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            targetAvailability.Update(flags);
            return Results.Ok(new TargetsUpdateResponse(flags));
        });

        app.MapPost("/monitor/reclaim-vram", async (
            [FromQuery] bool? disableTarget,
            IOllamaModelCatalogClient catalogClient,
            ITargetAvailabilityService targetAvailability,
            IOptionsMonitor<OllamaRouterOptions> options,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken) =>
            await ReclaimLocalLegacyAsync(
                disableTarget ?? true, catalogClient, targetAvailability, options,
                serviceProvider.GetService<IContextAutoShrinkManager>(), cancellationToken));

        app.MapPost("/api/models/unload", async (
            [FromQuery] bool? disableTarget,
            IOllamaModelCatalogClient catalogClient,
            ITargetAvailabilityService targetAvailability,
            IOptionsMonitor<OllamaRouterOptions> options,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken) =>
            await ReclaimLocalLegacyAsync(
                disableTarget ?? false, catalogClient, targetAvailability, options,
                serviceProvider.GetService<IContextAutoShrinkManager>(), cancellationToken));

        app.MapGet("/monitor", () => Results.Content(ReadMonitorPageHtml(), "text/html"));

        return app;
    }

    /// <summary>
    /// Shared legacy per-"Local"-target reclaim core for <c>POST /monitor/reclaim-vram</c>
    /// (default <c>disableTarget: true</c>) and <c>POST /api/models/unload</c> (default
    /// <c>false</c>): keeps the exact legacy behavior — "Local" is disabled FIRST (even when
    /// <c>LocalUrl</c> is unconfigured, in which case the response is
    /// <c>success: false</c> + "Local URL is not configured.") and the unload is routed
    /// through the shared per-target <see cref="VramReclaimCore"/>, preserving the legacy
    /// <see cref="ReclaimVramResponse"/> shape byte-for-byte.
    /// </summary>
    private static async Task<IResult> ReclaimLocalLegacyAsync(
        bool shouldDisable,
        IOllamaModelCatalogClient catalogClient,
        ITargetAvailabilityService targetAvailability,
        IOptionsMonitor<OllamaRouterOptions> options,
        IContextAutoShrinkManager? shrinkManager,
        CancellationToken cancellationToken)
    {
        if (shouldDisable)
        {
            DisableLocalTarget(targetAvailability);
        }

        var effectiveTargets = options.CurrentValue.GetEffectiveTargets();
        var localTarget = effectiveTargets.FirstOrDefault(t => string.Equals(t.Name, "Local", StringComparison.OrdinalIgnoreCase))
            ?? effectiveTargets.FirstOrDefault(t => OllamaProcessLauncher.IsLoopback(t.Url));

        var localUrl = localTarget?.Url?.TrimEnd('/');
#pragma warning disable CS0618
        if (string.IsNullOrWhiteSpace(localUrl))
        {
            localUrl = options.CurrentValue.LocalUrl?.TrimEnd('/');
        }
#pragma warning restore CS0618

        if (string.IsNullOrWhiteSpace(localUrl))
        {
            return Results.Ok(new ReclaimVramResponse(
                Success: false,
                Message: "Local URL is not configured.",
                Count: 0,
                UnloadedModels: Array.Empty<string>(),
                LocalDisabled: shouldDisable));
        }

        var result = await VramReclaimCore.ReclaimTargetAsync(
            localTarget ?? new OllamaTargetOptions { Name = "Local", Url = localUrl },
            false, // Already disabled above (legacy pre-disable ordering).
            catalogClient,
            targetAvailability,
            shrinkManager,
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(new ReclaimVramResponse(
            Success: true,
            Message: null,
            Count: result.UnloadedModels.Count,
            UnloadedModels: result.UnloadedModels,
            LocalDisabled: shouldDisable));
    }

    // "Reclaim" behavior: disable the target named "Local" (case-insensitive); when no such
    // target exists in the fleet the availability service ignores the unknown name (skip).
    private static void DisableLocalTarget(ITargetAvailabilityService targetAvailability)
    {
        targetAvailability.Update(
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Local"] = false
            });
    }

    private static string ReadMonitorPageHtml()
    {
        var resourceName = "OllamaRouter.Endpoints.monitor.html";
        using var stream = typeof(MonitorEndpointsExtensions).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' was not found.");
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
