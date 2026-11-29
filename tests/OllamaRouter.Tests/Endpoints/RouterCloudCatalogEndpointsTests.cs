using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using OllamaRouter.Endpoints;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Endpoints;

/// <summary>
/// Task #180: in-process <c>WebApplication</c> tests of <c>GET /api/router/cloud/models</c>
/// (same harness pattern as <c>RouterModelApiEndpointsTests</c>): the catalog-first,
/// fleet-appended case-insensitive merge, the <c>source</c> mapping (live / stale / fleet /
/// none), the minimal-host degradation (service unregistered → fleet-only, never 500) and
/// the keyless read-only route class (no Authorization header in default mode).
/// </summary>
public class RouterCloudCatalogEndpointsTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public Harness(WebApplication app, HttpClient client)
        {
            App = app;
            Client = client;
        }

        public WebApplication App { get; }

        public HttpClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static async Task<Harness> CreateTestAppAsync(
        OllamaRouterOptions options,
        IOllamaCloudCatalogService? catalogService = null,
        Mock<IFleetAggregationService>? fleetAggregation = null,
        Mock<ITargetAvailabilityService>? availability = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IOptionsMonitor<OllamaRouterOptions>>(
            new TestOptionsMonitor<OllamaRouterOptions>(options));
        builder.Services.AddMemoryCache();
        if (catalogService is not null)
        {
            builder.Services.AddSingleton(catalogService);
        }

        if (fleetAggregation is not null)
        {
            builder.Services.AddSingleton(fleetAggregation.Object);
        }

        if (availability is not null)
        {
            builder.Services.AddSingleton(availability.Object);
        }

        var app = builder.Build();
        app.MapOllamaRouterApiEndpoints();
        await app.StartAsync();
        return new Harness(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static OllamaRouterOptions CloudOptions(
        bool cloudEnabled = true,
        string? cloudDefaultModel = null,
        string? cloudModel = null)
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = "http://127.0.0.1:11435", MaxParallel = 1 }
            ],
            CloudOverflow =
            {
                Enabled = cloudEnabled,
                DefaultModel = cloudDefaultModel
            }
        };

        if (cloudModel is not null)
        {
            options.Models = new Dictionary<string, ModelThresholds>
            {
                ["llama3:8b"] = new ModelThresholds { CloudModel = cloudModel }
            };
        }

        return options;
    }

    private static Mock<IFleetAggregationService> FleetWithTags(params string[] names)
    {
        var mock = new Mock<IFleetAggregationService>();
        // Mirrors the real FleetAggregationService contract: the passed cloud syntheses are
        // APPENDED when not already present (case-insensitive name match).
        mock
            .Setup(f => f.GetTagsFleetAsync(It.IsAny<IReadOnlyList<JsonNode>?>(), It.IsAny<HttpContext?>()))
            .Returns<IReadOnlyList<JsonNode>?, HttpContext?>((syntheses, _) =>
            {
                var array = new JsonArray();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    if (seen.Add(name))
                    {
                        array.Add(TagEntry(name));
                    }
                }

                foreach (var synthesis in syntheses ?? [])
                {
                    var synthesisName = synthesis?["name"]?.ToString();
                    if (synthesisName is { Length: > 0 } && seen.Add(synthesisName))
                    {
                        array.Add(synthesis);
                    }
                }

                return Task.FromResult(array);
            });
        return mock;
    }

    private static JsonObject TagEntry(string name) => new()
    {
        ["name"] = name,
        ["model"] = name,
        ["size"] = 0
    };

    private static Mock<IOllamaCloudCatalogService> Catalog(
        IReadOnlyList<string> models, OllamaCloudCatalogSource source)
    {
        var mock = new Mock<IOllamaCloudCatalogService>(MockBehavior.Strict);
        mock
            .Setup(c => c.GetCloudModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OllamaCloudCatalogResult(models, source, DateTimeOffset.UtcNow));
        return mock;
    }

    private static async Task<JsonObject> GetCloudModelsAsync(Harness harness)
    {
        using var response = await harness.Client.GetAsync("/api/router/cloud/models");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        Assert.NotNull(json);
        return (JsonObject)json!;
    }

    private static string[] ModelsOf(JsonObject document) =>
        ((JsonArray)document["models"]!)
            .Select(node => node!.GetValue<string>())
            .ToArray();

    private static string SourceOf(JsonObject document) =>
        document["source"]!.GetValue<string>();

    /// <summary>
    /// The happy path: catalog order first, fleet extras appended, case-insensitive dedupe
    /// (the CATALOG casing wins on a collision), non-cloud fleet names filtered out, and
    /// <c>source = "live"</c> — all keyless (no Authorization header on the request).
    /// </summary>
    [Fact]
    public async Task LiveCatalog_MergesWithFleetCloudNames_CatalogOrderAndCasingWin()
    {
        var catalog = Catalog(["glm-5.3-flash:cloud", "kimi-k2:cloud"], OllamaCloudCatalogSource.Live);
        // Fleet daemon tags: one ordinary model (filtered) + one cloud-convention tag.
        var fleet = FleetWithTags("llama3:8b", "fleet-only:cloud");
        // Cloud syntheses (cloud ON): per-model CloudModel + the DefaultModel (already in
        // the catalog — the case-collision arm).
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);
        var options = CloudOptions(
            cloudEnabled: true,
            cloudDefaultModel: "GLM-5.3-FLASH:CLOUD",
            cloudModel: "deepseek-v3.1:671b-cloud");

        await using var harness = await CreateTestAppAsync(options, catalog.Object, fleet, availability);
        var document = await GetCloudModelsAsync(harness);

        Assert.Equal(
            ["glm-5.3-flash:cloud", "kimi-k2:cloud", "fleet-only:cloud", "deepseek-v3.1:671b-cloud"],
            ModelsOf(document));
        Assert.Equal("live", SourceOf(document));
    }

    [Fact]
    public async Task StaleServiceResult_SourceStale_MergeStillApplies()
    {
        var catalog = Catalog(["glm-5.3:cloud"], OllamaCloudCatalogSource.Stale);
        var fleet = FleetWithTags("stale-extra:cloud");
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);

        await using var harness = await CreateTestAppAsync(CloudOptions(), catalog.Object, fleet, availability);
        var document = await GetCloudModelsAsync(harness);

        Assert.Equal(["glm-5.3:cloud", "stale-extra:cloud"], ModelsOf(document));
        Assert.Equal("stale", SourceOf(document));
    }

    [Fact]
    public async Task EmptyServiceResult_WithFleetCloudNames_FleetListAndSourceFleet()
    {
        var catalog = Catalog([], OllamaCloudCatalogSource.Empty);
        var fleet = FleetWithTags("llama3:8b", "fleet-only:cloud");
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);
        var options = CloudOptions(cloudEnabled: true, cloudDefaultModel: "glm-5.3:cloud");

        await using var harness = await CreateTestAppAsync(options, catalog.Object, fleet, availability);
        var document = await GetCloudModelsAsync(harness);

        Assert.Equal(["fleet-only:cloud", "glm-5.3:cloud"], ModelsOf(document));
        Assert.Equal("fleet", SourceOf(document));
    }

    [Fact]
    public async Task EmptyServiceResult_WithoutFleetCloudNames_EmptyListAndSourceNone()
    {
        var catalog = Catalog([], OllamaCloudCatalogSource.Empty);
        // Only an ordinary (non-cloud) fleet model; cloud OFF → no syntheses.
        var fleet = FleetWithTags("llama3:8b");
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(false);

        await using var harness = await CreateTestAppAsync(CloudOptions(cloudEnabled: false), catalog.Object, fleet, availability);
        var document = await GetCloudModelsAsync(harness);

        Assert.Empty(ModelsOf(document));
        Assert.Equal("none", SourceOf(document));
    }

    [Fact]
    public async Task ServiceNotRegistered_MinimalHost_FleetOnlyNo500()
    {
        // No IOllamaCloudCatalogService at all (the minimal-host degradation arm): the
        // endpoint still answers 200 with the fleet-discovered cloud names.
        var fleet = FleetWithTags("llama3:8b", "fleet-only:cloud");
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(true);

        await using var harness = await CreateTestAppAsync(CloudOptions(), catalogService: null, fleet, availability);
        var document = await GetCloudModelsAsync(harness);

        Assert.Equal(["fleet-only:cloud"], ModelsOf(document));
        Assert.Equal("fleet", SourceOf(document));
    }

    [Fact]
    public async Task KeylessDefaultMode_NoAuthorizationHeader_Still200()
    {
        // The route is read-only (the GET /api/router/models class): a bare request without
        // any Authorization header is served 200 (asserted via the shared GetCloudModelsAsync
        // helper — the harness client sends no auth headers at all).
        var catalog = Catalog(["glm-5.3:cloud"], OllamaCloudCatalogSource.Live);
        await using var harness = await CreateTestAppAsync(CloudOptions(), catalog.Object);
        var document = await GetCloudModelsAsync(harness);
        Assert.Equal(["glm-5.3:cloud"], ModelsOf(document));
        Assert.Equal("live", SourceOf(document));
    }
}
