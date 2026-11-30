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
        app.MapGet("/api/router/monitor/agents", (IAgentStatisticsService agentStatistics, IOptionsMonitor<OllamaRouterOptions> options, IServiceProvider serviceProvider) =>
        {
            // Resolved via IServiceProvider (NOT a direct handler parameter) so minimal test
            // harnesses that register only IOptionsMonitor + IAgentStatisticsService keep
            // working (null-tolerant; the legacy global-rate gate + math apply without it).
            var modelPricing = serviceProvider.GetService<IModelPricingService>();
            var opt = options.CurrentValue;
            var currency = CurrencyOf(opt, modelPricing);
            var effectiveTargets = opt.GetEffectiveTargets();

            // MRU order (decision D2): lastSeenAt desc, tie-break agentId ordinal. Each row
            // additionally needs the lifetime per-model breakdown for the cost figures.
            var agents = agentStatistics.GetSnapshot()
                .Agents
                .OrderByDescending(agent => agent.LastSeenAt)
                .ThenBy(agent => agent.AgentId, StringComparer.Ordinal)
                .ToList();
            var rows = agents
                .Select(agent => ToAgentItem(agent, agentStatistics.TryGetAgent(agent.AgentId)?.Targets ?? [], opt, currency, effectiveTargets, modelPricing))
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
            + "omitted (token totals are always present). Failed requests contribute "
            + "nothing; successful completions without daemon-reported usage contribute "
            + "elapsed time only. Read-only — no key required in default mode.");
        app.MapGet("/api/router/monitor/agents/{*agentId}", (IAgentStatisticsService agentStatistics, IOptionsMonitor<OllamaRouterOptions> options, string agentId, IServiceProvider serviceProvider) =>
        {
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
                BuildAgentDetail(detail, opt, modelPricing),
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
            + "since-renamed/removed targets appended after; each row carries its lifetime "
            + "counters + cloudValue/electricityCost/savings and a nested models[] array of "
            + "per-model raw-counter rows). Unknown/absent agent → 404 OllamaErrorResponse. "
            + "Read-only — no key required in default mode.");
        return app;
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

    // Builds one list row: the snapshot's counter blocks + lastSeenAt + the LIFETIME cost
    // figures summed over the agent's all-stored-days per-target breakdown (exactly like
    // RouterSessionUsageEndpoints.ToSessionItem — see <see cref="ComputeLifetimeCosts"/>).
    private static RouterAgentUsageItem ToAgentItem(
        AgentStatisticsAgent agent,
        IReadOnlyList<AgentUsageTarget> lifetimeTargets,
        OllamaRouterOptions opt,
        string? currency,
        IReadOnlyList<OllamaTargetOptions> effectiveTargets,
        IModelPricingService? modelPricing)
    {
        var cost = ComputeLifetimeCosts(lifetimeTargets, currency, effectiveTargets, opt.Pricing, modelPricing);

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
            cost.Cost);
    }

    // Builds the detail response: top-level lifetime counters + window blocks + LIFETIME
    // cost figures + perDay rows (already ascending from the store) + perTarget rows in the
    // session detail order (configured fleet order, Cloud last, historical targets appended
    // after) with the NESTED per-model rows (decision D3).
    private static RouterAgentUsageDetailResponse BuildAgentDetail(
        AgentStatisticsDetail detail,
        OllamaRouterOptions opt,
        IModelPricingService? modelPricing)
    {
        var currency = CurrencyOf(opt, modelPricing);
        var effectiveTargets = opt.GetEffectiveTargets();

        // Row order: configured fleet order (options.GetEffectiveTargets()), Cloud last, any
        // historical (since-renamed/removed) targets appended after (the store returns them
        // target-name sorted — deterministic).
        var remaining = new HashSet<string>(detail.Targets.Select(t => t.Target), StringComparer.OrdinalIgnoreCase);
        var ordered = new List<AgentUsageTarget>(detail.Targets.Count);
        foreach (var target in effectiveTargets)
        {
            var name = target.Name!;
            if (remaining.Remove(name))
            {
                ordered.Add(detail.Targets.First(t => string.Equals(t.Target, name, StringComparison.OrdinalIgnoreCase)));
            }
        }

        if (remaining.Remove(RoutingTarget.Cloud.Value))
        {
            ordered.Add(detail.Targets.First(t => string.Equals(t.Target, RoutingTarget.Cloud.Value, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var target in detail.Targets)
        {
            if (remaining.Contains(target.Target))
            {
                ordered.Add(target);
            }
        }

        var rows = new List<RouterAgentUsageTargetItem>(ordered.Count);
        foreach (var target in ordered)
        {
            var rowCost = ComputeTargetRowCost(target, currency, effectiveTargets, opt.Pricing, modelPricing);
            rows.Add(new RouterAgentUsageTargetItem(
                target.Target,
                target.Totals.Requests,
                target.Totals.InputTokens,
                target.Totals.CachedInputTokens,
                target.Totals.OutputTokens,
                (double)target.Totals.ElapsedMilliseconds,
                rowCost.CloudValue,
                rowCost.ElectricityCost,
                rowCost.Savings,
                target.Models.Select(m => new RouterAgentUsageModelItem(
                    m.Model,
                    m.Totals.Requests,
                    m.Totals.InputTokens,
                    m.Totals.CachedInputTokens,
                    m.Totals.OutputTokens,
                    (double)m.Totals.ElapsedMilliseconds)).ToList()));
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

    // One per-target row's cost figures via the SHARED monitor cost math (all three fields
    // null when no pricing source is usable — the token counters are still emitted).
    private static (double? CloudValue, double? ElectricityCost, double? Savings) ComputeTargetRowCost(
        AgentUsageTarget target,
        string? currency,
        IReadOnlyList<OllamaTargetOptions> effectiveTargets,
        PricingOptions? pricing,
        IModelPricingService? modelPricing)
    {
        if (currency is null)
        {
            return (null, null, null);
        }

        // Reuse the monitor math on the agent's lifetime per-model counters (the same raw
        // counters the session endpoints feed it — the per-target figures match by
        // construction).
        var usage = new MonitorEndpointsExtensions.TargetModelUsage(target.Models.ToDictionary(
            pair => pair.Model,
            pair => MonitorEndpointsExtensions.ModelUsageCounters.From(pair.Totals)));
        var cost = MonitorEndpointsExtensions.ComputeTargetCost((RoutingTarget)target.Target, usage, effectiveTargets, pricing, modelPricing);
        return (cost.CloudValue, cost.ElectricityCost, cost.Savings);
    }

    /// <summary>
    /// The LIFETIME (all-stored-days) top-level cost figures of one agent (decision D1):
    /// all five fields null when no pricing source is usable; otherwise the exact
    /// <c>RouterSessionUsageEndpoints.ToSessionItem</c> accumulation over the 4-dec per-target
    /// values — cloudValue += every row; electricity/savings += every row (paid-cloud rows
    /// contribute their 0/0); actualCloudCost += the PAID-CLOUD rows only; all four rounded
    /// LAST from the 4-dec per-target values, cost = round(actualCloudCost + electricity, 4).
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
