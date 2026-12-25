using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Endpoints;

public class RouterAgentUsageEndpointsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(WebApplication app, HttpClient client, TestOptionsMonitor<OllamaRouterOptions> options, AgentStatisticsService store)
        {
            App = app;
            Client = client;
            Options = options;
            Store = store;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }
        public TestOptionsMonitor<OllamaRouterOptions> Options { get; }
        public AgentStatisticsService Store { get; }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static async Task<Harness> CreateAppAsync(OllamaRouterOptions options, string? stateFile = null, IModelPricingService? modelPricing = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var optionsMonitor = new TestOptionsMonitor<OllamaRouterOptions>(options);
        // In-memory only (null stateFile) unless a state file is supplied (restart tests).
        var store = new AgentStatisticsService(stateFile, null, NullLogger<AgentStatisticsService>.Instance);

        builder.Services.AddSingleton<IOptionsMonitor<OllamaRouterOptions>>(optionsMonitor);
        builder.Services.AddSingleton<IAgentStatisticsService>(store);
        // Optional per-model pricing service (resolved via IServiceProvider by the handlers;
        // null = minimal harness — the legacy global gate + math apply).
        if (modelPricing is not null)
        {
            builder.Services.AddSingleton(modelPricing);
        }

        var app = builder.Build();
        app.MapRouterAgentUsageEndpoints();
        await app.StartAsync();

        return new Harness(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, optionsMonitor, store);
    }

    private static OllamaRouterOptions OptionsWithPricing() => new()
    {
        Targets =
        [
            new OllamaTargetOptions { Name = "Desktop", Url = "http://127.0.0.1:11435" },
            new OllamaTargetOptions { Name = "Server", Url = "http://192.168.1.10:11434" }
        ],
        Pricing = new PricingOptions
        {
            PromptPricePerMillion = 0.20,
            CompletionPricePerMillion = 0.80,
            CachedPromptPricePerMillion = 0.05,
            Currency = "$"
        }
    };

    private static ActivityLogEntry Entry(
        string agentId,
        RoutingTarget target,
        int estimated = 10,
        int? actualPrompt = null,
        int? actualResponse = null,
        long elapsedMs = 100,
        int? cached = null,
        DateTimeOffset? timestamp = null,
        string model = "model") => new(
        timestamp ?? T0,
        target,
        model,
        estimated,
        actualPrompt,
        actualResponse,
        elapsedMs,
        200,
        true,
        AgentId: agentId,
        CachedInputTokens: cached);

    // ------------------------------------------------------------------
    //  GET /api/router/monitor/agents (list)
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_EmptyStore_Returns200_WithEmptyShape_AndOmittedCostFields()
    {
        await using var harness = await CreateAppAsync(new OllamaRouterOptions()); // no pricing

        using var response = await harness.Client.GetAsync("/api/router/monitor/agents");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(0, node["count"]!.GetValue<int>());
        Assert.Empty(node["agents"]!.AsArray());
        Assert.Null(node["currency"]); // omitted (no pricing source usable)
    }

    [Fact]
    public async Task List_Seeded_ReturnsMostRecentlyActiveFirst_WithWindowBlocksAndLifetimeCosts()
    {
        await using var harness = await CreateAppAsync(OptionsWithPricing());
        harness.Store.Add(Entry("agent-b", (RoutingTarget)"Server", actualPrompt: 20, actualResponse: 7, elapsedMs: 200, timestamp: T0));
        harness.Store.Add(Entry("agent-a", (RoutingTarget)"Desktop", actualPrompt: 10_000, actualResponse: 5_000, cached: 2_000, elapsedMs: 60_000, timestamp: T0));
        harness.Store.Add(Entry("agent-a", RoutingTarget.Cloud, actualPrompt: 1_000, actualResponse: 100, elapsedMs: 4_000, timestamp: T0.AddSeconds(10)));

        using var response = await harness.Client.GetAsync("/api/router/monitor/agents");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("$", node["currency"]!.ToString());
        Assert.Equal(2, node["count"]!.GetValue<int>());
        var agents = node["agents"]!.AsArray();
        // MRU (decision D2): agent-a was seen LAST (T0+10 s) ⇒ first.
        Assert.Equal("agent-a", agents[0]!["agentId"]!.ToString());
        Assert.Equal("agent-b", agents[1]!["agentId"]!.ToString());

        var a = agents[0]!.AsObject();
        // today / last7Days / total blocks (all traffic is today's): raw counters only.
        foreach (var window in new[] { a["today"]!, a["last7Days"]!, a["total"]! })
        {
            var w = window.AsObject();
            Assert.Equal(2, w["requests"]!.GetValue<int>());
            Assert.Equal(11_000, w["inputTokens"]!.GetValue<int>());
            Assert.Equal(2_000, w["cachedInputTokens"]!.GetValue<int>());
            Assert.Equal(5_100, w["outputTokens"]!.GetValue<int>());
            Assert.Equal(64_000.0, w["elapsedMs"]!.GetValue<double>());
        }
        Assert.NotNull(a["lastSeenAt"]);

        // LIFETIME cost figures (decision D1): Desktop baseline 0.0057 − electricity 0.0005
        // ⇒ savings 0.0052; Cloud 1k@0.2 + 100@0.8 = 0.00028 (paid cloud).
        Assert.Equal(0.006, a["cloudValue"]!.GetValue<double>(), 4); // round(0.0057 + 0.00028, 4)
        Assert.Equal(0.0005, a["electricityCost"]!.GetValue<double>(), 4);
        Assert.Equal(0.0052, a["savings"]!.GetValue<double>(), 4);
        Assert.Equal(0.00028, a["actualCloudCost"]!.GetValue<double>(), 4);
        Assert.Equal(Math.Round(0.00028 + 0.0005, 4), a["cost"]!.GetValue<double>(), 4);

        // agent-b: local only ⇒ no paid-cloud spend; cost == electricity.
        var b = agents[1]!.AsObject();
        Assert.Equal(0.0, b["actualCloudCost"]!.GetValue<double>());
        Assert.Equal(b["electricityCost"]!.GetValue<double>(), b["cost"]!.GetValue<double>());
    }

    [Fact]
    public async Task List_NoUsablePricing_OmitsCurrencyAndCostFields_KeepsTokenTotals()
    {
        await using var harness = await CreateAppAsync(new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "Desktop", Url = "http://127.0.0.1:11435" }]
            // Pricing null AND no pricing service registered ⇒ gate false.
        });
        harness.Store.Add(Entry("agent-a", (RoutingTarget)"Desktop", actualPrompt: 10, actualResponse: 5, cached: 2, elapsedMs: 100));

        using var response = await harness.Client.GetAsync("/api/router/monitor/agents");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        // The list rows carry the counters in the today/last7Days/total blocks (no flat fields).
        var row = node["agents"]!.AsArray()[0]!.AsObject();
        var total = row["total"]!.AsObject();
        Assert.Equal(1, total["requests"]!.GetValue<int>());
        Assert.Equal(10, total["inputTokens"]!.GetValue<int>());
        Assert.Equal(100.0, total["elapsedMs"]!.GetValue<double>());
        Assert.Null(node["currency"]);
        Assert.Null(row["cloudValue"]);
        Assert.Null(row["electricityCost"]);
        Assert.Null(row["savings"]);
        Assert.Null(row["actualCloudCost"]);
        Assert.Null(row["cost"]);
    }

    [Fact]
    public async Task List_PricingServiceWithoutUsablePricing_OmitsCostFields()
    {
        // Task #178 D2 gate: with a registered service the gate is HasUsablePricing.
        await using var harness = await CreateAppAsync(OptionsWithPricing(), modelPricing: new FakeModelPricingService(hasUsablePricing: false));
        harness.Store.Add(Entry("agent-a", (RoutingTarget)"Desktop", actualPrompt: 10, actualResponse: 5, elapsedMs: 100));

        using var response = await harness.Client.GetAsync("/api/router/monitor/agents");
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.Null(node["currency"]);
        Assert.Null(node["agents"]!.AsArray()[0]!["cloudValue"]);
        Assert.Equal(1, node["agents"]!.AsArray()[0]!["total"]!["requests"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------
    //  GET /api/router/monitor/agents/{*agentId} (detail)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Detail_UnknownAgent_Returns404_WithAgentNotFoundBody()
    {
        await using var harness = await CreateAppAsync(OptionsWithPricing());

        using var response = await harness.Client.GetAsync("/api/router/monitor/agents/does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("agent not found: does-not-exist", node["error"]!.ToString());
    }

    [Fact]
    public async Task Detail_KnownAgent_PerDayAscending_PerTargetFleetOrderCloudLast_HistoricalAppended_NestedModels()
    {
        var temp = Directory.CreateTempSubdirectory("agent-usage-detail-")!;
        var stateFile = Path.Combine(temp.FullName, "agent-statistics.json");
        try
        {
            // Seed yesterday + the day before (file-backed store — multi-day perDay proof).
            var yesterday = DateTime.Now.Date.AddDays(-1);
            var seed = new List<AgentStatisticsDate>
            {
                AgentDay(yesterday.AddDays(-1), "detail-agent", RoutingTarget.Local, "m-old", requests: 2, input: 200, output: 20, elapsed: 120),
                AgentDay(yesterday, "detail-agent", (RoutingTarget)"Server", "m-1", requests: 1, input: 100, output: 10, elapsed: 60),
            };
            File.WriteAllText(stateFile, JsonSerializer.Serialize(seed, OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate));

            await using var harness = await CreateAppAsync(OptionsWithPricing(), stateFile);
            harness.Store.Add(Entry("detail-agent", (RoutingTarget)"Desktop", actualPrompt: 10, actualResponse: 5, cached: 2, elapsedMs: 100, model: "m-2"));
            harness.Store.Add(Entry("detail-agent", RoutingTarget.Cloud, actualPrompt: 4, actualResponse: 1, elapsedMs: 25, model: "m-3"));
            harness.Store.Add(Entry("detail-agent", (RoutingTarget)"Removed", actualPrompt: 4, actualResponse: 1, elapsedMs: 25, model: "m-4"));

            using var response = await harness.Client.GetAsync("/api/router/monitor/agents/detail-agent");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal("detail-agent", node["agentId"]!.ToString());

            // perDay: all stored days, ascending.
            var perDay = node["perDay"]!.AsArray();
            Assert.Equal(3, perDay.Count);
            Assert.Equal(yesterday.AddDays(-1), perDay[0]!["date"]!.GetValue<DateTime>().Date);
            Assert.Equal(yesterday, perDay[1]!["date"]!.GetValue<DateTime>().Date);
            Assert.Equal(DateTime.Now.Date, perDay[2]!["date"]!.GetValue<DateTime>().Date);
            Assert.Equal(2, perDay[0]!["requests"]!.GetValue<int>());
            Assert.Equal(1, perDay[1]!["requests"]!.GetValue<int>());
            Assert.Equal(3, perDay[2]!["requests"]!.GetValue<int>());

            // perTarget: configured fleet order (Desktop, Server), Cloud last, historical
            // (the seeded "Local" pseudo-target isn't in the configured fleet) appended after.
            var perTarget = node["perTarget"]!.AsArray();
            Assert.Equal(["Desktop", "Server", "Cloud", "Local", "Removed"], perTarget.Select(t => t!["target"]!.ToString()).ToArray());

            // Nested models[] (decision D3): the model rows carry their OWN rounded cloudValue
            // (task #204, additive — global rates: (8·$0.20 + 2·$0.05 + 5·$0.80)/1M ≈ $0.0000057
            // → 4-dec round 0.0); actualCloudCost/cost stay per-target/top-level only.
            var desktop = perTarget[0]!.AsObject();
            var desktopModels = desktop["models"]!.AsArray();
            Assert.Equal(["m-2"], desktopModels.Select(m => m!["model"]!.ToString()).ToArray());
            Assert.Equal(0.0, desktopModels[0]!["cloudValue"]!.GetValue<double>());
            Assert.Null(desktop["actualCloudCost"]);       // and is top-level only
            Assert.Null(desktop["cost"]);

            var cloud = perTarget[2]!.AsObject();
            Assert.Equal(0.0, cloud["electricityCost"]!.GetValue<double>());
            Assert.Equal(0.0, cloud["savings"]!.GetValue<double>());
            Assert.NotNull(cloud["cloudValue"]);

            // Top-level lifetime totals = sums over all stored days
            // (2+1+3 requests; 200+100+18 input; 2 cached; 20+10+7 output; 120+60+150 elapsed).
            Assert.Equal(6, node["requests"]!.GetValue<int>());
            Assert.Equal(318, node["inputTokens"]!.GetValue<int>());
            Assert.Equal(2, node["cachedInputTokens"]!.GetValue<int>());
            Assert.Equal(37, node["outputTokens"]!.GetValue<int>());
            Assert.Equal(330.0, node["elapsedMs"]!.GetValue<double>());
            Assert.NotNull(node["actualCloudCost"]);
            Assert.NotNull(node["cost"]);
            Assert.NotNull(node["lastSeenAt"]);
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Detail_LookupIsCaseInsensitive_AndSlashSafeAgentIdResolves()
    {
        await using var harness = await CreateAppAsync(OptionsWithPricing());
        harness.Store.Add(Entry("org/agent-1", (RoutingTarget)"Desktop", actualPrompt: 1, actualResponse: 1, elapsedMs: 1));

        // URL-encoded slash inside the catch-all segment + different casing.
        using var encoded = await harness.Client.GetAsync("/api/router/monitor/agents/org%2Fagent-1");
        Assert.Equal(HttpStatusCode.OK, encoded.StatusCode);
        var node = JsonNode.Parse(await encoded.Content.ReadAsStringAsync())!;
        Assert.Equal("org/agent-1", node["agentId"]!.ToString()); // first-seen casing

        using var upper = await harness.Client.GetAsync("/api/router/monitor/agents/ORG%2FAGENT-1");
        Assert.Equal(HttpStatusCode.OK, upper.StatusCode);
        Assert.Equal("org/agent-1", (JsonNode.Parse(await upper.Content.ReadAsStringAsync())!)["agentId"]!.ToString());
    }

    // ------------------------------------------------------------------
    //  Cost math (read-time pricing through the shared ComputeTargetCost)
    // ------------------------------------------------------------------

    private static OllamaRouterOptions MixedFleetOptions() => new()
    {
        Targets =
        [
            new OllamaTargetOptions { Name = "Desktop", Url = "http://127.0.0.1:11435" },
            new OllamaTargetOptions { Name = "Server", Url = "http://192.168.1.10:11434" },
            new OllamaTargetOptions { Name = "OpenRouter", Type = TargetType.OpenAI, Url = "https://openrouter.ai/api/v1" }
        ],
        Pricing = new PricingOptions { Currency = "$" } // no global rates — the fake service drives the math
    };

    private static FakeModelPricingService MixedFleetPricing() => new FakeModelPricingService(
            baseline: new ModelPricingRates(0.2, 0.05, 0.8))
        .WithModel("OpenRouter", "or-a", new ModelPricingRates(2.0, 2.0, 2.0))
        .WithModel("OpenRouter", "or-b", new ModelPricingRates(0.0, 0.0, 4.0))
        .WithModel("or-a", new ModelPricingRates(1.0, 1.0, 1.0)); // target-agnostic (Cloud pseudo-target)

    private static void SeedMixedAgent(AgentStatisticsService store)
    {
        store.Add(Entry("mx", (RoutingTarget)"Desktop", actualPrompt: 10_000, actualResponse: 5_000, cached: 2_000, elapsedMs: 60_000, model: "dm-1"));
        store.Add(Entry("mx", RoutingTarget.Cloud, actualPrompt: 1_000, actualResponse: 100, elapsedMs: 4_000, model: "or-a"));
        store.Add(Entry("mx", (RoutingTarget)"OpenRouter", actualPrompt: 1_000_000, actualResponse: 0, elapsedMs: 0, model: "or-a"));
        store.Add(Entry("mx", (RoutingTarget)"OpenRouter", actualPrompt: 0, actualResponse: 1_000_000, elapsedMs: 0, model: "or-b"));
    }

    [Fact]
    public async Task MixedFleet_WithModelPricing_PaidCloudAtOwnModelPrices_LocalAtBaseline_AggregatesCorrectly()
    {
        await using var harness = await CreateAppAsync(MixedFleetOptions(), modelPricing: MixedFleetPricing());
        SeedMixedAgent(harness.Store);

        using var list = await harness.Client.GetAsync("/api/router/monitor/agents");
        var listNode = JsonNode.Parse(await list.Content.ReadAsStringAsync())!;
        var row = listNode["agents"]!.AsArray()[0]!.AsObject();

        // Desktop: 8k@0.2 + 2k@0.05 + 5k@0.8 = 0.0057 (baseline); electricity 60 s @ 150 W @ 0.20 = 0.0005.
        // Cloud: 1k@1.0 + 100@1.0 = 0.0011. OpenRouter: 1M in @2.0 + 1M out @4.0 = 6.0.
        // actualCloudCost = Σ PAID-CLOUD (Cloud + OpenRouter) = round(0.0011 + 6.0, 4) = 6.0011.
        Assert.Equal(6.0011, row["actualCloudCost"]!.GetValue<double>(), 4);
        Assert.Equal(6.0068, row["cloudValue"]!.GetValue<double>(), 4); // incl. the Desktop baseline value
        Assert.Equal(0.0005, row["electricityCost"]!.GetValue<double>(), 4);
        Assert.Equal(0.0052, row["savings"]!.GetValue<double>(), 4);
        Assert.Equal(Math.Round(6.0011 + 0.0005, 4), row["cost"]!.GetValue<double>(), 4);

        using var detail = await harness.Client.GetAsync("/api/router/monitor/agents/mx");
        var node = JsonNode.Parse(await detail.Content.ReadAsStringAsync())!;
        var perTarget = node["perTarget"]!.AsArray();
        Assert.Equal(["Desktop", "OpenRouter", "Cloud"], perTarget.Select(n => n!["target"]!.ToString()).ToArray());

        var desktop = perTarget[0]!.AsObject();
        Assert.Equal(0.0057, desktop["cloudValue"]!.GetValue<double>(), 4);
        Assert.Equal(0.0005, desktop["electricityCost"]!.GetValue<double>(), 4);
        Assert.Equal(0.0052, desktop["savings"]!.GetValue<double>(), 4);

        var openrouter = perTarget[1]!.AsObject();
        Assert.Equal(6.0, openrouter["cloudValue"]!.GetValue<double>(), 4); // per-model SUM
        Assert.Equal(0.0, openrouter["electricityCost"]!.GetValue<double>());
        Assert.Equal(0.0, openrouter["savings"]!.GetValue<double>());

        var cloud = perTarget[2]!.AsObject();
        Assert.Equal(0.0011, cloud["cloudValue"]!.GetValue<double>(), 4);
        Assert.Equal(0.0, cloud["electricityCost"]!.GetValue<double>());
        Assert.Equal(0.0, cloud["savings"]!.GetValue<double>());

        // Top-level figures equal the list row's (identical inputs ⇒ identical figures).
        Assert.Equal(row["actualCloudCost"]!.GetValue<double>(), node["actualCloudCost"]!.GetValue<double>(), 4);
        Assert.Equal(row["cloudValue"]!.GetValue<double>(), node["cloudValue"]!.GetValue<double>(), 4);
        Assert.Equal(row["cost"]!.GetValue<double>(), node["cost"]!.GetValue<double>(), 4);
    }

    [Fact]
    public async Task Detail_LivePricingChange_RepricesStoredAgent_AtReadTime()
    {
        await using var harness = await CreateAppAsync(OptionsWithPricing());
        harness.Store.Add(Entry("agent-a", (RoutingTarget)"Desktop", actualPrompt: 10_000, actualResponse: 5_000, cached: 2_000, elapsedMs: 60_000));

        using var first = await harness.Client.GetAsync("/api/router/monitor/agents/agent-a");
        var firstNode = JsonNode.Parse(await first.Content.ReadAsStringAsync())!;
        var firstValue = firstNode["cloudValue"]!.GetValue<double>();

        // Flip the pricing live (no store change): the figures must re-price on the next read.
        harness.Options.SetValue(new OllamaRouterOptions
        {
            Targets = OptionsWithPricing().Targets,
            Pricing = new PricingOptions { PricePerMillion = 10.0, Currency = "€" }
        });

        using var second = await harness.Client.GetAsync("/api/router/monitor/agents/agent-a");
        var secondNode = JsonNode.Parse(await second.Content.ReadAsStringAsync())!;

        Assert.Equal("€", secondNode["currency"]!.ToString());
        var expected = Math.Round((10_000 - 2_000) / 1_000_000.0 * 10.0 + 2_000 / 1_000_000.0 * 10.0 + 5_000 / 1_000_000.0 * 10.0, 4);
        Assert.Equal(expected, secondNode["cloudValue"]!.GetValue<double>(), 4);
        Assert.NotEqual(firstValue, secondNode["cloudValue"]!.GetValue<double>());
    }

    // ------------------------------------------------------------------
    //  AOT round-trips (source-generated contexts in BOTH projects)
    // ------------------------------------------------------------------

    [Fact]
    public void WireDtos_RoundTrip_ThroughClientAndServerSourceGeneratedContexts()
    {
        var now = DateTimeOffset.UtcNow;
        var totals = new RouterAgentUsageTotals(4, 2_000, 500, 800, 1_200.25);
        var list = new RouterAgentUsageListResponse(
            "$", 1,
            [new RouterAgentUsageItem(
                "my-agent", now, totals, totals, totals,
                0.012, 0.004, 0.008, 0.002, 0.006)]);
        var detail = new RouterAgentUsageDetailResponse(
            "$", "my-agent", now, 4, 2_000, 500, 800, 1_200.25,
            totals, totals, totals,
            0.012, 0.004, 0.008, 0.002, 0.006,
            [new RouterAgentUsageDayItem(DateTime.Today, 4, 2_000, 500, 800, 1_200.25)],
            [new RouterAgentUsageTargetItem(
                "Desktop", 4, 2_000, 500, 800, 1_200.25, 0.012, 0.004, 0.008,
                [new RouterAgentUsageModelItem("llama3:8b", 4, 2_000, 500, 800, 1_200.25)])]);

        // Compare by RE-SERIALIZING the round-tripped objects: the JSON text must be
        // byte-identical (record equality would compare the list IMPLEMENTATION types,
        // which legitimately differ between the literal and the deserialized instance).
        var clientListJson = JsonSerializer.Serialize(list, OllamaRouterClientJsonContext.Default.RouterAgentUsageListResponse);
        var clientDetailJson = JsonSerializer.Serialize(detail, OllamaRouterClientJsonContext.Default.RouterAgentUsageDetailResponse);
        var serverListJson = JsonSerializer.Serialize(list, OllamaRouterJsonSerializerContext.Default.RouterAgentUsageListResponse);
        var serverDetailJson = JsonSerializer.Serialize(detail, OllamaRouterJsonSerializerContext.Default.RouterAgentUsageDetailResponse);

        // Both source-generated contexts (client SDK + server) must carry the SAME wire shape.
        // (JsonNode values compare by reference under xUnit's IDictionary handling, so the
        // shapes are normalized to canonical compact JSON first.)
        Assert.Equal(JsonNode.Parse(clientListJson)!.ToJsonString(), JsonNode.Parse(serverListJson)!.ToJsonString());
        Assert.Equal(JsonNode.Parse(clientDetailJson)!.ToJsonString(), JsonNode.Parse(serverDetailJson)!.ToJsonString());

        // Round-trips are byte-identical in BOTH contexts (source-generated end to end).
        Assert.Equal(clientListJson, JsonSerializer.Serialize(
            JsonSerializer.Deserialize(clientListJson, OllamaRouterClientJsonContext.Default.RouterAgentUsageListResponse)!,
            OllamaRouterClientJsonContext.Default.RouterAgentUsageListResponse));
        Assert.Equal(clientDetailJson, JsonSerializer.Serialize(
            JsonSerializer.Deserialize(clientDetailJson, OllamaRouterClientJsonContext.Default.RouterAgentUsageDetailResponse)!,
            OllamaRouterClientJsonContext.Default.RouterAgentUsageDetailResponse));
        Assert.Equal(serverListJson, JsonSerializer.Serialize(
            JsonSerializer.Deserialize(serverListJson, OllamaRouterJsonSerializerContext.Default.RouterAgentUsageListResponse)!,
            OllamaRouterJsonSerializerContext.Default.RouterAgentUsageListResponse));
        Assert.Equal(serverDetailJson, JsonSerializer.Serialize(
            JsonSerializer.Deserialize(serverDetailJson, OllamaRouterJsonSerializerContext.Default.RouterAgentUsageDetailResponse)!,
            OllamaRouterJsonSerializerContext.Default.RouterAgentUsageDetailResponse));

        // Null cost fields and window are OMITTED on the wire (the omission contract).
        var minimal = JsonSerializer.Serialize(
            new RouterAgentUsageItem("x", now, totals, totals, totals, null, null, null, null, null),
            OllamaRouterClientJsonContext.Default.RouterAgentUsageItem);
        Assert.DoesNotContain("cloudValue", minimal);
        Assert.DoesNotContain("actualCloudCost", minimal);
        Assert.DoesNotContain("cost", minimal);
        Assert.DoesNotContain("window", minimal);
        Assert.Contains("\"agentId\":\"x\"", minimal.Replace(" ", string.Empty));

        // Non-null window round-trips identically through both client and server contexts.
        var window = new RouterAgentUsageTotals(2, 750, 100, 150, 30.5);
        var withWindow = new RouterAgentUsageItem("w", now, totals, totals, totals, 0.012, 0.004, 0.008, 0.002, 0.006, window);
        var clientWindowJson = JsonSerializer.Serialize(withWindow, OllamaRouterClientJsonContext.Default.RouterAgentUsageItem);
        var serverWindowJson = JsonSerializer.Serialize(withWindow, OllamaRouterJsonSerializerContext.Default.RouterAgentUsageItem);
        Assert.Equal(JsonNode.Parse(clientWindowJson)!.ToJsonString(), JsonNode.Parse(serverWindowJson)!.ToJsonString());
        Assert.Equal(clientWindowJson, JsonSerializer.Serialize(
            JsonSerializer.Deserialize(clientWindowJson, OllamaRouterClientJsonContext.Default.RouterAgentUsageItem)!,
            OllamaRouterClientJsonContext.Default.RouterAgentUsageItem));
        Assert.Equal(serverWindowJson, JsonSerializer.Serialize(
            JsonSerializer.Deserialize(serverWindowJson, OllamaRouterJsonSerializerContext.Default.RouterAgentUsageItem)!,
            OllamaRouterJsonSerializerContext.Default.RouterAgentUsageItem));
    }

    // Builds one persisted day bucket (single agent, one target, one model) in the store's
    // persistence shape — the same source-generated context the store deserializes with.
    // ------------------------------------------------------------------
    //  ?days=N windowed costs (task #204)
    // ------------------------------------------------------------------

    // Seeds a file-backed store with three Cloud entries of the SAME agent: today
    // ($0.18 = 500k·$0.20/M + 100k·$0.80/M), yesterday ($0.09) and 20 days ago ($0.04).
    private static async Task<(Harness Harness, string TempDir)> CreateWindowedHarnessAsync()
    {
        var temp = Directory.CreateTempSubdirectory("agent-usage-window-")!;
        var stateFile = Path.Combine(temp.FullName, "agent-statistics.json");
        var today = DateTime.Now.Date;
        var seed = new List<AgentStatisticsDate>
        {
            AgentDay(today.AddDays(-20), "win-agent", RoutingTarget.Cloud, "m-in", requests: 1, input: 100_000, output: 25_000, elapsed: 10),
            AgentDay(today.AddDays(-1), "win-agent", RoutingTarget.Cloud, "m-in", requests: 1, input: 250_000, output: 50_000, elapsed: 20),
        };
        File.WriteAllText(stateFile, JsonSerializer.Serialize(seed, OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate));

        var harness = await CreateAppAsync(OptionsWithPricing(), stateFile);
        harness.Store.Add(Entry("win-agent", RoutingTarget.Cloud, actualPrompt: 500_000, actualResponse: 100_000, elapsedMs: 30, model: "m-in"));
        return (harness, temp.FullName);
    }

    [Fact]
    public async Task List_WithDays_ComputesCostsOverInclusiveTrailingWindow_CounterBlocksUnchanged()
    {
        var (harness, tempDir) = await CreateWindowedHarnessAsync();
        try
        {
            // days=7 → today + yesterday windows ($0.18 + $0.09); the 20-days-ago day is out.
            using var week = await harness.Client.GetAsync("/api/router/monitor/agents?days=7");
            Assert.Equal(HttpStatusCode.OK, week.StatusCode);
            var weekNode = JsonNode.Parse(await week.Content.ReadAsStringAsync())!;
            var row = weekNode["agents"]!.AsArray()[0]!.AsObject();
            Assert.Equal(0.27, row["cloudValue"]!.GetValue<double>(), 4);
            Assert.Equal(0.27, row["actualCloudCost"]!.GetValue<double>(), 4);
            Assert.Equal(0.27, row["cost"]!.GetValue<double>(), 4);
            Assert.Equal(2, row["window"]!["requests"]!.GetValue<int>());
            Assert.Equal(750_000, row["window"]!["inputTokens"]!.GetValue<int>());
            Assert.Equal(150_000, row["window"]!["outputTokens"]!.GetValue<int>());

            // days=1 → today only ($0.18).
            using var todayOnly = await harness.Client.GetAsync("/api/router/monitor/agents?days=1");
            var todayNode = JsonNode.Parse(await todayOnly.Content.ReadAsStringAsync())!;
            var todayRow = todayNode["agents"]!.AsArray()[0]!.AsObject();
            Assert.Equal(0.18, todayRow["cloudValue"]!.GetValue<double>(), 4);
            Assert.Equal(1, todayRow["window"]!["requests"]!.GetValue<int>());
            Assert.Equal(500_000, todayRow["window"]!["inputTokens"]!.GetValue<int>());
            Assert.Equal(100_000, todayRow["window"]!["outputTokens"]!.GetValue<int>());

            // days=30 → all three days ($0.18 + $0.09 + $0.04).
            using var month = await harness.Client.GetAsync("/api/router/monitor/agents?days=30");
            var monthNode = JsonNode.Parse(await month.Content.ReadAsStringAsync())!;
            var monthRow = monthNode["agents"]!.AsArray()[0]!.AsObject();
            Assert.Equal(0.31, monthRow["cloudValue"]!.GetValue<double>(), 4);
            Assert.Equal(3, monthRow["window"]!["requests"]!.GetValue<int>());
            Assert.Equal(850_000, monthRow["window"]!["inputTokens"]!.GetValue<int>());
            Assert.Equal(175_000, monthRow["window"]!["outputTokens"]!.GetValue<int>());

            // The RAW counter blocks are UNCHANGED by the window (lifetime totals, fixed
            // today / last7Days windows — decision D1 of #179).
            foreach (var node in new[] { weekNode, todayNode, monthNode })
            {
                var agent = node["agents"]!.AsArray()[0]!.AsObject();
                Assert.Equal(3, agent["total"]!["requests"]!.GetValue<int>());
                Assert.Equal(1, agent["today"]!["requests"]!.GetValue<int>());
            }

            // Absent days = LIFETIME figures ($0.31 here — all stored days); window omitted.
            using var lifetime = await harness.Client.GetAsync("/api/router/monitor/agents");
            var lifetimeNode = JsonNode.Parse(await lifetime.Content.ReadAsStringAsync())!;
            Assert.Equal(0.31, lifetimeNode["agents"]!.AsArray()[0]!["cloudValue"]!.GetValue<double>(), 4);
            Assert.Null(lifetimeNode["agents"]!.AsArray()[0]!["window"]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("abc")]
    public async Task DaysValidation_InvalidValues_Return400OllamaErrorResponse(string days)
    {
        await using var harness = await CreateAppAsync(OptionsWithPricing());

        using var list = await harness.Client.GetAsync($"/api/router/monitor/agents?days={days}");
        Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);
        var listNode = JsonNode.Parse(await list.Content.ReadAsStringAsync())!;
        Assert.Equal("days must be a positive integer (>= 1)", listNode["error"]!.ToString());

        using var detail = await harness.Client.GetAsync($"/api/router/monitor/agents/unknown-agent?days={days}");
        Assert.Equal(HttpStatusCode.BadRequest, detail.StatusCode);
        var detailNode = JsonNode.Parse(await detail.Content.ReadAsStringAsync())!;
        Assert.Equal("days must be a positive integer (>= 1)", detailNode["error"]!.ToString());
    }

    [Fact]
    public async Task Detail_WithDays_WindowsTopLevelAndPerTargetCosts_PerDayAndTopCountersUnchanged()
    {
        var (harness, tempDir) = await CreateWindowedHarnessAsync();
        try
        {
            // One Desktop (local) entry today: global-rate baseline 500k·$0.20/M = $0.10.
            harness.Store.Add(Entry("win-agent", (RoutingTarget)"Desktop", actualPrompt: 500_000, actualResponse: 0, elapsedMs: 100, model: "m-big"));

            using var response = await harness.Client.GetAsync("/api/router/monitor/agents/win-agent?days=7");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

            // Top-level COST fields are windowed: cloudValue = $0.18 + $0.09 + $0.10;
            // actualCloudCost = the PAID-CLOUD rows only ($0.18 + $0.09).
            Assert.Equal(0.37, node["cloudValue"]!.GetValue<double>(), 4);
            Assert.Equal(0.27, node["actualCloudCost"]!.GetValue<double>(), 4);

            // Top-level RAW counters stay LIFETIME (4 requests: 3 Cloud + 1 Desktop;
            // 1,350,000 input = 500k + 250k + 100k + 500k).
            Assert.Equal(4, node["requests"]!.GetValue<int>());
            Assert.Equal(1_350_000, node["inputTokens"]!.GetValue<int>());

            // perDay remains ALL stored days (unchanged by the window).
            Assert.Equal(3, node["perDay"]!.AsArray().Count);

            // perTarget rows are WINDOWED + fleet order re-applied (Desktop configured first,
            // Cloud after; the 20-days-ago day is outside the window).
            var perTarget = node["perTarget"]!.AsArray();
            Assert.Equal(["Desktop", "Cloud"], perTarget.Select(t => t!["target"]!.ToString()).ToArray());
            Assert.Equal(1, perTarget[0]!["requests"]!.GetValue<int>());
            Assert.Equal(2, perTarget[1]!["requests"]!.GetValue<int>());
            Assert.Equal(0.10, perTarget[0]!["cloudValue"]!.GetValue<double>(), 4);
            Assert.Equal(0.27, perTarget[1]!["cloudValue"]!.GetValue<double>(), 4);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Detail_ModelRows_CarryRoundedCloudValue_InBothModes()
    {
        await using var harness = await CreateAppAsync(OptionsWithPricing());
        // Desktop (global-rate baseline): 500k input → $0.10 on the model row.
        harness.Store.Add(Entry("model-price-agent", (RoutingTarget)"Desktop", actualPrompt: 500_000, actualResponse: 0, elapsedMs: 10, model: "m-big"));

        using var lifetime = await harness.Client.GetAsync("/api/router/monitor/agents/model-price-agent");
        var lifetimeNode = JsonNode.Parse(await lifetime.Content.ReadAsStringAsync())!;
        var lifetimeModels = lifetimeNode["perTarget"]!.AsArray()[0]!["models"]!.AsArray();
        Assert.Equal("m-big", lifetimeModels[0]!["model"]!.ToString());
        Assert.Equal(0.10, lifetimeModels[0]!["cloudValue"]!.GetValue<double>(), 4);

        using var windowed = await harness.Client.GetAsync("/api/router/monitor/agents/model-price-agent?days=1");
        var windowedNode = JsonNode.Parse(await windowed.Content.ReadAsStringAsync())!;
        var windowedModels = windowedNode["perTarget"]!.AsArray()[0]!["models"]!.AsArray();
        Assert.Equal(0.10, windowedModels[0]!["cloudValue"]!.GetValue<double>(), 4);
    }

    [Fact]
    public async Task Detail_NoPricingSource_ModelRowsOmitCloudValue()
    {
        await using var harness = await CreateAppAsync(new OllamaRouterOptions()); // no pricing
        harness.Store.Add(Entry("no-price-agent", (RoutingTarget)"Desktop", actualPrompt: 500_000, actualResponse: 0, elapsedMs: 10, model: "m-big"));

        using var response = await harness.Client.GetAsync("/api/router/monitor/agents/no-price-agent?days=7");
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var models = node["perTarget"]!.AsArray()[0]!["models"]!.AsArray();
        Assert.False(models[0]!.AsObject().ContainsKey("cloudValue"));
        Assert.Null(node["cloudValue"]);
    }

    [Fact]
    public async Task List_WithDays_WindowBlock_CoversAllFiveFields_ZeroInWindowAgent_LargeDays_AndNoPricing()
    {
        var temp = Directory.CreateTempSubdirectory("agent-usage-window-edge-")!;
        var stateFile = Path.Combine(temp.FullName, "agent-statistics.json");
        try
        {
            var today = DateTime.Now.Date;
            var seed = new List<AgentStatisticsDate>
            {
                // Agent active only 20 days ago (zero usage inside ?days=7).
                AgentDay(today.AddDays(-20), "old-only", RoutingTarget.Cloud, "m-old", requests: 1, input: 100, output: 25, elapsed: 40, cached: 15),
                // Agent active yesterday + today with non-zero cached tokens and elapsedMs.
                AgentDay(today.AddDays(-1), "active", RoutingTarget.Cloud, "m-a", requests: 2, input: 2_000, output: 300, elapsed: 120, cached: 500),
            };
            File.WriteAllText(stateFile, JsonSerializer.Serialize(seed, OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate));

            await using var harness = await CreateAppAsync(OptionsWithPricing(), stateFile);
            harness.Store.Add(Entry("active", RoutingTarget.Cloud, actualPrompt: 1_000, actualResponse: 200, elapsedMs: 80, cached: 250, model: "m-a"));

            // All 5 fields for ?days=7, plus zeroed window for old-only agent.
            using var week = await harness.Client.GetAsync("/api/router/monitor/agents?days=7");
            Assert.Equal(HttpStatusCode.OK, week.StatusCode);
            var weekAgents = JsonNode.Parse(await week.Content.ReadAsStringAsync())!["agents"]!.AsArray();
            var activeRow = weekAgents.Single(a => a!["agentId"]!.ToString() == "active")!;
            var activeWindow = activeRow["window"]!;
            Assert.Equal(3, activeWindow["requests"]!.GetValue<int>());
            Assert.Equal(3_000, activeWindow["inputTokens"]!.GetValue<int>());
            Assert.Equal(750, activeWindow["cachedInputTokens"]!.GetValue<int>());
            Assert.Equal(500, activeWindow["outputTokens"]!.GetValue<int>());
            Assert.Equal(200.0, activeWindow["elapsedMs"]!.GetValue<double>());

            var oldRow = weekAgents.Single(a => a!["agentId"]!.ToString() == "old-only")!;
            var oldWindow = oldRow["window"]!;
            Assert.NotNull(oldWindow);
            Assert.Equal(0, oldWindow["requests"]!.GetValue<int>());
            Assert.Equal(0, oldWindow["inputTokens"]!.GetValue<int>());
            Assert.Equal(0, oldWindow["cachedInputTokens"]!.GetValue<int>());
            Assert.Equal(0, oldWindow["outputTokens"]!.GetValue<int>());
            Assert.Equal(0.0, oldWindow["elapsedMs"]!.GetValue<double>());

            // Huge ?days=N clamps to DateOnly.MinValue instead of throwing HTTP 500.
            using var huge = await harness.Client.GetAsync("/api/router/monitor/agents?days=9999999");
            Assert.Equal(HttpStatusCode.OK, huge.StatusCode);
            var hugeAgents = JsonNode.Parse(await huge.Content.ReadAsStringAsync())!["agents"]!.AsArray();
            var hugeOld = hugeAgents.Single(a => a!["agentId"]!.ToString() == "old-only")!["window"]!;
            Assert.Equal(1, hugeOld["requests"]!.GetValue<int>());
            Assert.Equal(100, hugeOld["inputTokens"]!.GetValue<int>());
            Assert.Equal(15, hugeOld["cachedInputTokens"]!.GetValue<int>());
            Assert.Equal(25, hugeOld["outputTokens"]!.GetValue<int>());
            Assert.Equal(40.0, hugeOld["elapsedMs"]!.GetValue<double>());

            // No pricing configured + ?days=7: currency & cost omitted, window still emitted.
            harness.Options.SetValue(new OllamaRouterOptions());
            using var noPrice = await harness.Client.GetAsync("/api/router/monitor/agents?days=7");
            Assert.Equal(HttpStatusCode.OK, noPrice.StatusCode);
            var noPriceNode = JsonNode.Parse(await noPrice.Content.ReadAsStringAsync())!;
            Assert.Null(noPriceNode["currency"]);
            var noPriceActive = noPriceNode["agents"]!.AsArray().Single(a => a!["agentId"]!.ToString() == "active")!;
            Assert.Null(noPriceActive["cloudValue"]);
            Assert.Equal(3, noPriceActive["window"]!["requests"]!.GetValue<int>());
            Assert.Equal(750, noPriceActive["window"]!["cachedInputTokens"]!.GetValue<int>());
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    private static AgentStatisticsDate AgentDay(DateTime date, string agent, RoutingTarget target, string model, int requests, int input, int output, long elapsed, int cached = 0)
    {
        var counters = new AgentStatisticsCounters
        {
            TotalRequests = requests,
            TotalInputTokens = input,
            TotalOutputTokens = output,
            TotalCachedInputTokens = cached,
            TotalElapsedMilliseconds = elapsed,
            Models =
            {
                [model] = new AgentStatisticsCounters
                {
                    TotalRequests = requests,
                    TotalInputTokens = input,
                    TotalOutputTokens = output,
                    TotalCachedInputTokens = cached,
                    TotalElapsedMilliseconds = elapsed
                }
            }
        };
        return new AgentStatisticsDate
        {
            Date = date,
            Agents =
            {
                [agent] = new AgentStatisticsEntry
                {
                    LastSeenUtc = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc), TimeSpan.Zero),
                    Targets =
                    {
                        [target] = counters
                    }
                }
            }
        };
    }
}
