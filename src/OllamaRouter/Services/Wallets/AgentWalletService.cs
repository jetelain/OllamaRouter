using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaRouter.Endpoints;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Services.Wallets;

/// <summary>
/// The per-agent Virtual Wallet evaluator (task #197). Paid-cloud spend is derived — NEVER
/// stored — from the success-only <see cref="IAgentStatisticsService"/> raw counters: every
/// stored <c>(Target, Model)</c> row is priced through <see cref="IModelPricingService"/>
/// behind the single <see cref="MonitorEndpointsExtensions.IsPaidCloudTarget"/> rule (the
/// Cloud pseudo-target and configured targets whose <c>Location</c> classifies as Cloud are
/// paid cloud; Local/Remote and unknown targets contribute $0), mirroring the monitor's
/// per-model cost math exactly (rates resolve as
/// <c>target == Cloud ? ResolveModel(null, model) : ResolveModel(target.Value, model)</c>).
/// Because the statistics are success-only, failed/aborted requests are NEVER billed.
/// <para>
/// Budgets: a cumulative GLOBAL cap (<c>GlobalLimitUsd + CreditAdjustmentUsd</c>, measured
/// since <c>GlobalResetDate ?? start-of-time</c>) and a rolling TEMPORAL cap
/// (<c>WindowLimitUsd</c> over <c>[today-(WindowDays-1) .. today]</c>) can be active
/// simultaneously — the tighter remaining budget governs. Both remaining figures include the
/// agent's in-flight reservations and clamp to &gt;= 0. All domain figures are UNROUNDED
/// (4-decimal rounding is the consumers' wire/display convention).
/// </para>
/// <para>
/// Concurrency: <see cref="TryReserveCloudBudget"/> serializes the in-flight ledger under a
/// single <c>ledgerGate</c> lock so parallel pre-flight estimates from the same agent cannot
/// collectively overdraft a remaining cap; leases release idempotently on
/// <see cref="WalletReservationLease.Dispose"/>. Durable adjustments/resets (<c>state/
/// wallets.json</c>) follow the established store pattern (nullable <c>stateFile</c> ⇒ strict
/// in-memory mode for unit tests; atomic same-directory temp-file write +
/// <c>File.Move(overwrite: true)</c>; fail-open load; synchronous shutdown flush).
/// </para>
/// </summary>
public sealed class AgentWalletService : IAgentWalletService
{
    // Guards the in-flight reservation ledger (single lock: reserve + release serialize
    // against each other, which is exactly the overdraft-prevention invariant).
    private readonly object ledgerGate = new();

    // Live reservations per normalized agent key (OrdinalIgnoreCase), guarded by ledgerGate.
    private readonly Dictionary<string, List<WalletReservationLease>> inFlight = new(StringComparer.OrdinalIgnoreCase);

    // Guards the durable adjustment state (wallets.json). Lazy-loaded on first access like
    // the statistics store's EnsureLoaded.
    private readonly object stateGate = new();

    private Dictionary<string, WalletStateEntry>? adjustments;
    private readonly string? stateFile;
    private readonly IOptionsMonitor<OllamaRouterOptions> optionsMonitor;
    private readonly IModelPricingService modelPricing;
    private readonly IAgentStatisticsService statistics;
    private readonly ILogger<AgentWalletService> logger;

    public AgentWalletService(
        IOptionsMonitor<OllamaRouterOptions> optionsMonitor,
        IModelPricingService modelPricing,
        IAgentStatisticsService statistics,
        string? stateFile,
        IHostApplicationLifetime? lifetime,
        ILogger<AgentWalletService> logger)
    {
        this.optionsMonitor = optionsMonitor;
        this.modelPricing = modelPricing;
        this.statistics = statistics;
        this.stateFile = stateFile;
        this.logger = logger;
        if (stateFile is not null && lifetime is not null)
        {
            // Safety net: adjustment writes are IMMEDIATE (rare operator actions), so this
            // flush only covers state that somehow missed an immediate write.
            lifetime.ApplicationStopped.Register(SaveAdjustments);
        }
    }

    /// <inheritdoc/>
    public WalletEvaluation Evaluate(string? agentId, double estimatedCostUsd)
    {
        var agentKey = AgentIdentity.KeyOf(agentId);
        var status = BuildStatus(agentKey, ResolveStoredAgentKey(agentKey));
        var est = Math.Max(0.0, estimatedCostUsd);

        var evaluation = status.Unlimited || status.RemainingUsd is null || est <= status.RemainingUsd
            ? WalletEvaluationStatus.Ok
            : status.Policy!.Enforcement == WalletEnforcement.Warn
                ? WalletEvaluationStatus.Warn
                : WalletEvaluationStatus.Blocked;

        return new WalletEvaluation(
            status.AgentId,
            status.Unlimited,
            status.Policy?.Enforcement,
            evaluation,
            est,
            status.RemainingUsd,
            status.GlobalRemainingUsd,
            status.WindowRemainingUsd);
    }

    /// <inheritdoc/>
    public WalletStatus GetStatus(string? agentId)
    {
        var agentKey = AgentIdentity.KeyOf(agentId);
        return BuildStatus(agentKey, ResolveStoredAgentKey(agentKey));
    }

    /// <inheritdoc/>
    public IReadOnlyList<WalletStatus> GetAllStatuses()
    {
        var snapshot = statistics.GetSnapshot();

        // Union of (a) the explicit policy keys — the "*" TEMPLATE key is excluded (it is not
        // an agent) — (b) the agents known to the statistics store and (c) the agents with a
        // durable wallets.json entry (task #200 decision 2: a top-up-only agent must appear
        // immediately; the "*" template key is excluded here too, consistent with (a));
        // deduplicated case-insensitively with the statistics-stored casing preferred.
        var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in snapshot.Agents)
        {
            byKey[AgentIdentity.KeyOf(agent.AgentId)] = agent.AgentId;
        }

        foreach (var policyKey in optionsMonitor.CurrentValue.Wallets.Agents.Keys)
        {
            if (string.Equals(policyKey, WalletOptions.WildcardKey, StringComparison.Ordinal))
            {
                continue;
            }

            var key = AgentIdentity.KeyOf(policyKey);
            byKey.TryAdd(key, key);
        }

        lock (stateGate)
        {
            EnsureAdjustmentsLoaded();
            foreach (var stateKey in adjustments!.Keys)
            {
                if (string.Equals(stateKey, WalletOptions.WildcardKey, StringComparison.Ordinal))
                {
                    continue;
                }

                byKey.TryAdd(AgentIdentity.KeyOf(stateKey), AgentIdentity.KeyOf(stateKey));
            }
        }

        return byKey
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => BuildStatus(pair.Key, pair.Value))
            .ToList();
    }

    /// <inheritdoc/>
    public bool HasWalletState(string agentId)
    {
        var agentKey = AgentIdentity.KeyOf(agentId);
        lock (stateGate)
        {
            EnsureAdjustmentsLoaded();
            return adjustments!.ContainsKey(agentKey);
        }
    }

    /// <inheritdoc/>
    public void AdjustWallet(string agentId, double? adjustmentDeltaUsd, DateOnly? globalResetDate)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new ArgumentException("A wallet adjustment requires an agent id.", nameof(agentId));
        }

        if (adjustmentDeltaUsd is { } delta && !double.IsFinite(delta))
        {
            throw new ArgumentException("The wallet adjustment delta must be a finite number.", nameof(adjustmentDeltaUsd));
        }

        var agentKey = AgentIdentity.KeyOf(agentId);
        lock (stateGate)
        {
            EnsureAdjustmentsLoaded();
            if (!adjustments!.TryGetValue(agentKey, out var entry))
            {
                entry = new WalletStateEntry();
                adjustments[agentKey] = entry;
            }

            // Delta-ADDITIVE contract: a non-null delta is ADDED to the stored top-up (the
            // result may be negative — an operator debit is legal); a null parameter leaves
            // the field unchanged. A reset only moves the measurement start point — the
            // stored top-up SURVIVES it until changed or the wallet is cleared.
            if (adjustmentDeltaUsd is { } applied)
            {
                entry.CreditAdjustmentUsd += applied;
            }

            if (globalResetDate is { } resetDate)
            {
                entry.GlobalResetDate = resetDate;
            }
        }

        // Adjustments are rare operator actions — persist IMMEDIATELY (never throttled);
        // I/O failures are logged inside SaveAdjustments, never thrown.
        SaveAdjustments();
    }

    /// <inheritdoc/>
    public void ClearWallet(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new ArgumentException("Clearing a wallet requires an agent id.", nameof(agentId));
        }

        var agentKey = AgentIdentity.KeyOf(agentId);
        bool removed;
        lock (stateGate)
        {
            EnsureAdjustmentsLoaded();
            removed = adjustments!.Remove(agentKey); // clean slate: top-up AND reset date
        }

        if (removed)
        {
            SaveAdjustments();
        }
        // Absent entry = no-op (idempotent DELETE semantics).
    }

    /// <inheritdoc/>
    public bool TryReserveCloudBudget(string? agentId, double estimatedCostUsd, out WalletReservationLease? lease)
    {
        lease = null;
        var agentKey = AgentIdentity.KeyOf(agentId);

        var wallets = optionsMonitor.CurrentValue.Wallets;
        if (!TryResolvePolicy(wallets, agentKey, out var policy, out _))
        {
            // UNLIMITED agent — nothing to track, nothing to gate (decision: no policy and
            // no "*" wildcard ⇒ no ledger entry, null lease, always true).
            return true;
        }

        var est = Math.Max(0.0, estimatedCostUsd);
        var enforcement = policy.Enforcement ?? WalletEnforcement.Warn;

        // Resolve the caps + the durable adjustment + the ACTUAL spend OUTSIDE the ledger
        // lock (the statistics store has its own gate; keep ledgerGate hold times short).
        var (adjustment, resetDate) = GetAdjustment(agentKey);
        var targets = optionsMonitor.CurrentValue.GetEffectiveTargets();
        var lifetimeSpend = SumRowSpend(agentKey, resetDate, null, targets);

        var windowLimit = policy.WindowLimitUsd;
        var windowDays = policy.WindowDays is { } days && days >= 1 ? days : (int?)null;
        var windowActive = windowLimit is not null && windowDays is not null;
        var windowSpend = 0.0;
        if (windowActive)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            windowSpend = SumRowSpend(agentKey, today.AddDays(-(windowDays!.Value - 1)), today, targets);
        }

        lock (ledgerGate)
        {
            // The ledger lock serializes concurrent reserves for the same agent against
            // each other's in-flight sum — parallel pre-flights cannot collectively
            // overdraft a remaining cap.
            var inFlightTotal = 0.0;
            if (inFlight.TryGetValue(agentKey, out var leases))
            {
                foreach (var existing in leases)
                {
                    inFlightTotal += existing.AmountUsd;
                }
            }

            var globalOver = policy.GlobalLimitUsd is { } globalLimit &&
                lifetimeSpend + inFlightTotal + est > globalLimit + adjustment;
            var windowOver = windowActive &&
                windowSpend + inFlightTotal + est > windowLimit!.Value;

            if ((globalOver || windowOver) && enforcement != WalletEnforcement.Warn)
            {
                // Blocking enforcement: reject (the lease stays null). Warn enforcement
                // ALWAYS accepts — the lease is still tracked for in-flight telemetry, but
                // the call never returns false (confirmed product decision #3).
                return false;
            }

            var reservation = new WalletReservationLease(agentKey, est, ReleaseLease);
            if (!inFlight.TryGetValue(agentKey, out var list))
            {
                list = new List<WalletReservationLease>();
                inFlight[agentKey] = list;
            }

            list.Add(reservation);
            lease = reservation;
            return true;
        }
    }

    /// <inheritdoc/>
    public double EstimateLlmCallCost(string? targetName, string? modelName, int estimatedPromptTokens, int estimatedOutputTokens)
    {
        var prompt = Math.Max(0, estimatedPromptTokens);
        var output = Math.Max(0, estimatedOutputTokens);

        if (string.IsNullOrWhiteSpace(targetName))
        {
            // Target-agnostic (conservative cloud-rate) estimate — e.g. the Cloud pseudo-target
            // or a caller that has not resolved a target yet.
            return PriceTokens(prompt, output, modelPricing.ResolveModel(null, modelName));
        }

        var targets = optionsMonitor.CurrentValue.GetEffectiveTargets();
        var trimmed = targetName.Trim();
        var match = targets.FirstOrDefault(t => string.Equals(t.Name, trimmed, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            // Unknown named target (defensive — renamed/removed between estimate and
            // dispatch): price target-scoped so the target:model config cascade still applies.
            return PriceTokens(prompt, output, modelPricing.ResolveModel(trimmed, modelName));
        }

        var target = new RoutingTarget(match.Name);
        if (!MonitorEndpointsExtensions.IsPaidCloudTarget(target, targets))
        {
            // Local/remote calls never consume cloud budget.
            return 0.0;
        }

        // Paid cloud — mirror the monitor's rate resolution exactly (Cloud pseudo-target ⇒
        // target-agnostic cascade; configured paid target ⇒ target-scoped cascade).
        var rates = target == RoutingTarget.Cloud
            ? modelPricing.ResolveModel(null, modelName)
            : modelPricing.ResolveModel(target.Value, modelName);
        return PriceTokens(prompt, output, rates);
    }

    /// <summary>
    /// Persists all wallet adjustments (atomic same-directory temp-file write +
    /// <c>File.Move(overwrite: true)</c>, the <see cref="AgentStatisticsService"/> pattern).
    /// No-op when the service is in-memory only. I/O errors are logged, never thrown.
    /// </summary>
    private void SaveAdjustments()
    {
        if (stateFile is null)
        {
            return;
        }

        lock (stateGate)
        {
            try
            {
                var directory = Path.GetDirectoryName(stateFile);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var tempPath = Path.Combine(directory ?? ".", $"wallets.json.tmp-{Guid.NewGuid():N}");
                try
                {
                    File.WriteAllText(
                        tempPath,
                        JsonSerializer.Serialize(adjustments, OllamaRouterJsonSerializerContext.Default.DictionaryStringWalletStateEntry));
                    File.Move(tempPath, stateFile, overwrite: true); // atomic on the same volume
                }
                finally
                {
                    // Best-effort cleanup so a failed write never leaves a temp file behind.
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch { /* best effort */ }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error saving wallet adjustments");
            }
        }
    }

    // Loads the durable adjustments once (must be called with stateGate held). A missing
    // file is a silent first run; a corrupt/unreadable file is logged and treated as an
    // empty store (fail open — never thrown, never blocks startup). Loaded entries are
    // re-keyed into the OrdinalIgnoreCase dictionary (the source-generated deserializer
    // replaces settable collection properties with default-comparer instances — the task
    // #179 lesson).
    private void EnsureAdjustmentsLoaded()
    {
        if (adjustments is not null)
        {
            return;
        }

        adjustments = new Dictionary<string, WalletStateEntry>(StringComparer.OrdinalIgnoreCase);
        if (stateFile is null || !File.Exists(stateFile))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(stateFile);
            var loaded = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.DictionaryStringWalletStateEntry);
            if (loaded is null)
            {
                return;
            }

            foreach (var (key, entry) in loaded)
            {
                if (entry is not null)
                {
                    adjustments[key] = entry;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load wallet adjustments from {Path}; starting with an empty store.", stateFile);
        }
    }

    // Reads one agent's durable adjustment (0 / null when absent); never throws.
    private (double AdjustmentUsd, DateOnly? ResetDate) GetAdjustment(string agentKey)
    {
        lock (stateGate)
        {
            EnsureAdjustmentsLoaded();
            if (adjustments!.TryGetValue(agentKey, out var entry))
            {
                return (entry.CreditAdjustmentUsd, entry.GlobalResetDate);
            }
        }

        return (0.0, null);
    }

    // The statistics-stored (first-seen) casing of the agent key, or null when the agent is
    // unknown to the statistics store.
    private string? ResolveStoredAgentKey(string agentKey)
    {
        foreach (var agent in statistics.GetSnapshot().Agents)
        {
            if (string.Equals(agent.AgentId, agentKey, StringComparison.OrdinalIgnoreCase))
            {
                return agent.AgentId;
            }
        }

        return null;
    }

    // Policy resolution (single point): the exact OrdinalIgnoreCase match in
    // Wallets.Agents wins; otherwise the reserved "*" wildcard applies (isWildcard = true);
    // otherwise the agent is UNLIMITED (null policy).
    private static bool TryResolvePolicy(
        WalletOptions wallets,
        string agentKey,
        [NotNullWhen(true)] out AgentWalletPolicyOptions? policy,
        out bool isWildcard)
    {
        if (wallets.Agents.TryGetValue(agentKey, out var explicitPolicy))
        {
            policy = explicitPolicy;
            isWildcard = false;
            return true;
        }

        if (wallets.Agents.TryGetValue(WalletOptions.WildcardKey, out var wildcard))
        {
            policy = wildcard;
            isWildcard = true;
            return true;
        }

        policy = null;
        isWildcard = false;
        return false;
    }

    // The full wallet state of one (already normalized) agent key. UNROUNDED figures; both
    // remaining budgets include the in-flight sum and clamp to >= 0. Unlimited agents report
    // zero spend figures (their spend is not computed — no policy applies) but keep their
    // durable adjustment/reset state visible.
    private WalletStatus BuildStatus(string agentKey, string? storedCasing)
    {
        var wallets = optionsMonitor.CurrentValue.Wallets;
        if (!TryResolvePolicy(wallets, agentKey, out var policy, out var isWildcard))
        {
            // UNLIMITED agent: no gate and no spend computation (zeros — no policy applies),
            // but the DURABLE adjustment state is still reported so the management surface
            // (task #200) can show operator top-ups/resets before a policy ever exists.
            var (unlimitedAdjustment, unlimitedResetDate) = GetAdjustment(agentKey);
            return new WalletStatus(
                storedCasing ?? agentKey,
                Unlimited: true,
                Policy: null,
                Status: WalletEvaluationStatus.Ok,
                CloudSpendUsd: 0.0,
                WindowSpendUsd: 0.0,
                InFlightUsd: 0.0,
                GlobalRemainingUsd: null,
                WindowRemainingUsd: null,
                RemainingUsd: null,
                CreditAdjustmentUsd: unlimitedAdjustment,
                GlobalResetDate: unlimitedResetDate);
        }

        var enforcement = policy.Enforcement ?? WalletEnforcement.Warn;
        var windowLimit = policy.WindowLimitUsd;
        var windowDays = policy.WindowDays is { } days && days >= 1 ? days : (int?)null;

        // The window cap is ACTIVE only when BOTH fields are set (evaluator-side conjunction;
        // the normalized fields themselves stay independent so Normalize() is idempotent).
        var windowActive = windowLimit is not null && windowDays is not null;

        var (adjustment, resetDate) = GetAdjustment(agentKey);
        var inFlightUsd = InFlightTotal(agentKey);

        var targets = optionsMonitor.CurrentValue.GetEffectiveTargets();
        var cloudSpend = SumRowSpend(agentKey, resetDate, null, targets);
        var windowSpend = 0.0;
        if (windowActive)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            windowSpend = SumRowSpend(agentKey, today.AddDays(-(windowDays!.Value - 1)), today, targets);
        }

        // budget = GlobalLimitUsd + CreditAdjustmentUsd; consumption since (GlobalResetDate ??
        // start-of-time); both remainders include the in-flight sum and clamp to >= 0.
        double? globalRemaining = policy.GlobalLimitUsd is { } globalLimit
            ? Math.Max(0.0, globalLimit + adjustment - cloudSpend - inFlightUsd)
            : null;
        double? windowRemaining = windowActive
            ? Math.Max(0.0, windowLimit!.Value - windowSpend - inFlightUsd)
            : null;
        double? remaining = MinRemaining(globalRemaining, windowRemaining);

        // Snapshot status (no estimate): a fully exhausted cap (remaining == 0) surfaces as
        // over-limit even without an estimate.
        var status = remaining is null || remaining > 0
            ? WalletEvaluationStatus.Ok
            : enforcement == WalletEnforcement.Warn
                ? WalletEvaluationStatus.Warn
                : WalletEvaluationStatus.Blocked;

        return new WalletStatus(
            storedCasing ?? agentKey,
            Unlimited: false,
            Policy: new WalletPolicySnapshot(
                IsWildcard: isWildcard,
                Enforcement: enforcement,
                GlobalLimitUsd: policy.GlobalLimitUsd,
                WindowLimitUsd: policy.WindowLimitUsd,
                WindowDays: policy.WindowDays),
            Status: status,
            CloudSpendUsd: cloudSpend,
            WindowSpendUsd: windowSpend,
            InFlightUsd: inFlightUsd,
            GlobalRemainingUsd: globalRemaining,
            WindowRemainingUsd: windowRemaining,
            RemainingUsd: remaining,
            CreditAdjustmentUsd: adjustment,
            GlobalResetDate: resetDate);
    }

    // The governing remaining budget: the min of the configured remainders; null when NEITHER
    // cap is set (unlimited budget — a policy may still exist).
    private static double? MinRemaining(double? globalRemaining, double? windowRemaining) =>
        (globalRemaining, windowRemaining) switch
        {
            (null, null) => null,
            (var global, null) => global,
            (null, var window) => window,
            (var global, var window) => Math.Min(global.Value, window.Value),
        };

    // The sum of this agent's live reservation leases (0 when none); ledgerGate-guarded.
    private double InFlightTotal(string agentKey)
    {
        lock (ledgerGate)
        {
            return inFlight.TryGetValue(agentKey, out var leases)
                ? leases.Sum(lease => lease.AmountUsd)
                : 0.0;
        }
    }

    // Removes one lease from the agent's in-flight ledger (purging the empty list); called
    // by WalletReservationLease.Dispose (idempotent there — never double-decrements).
    private void ReleaseLease(WalletReservationLease lease)
    {
        lock (ledgerGate)
        {
            if (inFlight.TryGetValue(lease.AgentKey, out var leases))
            {
                leases.Remove(lease);
                if (leases.Count == 0)
                {
                    inFlight.Remove(lease.AgentKey);
                }
            }
        }
    }

    // The agent's paid-cloud spend over the inclusive calendar-day window [from..to] (null
    // bound = unbounded): every stored (Target, Model) row that passes the single
    // IsPaidCloudTarget rule is priced through the monitor's exact rate resolution and the
    // shared TokenCostCore math (cached tokens clamped inside the core). Local/Remote and
    // unknown targets contribute $0. UNROUNDED.
    private double SumRowSpend(string agentKey, DateOnly? from, DateOnly? to, IReadOnlyList<OllamaTargetOptions> targets)
    {
        var rows = statistics.TryGetAgentWindowTargetModels(agentKey, from, to);
        if (rows is null)
        {
            return 0.0; // agent unknown to the statistics store
        }

        var spend = 0.0;
        foreach (var row in rows)
        {
            if (!MonitorEndpointsExtensions.IsPaidCloudTarget(row.Target, targets))
            {
                continue; // local/remote/unknown targets never consume cloud budget
            }

            var rates = row.Target == RoutingTarget.Cloud
                ? modelPricing.ResolveModel(null, row.Model)
                : modelPricing.ResolveModel(row.Target.Value, row.Model);

            spend += MonitorEndpointsExtensions.TokenCostCore(
                row.Totals.InputTokens,
                row.Totals.CachedInputTokens,
                row.Totals.OutputTokens,
                rates.Input,
                rates.Cached,
                rates.Output);
        }

        return spend;
    }

    // Prices one pre-flight call over RAW counters (pre-flight has no cached-token knowledge,
    // so the whole prompt side prices as fresh input).
    private static double PriceTokens(int promptTokens, int outputTokens, ModelPricingRates rates) =>
        MonitorEndpointsExtensions.TokenCostCore(promptTokens, 0, outputTokens, rates.Input, rates.Cached, rates.Output);
}
