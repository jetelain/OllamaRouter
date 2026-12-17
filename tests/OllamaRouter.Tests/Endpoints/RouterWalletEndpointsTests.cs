using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaRouter.Configuration;
using OllamaRouter.Endpoints;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Wallets;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.Security;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Wallets;
using Pmad.LocalApi.Security;

namespace OllamaRouter.Tests.Endpoints;

/// <summary>
/// Full-pipeline integration tests for the Virtual Wallet management endpoints (task #200):
/// the five <c>/api/router/wallets</c> routes run on the production wiring (loopback Kestrel +
/// <c>UseOllamaRouterPipeline</c>) over a temp content root, so the persistence (real
/// <see cref="RouterConfigPersistence"/> over <c>config/config.json</c>) and the durable
/// adjustment store (real <see cref="AgentWalletService"/> over <c>state/wallets.json</c>)
/// are exercised end-to-end. Covers the list union + wire mapping (status/enforcement strings,
/// 4-decimal rounding, wildcard exclusion, isWildcard flags), the known-agent 404 rule, the
/// PUT full-replace + validation + 500-without-in-memory-change contract, the adjust action
/// (suffix sniffing, mutual exclusion, unknown-agent pre-provisioning), the clean-slate DELETE
/// ordering and the API-key enforcement matrix.
/// </summary>
public class RouterWalletEndpointsTests
{
    private sealed class WalletHarness : IAsyncDisposable
    {
        public static async Task<WalletHarness> StartAsync(Action<OllamaRouterOptions>? configure = null)
        {
            var root = Path.Combine(Path.GetTempPath(), $"ollamarouter-wallets-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var stateDirectory = Path.Combine(root, "state");

            var options = new OllamaRouterOptions
            {
                BindAddress = "http://127.0.0.1:0",
                Targets = [],
                TerminalMonitoring = new TerminalMonitoringOptions { Enabled = false }
            };
            configure?.Invoke(options);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = root
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddOllamaRouter(
                options,
                stateDirectory: stateDirectory,
                enableTui: false,
                reprobeInterval: TimeSpan.FromSeconds(1),
                onlineCacheTtl: TimeSpan.FromSeconds(5),
                probeTimeout: TimeSpan.FromSeconds(3));

            var app = builder.Build();
            app.UseOllamaRouterPipeline();
            await app.StartAsync();

            return new WalletHarness(
                app,
                new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(15) },
                app.Services.GetRequiredService<IAgentWalletService>(),
                app.Services.GetRequiredService<IAgentStatisticsService>(),
                app.Services.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
                app.Services.GetRequiredService<IApiKeyStore>(),
                root);
        }

        private WalletHarness(
            WebApplication app,
            HttpClient client,
            IAgentWalletService wallets,
            IAgentStatisticsService statistics,
            IOptionsMonitor<OllamaRouterOptions> options,
            IApiKeyStore keys,
            string root)
        {
            App = app;
            Client = client;
            Wallets = wallets;
            Statistics = statistics;
            Options = options;
            Keys = keys;
            Root = root;
        }

        public WebApplication App { get; }

        public HttpClient Client { get; }

        public IAgentWalletService Wallets { get; }

        public IAgentStatisticsService Statistics { get; }

        public IOptionsMonitor<OllamaRouterOptions> Options { get; }

        public IApiKeyStore Keys { get; }

        public string Root { get; }

        public string ConfigPath => Path.Combine(Root, "config", "config.json");

        public void WithKey(HttpRequestMessage request) =>
            request.Headers.Add("X-Api-Key", Keys.GetDefaultKey());

        // Records one successful Cloud-pseudo-target call for the agent (statistics-known row).
        public void SeedStatistics(string agentId) =>
            Statistics.Add(new ActivityLogEntry(
                DateTimeOffset.UtcNow,
                RoutingTarget.Cloud,
                "m1",
                EstimatedPromptTokens: 0,
                ActualPromptTokens: 0,
                ActualResponseTokens: 0,
                ElapsedMilliseconds: 10,
                StatusCode: 200,
                Success: true,
                AgentId: agentId));

        public async Task<JsonObject> GetJsonAsync(HttpMethod method, string path, HttpContent? body = null, bool withKey = false)
        {
            var request = new HttpRequestMessage(method, path);
            if (withKey)
            {
                WithKey(request);
            }

            if (body is not null)
            {
                request.Content = body;
            }

            var response = await Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            var json = JsonNode.Parse(text);
            return new JsonObject
            {
                ["__status"] = (int)response.StatusCode,
                ["__body"] = json
            };
        }

        public static StringContent Json(string payload) =>
            new(payload, Encoding.UTF8, "application/json");

        public async ValueTask DisposeAsync()
        {
            try
            {
                await App.StopAsync();
                await App.DisposeAsync();
            }
            finally
            {
                try
                {
                    if (Directory.Exists(Root))
                    {
                        Directory.Delete(Root, recursive: true);
                    }
                }
                catch
                {
                    // Temp cleanup must never mask the test outcome.
                }
            }
        }
    }

    private static int Status(JsonObject result) => result["__status"]!.GetValue<int>();

    private static JsonObject Body(JsonObject result) => (JsonObject)result["__body"]!;

    private static JsonObject? WalletAgentNode(WalletHarness harness, string agentKey)
    {
        if (!File.Exists(harness.ConfigPath))
        {
            return null;
        }

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(harness.ConfigPath))!;
        return (root["OllamaRouter"] as JsonObject)?["Wallets"] is JsonObject wallets
            ? (wallets["Agents"] as JsonObject)?[agentKey] as JsonObject
            : null;
    }

    // ------------------------------------------------------------------
    //  GET list
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_EmptyFleet_ReturnsEmptyArray()
    {
        await using var harness = await WalletHarness.StartAsync();

        var result = await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets");

        Assert.Equal(200, Status(result));
        var body = Body(result);
        Assert.Equal(0, body["count"]!.GetValue<int>());
        Assert.Empty((JsonArray)body["wallets"]!);
    }

    [Fact]
    public async Task List_UnionsStatsPolicyAndDurableKeys_RoundingAndUnlimitedMapping()
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            options.Wallets.Agents["budget-agent"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 10 };
        });
        harness.SeedStatistics("stats-agent");
        harness.Wallets.AdjustWallet("ghost", 0.12345678, null); // rounded to 4 decimals on the wire

        var body = Body(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets"));

        // No wildcard configured: all three sources surface, sorted; the list never carries a
        // "*" row even though none exists here (asserted by the wildcard test below).
        Assert.Equal(3, body["count"]!.GetValue<int>());
        var wallets = (JsonArray)body["wallets"]!;
        Assert.Equal(
            new[] { "budget-agent", "ghost", "stats-agent" },
            wallets.Select(w => w!["agentId"]!.GetValue<string>()).ToArray());

        // Statistics-known, policy-less agent → UNLIMITED (policy + remainders null-omitted).
        var statsAgent = (JsonObject)wallets[2]!;
        Assert.Equal("unlimited", statsAgent["status"]!.GetValue<string>());
        Assert.False(statsAgent.ContainsKey("policy"));
        Assert.False(statsAgent.ContainsKey("remainingUsd"));

        // Top-up-only agent (decision 2): visible immediately, rounding to 4 decimals.
        var ghost = (JsonObject)wallets[1]!;
        Assert.Equal("unlimited", ghost["status"]!.GetValue<string>());
        Assert.Equal(0.1235, ghost["creditAdjustmentUsd"]!.GetValue<double>());
    }

    [Fact]
    public async Task List_WildcardApplies_IsWildcardFlagged_TemplateRowExcluded()
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            options.Wallets.Agents[WalletOptions.WildcardKey] = new AgentWalletPolicyOptions { GlobalLimitUsd = 5 };
            options.Wallets.Agents["explicit"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 9 };
        });
        harness.SeedStatistics("plain-agent");

        var body = Body(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets"));

        var wallets = (JsonArray)body["wallets"]!;
        Assert.Equal(2, body["count"]!.GetValue<int>());
        Assert.DoesNotContain("*", wallets.Select(w => w!["agentId"]!.GetValue<string>()));

        // The plain agent resolves through the "*" fallback (isWildcard = true).
        var plain = wallets.Single(w => w!["agentId"]!.GetValue<string>() == "plain-agent")!.AsObject();
        Assert.True(plain["policy"]!["isWildcard"]!.GetValue<bool>());

        // The explicit entry is an EXACT match (isWildcard = false).
        var explicitWallet = wallets.Single(w => w!["agentId"]!.GetValue<string>() == "explicit")!.AsObject();
        Assert.False(explicitWallet["policy"]!["isWildcard"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(WalletEnforcement.Warn, "warn")]
    [InlineData(WalletEnforcement.BlockCloud, "blocked")]
    public async Task List_ZeroCapSurfacesOverLimit_WithTheMappedStatusString(WalletEnforcement enforcement, string expected)
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            // A fully exhausted cap (0 + 0 = 0) surfaces as over-limit even with no spend.
            options.Wallets.Agents["spent"] = new AgentWalletPolicyOptions
            {
                GlobalLimitUsd = 0,
                Enforcement = enforcement
            };
        });
        harness.SeedStatistics("spent");

        var body = Body(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets"));

        var wallet = ((JsonArray)body["wallets"]!).Single(w => w!["agentId"]!.GetValue<string>() == "spent")!.AsObject();
        Assert.Equal(expected, wallet["status"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------
    //  GET single
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetSingle_KnownStatisticsAgent_Returns200_UnknownReturns404_BlankReturns400()
    {
        await using var harness = await WalletHarness.StartAsync();
        harness.SeedStatistics("known-agent");

        var known = await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/known-agent");
        Assert.Equal(200, Status(known));
        Assert.Equal("known-agent", Body(known)["agentId"]!.GetValue<string>());

        // The durable-state leg (decision 2): a top-up-only agent is KNOWN.
        harness.Wallets.AdjustWallet("ghost", 1, null);
        Assert.Equal(200, Status(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/ghost")));

        var unknown = await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/never-seen");
        Assert.Equal(404, Status(unknown));
        Assert.NotNull(Body(unknown)["error"]);

        // Blank/whitespace-only ids are 400 (they must NEVER become "_unattributed").
        Assert.Equal(400, Status(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/%20")));
    }

    [Fact]
    public async Task GetSingle_CaseInsensitiveAndSlashSafeIds()
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            options.Wallets.Agents["mixedcase"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 3 };
        });

        // Case-insensitive lookup (the policy dictionary is OrdinalIgnoreCase).
        Assert.Equal(200, Status(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/MIXEDCASE")));

        // Slash-safe id: the client sends literal slashes (EscapeDataSegment), the catch-all
        // captures "team/alpha" and the handler unescapes/trims per segment.
        var put = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/team/alpha",
            WalletHarness.Json("""{"globalLimitUsd":7}"""), withKey: true);
        Assert.Equal(200, Status(put));
        Assert.Equal(7, WalletAgentNode(harness, "team/alpha")!["GlobalLimitUsd"]!.GetValue<double>());

        var single = await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/team/alpha");
        Assert.Equal(200, Status(single));
        Assert.Equal("team/alpha", Body(single)["agentId"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------
    //  Wildcard CRUD (decision 1)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Wildcard_Route_ManagesTheTemplatePolicy_ExactlyMatched()
    {
        await using var harness = await WalletHarness.StartAsync();

        var put = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/*",
            WalletHarness.Json("""{"globalLimitUsd":5,"enforcement":"block-cloud"}"""), withKey: true);
        Assert.Equal(200, Status(put));
        Assert.Equal("BlockCloud", WalletAgentNode(harness, "*")!["Enforcement"]!.GetValue<string>());

        // The "*" row itself is an EXACT match: isWildcard = false (it is the template).
        var single = await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/*");
        Assert.Equal(200, Status(single));
        Assert.False(Body(single)["policy"]!["isWildcard"]!.GetValue<bool>());

        // Ordinary agents now carry isWildcard = true through the fallback.
        harness.SeedStatistics("plain");
        var plain = await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/plain");
        Assert.True(Body(plain)["policy"]!["isWildcard"]!.GetValue<bool>());

        var deleted = await harness.GetJsonAsync(HttpMethod.Delete, "/api/router/wallets/*", withKey: true);
        Assert.Equal(200, Status(deleted));
        Assert.Null(WalletAgentNode(harness, "*"));
        Assert.Equal("unlimited", Body(deleted)["wallet"]!["status"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------
    //  PUT (full replace + validation + persistence contract)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Put_Upsert_FullReplace_AppliesInMemoryAndPersistsConfig()
    {
        await using var harness = await WalletHarness.StartAsync();

        var first = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/agent-a",
            WalletHarness.Json("""{"globalLimitUsd":10,"windowLimitUsd":5,"windowDays":7,"enforcement":"strict-block"}"""),
            withKey: true);
        Assert.Equal(200, Status(first));
        Assert.True(Body(first)["success"]!.GetValue<bool>());
        Assert.Equal("strict-block", Body(first)["wallet"]!["policy"]!["enforcement"]!.GetValue<string>());

        // In-memory apply (no restart) with the normalized values.
        var applied = harness.Options.CurrentValue.Wallets.Agents["agent-a"];
        Assert.Equal(10, applied.GlobalLimitUsd);
        Assert.Equal(WalletEnforcement.StrictBlock, applied.Enforcement);

        // SECOND PUT without caps = FULL replace: the caps are cleared (absent = disabled).
        var second = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/agent-a",
            WalletHarness.Json("""{"enforcement":"warn"}"""), withKey: true);
        Assert.Equal(200, Status(second));
        var node = WalletAgentNode(harness, "agent-a")!;
        Assert.False(node.ContainsKey("GlobalLimitUsd"));
        Assert.False(node.ContainsKey("WindowLimitUsd"));
        Assert.False(node.ContainsKey("WindowDays"));
        Assert.Equal("Warn", node["Enforcement"]!.GetValue<string>());
        Assert.Null(harness.Options.CurrentValue.Wallets.Agents["agent-a"].GlobalLimitUsd);
    }

    [Fact]
    public async Task Put_PreservesSiblingKeysAndOtherAgents()
    {
        await using var harness = await WalletHarness.StartAsync();
        await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/first",
            WalletHarness.Json("""{"globalLimitUsd":1}"""), withKey: true);

        // Hand-add a sibling Wallets key to the file — it must survive every wallet write.
        Directory.CreateDirectory(Path.GetDirectoryName(harness.ConfigPath)!);
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(harness.ConfigPath))!;
        ((JsonObject)root["OllamaRouter"]!["Wallets"]!)["EstimatedOutputTokens"] = 2048;
        File.WriteAllText(harness.ConfigPath, root.ToJsonString());

        await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/second",
            WalletHarness.Json("""{"globalLimitUsd":2}"""), withKey: true);

        root = (JsonObject)JsonNode.Parse(File.ReadAllText(harness.ConfigPath))!;
        var wallets = (JsonObject)root["OllamaRouter"]!["Wallets"]!;
        Assert.Equal(2048, wallets["EstimatedOutputTokens"]!.GetValue<int>());
        Assert.NotNull(wallets["Agents"]!["first"]);
        Assert.NotNull(wallets["Agents"]!["second"]);
    }

    [Theory]
    [InlineData("""{"globalLimitUsd":-1}""")]
    [InlineData("""{"windowLimitUsd":-0.5}""")]
    [InlineData("""{"windowDays":0}""")]
    [InlineData("""{"enforcement":"nope"}""")]
    public async Task Put_ValidationFailures_Return400(string body)
    {
        await using var harness = await WalletHarness.StartAsync();

        var result = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/agent-a", WalletHarness.Json(body), withKey: true);

        Assert.Equal(400, Status(result));
        Assert.False(Body(result)["success"]!.GetValue<bool>());
        Assert.Null(WalletAgentNode(harness, "agent-a")); // nothing persisted
    }

    [Fact]
    public async Task Put_BlankAgentId_Returns400()
    {
        await using var harness = await WalletHarness.StartAsync();

        var result = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/%20",
            WalletHarness.Json("""{"globalLimitUsd":1}"""), withKey: true);

        Assert.Equal(400, Status(result));
    }

    [Fact]
    public async Task Put_PersistenceFailure_Returns500_WithoutInMemoryChange()
    {
        await using var harness = await WalletHarness.StartAsync();

        // SAVE-FAILURE recipe: a DIRECTORY at the config file path breaks the atomic write.
        Directory.CreateDirectory(harness.ConfigPath);

        var result = await harness.GetJsonAsync(
            HttpMethod.Put, "/api/router/wallets/agent-a",
            WalletHarness.Json("""{"globalLimitUsd":1}"""), withKey: true);

        Assert.Equal(500, Status(result));
        Assert.False(Body(result)["success"]!.GetValue<bool>());
        // NO in-memory change (file-first ordering — memory and disk never diverge).
        Assert.False(harness.Options.CurrentValue.Wallets.Agents.ContainsKey("agent-a"));
    }

    // ------------------------------------------------------------------
    //  POST adjust
    // ------------------------------------------------------------------

    [Fact]
    public async Task Adjust_DeltaAdditive_NegativeDebitAndCombination()
    {
        await using var harness = await WalletHarness.StartAsync();

        var first = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/ghost/adjust",
            WalletHarness.Json("""{"addUsd":5}"""), withKey: true);
        Assert.Equal(200, Status(first));
        Assert.Equal(5.0, Body(first)["wallet"]!["creditAdjustmentUsd"]!.GetValue<double>());

        // A second delta ADDS to the stored top-up (delta-additive contract).
        var second = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/ghost/adjust",
            WalletHarness.Json("""{"addUsd":-2}"""), withKey: true);
        Assert.Equal(3.0, Body(second)["wallet"]!["creditAdjustmentUsd"]!.GetValue<double>());

        // Unknown agents are allowed (pre-provisioned credits — decision 2).
        var fresh = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/never-seen/adjust",
            WalletHarness.Json("""{"addUsd":7}"""), withKey: true);
        Assert.Equal(200, Status(fresh));
        Assert.Equal(7.0, Body(fresh)["wallet"]!["creditAdjustmentUsd"]!.GetValue<double>());
    }

    [Fact]
    public async Task Adjust_AbsoluteSet_ComputesTheDeltaAgainstTheStoredTopUp()
    {
        await using var harness = await WalletHarness.StartAsync();
        harness.Wallets.AdjustWallet("agent-a", 10, null);

        var result = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/agent-a/adjust",
            WalletHarness.Json("""{"setAdjustmentUsd":4}"""), withKey: true);

        Assert.Equal(200, Status(result));
        Assert.Equal(4.0, Body(result)["wallet"]!["creditAdjustmentUsd"]!.GetValue<double>());
    }

    [Fact]
    public async Task Adjust_ResetGlobal_MovesTheBaseline_TheTopUpSurvives()
    {
        await using var harness = await WalletHarness.StartAsync();
        harness.Wallets.AdjustWallet("agent-a", 3, null);

        var result = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/agent-a/adjust",
            WalletHarness.Json("""{"resetGlobal":true}"""), withKey: true);

        Assert.Equal(200, Status(result));
        var wallet = Body(result)["wallet"]!.AsObject();
        Assert.Equal(3.0, wallet["creditAdjustmentUsd"]!.GetValue<double>()); // the top-up SURVIVES
        Assert.Equal(
            DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd"),
            wallet["globalResetDate"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"addUsd":1,"setAdjustmentUsd":2}""")] // mutually exclusive
    [InlineData("""{}""")] // all-absent
    public async Task Adjust_ValidationFailures_Return400(string body)
    {
        await using var harness = await WalletHarness.StartAsync();

        var result = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/agent-a/adjust",
            WalletHarness.Json(body), withKey: true);

        Assert.Equal(400, Status(result));
        Assert.False(Body(result)["success"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Adjust_MissingSuffix_Returns404()
    {
        await using var harness = await WalletHarness.StartAsync();

        // The terminal catch-all sniffs the trailing "/adjust"; anything else is an invalid
        // wallet path (the RouterPreloadEndpoints ROUTE NOTE pattern).
        var result = await harness.GetJsonAsync(
            HttpMethod.Post, "/api/router/wallets/agent-a",
            WalletHarness.Json("""{"addUsd":1}"""), withKey: true);

        Assert.Equal(404, Status(result));
        Assert.NotNull(Body(result)["error"]);
    }

    // ------------------------------------------------------------------
    //  DELETE (clean slate ordering)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Delete_CleanSlate_RemovesConfigPolicyAndDurableState()
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            options.Wallets.Agents["agent-a"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 10 };
        });
        harness.Wallets.AdjustWallet("agent-a", 4, DateOnly.FromDateTime(DateTime.Today));

        var result = await harness.GetJsonAsync(HttpMethod.Delete, "/api/router/wallets/agent-a", withKey: true);

        Assert.Equal(200, Status(result));
        Assert.True(Body(result)["success"]!.GetValue<bool>());

        // Config: the explicit policy is gone; durable state: cleared (post-delete echo = unlimited).
        Assert.Null(WalletAgentNode(harness, "agent-a"));
        var wallet = Body(result)["wallet"]!.AsObject();
        Assert.Equal("unlimited", wallet["status"]!.GetValue<string>());
        Assert.Equal(0.0, wallet["creditAdjustmentUsd"]!.GetValue<double>());
        Assert.False(harness.Options.CurrentValue.Wallets.Agents.ContainsKey("agent-a"));
    }

    [Fact]
    public async Task Delete_UnknownAgent_Returns404_BeforeAnyMutation()
    {
        await using var harness = await WalletHarness.StartAsync();

        var result = await harness.GetJsonAsync(HttpMethod.Delete, "/api/router/wallets/never-seen", withKey: true);

        Assert.Equal(404, Status(result));
    }

    [Fact]
    public async Task Delete_PersistenceFailure_Returns500_WithDurableStateUntouched()
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            options.Wallets.Agents["agent-a"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 10 };
        });
        harness.Wallets.AdjustWallet("agent-a", 4, null);

        // SAVE-FAILURE recipe: the config write fails → the durable state must be untouched
        // (the config-first ordering guarantees the two stores never diverge).
        File.Delete(harness.ConfigPath);
        Directory.CreateDirectory(harness.ConfigPath);

        var result = await harness.GetJsonAsync(HttpMethod.Delete, "/api/router/wallets/agent-a", withKey: true);

        Assert.Equal(500, Status(result));
        Assert.Equal(4.0, harness.Wallets.GetStatus("agent-a").CreditAdjustmentUsd);
        Assert.True(harness.Wallets.HasWalletState("agent-a"));
    }

    // ------------------------------------------------------------------
    //  API-key enforcement (default security mode)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("PUT", "/api/router/wallets/agent-a", """{"globalLimitUsd":1}""")]
    [InlineData("POST", "/api/router/wallets/agent-a/adjust", """{"addUsd":1}""")]
    [InlineData("DELETE", "/api/router/wallets/agent-a", null)]
    public async Task MutatingWalletRoutes_KeylessReturn401_WithKeyPass(string method, string path, string? body)
    {
        await using var harness = await WalletHarness.StartAsync(options =>
        {
            options.Wallets.Agents["agent-a"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 10 };
        });
        harness.SeedStatistics("agent-a");

        var keyless = await harness.GetJsonAsync(
            new HttpMethod(method), path, body is null ? null : WalletHarness.Json(body));
        Assert.Equal(401, Status(keyless));

        var authorized = await harness.GetJsonAsync(
            new HttpMethod(method), path, body is null ? null : WalletHarness.Json(body), withKey: true);
        Assert.NotEqual(401, Status(authorized));
    }

    [Fact]
    public async Task ReadWalletRoutes_AreKeyless()
    {
        await using var harness = await WalletHarness.StartAsync();

        Assert.Equal(200, Status(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets")));

        harness.SeedStatistics("agent-a");
        Assert.Equal(200, Status(await harness.GetJsonAsync(HttpMethod.Get, "/api/router/wallets/agent-a")));
    }
}
