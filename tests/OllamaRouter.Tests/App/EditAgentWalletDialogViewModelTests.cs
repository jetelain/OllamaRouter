using System.Net;
using OllamaRouter.App.ViewModels;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.Tests.App;

/// <summary>
/// <see cref="EditAgentWalletDialogViewModel"/> tests (task #204): the policy prefill from
/// the wallet item (invariant culture), the validation matrix (non-numeric/negative caps,
/// the window-days-required-with-a-window-cap guard, the top-up/set-adjustment mutual
/// exclusion, blank-amount rejection), the FULL-replace PUT body (blank → null), the adjust
/// bodies (exactly one of addUsd / setAdjustmentUsd / resetGlobal), the DELETE confirmation
/// gate (true → one client call; false → no call + "Delete cancelled"), the busy guard
/// (overlapping execution skipped), and the success echo (response.Wallet replaces the VM
/// state + the parent onMutated hook fires).
/// </summary>
public sealed class EditAgentWalletDialogViewModelTests
{
    private readonly FakeRouterApiClient _client = new();
    private readonly List<(string Message, string Title)> _confirmations = [];
    private bool _confirmResult = true;
    private int _mutatedCount;

    private static RouterWalletItem Wallet(
        string agentId = "agent-a",
        string status = "ok",
        RouterWalletPolicyDto? policy = null,
        double cloudSpend = 1.2346,
        double? remaining = 8.7654) => new()
    {
        AgentId = agentId,
        Status = status,
        Policy = policy,
        CloudSpendUsd = cloudSpend,
        RemainingUsd = remaining,
    };

    private static RouterWalletPolicyDto Policy(
        double? global = null, double? window = null, int? days = null, string enforcement = "warn", bool wildcard = false) => new()
    {
        GlobalLimitUsd = global,
        WindowLimitUsd = window,
        WindowDays = days,
        Enforcement = enforcement,
        IsWildcard = wildcard,
    };

    private EditAgentWalletDialogViewModel CreateVm(
        RouterWalletItem? wallet = null,
        RouterAgentUsageItem? usageRow = null) =>
        new(
            wallet ?? Wallet(),
            usageRow,
            () => _client,
            (message, title) =>
            {
                _confirmations.Add((message, title));
                return Task.FromResult(_confirmResult);
            },
            onMutated: () => _mutatedCount++,
            usageCurrency: "$");

    // ------------------------------------------------------------------
    //  Prefill
    // ------------------------------------------------------------------

    [Fact]
    public void Prefill_CapsDaysAndEnforcement_ComingFromTheWalletPolicy_InvariantCulture()
    {
        var vm = CreateVm(Wallet(policy: Policy(global: 10.5, window: 2.25, days: 7, enforcement: "block-cloud", wildcard: true)));

        Assert.Equal("10.5", vm.GlobalLimitText);
        Assert.Equal("2.25", vm.WindowLimitText);
        Assert.Equal("7", vm.WindowDaysText);
        Assert.Equal("block-cloud", vm.SelectedEnforcement);
        Assert.Equal("agent-a", vm.AgentId);
    }

    [Fact]
    public void Prefill_UnlimitedWallet_BlankCapsAndDefaultWarnEnforcement()
    {
        var vm = CreateVm(Wallet(status: "unlimited", policy: null, cloudSpend: 0, remaining: null));

        Assert.Equal(string.Empty, vm.GlobalLimitText);
        Assert.Equal(string.Empty, vm.WindowLimitText);
        Assert.Equal(string.Empty, vm.WindowDaysText);
        Assert.Equal("warn", vm.SelectedEnforcement);
        Assert.Equal("UNLIMITED", vm.StatusText);
        Assert.Equal("Unlimited", vm.RemainingText);
    }

    [Fact]
    public void InfoSection_FormatsTheUsdDomainFiguresAndTheUsageLifetimeSpend()
    {
        var usage = new RouterAgentUsageItem(
            "agent-a", DateTimeOffset.UnixEpoch,
            new RouterAgentUsageTotals(1, 1, 0, 1, 1),
            new RouterAgentUsageTotals(1, 1, 0, 1, 1),
            new RouterAgentUsageTotals(1, 1, 0, 1, 1),
            9.5, 0.5, 9.0, 9.5, 10.0);
        var vm = CreateVm(Wallet(), usage);

        Assert.Equal("$1.23", vm.CloudSpendText);
        Assert.Equal("$0.00", vm.WindowSpendText);
        Assert.Equal("$0.00", vm.InFlightText);
        Assert.Equal("$0.00", vm.AdjustmentText);
        Assert.Equal("—", vm.ResetBaselineText);
        Assert.Equal("$8.77", vm.RemainingText);
        Assert.Equal("$ 9.50", vm.LifetimeSpendText); // ActualCloudCost (the budget-basis figure)

        // No usage row → the lifetime figure stays absent.
        Assert.Null(CreateVm().LifetimeSpendText);
    }

    // ------------------------------------------------------------------
    //  Save policy (FULL-replace PUT) + validation matrix
    // ------------------------------------------------------------------

    [Fact]
    public async Task SavePolicy_SendsFullReplace_BlkBlankCapsDisableAndSuccessEchoes()
    {
        _client.WalletMutationResult = new RouterWalletMutationResponse
        {
            Success = true,
            Message = "policy updated",
            Wallet = Wallet(policy: Policy(global: 5.0), cloudSpend: 2.0, remaining: 3.0),
        };
        var vm = CreateVm(Wallet(policy: Policy(global: 10.0, window: 2.0, days: 7)));

        // Blank the window cap → the PUT disables it (full replace), keeping the global.
        vm.WindowLimitText = string.Empty;
        vm.WindowDaysText = string.Empty;
        await vm.SavePolicyCommand.ExecuteAsync(null);

        var call = Assert.Single(_client.SetWalletPolicyCalls);
        Assert.Equal("agent-a", call.AgentId);
        Assert.Equal(10.0, call.Request.GlobalLimitUsd);
        Assert.Null(call.Request.WindowLimitUsd);
        Assert.Null(call.Request.WindowDays);
        Assert.Equal("warn", call.Request.Enforcement);

        // Success echo + status + parent hook (decision D7).
        Assert.Equal("policy updated", vm.StatusMessage);
        Assert.Equal(2.0, vm.Wallet.CloudSpendUsd);
        Assert.Equal(1, _mutatedCount);
        Assert.Null(vm.ErrorMessage);
    }

    [Theory]
    [InlineData("abc", null, null, "global")]
    [InlineData("-1", null, null, "global")]
    [InlineData(null, "xyz", null, "window")]
    [InlineData(null, "-0.5", null, "window")]
    [InlineData(null, "2", "0", "days")]
    [InlineData(null, "2", "abc", "days")]
    public async Task SavePolicy_InvalidFields_SurfaceValidationErrors_NoClientCall(
        string? global, string? window, string? days, string expectedField)
    {
        var vm = CreateVm();
        vm.GlobalLimitText = global ?? string.Empty;
        vm.WindowLimitText = window ?? string.Empty;
        vm.WindowDaysText = days ?? string.Empty;

        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.Empty(_client.SetWalletPolicyCalls);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains(expectedField, vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SavePolicy_WindowLimitWithoutWindowDays_IsRefused_DialogLevelGuard()
    {
        var vm = CreateVm();
        vm.WindowLimitText = "5";
        vm.WindowDaysText = string.Empty;

        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.Empty(_client.SetWalletPolicyCalls);
        Assert.Contains("window length", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    //  Adjust actions (top-up / set-adjustment / reset)
    // ------------------------------------------------------------------

    [Fact]
    public async Task TopUp_AndSetAdjustment_SendExactlyOneFieldEach_NegativeTopUpIsLegal()
    {
        var vm = CreateVm();

        vm.AddUsdText = "-2.5";
        await vm.TopUpCommand.ExecuteAsync(null);
        var topUp = Assert.Single(_client.AdjustWalletCalls);
        Assert.Equal(-2.5, topUp.Request.AddUsd);
        Assert.Null(topUp.Request.SetAdjustmentUsd);
        Assert.Null(topUp.Request.ResetGlobal);

        vm.AddUsdText = string.Empty;
        vm.SetAdjustmentText = "4";
        await vm.SetAdjustmentCommand.ExecuteAsync(null);
        Assert.Equal(2, _client.AdjustWalletCalls.Count);
        var set = _client.AdjustWalletCalls[1];
        Assert.Null(set.Request.AddUsd);
        Assert.Equal(4.0, set.Request.SetAdjustmentUsd);
        Assert.Null(set.Request.ResetGlobal);
    }

    [Fact]
    public async Task TopUp_AndSetAdjustment_BothFilled_AreMutuallyExclusive_NoClientCall()
    {
        var vm = CreateVm();
        vm.AddUsdText = "1";
        vm.SetAdjustmentText = "2";

        await vm.TopUpCommand.ExecuteAsync(null);
        await vm.SetAdjustmentCommand.ExecuteAsync(null);

        Assert.Empty(_client.AdjustWalletCalls);
        Assert.Contains("mutually exclusive", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("topup")]
    [InlineData("adjust")]
    public async Task Adjust_BlankAmount_IsRejected(string which)
    {
        var vm = CreateVm();

        if (which == "topup")
        {
            await vm.TopUpCommand.ExecuteAsync(null);
        }
        else
        {
            await vm.SetAdjustmentCommand.ExecuteAsync(null);
        }

        Assert.Empty(_client.AdjustWalletCalls);
        Assert.NotNull(vm.ErrorMessage);
    }

    [Fact]
    public async Task ResetGlobal_SendsResetGlobalTrue_WithoutAnyConfirmation()
    {
        var vm = CreateVm();

        await vm.ResetGlobalCommand.ExecuteAsync(null);

        var call = Assert.Single(_client.AdjustWalletCalls);
        Assert.True(call.Request.ResetGlobal);
        Assert.Null(call.Request.AddUsd);
        Assert.Null(call.Request.SetAdjustmentUsd);
        Assert.Empty(_confirmations); // the spec gates ONLY the delete
    }

    // ------------------------------------------------------------------
    //  Delete (confirmation-gated)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Delete_Confirmed_CallsDeleteOnce_WithTheCleanSlateMessage()
    {
        var vm = CreateVm();

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(["agent-a"], _client.DeleteWalletCalls);
        var confirmation = Assert.Single(_confirmations);
        Assert.Equal("Delete Agent Wallet", confirmation.Title);
        Assert.Contains("config/config.json", confirmation.Message, StringComparison.Ordinal);
        Assert.Contains("state/wallets.json", confirmation.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be undone", confirmation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_Cancelled_NoClientCall_AndCancelledStatus()
    {
        _confirmResult = false;
        var vm = CreateVm();

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.Empty(_client.DeleteWalletCalls);
        Assert.Equal("Delete cancelled.", vm.StatusMessage);
        Assert.Equal(0, _mutatedCount);
    }

    // ------------------------------------------------------------------
    //  Busy guard + error surfacing
    // ------------------------------------------------------------------

    [Fact]
    public async Task OverlappingExecution_IsSkippedByTheBusyGuard()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.WalletMutationGate = gate;
        var vm = CreateVm();

        var first = vm.SavePolicyCommand.ExecuteAsync(null);
        // Let the first action reach the (blocked) client call.
        await Task.Delay(50);
        Assert.True(vm.IsBusy);

        // The overlapping execution is skipped (never reaches the client).
        await vm.SavePolicyCommand.ExecuteAsync(null);

        gate.TrySetResult();
        await first;

        Assert.Single(_client.SetWalletPolicyCalls);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ApiFailure_SurfacesTheRouterError_AndClearsIsBusy()
    {
        _client.WalletMutationException = new OllamaRouterApiException(HttpStatusCode.BadRequest, "limit must be >= 0");
        var vm = CreateVm();

        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.Contains("400", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("limit must be >= 0", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.False(vm.IsBusy);
        Assert.Equal(0, _mutatedCount);
    }

    // ------------------------------------------------------------------
    //  Pure helpers
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(0.0, "$0.00")]
    [InlineData(1.2346, "$1.23")]
    [InlineData(0.005, "$0.0050")]
    [InlineData(-2.5, "$-2.50")]
    public void FormatUsd_FollowsTheWalletDomainConvention(double value, string expected) =>
        Assert.Equal(expected, EditAgentWalletDialogViewModel.FormatUsd(value));

    [Fact]
    public void TryParseAmount_BlankIsNull_NonBlankParsesInvariant_RejectsNonFinite()
    {
        Assert.True(EditAgentWalletDialogViewModel.TryParseAmount(null, out var nullValue, out _) && nullValue is null);
        Assert.True(EditAgentWalletDialogViewModel.TryParseAmount("  ", out var blankValue, out _) && blankValue is null);
        Assert.True(EditAgentWalletDialogViewModel.TryParseAmount("2.5", out var parsed, out var positive) && parsed == 2.5 && positive);
        Assert.True(EditAgentWalletDialogViewModel.TryParseAmount("-1", out var negative, out var negativeOk) && negative == -1 && !negativeOk);
        Assert.False(EditAgentWalletDialogViewModel.TryParseAmount("abc", out _, out _));
        Assert.False(EditAgentWalletDialogViewModel.TryParseAmount("NaN", out _, out _));
        Assert.False(EditAgentWalletDialogViewModel.TryParseAmount("Infinity", out _, out _));
    }
}
