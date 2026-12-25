using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaRouter.Endpoints;
using OllamaRouter.Middleware;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Endpoints.RouterApi.Agents;

/// <summary>
/// The per-agent usage &amp; savings endpoints of the OllamaRouter programmatic management
/// API (task #179):
/// <list type="bullet">
/// <item><c>GET /api/router/monitor/agents</c> — every known agent (attributed by the
/// <c>X-OllamaRouter-Agent-Id</c> header or the resolved <c>process:&lt;Name&gt;</c> local
/// client identity), most-recently-active first, with today / last-7-days / lifetime
/// raw-counter blocks and LIFETIME cost figures.</item>
/// <item><c>GET /api/router/monitor/agents/{*agentId}</c> — one agent's detail: lifetime
/// totals, the per-day breakdown (all stored days, ascending) and the NESTED per-target →
/// per-model breakdown (unknown agent → 404).</item>
/// </list>
/// The store (<see cref="AgentStatisticsService"/>) holds RAW COUNTERS only (per day → per
/// agent → per target → per model); cost figures are computed at READ time from the
/// currently configured pricing through the SHARED monitor cost math
/// (<c>MonitorEndpointsExtensions.ComputeTargetCost</c>), so a pricing change re-prices every
/// stored agent's history immediately and the agent figures equal the monitor's for
/// identical inputs by construction. The top-level cost figures cover ALL STORED DAYS
/// (agent lifetime — maintainer decision D1, consistent with the session endpoints); the
/// <c>today</c> / <c>last7Days</c> / <c>total</c> blocks are raw usage only.
/// <para>
/// List-handler complexity note: each row additionally calls <see cref="IAgentStatisticsService.TryGetAgent"/>
/// for the lifetime per-model counters (agents are few and this is a low-frequency ops
/// endpoint — acceptable).
/// </para>
/// </summary>
public static class RouterAgentUsageEndpoints
{
    /// <summary>
    /// Maps the agent usage &amp; savings endpoints
    /// (<c>GET /api/router/monitor/agents</c>, <c>GET /api/router/monitor/agents/{*agentId}</c>).
    /// </summary>
    public static WebApplication MapRouterAgentUsageEndpoints(this WebApplication app)
    {
        app.MapGet("/api/router/monitor/agents", (IAgentStatisticsService agentStatistics, IOptionsMonitor<OllamaRouterOptions> options, IServiceProvider serviceProvider, [FromQuery] string? days) =>
        {
            if (!TryParseDays(days, out var windowDays, out var daysError))
            {
                return Results.Json(
                    new OllamaErrorResponse(daysError!),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // Resolved via IServiceProvider (NOT a direct handler parameter) so minimal test
            // harnesses that register only IOptionsMonitor + IAgentStatisticsService keep
            // working (null-tolerant; the legacy global-rate gate + math apply without it).
            var modelPricing = serviceProvider.GetService<IModelPricingService>();
            var opt = options.CurrentValue;
            var currency = CurrencyOf(opt, modelPricing);
            var effectiveTargets = opt.GetEffectiveTargets();

            var today = DateOnly.FromDateTime(DateTime.Today);

            // MRU order (decision D2): lastSeenAt desc, tie-break agentId ordinal. Each row
            // additionally needs its per-target breakdown for the cost figures (LIFETIME,
            // or — task #204 — the inclusive trailing window when ?days=N is present).
            var agents = agentStatistics.GetSnapshot()
                .Agents
                .OrderByDescending(agent => agent.LastSeenAt)
                .ThenBy(agent => agent.AgentId, StringComparer.Ordinal)
                .ToList();
            var rows = agents
                .Select(agent =>
                {
                    var costTargets = ResolveAgentTargets(agentStatistics, agent.AgentId, windowDays, today);
                    var windowTotals = windowDays.HasValue ? SumTargetTotals(costTargets) : null;
                    return ToAgentItem(agent, costTargets, windowTotals, opt, currency, effectiveTargets, modelPricing);
                })
                .ToList();

            return Results.Json(
                new RouterAgentUsageListResponse(currency, rows.Count, rows),
                OllamaRouterJsonSerializerContext.Default.RouterAgentUsageListResponse);
        })
        .WithName("GetRouterAgentUsageList")
        .WithTags("Agent Usage & Savings")
        .WithSummary("Per-agent token usage, actual price and savings (most-recently-active first).")
        .WithDescription("Read-only list of every known agent (attributed by the "
            + "X-OllamaRouter-Agent-Id header, or automatically to the owning local process "
            + "process:<Name> for untagged loopback requests; requests without any identity "
            + "land in the well-known '_unattributed' row), MOST-RECENTLY-ACTIVE FIRST "
            + "(lastSeenAt descending, tie-break agentId ordinal). Each row carries the "
            + "agent's accumulated token totals in three windows — today, last7Days (today "
            + "+ the previous 6 days) and total (ALL stored days; inputTokens are "
            + "CACHED-INCLUSIVE, cachedInputTokens reported separately as a subset, elapsedMs "
            + "the cumulative GPU time) — plus LIFETIME cost figures (cloudValue, "
            + "electricityCost, savings, actualCloudCost, cost) computed at READ time from "
            + "the CURRENTLY configured pricing over ALL STORED DAYS (the agent lifetime; "
            + "consistent with the session endpoints' lifetime cost figures): paid-cloud "
            + "targets are valued at each called model's own price, local/remote compute "
            + "nodes at the CloudOverflow:DefaultModel cloud-value baseline (cached-token "
            + "pricing + electricity subtraction; 4-decimal rounding, totals rounded last, "
            + "never clamped). cloudValue is the all-cloud BASELINE (every token — local and "
            + "cloud — valued at cloud rates); actualCloudCost is the paid-cloud SPEND "
            + "(0.0 when no paid-cloud target was used); cost = actualCloudCost + "
            + "electricityCost — the agent's total actual spend. A pricing change re-prices "
            + "the persisted history immediately (raw counters only are persisted to "
            + "agent-statistics.json, throttled ~30 s background write + flush on graceful "
            + "shutdown). When no pricing source is usable (no global token price rate AND "
            + "no per-model pricing service registered / nothing to resolve) the "
            + "currency/cloudValue/electricityCost/savings/actualCloudCost/cost fields are "
            + "omitted (token totals are always present). Optional ?days=N (task #204): computes the five cost fields over the INCLUSIVE "
            + "trailing window [today-(N-1)..today] on the LOCAL date (same convention as "
            + "the wallet window spend) instead of the lifetime, and emits the additive "
            + "window raw-counter block for that same trailing window (omitted when days is "
            + "absent); the today/last7Days/total counter blocks and the MRU ordering are "
            + "UNCHANGED (fixed windows / ordering, not period-driven); "
            + "days < 1 or non-numeric → 400 OllamaErrorResponse. Failed requests contribute "
            + "nothing; successful completions without daemon-reported usage contribute "
            + "elapsed time only. Read-only — no key required in default mode.");
        app.MapGet("/api/router/monitor/agents/{*agentId}", (IAgentStatisticsService agentStatistics, IOptionsMonitor<OllamaRouterOptions> options, string agentId, IServiceProvider serviceProvider, [FromQuery] string? days) =>
        {
            if (!TryParseDays(days, out var windowDays, out var daysError))
            {
                return Results.Json(
                    new OllamaErrorResponse(daysError!),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            agentId = Uri.UnescapeDataString(agentId).TrimStart('/');
            // Resolved via IServiceProvider (null-tolerant; see the list handler).
            var modelPricing = serviceProvider.GetService<IModelPricingService>();
            var opt = options.CurrentValue;
            var detail = agentStatistics.TryGetAgent(agentId);
            if (detail is null)
            {
                return Results.Json(
                    new OllamaErrorResponse($"agent not found: {agentId}"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }

            return Results.Json(
                BuildAgentDetail(agentStatistics, detail, opt, modelPricing, windowDays),
                OllamaRouterJsonSerializerContext.Default.RouterAgentUsageDetailResponse);
        })
        .WithName("GetRouterAgentUsageDetail")
        .WithTags("Agent Usage & Savings")
        .WithSummary("One agent's usage totals plus per-day and per-target/per-model price/savings breakdown.")
        .WithDescription("Registered as the catch-all GET /api/router/monitor/agents/{*agentId} "
            + "route so agent IDs containing slashes work (the segment is unescaped and trimmed "
            + "of the leading '/'; lookup is case-insensitive with first-seen casing returned). "
            + "Returns the agent's LIFETIME token totals at the top level (plus the today / "
            + "last7Days / total counter blocks — raw usage only, no per-period cost figures) "
            + "and the LIFETIME cost figures (computed at read time from the currently "
            + "configured pricing through the SHARED monitor cost math — see "
            + "GetRouterAgentUsageList for the cost semantics; actualCloudCost/cost are NOT "
            + "on the per-target rows, mirroring the session detail) plus the perDay "
            + "breakdown (all stored days, ascending; flat day-level counters) and the "
            + "NESTED perTarget breakdown (configured fleet order, Cloud last, historical "
            + "since-renamed/removed targets appended after; each row carries its counters + "
            + "cloudValue/electricityCost/savings and a nested models[] array of per-model "
            + "rows — each model row additionally carries its OWN cloudValue (task #204: "
            + "4-decimal-rounded per-model value under the SAME rate cascade as the target "
            + "row; omitted when no pricing source is usable; per-model values are rounded "
            + "individually so their sum may differ from the target's cloudValue by "
            + "≤ 0.0001 per model) in BOTH modes). Optional ?days=N (task #204): the top-level "
            + "cost fields AND the perTarget rows (counters + cost figures) are computed over "
            + "the INCLUSIVE trailing window [today-(N-1)..today] on the LOCAL date with the "
            + "same fleet-order re-application; the top-level raw counter blocks and the "
            + "perDay rows remain ALL STORED DAYS (unchanged); days < 1 or non-numeric → 400 "
            + "OllamaErrorResponse. Unknown/absent agent → 404 OllamaErrorResponse. "
            + "Read-only — no key required in default mode.");
        return app;
    }

    // Parses the optional ?days=N query value (task #204): null/empty = NO window (lifetime
    // behavior, byte-identical); a positive integer = the inclusive trailing window length.
    // "0" / negative / non-numeric → 400 OllamaErrorResponse (validation is explicit so all
    // three shapes share the API's error body — an automatic int? binding would not).
    private static bool TryParseDays(string? days, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (string.IsNullOrWhiteSpace(days))
        {
            return true;
        }

        if (!int.TryParse(days, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
        {
            error = "days must be a positive integer (>= 1)";
            return false;
        }

        value = parsed;
        return true;
    }

    // Resolves one agent's per-target breakdown for the cost computation: LIFETIME (all stored
    // days — the pre-#204 source, null-tolerant like the legacy TryGetAgent read) when no
    // window was requested, otherwise the windowed (Target, Model) read over the INCLUSIVE
    // trailing window [today-(days-1)..today] on the LOCAL date (the #197/#200 window
    // convention) grouped back into the per-target shape (first-seen target casing — the store
    // rows are target-name/model-key sorted, so the grouping order is deterministic).
    private static DateOnly WindowStart(DateOnly today, int windowDays) =>
        windowDays - 1 >= today.DayNumber ? DateOnly.MinValue : today.AddDays(-(windowDays - 1));

    private static IReadOnlyList<AgentUsageTarget> ResolveAgentTargets(
        IAgentStatisticsService agentStatistics,
        string agentId,
        int? days,
        DateOnly today)
    {
        if (days is not { } windowDays)
        {
            return agentStatistics.TryGetAgent(agentId)?.Targets ?? [];
        }

        var rows = agentStatistics.TryGetAgentWindowTargetModels(
            agentId, WindowStart(today, windowDays), today);
        return rows is null ? [] : GroupWindowedTargets(rows);
    }

    private static RouterAgentUsageTotals SumTargetTotals(IReadOnlyList<AgentUsageTarget> targets) =>
        new(
            targets.Sum(t => t.Totals.Requests),
            targets.Sum(t => t.Totals.InputTokens),
            targets.Sum(t => t.Totals.CachedInputTokens),
            targets.Sum(t => t.Totals.OutputTokens),
            targets.Sum(t => (double)t.Totals.ElapsedMilliseconds));

    // Groups the flat windowed (Target, Model) rows into the per-target shape shared with the
    // lifetime path (first-seen target casing, OrdinalIgnoreCase target merge — the routing
    // target's own comparer; per-target totals = the sum over the group's model rows, the
    // lifetime store invariant reproduced over the window).
    private static IReadOnlyList<AgentUsageTarget> GroupWindowedTargets(IReadOnlyList<AgentUsageTargetModels> rows)
    {
        var order = new List<string>();
        var byTarget = new Dictionary<string, List<AgentUsageModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!byTarget.TryGetValue(row.Target.Value, out var models))
            {
                models = [];
                byTarget[row.Target.Value] = models;
                order.Add(row.Target.Value);
            }

            models.Add(new AgentUsageModel(row.Model, row.Totals));
        }

        var targets = new List<AgentUsageTarget>(order.Count);
        foreach (var name in order)
        {
            var models = byTarget[name];
            var totals = new AgentUsageTotals(
                models.Sum(m => m.Totals.Requests),
                models.Sum(m => m.Totals.InputTokens),
                models.Sum(m => m.Totals.CachedInputTokens),
                models.Sum(m => m.Totals.OutputTokens),
                models.Sum(m => m.Totals.ElapsedMilliseconds));
            targets.Add(new AgentUsageTarget(name, totals, models));
        }

        return targets;
    }

    // The configured currency symbol, or null when NO pricing source is usable (the cost
    // fields — and the currency alongside them — are omitted on the wire). With a
    // registered pricing service the gate is HasUsablePricing (the embedded Ollama Cloud
    // baseline ships with the product); without one (minimal test hosts) the legacy global
    // gate applies (task #178 D2 — same rule as the session endpoints).
    private static string? CurrencyOf(OllamaRouterOptions opt, IModelPricingService? modelPricing)
    {
        var available = modelPricing is not null ? modelPricing.HasUsablePricing : opt.Pricing is { IsConfigured: true };
        return available ? (opt.Pricing?.Currency ?? "$") : null;
    }

    // Builds one list row: the snapshot's counter blocks + lastSeenAt + the cost figures
    // summed over the agent's per-target breakdown (LIFETIME, or the ?days window — both
    // shapes flow through the SAME accumulation, <see cref="ComputeLifetimeCosts"/>).
    private static RouterAgentUsageItem ToAgentItem(
        AgentStatisticsAgent agent,
        IReadOnlyList<AgentUsageTarget> costTargets,
        RouterAgentUsageTotals? windowTotals,
        OllamaRouterOptions opt,
        string? currency,
        IReadOnlyList<OllamaTargetOptions> effectiveTargets,
        IModelPricingService? modelPricing)
    {
        var cost = ComputeLifetimeCosts(costTargets, currency, effectiveTargets, opt.Pricing, modelPricing);

        return new RouterAgentUsageItem(
            agent.AgentId,
            agent.LastSeenAt,
            ToTotalsDto(agent.Today),
            ToTotalsDto(agent.Last7Days),
            ToTotalsDto(agent.Total),
            cost.CloudValue,
            cost.ElectricityCost,
            cost.Savings,
            cost.ActualCloudCost,
            cost.Cost,
            windowTotals);
    }

    // Builds the detail response: top-level lifetime counters + window blocks + cost figures
    // + perDay rows (already ascending from the store) + perTarget rows in the session detail
    // order (configured fleet order, Cloud last, historical targets appended after) with the
    // NESTED per-model rows (decision D3). Task #204: ?days=N windows the cost inputs (the
    // perTarget rows AND the top-level cost figures) over the inclusive trailing window; the
    // per-model rows carry their OWN rounded cloudValue in BOTH modes (task #204, additive).
    private static RouterAgentUsageDetailResponse BuildAgentDetail(
        IAgentStatisticsService agentStatistics,
        AgentStatisticsDetail detail,
        OllamaRouterOptions opt,
        IModelPricingService? modelPricing,
        int? days = null)
    {
        var currency = CurrencyOf(opt, modelPricing);
        var effectiveTargets = opt.GetEffectiveTargets();

        // Cost inputs: LIFETIME (all stored targets) or the ?days windowed per-target rows
        // (same per-target shape ⇒ one accumulation path, no divergence by construction).
        var costTargets = days is { } windowDays
            ? ResolveAgentTargets(agentStatistics, detail.AgentId, windowDays, DateOnly.FromDateTime(DateTime.Today))
            : detail.Targets;

        // Row order: configured fleet order (options.GetEffectiveTargets()), Cloud last, any
        // historical (since-renamed/removed) targets appended after (the store returns them
        // target-name sorted — deterministic).
        var remaining = new HashSet<string>(costTargets.Select(t => t.Target), StringComparer.OrdinalIgnoreCase);
        var ordered = new List<AgentUsageTarget>(costTargets.Count);
        foreach (var target in effectiveTargets)
        {
            var name = target.Name!;
            if (remaining.Remove(name))
            {
                ordered.Add(costTargets.First(t => string.Equals(t.Target, name, StringComparison.OrdinalIgnoreCase)));
            }
        }

        if (remaining.Remove(RoutingTarget.Cloud.Value))
        {
            ordered.Add(costTargets.First(t => string.Equals(t.Target, RoutingTarget.Cloud.Value, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var target in costTargets)
        {
            if (remaining.Contains(target.Target))
            {
                ordered.Add(target);
            }
        }

        var rows = new List<RouterAgentUsageTargetItem>(ordered.Count);
        foreach (var target in ordered)
        {
            var (rowCost, perModel) = ComputeTargetRowCostDetailed(target, currency, effectiveTargets, opt.Pricing, modelPricing);
            var cloudByModel = currency is null
                ? new Dictionary<string, double>()
                : perModel!.ToDictionary(pair => pair.Model, pair => Math.Round(pair.RawCloudValue, 4), StringComparer.Ordinal);
            rows.Add(new RouterAgentUsageTargetItem(
                target.Target,
                target.Totals.Requests,
                target.Totals.InputTokens,
                target.Totals.CachedInputTokens,
                target.Totals.OutputTokens,
                (double)target.Totals.ElapsedMilliseconds,
                rowCost?.CloudValue,
                rowCost?.ElectricityCost,
                rowCost?.Savings,
                target.Models.Select(m => new RouterAgentUsageModelItem(
                    m.Model,
                    m.Totals.Requests,
                    m.Totals.InputTokens,
                    m.Totals.CachedInputTokens,
                    m.Totals.OutputTokens,
                    (double)m.Totals.ElapsedMilliseconds,
                    cloudByModel.TryGetValue(m.Model, out var cloudValue) ? cloudValue : null)).ToList()));
        }

        var cost = ComputeLifetimeCosts(ordered, currency, effectiveTargets, opt.Pricing, modelPricing);

        return new RouterAgentUsageDetailResponse(
            currency,
            detail.AgentId,
            detail.LastSeenAt,
            detail.Total.Requests,
            detail.Total.InputTokens,
            detail.Total.CachedInputTokens,
            detail.Total.OutputTokens,
            (double)detail.Total.ElapsedMilliseconds,
            ToTotalsDto(detail.Today),
            ToTotalsDto(detail.Last7Days),
            ToTotalsDto(detail.Total),
            cost.CloudValue,
            cost.ElectricityCost,
            cost.Savings,
            cost.ActualCloudCost,
            cost.Cost,
            detail.Days.Select(day => new RouterAgentUsageDayItem(
                day.Date,
                day.Totals.Requests,
                day.Totals.InputTokens,
                day.Totals.CachedInputTokens,
                day.Totals.OutputTokens,
                (double)day.Totals.ElapsedMilliseconds)).ToList(),
            rows);
    }

    // One per-target row's cost figures + the RAW per-model cloud values via the SHARED
    // monitor cost math (all three fields null and no per-model values when no pricing source
    // is usable — the token counters are still emitted; task #204 per-model exposure).
    private static (MonitorEndpointsExtensions.TargetCost? Cost, IReadOnlyList<MonitorEndpointsExtensions.ModelCloudValue>? PerModel) ComputeTargetRowCostDetailed(
        AgentUsageTarget target,
        string? currency,
        IReadOnlyList<OllamaTargetOptions> effectiveTargets,
        PricingOptions? pricing,
        IModelPricingService? modelPricing)
    {
        if (currency is null)
        {
            return (null, null);
        }

        // Reuse the monitor math on the agent's per-model counters (the same raw counters the
        // session endpoints feed it — the per-target figures match by construction).
        var usage = new MonitorEndpointsExtensions.TargetModelUsage(target.Models.ToDictionary(
            pair => pair.Model,
            pair => MonitorEndpointsExtensions.ModelUsageCounters.From(pair.Totals)));
        var breakdown = MonitorEndpointsExtensions.ComputeTargetCostDetailed((RoutingTarget)target.Target, usage, effectiveTargets, pricing, modelPricing);
        return (breakdown.Cost, breakdown.PerModel);
    }

    /// <summary>
    /// The top-level cost figures of one agent over its cost inputs (decision D1: the
    /// LIFETIME all-stored-days breakdown — or the task #204 <c>?days=N</c> windowed
    /// breakdown; both shapes flow through this ONE accumulation): all five fields null when
    /// no pricing source is usable; otherwise the exact
    /// <c>RouterSessionUsageEndpoints.ToSessionItem</c> accumulation over the 4-dec
    /// per-target values — cloudValue += every row; electricity/savings += every row
    /// (paid-cloud rows contribute their 0/0); actualCloudCost += the PAID-CLOUD rows only;
    /// all four rounded LAST from the 4-dec per-target values, cost = round(actualCloudCost
    /// + electricity, 4).
    /// </summary>
    private readonly record struct AgentLifetimeCosts(
        double? CloudValue, double? ElectricityCost, double? Savings, double? ActualCloudCost, double? Cost);

    private static AgentLifetimeCosts ComputeLifetimeCosts(
        IReadOnlyList<AgentUsageTarget> targets,
        string? currency,
        IReadOnlyList<OllamaTargetOptions> effectiveTargets,
        PricingOptions? pricing,
        IModelPricingService? modelPricing)
    {
        if (currency is null)
        {
            return new AgentLifetimeCosts(null, null, null, null, null);
        }

        double cloudValue = 0.0, electricity = 0.0, savings = 0.0;
        var actualCloudCost = 0.0;
        foreach (var target in targets)
        {
            var usage = new MonitorEndpointsExtensions.TargetModelUsage(target.Models.ToDictionary(
                pair => pair.Model,
                pair => MonitorEndpointsExtensions.ModelUsageCounters.From(pair.Totals)));
            var cost = MonitorEndpointsExtensions.ComputeTargetCost((RoutingTarget)target.Target, usage, effectiveTargets, pricing, modelPricing);
            cloudValue += cost.CloudValue;
            electricity += cost.ElectricityCost;
            savings += cost.Savings;
            if (cost.IsPaidCloud)
            {
                actualCloudCost += cost.CloudValue;
            }
        }

        return new AgentLifetimeCosts(
            Math.Round(cloudValue, 4),
            Math.Round(electricity, 4),
            Math.Round(savings, 4),
            Math.Round(actualCloudCost, 4),
            Math.Round(actualCloudCost + electricity, 4));
    }

    private static RouterAgentUsageTotals ToTotalsDto(AgentUsageTotals totals) =>
        new(totals.Requests, totals.InputTokens, totals.CachedInputTokens, totals.OutputTokens, (double)totals.ElapsedMilliseconds);
}
