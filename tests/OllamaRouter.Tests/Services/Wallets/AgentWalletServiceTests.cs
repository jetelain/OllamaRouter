using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Wallets;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Wallets;

/// <summary>
/// Task #197 — Virtual Wallet domain tests: unlimited semantics, wildcard fallback, global /
/// rolling-window / combined caps, top-ups &amp; resets, cloud classification, the pre-flight
/// estimator, the concurrency-safe reservation ledger and the atomic fail-open
/// <c>wallets.json</c> persistence. Statistics are REAL in-memory or file-seeded
/// <see cref="AgentStatisticsService"/> instances; pricing is the deterministic
/// <see cref="FakeModelPricingService"/> (rates of 1 per 1M tokens make the token math read
/// as USD directly, keeping every asserted figure binary-exact).
/// </summary>
public class AgentWalletServiceTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string statisticsFile;
    private readonly string walletFile;

    public AgentWalletServiceTests()
    {
        tempDirectory = Directory.CreateTempSubdirectory("OllamaRouterWallet-").FullName;
        statisticsFile = Path.Combine(tempDirectory, "agent-statistics.json");
        walletFile = Path.Combine(tempDirectory, "wallets.json");
    }

    public void Dispose() => Directory.Delete(tempDirectory, recursive: true);

    // ------------------------------------------------------------------
    //  SUT helpers
    // ------------------------------------------------------------------

    // Options through the production normalization pipeline (the normalizer re-applies
    // Normalize() on every bind/reload — the SUT sees normalized policies, as in production).
    private static TestOptionsMonitor<OllamaRouterOptions> MonitorOf(OllamaRouterOptions options)
    {
        options.Normalize();
        return new TestOptionsMonitor<OllamaRouterOptions>(options);
    }

    private AgentWalletService CreateWalletSut(
        TestOptionsMonitor<OllamaRouterOptions> monitor,
        FakeModelPricingService? pricing = null,
        IAgentStatisticsService? statistics = null,
        string? stateFile = null,
        IHostApplicationLifetime? lifetime = null) =>
        new(
            monitor,
            pricing ?? NewPricing(),
            statistics ?? CreateStatistics(),
            stateFile,
            lifetime,
            NullLogger<AgentWalletService>.Instance);

    // Rates of 1 per 1M tokens on both scopes: input tokens / 1M == USD (binary-exact asserts).
    private static FakeModelPricingService NewPricing() =>
        new FakeModelPricingService()
            .WithModel("m1", new ModelPricingRates(1, 1, 1)) // target-agnostic (Cloud pseudo-target)
            .WithModel("openrouter", "m1", new ModelPricingRates(2, 2, 2)) // configured paid target
            .WithModel("ghost", "m1", new ModelPricingRates(4, 0, 0)); // unknown-target defensive path

    // Statistics: empty days ⇒ strict in-memory store; seeded days ⇒ file-backed (the only
    // way to back-date day buckets — Add always records into today's bucket).
    private IAgentStatisticsService CreateStatistics(params AgentStatisticsDate[] days)
    {
        if (days.Length == 0)
        {
            return new AgentStatisticsService(stateFile: null, lifetime: null, NullLogger<AgentStatisticsService>.Instance);
        }

        File.WriteAllText(
            statisticsFile,
            JsonSerializer.Serialize(days.ToList(), OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate));
        return new AgentStatisticsService(statisticsFile, lifetime: null, NullLogger<AgentStatisticsService>.Instance);
    }

    // One seeded day with flexible per-(agent, target, model) token rows (requests = 1 per
    // row, elapsed 0 — the wallet read model is token-driven).
    private static AgentStatisticsDate Day(
        DateTime date,
        params (string Agent, RoutingTarget Target, string Model, int Input, int Cached, int Output)[] rows)
    {
        var day = new AgentStatisticsDate { Date = date };
        foreach (var (agent, target, model, input, cached, output) in rows)
        {
            var agentEntry = day.Agents.GetOrAdd(agent, _ => new AgentStatisticsEntry
            {
                LastSeenUtc = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc), TimeSpan.Zero)
            });
            var counters = agentEntry.Targets.GetOrAdd(target, _ => new AgentStatisticsCounters { TotalRequests = 1 });
            counters.Models[model] = new AgentStatisticsCounters
            {
                TotalRequests = 1,
                TotalInputTokens = input,
                TotalCachedInputTokens = cached,
                TotalOutputTokens = output,
                TotalElapsedMilliseconds = 0
            };
        }

        return day;
    }

    private static AgentWalletPolicyOptions Policy(
        double? globalLimitUsd = null,
        double? windowLimitUsd = null,
        int? windowDays = null,
        WalletEnforcement? enforcement = null) =>
        new()
        {
            GlobalLimitUsd = globalLimitUsd,
            WindowLimitUsd = windowLimitUsd,
            WindowDays = windowDays,
            Enforcement = enforcement
        };

    // Precision assertion for the nullable budget figures (Assert.Equal's precision overload
    // does not bind double? — the helper unwraps and delegates).
    private static void AssertClose(double expected, double? actual, int precision = 9) =>
        Assert.Equal(expected, actual!.Value, precision);

    // Fleet: a configured LOCAL node + a configured PAID-CLOUD node (explicit Location —
    // no URL classification dependency in tests).
    private static OllamaRouterOptions OptionsWithCloudFleet()
    {
        var options = new OllamaRouterOptions();
        options.Targets.Add(new OllamaTargetOptions { Name = "desktop", Url = "http://127.0.0.1:11434" });
        options.Targets.Add(new OllamaTargetOptions { Name = "openrouter", Url = "https://openrouter.ai/api/v1", Location = TargetLocation.Cloud });
        return options;
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted { get; } = CancellationToken.None;
        public CancellationToken ApplicationStarting { get; } = CancellationToken.None;
        public CancellationToken ApplicationStopping { get; } = CancellationToken.None;
        public CancellationToken ApplicationStopped => stopped.Token;

        public void StopApplication() => stopped.Cancel();
    }

    // ------------------------------------------------------------------
    //  Unlimited agents + wildcard fallback
    // ------------------------------------------------------------------

    [Fact]
    public void Evaluate_NoPolicyNoWildcard_Unlimited_OkForAnyEstimate_ReserveTrueNullLease()
    {
        var sut = CreateWalletSut(MonitorOf(new OllamaRouterOptions()));

        var evaluation = sut.Evaluate("agent-a", 9999);
        Assert.True(evaluation.Unlimited);
        Assert.Null(evaluation.Enforcement);
        Assert.Equal(WalletEvaluationStatus.Ok, evaluation.Status);
        Assert.Null(evaluation.RemainingUsd);
        Assert.Null(evaluation.GlobalRemainingUsd);
        Assert.Null(evaluation.WindowRemainingUsd);
        Assert.Equal(9999, evaluation.EstimatedCostUsd);
        Assert.Equal("agent-a", evaluation.AgentId); // normalized key echo

        var status = sut.GetStatus("agent-a");
        Assert.True(status.Unlimited);
        Assert.Null(status.Policy);
        Assert.Equal(WalletEvaluationStatus.Ok, status.Status);
        Assert.Equal(0.0, status.CloudSpendUsd);
        Assert.Equal(0.0, status.WindowSpendUsd);
        Assert.Equal(0.0, status.InFlightUsd);
        Assert.Equal(0.0, status.CreditAdjustmentUsd);
        Assert.Null(status.GlobalResetDate);

        // Unlimited: nothing to track, nothing to gate — true with a NULL lease.
        Assert.True(sut.TryReserveCloudBudget("agent-a", 50, out var lease));
        Assert.Null(lease);
    }

    [Fact]
    public void Evaluate_NegativeEstimate_ClampedToZero()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options));

        var evaluation = sut.Evaluate("agent-a", -5);

        Assert.Equal(0.0, evaluation.EstimatedCostUsd);
        Assert.Equal(WalletEvaluationStatus.Ok, evaluation.Status);
    }

    [Fact]
    public void GetStatus_NullAgent_UsesUnattributedKey()
    {
        var sut = CreateWalletSut(MonitorOf(new OllamaRouterOptions()));

        var status = sut.GetStatus(null);

        Assert.Equal(AgentIdentity.UnattributedKey, status.AgentId);
        Assert.True(status.Unlimited);
    }

    [Fact]
    public void WildcardPolicy_AppliesToUnlistedAgentsAndUnattributed_ExplicitEntryWins()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents[WalletOptions.WildcardKey] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        options.Wallets.Agents["listed"] = Policy(globalLimitUsd: 100);
        var sut = CreateWalletSut(MonitorOf(options));

        var wild = sut.GetStatus("anyone");
        Assert.False(wild.Unlimited);
        Assert.True(wild.Policy!.IsWildcard);
        Assert.Equal(WalletEnforcement.BlockCloud, wild.Policy.Enforcement);
        Assert.Equal(1.0, wild.Policy.GlobalLimitUsd); // snapshot mirrors the normalized policy
        Assert.Null(wild.Policy.WindowLimitUsd);
        Assert.Equal(1.0, wild.GlobalRemainingUsd);

        // The wildcard also covers the well-known unattributed row (no explicit entry there).
        var unattributed = sut.GetStatus(null);
        Assert.True(unattributed.Policy!.IsWildcard);
        Assert.Equal(AgentIdentity.UnattributedKey, unattributed.AgentId);

        // The explicit entry wins over the wildcard (and defaults enforcement to Warn).
        var explicitPolicy = sut.GetStatus("listed");
        Assert.False(explicitPolicy.Policy!.IsWildcard);
        Assert.Equal(WalletEnforcement.Warn, explicitPolicy.Policy.Enforcement);
        Assert.Equal(100.0, explicitPolicy.Policy.GlobalLimitUsd);
        Assert.Equal(100.0, explicitPolicy.GlobalRemainingUsd);

        // Case-insensitive policy lookup (the normalized Agents dictionary is OrdinalIgnoreCase).
        Assert.True(sut.GetStatus("LISTED").Policy!.IsWildcard is false);
    }

    // ------------------------------------------------------------------
    //  Global cap
    // ------------------------------------------------------------------

    [Fact]
    public void GlobalCap_UnderLimitOk_OverLimitBlocked_UnderWarnEnforcementWarnStatusAndReserveAlwaysAccepts()
    {
        var today = DateTime.Now.Date;
        // Cloud spend: 500_000 input tokens × $1/1M = $0.50 (binary-exact).
        var statistics = CreateStatistics(Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 500_000, 0, 0)));

        var blockOptions = new OllamaRouterOptions();
        blockOptions.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(blockOptions), statistics: statistics);

        // Under limit: 0.5 (spent) + 0.4 (estimate) ≤ 1.
        var under = sut.Evaluate("agent-a", 0.4);
        Assert.Equal(WalletEvaluationStatus.Ok, under.Status);
        Assert.Equal(0.5, under.GlobalRemainingUsd);
        Assert.Equal(0.5, under.RemainingUsd);

        // Over limit under BlockCloud ⇒ Blocked (estimate 0.6 > remaining 0.5).
        var over = sut.Evaluate("agent-a", 0.6);
        Assert.Equal(WalletEvaluationStatus.Blocked, over.Status);
        Assert.Equal(WalletEnforcement.BlockCloud, over.Enforcement);

        // Warn enforcement: the SAME over-limit estimate surfaces Warn — never Blocked.
        var warnOptions = new OllamaRouterOptions();
        warnOptions.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1); // enforcement unspecified ⇒ Warn
        var warnSut = CreateWalletSut(MonitorOf(warnOptions), statistics: statistics);
        var warn = warnSut.Evaluate("agent-a", 0.6);
        Assert.Equal(WalletEvaluationStatus.Warn, warn.Status);
        Assert.Equal(WalletEnforcement.Warn, warn.Enforcement);

        // Under Warn, TryReserveCloudBudget ALWAYS accepts (the lease is still tracked).
        Assert.True(warnSut.TryReserveCloudBudget("agent-a", 0.6, out var warnLease));
        Assert.NotNull(warnLease);
        Assert.Equal(0.6, warnLease!.AmountUsd);
        Assert.Equal(0.6, warnSut.GetStatus("agent-a").InFlightUsd);
        warnLease.Dispose();
    }

    [Fact]
    public void TryReserveCloudBudget_GlobalCap_AcceptsUnderBudget_RejectsOverReleaseFreesBudget_Idempotent()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 500_000, 0, 0))); // $0.50
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics);

        // 0.5 spent + 0.25 reserved ≤ 1 ⇒ accepted; the remaining budget now includes the lease.
        Assert.True(sut.TryReserveCloudBudget("agent-a", 0.25, out var first));
        Assert.NotNull(first);
        Assert.Equal(0.25, sut.GetStatus("agent-a").GlobalRemainingUsd);

        // 0.5 spent + 0.25 in-flight + 0.5 = 1.25 > 1 ⇒ rejected (null lease).
        Assert.False(sut.TryReserveCloudBudget("agent-a", 0.5, out var rejected));
        Assert.Null(rejected);

        // Releasing the lease frees the budget: 0.5 + 0 + 0.5 = 1.0 ≤ 1 ⇒ the boundary is accepted.
        first!.Dispose();
        Assert.Equal(0.5, sut.GetStatus("agent-a").GlobalRemainingUsd);
        Assert.True(sut.TryReserveCloudBudget("agent-a", 0.5, out var second));
        Assert.NotNull(second);

        // Double-dispose is idempotent (InFlightUsd never double-decrements / goes negative).
        second!.Dispose();
        second.Dispose();
        var status = sut.GetStatus("agent-a");
        Assert.Equal(0.0, status.InFlightUsd);
        Assert.Equal(0.5, status.GlobalRemainingUsd);
    }

    [Fact]
    public void GetStatus_ExhaustedGlobalCap_SurfacesOverLimit_EvenWithoutEstimate_PolicyWithoutCapsStaysOk()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 1_000_000, 0, 0))); // $1.00

        var blockOptions = new OllamaRouterOptions();
        blockOptions.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var blocked = CreateWalletSut(MonitorOf(blockOptions), statistics: statistics).GetStatus("agent-a");
        Assert.Equal(0.0, blocked.GlobalRemainingUsd); // clamped >= 0
        Assert.Equal(0.0, blocked.RemainingUsd);
        Assert.Equal(WalletEvaluationStatus.Blocked, blocked.Status);

        var warnOptions = new OllamaRouterOptions();
        warnOptions.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.Warn);
        var warned = CreateWalletSut(MonitorOf(warnOptions), statistics: statistics).GetStatus("agent-a");
        Assert.Equal(WalletEvaluationStatus.Warn, warned.Status);

        // A policy WITHOUT caps: budget unlimited (Remaining null ⇒ Ok) but the policy applies.
        var noCapOptions = new OllamaRouterOptions();
        noCapOptions.Wallets.Agents["agent-a"] = Policy();
        var noCap = CreateWalletSut(MonitorOf(noCapOptions), statistics: statistics).GetStatus("agent-a");
        Assert.False(noCap.Unlimited);
        Assert.Null(noCap.GlobalRemainingUsd);
        Assert.Null(noCap.RemainingUsd);
        Assert.Equal(WalletEvaluationStatus.Ok, noCap.Status);
        Assert.Equal(1.0, noCap.CloudSpendUsd); // spend still reported for telemetry
    }

    // ------------------------------------------------------------------
    //  Rolling temporal window
    // ------------------------------------------------------------------

    [Fact]
    public void WindowCap_Boundary_WindowDaysMinusOneBackIncluded_OldestExcluded_LifetimeUnaffected()
    {
        var today = DateTime.Now.Date;
        // WindowDays = 3 ⇒ window [today-2 .. today]: the -2 day is IN, the -3 day is OUT of
        // the window but still counted in the lifetime spend.
        var statistics = CreateStatistics(
            Day(today.AddDays(-3), ("agent-a", RoutingTarget.Cloud, "m1", 10_000_000, 0, 0)), // $10 — outside
            Day(today.AddDays(-2), ("agent-a", RoutingTarget.Cloud, "m1", 300_000, 0, 0))); // $0.30 — inside

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(windowLimitUsd: 1, windowDays: 3, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics);

        var status = sut.GetStatus("agent-a");
        AssertClose(0.3, status.WindowSpendUsd); // only the -2 day
        AssertClose(10.3, status.CloudSpendUsd); // lifetime includes the -3 day
        Assert.Null(status.GlobalRemainingUsd); // no global cap
        AssertClose(0.7, status.WindowRemainingUsd);
        AssertClose(0.7, status.RemainingUsd);

        // Boundary pins on the estimate (with a float-safe margin): 0.69 fits, 0.75 does not.
        Assert.Equal(WalletEvaluationStatus.Ok, sut.Evaluate("agent-a", 0.69).Status);
        Assert.Equal(WalletEvaluationStatus.Blocked, sut.Evaluate("agent-a", 0.75).Status);
    }

    [Fact]
    public void WindowCap_SingleDay_OnlyTodayCounts()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(
            Day(today.AddDays(-1), ("agent-a", RoutingTarget.Cloud, "m1", 100_000_000, 0, 0)), // $100 — yesterday
            Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 250_000, 0, 0))); // $0.25 — today

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(windowLimitUsd: 1, windowDays: 1, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics);

        var status = sut.GetStatus("agent-a");
        Assert.Equal(0.25, status.WindowSpendUsd);
        AssertClose(100.25, status.CloudSpendUsd);
        AssertClose(0.75, status.WindowRemainingUsd);
    }

    [Fact]
    public void WindowCap_Inactive_WhenOnlyOneOfTheTwoFieldsConfigured()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 500_000, 0, 0)));

        // WindowLimitUsd WITHOUT WindowDays ⇒ the window cap is INACTIVE (evaluator-side conjunction).
        var limitOnly = new OllamaRouterOptions();
        limitOnly.Wallets.Agents["agent-a"] = Policy(windowLimitUsd: 5);
        var limitOnlyStatus = CreateWalletSut(MonitorOf(limitOnly), statistics: statistics).GetStatus("agent-a");
        Assert.Null(limitOnlyStatus.WindowRemainingUsd);
        Assert.Equal(0.0, limitOnlyStatus.WindowSpendUsd);
        Assert.Null(limitOnlyStatus.RemainingUsd); // no active cap at all ⇒ unlimited budget

        // WindowDays WITHOUT WindowLimitUsd ⇒ likewise inactive.
        var daysOnly = new OllamaRouterOptions();
        daysOnly.Wallets.Agents["agent-a"] = Policy(windowDays: 7);
        var daysOnlyStatus = CreateWalletSut(MonitorOf(daysOnly), statistics: statistics).GetStatus("agent-a");
        Assert.Null(daysOnlyStatus.WindowRemainingUsd);
        Assert.Null(daysOnlyStatus.RemainingUsd);
    }

    // ------------------------------------------------------------------
    //  Combined global + temporal caps
    // ------------------------------------------------------------------

    [Fact]
    public void CombinedCaps_RemainingIsMinOfBoth_BothRemaindersIncludeInFlightReservations()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 1_500_000, 0, 0))); // $1.50

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 10, windowLimitUsd: 2, windowDays: 7, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics);

        // No reservations yet: min(10 − 1.5, 2 − 1.5) = min(8.5, 0.5) = 0.5.
        var before = sut.GetStatus("agent-a");
        AssertClose(8.5, before.GlobalRemainingUsd);
        AssertClose(0.5, before.WindowRemainingUsd);
        AssertClose(0.5, before.RemainingUsd);

        // In-flight reservations count against BOTH remainders.
        Assert.True(sut.TryReserveCloudBudget("agent-a", 0.25, out var lease));
        var during = sut.GetStatus("agent-a");
        Assert.Equal(0.25, during.InFlightUsd);
        AssertClose(8.25, during.GlobalRemainingUsd);
        AssertClose(0.25, during.WindowRemainingUsd);
        AssertClose(0.25, during.RemainingUsd);

        // The tighter (window) cap governs the estimate: 0.25 fits exactly (boundary), 0.3 does not.
        Assert.Equal(WalletEvaluationStatus.Ok, sut.Evaluate("agent-a", 0.25).Status);
        Assert.Equal(WalletEvaluationStatus.Blocked, sut.Evaluate("agent-a", 0.3).Status);

        lease!.Dispose();
    }

    // ------------------------------------------------------------------
    //  Top-ups, resets, clear (durable adjustments)
    // ------------------------------------------------------------------

    [Fact]
    public void AdjustWallet_DeltaAdditive_NullUnchanged_NegativeLegal_ResetExcludesPriorSpend_TopUpSurvives()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(
            Day(today.AddDays(-10), ("agent-a", RoutingTarget.Cloud, "m1", 2_500_000, 0, 0)), // $2.50 — pre-reset
            Day(today, ("agent-a", RoutingTarget.Cloud, "m1", 500_000, 0, 0))); // $0.50 — today

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var lifetime = new FakeHostApplicationLifetime();
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics, stateFile: walletFile, lifetime: lifetime);

        // No adjustment: budget 1 vs spend 3.00 ⇒ remaining clamped to 0 ⇒ Blocked.
        var exhausted = sut.GetStatus("agent-a");
        Assert.Equal(0.0, exhausted.GlobalRemainingUsd);
        Assert.Equal(WalletEvaluationStatus.Blocked, exhausted.Status);

        // +2.50 top-up (delta-ADDITIVE): budget 3.50 ⇒ remaining 0.50.
        sut.AdjustWallet("agent-a", 2.5, null);
        var topped = sut.GetStatus("agent-a");
        Assert.Equal(2.5, topped.CreditAdjustmentUsd);
        AssertClose(0.5, topped.GlobalRemainingUsd);

        // Delta is ADDITIVE, not absolute: another +0.50 ⇒ 3.00; then a −0.50 debit ⇒ 2.50.
        sut.AdjustWallet("agent-a", 0.5, null);
        Assert.Equal(3.0, sut.GetStatus("agent-a").CreditAdjustmentUsd);
        sut.AdjustWallet("agent-a", -0.5, null);
        Assert.Equal(2.5, sut.GetStatus("agent-a").CreditAdjustmentUsd);

        // Reset to today with a NULL delta: the top-up SURVIVES (only the measurement start
        // point moves — the pre-reset $2.50 day drops out of the lifetime spend).
        sut.AdjustWallet("agent-a", null, DateOnly.FromDateTime(today));
        var reset = sut.GetStatus("agent-a");
        Assert.Equal(2.5, reset.CreditAdjustmentUsd);
        Assert.Equal(DateOnly.FromDateTime(today), reset.GlobalResetDate);
        AssertClose(0.5, reset.CloudSpendUsd); // only today's $0.50 counts now
        AssertClose(3.0, reset.GlobalRemainingUsd); // budget 3.50 − 0.50

        // ClearWallet: clean slate — BOTH fields gone; without the reset the lifetime spend
        // ($3.00) is back, so the $1 cap is exhausted again (remaining clamped to 0).
        sut.ClearWallet("agent-a");
        var cleared = sut.GetStatus("agent-a");
        Assert.Equal(0.0, cleared.CreditAdjustmentUsd);
        Assert.Null(cleared.GlobalResetDate);
        Assert.Equal(0.0, cleared.GlobalRemainingUsd);
        AssertClose(3.0, cleared.CloudSpendUsd);

        // Idempotent: clearing again is a no-op (no throw, state unchanged).
        sut.ClearWallet("agent-a");
        Assert.Equal(0.0, sut.GetStatus("agent-a").CreditAdjustmentUsd);
    }

    [Fact]
    public void AdjustWallet_BlankId_OrNonFiniteDelta_ThrowsArgumentException()
    {
        var sut = CreateWalletSut(MonitorOf(new OllamaRouterOptions()), stateFile: walletFile);

        Assert.Throws<ArgumentException>(() => sut.AdjustWallet("   ", 1, null));
        Assert.Throws<ArgumentException>(() => sut.AdjustWallet(null!, 1, null));
        Assert.Throws<ArgumentException>(() => sut.AdjustWallet("agent-a", double.NaN, null));
        Assert.Throws<ArgumentException>(() => sut.AdjustWallet("agent-a", double.PositiveInfinity, null));
        Assert.Throws<ArgumentException>(() => sut.ClearWallet(""));

        // Nothing was persisted by the rejected calls.
        Assert.False(File.Exists(walletFile));
    }

    [Fact]
    public void AdjustWallet_CaseInsensitiveKeying_AgentsWithDifferentCasingShareOneWallet()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["Agent-One"] = Policy(globalLimitUsd: 10);
        var sut = CreateWalletSut(MonitorOf(options), stateFile: walletFile);

        sut.AdjustWallet("agent-one", 5, null); // different casing, same normalized key

        Assert.Equal(5.0, sut.GetStatus("AGENT-ONE").CreditAdjustmentUsd);
        AssertClose(15.0, sut.GetStatus("Agent-One").GlobalRemainingUsd);
    }

    // ------------------------------------------------------------------
    //  Cloud classification (IsPaidCloudTarget gate + rate-resolution branches)
    // ------------------------------------------------------------------

    [Fact]
    public void CloudClassification_LocalRemoteContributeZero_ConfiguredCloudLocationCounts_CloudPseudoTargetTargetAgnostic()
    {
        var today = DateTime.Now.Date;
        // Every target logs 1_000_000 input tokens; only the paid-cloud rows may cost anything.
        var statistics = CreateStatistics(Day(
            today,
            ("agent-a", RoutingTarget.Local, "m1", 1_000_000, 0, 0), // legacy Local — $0
            ("agent-a", RoutingTarget.Remote, "m1", 1_000_000, 0, 0), // legacy Remote — $0
            ("agent-a", new RoutingTarget("desktop"), "m1", 1_000_000, 0, 0), // configured LOCAL node — $0
            ("agent-a", new RoutingTarget("openrouter"), "m1", 1_000_000, 0, 0), // configured PAID target — $2 (scoped 2/1M)
            ("agent-a", RoutingTarget.Cloud, "m1", 1_000_000, 0, 0))); // Cloud pseudo-target — $1 (agnostic 1/1M)

        var options = OptionsWithCloudFleet();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 100, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options), NewPricing(), statistics);

        var status = sut.GetStatus("agent-a");
        AssertClose(3.0, status.CloudSpendUsd); // 2 (openrouter scoped) + 1 (Cloud agnostic)
        AssertClose(97.0, status.GlobalRemainingUsd);
    }

    [Fact]
    public void FailedRequests_NeverBilled_StatisticsAreSuccessOnly()
    {
        var statistics = new AgentStatisticsService(stateFile: null, lifetime: null, NullLogger<AgentStatisticsService>.Instance);
        var timestamp = DateTimeOffset.UtcNow;
        statistics.Add(new ActivityLogEntry(
            timestamp, RoutingTarget.Cloud, "m1", 500_000, 500_000, 0, 500, 200,
            Success: false, AgentId: "agent-a")); // FAILED — must contribute nothing
        statistics.Add(new ActivityLogEntry(
            timestamp, RoutingTarget.Cloud, "m1", 500_000, 500_000, 0, 500, 200,
            Success: true, AgentId: "agent-a")); // SUCCESS — $0.50 (input only, zero output)

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options), NewPricing(), statistics);

        AssertClose(0.5, sut.GetStatus("agent-a").CloudSpendUsd);
    }

    [Fact]
    public void FallbackModelKey_PricesThroughTheNormalCascade_NoSpecialCasing()
    {
        // ModelUsage.FallbackKey ("*") rows price through ResolveModel like any model name —
        // the fake resolves "*" as unpriced (zero rates), mirroring the global fallback.
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(Day(today, ("agent-a", RoutingTarget.Cloud, ModelUsage.FallbackKey, 1_000_000, 0, 0)));

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 10);
        var sut = CreateWalletSut(MonitorOf(options), NewPricing(), statistics);

        Assert.Equal(0.0, sut.GetStatus("agent-a").CloudSpendUsd);
    }

    // ------------------------------------------------------------------
    //  EstimateLlmCallCost (pre-flight estimator)
    // ------------------------------------------------------------------

    [Fact]
    public void EstimateLlmCallCost_NullTargetAgnostic_NonCloudNamedZero_PaidTargetScoped_UnknownTargetScoped_TokensClamped()
    {
        var options = OptionsWithCloudFleet(); // desktop (local) + openrouter (paid cloud)
        var sut = CreateWalletSut(MonitorOf(options), NewPricing());

        // Null/blank target ⇒ target-agnostic (conservative cloud rate): 1M × $1/1M = $1.
        AssertClose(1.0, sut.EstimateLlmCallCost(null, "m1", 1_000_000, 0));
        AssertClose(1.0, sut.EstimateLlmCallCost("  ", "m1", 1_000_000, 0));

        // Found NON-paid-cloud target ⇒ $0 (local/remote calls never consume cloud budget).
        Assert.Equal(0.0, sut.EstimateLlmCallCost("desktop", "m1", 1_000_000, 1_000_000));
        Assert.Equal(0.0, sut.EstimateLlmCallCost("DESKTOP", "m1", 1_000_000, 0)); // case-insensitive match

        // Found paid target ⇒ target-scoped rates: 500k × $2/1M = $1; output side: 250k × $2/1M = $0.50.
        AssertClose(1.0, sut.EstimateLlmCallCost("openrouter", "m1", 500_000, 0));
        AssertClose(0.5, sut.EstimateLlmCallCost("openrouter", "m1", 0, 250_000));

        // Unknown named target ⇒ defensive target-scoped lookup (the target:model cascade still
        // applies): "ghost" is registered target-scoped at $4/1M ⇒ 250k × $4/1M = $1.
        AssertClose(1.0, sut.EstimateLlmCallCost("ghost", "m1", 250_000, 0));

        // Negative token arguments clamp to 0 ⇒ $0.
        Assert.Equal(0.0, sut.EstimateLlmCallCost("openrouter", "m1", -100, -50));

        // Unpriced model ⇒ the zero fallback rates ⇒ $0 (never throws).
        Assert.Equal(0.0, sut.EstimateLlmCallCost("openrouter", "no-such-model", 1_000_000, 0));
    }

    // ------------------------------------------------------------------
    //  Concurrency: the in-flight reservation ledger
    // ------------------------------------------------------------------

    [Fact]
    public async Task TryReserveCloudBudget_ParallelReserves_ExactlyKFitsTheBudget_NeverOverdrafts()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 1, enforcement: WalletEnforcement.BlockCloud);
        var sut = CreateWalletSut(MonitorOf(options)); // no spend: budget fits EXACTLY 4 × $0.25

        const int Attempts = 32;
        var accepted = new System.Collections.Concurrent.ConcurrentBag<WalletReservationLease>();
        // All reserves start together (a completion-source gate) so the ledger lock is put
        // under genuine contention; WaitAsync bounds the whole phase (no hang, ever).
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, Attempts)
            .Select(_ => Task.Run(async () =>
            {
                await start.Task;
                if (sut.TryReserveCloudBudget("agent-a", 0.25, out var lease) && lease is not null)
                {
                    accepted.Add(lease);
                }
            }))
            .ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

        // The ledger lock serializes the reserves: exactly floor(1 / 0.25) = 4 succeed.
        Assert.Equal(4, accepted.Count);
        AssertClose(1.0, accepted.Sum(lease => lease.AmountUsd));

        var status = sut.GetStatus("agent-a");
        AssertClose(1.0, status.InFlightUsd);
        AssertClose(0.0, status.GlobalRemainingUsd);

        // Disposing every lease returns the full budget.
        foreach (var lease in accepted)
        {
            lease.Dispose();
        }

        Assert.Equal(0.0, sut.GetStatus("agent-a").InFlightUsd);
        AssertClose(1.0, sut.GetStatus("agent-a").GlobalRemainingUsd);
    }

    [Fact]
    public void WalletReservationLease_Dispose_Idempotent_InFlightNeverGoesNegative()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 5);
        var sut = CreateWalletSut(MonitorOf(options));

        Assert.True(sut.TryReserveCloudBudget("agent-a", 2, out var lease));
        Assert.NotNull(lease);
        Assert.Equal("agent-a", lease!.AgentKey);
        Assert.Equal(2.0, lease.AmountUsd);
        Assert.Equal(2.0, sut.GetStatus("agent-a").InFlightUsd);
        AssertClose(3.0, sut.GetStatus("agent-a").GlobalRemainingUsd);

        // Triple dispose: only the first release counts.
        lease.Dispose();
        lease.Dispose();
        lease.Dispose();

        var status = sut.GetStatus("agent-a");
        Assert.Equal(0.0, status.InFlightUsd);
        AssertClose(5.0, status.GlobalRemainingUsd);
    }

    [Fact]
    public void WalletReservationLease_DisposeReleasesOnlyTheReservingAgent()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["a"] = Policy(globalLimitUsd: 1);
        options.Wallets.Agents["b"] = Policy(globalLimitUsd: 1);
        var sut = CreateWalletSut(MonitorOf(options));

        Assert.True(sut.TryReserveCloudBudget("a", 0.5, out var leaseA));
        Assert.True(sut.TryReserveCloudBudget("b", 0.5, out var leaseB));

        leaseA!.Dispose();

        Assert.Equal(0.0, sut.GetStatus("a").InFlightUsd);
        Assert.Equal(0.5, sut.GetStatus("b").InFlightUsd);
        leaseB!.Dispose();
    }

    // ------------------------------------------------------------------
    //  GetAllStatuses
    // ------------------------------------------------------------------

    [Fact]
    public void GetAllStatuses_UnionOfPolicyKeysAndStatsKnownAgents_DedupedSorted_WildcardTemplateExcluded()
    {
        var today = DateTime.Now.Date;
        var statistics = CreateStatistics(
            Day(today, ("Stats-Only", RoutingTarget.Local, "m1", 10, 0, 1)),
            Day(today, ("Policy-Agent", RoutingTarget.Cloud, "m1", 0, 0, 0))); // elapsed-only row: $0 spend

        var options = new OllamaRouterOptions();
        options.Wallets.Agents[WalletOptions.WildcardKey] = Policy(windowLimitUsd: 5, windowDays: 7);
        options.Wallets.Agents["policy-agent"] = Policy(globalLimitUsd: 50); // different casing than the stats row
        options.Wallets.Agents["Wallet-Only"] = Policy();
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics);

        var statuses = sut.GetAllStatuses();

        // Union: "Policy-Agent" (stats casing preferred over the policy key), "Stats-Only",
        // "Wallet-Only" — the "*" TEMPLATE key is NOT an agent; sorted OrdinalIgnoreCase.
        Assert.Equal(
            new[] { "Policy-Agent", "Stats-Only", "Wallet-Only" },
            statuses.Select(status => status.AgentId).ToArray());

        // Casing preference: the policy entry for "policy-agent" applied to the stats-known
        // "Policy-Agent" (explicit, NOT wildcard) with the statistics-stored casing; the
        // elapsed-only row keeps the spend (and the remaining budget) exactly zero.
        var policyAgent = statuses.Single(status => status.AgentId == "Policy-Agent");
        Assert.False(policyAgent.Policy!.IsWildcard);
        Assert.Equal(50.0, policyAgent.GlobalRemainingUsd);
        Assert.Equal(0.0, policyAgent.CloudSpendUsd);

        // The wildcard covers the stats-known agent WITHOUT an explicit entry.
        Assert.True(statuses.Single(status => status.AgentId == "Stats-Only").Policy!.IsWildcard);

        // "Wallet-Only" is a POLICY-ONLY agent (in the union via its explicit key): explicit
        // (not wildcard) with no caps — unlimited budget, Ok status.
        var walletOnly = statuses.Single(status => status.AgentId == "Wallet-Only");
        Assert.False(walletOnly.Policy!.IsWildcard);
        Assert.Null(walletOnly.GlobalRemainingUsd);
        Assert.Null(walletOnly.RemainingUsd);
        Assert.Equal(WalletEvaluationStatus.Ok, walletOnly.Status);
    }

    // ------------------------------------------------------------------
    //  Live rebinding (IOptionsMonitor)
    // ------------------------------------------------------------------

    [Fact]
    public void LiveRebind_CapChangeAppliesToTheNextEvaluation_WithoutRestart()
    {
        var monitor = MonitorOf(new OllamaRouterOptions()); // no policy ⇒ unlimited
        var sut = CreateWalletSut(monitor);
        Assert.True(sut.GetStatus("agent-a").Unlimited);

        var tightened = new OllamaRouterOptions();
        tightened.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 0.5, enforcement: WalletEnforcement.BlockCloud);
        tightened.Normalize(); // the production normalizer re-applies Normalize() on every rebind
        monitor.SetValue(tightened);

        var status = sut.GetStatus("agent-a");
        Assert.False(status.Unlimited);
        AssertClose(0.5, status.GlobalRemainingUsd);
        Assert.Equal(WalletEvaluationStatus.Ok, status.Status);
    }

    // ------------------------------------------------------------------
    //  Persistence (state/wallets.json)
    // ------------------------------------------------------------------

    [Fact]
    public void Persistence_AdjustmentsRoundTripAcrossInstances_ClearPersists_NoTempResidue()
    {
        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 10);
        var monitor = MonitorOf(options);

        var first = CreateWalletSut(monitor, stateFile: walletFile);
        first.AdjustWallet("agent-a", 5, new DateOnly(2026, 12, 1));
        Assert.True(File.Exists(walletFile));

        // Atomic temp-file write leaves no residue.
        Assert.Empty(Directory.GetFiles(tempDirectory, "wallets.json.tmp-*"));

        // Restart: a fresh instance over the SAME file sees the adjustment + reset date.
        var second = CreateWalletSut(monitor, stateFile: walletFile);
        var status = second.GetStatus("agent-a");
        Assert.Equal(5.0, status.CreditAdjustmentUsd);
        Assert.Equal(new DateOnly(2026, 12, 1), status.GlobalResetDate);
        AssertClose(15.0, status.GlobalRemainingUsd);

        // Clear persists the clean slate for the NEXT instance too.
        second.ClearWallet("agent-a");
        var third = CreateWalletSut(monitor, stateFile: walletFile);
        var cleared = third.GetStatus("agent-a");
        Assert.Equal(0.0, cleared.CreditAdjustmentUsd);
        Assert.Null(cleared.GlobalResetDate);
    }

    [Fact]
    public void Persistence_CorruptFile_FailOpenEmptyState_StillUsable()
    {
        File.WriteAllText(walletFile, "{ this is not json at all ]");

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 10);
        var sut = CreateWalletSut(MonitorOf(options), stateFile: walletFile);

        // Fail open: the corrupt file is treated as an empty store (no throw, zero adjustment).
        Assert.Equal(0.0, sut.GetStatus("agent-a").CreditAdjustmentUsd);

        // The store stays usable and overwrites the corrupt file on the next adjustment.
        sut.AdjustWallet("agent-a", 3, null);
        Assert.Equal(3.0, sut.GetStatus("agent-a").CreditAdjustmentUsd);

        var reloaded = CreateWalletSut(MonitorOf(options), stateFile: walletFile);
        Assert.Equal(3.0, reloaded.GetStatus("agent-a").CreditAdjustmentUsd);
    }

    [Fact]
    public void Persistence_MissingFile_CleanStart_InMemoryModeNeverWrites()
    {
        var monitor = MonitorOf(new OllamaRouterOptions());

        // In-memory mode (null stateFile): adjustments live in memory only — no file ever.
        var inMemory = CreateWalletSut(monitor, stateFile: null);
        inMemory.AdjustWallet("agent-a", 1, null);
        Assert.Equal(1.0, inMemory.GetStatus("agent-a").CreditAdjustmentUsd);
        Assert.Empty(Directory.GetFiles(tempDirectory));

        // File-backed mode over a MISSING file: silent first run, no file before the first write.
        var fileBacked = CreateWalletSut(monitor, stateFile: walletFile);
        Assert.False(File.Exists(walletFile));
        Assert.Equal(0.0, fileBacked.GetStatus("agent-b").CreditAdjustmentUsd);

        fileBacked.AdjustWallet("agent-b", 2, null);
        Assert.True(File.Exists(walletFile));
    }

    [Fact]
    public void Persistence_ShutdownFlushesPendingAdjustments()
    {
        var monitor = MonitorOf(new OllamaRouterOptions());
        var lifetime = new FakeHostApplicationLifetime();
        var sut = CreateWalletSut(monitor, stateFile: walletFile, lifetime: lifetime);

        sut.AdjustWallet("agent-a", 7, null);
        lifetime.StopApplication(); // the registered ApplicationStopped flush is a safety net

        Assert.True(File.Exists(walletFile));
        var reloaded = CreateWalletSut(monitor, stateFile: walletFile);
        Assert.Equal(7.0, reloaded.GetStatus("agent-a").CreditAdjustmentUsd);
    }

    [Fact]
    public void Persistence_NullJsonDocument_FailOpenEmptyState_StillUsable()
    {
        // A valid JSON document that deserializes to null (the literal "null") takes the same
        // fail-open path as a corrupt file: empty store, no throw (never blocks startup).
        File.WriteAllText(walletFile, "null");

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 10);
        var sut = CreateWalletSut(MonitorOf(options), stateFile: walletFile);

        Assert.Equal(0.0, sut.GetStatus("agent-a").CreditAdjustmentUsd);

        // The store stays usable and overwrites the null document on the next adjustment.
        sut.AdjustWallet("agent-a", 2, null);
        var reloaded = CreateWalletSut(MonitorOf(options), stateFile: walletFile);
        Assert.Equal(2.0, reloaded.GetStatus("agent-a").CreditAdjustmentUsd);
    }

    [Fact]
    public void Persistence_SaveFailure_TempCleanedUp_NoThrow_InMemoryStoreIntact()
    {
        // A DIRECTORY at the state-file path makes the atomic File.Move fail (the same-directory
        // temp write succeeds): the finally branch deletes the temp residue and the outer catch
        // swallows the I/O error — adjustments stay in memory, nothing is ever thrown.
        Directory.CreateDirectory(walletFile);

        var options = new OllamaRouterOptions();
        options.Wallets.Agents["agent-a"] = Policy(globalLimitUsd: 10);
        var sut = CreateWalletSut(MonitorOf(options), stateFile: walletFile);

        sut.AdjustWallet("agent-a", 4, null); // must NOT throw

        Assert.Empty(Directory.GetFiles(tempDirectory, "wallets.json.tmp-*")); // temp cleaned up
        Assert.True(Directory.Exists(walletFile)); // the blocker is untouched
        Assert.Equal(4.0, sut.GetStatus("agent-a").CreditAdjustmentUsd); // in-memory store intact
    }

    // ------------------------------------------------------------------
    //  Task #200 additive changes: the durable-key union + HasWalletState
    // ------------------------------------------------------------------

    [Fact]
    public void GetAllStatuses_UnionsDurableWalletKeys_TopUpOnlyAgentsVisible_WildcardExcluded()
    {
        var statistics = CreateStatistics(Day(DateTime.Now.Date, ("Stats-Only", RoutingTarget.Cloud, "m1", 0, 0, 0)));

        var options = new OllamaRouterOptions();
        options.Wallets.Agents[WalletOptions.WildcardKey] = Policy(globalLimitUsd: 5);
        var sut = CreateWalletSut(MonitorOf(options), statistics: statistics, stateFile: walletFile);

        // Decision 2: a top-up for an agent that NEVER called the router and has NO policy
        // must be visible immediately (the durable wallets.json key joins the union).
        sut.AdjustWallet("Ghost-Agent", 5, null);

        var statuses = sut.GetAllStatuses();

        // Sorted OrdinalIgnoreCase; the "*" template key never appears (policy OR state side).
        Assert.Equal(
            new[] { "Ghost-Agent", "Stats-Only" },
            statuses.Select(status => status.AgentId).ToArray());

        // The top-up-only row carries its durable adjustment; the configured "*" fallback
        // applies to it (isWildcard = true — the agent has no explicit policy).
        var ghost = statuses.Single(status => status.AgentId == "Ghost-Agent");
        Assert.Equal(5.0, ghost.CreditAdjustmentUsd);
        Assert.True(ghost.Policy!.IsWildcard); // the configured "*" fallback applies to it
    }

    [Fact]
    public void GetAllStatuses_DurableWildcardKey_IsNeverAddedAsAnAgent()
    {
        // A hand-edited wallets.json "*" entry must never surface as an agent row (the same
        // exclusion rule as the policy-side wildcard key).
        Directory.CreateDirectory(Path.GetDirectoryName(walletFile)!);
        File.WriteAllText(walletFile, """
            { "*": { "CreditAdjustmentUsd": 1, "GlobalResetDate": null } }
            """);

        var sut = CreateWalletSut(MonitorOf(new OllamaRouterOptions()), stateFile: walletFile);

        Assert.Empty(sut.GetAllStatuses());
        // The state probe still sees the raw key (it is a state-level probe, not an agent rule).
        Assert.True(sut.HasWalletState("*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HasWalletState_MirrorsTheDurableStore_WithoutZeroValueAmbiguity(bool preProvisioned)
    {
        var sut = CreateWalletSut(MonitorOf(new OllamaRouterOptions()), stateFile: walletFile);

        Assert.False(sut.HasWalletState("agent-a"));

        if (preProvisioned)
        {
            sut.AdjustWallet("agent-a", 0, null); // a ZERO-valued entry still counts as state
        }

        Assert.True(preProvisioned == sut.HasWalletState("agent-a"));

        sut.ClearWallet("agent-a");
        Assert.False(sut.HasWalletState("agent-a"));
    }
}
