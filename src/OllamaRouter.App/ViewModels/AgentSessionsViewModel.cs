using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.Sessions;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.App.ViewModels;

/// <summary>
/// The spend-period selector of the Agents &amp; Sessions wallet card (task #204, decision
/// D5): each option maps to the agent-usage <c>days</c> window parameter — <c>Today</c> →
/// 1, <c>7d</c> → 7, <c>30d</c> → 30 and <c>All</c> → no <c>days</c> (lifetime; the server
/// then returns the byte-identical lifetime figures).
/// </summary>
public enum AgentWalletPeriod
{
    Today,
    Last7Days,
    Last30Days,
    All,
}

/// <summary>
/// One period-selector entry of the wallet card (the ComboBox item; the label is what the
/// view renders and <see cref="Days"/> is the wire <c>days</c> argument).
/// </summary>
public sealed record AgentWalletPeriodOption(AgentWalletPeriod Period, string Label)
{
    /// <summary>The wire <c>days</c> window value (null = lifetime / no window).</summary>
    public int? Days => Period switch
    {
        AgentWalletPeriod.Today => 1,
        AgentWalletPeriod.Last7Days => 7,
        AgentWalletPeriod.Last30Days => 30,
        _ => null,
    };
}

/// <summary>
/// One row of the Agents &amp; Sessions "Agent Wallets &amp; Spending" card (task #204):
/// a <c>GET /api/router/wallets</c> wallet item joined (by agent id, case-insensitive) with
/// the agent-usage item of the SELECTED period (<c>GET /api/router/monitor/agents?days=N</c>).
/// Wallet figures use the literal "$" domain (USD-fixed); the period-scoped spend,
/// electricity cost, and savings columns use the usage response's currency; the token
/// columns (<c>IN</c> / <c>CACHED</c> / <c>OUT</c>) use <see cref="Period"/> to read from
/// <c>Usage.Window</c> (with fallback for older routers). Usage-missing rows
/// (durable-state/policy-only agents) render "-" when usage or pricing is absent.
/// </summary>
public sealed record AgentWalletRow(
    string AgentId,
    RouterWalletItem Wallet,
    RouterAgentUsageItem? Usage,
    string? UsageCurrency,
    AgentWalletPeriod Period = AgentWalletPeriod.All)
{
    private RouterAgentUsageTotals? PeriodTotals => Usage is null
        ? null
        : Period switch
        {
            AgentWalletPeriod.Today => Usage.Window ?? Usage.Today,
            AgentWalletPeriod.Last7Days => Usage.Window ?? Usage.Last7Days,
            AgentWalletPeriod.Last30Days => Usage.Window,
            _ => Usage.Total,
        };

    /// <summary>The wire status string (ok / warn / blocked / unlimited) → badge brush via
    /// <c>WalletStatusToBrushConverter</c>.</summary>
    public string Status => Wallet.Status;

    /// <summary>The wallet limit text ("$X global · $Y/Dd"; "No caps" for a policy without
    /// caps; "Unlimited" for an agent without a policy).</summary>
    public string FormattedLimit
    {
        get
        {
            if (Wallet.Policy is not { } policy)
            {
                return "Unlimited";
            }

            var parts = new List<string>(2);
            if (policy.GlobalLimitUsd is { } g)
            {
                parts.Add($"global {EditAgentWalletDialogViewModel.FormatUsd(g)}");
            }

            if (policy.WindowLimitUsd is { } w)
            {
                var days = policy.WindowDays?.ToString(CultureInfo.InvariantCulture) ?? "-";
                parts.Add($"window {EditAgentWalletDialogViewModel.FormatUsd(w)}/{days}d");
            }

            return parts.Count > 0 ? string.Join(" · ", parts) : "No caps";
        }
    }

    /// <summary>The governing remaining budget ("Unlimited" when null = no caps).</summary>
    public string FormattedRemaining => Wallet.RemainingUsd is { } remaining
        ? EditAgentWalletDialogViewModel.FormatUsd(remaining)
        : "Unlimited";

    /// <summary>Prompt tokens (cached-inclusive) in the selected period.</summary>
    public int? InputTokens => PeriodTotals?.InputTokens;

    /// <summary>Cached prompt tokens in the selected period.</summary>
    public int? CachedInputTokens => PeriodTotals?.CachedInputTokens;

    /// <summary>Response tokens in the selected period.</summary>
    public int? OutputTokens => PeriodTotals?.OutputTokens;

    /// <summary>The selected-period actual cloud spend (usage response currency; "-" when
    /// no usage row / no pricing source).</summary>
    public string FormattedSpend =>
        AgentSessionsViewModel.FormatCost(Usage?.ActualCloudCost, UsageCurrency);

    /// <summary>The selected-period estimated local electricity cost (usage response currency;
    /// "-" when no usage row / no pricing source).</summary>
    public string FormattedElectricity =>
        AgentSessionsViewModel.FormatCost(Usage?.ElectricityCost, UsageCurrency);

    /// <summary>The selected-period estimated savings vs all-cloud baseline (usage response
    /// currency; "-" when no usage row / no pricing source).</summary>
    public string FormattedSavings =>
        AgentSessionsViewModel.FormatCost(Usage?.Savings, UsageCurrency);
}

/// <summary>
/// One per-(Target, Model) drill-down row of the selected wallet card row (task #204): the
/// nested <c>perTarget[].models[]</c> entries of the period-windowed agent detail (the
/// per-model <c>cloudValue</c> spend in the usage response's currency).
/// </summary>
public sealed record AgentWalletModelSpendRow(
    string Target,
    string Model,
    double? CloudValue,
    int Requests,
    string? Currency)
{
    /// <summary>The per-model spend formatted ("-" when no pricing source is usable).</summary>
    public string FormattedSpend => CloudValue is { } value
        ? AgentSessionsViewModel.FormatCost(value, Currency)
        : "-";
}

/// <summary>
/// One agent session row of the Agents &amp; Sessions tab (task #124, wire:
/// <see cref="RouterSessionUsageItem"/>). The agent identifier is the client-provided
/// <c>X-OllamaRouter-Session-Id</c> (or <c>X-OllamaRouter-Agent-Id</c>) request header; the
/// token counters are RAW and input is CACHED INCLUSIVE (cached reported separately as a
/// subset). The cost figures are the SERVER's read-time computation from the live
/// <c>Pricing</c> config (single source of truth — the VM only formats, never recomputes).
/// </summary>
public sealed record AgentSessionRow(
    string AgentId,
    int Requests,
    int InputTokens,
    int CachedInputTokens,
    int OutputTokens,
    double ElapsedMs,
    DateTimeOffset LastSeenAt,
    string? Currency,
    double? CloudValue,
    double? ElectricityCost,
    double? Savings,
    double? ActualCloudCost,
    double? Cost)
{
    /// <summary>The session's total tokens (prompt incl. cached + response).</summary>
    public long TotalTokens => (long)InputTokens + OutputTokens;

    /// <summary>The session's total actual spend formatted (e.g. "$ 1.23"; "-" when absent).</summary>
    public string FormattedCost => AgentSessionsViewModel.FormatCost(Cost, Currency);

    /// <summary>The all-cloud token value formatted (e.g. "$ 8.40"; "-" when absent).</summary>
    public string FormattedCloudValue => AgentSessionsViewModel.FormatCost(CloudValue, Currency);

    /// <summary>The session's savings formatted (e.g. "$ 8.00"; "-" when absent).</summary>
    public string FormattedSavings => AgentSessionsViewModel.FormatCost(Savings, Currency);
}

/// <summary>
/// The fleet-wide aggregate over the listed session rows of the Agents &amp; Sessions tab
/// (task #124): sums of the wire counters; the cost totals are sums of the non-null
/// SERVER-computed cost figures (null when no row carries one).
/// </summary>
public sealed record AgentSessionsSummary(
    int Sessions,
    int Requests,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    double ElapsedMs,
    string? Currency,
    double? TotalCost,
    double? TotalCloudValue)
{
    /// <summary>Total tokens across all sessions (prompt incl. cached + response).</summary>
    public long TotalTokens => InputTokens + OutputTokens;

    /// <summary>The total actual spend formatted (e.g. "$ 1.23"; "-" when absent).</summary>
    public string FormattedTotalCost => AgentSessionsViewModel.FormatCost(TotalCost, Currency);

    /// <summary>The total all-cloud token value formatted (e.g. "$ 8.40"; "-" when absent).</summary>
    public string FormattedTotalCloudValue =>
        AgentSessionsViewModel.FormatCost(TotalCloudValue, Currency);

    /// <summary>The total tokens in human-readable form (e.g. "2.25M").</summary>
    public string FormattedTotalTokens => Views.HumanReadableFormatters.FormatTokens(TotalTokens);

    /// <summary>The cumulative GPU time in human-readable form (e.g. "1.2 min").</summary>
    public string FormattedElapsed => Views.HumanReadableFormatters.FormatDurationMs(ElapsedMs);
}

/// <summary>
/// One per-target row of the session-detail breakdown of the Agents &amp; Sessions tab
/// (task #124, wire: <see cref="RouterSessionUsageTargetItem"/> — fleet order, Cloud last).
/// </summary>
public sealed record AgentSessionTargetRow(
    string Target,
    int Requests,
    int InputTokens,
    int CachedInputTokens,
    int OutputTokens,
    double ElapsedMs,
    string? Currency,
    double? CloudValue,
    double? ElectricityCost,
    double? Savings)
{
    /// <summary>The target's all-cloud token value formatted ("-" when absent).</summary>
    public string FormattedCloudValue => AgentSessionsViewModel.FormatCost(CloudValue, Currency);

    /// <summary>The target's electricity cost formatted ("-" when absent).</summary>
    public string FormattedElectricity => AgentSessionsViewModel.FormatCost(ElectricityCost, Currency);

    /// <summary>The target's savings formatted ("-" when absent).</summary>
    public string FormattedSavings => AgentSessionsViewModel.FormatCost(Savings, Currency);
}

/// <summary>
/// The Agents &amp; Sessions tab view model (task #124): the per-agent session list (agent /
/// session id, requests, prompt incl. cached, cached, response tokens, cumulative GPU time,
/// last seen, estimated token cost, total actual cost) sourced from
/// <c>GET /api/router/monitor/sessions</c> (5 s poll), the fleet-wide summary aggregate, and —
/// on row selection — the per-target breakdown of
/// <c>GET /api/router/monitor/sessions/{id}</c>. Cost figures are displayed VERBATIM as the
/// server computed them at read time from the live <c>Pricing</c> config (the VM never
/// re-implements the token-cost math). Empty state, the inherited error banner and last-good
/// data semantics come from <see cref="RouterTabViewModel"/>.
/// </summary>
public sealed partial class AgentSessionsViewModel : RouterTabViewModel
{
    /// <summary>The Agents &amp; Sessions tab polling interval (sessions are slow-changing
    /// aggregates; 5 s, matching the Fleet &amp; Cartography tabs).</summary>
    internal static readonly TimeSpan SessionsInterval = TimeSpan.FromSeconds(5);

    public AgentSessionsViewModel(
        Func<IOllamaRouterApiClient> clientAccessor,
        Func<TimeSpan, CancellationToken, Task>? pollDelay = null)
        : base(clientAccessor, pollDelay)
    {
    }

    /// <inheritdoc />
    protected override TimeSpan PollInterval => SessionsInterval;

    /// <summary>The session rows in wire order (most-recently-active first).</summary>
    public ObservableCollection<AgentSessionRow> Sessions { get; } = [];

    /// <summary>Whether any session is recorded (false ⇒ the empty state is shown).</summary>
    [ObservableProperty]
    private bool _hasSessions;

    /// <summary>The fleet-wide aggregate over the listed rows (null before the first load).</summary>
    [ObservableProperty]
    private AgentSessionsSummary? _summary;

    /// <summary>The selected session row (drives the per-target detail panel; cleared when
    /// the session is evicted from the store).</summary>
    [ObservableProperty]
    private AgentSessionRow? _selectedRow;

    /// <summary>The per-target breakdown of the selected session (fleet order, Cloud last).</summary>
    public ObservableCollection<AgentSessionTargetRow> SelectedTargetRows { get; } = [];

    /// <summary>The inline error of the selected session's detail fetch (list refreshes are
    /// unaffected; null while healthy or nothing is selected).</summary>
    [ObservableProperty]
    private string? _selectedDetailError;

    // ------------------------------------------------------------------
    //  Task #204: the "Agent Wallets & Spending" section (agent-keyed; the session table
    //  below stays untouched — session-id and agent-id are different identity dimensions)
    // ------------------------------------------------------------------

    /// <summary>The period-selector entries (Today / 7d / 30d / All; <c>Days</c> maps to the
    /// agent-usage <c>days</c> parameter per decision D5).</summary>
    public IReadOnlyList<AgentWalletPeriodOption> WalletPeriodOptions { get; } =
    [
        new(AgentWalletPeriod.Today, "Today"),
        new(AgentWalletPeriod.Last7Days, "Last 7 days"),
        new(AgentWalletPeriod.Last30Days, "Last 30 days"),
        new(AgentWalletPeriod.All, "All"),
    ];

    /// <summary>The selected spend period (default: the last 7 days; changing it refetches
    /// the wallet section IMMEDIATELY — not deferred to the next poll tick).</summary>
    [ObservableProperty]
    private AgentWalletPeriodOption _selectedWalletPeriod = new(AgentWalletPeriod.Last7Days, "Last 7 days");

    /// <summary>The wallet rows in wire order (sorted by agent id — the wallet list's order;
    /// UNLIMITED agents included, decision D4: the card is the management surface).</summary>
    public ObservableCollection<AgentWalletRow> WalletRows { get; } = [];

    /// <summary>Whether any wallet row is listed (false ⇒ the section's empty note shows).</summary>
    [ObservableProperty]
    private bool _hasWalletRows;

    /// <summary>The selected wallet row (drives the per-(Target, Model) drill-down panel).</summary>
    [ObservableProperty]
    private AgentWalletRow? _selectedWalletRow;

    /// <summary>The per-(Target, Model) spend rows of the selected wallet row within the
    /// selected period.</summary>
    public ObservableCollection<AgentWalletModelSpendRow> SelectedWalletModelRows { get; } = [];

    /// <summary>The inline error of the wallet SECTION fetch (last-good rows are preserved;
    /// the base-class banner is untouched — decision D8).</summary>
    [ObservableProperty]
    private string? _walletSectionError;

    /// <summary>The inline error of the wallet DRILL-DOWN fetch.</summary>
    [ObservableProperty]
    private string? _walletDetailError;

    /// <summary>The inline informational note of the drill-down ("No usage recorded for this
    /// agent." on the period-window 404 — a policy-only agent).</summary>
    [ObservableProperty]
    private string? _walletDetailNote;

    private int _walletGeneration;

    /// <summary>
    /// Formats a SERVER-computed cost figure for display: <c>"{currency} {value:F2}"</c>
    /// (invariant culture; a missing currency symbol falls back to "$" like the Monitor tab);
    /// a null (absent) value renders as <c>"-"</c> — never <c>"$ 0.00"</c>. Pure.
    /// </summary>
    internal static string FormatCost(double? value, string? currency)
    {
        if (value is not { } v)
        {
            return "-";
        }

        var symbol = string.IsNullOrEmpty(currency) ? "$" : currency;
        return $"{symbol} {v.ToString("F2", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// The pure fleet-wide aggregate over the session rows: request / token / elapsed sums and
    /// the sums of the non-null SERVER-computed <c>cost</c> / <c>cloudValue</c> figures
    /// (null when no row carries one — i.e. no pricing is configured). The values are never
    /// re-derived from the token counters. Pure.
    /// </summary>
    internal static AgentSessionsSummary BuildSummary(
        IReadOnlyList<RouterSessionUsageItem> rows, string? currency)
    {
        double? totalCost = null;
        double? totalCloudValue = null;
        foreach (var row in rows)
        {
            if (row.Cost is { } cost)
            {
                totalCost = totalCost is { } costTotal ? costTotal + cost : cost;
            }

            if (row.CloudValue is { } cloudValue)
            {
                totalCloudValue = totalCloudValue is { } cloudTotal
                    ? cloudTotal + cloudValue
                    : cloudValue;
            }
        }

        return new AgentSessionsSummary(
            rows.Count,
            rows.Sum(r => r.Requests),
            rows.Sum(r => (long)r.InputTokens),
            rows.Sum(r => (long)r.CachedInputTokens),
            rows.Sum(r => (long)r.OutputTokens),
            rows.Sum(r => r.ElapsedMs),
            currency,
            totalCost,
            totalCloudValue);
    }

    /// <inheritdoc />
    protected override async Task RefreshCoreAsync(CancellationToken ct)
    {
        try
        {
            var response = await ClientAccessor().GetSessionsAsync(ct).ConfigureAwait(false);
            var previousAgentId = SelectedRow?.AgentId;

            await AppUiThread.RunOnUiAsync(() =>
            {
                Sessions.Clear();
                foreach (var item in response.Sessions)
                {
                    Sessions.Add(new AgentSessionRow(
                        item.SessionId, item.Requests, item.InputTokens, item.CachedInputTokens,
                        item.OutputTokens, item.ElapsedMs, item.LastSeenAt, response.Currency,
                        item.CloudValue, item.ElectricityCost, item.Savings,
                        item.ActualCloudCost, item.Cost));
                }

                HasSessions = Sessions.Count > 0;
                Summary = BuildSummary(response.Sessions, response.Currency);

                if (previousAgentId is null)
                {
                    return;
                }

                var stillPresent = Sessions.FirstOrDefault(r => r.AgentId == previousAgentId);
                if (stillPresent is null)
                {
                    // The selected session was evicted from the (LRU) store: clear the selection.
                    SelectedRow = null;
                }
                else if (!ReferenceEquals(stillPresent, SelectedRow))
                {
                    // Re-point the selection at the refreshed row (fires the detail re-fetch).
                    SelectedRow = stillPresent;
                }
            });
        }
        finally
        {
            // Task #204: the wallet section runs in its OWN try/catch (inline
            // WalletSectionError; last-good rows preserved) — also when the session fetch
            // above failed (the exception still propagates to the base-class banner).
            // Skip when the refresh itself was cancelled.
            if (!ct.IsCancellationRequested)
            {
                await RefreshWalletSectionCoreAsync(ct).ConfigureAwait(false);
            }
        }
    }

    partial void OnSelectedRowChanged(AgentSessionRow? value)
    {
        SelectedDetailError = null;
        if (value is null)
        {
            SelectedTargetRows.Clear();
            return;
        }

        _ = LoadDetailAsync(value);
    }

    partial void OnSelectedWalletPeriodChanged(AgentWalletPeriodOption value)
    {
        // Changing the period refetches the wallet section IMMEDIATELY (decision D5; the
        // default-assignment path is guarded: the field initialiser never fires this hook
        // before the collection exists because the setter runs on the UI thread only when
        // the value actually changes).
        Interlocked.Increment(ref _walletGeneration);
        _ = RefreshWalletSectionCoreAsync(CancellationToken.None);
    }

    /// <summary>
    /// Fetches the wallet section: the wallet list (<c>GET /api/router/wallets</c>) joined
    /// with the selected period's agent-usage spend (<c>GET /api/router/monitor/agents?
    /// days=N</c>) by agent id (case-insensitive). Failure semantics (decision D8): a 404
    /// (router older than #200) degrades to the "Wallet API unavailable" inline note +
    /// cleared rows; ANY other failure keeps the last-good rows and sets
    /// <see cref="WalletSectionError"/>; the base-class banner is never raised from here.
    /// </summary>
    private async Task RefreshWalletSectionCoreAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _walletGeneration);
        var period = SelectedWalletPeriod;
        var periodDays = period.Days;
        RouterWalletListResponse wallets;
        RouterAgentUsageListResponse usage;
        try
        {
            wallets = await ClientAccessor().GetWalletsAsync(ct).ConfigureAwait(false);
            usage = await ClientAccessor().GetAgentsAsync(periodDays, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (OllamaRouterApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            await AppUiThread.RunOnUiAsync(() =>
            {
                if (generation != Volatile.Read(ref _walletGeneration))
                {
                    return;
                }

                WalletRows.Clear();
                SelectedWalletRow = null;
                HasWalletRows = false;
                WalletSectionError = "Wallet API unavailable on the connected router.";
            });
            return;
        }
        catch (Exception ex)
        {
            await AppUiThread.RunOnUiAsync(() =>
            {
                if (generation != Volatile.Read(ref _walletGeneration))
                {
                    return;
                }

                WalletSectionError = $"Wallet section unavailable: {ex.Message}";
            });
            return;
        }

        await AppUiThread.RunOnUiAsync(() =>
        {
            if (generation != Volatile.Read(ref _walletGeneration))
            {
                return;
            }

            var previousAgentId = SelectedWalletRow?.AgentId;

            var usageById = new Dictionary<string, RouterAgentUsageItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in usage.Agents)
            {
                usageById[item.AgentId] = item;
            }

            WalletRows.Clear();
            foreach (var item in wallets.Wallets)
            {
                WalletRows.Add(new AgentWalletRow(
                    item.AgentId, item,
                    usageById.GetValueOrDefault(item.AgentId), usage.Currency, period.Period));
            }

            HasWalletRows = WalletRows.Count > 0;
            WalletSectionError = null;

            // Preserve the selection by agent id (the rebuild replaces the row instances).
            SelectedWalletRow = previousAgentId is null
                ? null
                : WalletRows.FirstOrDefault(r => string.Equals(r.AgentId, previousAgentId, StringComparison.OrdinalIgnoreCase));
        });
    }

    partial void OnSelectedWalletRowChanged(AgentWalletRow? value)
    {
        WalletDetailError = null;
        WalletDetailNote = null;
        if (value is null)
        {
            SelectedWalletModelRows.Clear();
            return;
        }

        _ = LoadWalletDetailAsync(value);
    }

    /// <summary>
    /// Fire-and-track fetch of the selected wallet row's per-(Target, Model) spend drill-down
    /// for the selected period. The period-window 404 (agent unknown to the statistics store
    /// — a policy-only / durable-state agent) renders the inline "No usage recorded for this
    /// agent." note; other failures surface in <see cref="WalletDetailError"/>; a selection
    /// that moved on before the fetch completes is dropped.
    /// </summary>
    private async Task LoadWalletDetailAsync(AgentWalletRow row)
    {
        var period = SelectedWalletPeriod;
        try
        {
            var detail = await ClientAccessor()
                .GetAgentDetailAsync(row.AgentId, period.Days, CancellationToken.None)
                .ConfigureAwait(false);

            await AppUiThread.RunOnUiAsync(() =>
            {
                if (!string.Equals(SelectedWalletRow?.AgentId, row.AgentId, StringComparison.OrdinalIgnoreCase)
                    || SelectedWalletPeriod.Period != period.Period)
                {
                    return; // the selection or period moved on while the fetch was in flight
                }

                SelectedWalletModelRows.Clear();
                foreach (var target in detail.PerTarget)
                {
                    foreach (var model in target.Models)
                    {
                        SelectedWalletModelRows.Add(new AgentWalletModelSpendRow(
                            target.Target, model.Model, model.CloudValue, model.Requests, detail.Currency));
                    }
                }

                WalletDetailError = null;
                WalletDetailNote = SelectedWalletModelRows.Count == 0
                    ? "No usage recorded for this agent."
                    : null;
            });
        }
        catch (OllamaRouterApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            await AppUiThread.RunOnUiAsync(() =>
            {
                if (!string.Equals(SelectedWalletRow?.AgentId, row.AgentId, StringComparison.OrdinalIgnoreCase)
                    || SelectedWalletPeriod.Period != period.Period)
                {
                    return;
                }

                SelectedWalletModelRows.Clear();
                WalletDetailError = null;
                WalletDetailNote = "No usage recorded for this agent.";
            });
        }
        catch (Exception ex)
        {
            await AppUiThread.RunOnUiAsync(() =>
            {
                if (!string.Equals(SelectedWalletRow?.AgentId, row.AgentId, StringComparison.OrdinalIgnoreCase)
                    || SelectedWalletPeriod.Period != period.Period)
                {
                    return;
                }

                SelectedWalletModelRows.Clear();
                WalletDetailNote = null;
                WalletDetailError = $"Wallet usage unavailable: {ex.Message}";
            });
        }
    }

    /// <summary>
    /// Creates the wallet-management dialog view model for one wallet card row (task #204;
    /// the <c>FleetTargetsViewModel.CreateOllamaNodeEditForm</c> factory precedent): passes
    /// the parent's <see cref="RouterTabViewModel.ClientAccessor"/>, the row's wallet +
    /// usage items, the view-supplied confirmation closure and an <c>onMutated</c> hook that
    /// refreshes this tab's wallet section after every successful dialog action.
    /// </summary>
    public EditAgentWalletDialogViewModel CreateEditAgentWalletDialogViewModel(
        AgentWalletRow row,
        Func<string, string, Task<bool>> confirmAsync)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(confirmAsync);

        return new EditAgentWalletDialogViewModel(
            row.Wallet,
            row.Usage,
            ClientAccessor,
            confirmAsync,
            onMutated: () => _ = RefreshWalletSectionCoreAsync(CancellationToken.None),
            usageCurrency: row.UsageCurrency);
    }

    /// <summary>
    /// Fire-and-track fetch of the selected session's per-target breakdown. A 404 (evicted
    /// mid-flight) or any other failure is surfaced in <see cref="SelectedDetailError"/>
    /// WITHOUT touching the list's last-good state; a selection that moved on before the
    /// fetch completes is dropped.
    /// </summary>
    private async Task LoadDetailAsync(AgentSessionRow row)
    {
        try
        {
            var detail = await ClientAccessor()
                .GetSessionDetailAsync(row.AgentId, CancellationToken.None)
                .ConfigureAwait(false);

            await AppUiThread.RunOnUiAsync(() =>
            {
                if (SelectedRow?.AgentId != row.AgentId)
                {
                    return; // the selection moved on while the fetch was in flight
                }

                SelectedTargetRows.Clear();
                foreach (var item in detail.PerTarget)
                {
                    SelectedTargetRows.Add(new AgentSessionTargetRow(
                        item.Target, item.Requests, item.InputTokens, item.CachedInputTokens,
                        item.OutputTokens, item.ElapsedMs, detail.Currency,
                        item.CloudValue, item.ElectricityCost, item.Savings));
                }

                SelectedDetailError = null;
            });
        }
        catch (OllamaRouterApiException ex)
        {
            await SetDetailErrorAsync(row,
                $"Session detail unavailable (Router error {(int)ex.Status} {ex.Status}): " +
                $"{ex.Error ?? "(no error body)"}");
        }
        catch (Exception ex)
        {
            await SetDetailErrorAsync(row, $"Session detail unavailable: {ex.Message}");
        }
    }

    private async Task SetDetailErrorAsync(AgentSessionRow row, string message)
    {
        await AppUiThread.RunOnUiAsync(() =>
        {
            if (SelectedRow?.AgentId != row.AgentId)
            {
                return; // the selection moved on while the fetch was in flight
            }

            SelectedTargetRows.Clear();
            SelectedDetailError = message;
        });
    }
}
