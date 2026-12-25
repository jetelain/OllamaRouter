using System.Net;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views;
using OllamaRouter.Client;
using OllamaRouter.Endpoints;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Endpoints.RouterApi.Sessions;
using OllamaRouter.Endpoints.RouterApi.Wallets;
using OllamaRouter.Services.Monitoring;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 4 regression tests for dialogs, agent sessions/wallets, fleet targets, and
/// monitor visuals (bugs A9, A13, A16, A17, A18, and A19).
/// </summary>
public sealed class Stream4DialogsWalletsAndMonitorTests
{
    private static readonly DateTimeOffset LastSeen = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A9_UninstallAsync_UncheckedTarget_RemainsSkippedNotFailed()
    {
        var client = new FakeRouterApiClient
        {
            UninstallResponse = new RouterModelUninstallResponse(
                "llama3:8b",
                [new RouterModelUninstallTargetResult("Local", true)]),
        };
        var vm = new UninstallDialogViewModel("llama3:8b", ["Local", "Remote"], () => client);
        vm.Targets[1].IsSelected = false;

        await vm.UninstallAsync();

        Assert.True(vm.Targets[0].Succeeded);
        Assert.Equal("deleted", vm.Targets[0].ResultText);
        Assert.Null(vm.Targets[1].Succeeded);
        Assert.Null(vm.Targets[1].ResultText);
    }

    [Fact]
    public void A13_AgentWalletRow_FormattedLimit_GlobalCapOnly_NoDanglingSeparator()
    {
        var row = new AgentWalletRow(
            "agent-g",
            new RouterWalletItem
            {
                AgentId = "agent-g",
                Status = "ok",
                Policy = new RouterWalletPolicyDto { GlobalLimitUsd = 10.0, Enforcement = "warn" },
            },
            Usage: null,
            UsageCurrency: "$");

        Assert.Equal("global $10.00", row.FormattedLimit);
    }

    [Fact]
    public void A13_AgentWalletRow_FormattedLimit_WindowCapOnly_NoLeadingSeparator()
    {
        var row = new AgentWalletRow(
            "agent-w",
            new RouterWalletItem
            {
                AgentId = "agent-w",
                Status = "ok",
                Policy = new RouterWalletPolicyDto { WindowLimitUsd = 5.0, WindowDays = 7, Enforcement = "warn" },
            },
            Usage: null,
            UsageCurrency: "$");

        Assert.Equal("window $5.00/7d", row.FormattedLimit);
    }

    [Fact]
    public async Task A16_EditAgentWalletDialogViewModel_IsBusy_RaisesCanExecuteChangedOnAllFiveCommands()
    {
        var client = new FakeRouterApiClient();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.WalletMutationGate = gate;

        var vm = new EditAgentWalletDialogViewModel(
            new RouterWalletItem { AgentId = "agent-a", Status = "ok" },
            usageRow: null,
            () => client,
            (_, _) => Task.FromResult(true));

        var saveCount = 0;
        var topUpCount = 0;
        var adjustCount = 0;
        var resetCount = 0;
        var deleteCount = 0;

        vm.SavePolicyCommand.CanExecuteChanged += (_, _) => saveCount++;
        vm.TopUpCommand.CanExecuteChanged += (_, _) => topUpCount++;
        vm.SetAdjustmentCommand.CanExecuteChanged += (_, _) => adjustCount++;
        vm.ResetGlobalCommand.CanExecuteChanged += (_, _) => resetCount++;
        vm.DeleteCommand.CanExecuteChanged += (_, _) => deleteCount++;

        var task = vm.SavePolicyCommand.ExecuteAsync(null);
        while (!vm.IsBusy)
        {
            await Task.Yield();
        }

        gate.SetResult();
        await task;

        Assert.True(saveCount >= 2, $"SavePolicyCommand raised {saveCount} times");
        Assert.True(topUpCount >= 2, $"TopUpCommand raised {topUpCount} times");
        Assert.True(adjustCount >= 2, $"SetAdjustmentCommand raised {adjustCount} times");
        Assert.True(resetCount >= 2, $"ResetGlobalCommand raised {resetCount} times");
        Assert.True(deleteCount >= 2, $"DeleteCommand raised {deleteCount} times");
    }

    [Fact]
    public async Task A16_EditAgentWalletDialogViewModel_DeleteSuccess_ClearsPolicyFieldsAndResetsEnforcement()
    {
        var client = new FakeRouterApiClient
        {
            WalletMutationResult = new RouterWalletMutationResponse
            {
                Success = true,
                Message = "deleted",
                Wallet = new RouterWalletItem { AgentId = "agent-a", Status = "unlimited", Policy = null },
            },
        };
        var vm = new EditAgentWalletDialogViewModel(
            new RouterWalletItem
            {
                AgentId = "agent-a",
                Status = "ok",
                Policy = new RouterWalletPolicyDto
                {
                    GlobalLimitUsd = 10.0,
                    WindowLimitUsd = 5.0,
                    WindowDays = 7,
                    Enforcement = "strict-block",
                },
            },
            usageRow: null,
            () => client,
            (_, _) => Task.FromResult(true));

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.GlobalLimitText);
        Assert.Equal(string.Empty, vm.WindowLimitText);
        Assert.Equal(string.Empty, vm.WindowDaysText);
        Assert.Equal("warn", vm.SelectedEnforcement);
    }

    [Fact]
    public async Task A16_EditAgentWalletDialogViewModel_TopUpSuccess_ClearsAddUsdText()
    {
        var client = new FakeRouterApiClient();
        var vm = new EditAgentWalletDialogViewModel(
            new RouterWalletItem { AgentId = "agent-a", Status = "ok" },
            usageRow: null,
            () => client,
            (_, _) => Task.FromResult(true))
        {
            AddUsdText = "5.0",
        };

        await vm.TopUpCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.AddUsdText);
    }

    [Fact]
    public async Task A16_EditAgentWalletDialogViewModel_SetAdjustmentSuccess_ClearsSetAdjustmentText()
    {
        var client = new FakeRouterApiClient();
        var vm = new EditAgentWalletDialogViewModel(
            new RouterWalletItem { AgentId = "agent-a", Status = "ok" },
            usageRow: null,
            () => client,
            (_, _) => Task.FromResult(true))
        {
            SetAdjustmentText = "3.0",
        };

        await vm.SetAdjustmentCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.SetAdjustmentText);
    }

    [Fact]
    public async Task A17_AgentSessionsViewModel_WalletPeriodSwitchRace_OlderResponseDoesNotOverwriteNewer()
    {
        var oldCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldCall = new TaskCompletionSource<RouterAgentUsageListResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new FakeRouterApiClient
        {
            SessionsResponse = new RouterSessionUsageListResponse("$", 0, []),
            WalletsResponse = new RouterWalletListResponse
            {
                Count = 1,
                Wallets = [new RouterWalletItem { AgentId = "agent-a", Status = "unlimited" }],
            },
        };
        var client = new DelegatingRouterApiClient(inner)
        {
            OnGetAgents = (days, _) =>
            {
                if (days == 7)
                {
                    oldCallEntered.TrySetResult();
                    return releaseOldCall.Task;
                }

                return Task.FromResult(new RouterAgentUsageListResponse("$", 1,
                    [UsageItem("agent-a", 9.99)]));
            },
        };

        await using var vm = new AgentSessionsViewModel(() => client);

        var slowRefresh = vm.RefreshAsync();
        await oldCallEntered.Task;

        vm.SelectedWalletPeriod = vm.WalletPeriodOptions.First(o => o.Period == AgentWalletPeriod.Today);
        for (var i = 0; i < 20_000 && vm.WalletRows.FirstOrDefault()?.FormattedSpend != "$ 9.99"; i++)
        {
            await Task.Yield();
        }

        Assert.Equal("$ 9.99", Assert.Single(vm.WalletRows).FormattedSpend);

        releaseOldCall.SetResult(new RouterAgentUsageListResponse("$", 1,
            [UsageItem("agent-a", 1.11)]));
        await slowRefresh;

        Assert.Equal("$ 9.99", Assert.Single(vm.WalletRows).FormattedSpend);
    }

    [Fact]
    public async Task A17_AgentSessionsViewModel_CancelledRefresh_DoesNotCallWalletSectionOrSetError()
    {
        using var cts = new CancellationTokenSource();
        var walletsCalls = 0;
        var inner = new FakeRouterApiClient();
        var client = new DelegatingRouterApiClient(inner)
        {
            OnGetSessions = ct =>
            {
                // Cancel mid-refresh (after entering RefreshCoreAsync / _refreshGate).
                cts.Cancel();
                return Task.FromCanceled<RouterSessionUsageListResponse>(ct);
            },
            OnGetWallets = ct =>
            {
                walletsCalls++;
                ct.ThrowIfCancellationRequested();
                return inner.GetWalletsAsync(ct);
            },
        };

        await using var vm = new AgentSessionsViewModel(() => client);

        await vm.RefreshAsync(cts.Token);

        Assert.Equal(0, walletsCalls);
        Assert.Null(vm.WalletSectionError);
    }

    [Fact]
    public async Task A18_FleetTargetsViewModel_TogglePersistedEnabledFailure_RefreshesRowState()
    {
        var inner = new FakeRouterApiClient();
        FleetTargetsViewModelTests.SeedFleet(inner);
        var fleetCalls = 0;
        var client = new DelegatingRouterApiClient(inner)
        {
            OnGetFleet = ct =>
            {
                fleetCalls++;
                return inner.GetFleetAsync(ct);
            },
            OnUpdateTarget = (_, _, _) =>
                throw new OllamaRouterApiException(HttpStatusCode.InternalServerError, "toggle failed"),
        };

        await using var vm = new FleetTargetsViewModel(() => client);
        await vm.RefreshAsync();
        var initialRow = vm.Rows[0];
        var callsBefore = fleetCalls;

        await vm.TogglePersistedEnabledCommand.ExecuteAsync(initialRow);

        Assert.True(vm.IsErrorVisible);
        Assert.True(fleetCalls > callsBefore, "expected FleetTargetsViewModel to refresh after a failed toggle");
        Assert.NotSame(initialRow, vm.Rows[0]);
        Assert.True(vm.Rows[0].Enabled);
    }

    [Fact]
    public void A19_TargetLocationVisuals_TotalRow_IsNotClassifiedAsRemote()
    {
        Assert.NotEqual("remote", TargetLocationVisuals.ClassifyLocation("total"));
        Assert.NotEqual("\uD83D\uDCE1", TargetEmojiConverter.Instance.Convert("total", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotSame(TargetLocationVisuals.RemoteBrush, TargetBrushConverter.Instance.Convert("total", typeof(object), null, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A19_MonitorViewModel_FirstPoll_RegistersFleetLocationsBeforeUsageAndSavings()
    {
        var targetName = $"workstation-{Guid.NewGuid():N}";
        var client = new FakeRouterApiClient
        {
            MonitorState = new MonitorStateResponse(
                true,
                [new MonitorFleetTargetItem(targetName, true, "Online", 0, "-", "local", "http://10.0.0.5:11434/")],
                new MonitorStatisticsStatus(
                    new Dictionary<string, ActivityStatisticsTotals>(),
                    new Dictionary<string, ActivityStatisticsTotals>
                    {
                        [targetName] = new(3, 1000, 500, 0, 1200),
                    }),
                [],
                [],
                new MonitorCostStatus(
                    "$", 2.0, 0.0,
                    new Dictionary<string, double> { [targetName] = 2.0 },
                    0.1,
                    new Dictionary<string, double> { [targetName] = 0.1 })),
        };

        await using var vm = new MonitorViewModel(() => client);
        await vm.RefreshAsync();

        var ratio = Assert.Single(vm.UsageRatios, r => r.Name == targetName);
        Assert.Equal("local", ratio.Location);
        var savings = Assert.Single(vm.PerTargetSavingsList, s => s.Name == targetName);
        Assert.Equal("local", savings.Location);
    }

    private static RouterAgentUsageItem UsageItem(string agentId, double actualCloudCost) => new(
        agentId, LastSeen,
        new RouterAgentUsageTotals(1, 100, 10, 20, 50.0),
        new RouterAgentUsageTotals(1, 100, 10, 20, 50.0),
        new RouterAgentUsageTotals(1, 100, 10, 20, 50.0),
        actualCloudCost, 0.0, actualCloudCost, actualCloudCost, actualCloudCost);
}
