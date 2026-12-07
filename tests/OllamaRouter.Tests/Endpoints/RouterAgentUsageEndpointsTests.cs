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

            // Nested models[] (decision D3): raw counters only on the model rows.
            var desktop = perTarget[0]!.AsObject();
            var desktopModels = desktop["models"]!.AsArray();
            Assert.Equal(["m-2"], desktopModels.Select(m => m!["model"]!.ToString()).ToArray());
            Assert.Null(desktopModels[0]!["cloudValue"]); // cost lives on the per-target row only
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

        // Null cost fields are OMITTED on the wire (the omission contract).
        var minimal = JsonSerializer.Serialize(
            new RouterAgentUsageItem("x", now, totals, totals, totals, null, null, null, null, null),
            OllamaRouterClientJsonContext.Default.RouterAgentUsageItem);
        Assert.DoesNotContain("cloudValue", minimal);
        Assert.DoesNotContain("actualCloudCost", minimal);
        Assert.DoesNotContain("cost", minimal);
        Assert.Contains("\"agentId\":\"x\"", minimal.Replace(" ", string.Empty));
    }

    // Builds one persisted day bucket (single agent, one target, one model) in the store's
    // persistence shape — the same source-generated context the store deserializes with.
    private static AgentStatisticsDate AgentDay(DateTime date, string agent, RoutingTarget target, string model, int requests, int input, int output, long elapsed)
    {
        var counters = new AgentStatisticsCounters
        {
            TotalRequests = requests,
            TotalInputTokens = input,
            TotalOutputTokens = output,
            TotalCachedInputTokens = 0,
            TotalElapsedMilliseconds = elapsed,
            Models =
            {
                [model] = new AgentStatisticsCounters
                {
                    TotalRequests = requests,
                    TotalInputTokens = input,
                    TotalOutputTokens = output,
                    TotalCachedInputTokens = 0,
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
