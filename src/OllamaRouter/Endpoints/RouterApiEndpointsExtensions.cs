using System.Reflection;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.Admin;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Cartography;
using OllamaRouter.Endpoints.RouterApi.Config;
using OllamaRouter.Endpoints.RouterApi.Context;
using OllamaRouter.Endpoints.RouterApi.Fleet;
using OllamaRouter.Endpoints.RouterApi.Info;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Endpoints.RouterApi.Preload;
using OllamaRouter.Endpoints.RouterApi.Recommendations;
using OllamaRouter.Endpoints.RouterApi.Sessions;
using OllamaRouter.Endpoints.RouterApi.SessionAffinity;
using OllamaRouter.Endpoints.RouterApi.Targets;
using OllamaRouter.Endpoints.RouterApi.Vram;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.Endpoints;

/// <summary>
/// Lightweight, programmatic management API for the OllamaRouter gateway. This class is a
/// thin composer: it invokes the per-area endpoint mappers under
/// <c>OllamaRouter.Endpoints.RouterApi</c> (<see cref="RouterApi.Info.RouterInfoEndpoints"/>,
/// <see cref="RouterApi.Fleet.RouterFleetEndpoints"/>, <see cref="RouterApi.Benchmark.RouterBenchmarkEndpoints"/>,
/// <see cref="RouterApi.Models.RouterModelsEndpoints"/>, <see cref="RouterApi.Cartography.RouterCartographyEndpoints"/>,
/// <see cref="RouterApi.Vram.RouterVramEndpoints"/>, <see cref="RouterApi.Context.RouterContextEndpoints"/>,
/// <see cref="RouterApi.Preload.RouterPreloadEndpoints"/>, <see cref="RouterApi.Config.RouterConfigEndpoints"/>,
/// <see cref="RouterApi.Targets.RouterTargetsEndpoints"/>, <see cref="RouterApi.ApiKeys.RouterApiKeysEndpoints"/>,
/// <see cref="RouterApi.Sessions.RouterSessionUsageEndpoints"/>,
/// <see cref="RouterApi.Agents.RouterAgentUsageEndpoints"/>,
/// <see cref="RouterApi.SessionAffinity.RouterSessionAffinityEndpoints"/>,
/// <see cref="RouterApi.Wallets.RouterWalletEndpoints"/>,
/// <see cref="RouterApi.Admin.RouterAdminEndpoints"/>,
/// <see cref="RouterApi.Recommendations.RouterRecommendationEndpoints"/>)
/// in the exact original registration order, which global route matching depends on
/// (in particular the catch-all <c>/api/router/models/{*modelName}</c> vs
/// <c>POST /api/router/models/{*tail}</c> pair — the task-#126 LITERAL
/// <c>POST /api/router/models/uninstall</c> route outranks both by route scoring, so it
/// coexists with them regardless of registration position — and the position of the
/// <c>POST /api/router/fleet/unload</c> alias).
/// </summary>
public static class RouterApiEndpointsExtensions
{
    /// <summary>
    /// Maps the full OllamaRouter management API: the 46 operations of the 18 per-area
    /// endpoint groups, registered in the original order (the admin & lifecycle and the
    /// role-recommendation areas are appended last — append-last preserves the global
    /// route-matching order documented in the class summary; the literal
    /// <c>POST /api/router/models/uninstall</c> route (task #126) outranks the
    /// <c>models</c> catch-alls by route scoring, so its registration position after the
    /// preload group is documentation, not correctness).
    /// </summary>
    public static WebApplication MapOllamaRouterApiEndpoints(this WebApplication app)
    {
        app.MapRouterInfoEndpoints();
        app.MapRouterFleetEndpoints();
        app.MapRouterBenchmarkEndpoints();
        app.MapRouterModelsEndpoints();
        app.MapRouterCloudCatalogEndpoints();
        app.MapRouterCartographyEndpoints();
        app.MapRouterVramEndpoints();
        app.MapRouterContextEndpoints();
        app.MapRouterPreloadEndpoints();
        app.MapRouterModelUninstallEndpoints();
        app.MapRouterConfigEndpoints();
        app.MapRouterTargetsEndpoints();
        app.MapRouterApiKeysEndpoints();
        app.MapRouterSessionUsageEndpoints();
        app.MapRouterAgentUsageEndpoints();
        app.MapRouterWalletEndpoints();
        app.MapRouterSessionAffinityEndpoints();
        app.MapRouterAdminEndpoints();
        app.MapRouterRecommendationEndpoints();
        return app;
    }

    /// <summary>
    /// The router version: the assembly informational version (AOT-preserved), reported by
    /// <c>GET /api/router/info</c> and reused by the OpenAPI document's <c>info.version</c>
    /// (task #51) so the two can never drift.
    /// </summary>
    internal static string GetRouterVersion() =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0";
}
