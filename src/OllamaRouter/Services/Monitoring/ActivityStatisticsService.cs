using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// Tracks token usage per <see cref="RoutingTarget"/> and calendar day, persisted to JSON so that
/// counters survive process restarts. See <see cref="GetSnapshot"/> for the data shape exposed
/// to callers.
/// </summary>
public class ActivityStatisticsService : IActivityStatisticsService
{
    // Statistics are saved when the day rolls over and on application shutdown; this periodic
    // save additionally limits data loss to at most SaveInterval of token counts if the process
    // exits unexpectedly (crash, kill) while keeping the write frequency low.
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

    // Latest day bucket; when set, this is the last element of all.
    private volatile ActivityStatisticsDate? today;

    // Guards the structural state (all, today, isLoaded). The per-target counters are mutated
    // with Interlocked, so the lock only protects reads/writes of the whole structure.
    private readonly object gate = new();

    // All day buckets (oldest first), loaded from disk once.
    private readonly List<ActivityStatisticsDate> all = new();
    private readonly string statsFile;
    // Fleet targets (configured targets + the Cloud pseudo-target) that new day buckets are
    // pre-populated with, and that aggregation zero-fills. Resolved live so targets added
    // dynamically via the Setup API are seen immediately without a restart.
    private readonly Func<IReadOnlyList<RoutingTarget>> targetsProvider;
    private bool isLoaded;
    // TickCount64 of the last successful save; used for throttling by SaveThrottled.
    private long lastSaveAt;
    private readonly ILogger<ActivityStatisticsService> logger;

    public ActivityStatisticsService(
        string statsFile,
        IReadOnlyList<RoutingTarget> targets,
        IHostApplicationLifetime lifetime,
        ILogger<ActivityStatisticsService> logger)
        : this(statsFile, () => targets, lifetime, logger)
    {
    }

    public ActivityStatisticsService(
        string statsFile,
        IOptionsMonitor<OllamaRouterOptions> options,
        IHostApplicationLifetime lifetime,
        ILogger<ActivityStatisticsService> logger)
        : this(
            statsFile,
            () => OllamaRouterServiceCollectionExtensions.BuildFleetTargets(options.CurrentValue),
            lifetime,
            logger)
    {
    }

    private ActivityStatisticsService(
        string statsFile,
        Func<IReadOnlyList<RoutingTarget>> targetsProvider,
        IHostApplicationLifetime lifetime,
        ILogger<ActivityStatisticsService> logger)
    {
        this.statsFile = statsFile;
        this.targetsProvider = targetsProvider;
        this.logger = logger;

        lifetime.ApplicationStopped.Register(Save);
    }

    private IReadOnlyList<RoutingTarget> GetCurrentTargets() =>
        targetsProvider()
            .Where(target => !string.IsNullOrWhiteSpace(target.Value))
            .GroupBy(target => target.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

    /// <summary>
    /// Records the entry's contribution toward the daily statistics: every COMPLETED SUCCESSFUL
    /// request accumulates its wall-clock <see cref="ActivityLogEntry.ElapsedMilliseconds"/>
    /// (defensively clamped to >= 0) because the node consumes electricity whether or not the
    /// daemon reported usage tokens (task #84); the request/token counters are additionally
    /// recorded only when the router reported actual response tokens (estimated outputs are
    /// never counted; failed requests never count). The prompt count falls back to the
    /// estimate when the router did not report actual prompt tokens.
    /// </summary>
    public void Add(ActivityLogEntry activityLogEntry)
    {
        if (!activityLogEntry.Success || string.IsNullOrWhiteSpace(activityLogEntry.Target.Value))
        {
            return;
        }

        // Task #178: the per-model key (raw trimmed model name, empty/whitespace → the
        // FallbackKey; the middleware's "unknown" fallback name is a legitimate key).
        var model = ModelUsage.KeyOf(activityLogEntry.Model);

        var elapsedMs = Math.Max(0.0, (double)activityLogEntry.ElapsedMilliseconds);
        var actualOutput = activityLogEntry.ActualResponseTokens;

        if (actualOutput is null)
        {
            // Electricity flows even when the daemon reports no usage (task #84); the
            // request/token counters stay untouched (pre-existing semantics for
            // usage-less entries). The elapsed time IS attributed to the model key
            // (task #178) with zero request/token counters.
            AddElapsed(activityLogEntry.Target, model, elapsedMs);
            return;
        }

        var actualInput = activityLogEntry.ActualPromptTokens ?? activityLogEntry.EstimatedPromptTokens;

        // Cached is a subset of the total input tokens; a missing cached count counts as 0,
        // and a corrupt cached > input value is clamped to the final input total.
        var cachedInput = Math.Clamp(activityLogEntry.CachedInputTokens ?? 0, 0, actualInput);

        Add(target: activityLogEntry.Target, model: model, inputTokens: actualInput, outputTokens: actualOutput.Value, cachedInputTokens: cachedInput, elapsedMs: elapsedMs);
    }

    // Adds ONLY the elapsed time of a completed successful request without usage counters
    // (task #84); thread-safe like <see cref="Add"/>.
    private void AddElapsed(RoutingTarget target, string model, double elapsedMs)
    {
        var current = GetToday().GetOrAdd(target, _ => new ActivityStatisticsEntry());
        // GetOrAdd is ATOMIC (the Models dictionary is a ConcurrentDictionary — Add runs
        // lock-free on the request path, so a plain check-then-insert race would lose
        // increments to the per-model breakdown and let Save/GetSnapshot observe a
        // half-mutated dictionary).
        var modelEntry = current.Models.GetOrAdd(model, _ => new ActivityStatisticsEntry());
        Interlocked.Add(ref current.TotalElapsedMilliseconds, (long)elapsedMs);
        Interlocked.Add(ref modelEntry.TotalElapsedMilliseconds, (long)elapsedMs);

        SaveThrottled();
    }

    // Increments today's counters; all counter reads/writes go through Interlocked, so this
    // is thread-safe even though multiple request-handling threads call it concurrently.
    // Task #178: the per-model entry is incremented with the SAME values, so the target
    // total always equals the sum over its per-model entries (invariant by construction).
    private void Add(RoutingTarget target, string model, int inputTokens, int outputTokens, int cachedInputTokens, double elapsedMs)
    {
        var current = GetToday().GetOrAdd(target, _ => new ActivityStatisticsEntry());
        // GetOrAdd is ATOMIC (see AddElapsed — the per-model dictionary is shared across
        // lock-free request threads).
        var modelEntry = current.Models.GetOrAdd(model, _ => new ActivityStatisticsEntry());
        Interlocked.Increment(ref current.TotalRequests);
        Interlocked.Add(ref current.TotalInputTokens, inputTokens);
        Interlocked.Add(ref current.TotalOutputTokens, outputTokens);
        Interlocked.Add(ref current.TotalCachedInputTokens, cachedInputTokens);
        Interlocked.Add(ref current.TotalElapsedMilliseconds, (long)elapsedMs);
        Interlocked.Increment(ref modelEntry.TotalRequests);
        Interlocked.Add(ref modelEntry.TotalInputTokens, inputTokens);
        Interlocked.Add(ref modelEntry.TotalOutputTokens, outputTokens);
        Interlocked.Add(ref modelEntry.TotalCachedInputTokens, cachedInputTokens);
        Interlocked.Add(ref modelEntry.TotalElapsedMilliseconds, (long)elapsedMs);

        SaveThrottled();
    }

    // Lock-free throttled save: the first caller that wins the CompareExchange on lastSaveAt
    // triggers an async Save; every other caller within SaveInterval returns immediately.
    private void SaveThrottled()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastSaveAt);
        if (now - last < SaveInterval.TotalMilliseconds ||
            Interlocked.CompareExchange(ref lastSaveAt, now, last) != last)
        {
            return;
        }

        Task.Run(Save);
    }

    /// <inheritdoc/>
    public ActivityStatisticsSnapshot GetSnapshot()
    {
        lock (gate)
        {
            if (!isLoaded)
            {
                Load();
            }

            var todayDate = DateTime.Now.Date;
            var last7Days = all.Where(d => d.Date >= todayDate.AddDays(-6)).ToList();

            var currentTargets = GetCurrentTargets();
            var last7ByTarget = AggregateByTarget(last7Days, currentTargets);
            var todayByTarget = AggregateByTarget(last7Days.Where(d => d.Date == todayDate), currentTargets);

            return new ActivityStatisticsSnapshot(
                Today: todayByTarget,
                TodayTotal: Total(todayByTarget),
                Last7Days: last7ByTarget,
                Last7DaysTotal: Total(last7ByTarget),
                TodayByModel: AggregateByModel(last7Days.Where(d => d.Date == todayDate)),
                Last7DaysByModel: AggregateByModel(last7Days));
        }
    }

    // Sums the given day buckets into a per-target totals dictionary; every fleet target
    // appears in the result (zero-filled when a target never received traffic).
    private static Dictionary<RoutingTarget, ActivityStatisticsTotals> AggregateByTarget(
        IEnumerable<ActivityStatisticsDate> days,
        IReadOnlyList<RoutingTarget> currentTargets)
    {
        var totals = currentTargets
            .ToDictionary(target => target, _ => (Requests: 0, InputTokens: 0, OutputTokens: 0, CachedInputTokens: 0, ElapsedMilliseconds: 0.0));

        foreach (var day in days)
        {
            foreach (var (target, entry) in day.Statistics)
            {
                if (!totals.TryGetValue(target, out var current))
                {
                    continue;
                }

                totals[target] = (
                    current.Requests + entry.TotalRequests,
                    current.InputTokens + entry.TotalInputTokens,
                    current.OutputTokens + entry.TotalOutputTokens,
                    current.CachedInputTokens + entry.TotalCachedInputTokens,
                    current.ElapsedMilliseconds + entry.TotalElapsedMilliseconds);
            }
        }

        return totals.ToDictionary(
            pair => pair.Key,
            pair => new ActivityStatisticsTotals(
                pair.Value.Requests,
                pair.Value.InputTokens,
                pair.Value.OutputTokens,
                pair.Value.CachedInputTokens,
                pair.Value.ElapsedMilliseconds));
    }

    // Task #178: sums the per-model entries of the given day buckets into a per-target →
    // per-model totals dictionary, over the SAME day windows as <see cref="AggregateByTarget"/>
    // (the per-model maps are the source of truth for the cost math). A target appears only
    // when it has ≥1 recorded model entry (zero-filled targets without traffic are absent).
    private static Dictionary<RoutingTarget, IReadOnlyDictionary<string, ActivityStatisticsTotals>> AggregateByModel(
        IEnumerable<ActivityStatisticsDate> days)
    {
        var mutable = new Dictionary<RoutingTarget, Dictionary<string, ActivityStatisticsTotals>>();
        foreach (var day in days)
        {
            foreach (var (target, entry) in day.Statistics)
            {
                if (entry.Models is not { Count: > 0 } models)
                {
                    continue;
                }

                var perModel = mutable.TryGetValue(target, out var existing)
                    ? existing
                    : mutable[target] = new Dictionary<string, ActivityStatisticsTotals>();
                foreach (var (model, modelEntry) in models)
                {
                    var current = perModel.TryGetValue(model, out var found) ? found : new ActivityStatisticsTotals(0, 0, 0, 0, 0);
                    perModel[model] = new ActivityStatisticsTotals(
                        current.Requests + modelEntry.TotalRequests,
                        current.InputTokens + modelEntry.TotalInputTokens,
                        current.OutputTokens + modelEntry.TotalOutputTokens,
                        current.CachedInputTokens + modelEntry.TotalCachedInputTokens,
                        current.ElapsedMilliseconds + modelEntry.TotalElapsedMilliseconds);
                }
            }
        }

        return mutable.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, ActivityStatisticsTotals>)pair.Value);
    }

    // Combines a per-target dictionary into a single overall total.
    private static ActivityStatisticsTotals Total(IReadOnlyDictionary<RoutingTarget, ActivityStatisticsTotals> byTarget)
    {
        return new ActivityStatisticsTotals(
            byTarget.Values.Sum(t => t.Requests),
            byTarget.Values.Sum(t => t.InputTokens),
            byTarget.Values.Sum(t => t.OutputTokens),
            byTarget.Values.Sum(t => t.CachedInputTokens),
            byTarget.Values.Sum(t => t.ElapsedMilliseconds));
    }

    // Returns today's per-target counters, creating a new day bucket under gate when the
    // calendar day has rolled over. Double-checked locking keeps the fast path on the hot
    // request path lock-free. When a new bucket is added it is persisted asynchronously so the
    // day boundary survives a crash.
    private ConcurrentDictionary<RoutingTarget, ActivityStatisticsEntry> GetToday()
    {
        var date = DateTime.Now.Date;
        var currentToday = today;
        if (currentToday == null || currentToday.Date != date)
        {
            lock (gate)
            {
                if (!isLoaded)
                {
                    Load();
                }
                currentToday = today;
                if (currentToday == null || currentToday.Date != date)
                {
                    var statistics = new ConcurrentDictionary<RoutingTarget, ActivityStatisticsEntry>();
                    foreach (var target in GetCurrentTargets())
                    {
                        statistics[target] = new ActivityStatisticsEntry();
                    }

                    currentToday = new ActivityStatisticsDate()
                    {
                        Date = date,
                        // A new day bucket is pre-populated with one entry per fleet target.
                        Statistics = statistics
                    };
                    all.Add(currentToday);
                    today = currentToday;

                    Task.Run(Save);
                }
            }
        }
        return currentToday.Statistics;
    }

    // Loads persisted day buckets once (must be called with gate held). A missing or corrupt
    // file is logged and treated as "no history".
    private void Load()
    {
        isLoaded = true;
        if (File.Exists(statsFile))
        {
            try
            {
                var json = File.ReadAllText(statsFile);
                var loaded = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.ListActivityStatisticsDate);
                if (loaded != null)
                {
                    // Task #178 one-time legacy migration: pre-per-model files carry no
                    // "Models" entries — any target entry with a non-zero counter is promoted
                    // into the fallback model key so the per-model cost math sees exactly the
                    // totals the target-level counters carry. The next Save() rewrites the
                    // file in the upgraded shape (no data loss).
                    foreach (var day in loaded)
                    {
                        day.Statistics ??= new ConcurrentDictionary<RoutingTarget, ActivityStatisticsEntry>();
                        foreach (var (_, entry) in day.Statistics)
                        {
                            MigrateLegacyEntry(entry);
                        }
                    }

                    all.AddRange(loaded);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error loading activity statistics");
            }
            today = all.LastOrDefault();
        }
    }

    /// <summary>
    /// Task #178 legacy migration (shared shape with the session store): when a loaded target
    /// entry has no per-model entries but carries non-zero target-level counters, copies the
    /// target-level counters into <see cref="ModelUsage.FallbackKey"/>. All-zero (empty) entries
    /// stay zero/empty. Idempotent; pure in-memory (the next <see cref="Save"/> persists the
    /// upgraded shape).
    /// </summary>
    internal static void MigrateLegacyEntry(ActivityStatisticsEntry entry)
    {
        if (entry.Models is { Count: > 0 })
        {
            return;
        }

        if (entry.TotalRequests == 0 && entry.TotalInputTokens == 0 && entry.TotalOutputTokens == 0 &&
            entry.TotalCachedInputTokens == 0 && entry.TotalElapsedMilliseconds == 0)
        {
            return;
        }

        entry.Models[ModelUsage.FallbackKey] = new ActivityStatisticsEntry
        {
            TotalRequests = entry.TotalRequests,
            TotalInputTokens = entry.TotalInputTokens,
            TotalOutputTokens = entry.TotalOutputTokens,
            TotalCachedInputTokens = entry.TotalCachedInputTokens,
            TotalElapsedMilliseconds = entry.TotalElapsedMilliseconds
        };
    }

    /// <summary>
    /// Persists all day buckets to the stats file (creating the directory when necessary).
    /// Registered on application shutdown, fired on day rollover, and called periodically by
    /// <see cref="SaveThrottled"/>; I/O errors are logged, not thrown.
    /// </summary>
    public void Save()
    {
        lock (gate)
        {
            if (!isLoaded)
            {
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(statsFile);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                File.WriteAllText(statsFile, JsonSerializer.Serialize(all, OllamaRouterJsonSerializerContext.Default.ListActivityStatisticsDate));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error saving activity statistics");
            }
        }
    }

}

/// <summary>
/// Raw counters for a single RoutingTarget within one day.
/// </summary>
public class ActivityStatisticsEntry
{
    // Counters are Interlocked-mutated public fields; JsonInclude makes them (de)serializable
    // without having to set IncludeFields on the serializer options.
    [JsonInclude]
    public int TotalInputTokens;
    [JsonInclude]
    public int TotalOutputTokens;
    [JsonInclude]
    public int TotalRequests;
    // Total cached prompt tokens across all requests for this target on this day (a subset of
    // TotalInputTokens; absent in legacy persisted files ⇒ defaults to 0 on load).
    [JsonInclude]
    public int TotalCachedInputTokens;
    // Cumulative GPU time (milliseconds) of completed SUCCESSFUL requests for this target on
    // this day (task #84; absent in legacy persisted files ⇒ defaults to 0 on load). Kept as
    // long so the counter stays lock-free (Interlocked.Add) and exact for millisecond values.
    [JsonInclude]
    public long TotalElapsedMilliseconds;

    /// <summary>
    /// Task #178: the same raw counters broken down by the model that produced them
    /// (self-recursive reuse of this class; identical counter shape). The per-target counters
    /// above stay authoritative for display; this breakdown is the source of truth for the
    /// cost math. Pre-task-#178 persisted files carry no such entries (empty on load; the
    /// non-zero legacy totals are migrated into the <see cref="ModelUsage.FallbackKey"/> key).
    /// New day buckets are pre-populated with an empty dictionary by the service.
    /// <para>
    /// A <see cref="ConcurrentDictionary{TKey,TValue}"/> (not a plain <c>Dictionary</c>):
    /// <see cref="ActivityStatisticsService.Add"/> mutates it lock-free from the request path
    /// while <c>GetSnapshot</c>/<c>Save</c> enumerate it under the class gate — a plain
    /// dictionary would race (lost increments on concurrent first-insert of the same model
    /// and enumeration exceptions on the monitor endpoint). The counters of an entry are
    /// still Interlocked-mutated through the stable reference returned by <c>GetOrAdd</c>.
    /// Serializes to the SAME JSON object shape as a plain dictionary.
    /// </para>
    /// </summary>
    public ConcurrentDictionary<string, ActivityStatisticsEntry> Models { get; set; } = new();
}

/// <summary>
/// One calendar day of statistics; new buckets are pre-populated by the service with one entry
/// per fleet target (configured targets + the Cloud pseudo-target).
/// </summary>
public class ActivityStatisticsDate
{
    public DateTime Date { get; set; }

    public ConcurrentDictionary<RoutingTarget, ActivityStatisticsEntry> Statistics { get; set; } = new();
}
