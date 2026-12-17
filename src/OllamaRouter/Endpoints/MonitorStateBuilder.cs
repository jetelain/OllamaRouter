using Microsoft.Extensions.Options;
using OllamaRouter.Endpoints.RouterApi.Shared;
using OllamaRouter.Endpoints.RouterApi.Wallets;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Preload;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Wallets;

namespace OllamaRouter.Endpoints;

public static partial class MonitorEndpointsExtensions
{
    public static async Task<MonitorStateResponse> BuildMonitorStateResponseAsync(
        IActivityMonitorService activityMonitor,
        IActivityStatisticsService activityStatistics,
        IOptionsMonitor<OllamaRouterOptions> options,
        ITargetAvailabilityService targetAvailability,
        IModelCatalogCacheService modelCatalogCache,
        CancellationToken cancellationToken = default,
        bool includeOverhead = true,
        ITargetLivenessService? liveness = null,
        ITargetExecutionTracker? executionTracker = null,
        IFleetHardwareService? fleetHardware = null,
        ITargetFailureStreakService? streakService = null,
        IModelPricingService? modelPricing = null,
        IAgentWalletService? agentWallet = null)
    {
        var snapshot = activityMonitor.GetSnapshot();
        var statistics = activityStatistics.GetSnapshot();
        var now = DateTimeOffset.UtcNow;
        var cloudEnabled = options.CurrentValue.IsCloudOverflowConfigured();
        var targets = targetAvailability.GetSnapshot();

        var effectiveTargets = options.CurrentValue.GetEffectiveTargets();
        var livenessEntries = liveness?.GetEntries();

        // Task #95 (failure-streak observability): the per-row circuit-breaker read model is
        // composed via the shared FailureStreakWire helper (single source of truth with the
        // fleet / cartography builders); a null streak service degrades to the
        // 0/"Closed"/omitted defaults on every row.
        var routerOptions = options.CurrentValue;

        // Ordered fleet list: configured targets first (configuration order), Cloud always last.
        // (Invalid Targets entries were already warned about at startup; this read-only path
        // uses the default no-logger overload to avoid repeated warnings on every request.)
        var fleet = new List<MonitorFleetTargetItem>(effectiveTargets.Count + 1);
        var periodByName = new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in effectiveTargets)
        {
            var name = target.Name!;
            var enabled = targets.Flags.TryGetValue((RoutingTarget)name, out var targetEnabled) ? targetEnabled : true;

            // Liveness: prefer the raw (non-TTL) liveness state machine; fall back to the
            // catalog-based check when the liveness service is not registered.
            string livenessText;
            if (livenessEntries is { } entries && entries.TryGetValue((RoutingTarget)name, out var entry))
            {
                livenessText = entry.State switch
                {
                    TargetLivenessState.Online => "Online",
                    TargetLivenessState.Offline => "Offline",
                    _ => "Probing"
                };
            }
            else
            {
                livenessText = !string.IsNullOrWhiteSpace(target.Url) &&
                               await modelCatalogCache.HasAnyModelsAsync(target.Url, cancellationToken)
                    ? "Online"
                    : "Offline";
            }

            var executionState = executionTracker?.GetState((RoutingTarget)name);
            // The ACTIVE model entry is the FIRST loaded model; it drives BOTH the ActiveModel
            // name and the actual context value so the two columns can never disagree rows.
            var activeModelEntry = executionState?.LoadedModels.FirstOrDefault();
            var activeModel = activeModelEntry?.Name;
            var inFlight = executionState?.InFlightRequests ?? 0;

            // Task #45 (residency visibility): the FULL resident model list (tracker order,
            // [] when idle) and the best-effort daemon-observed keep-alive of the FIRST resident
            // model (null → omitted); snapshot-only reads, no new HTTP calls. Plus the
            // CONFIGURED (router-owned) effective preload policy + source (shared resolver).
            var residentModels = executionState?.LoadedModels is { } loaded
                ? loaded.Select(m => m.Name).ToArray()
                : [];
            var preloadResolution = PreloadKeepAlivePolicy.ResolvePreloadKeepAlive(target, options.CurrentValue, fleetHardware);

            var effectiveVram = target.GetEffectiveMaxVramMB(fleetHardware);
            var hardwareProfile = effectiveVram.HasValue
                ? (effectiveVram.Value > 1024 ? $"{Math.Round(effectiveVram.Value / 1024.0)} GB" : $"{effectiveVram.Value} MB")
                : "-";

            // Task #95: the failure-streak read model (streak / wire circuit state / remaining
            // cooldown seconds; degraded defaults when the streak service is not registered).
            var (streak, circuitState, cooldownRemainingSeconds) = FailureStreakWire.Describe(
                streakService, (RoutingTarget)name, routerOptions.MaxConsecutiveFailures,
                routerOptions.FailureStreakCooldownSeconds);

            // Append the configured speed factor to the HW cell (e.g. "16gb,2.0x") only when it
            // is above the fleet baseline (1.0); the TUI HW column is 9-wide to hold "16gb,2.0x".
            var effectiveSpeedFactor = target.GetEffectiveSpeedFactor();
            if (effectiveSpeedFactor > 1.0)
            {
                hardwareProfile = $"{hardwareProfile},{effectiveSpeedFactor.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture)}x";
            }

            fleet.Add(new MonitorFleetTargetItem(
                Name: name,
                Url: target.Url,
                Enabled: enabled,
                Liveness: livenessText,
                ActiveModel: activeModel,
                InFlightRequests: inFlight,
                HardwareProfile: hardwareProfile,
                ContextAllocation: FormatActualContext(activeModelEntry?.ContextLength),
                Location: TargetLocationClassifier.ToWireValue(TargetLocationClassifier.Classify(target)),
                ResidentModels: residentModels,
                KeepAliveSeconds: preloadResolution.Seconds,
                KeepAliveSource: preloadResolution.Source,
                ActiveKeepAliveSeconds: activeModelEntry?.KeepAliveSeconds,
                // Task #95: the circuit-breaker read model of the target's failure streak
                // (FailureStreakWire = the single source of truth shared by fleet / cartography /
                // monitor).
                FailureStreak: streak,
                CircuitState: circuitState,
                CooldownRemainingSeconds: cooldownRemainingSeconds));

            periodByName[name] = statistics.Last7Days.GetValueOrDefault((RoutingTarget)name) ?? new ActivityStatisticsTotals(0, 0, 0);
        }

        // The Cloud pseudo-target is never probed/tracked: it is "Online" iff cloud is enabled,
        // never has a loaded model or in-flight requests, and never has a daemon-reported context.
        var cloudFlag = targets.Flags.TryGetValue(RoutingTarget.Cloud, out var cloudEnabledFlag) ? cloudEnabledFlag : cloudEnabled;
        fleet.Add(new MonitorFleetTargetItem(
            Name: RoutingTarget.Cloud.Value,
            Url: null,
            Enabled: cloudFlag,
            Liveness: cloudEnabled ? "Online" : "Offline",
            ActiveModel: null,
            InFlightRequests: 0,
            HardwareProfile: null,
            ContextAllocation: "-",
            Location: TargetLocationClassifier.ToWireValue(TargetLocation.Cloud),
            ResidentModels: [], // Cloud never hosts models (no policy, no observed keep-alive).
            KeepAliveSeconds: null,
            KeepAliveSource: null,
            ActiveKeepAliveSeconds: null));
        periodByName[RoutingTarget.Cloud.Value] = statistics.Last7Days.GetValueOrDefault(RoutingTarget.Cloud) ?? new ActivityStatisticsTotals(0, 0, 0);

        var todayByName = new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in periodByName.Keys)
        {
            todayByName[name] = statistics.Today.GetValueOrDefault((RoutingTarget)name) ?? new ActivityStatisticsTotals(0, 0, 0);
        }
        todayByName["total"] = statistics.TodayTotal;
        periodByName["total"] = statistics.Last7DaysTotal;

        // Task #178: per-model cost math — the usage map is built from the snapshot's
        // per-model breakdowns when the producer populates them (the real statistics
        // service does), falling back to the target totals under the FallbackKey for
        // snapshot producers that do not (e.g. test mocks).
        var perModelUsage = new Dictionary<RoutingTarget, TargetModelUsage>(statistics.Last7Days.Count);
        foreach (var (target, totals) in statistics.Last7Days)
        {
            if (statistics.Last7DaysByModel is { } byModel && byModel.TryGetValue(target, out var models))
            {
                perModelUsage[target] = new TargetModelUsage(models.ToDictionary(
                    pair => pair.Key, pair => ModelUsageCounters.From(pair.Value)));
            }
            else
            {
                perModelUsage[target] = new TargetModelUsage(
                    new Dictionary<string, ModelUsageCounters>(1) { [ModelUsage.FallbackKey] = ModelUsageCounters.From(totals) });
            }
        }

        // Task #204: the Virtual Wallet summary block — present ONLY when at least one agent
        // has an EFFECTIVE policy (explicit or "*" wildcard-resolved). Each row is mapped
        // through the SAME RouterWalletEndpoints.ToWalletItem projection (single source of the
        // wire vocabulary: ok/warn/blocked status strings + 4-decimal USD rounding); unlimited
        // agents are excluded (no gate, no telemetry to show).
        IReadOnlyList<MonitorAgentWalletRow>? wallets = null;
        if (agentWallet is { } walletService)
        {
            var walletRows = walletService.GetAllStatuses()
                .Select(RouterWalletEndpoints.ToWalletItem)
                .Where(item => item.Status != "unlimited")
                .Select(item => new MonitorAgentWalletRow(
                    item.AgentId,
                    item.Status,
                    item.Policy?.Enforcement ?? "warn",
                    item.Policy?.GlobalLimitUsd,
                    item.Policy?.WindowLimitUsd,
                    item.Policy?.WindowDays,
                    item.CloudSpendUsd,
                    item.RemainingUsd))
                .ToList();
            wallets = walletRows.Count > 0 ? walletRows : null;
        }

        return new MonitorStateResponse(
            cloudEnabled,
            fleet,
            new MonitorStatisticsStatus(todayByName, periodByName),
            snapshot.InProgressRequests.Select(r => new MonitorInProgressItem(
                r.Target.ToString(),
                r.Model,
                r.EstimatedPromptTokens,
                (now - r.StartedAt).TotalMilliseconds,
                r.ReasoningEffort,
                r.SessionId,
                r.AgentId)).ToList(),
            snapshot.RecentRequests.Select(r => new MonitorRecentRequestItem(
                r.Timestamp,
                r.Target.ToString(),
                r.Model,
                r.EstimatedPromptTokens,
                r.ActualPromptTokens,
                r.ActualResponseTokens,
                r.ElapsedMilliseconds,
                r.StatusCode,
                r.Success,
                r.RawPromptTokens,
                r.ReasoningEffort,
                r.SessionId,
                r.AgentId,
                r.CachedInputTokens)).ToList(),
            CalculateCostStatus(perModelUsage, options.CurrentValue.Pricing, effectiveTargets, modelPricing),
            includeOverhead
                ? CalculateOverheadStatus(snapshot.RecentRequests, options.CurrentValue.TokenEstimationOverheadFactor, options.CurrentValue.TokenEstimator)
                : null,
            wallets);
    }

    /// <summary>
    /// Renders the active model's daemon-reported context size in compact token format:
    /// < 1,000 → raw integer (e.g. "512"); < 1,000,000 → nearest whole k (e.g. 4,096 → "4k",
    /// 32,768 → "33k"); ≥ 1,000,000 → 1-decimal M (e.g. 1,310,720 → "1.3M"). InvariantCulture.
    /// Null (no model loaded, or the daemon did not report context_length) → "-" — the lease
    /// allocation is intentionally NOT used as a fallback.
    /// </summary>
    private static string FormatActualContext(int? tokens)
    {
        if (tokens is null or <= 0)
        {
            return "-";
        }

        var v = tokens.Value;

        if (v >= 1_000_000)
        {
            return (v / 1_000_000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "M";
        }
        if (v >= 1_000)
        {
            return Math.Round(v / 1000.0, 0, MidpointRounding.AwayFromZero).ToString(System.Globalization.CultureInfo.InvariantCulture) + "k";
        }
        return v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Legacy per-target overload of the monitor cost status (task #178: now a THIN ADAPTER —
    /// zero logic duplication). Wraps every target total in a single
    /// <see cref="ModelUsage.FallbackKey"/> model bucket and delegates to the per-model
    /// <see cref="CalculateCostStatus(IReadOnlyDictionary{RoutingTarget, TargetModelUsage}, PricingOptions?, IReadOnlyList{OllamaTargetOptions}?, IModelPricingService?)"/>
    /// with a null pricing service, so the math is byte-identical to the pre-#178 behavior
    /// (every non-Cloud target valued at the global effective rates, the Cloud pseudo-target at
    /// the global effective rates) for every existing caller/test. New production code paths
    /// call the per-model overload directly.
    /// </summary>
    /// <param name="last7Days">Per-target token + GPU-time statistics of the last 7 days.</param>
    /// <param name="pricing">The live pricing options (rates, currency, electricity price,
    /// default node power).</param>
    /// <param name="targets">
    /// Optional effective fleet target list (name-matched case-insensitively for the
    /// per-target <c>PowerWatts</c> override). Null (unit-test callers) ⇒ the electricity term
    /// resolves against the pricing default / the 150 W fallback only (0 when there is no
    /// elapsed time).
    /// </param>
    public static MonitorCostStatus? CalculateCostStatus(
        IReadOnlyDictionary<RoutingTarget, ActivityStatisticsTotals> last7Days,
        PricingOptions? pricing,
        IReadOnlyList<OllamaTargetOptions>? targets = null)
        => CalculateCostStatus(
            last7Days.ToDictionary(
                pair => pair.Key,
                pair => new TargetModelUsage(new Dictionary<string, ModelUsageCounters>(1)
                {
                    [ModelUsage.FallbackKey] = ModelUsageCounters.From(pair.Value)
                })),
            pricing, targets, null);

    /// <summary>
    /// Calculates the monitor cost status from PER-MODEL usage (task #178 — the single source
    /// of truth for BOTH the monitor and the session cost figures; the session endpoints call
    /// <see cref="ComputeTargetCost"/> directly on equivalently-shaped records). Classification
    /// (maintainer D1, location-gated): a target is PAID CLOUD iff it is the Cloud pseudo-target
    /// or the name-matched configured target whose
    /// <see cref="TargetLocationClassifier.Classify(OllamaTargetOptions?)"/> is
    /// <see cref="TargetLocation.Cloud"/> — a self-hosted OpenAI-compatible node (Local/Remote
    /// location) stays a savings-earning compute node.
    /// <list type="bullet">
    /// <item>PAID CLOUD targets: each of their models is valued at its OWN resolved rates
    /// (Cloud pseudo-target: the target-agnostic <see cref="IModelPricingService.ResolveModel(string?, string?)"/>
    /// cascade; configured targets: the full target-scoped cascade incl. discovered
    /// <c>/models</c> pricing); <c>electricityCost = 0</c>, <c>savings = 0</c>; the per-target
    /// 4-decimal token value goes to <see cref="MonitorCostStatus.PerTargetCloudCost"/> and is
    /// summed into <see cref="MonitorCostStatus.CloudOverflowCost"/> (broadened semantics: the
    /// total actual paid-cloud spend, rounded last).</item>
    /// <item>NON-PAYED (local/remote) targets: every model is valued at the SAME cloud-value
    /// baseline — <see cref="IModelPricingService.ResolveCloudBaseline"/>(<c>CloudOverflow.DefaultModel</c>
    /// pricing, falling back to the global rates when the default model is unset/unpriced);
    /// savings = the baseline token value MINUS the target's electricity cost
    /// <c>(elapsedMs / 3_600_000) × (watts / 1000) × ElectricityPricePerKwh</c> with the
    /// per-target wattage resolution chain (target <c>PowerWatts</c> override →
    /// <c>Pricing:DefaultNodePowerWatts</c> → 150 W) and the effective electricity price
    /// (explicit <c>ElectricityPricePerKwh</c> → 0.20). Non-paid targets are excluded from
    /// <see cref="MonitorCostStatus.PerTargetCloudCost"/>, like the Cloud row was from the
    /// savings maps.</item>
    /// </list>
    /// Rounding contract (4-decimal everywhere, totals rounded LAST — monitor and session
    /// figures are equal for identical inputs BY CONSTRUCTION):
    /// (1) per-model cell = RAW <see cref="TokenCostCore"/>(unrounded); (2) per-target
    /// <c>cloudValue = round(Σ raw per-model, 4)</c>; (3) per-target electricity via
    /// <see cref="ElectricityCost"/>(4-dec); (4) per-target
    /// <c>savings = round(cloudValue − electricity, 4)</c> (NEVER clamped — negative savings
    /// are reported as-is); (5) <c>EstimatedSavings = round(Σ savings, 4)</c>,
    /// <c>ElectricityCost = round(Σ electricity, 4)</c> and
    /// <c>CloudOverflowCost = round(Σ paid-cloud cloudValue, 4)</c> each from the 4-dec
    /// per-target values.
    /// Availability gate (task #178 D2): returns null (cost section hidden) unless
    /// <see cref="IModelPricingService.HasUsablePricing"/> when a pricing service is supplied
    /// (the embedded Ollama Cloud baseline ships with the product, so the cost section surfaces
    /// even without a global token price rate), falling back to the legacy
    /// <see cref="PricingOptions.IsConfigured"/> gate when it is not (a null pricing service —
    /// minimal test hosts — also means the math is the legacy global-rate math).
    /// </summary>
    /// <param name="usage">Per-target per-model raw counters of the last 7 days (targets appear
    /// only when they carry ≥1 model entry; a missing Cloud entry prices at zero).</param>
    /// <param name="pricing">The live pricing options (currency, electricity price, default node
    /// power, global fallback rates). Null-tolerant (empty defaults).</param>
    /// <param name="targets">
    /// Optional effective fleet target list (name-matched case-insensitively: the paid-cloud
    /// location classification, the <c>PowerWatts</c> override and the target-scoped pricing
    /// cascade). Null ⇒ only the Cloud pseudo-target is paid cloud and the electricity term
    /// resolves against the pricing default / the 150 W fallback.
    /// </param>
    /// <param name="modelPricing">
    /// Optional per-model pricing service (per-model rates + <see cref="IModelPricingService.HasUsablePricing"/>
    /// gate). Null (legacy adapter / minimal test hosts) ⇒ the pre-#178 math: every model bucket
    /// priced at the global <see cref="EffectiveRates"/>(byte-identical to today).
    /// </param>
    internal static MonitorCostStatus? CalculateCostStatus(
        IReadOnlyDictionary<RoutingTarget, TargetModelUsage> usage,
        PricingOptions? pricing,
        IReadOnlyList<OllamaTargetOptions>? targets = null,
        IModelPricingService? modelPricing = null)
    {
        var effectivePricing = pricing ?? new PricingOptions();
        if (modelPricing is not null ? !modelPricing.HasUsablePricing : !effectivePricing.IsConfigured)
        {
            return null;
        }

        var perTargetSavings = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var perTargetElectricityCost = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var perTargetCloudCost = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var actualSavings = 0.0;
        var electricityCost = 0.0;
        var paidCloudCost = 0.0;
        foreach (var (target, targetUsage) in usage)
        {
            var cost = ComputeTargetCost(target, targetUsage, targets, pricing, modelPricing);
            if (cost.IsPaidCloud)
            {
                // Paid cloud (D1): excluded from the savings/electricity maps (same exclusion
                // the Cloud pseudo-target has always had); its 4-decimal token value is the
                // per-target home of the "actual cloud spend" on the monitor (D3).
                perTargetCloudCost[target.Value] = cost.CloudValue;
                paidCloudCost += cost.CloudValue;
            }
            else
            {
                perTargetSavings[target.Value] = cost.Savings;
                perTargetElectricityCost[target.Value] = cost.ElectricityCost;
                actualSavings += cost.Savings;
                electricityCost += cost.ElectricityCost;
            }
        }

        return new MonitorCostStatus(
            effectivePricing.Currency,
            Math.Round(actualSavings, 4),
            Math.Round(paidCloudCost, 4),
            perTargetSavings,
            Math.Round(electricityCost, 4),
            perTargetElectricityCost,
            perTargetCloudCost);
    }

    /// <summary>
    /// Raw per-model counters (task #178) — the same counter shape as
    /// <see cref="ActivityStatisticsTotals"/>(/ <see cref="SessionUsageTotals"/>) for one model
    /// of one target. <see cref="ElapsedMilliseconds"/> is <c>long</c> end-to-end (the
    /// <see cref="ActivityStatisticsTotals.ElapsedMilliseconds"/>(double) source is cast; the
    /// counters are whole milliseconds by construction).
    /// </summary>
    internal readonly record struct ModelUsageCounters(
        int Requests,
        int InputTokens,
        int CachedInputTokens,
        int OutputTokens,
        long ElapsedMilliseconds)
    {
        /// <summary>Adapter from the daily-statistics totals shape (double elapsed → long).</summary>
        internal static ModelUsageCounters From(ActivityStatisticsTotals totals) =>
            new(totals.Requests, totals.InputTokens, totals.CachedInputTokens, totals.OutputTokens, (long)totals.ElapsedMilliseconds);

        /// <summary>Adapter from the session-store totals shape (already long elapsed).</summary>
        internal static ModelUsageCounters From(SessionUsageTotals totals) =>
            new(totals.Requests, totals.InputTokens, totals.CachedInputTokens, totals.OutputTokens, totals.ElapsedMilliseconds);

        /// <summary>Adapter from the per-agent daily statistics totals shape (task #179; already long elapsed).</summary>
        internal static ModelUsageCounters From(AgentUsageTotals totals) =>
            new(totals.Requests, totals.InputTokens, totals.CachedInputTokens, totals.OutputTokens, totals.ElapsedMilliseconds);
    }

    /// <summary>
    /// One target's per-model raw-counter breakdown (task #178): model name → counters. The
    /// model keys are the RAW trimmed names as recorded by the stores (the
    /// <see cref="ModelUsage.FallbackKey"/> bucket for legacy model-less data / empty names); the
    /// pricing lookups normalize + match case-insensitively, so both casings of the same model
    /// price identically.
    /// </summary>
    internal readonly record struct TargetModelUsage(IReadOnlyDictionary<string, ModelUsageCounters> ByModel);

    /// <summary>
    /// LOCATION-GATED paid-cloud classification (task #178, maintainer D1 — the single source
    /// of the rule): paid cloud ⟺ <paramref name="target"/> is the Cloud pseudo-target OR the
    /// name-matched (case-insensitive <c>OllamaTargetOptions.Name</c>) configured target's
    /// <see cref="TargetLocationClassifier.Classify(OllamaTargetOptions?)"/> returns
    /// <see cref="TargetLocation.Cloud"/>. Consequences: a self-hosted OpenAI-compatible node
    /// (<c>Type = TargetType.OpenAI</c> with a loopback/LAN URL, e.g. LM Studio) is a
    /// savings-earning compute node; OpenRouter-style public-URL providers classify Cloud and
    /// ARE paid cloud; a statistics target ABSENT from the configured fleet (renamed/removed,
    /// or <paramref name="targets"/> null) cannot be classified and is NOT paid cloud (it gets
    /// savings treatment with the default wattage, exactly like the absent-target behavior of
    /// <see cref="ResolvePowerWatts"/>(never clamped, never throws).
    /// </summary>
    internal static bool IsPaidCloudTarget(RoutingTarget target, IReadOnlyList<OllamaTargetOptions>? targets)
    {
        if (target == RoutingTarget.Cloud)
        {
            return true;
        }

        if (targets is null)
        {
            return false;
        }

        var match = targets.FirstOrDefault(t => string.Equals(t.Name, target.Value, StringComparison.OrdinalIgnoreCase));
        return match is not null && TargetLocationClassifier.Classify(match) == TargetLocation.Cloud;
    }

    /// <summary>
    /// One target's cost figures (task #178): the 4-decimal-rounded
    /// <see cref="CloudValue"/>(baseline value for local/remote nodes, ACTUAL paid spend for
    /// paid-cloud targets), <see cref="ElectricityCost"/>(0 for paid cloud) and
    /// <see cref="Savings"/>(0 for paid cloud; never clamped otherwise). All three figures are
    /// already 4-decimal-rounded (rounding contract A8, steps 2–4).
    /// </summary>
    internal readonly record struct TargetCost(
        bool IsPaidCloud,
        double CloudValue,
        double ElectricityCost,
        double Savings);

    /// <summary>
    /// THE shared per-target cost computation used by BOTH the monitor
    /// (<see cref="CalculateCostStatus(IReadOnlyDictionary{RoutingTarget, TargetModelUsage}, PricingOptions?, IReadOnlyList{OllamaTargetOptions}?, IModelPricingService?)"/>)
    /// and the session endpoints (monitor↔session consistency by construction):
    /// </list type="number">
    /// <item>Paid cloud: each model priced via
    /// <see cref="IModelPricingService.ResolveModel(string?, string?)"/> (Cloud pseudo-target ⇒
    /// target-agnostic cascade with a null target; configured targets ⇒ the full target-scoped
    /// cascade incl. discovered <c>/models</c> pricing); local/remote: EVERY model priced at
    /// the SAME <see cref="IModelPricingService.ResolveCloudBaseline"/>(the cloud value of
    /// <c>CloudOverflow.DefaultModel</c>, falling back to the global rates when unset/unpriced).
    /// Without a pricing service (<c>modelPricing == null</c>) every model prices at the global
    /// <see cref="EffectiveRates"/>(pre-#178 math, byte-identical).</item>
    /// <item>Raw per-model cells sum to the per-target
    /// <c>cloudValue = round(Σ, 4)</c> (never rounded per model).</item>
    /// <item>Paid cloud ⇒ (true, cloudValue, 0, 0); otherwise electricity via the unchanged
    /// <see cref="ElectricityCost"/>(<see cref="ResolvePowerWatts"/>) chain and
    /// <c>savings = round(cloudValue − electricity, 4)</c> (never clamped).</item>
    /// Null-safe: a null <paramref name="pricing"/> uses empty pricing defaults (never throws).
    /// </summary>
    internal static TargetCost ComputeTargetCost(
        RoutingTarget target,
        TargetModelUsage usage,
        IReadOnlyList<OllamaTargetOptions>? targets,
        PricingOptions? pricing,
        IModelPricingService? modelPricing)
        => ComputeTargetCostDetailed(target, usage, targets, pricing, modelPricing).Cost;

    /// <summary>
    /// One model's RAW (unrounded) cloud value inside a target (task #204): the per-model
    /// contribution to the target's <c>Σ raw</c> under the target's rate resolution cascade.
    /// The wire convention (4-decimal rounding, null when no pricing source is usable) is the
    /// CALLER's concern — this is the raw cell value.
    /// </summary>
    /// <param name="Model">The stored model key (same key as the <see cref="TargetModelUsage"/> entry).</param>
    /// <param name="RawCloudValue">The unrounded per-1M-token valuation of the model's counters.</param>
    internal readonly record struct ModelCloudValue(string Model, double RawCloudValue);

    /// <summary>
    /// The full per-target cost computation result (task #204): the (unchanged)
    /// <see cref="TargetCost"/> PLUS the RAW per-model cloud values in
    /// <see cref="TargetModelUsage.ByModel"/> iteration order (the wire rounds each value to
    /// 4 decimals individually — their sum may differ from the target's
    /// <c>round(Σ raw, 4)</c> by ≤ 0.0001 per model).
    /// </summary>
    internal readonly record struct TargetCostBreakdown(TargetCost Cost, IReadOnlyList<ModelCloudValue> PerModel);

    /// <summary>
    /// THE shared per-target cost computation WITH per-model exposure (task #204 — extracted
    /// from <see cref="ComputeTargetCost"/>; that method now delegates here, so the monitor /
    /// session / agent hot paths keep the identical code path): same rate cascade
    /// (paid cloud: <c>ResolveModel</c> — target-agnostic for the Cloud pseudo-target,
    /// target-scoped for configured targets; local/remote: <c>ResolveCloudBaseline</c>;
    /// no pricing service: global rates) and same electricity/savings math — additionally
    /// returning each model's RAW cloud value so the agent detail endpoint can emit the
    /// per-model <c>cloudValue</c> wire field without re-implementing the cascade.
    /// </summary>
    internal static TargetCostBreakdown ComputeTargetCostDetailed(
        RoutingTarget target,
        TargetModelUsage usage,
        IReadOnlyList<OllamaTargetOptions>? targets,
        PricingOptions? pricing,
        IModelPricingService? modelPricing)
    {
        var effectivePricing = pricing ?? new PricingOptions();
        var paid = IsPaidCloudTarget(target, targets);

        // Local/remote nodes value EVERY model at the SAME cloud-value baseline (the baseline
        // rate is target/model-independent — resolve it ONCE, not per model).
        ModelPricingRates? baselineRates = modelPricing is { } service && !paid ? service.ResolveCloudBaseline() : null;
        var globalRates = modelPricing is null ? EffectiveRates(effectivePricing) : default;

        var raw = 0.0;
        var perModel = new List<ModelCloudValue>(usage.ByModel.Count);
        foreach (var (model, counters) in usage.ByModel)
        {
            ModelPricingRates rates = modelPricing is null
                ? new ModelPricingRates(globalRates.Input, globalRates.Cached, globalRates.Output)
                : paid
                    ? (target == RoutingTarget.Cloud
                        ? modelPricing.ResolveModel(null, model)
                        : modelPricing.ResolveModel(target.Value, model))
                    : baselineRates!;
            var modelRaw = TokenCostCore(
                counters.InputTokens,
                counters.CachedInputTokens,
                counters.OutputTokens,
                rates.Input,
                rates.Cached,
                rates.Output);
            perModel.Add(new ModelCloudValue(model, modelRaw));
            raw += modelRaw;
        }

        var cloudValue = Math.Round(raw, 4);
        if (paid)
        {
            return new TargetCostBreakdown(new TargetCost(true, cloudValue, 0, 0), perModel);
        }

        var elapsedMs = usage.ByModel.Values.Sum(c => (double)c.ElapsedMilliseconds);
        var electricity = ElectricityCost(
            elapsedMs,
            ResolvePowerWatts(target, targets, effectivePricing),
            effectivePricing.GetEffectiveElectricityPricePerKwh());
        // Never clamped: negative savings (electricity exceeding the cloud value) are
        // reported as-is.
        return new TargetCostBreakdown(
            new TargetCost(false, cloudValue, electricity, Math.Round(cloudValue - electricity, 4)),
            perModel);
    }

    /// <summary>
    /// Resolves the four effective rate values from the live pricing options (extracted from
    /// <see cref="CalculateCostStatus"/> so the per-session endpoints reuse the EXACT same
    /// resolution chain): <c>input = PromptPricePerMillion ?? PricePerMillion ?? 0</c>,
    /// <c>output = CompletionPricePerMillion ?? PricePerMillion ?? 0</c>, <c>cached =
    /// CachedPromptPricePerMillion ?? input</c> (an unset cached rate values cached tokens at
    /// the regular input rate) and <c>electricityKwh = GetEffectiveElectricityPricePerKwh()</c>.
    /// </summary>
    internal static (double Input, double Cached, double Output, double ElectricityKwh) EffectiveRates(PricingOptions pricing)
    {
        var input = pricing.PromptPricePerMillion ?? pricing.PricePerMillion ?? 0.0;
        var output = pricing.CompletionPricePerMillion ?? pricing.PricePerMillion ?? 0.0;
        var cached = pricing.CachedPromptPricePerMillion ?? input;
        return (input, cached, output, pricing.GetEffectiveElectricityPricePerKwh());
    }

    /// <summary>
    /// Electricity cost of one target's cumulative GPU time (task #84 formula, 4-decimal
    /// rounding): <c>round((elapsedMs / 3_600_000) × (watts / 1000) × electricityPrice, 4)</c>.
    /// </summary>
    internal static double ElectricityCost(double elapsedMs, double watts, double electricityKwh) =>
        Math.Round(elapsedMs / 3_600_000.0 * watts / 1000.0 * electricityKwh, 4);

    /// <summary>
    /// Wattage resolution chain of one NON-Cloud statistics target (task #84, decision 6):
    /// the <see cref="OllamaTargetOptions.PowerWatts"/> of the name-matched (case-insensitive)
    /// configured target via its full chain (override → pricing default → 150 W); a statistics
    /// target ABSENT from the configured fleet (e.g. a removed target with 7-day history) —
    /// or a null fleet list — uses the default wattage (<see cref="PricingOptions.DefaultPowerWatts"/>
    /// / the pricing default when no fleet list is available).
    /// </summary>
    internal static double ResolvePowerWatts(
        RoutingTarget target,
        IReadOnlyList<OllamaTargetOptions>? targets,
        PricingOptions pricing)
    {
        if (targets is not null)
        {
            var match = targets.FirstOrDefault(t => string.Equals(t.Name, target.Value, StringComparison.OrdinalIgnoreCase));
            return match is not null ? match.GetEffectivePowerWatts(pricing) : PricingOptions.DefaultPowerWatts;
        }

        return pricing.GetEffectiveDefaultNodePowerWatts();
    }

    /// <summary>
    /// Values one target's token usage against the effective per-1M cloud rates (delegates to
    /// <see cref="TokenCostCore"/> so the record-based signature and the per-model core share
    /// one implementation):
    /// <c>(input − cached) × inputPrice + cached × cachedPrice + output × outputPrice</c>, with
    /// cached defensively clamped to the total input (never negative, never more than the input).
    /// Rounding is left to the caller (per-target 4-dec, totals rounded last).
    /// </summary>
    internal static double TokenCost(
        ActivityStatisticsTotals stats,
        double effectiveInputPrice,
        double effectiveCachedPrice,
        double effectiveOutputPrice) =>
        TokenCostCore(stats.InputTokens, stats.CachedInputTokens, stats.OutputTokens,
            effectiveInputPrice, effectiveCachedPrice, effectiveOutputPrice);

    /// <summary>
    /// The core per-1M-token valuation over RAW counters (task #178, the single implementation
    /// behind <see cref="TokenCost"/> and the per-model cost math):
    /// <c>(input − cached) × inputPrice + cached × cachedPrice + output × outputPrice</c>, with
    /// cached defensively clamped to [0, input]. Returns the RAW (unrounded) result — the
    /// rounding contract (per-target 4-dec, totals rounded last) is the caller's concern.
    /// </summary>
    internal static double TokenCostCore(
        int inputTokens,
        int cachedInputTokens,
        int outputTokens,
        double inputPrice,
        double cachedPrice,
        double outputPrice)
    {
        var cached = Math.Clamp(cachedInputTokens, 0, inputTokens);
        return (inputTokens - cached) / 1_000_000.0 * inputPrice
            + cached / 1_000_000.0 * cachedPrice
            + outputTokens / 1_000_000.0 * outputPrice;
    }

    public static MonitorOverheadStatus CalculateOverheadStatus(
        IReadOnlyList<ActivityLogEntry> recentRequests,
        double configuredFactor,
        string estimator)
    {
        var validSamples = recentRequests
            .Where(r => r.Success && r.ActualPromptTokens.HasValue && r.ActualPromptTokens.Value > 0)
            .Select(r =>
            {
                int raw = r.RawPromptTokens.GetValueOrDefault(0);
                if (raw <= 0)
                {
                    raw = (int)Math.Round(r.EstimatedPromptTokens / (configuredFactor > 0 ? configuredFactor : 1.0));
                }
                return (r.Model, Raw: raw, Actual: r.ActualPromptTokens!.Value);
            })
            .Where(x => x.Raw > 0)
            .ToList();

        if (validSamples.Count == 0)
        {
            return new MonitorOverheadStatus(configuredFactor, estimator, null, 0, Array.Empty<MonitorOverheadRecommendation>());
        }

        var modelGroups = validSamples
            .GroupBy(x => x.Model)
            .Select(g =>
            {
                long sumRaw = g.Sum(x => (long)x.Raw);
                long sumActual = g.Sum(x => (long)x.Actual);
                double factor = sumRaw > 0 ? Math.Round((double)sumActual / sumRaw, 2) : 1.0;
                return new MonitorOverheadRecommendation(g.Key, factor, g.Count());
            })
            .OrderByDescending(m => m.SampleCount)
            .ToList();

        long totalRaw = validSamples.Sum(x => (long)x.Raw);
        long totalActual = validSamples.Sum(x => (long)x.Actual);
        double overallFactor = totalRaw > 0 ? Math.Round((double)totalActual / totalRaw, 2) : 1.0;

        return new MonitorOverheadStatus(configuredFactor, estimator, overallFactor, validSamples.Count, modelGroups);
    }
}
