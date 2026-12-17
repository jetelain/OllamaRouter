using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moq;
using OllamaRouter.Cli;
using OllamaRouter.Cli.Commands;
using OllamaRouter.Client;
using OllamaRouter.Client.Process;
using OllamaRouter.Endpoints.RouterApi.Info;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.Tests.Cli;

/// <summary>
/// Task #200: unit tests of <c>ollamarouter wallet list|show|set|add|reset|remove</c> — Moq
/// <c>IOllamaRouterApiClient</c> + <c>IOllamaRouterDaemonLauncher</c> with <see cref="StringWriter"/>
/// contexts (the OperationalCommandsTests pattern): sub-verb dispatch + usage errors (exit 2),
/// the fetch-merge-PUT <c>set</c> semantics (GET called; merged full policy; 404 → empty base;
/// <c>--clear-global</c>/<c>--clear-window</c>), <c>--window &lt;usd&gt;/&lt;days&gt;d</c> /
/// <c>--mode</c> / USD parsing, the adjust/reset/remove client-call verification, table vs
/// <c>--json</c> output, exit code 1 on API failure and the dispatcher/help registration.
/// </summary>
public class WalletCommandTests
{
    private static readonly Uri TestBaseUrl = new("http://127.0.0.1:11434/");

    // ------------------------------------------------------------------
    //  harness
    // ------------------------------------------------------------------

    private static CliContext BuildContext(
        Mock<IOllamaRouterApiClient> client,
        Mock<IOllamaRouterDaemonLauncher> launcher,
        out StringWriter output,
        out StringWriter error)
    {
        output = new StringWriter();
        error = new StringWriter();
        return CliContext.Create(
            baseUrl: TestBaseUrl,
            client: client.Object,
            launcher: launcher.Object,
            output: output,
            error: error);
    }

    private static Mock<IOllamaRouterDaemonLauncher> RunningLauncher()
    {
        var launcher = new Mock<IOllamaRouterDaemonLauncher>();
        launcher.Setup(l => l.EnsureRunningAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterDaemonStatus(
                RouterDaemonState.Running,
                new RouterInfoResponse("9.9.9-test", true,
                    new RouterFleetSummary(0, 0, false), new RouterFeatures(false, false, false, false),
                    4242, DateTimeOffset.UtcNow, 0),
                null));
        return launcher;
    }

    private static RouterWalletItem Wallet(
        string agentId = "agent-a",
        string status = "ok",
        RouterWalletPolicyDto? policy = null,
        double creditAdjustmentUsd = 0) =>
        new()
        {
            AgentId = agentId,
            Status = status,
            Policy = policy,
            CloudSpendUsd = 1.5,
            WindowSpendUsd = 0.25,
            InFlightUsd = 0,
            CreditAdjustmentUsd = creditAdjustmentUsd,
            GlobalRemainingUsd = policy?.GlobalLimitUsd is { } g ? g - 1.5 : null,
            RemainingUsd = policy is null ? null : 3.25,
        };

    private static RouterWalletMutationResponse Mutation(string agentId = "agent-a") =>
        new()
        {
            Success = true,
            Message = "done",
            Wallet = Wallet(agentId),
        };

    // ------------------------------------------------------------------
    //  list
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_RendersTheTable_WithPolicyAndAdjustmentColumns()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new RouterWalletListResponse
            {
                Count = 2,
                Wallets =
                [
                    Wallet("budget-agent", "blocked", new RouterWalletPolicyDto
                    {
                        GlobalLimitUsd = 10, WindowLimitUsd = 5, WindowDays = 7, Enforcement = "block-cloud"
                    }),
                    Wallet("free-agent", "unlimited"),
                ],
            });

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["list"], CancellationToken.None);

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains("Wallets: 2", text);
        Assert.Contains("budget-agent", text);
        Assert.Contains("blocked", text);
        Assert.Contains("$10", text);
        Assert.Contains("5/7d", text);
        Assert.Contains("block-cloud", text);
        Assert.Contains("unlimited", text);
        // The unlimited row carries the em-dash policy placeholder.
        Assert.Contains('\u2014', text);
    }

    [Fact]
    public async Task List_Json_PrintsTheRawResponseDocument()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new RouterWalletListResponse { Count = 0, Wallets = [] });

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["list", "--json"], CancellationToken.None);

        Assert.Equal(0, exit);
        var json = JsonNode.Parse(output.ToString())!.AsObject();
        Assert.Equal(0, json["count"]!.GetValue<int>());
        Assert.Empty((JsonArray)json["wallets"]!);
    }

    // ------------------------------------------------------------------
    //  show
    // ------------------------------------------------------------------

    [Fact]
    public async Task Show_RendersTheDetail_AndCallsTheDaemonGateFirst()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletAsync("agent-a", It.IsAny<CancellationToken>())).ReturnsAsync(
            Wallet(policy: new RouterWalletPolicyDto
            {
                GlobalLimitUsd = 10, Enforcement = "warn", IsWildcard = true
            }, creditAdjustmentUsd: 2.5));
        var launcher = RunningLauncher();

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, launcher, out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["show", "agent-a"], CancellationToken.None);

        Assert.Equal(0, exit);
        launcher.Verify(l => l.EnsureRunningAsync(It.IsAny<CancellationToken>()), Times.Once);
        var text = output.ToString();
        Assert.Contains("Status:       ok", text);
        Assert.Contains("wildcard:          yes", text);
        Assert.Contains("Adjustment:       2.5", text);
        Assert.Contains("Remaining:        $3.25", text);
    }

    // ------------------------------------------------------------------
    //  set (fetch-merge-PUT — decision 3)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Set_MergesTheFlagsOntoTheFetchedPolicy()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletAsync("agent-a", It.IsAny<CancellationToken>())).ReturnsAsync(
            Wallet(policy: new RouterWalletPolicyDto
            {
                GlobalLimitUsd = 10, WindowLimitUsd = 5, WindowDays = 7, Enforcement = "warn"
            }));
        client.Setup(c => c.SetWalletPolicyAsync("agent-a", It.IsAny<SetWalletPolicyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mutation());

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        // Setting ONLY the global cap must NOT clobber the window cap or the enforcement.
        var exit = await new WalletCommand().ExecuteAsync(context, ["set", "agent-a", "--global", "20"], CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.SetWalletPolicyAsync("agent-a", It.Is<SetWalletPolicyRequest>(r =>
            r.GlobalLimitUsd == 20 &&
            r.WindowLimitUsd == 5 &&
            r.WindowDays == 7 &&
            r.Enforcement == "warn"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("wallet policy updated for 'agent-a'", output.ToString());
    }

    [Fact]
    public async Task Set_UnknownAgent_FetchMergeStartsFromAnEmptyBase()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletAsync("ghost", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OllamaRouterApiException(HttpStatusCode.NotFound, "wallet not found: ghost"));
        client.Setup(c => c.SetWalletPolicyAsync("ghost", It.IsAny<SetWalletPolicyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mutation("ghost"));

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(
            context, ["set", "ghost", "--mode", "strict-block"], CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.SetWalletPolicyAsync("ghost", It.Is<SetWalletPolicyRequest>(r =>
            r.GlobalLimitUsd == null &&
            r.WindowLimitUsd == null &&
            r.WindowDays == null &&
            r.Enforcement == "strict-block"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Set_ClearFlags_RemoveTheIndividualCaps_KeepingTheRest()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletAsync("agent-a", It.IsAny<CancellationToken>())).ReturnsAsync(
            Wallet(policy: new RouterWalletPolicyDto
            {
                GlobalLimitUsd = 10, WindowLimitUsd = 5, WindowDays = 7, Enforcement = "block-cloud"
            }));
        client.Setup(c => c.SetWalletPolicyAsync("agent-a", It.IsAny<SetWalletPolicyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mutation());

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(
            context, ["set", "agent-a", "--clear-global", "--window", "8/3d"], CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.SetWalletPolicyAsync("agent-a", It.Is<SetWalletPolicyRequest>(r =>
            r.GlobalLimitUsd == null && // cleared
            r.WindowLimitUsd == 8 &&
            r.WindowDays == 3 &&
            r.Enforcement == "block-cloud"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("5/7")]    // trailing 'd' optional
    [InlineData("5/7d")]
    [InlineData("5/7D")]   // case-insensitive suffix
    public void WindowParsing_AcceptsBothForms(string input)
    {
        Assert.True(WalletCommand.TryParseWindow(input, out var usd, out var days));
        Assert.Equal(5, usd);
        Assert.Equal(7, days);
    }

    [Theory]
    [InlineData("5")]        // days part missing
    [InlineData("5/")]       // both parts required
    [InlineData("/7")]
    [InlineData("5/0")]      // days < 1
    [InlineData("-1/7")]     // usd < 0
    [InlineData("abc/7")]
    [InlineData("5/xyz")]
    public void WindowParsing_RejectsMalformedForms(string input)
    {
        Assert.False(WalletCommand.TryParseWindow(input, out _, out _));
    }

    [Theory]
    [InlineData("warn")]
    [InlineData("BLOCK-CLOUD")]
    [InlineData("Strict-Block")]
    public void ModeParsing_AcceptsTheThreeLevels_CaseInsensitively(string input)
    {
        Assert.True(WalletCommand.TryParseMode(input, out var mode));
        Assert.Equal(input.ToLowerInvariant(), mode);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("block")]
    [InlineData("")]
    public void ModeParsing_RejectsUnknownLevels(string input)
    {
        Assert.False(WalletCommand.TryParseMode(input, out var mode));
        Assert.Null(mode);
    }

    // ------------------------------------------------------------------
    //  add / reset / remove
    // ------------------------------------------------------------------

    [Fact]
    public async Task Add_SendsTheDeltaTopUp_NegativeDebitAllowed()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.AdjustWalletAsync("agent-a", It.IsAny<AdjustWalletRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mutation());

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["add", "agent-a", "-2.5"], CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.AdjustWalletAsync("agent-a", It.Is<AdjustWalletRequest>(r =>
            r.AddUsd == -2.5 && r.SetAdjustmentUsd == null && r.ResetGlobal == null), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("added -2.5 to 'agent-a'", output.ToString());
    }

    [Fact]
    public async Task Reset_SendsTheBaselineResetOnly()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.AdjustWalletAsync("agent-a", It.IsAny<AdjustWalletRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mutation());

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["reset", "agent-a", "--json"], CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.AdjustWalletAsync("agent-a", It.Is<AdjustWalletRequest>(r =>
            r.AddUsd == null && r.SetAdjustmentUsd == null && r.ResetGlobal == true), It.IsAny<CancellationToken>()), Times.Once);
        // --json prints the raw mutation response.
        var json = JsonNode.Parse(output.ToString())!.AsObject();
        Assert.True(json["success"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Remove_CallsTheCleanSlateDelete()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.DeleteWalletPolicyAsync("agent-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mutation());

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["remove", "agent-a"], CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.DeleteWalletPolicyAsync("agent-a", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("removed the wallet for 'agent-a'", output.ToString());
    }

    // ------------------------------------------------------------------
    //  usage errors (exit 2) + API failures (exit 1)
    // ------------------------------------------------------------------

    public static TheoryData<string[]> UsageErrorCases()
    {
        var data = new TheoryData<string[]>();
        data.Add([]);                                          // missing sub-verb
        data.Add(["bogus"]);                                   // unknown sub-verb
        data.Add(["show"]);                                    // missing agent id
        data.Add(["show", "  "]);                              // blank agent id
        data.Add(["set", "agent-a"]);                          // no mutator
        data.Add(["set", "agent-a", "--global", "-1"]);        // negative global
        data.Add(["set", "agent-a", "--global", "abc"]);       // non-finite global
        data.Add(["set", "agent-a", "--window", "5"]);         // malformed window
        data.Add(["set", "agent-a", "--mode", "nope"]);        // unknown mode
        data.Add(["add", "agent-a"]);                          // missing usd
        data.Add(["add", "agent-a", "abc"]);                   // non-finite usd
        data.Add(["add", "agent-a", "5", "6"]);                // too many positionals
        return data;
    }

    [Theory]
    [MemberData(nameof(UsageErrorCases))]
    public async Task UsageErrors_ReturnExit2(string[] args)
    {
        var client = new Mock<IOllamaRouterApiClient>();
        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, args, CancellationToken.None);

        Assert.Equal(2, exit);
        Assert.Contains("usage: ollamarouter wallet", error.ToString());
        // No API call may happen for a usage error.
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApiFailure_PrintsErrorAndReturns1()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OllamaRouterApiException(HttpStatusCode.Unauthorized, "missing API key"));

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(context, ["list"], CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Contains("error: missing API key", error.ToString());
    }

    [Fact]
    public async Task Set_FetchApiFailure_Exits1WithoutPutting()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletAsync("agent-a", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OllamaRouterApiException(HttpStatusCode.InternalServerError, "boom"));

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await new WalletCommand().ExecuteAsync(
            context, ["set", "agent-a", "--global", "5"], CancellationToken.None);

        Assert.Equal(1, exit);
        client.Verify(c => c.SetWalletPolicyAsync(It.IsAny<string>(), It.IsAny<SetWalletPolicyRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ------------------------------------------------------------------
    //  dispatcher + help registration
    // ------------------------------------------------------------------

    [Fact]
    public async Task Dispatcher_RoutesWalletToList()
    {
        var client = new Mock<IOllamaRouterApiClient>();
        client.Setup(c => c.GetWalletsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new RouterWalletListResponse { Count = 0, Wallets = [] });

        var output = new StringWriter();
        var error = new StringWriter();
        var context = BuildContext(client, RunningLauncher(), out output, out error);

        var exit = await CliDispatcher.DispatchAsync(["wallet", "list", "--json"], context, () => false, CancellationToken.None);

        Assert.Equal(0, exit);
        client.Verify(c => c.GetWalletsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Help_ListsTheWalletCommand()
    {
        var writer = new StringWriter();
        HelpCommand.UsageText.Write(writer);

        Assert.Contains("wallet", writer.ToString());
    }
}
