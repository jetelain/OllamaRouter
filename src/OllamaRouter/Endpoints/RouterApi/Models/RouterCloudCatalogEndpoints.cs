using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using static OllamaRouter.Endpoints.RouterApi.Shared.RouterApiSharedHelpers;

namespace OllamaRouter.Endpoints.RouterApi.Models;

/// <summary>
/// Ollama Cloud catalog endpoint (task #180): <c>GET /api/router/cloud/models</c> — the full
/// public Ollama Cloud catalog (server-side <c>https://ollama.com/api/tags</c>, 30-min cached,
/// fail-soft) merged case-insensitively with the fleet-discovered cloud names (the SAME
/// merged fleet + cloud-synthesis names <c>GET /api/router/models</c> uses). Read-only and
/// keyless (the same route class as <c>GET /api/router/models</c> —
/// <c>ApiSecurityPolicy.IsProtectedRoute</c> matches no protected route here); the handler is
/// fail-soft by construction and always answers 200 when the router is up.
/// </summary>
public static class RouterCloudCatalogEndpoints
{
    /// <summary>
    /// Maps the Ollama Cloud catalog endpoint (<c>GET /api/router/cloud/models</c>).
    /// </summary>
    public static WebApplication MapRouterCloudCatalogEndpoints(this WebApplication app)
    {
        app.MapGet("/api/router/cloud/models", async (
            IOptionsMonitor<OllamaRouterOptions> options,
            IServiceProvider serviceProvider,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            var opt = options.CurrentValue;
            var fleetAggregation = serviceProvider.GetService<IFleetAggregationService>();
            var catalogCache = serviceProvider.GetService<IModelCatalogCacheService>();
            var availability = serviceProvider.GetService<ITargetAvailabilityService>();

            // 1. The server-side full catalog (defensive resolution — a minimal host without
            //    the service degrades to fleet-only, mirroring the GetService conventions in
            //    RouterApiSharedHelpers). The service contract is fail-soft; the catch is a
            //    belt-and-braces guard so the endpoint still never 500s.
            OllamaCloudCatalogResult? catalog = null;
            var catalogService = serviceProvider.GetService<IOllamaCloudCatalogService>();
            if (catalogService is not null)
            {
                try
                {
                    catalog = await catalogService.GetCloudModelsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    catalog = null;
                }
            }

            // 2. Fleet-discovered cloud names: the SAME merged fleet + cloud-synthesis names
            //    GET /api/router/models uses (fail-soft internally), filtered to the cloud
            //    convention.
            var fleetCloudNames = new List<string>();
            foreach (var name in await GetFleetModelNamesAsync(
                opt, availability, fleetAggregation, catalogCache, context, cancellationToken).ConfigureAwait(false))
            {
                if (CloudModelNaming.IsCloudModelName(name) && !fleetCloudNames.Contains(name))
                {
                    fleetCloudNames.Add(name);
                }
            }

            // 3. Merge: catalog names first (service order), then the fleet cloud names not
            //    already present — case-insensitive, first-seen wins (the catalog casing
            //    wins on a case-insensitive collision).
            var merged = new List<string>((catalog?.Models.Count ?? 0) + fleetCloudNames.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (catalog is { } catalogResult)
            {
                foreach (var name in catalogResult.Models)
                {
                    if (seen.Add(name))
                    {
                        merged.Add(name);
                    }
                }
            }

            foreach (var name in fleetCloudNames)
            {
                if (seen.Add(name))
                {
                    merged.Add(name);
                }
            }

            // 4. source mapping: Live → "live"; Stale → "stale"; Empty / service
            //    unavailable → "fleet" when the merged list is non-empty, else "none".
            var source = catalog?.Source switch
            {
                OllamaCloudCatalogSource.Live => "live",
                OllamaCloudCatalogSource.Stale => "stale",
                _ => merged.Count > 0 ? "fleet" : "none"
            };

            return Results.Json(
                new RouterCloudModelsResponse(merged, source),
                OllamaRouterJsonSerializerContext.Default.RouterCloudModelsResponse);
        })
        .WithName("GetRouterCloudModels")
        .WithTags("Model Catalog & Cartography")
        .WithSummary("Full Ollama Cloud catalog + fleet-discovered cloud models.")
        .WithDescription("The full public Ollama Cloud catalog (GET https://ollama.com/api/tags on the server, "
            + "30-min cached, fail-soft: a failed fetch serves the last successful catalog as 'stale' for up to "
            + "24 h, then fleet discovery only) merged case-insensitively with the fleet-discovered cloud models "
            + "(catalog order first, fleet extras appended, catalog casing wins on collision). 'source': 'live' "
            + "(fresh ollama.com fetch) | 'stale' (previous catalog served after a failed fetch) | 'fleet' (no "
            + "catalog — fleet discovery only) | 'none' (nothing available). Read-only — no key required in "
            + "default mode.");
        return app;
    }
}
