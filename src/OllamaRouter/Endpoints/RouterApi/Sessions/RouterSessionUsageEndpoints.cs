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

namespace OllamaRouter.Endpoints.RouterApi.Sessions;

/// <summary>
/// The per-session usage &amp; savings endpoints of the OllamaRouter programmatic management
/// API (task #85):
/// <list type="bullet">
/// <item><c>GET /api/router/monitor/sessions</c> — the stored per-session aggregates
/// (token totals, cost/savings, last-seen timestamp), most-recently-active first.</item>
/// <item><c>GET /api/router/monitor/sessions/{sessionId}</c> — one session's totals plus its
/// per-target breakdown (unknown session → 404).</item>
/// </list>
/// The store holds RAW COUNTERS only (per target AND per model since task #178); cost
/// figures are computed at READ time from the currently configured pricing through the
/// SHARED monitor cost math (<c>MonitorEndpointsExtensions.ComputeTargetCost</c> — cached-
/// token pricing, per-model cloud pricing for paid-cloud targets, electricity subtraction),
/// so a pricing change re-prices every stored session immediately and the session figures
/// equal the monitor's for identical inputs by construction.
/// </summary>
public static class RouterSessionUsageEndpoints
{
    /// <summary>
    /// Maps the session usage &amp; savings endpoints
    /// (<c>GET /api/router/monitor/sessions</c>, <c>GET /api/router/monitor/sessions/{*sessionId}</c>).
    /// </summary>
    public static WebApplication MapRouterSessionUsageEndpoints(this WebApplication app)
    {
        app.MapGet("/api/router/monitor/sessions", (ISessionUsageStore store, IOptionsMonitor<OllamaRouterOptions> options, IServiceProvider serviceProvider) =>
        {
            // Task #178: resolved via IServiceProvider (NOT a direct handler parameter) so
            // the existing minimal test harnesses that register only IOptionsMonitor +
            // ISessionUsageStore keep working (null-tolerant).
            var modelPricing = serviceProvider.GetService<IModelPricingService>();
            var opt = options.CurrentValue;
            var currency = CurrencyOf(opt, modelPricing);
            var sessions = store.GetSessions().Select(snapshot => ToSessionItem(snapshot, opt, currency, modelPricing)).ToList();
            return Results.Json(
                new RouterSessionUsageListResponse(currency, sessions.Count, sessions),
                OllamaRouterJsonSerializerContext.Default.RouterSessionUsageListResponse);
        })
        .WithName("GetRouterSessionUsageList")
        .WithTags("Session Usage & Savings")
        .WithSummary("Per-session token usage, actual price and savings (most-recently-active first).")
        .WithDescription("Read-only list of the in-memory per-session aggregates keyed by the public "
            + "X-OllamaRouter-Session-Id header, most-recently-active first (reads never refresh recency — "
            + "eviction is driven by request traffic only). Each row carries the session's accumulated "
            + "token totals (inputTokens are cached-INCLUSIVE; cachedInputTokens are reported separately "
            + "as a subset) and cumulative GPU time (elapsedMs) plus cost figures (cloudValue, "
            + "electricityCost, savings, actualCloudCost, cost) computed at READ time from the CURRENTLY configured "
            + "pricing (per-model pricing: paid-cloud targets — the Cloud pseudo-target AND the configured "
            + "Location=Cloud / OpenAI cloud targets — are valued at each called model's own price, while "
            + "local/remote compute nodes — incl. self-hosted OpenAI-compatible (Local/Remote) nodes — are "
            + "valued at the CloudOverflow:DefaultModel cloud-value baseline; cached-token pricing + "
            + "electricity subtraction; 4-decimal rounding, never clamped). cloudValue is the all-cloud "
            + "BASELINE (every token — local and cloud — valued at cloud rates); actualCloudCost is the "
            + "paid-cloud SPEND (Σ the per-model-priced token values of every paid-cloud target, incl. the "
            + "Cloud pseudo-target; 0.0 when none was used); cost = actualCloudCost + electricityCost — the "
            + "session's total actual spend (cloud spend + local power), a distinct figure from the "
            + "savings-vs-baseline savings. A pricing change re-prices every stored session immediately. "
            + "When no pricing source is usable (no global token price rate AND no per-model pricing "
            + "service registered / nothing to resolve) the currency/cloudValue/electricityCost/savings/"
            + "actualCloudCost/cost fields are omitted (token totals are always "
            + "present). The store is a bounded LRU (OllamaRouter:SessionUsageMaxSessions, default 1000, "
            + "live) that is best-effort persisted to session-usage.json in the state directory (throttled ~30 s "
            + "background write plus a flush on graceful shutdown); raw counters only — the cost figures "
            + "stay computed at read time, so pricing changes re-price persisted sessions immediately. "
            + "Requests without a session ID are never stored; failed requests "
            + "contribute nothing; successful completions without daemon-reported usage contribute elapsed "
            + "time only. Read-only — no key required in default mode.");
        app.MapGet("/api/router/monitor/sessions/{*sessionId}", (ISessionUsageStore store, IOptionsMonitor<OllamaRouterOptions> options, string sessionId, IServiceProvider serviceProvider) =>
        {
            sessionId = Uri.UnescapeDataString(sessionId).TrimStart('/');
            // Task #178: resolved via IServiceProvider (null-tolerant; see the list handler).
            var modelPricing = serviceProvider.GetService<IModelPricingService>();
            var opt = options.CurrentValue;
            var snapshot = store.TryGetSession(sessionId);
            if (snapshot is null)
            {
                return Results.Json(
                    new OllamaErrorResponse($"session not found: {sessionId}"),
                    OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
                    statusCode: StatusCodes.Status404NotFound);
            }

            var detail = BuildSessionDetail(snapshot, opt, modelPricing);
            return Results.Json(detail, OllamaRouterJsonSerializerContext.Default.RouterSessionUsageDetailResponse);
        })
        .WithName("GetRouterSessionUsageDetail")
        .WithTags("Session Usage & Savings")
        .WithSummary("One session's usage totals plus per-target price/savings breakdown.")
        .WithDescription("Registered as the catch-all GET /api/router/monitor/sessions/{*sessionId} route "
             + "so session IDs containing slashes work (the segment is unescaped and trimmed of the leading "
             + "'/'; lookup is case-insensitive). Returns the session's accumulated token totals and cost "
             + "figures (computed at read time from the currently configured pricing through the SHARED monitor "
             + "cost math — see GetRouterSessionUsageList for the cost semantics, including the top-level "
             + "session-level actualCloudCost — the PAID-CLOUD spend: Σ the per-model-priced token values of "
             + "the Cloud pseudo-target AND the configured Location=Cloud / OpenAI cloud targets, 0.0 when none "
             + "was used — and cost = actualCloudCost + electricityCost, the total actual spend) "
             + "at the top level (actualCloudCost/cost are NOT on the per-target rows) plus the per-target "
             + "breakdown (per-row tokens, elapsedMs, cloudValue, electricityCost, savings; configured "
             + "fleet order, Cloud last, historical since-renamed/removed targets appended after; rows for "
             + "paid-cloud targets carry electricityCost 0 and savings 0 with cloudValue = the ACTUAL paid "
             + "cost at each called model's own price, and rows for local/remote compute nodes — incl. "
             + "self-hosted OpenAI-compatible (Local/Remote) nodes — are savings-earning: cloud value at the "
             + "CloudOverflow:DefaultModel baseline minus electricity). Unknown/absent session → 404 "
             + "OllamaErrorResponse. Read-only — no key required in default mode.");
        return app;
        }

        // The configured currency symbol, or null when NO pricing source is usable (Q3 = A: the
        // cost fields — and the currency alongside them — are omitted on the wire). Task #178 (D2):
        // with a registered pricing service the gate is HasUsablePricing (the embedded Ollama Cloud
        // baseline ships with the product, so a missing global rate no longer hides the section);
        // without one (minimal test hosts) the legacy global gate applies.
        private static string? CurrencyOf(OllamaRouterOptions opt, IModelPricingService? modelPricing)
        {
        var available = modelPricing is not null ? modelPricing.HasUsablePricing : opt.Pricing is { IsConfigured: true };
        return available ? (opt.Pricing?.Currency ?? "$") : null;
        }

    // Builds the list-row / top-level fields of one snapshot from its raw per-target
    // counters. The session totals are ALWAYS the sums over the per-target map (single source
    // of truth) and the cost math reuses the SHARED monitor helper
    // (MonitorEndpointsExtensions.ComputeTargetCost): per-target values rounded first, totals
    // rounded last, never clamped — the session figures equal the monitor's for identical
    // inputs by construction.
    private static RouterSessionUsageItem ToSessionItem(
        SessionUsageSnapshot snapshot,
        OllamaRouterOptions opt,
        string? currency,
        IModelPricingService? modelPricing)
    {
        var perTarget = ComputePerTarget(snapshot, opt, currency, modelPricing);

        int requests = 0, input = 0, cached = 0, output = 0;
        var elapsedMs = 0.0;
        double cloudValue = 0.0, electricity = 0.0, savings = 0.0;
        var actualCloudCost = 0.0;
        foreach (var (target, cost) in perTarget)
        {
            requests += cost.Totals.Requests;
            input += cost.Totals.InputTokens;
            cached += cost.Totals.CachedInputTokens;
            output += cost.Totals.OutputTokens;
            elapsedMs += cost.Totals.ElapsedMilliseconds;
            if (cost.CloudValue is { } value && cost.ElectricityCost is { } powerCost && cost.Savings is { } saved)
            {
                // cloudValue includes every row (paid cloud's ACTUAL spend + local/remote
                // baseline value); the electricity/savings sums include only non-paid-cloud
                // rows (paid cloud carries 0/0 — same as the Cloud row always did).
                cloudValue += value;
                electricity += powerCost;
                savings += saved;
                // Task #178: actualCloudCost = Σ the per-model-priced token values of every
                // PAID CLOUD target (Cloud pseudo-target + configured Location=Cloud / OpenAI
                // cloud targets; 0.0 when the session never used one), rounded LAST from the
                // 4-dec per-target values (A8 step 5).
                if (cost.IsPaidCloud)
                {
                    actualCloudCost += value;
                }
            }
        }

        return new RouterSessionUsageItem(
            snapshot.SessionId,
            requests,
            input,
            cached,
            output,
            elapsedMs,
            snapshot.LastSeenUtc,
            currency is null ? null : Math.Round(cloudValue, 4),
            currency is null ? null : Math.Round(electricity, 4),
            currency is null ? null : Math.Round(savings, 4),
            currency is null ? null : Math.Round(actualCloudCost, 4),
            currency is null ? null : Math.Round(actualCloudCost + electricity, 4));
    }

    private static RouterSessionUsageDetailResponse BuildSessionDetail(
        SessionUsageSnapshot snapshot,
        OllamaRouterOptions opt,
        IModelPricingService? modelPricing)
    {
        var currency = CurrencyOf(opt, modelPricing);
        var perTarget = ComputePerTarget(snapshot, opt, currency, modelPricing);

        // Row order: configured fleet order (options.GetEffectiveTargets()), Cloud last, any
        // historical (since-renamed/removed) targets appended after.
        var effectiveTargets = opt.GetEffectiveTargets();
        var remaining = new HashSet<RoutingTarget>(perTarget.Keys);
        var ordered = new List<(RoutingTarget Target, SessionTargetCost Cost)>();
        foreach (var target in effectiveTargets)
        {
            var routingTarget = (RoutingTarget)target.Name!;
            if (remaining.Remove(routingTarget))
            {
                ordered.Add((routingTarget, perTarget[routingTarget]));
            }
        }

        if (remaining.Remove(RoutingTarget.Cloud))
        {
            ordered.Add((RoutingTarget.Cloud, perTarget[RoutingTarget.Cloud]));
        }

        foreach (var target in remaining)
        {
            ordered.Add((target, perTarget[target]));
        }

        var item = ToSessionItem(snapshot, opt, currency, modelPricing);
        var rows = ordered.Select(p => new RouterSessionUsageTargetItem(
            p.Target.Value,
            p.Cost.Totals.Requests,
            p.Cost.Totals.InputTokens,
            p.Cost.Totals.CachedInputTokens,
            p.Cost.Totals.OutputTokens,
            p.Cost.Totals.ElapsedMilliseconds,
            p.Cost.CloudValue,
            p.Cost.ElectricityCost,
            p.Cost.Savings)).ToList();

        return new RouterSessionUsageDetailResponse(
            currency,
            snapshot.SessionId,
            item.Requests,
            item.InputTokens,
            item.CachedInputTokens,
            item.OutputTokens,
            item.ElapsedMs,
            snapshot.LastSeenUtc,
            item.CloudValue,
            item.ElectricityCost,
            item.Savings,
            item.ActualCloudCost,
            item.Cost,
            rows);
    }

    // Computes the per-target cost figures for one snapshot with the CURRENT effective
    // pricing (all cost fields null when no pricing source is usable — Q3 = A). Task #178:
    // the per-model breakdown (ByTargetModel) is fed through the SHARED monitor helper
    // (ComputeTargetCost — the same per-target computation the monitor uses, so the figures
    // match by construction); snapshots without a breakdown (test mocks) fall back to the
    // target totals under the ModelUsage.FallbackKey key.
    private static Dictionary<RoutingTarget, SessionTargetCost> ComputePerTarget(
        SessionUsageSnapshot snapshot,
        OllamaRouterOptions opt,
        string? currency,
        IModelPricingService? modelPricing)
    {
        var byTarget = snapshot.ByTarget;
        var result = new Dictionary<RoutingTarget, SessionTargetCost>(byTarget.Count);
        if (currency is null)
        {
            foreach (var (target, totals) in byTarget)
            {
                result[target] = new SessionTargetCost(totals, null, null, null, false);
            }
            return result;
        }

        var effectiveTargets = opt.GetEffectiveTargets();
        foreach (var (target, totals) in byTarget)
        {
            // Reuse the monitor math on an equivalently-shaped per-model usage record (the
            // same raw counters) so the session cost figures equal the monitor's for identical
            // inputs by construction (no second implementation).
            MonitorEndpointsExtensions.TargetModelUsage usage;
            if (snapshot.ByTargetModel is { } byModel && byModel.TryGetValue(target, out var models))
            {
                usage = new MonitorEndpointsExtensions.TargetModelUsage(models.ToDictionary(
                    pair => pair.Key, pair => MonitorEndpointsExtensions.ModelUsageCounters.From(pair.Value)));
            }
            else
            {
                usage = new MonitorEndpointsExtensions.TargetModelUsage(new Dictionary<string, MonitorEndpointsExtensions.ModelUsageCounters>(1)
                {
                    [ModelUsage.FallbackKey] = MonitorEndpointsExtensions.ModelUsageCounters.From(totals)
                });
            }

            var cost = MonitorEndpointsExtensions.ComputeTargetCost(target, usage, effectiveTargets, opt.Pricing, modelPricing);
            result[target] = new SessionTargetCost(totals, cost.CloudValue, cost.ElectricityCost, cost.Savings, cost.IsPaidCloud);
        }
        return result;
    }

    /// <summary>One per-target row: the raw counters, its (nullable) cost figures, and whether the
    /// target is PAID CLOUD (task #178: its cloudValue is the actual paid spend, with
    /// electricityCost/savings = 0 — the same row shape the Cloud row always had).</summary>
    private readonly record struct SessionTargetCost(
        SessionUsageTotals Totals, double? CloudValue, double? ElectricityCost, double? Savings, bool IsPaidCloud);
}
