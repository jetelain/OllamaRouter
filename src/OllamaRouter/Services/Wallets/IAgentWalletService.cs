using System.Text.Json.Serialization;
using OllamaRouter.Options;
using OllamaRouter.Services.Monitoring;

namespace OllamaRouter.Services.Wallets;

/// <summary>
/// Wallet evaluation status vocabulary (task #197): the outcome of a budget evaluation for
/// one agent. <see cref="Ok"/> = within budget (or unlimited); <see cref="Warn"/> = over the
/// remaining budget under <see cref="WalletEnforcement.Warn"/> (cost visibility only — traffic
/// is never blocked); <see cref="Blocked"/> = over the remaining budget under a blocking
/// enforcement level (the consumer, task #199, decides the dispatch behaviour). The wire
/// vocabulary (<c>ok</c>/<c>warn</c>/<c>blocked</c>) is mapped by the REST/SDK layer (task #200).
/// </summary>
public enum WalletEvaluationStatus
{
    /// <summary>Within budget (or the agent is unlimited).</summary>
    Ok = 0,

    /// <summary>Over the remaining budget, but enforcement is Warn — visibility only.</summary>
    Warn = 1,

    /// <summary>Over the remaining budget under a blocking enforcement level.</summary>
    Blocked = 2,
}

/// <summary>
/// Immutable snapshot of the policy applied to one agent (task #197): whether it came from the
/// agent's explicit <see cref="WalletOptions.Agents"/> entry or the reserved <c>"*"</c> wildcard
/// fallback, the (already defaulted) enforcement level and the three configured cap fields
/// (null = cap disabled). Mirrors the normalized <see cref="AgentWalletPolicyOptions"/> shape.
/// </summary>
/// <param name="IsWildcard">True when the policy is the <c>"*"</c> wildcard default (the agent has no explicit entry).</param>
/// <param name="Enforcement">The enforcement level (never null — normalization defaults it to Warn).</param>
/// <param name="GlobalLimitUsd">The configured cumulative limit (null = no global cap).</param>
/// <param name="WindowLimitUsd">The configured rolling limit (null = no window cap).</param>
/// <param name="WindowDays">The configured window length in days (null = no window cap).</param>
public sealed record WalletPolicySnapshot(
    bool IsWildcard,
    WalletEnforcement Enforcement,
    double? GlobalLimitUsd,
    double? WindowLimitUsd,
    int? WindowDays);

/// <summary>
/// The full wallet state of one agent (task #197, <see cref="IAgentWalletService.GetStatus"/>):
/// the identity, the applied policy (null iff <see cref="Unlimited"/>), the evaluation status,
/// the spend figures and the remaining budgets. All spend/remaining figures are USD and
/// UNROUNDED in the domain (the 4-decimal rounding is the wire/display convention of the
/// consumers, tasks #199/#200, matching the monitor). Both remaining figures INCLUDE the
/// agent's in-flight reservations (<see cref="InFlightUsd"/>) and are clamped to &gt;= 0.
/// </summary>
/// <param name="AgentId">The normalized agent key (<see cref="AgentIdentity.KeyOf"/>); the statistics-stored casing when the agent is known to the statistics store, otherwise the normalized key.</param>
/// <param name="Unlimited">True iff the agent has NO explicit policy AND no matching <c>"*"</c> wildcard (no gate, no wallet telemetry — consumers apply nothing).</param>
/// <param name="Policy">The applied policy snapshot; null iff <see cref="Unlimited"/>.</param>
/// <param name="Status">The evaluation status for the CURRENT spend (no estimate): a fully exhausted cap surfaces as over-limit even without an estimate.</param>
/// <param name="CloudSpendUsd">Lifetime paid-cloud spend since <c>GlobalResetDate ?? start-of-time</c> (Local/Remote targets contribute $0; success-only statistics — failed/aborted requests are never billed); zero for unlimited agents (their spend is not computed — no policy applies).</param>
/// <param name="WindowSpendUsd">The paid-cloud spend over <c>[today-(WindowDays-1) .. today]</c>; 0 when no window cap is active.</param>
/// <param name="InFlightUsd">The sum of this agent's live reservation leases (parallel in-flight pre-flight estimates).</param>
/// <param name="GlobalRemainingUsd">Null = no global cap; otherwise <c>max(0, GlobalLimitUsd + CreditAdjustmentUsd − CloudSpendUsd − InFlightUsd)</c>.</param>
/// <param name="WindowRemainingUsd">Null = no window cap; otherwise <c>max(0, WindowLimitUsd − WindowSpendUsd − InFlightUsd)</c>.</param>
/// <param name="RemainingUsd">The governing remaining budget: the min of the configured remainders; null = unlimited budget (no caps configured — a policy may still exist).</param>
/// <param name="CreditAdjustmentUsd">The operator's durable top-up from <c>state/wallets.json</c> (may be negative — an operator debit; survives a reset).</param>
/// <param name="GlobalResetDate">The durable reset baseline (null = spend measured since start-of-time).</param>
public sealed record WalletStatus(
    string AgentId,
    bool Unlimited,
    WalletPolicySnapshot? Policy,
    WalletEvaluationStatus Status,
    double CloudSpendUsd,
    double WindowSpendUsd,
    double InFlightUsd,
    double? GlobalRemainingUsd,
    double? WindowRemainingUsd,
    double? RemainingUsd,
    double CreditAdjustmentUsd,
    DateOnly? GlobalResetDate);

/// <summary>
/// The result of one pre-flight budget evaluation (task #197,
/// <see cref="IAgentWalletService.Evaluate"/>): the applied policy's enforcement (null for
/// unlimited agents), the status for the given estimate and the remaining-budget figures the
/// consumer (task #199) renders into its wallet telemetry headers.
/// </summary>
/// <param name="AgentId">The normalized agent key (statistics-stored casing when known).</param>
/// <param name="Unlimited">True iff the agent is unlimited (no policy, no wildcard).</param>
/// <param name="Enforcement">The applied enforcement level; null iff <see cref="Unlimited"/>.</param>
/// <param name="Status">The evaluation status for <see cref="EstimatedCostUsd"/>.</param>
/// <param name="EstimatedCostUsd">The (clamped &gt;= 0) estimate that was evaluated.</param>
/// <param name="RemainingUsd">The governing remaining budget (null = unlimited budget).</param>
/// <param name="GlobalRemainingUsd">The global remaining budget (null = no global cap).</param>
/// <param name="WindowRemainingUsd">The window remaining budget (null = no window cap).</param>
public sealed record WalletEvaluation(
    string AgentId,
    bool Unlimited,
    WalletEnforcement? Enforcement,
    WalletEvaluationStatus Status,
    double EstimatedCostUsd,
    double? RemainingUsd,
    double? GlobalRemainingUsd,
    double? WindowRemainingUsd);

/// <summary>
/// One in-flight cloud-budget reservation (task #197): the lease returned by a successful
/// <see cref="IAgentWalletService.TryReserveCloudBudget"/>. Disposing the lease RELEASES the
/// reserved amount back to the agent's remaining budget. <see cref="Dispose"/> is IDEMPOTENT
/// (a second disposal is a no-op — the in-flight sum never double-decrements) and safe from
/// any thread. Consumers (task #199) must record the request statistics FIRST and dispose the
/// lease afterwards (the transient over-count direction of that order is the safe one).
/// </summary>
public sealed class WalletReservationLease : IDisposable
{
    private int disposed;

    internal WalletReservationLease(string agentKey, double amountUsd, Action<WalletReservationLease> onRelease)
    {
        AgentKey = agentKey;
        AmountUsd = amountUsd;
        this.onRelease = onRelease;
    }

    /// <summary>The normalized agent key (<see cref="AgentIdentity.KeyOf"/>) the reservation belongs to.</summary>
    public string AgentKey { get; }

    /// <summary>The reserved estimated cost in USD (&gt;= 0).</summary>
    public double AmountUsd { get; }

    private readonly Action<WalletReservationLease> onRelease;

    /// <summary>
    /// Releases the reservation (idempotent — only the first disposal removes the lease from
    /// the agent's in-flight ledger).
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            onRelease(this);
        }
    }
}

/// <summary>
/// One agent's durable wallet adjustment entry (<c>state/wallets.json</c>, task #197): the
/// operator's cumulative top-up (added to the global budget; may be negative) and the global
/// reset baseline date. A reset only moves the measurement start point — the top-up SURVIVES
/// it until changed or the wallet is cleared (<see cref="IAgentWalletService.ClearWallet"/>).
/// Persisted via source-generated serialization (Native AOT-safe; STJ handles
/// <see cref="DateOnly"/> natively).
/// </summary>
public sealed class WalletStateEntry
{
    /// <summary>The cumulative operator top-up added to the global budget (may be negative).</summary>
    [JsonInclude]
    public double CreditAdjustmentUsd;

    /// <summary>The global reset baseline (null = spend measured since start-of-time).</summary>
    [JsonInclude]
    public DateOnly? GlobalResetDate;
}

/// <summary>
/// The per-agent Virtual Wallet domain (task #197): evaluates an agent's paid-cloud spend —
/// derived from the success-only <see cref="IAgentStatisticsService"/> counters priced through
/// <see cref="IModelPricingService"/>, gated by <c>MonitorStateBuilder.IsPaidCloudTarget</c>
/// (Local/Remote targets contribute $0; failed/aborted requests are never billed) — against
/// the live <see cref="WalletOptions"/> policies (cumulative global cap + rolling temporal
/// cap), and tracks in-flight reservations so parallel pre-flight estimates cannot overdraft
/// a remaining cap. Durable operator adjustments/resets live in <c>state/wallets.json</c>
/// (atomic, fail-open) and never mutate the historical statistics counters.
/// </summary>
public interface IAgentWalletService
{
    /// <summary>
    /// Evaluates <paramref name="estimatedCostUsd"/> (clamped &gt;= 0) against the agent's
    /// remaining budget: <see cref="WalletEvaluationStatus.Ok"/> when unlimited, when no cap
    /// is configured or when the estimate fits; <see cref="WalletEvaluationStatus.Warn"/> when
    /// over-limit under Warn enforcement; <see cref="WalletEvaluationStatus.Blocked"/> when
    /// over-limit under a blocking level. Never throws.
    /// </summary>
    /// <param name="agentId">The raw agent identity (normalized via <see cref="AgentIdentity.KeyOf"/>; null/whitespace → the <c>"_unattributed"</c> row).</param>
    /// <param name="estimatedCostUsd">The pre-flight cost estimate in USD (negatives clamp to 0).</param>
    WalletEvaluation Evaluate(string? agentId, double estimatedCostUsd);

    /// <summary>
    /// The full current wallet state of one agent (no estimate): a fully exhausted cap surfaces
    /// as over-limit (<see cref="WalletEvaluationStatus.Warn"/>/<see cref="WalletEvaluationStatus.Blocked"/>)
    /// even with a zero estimate. Never returns null; never throws.
    /// </summary>
    WalletStatus GetStatus(string? agentId);

    /// <summary>
    /// The wallet state of EVERY relevant agent: the union of the EXPLICIT policy keys (the
    /// <c>"*"</c> template key itself is EXCLUDED — it is not an agent), the agents known
    /// to the statistics store and the agents with a DURABLE wallet entry in
    /// <c>state/wallets.json</c> (task #200 decision 2 — a top-up-only agent must be visible
    /// immediately; the <c>"*"</c> template key is excluded here too, consistent with the
    /// policy-key rule), deduplicated case-insensitively (statistics-stored casing
    /// preferred) and sorted by agent id (OrdinalIgnoreCase).
    /// </summary>
    IReadOnlyList<WalletStatus> GetAllStatuses();

    /// <summary>
    /// True when the agent has a DURABLE wallet entry in <c>state/wallets.json</c> (a stored
    /// top-up and/or reset baseline — task #200). Needed because <see cref="GetStatus"/>
    /// cannot distinguish "no stored entry" from "zero-valued entry"; backs the management
    /// API's known-agent rule for GET-single/DELETE (decision 2).
    /// </summary>
    bool HasWalletState(string agentId);

    /// <summary>
    /// Applies a durable adjustment to the agent's wallet: a non-null
    /// <paramref name="adjustmentDeltaUsd"/> is ADDED to the stored top-up (null = unchanged;
    /// a negative delta is a legal operator debit) and/or a non-null
    /// <paramref name="globalResetDate"/> moves the global measurement start point (null =
    /// unchanged; the stored top-up SURVIVES a reset). Persists immediately (atomic write,
    /// fail-open on I/O failure — logged, never thrown). Fail-fast on a blank
    /// <paramref name="agentId"/> or a non-finite delta (trusted internal consumers).
    /// </summary>
    void AdjustWallet(string agentId, double? adjustmentDeltaUsd, DateOnly? globalResetDate);

    /// <summary>
    /// Removes the agent's durable entry entirely (clean-slate: both the top-up AND the reset
    /// date) — the DELETE primitive of the management API (task #200). Idempotent (a no-op
    /// when the agent has no stored entry); never throws on I/O failure. Fail-fast on a blank
    /// <paramref name="agentId"/>.
    /// </summary>
    void ClearWallet(string agentId);

    /// <summary>
    /// Atomically reserves <paramref name="estimatedCostUsd"/> (clamped &gt;= 0) of cloud budget
    /// for the agent: under a blocking enforcement level the call returns <c>false</c> (with a
    /// null lease) when the agent's actual spend + in-flight reservations + the estimate would
    /// exceed ANY configured cap; under Warn enforcement it ALWAYS returns <c>true</c> (the
    /// lease is still tracked for in-flight telemetry). Unlimited agents return <c>true</c>
    /// with a null lease (nothing to track). On <c>true</c> under a policy, the caller owns the
    /// returned <see cref="WalletReservationLease"/> and MUST dispose it when the request
    /// completes (idempotent; releases the reservation).
    /// </summary>
    /// <param name="agentId">The raw agent identity (normalized via <see cref="AgentIdentity.KeyOf"/>).</param>
    /// <param name="estimatedCostUsd">The pre-flight cost estimate in USD (negatives clamp to 0).</param>
    /// <param name="lease">The reservation lease on success under a policy; null otherwise.</param>
    bool TryReserveCloudBudget(string? agentId, double estimatedCostUsd, out WalletReservationLease? lease);

    /// <summary>
    /// Estimates the cloud cost of one upcoming LLM call (the pre-flight estimator of task
    /// #199; the designated extension point for per-image pricing, task #198). Token arguments
    /// clamp to &gt;= 0; the prompt side prices entirely as fresh input (pre-flight has no
    /// cached-token knowledge). A null/blank <paramref name="targetName"/> prices target-
    /// agnostically (the conservative cloud rate); a FOUND non-paid-cloud target returns
    /// <c>0.0</c> (local/remote calls never consume cloud budget); the Cloud pseudo-target
    /// prices target-agnostically; a found paid target prices through the target-scoped
    /// cascade; an UNKNOWN named target defensively prices target-scoped so the
    /// <c>target:model</c> config cascade still applies. Never throws.
    /// </summary>
    /// <param name="targetName">The target the call will be dispatched to (null/blank = target-agnostic).</param>
    /// <param name="modelName">The model name (null/blank/unpriced → the global fallback rates).</param>
    /// <param name="estimatedPromptTokens">The estimated prompt-token count (from the buffered request body, task #199).</param>
    /// <param name="estimatedOutputTokens">The estimated output-token count (typically <see cref="WalletOptions.EstimatedOutputTokens"/>).</param>
    double EstimateLlmCallCost(string? targetName, string? modelName, int estimatedPromptTokens, int estimatedOutputTokens);
}
