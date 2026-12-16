using OllamaRouter.Services.Routing;

namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// Durable per-AGENT daily usage statistics (task #179): the same success-only counting
/// semantics as <see cref="IActivityStatisticsService"/>, additionally keyed by the request's
/// agent identity (<c>X-OllamaRouter-Agent-Id</c> / the resolved <c>process:&lt;Name&gt;</c>
/// local client identity), so operators can see per-agent usage and accurate costs over
/// time. Counters are RAW (no cost figures are ever persisted — cost/savings are computed
/// at READ time from the current pricing, so pricing updates re-price historical usage).
/// </summary>
public interface IAgentStatisticsService
{
    /// <summary>
    /// Records a completed request toward the per-agent daily statistics (success-only
    /// counting semantics, identical to <see cref="IActivityStatisticsService.Add"/>: failed
    /// requests contribute NOTHING; a successful completion without daemon-reported usage
    /// records elapsed time only). The entry's <see cref="ActivityLogEntry.AgentId"/> is
    /// normalized (trimmed; case-insensitive keying; length-capped; null/whitespace → the
    /// well-known <c>"_unattributed"</c> row) by a single shared derivation point.
    /// </summary>
    void Add(ActivityLogEntry activityLogEntry);

    /// <summary>
    /// All known agents with their today / last-7-days (today + the previous 6 days) /
    /// all-stored-days (lifetime) raw-counter blocks and last-seen timestamp. The store is
    /// persisted to disk, so it survives process restarts. The list ORDERING is applied by
    /// the endpoint (most-recently-active first), not here — mirrors the session-store split.
    /// </summary>
    AgentStatisticsSnapshot GetSnapshot();

    /// <summary>
    /// One agent's full detail: lifetime totals, today / last-7-days blocks, the per-day
    /// breakdown (all stored days of the agent, ascending) and the lifetime per-target →
    /// per-model counter breakdown. The <c>agentId</c> is resolved CASE-INSENSITIVELY
    /// (first-seen casing is returned); <c>null</c> when the agent is unknown.
    /// </summary>
    AgentStatisticsDetail? TryGetAgent(string agentId);

    /// <summary>
    /// FAST in-memory window read (no disk I/O) for the future wallet/budget-enforcement
    /// middleware: the agent's summed raw counters over the INCLUSIVE calendar-day window
    /// <paramref name="from"/>…<paramref name="to"/>. <c>null</c> when the agent is unknown;
    /// a zero-totals record when the agent is known but no stored day falls inside the window.
    /// </summary>
    AgentUsageTotals? TryGetAgentTotals(string agentId, DateOnly from, DateOnly to);

    /// <summary>
    /// FAST in-memory windowed per-<c>(Target, Model)</c> read (no disk I/O; task #197) for the
    /// Virtual Wallet evaluator: the agent's raw counters summed per target/model pair over the
    /// INCLUSIVE calendar-day window <paramref name="from"/>…<paramref name="to"/> (a <c>null</c>
    /// bound is unbounded on that side; both <c>null</c> = ALL stored days; <c>from</c> &gt;
    /// <c>to</c> is naturally empty). The <c>agentId</c> is resolved CASE-INSENSITIVELY (the
    /// shared <see cref="AgentIdentity.KeyOf"/> keying). <c>null</c> when the agent is UNKNOWN;
    /// an EMPTY list when the agent is known but no stored day falls inside the window. Rows are
    /// merged across all matching days and deterministically ordered by target name
    /// (OrdinalIgnoreCase) then model key (Ordinal).
    /// </summary>
    IReadOnlyList<AgentUsageTargetModels>? TryGetAgentWindowTargetModels(string agentId, DateOnly? from, DateOnly? to);
}

/// <summary>
/// Raw counters for one window (task #179): requests + input tokens (CACHED INCLUSIVE;
/// cached reported separately as a subset) + output tokens + cumulative elapsed time.
/// <see cref="ElapsedMilliseconds"/> is <c>long</c> end-to-end (the wire DTO renders it as
/// <c>double</c>, the session convention).
/// </summary>
public sealed record AgentUsageTotals(
    int Requests,
    int InputTokens,
    int CachedInputTokens,
    int OutputTokens,
    long ElapsedMilliseconds);

/// <summary>
/// One agent row of <see cref="AgentStatisticsSnapshot"/> (task #179): the stored agent key
/// (first-seen casing), the agent's last-seen timestamp and the raw-counter blocks for
/// today / the last 7 days / all stored days (lifetime). Cost figures are NOT part of the
/// read model — the endpoints compute them at read time through the shared monitor cost math.
/// </summary>
public sealed record AgentStatisticsAgent(
    string AgentId,
    DateTimeOffset LastSeenAt,
    AgentUsageTotals Today,
    AgentUsageTotals Last7Days,
    AgentUsageTotals Total);

/// <summary>
/// Read-only snapshot of all known agents (task #179); unsorted (the endpoint applies the
/// most-recently-active-first ordering).
/// </summary>
public sealed record AgentStatisticsSnapshot(IReadOnlyList<AgentStatisticsAgent> Agents);

/// <summary>
/// One stored day of one agent (task #179): the calendar day and the day's summed raw
/// counters (the sums over the day's per-target buckets).
/// </summary>
public sealed record AgentUsageDay(DateTime Date, AgentUsageTotals Totals);

/// <summary>
/// One model of one target of one agent's LIFETIME breakdown (task #179): the stored model
/// key (raw trimmed name; <see cref="ModelUsage.FallbackKey"/> for model-less data) and the
/// lifetime raw counters. Raw counters only (no cost figures — D3).
/// </summary>
public sealed record AgentUsageModel(string Model, AgentUsageTotals Totals);

/// <summary>
/// One <c>(Target, Model)</c> row of an agent's windowed raw counters (task #197, the read
/// model of <see cref="IAgentStatisticsService.TryGetAgentWindowTargetModels"/>): the stored
/// target (first-seen casing of the first matching day; case-insensitive grouping), the stored
/// model key (raw trimmed name; <see cref="ModelUsage.FallbackKey"/> for model-less data) and
/// the counters summed across ALL matching days. Raw counters only (no cost figures — the
/// wallet evaluator prices the rows at read time through <c>IModelPricingService</c>).
/// </summary>
public sealed record AgentUsageTargetModels(RoutingTarget Target, string Model, AgentUsageTotals Totals);

/// <summary>
/// One target of one agent's LIFETIME breakdown (task #179): the stored target name, the
/// lifetime raw counters (always equal to the sum over the nested models — invariant by
/// construction) and the nested per-model rows.
/// </summary>
public sealed record AgentUsageTarget(
    string Target,
    AgentUsageTotals Totals,
    IReadOnlyList<AgentUsageModel> Models);

/// <summary>
/// The full detail of one agent (task #179, <see cref="IAgentStatisticsService.TryGetAgent"/>):
/// the stored agent key (first-seen casing), last-seen timestamp, today / last-7-days /
/// lifetime counter blocks, the per-day rows (all stored days, ascending) and the lifetime
/// per-target → per-model breakdown (sorted by target name; the endpoint re-applies the
/// configured fleet order, Cloud last, historical appended).
/// </summary>
public sealed record AgentStatisticsDetail(
    string AgentId,
    DateTimeOffset LastSeenAt,
    AgentUsageTotals Today,
    AgentUsageTotals Last7Days,
    AgentUsageTotals Total,
    IReadOnlyList<AgentUsageDay> Days,
    IReadOnlyList<AgentUsageTarget> Targets);
