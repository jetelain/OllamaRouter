using OllamaRouter.Services.Routing;

namespace OllamaRouter.Services.Monitoring;

public interface IActivityStatisticsService
{
    /// <summary>
    /// Records the token usage of a request log entry toward the daily statistics.
    /// </summary>
    void Add(ActivityLogEntry activityLogEntry);

    /// <summary>
    /// Returns a snapshot of the aggregated token usage: per target and overall total, for the
    /// current day and for the last 7 days (today plus the 6 previous days). Statistics are
    /// persisted to disk, so they survive process restarts.
    /// </summary>
    ActivityStatisticsSnapshot GetSnapshot();
}

/// <summary>
/// Read-only snapshot of the persisted activity statistics.
/// </summary>
/// <param name="Today">Per-target counters of the current day (every fleet target, zero-filled).</param>
/// <param name="TodayTotal">Overall total of the current day.</param>
/// <param name="Last7Days">Per-target counters of the last 7 days (every fleet target, zero-filled).</param>
/// <param name="Last7DaysTotal">Overall total of the last 7 days.</param>
/// <param name="TodayByModel">
/// Task #178: the per-target → per-model breakdown of <paramref name="Today"/> (a target
/// appears only when it has ≥1 recorded model entry). Optional trailing parameter — null
/// from producers that do not populate the breakdown (e.g. test mocks); the per-target maps
/// above stay authoritative for display.
/// </param>
/// <param name="Last7DaysByModel">
/// Task #178: the per-target → per-model breakdown of <paramref name="Last7Days"/> (same
/// semantics as <paramref name="TodayByModel"/>).
/// </param>
public sealed record ActivityStatisticsSnapshot(
    IReadOnlyDictionary<RoutingTarget, ActivityStatisticsTotals> Today,
    ActivityStatisticsTotals TodayTotal,
    IReadOnlyDictionary<RoutingTarget, ActivityStatisticsTotals> Last7Days,
    ActivityStatisticsTotals Last7DaysTotal,
    IReadOnlyDictionary<RoutingTarget, IReadOnlyDictionary<string, ActivityStatisticsTotals>>? TodayByModel = null,
    IReadOnlyDictionary<RoutingTarget, IReadOnlyDictionary<string, ActivityStatisticsTotals>>? Last7DaysByModel = null);
