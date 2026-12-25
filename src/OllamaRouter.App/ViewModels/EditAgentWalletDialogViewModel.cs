using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.App.ViewModels;

/// <summary>
/// The Wallet management dialog view model of the Agents &amp; Sessions tab (task #204):
/// the full #200 management action set for ONE agent's Virtual Wallet — policy limits +
/// enforcement (FULL-replace PUT), credit top-up / absolute adjustment (mutually exclusive),
/// the global baseline reset (NOT confirmation-gated; the visible warning lives in the view)
/// and the clean-slate DELETE gated by an INJECTED confirmation delegate
/// (<c>confirmAsync(message, title)</c> — production passes a <c>Confirm.ShowAsync</c>
/// closure; tests pass a deterministic stub, so the gate is unit-testable headlessly).
/// <para>
/// The dialog STAYS OPEN across actions (decision D7): every successful mutation sets
/// <see cref="StatusMessage"/>, echoes the mutation response's <c>wallet</c> into
/// <see cref="Wallet"/> (when non-null) and fires the parent <c>onMutated</c> hook (the tab
/// refreshes its wallet section). The API-executing shape follows the
/// <see cref="UninstallDialogViewModel"/> precedent (<c>Func&lt;IOllamaRouterApiClient&gt;</c>
/// accessor + busy guard + <see cref="ErrorMessage"/>); every command is guarded against
/// overlapping execution.
/// </para>
/// </summary>
public sealed partial class EditAgentWalletDialogViewModel : ObservableObject
{
    private readonly Func<IOllamaRouterApiClient> _clientAccessor;
    private readonly Func<string, string, Task<bool>> _confirmAsync;
    private readonly Action? _onMutated;
    private readonly RouterAgentUsageItem? _usageRow;
    private readonly string? _usageCurrency;

    public EditAgentWalletDialogViewModel(
        RouterWalletItem wallet,
        RouterAgentUsageItem? usageRow,
        Func<IOllamaRouterApiClient> clientAccessor,
        Func<string, string, Task<bool>> confirmAsync,
        Action? onMutated = null,
        string? usageCurrency = null)
    {
        Wallet = wallet ?? throw new ArgumentNullException(nameof(wallet));
        _usageRow = usageRow;
        _usageCurrency = usageCurrency;
        _clientAccessor = clientAccessor ?? throw new ArgumentNullException(nameof(clientAccessor));
        _confirmAsync = confirmAsync ?? throw new ArgumentNullException(nameof(confirmAsync));
        _onMutated = onMutated;

        var policy = wallet.Policy;
        _globalLimitText = FormatCap(policy?.GlobalLimitUsd);
        _windowLimitText = FormatCap(policy?.WindowLimitUsd);
        _windowDaysText = policy?.WindowDays?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        _selectedEnforcement = policy?.Enforcement switch
        {
            "block-cloud" or "strict-block" => policy.Enforcement,
            _ => "warn",
        };

        InitializeCommands();
    }

    /// <summary>The wallet rows of the dialog (replaced by each mutation's echo when the
    /// server returns one).</summary>
    [ObservableProperty]
    private RouterWalletItem _wallet;

    /// <summary>The agent whose wallet is managed (stable identity; never changes).</summary>
    public string AgentId => Wallet.AgentId;

    /// <summary>The enforcement wire values offered by the policy editor.</summary>
    public IReadOnlyList<string> EnforcementOptions { get; } = ["warn", "block-cloud", "strict-block"];

    [ObservableProperty]
    private string _selectedEnforcement;

    // -- Policy editor fields (blank = cap disabled, the #200 full-replace PUT semantics) --

    [ObservableProperty]
    private string _globalLimitText;

    [ObservableProperty]
    private string _windowLimitText;

    [ObservableProperty]
    private string _windowDaysText;

    // -- Adjustment fields (top-up and set-adjustment are MUTUALLY EXCLUSIVE, mirroring the
    // server's mutual exclusion) --

    [ObservableProperty]
    private string _addUsdText = string.Empty;

    [ObservableProperty]
    private string _setAdjustmentText = string.Empty;

    /// <summary>The inline error text (null while healthy; cleared by every successful action
    /// and by a cancelled delete).</summary>
    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>The post-action status text (e.g. the server's mutation message, or
    /// "Delete cancelled").</summary>
    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>Whether any action is in flight (the busy guard; bound to disable the action
    /// buttons in the view).</summary>
    [ObservableProperty]
    private bool _isBusy;

    // ------------------------------------------------------------------
    //  Read-only info section (wallet domain state; USD-fixed literals)
    // ------------------------------------------------------------------

    /// <summary>The wallet status display text (uppercase wire string, e.g. "OK").</summary>
    public string StatusText => Wallet.Status.ToUpperInvariant();

    /// <summary>The lifetime paid-cloud spend (budget basis) formatted.</summary>
    public string CloudSpendText => FormatUsd(Wallet.CloudSpendUsd);

    /// <summary>The window spend (the configured window cap's basis) formatted.</summary>
    public string WindowSpendText => FormatUsd(Wallet.WindowSpendUsd);

    /// <summary>The in-flight reservation sum formatted.</summary>
    public string InFlightText => FormatUsd(Wallet.InFlightUsd);

    /// <summary>The durable credit adjustment formatted (negative = operator debit).</summary>
    public string AdjustmentText => FormatUsd(Wallet.CreditAdjustmentUsd);

    /// <summary>The durable global reset baseline date, or "—" when unset.</summary>
    public string ResetBaselineText =>
        Wallet.GlobalResetDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";

    /// <summary>The governing remaining budget ("Unlimited" when no caps are configured).</summary>
    public string RemainingText => Wallet.RemainingUsd is { } remaining
        ? FormatUsd(remaining)
        : "Unlimited";

    /// <summary>The lifetime actual cloud spend from the agent-usage row (keeps the info
    /// section honest for UNLIMITED agents, whose wallet spend is 0 by design); null when no
    /// usage row was supplied or no pricing source is usable.</summary>
    public string? LifetimeSpendText => _usageRow?.ActualCloudCost is { } cost
        ? AgentSessionsViewModel.FormatCost(cost, _usageCurrency)
        : null;

    partial void OnWalletChanged(RouterWalletItem value)
    {
        // The read-only info section reads Wallet.* — re-raise so the view refreshes.
        OnPropertyChanged(string.Empty);
    }

    partial void OnIsBusyChanged(bool value)
    {
        AppUiThread.InvokeOrPost(() =>
        {
            SavePolicyCommand?.NotifyCanExecuteChanged();
            TopUpCommand?.NotifyCanExecuteChanged();
            SetAdjustmentCommand?.NotifyCanExecuteChanged();
            ResetGlobalCommand?.NotifyCanExecuteChanged();
            DeleteCommand?.NotifyCanExecuteChanged();
        });
    }

    // ------------------------------------------------------------------
    //  Actions (each guarded by the busy flag; validation mirrors the server 400 rules)
    // ------------------------------------------------------------------

    /// <summary>SAVES the policy via the FULL-replace PUT (blank cap text → null cap;
    /// enforcement from the combo). Dialog-level rule ON TOP of the server's: a non-blank
    /// window limit REQUIRES window days ≥ 1 (prevents submitting a silently-inactive
    /// window cap).</summary>
    public IAsyncRelayCommand SavePolicyCommand { get; private set; } = null!;

    /// <summary>TOPS UP the durable credit via the delta adjust (<c>addUsd</c>; a negative
    /// amount is a legal operator debit).</summary>
    public IAsyncRelayCommand TopUpCommand { get; private set; } = null!;

    /// <summary>SETS the cumulative credit adjustment absolutely (<c>setAdjustmentUsd</c>);
    /// mutually exclusive with the top-up field.</summary>
    public IAsyncRelayCommand SetAdjustmentCommand { get; private set; } = null!;

    /// <summary>RESETS the global measurement baseline to today (<c>resetGlobal: true</c>;
    /// NOT confirmation-gated — the visible warning lives in the view).</summary>
    public IAsyncRelayCommand ResetGlobalCommand { get; private set; } = null!;

    /// <summary>DELETES the wallet clean-slate (policy from <c>config/config.json</c> AND the
    /// durable adjustment/reset state from <c>state/wallets.json</c>) — gated by the injected
    /// confirmation delegate FIRST (a "false" answer is a no-op + "Delete cancelled").</summary>
    public IAsyncRelayCommand DeleteCommand { get; private set; } = null!;

    /// <summary>Wires the five action commands (constructor tail; the busy guard is the
    /// shared CanExecute predicate).</summary>
    private void InitializeCommands()
    {
        SavePolicyCommand = new AsyncRelayCommand(SavePolicyAsync, () => !IsBusy);
        TopUpCommand = new AsyncRelayCommand(TopUpAsync, () => !IsBusy);
        SetAdjustmentCommand = new AsyncRelayCommand(SetAdjustmentAsync, () => !IsBusy);
        ResetGlobalCommand = new AsyncRelayCommand(ResetGlobalAsync, () => !IsBusy);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => !IsBusy);
    }

    // ------------------------------------------------------------------
    //  Pure helpers (unit-testable)
    // ------------------------------------------------------------------

    /// <summary>Maps the period-less cap figure to its editor text (blank = disabled).</summary>
    internal static string FormatCap(double? value) =>
        value?.ToString("0.####", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>Formats a USD figure with the literal "$" domain prefix (the wallet figures
    /// are USD-fixed; 4-decimal detail below 0.01, matching the CLI/Monitor convention).</summary>
    internal static string FormatUsd(double value) =>
        "$" + (value == 0.0 || Math.Abs(value) >= 0.01
            ? value.ToString("0.00", CultureInfo.InvariantCulture)
            : value.ToString("0.0000", CultureInfo.InvariantCulture));

    /// <summary>Parses a cap/amount text field: blank → null; otherwise the invariant
    /// finite double. Returns false when the text is non-blank but not a finite number.</summary>
    internal static bool TryParseAmount(string? text, out double? value, out bool positiveOrZero)
    {
        value = null;
        positiveOrZero = true;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
            !double.IsFinite(parsed))
        {
            return false;
        }

        value = parsed;
        positiveOrZero = parsed >= 0;
        return true;
    }

    // ------------------------------------------------------------------
    //  Command bodies (busy-guarded; each failure surfaces in ErrorMessage,
    //  each success in StatusMessage + the response echo + the parent hook)
    // ------------------------------------------------------------------

    private async Task SavePolicyAsync()
    {
        if (!TryParseAmount(GlobalLimitText, out var globalLimit, out var globalOk) || !globalOk)
        {
            ErrorMessage = "The global limit must be a finite number greater than or equal to 0.";
            return;
        }

        if (!TryParseAmount(WindowLimitText, out var windowLimit, out var windowOk) || !windowOk)
        {
            ErrorMessage = "The window limit must be a finite number greater than or equal to 0.";
            return;
        }

        int? windowDays = null;
        if (!string.IsNullOrWhiteSpace(WindowDaysText))
        {
            if (!int.TryParse(WindowDaysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDays) || parsedDays < 1)
            {
                ErrorMessage = "The window days must be a whole number greater than or equal to 1.";
                return;
            }

            windowDays = parsedDays;
        }

        // Dialog-level UX guard (stricter than the server): a window limit without a window
        // length would be silently INACTIVE — refuse the submit.
        if (windowLimit is not null && windowDays is null)
        {
            ErrorMessage = "A window limit requires a window length of at least 1 day.";
            return;
        }

        await ExecuteAsync(async () =>
        {
            var response = await _clientAccessor().SetWalletPolicyAsync(
                AgentId,
                new SetWalletPolicyRequest
                {
                    GlobalLimitUsd = globalLimit,
                    WindowLimitUsd = windowLimit,
                    WindowDays = windowDays,
                    Enforcement = SelectedEnforcement,
                });
            ApplyMutation("Policy saved.", response);
        });
    }

    private async Task TopUpAsync()
    {
        if (!string.IsNullOrWhiteSpace(AddUsdText) && !string.IsNullOrWhiteSpace(SetAdjustmentText))
        {
            ErrorMessage = "The top-up and the absolute adjustment are mutually exclusive — fill in only one of them.";
            return;
        }

        if (string.IsNullOrWhiteSpace(AddUsdText))
        {
            ErrorMessage = "Enter a top-up amount (a negative amount is a debit).";
            return;
        }

        if (!TryParseAmount(AddUsdText, out var addUsd, out _) || addUsd is null)
        {
            ErrorMessage = "The top-up amount must be a finite number.";
            return;
        }

        await ExecuteAsync(async () =>
        {
            var response = await _clientAccessor().AdjustWalletAsync(
                AgentId, new AdjustWalletRequest { AddUsd = addUsd });
            ApplyMutation("Credit adjusted.", response);
            AddUsdText = string.Empty;
        });
    }

    private async Task SetAdjustmentAsync()
    {
        if (!string.IsNullOrWhiteSpace(AddUsdText) && !string.IsNullOrWhiteSpace(SetAdjustmentText))
        {
            ErrorMessage = "The top-up and the absolute adjustment are mutually exclusive — fill in only one of them.";
            return;
        }

        if (string.IsNullOrWhiteSpace(SetAdjustmentText))
        {
            ErrorMessage = "Enter the absolute credit adjustment (a negative value is a debit).";
            return;
        }

        if (!TryParseAmount(SetAdjustmentText, out var setAdjustment, out _) || setAdjustment is null)
        {
            ErrorMessage = "The credit adjustment must be a finite number.";
            return;
        }

        await ExecuteAsync(async () =>
        {
            var response = await _clientAccessor().AdjustWalletAsync(
                AgentId, new AdjustWalletRequest { SetAdjustmentUsd = setAdjustment });
            ApplyMutation("Credit adjustment set.", response);
            SetAdjustmentText = string.Empty;
        });
    }

    private async Task ResetGlobalAsync()
    {
        await ExecuteAsync(async () =>
        {
            var response = await _clientAccessor().AdjustWalletAsync(
                AgentId, new AdjustWalletRequest { ResetGlobal = true });
            ApplyMutation("Global measurement baseline reset to today.", response);
        });
    }

    private async Task DeleteAsync()
    {
        // The confirmation gate FIRST (the message states the clean-slate consequence):
        // "false" = no client call at all (decision D7/D8).
        var confirmed = await _confirmAsync(
            $"Delete the wallet of \"{AgentId}\"?\n\n"
            + "This removes the agent's policy from config/config.json AND clears its durable "
            + "credit adjustment and reset baseline from state/wallets.json (clean slate).\n\n"
            + "This cannot be undone.",
            "Delete Agent Wallet");

        if (!confirmed)
        {
            ErrorMessage = null;
            StatusMessage = "Delete cancelled.";
            return;
        }

        await ExecuteAsync(async () =>
        {
            var response = await _clientAccessor().DeleteWalletPolicyAsync(AgentId);
            ApplyMutation("Wallet deleted (clean slate).", response);
            GlobalLimitText = string.Empty;
            WindowLimitText = string.Empty;
            WindowDaysText = string.Empty;
            SelectedEnforcement = "warn";
        });
    }

    // The busy-guarded action wrapper: overlapping execution is skipped (the CanExecute
    // predicate covers the button path; this guard also covers programmatic ExecuteAsync).
    private async Task ExecuteAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            await action();
        }
        catch (OllamaRouterApiException ex)
        {
            ErrorMessage = $"Router error {(int)ex.Status} {ex.Status}: {ex.Error ?? "(no error body)"}";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Applies a successful mutation: status message + the response's wallet echo (when
    // non-null) + the parent refresh hook (decision D7).
    private void ApplyMutation(string fallbackMessage, RouterWalletMutationResponse response)
    {
        StatusMessage = string.IsNullOrWhiteSpace(response.Message) ? fallbackMessage : response.Message;
        if (response.Wallet is { } wallet)
        {
            Wallet = wallet;
        }

        _onMutated?.Invoke();
    }
}
