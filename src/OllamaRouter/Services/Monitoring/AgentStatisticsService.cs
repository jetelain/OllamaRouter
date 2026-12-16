using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// Agent identity normalization for the per-agent daily statistics (task #179): the SINGLE
/// derivation point shared by the store and the endpoints. Keys are the RAW TRIMMED agent
/// ID; dictionary keying is case-INSENSITIVE (the comparers carry the rule) with the
/// FIRST-SEEN casing preserved on the wire; null/whitespace-only IDs map to the well-known
/// <see cref="UnattributedKey"/> row (requests without an identity are never dropped);
/// values longer than <see cref="MaxAgentIdLength"/> are TRUNCATED to the first
/// <see cref="MaxAgentIdLength"/> chars (mirrors the sticky-routing 256-char cap, but
/// truncated — never dropped — so a hostile oversized header can neither bloat the store
/// nor lose the attribution).
/// </summary>
public static class AgentIdentity
{
    /// <summary>The well-known row for requests without an agent identity (null/whitespace).</summary>
    public const string UnattributedKey = "_unattributed";

    /// <summary>Maximum stored agent ID length (the sticky-routing cap, 256 chars).</summary>
    public const int MaxAgentIdLength = 256;

    /// <summary>Derives the per-agent dictionary key (see the class summary for the rules).</summary>
    public static string KeyOf(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return UnattributedKey;
        }

        return trimmed.Length <= MaxAgentIdLength ? trimmed : trimmed[..MaxAgentIdLength];
    }
}

/// <summary>
/// Durable per-agent, per-day usage statistics (task #179). Mirrors the
/// <see cref="ActivityStatisticsService"/> structure (lock-free <see cref="Add"/> on the
/// request path via Interlocked counters + atomic <c>ConcurrentDictionary</c> mutations,
/// double-checked day-rollover, ~30 s throttled background saves, fail-open load) plus the
/// <see cref="SessionUsageStore"/> persistence hardening (nullable <c>stateFile</c> ⇒ strict
/// in-memory mode for unit tests; atomic same-directory temp-file write +
/// <c>File.Move(overwrite: true)</c>; a synchronous flush on
/// <see cref="IHostApplicationLifetime.ApplicationStopped"/>).
/// <para>
/// The persisted file (<c>agent-statistics.json</c>) carries RAW COUNTERS ONLY —
/// per calendar day → per agent → per target → per model — so cost/savings figures are
/// computed at READ time (pricing updates re-price historical usage). A missing or corrupt
/// file is logged and treated as "no history" (fail open). All days are kept (no trim).
/// </para>
/// </summary>
public class AgentStatisticsService : IAgentStatisticsService
{
    // Records are saved at most this often (throttled background saves; the rollover save +
    // the graceful-shutdown flush cover the rest), limiting data loss on a crash while
    // keeping the write frequency low.
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

    private static readonly AgentUsageTotals ZeroTotals = new(0, 0, 0, 0, 0);

    // Latest day bucket; when set, this is the last element of all.
    private AgentStatisticsDate? today;

    // Guards the structural state (all, today, isLoaded). Add runs LOCK-FREE on the request
    // path: every dictionary it structurally mutates is a ConcurrentDictionary mutated via
    // atomic GetOrAdd and every counter via Interlocked — a plain Dictionary would lose
    // increments on concurrent first-inserts (the task-#178 review defect).
    private readonly object gate = new();

    // All day buckets (oldest first), loaded from disk once.
    private readonly List<AgentStatisticsDate> all = new();
    private readonly string? stateFile;
    private bool isLoaded;
    // TickCount64 of the last successful save; used for throttling by SaveThrottled.
    private long lastSaveAt;
    private readonly ILogger<AgentStatisticsService> logger;

    public AgentStatisticsService(
        string? stateFile,
        IHostApplicationLifetime? lifetime,
        ILogger<AgentStatisticsService> logger)
    {
        this.stateFile = stateFile;
        this.logger = logger;
        if (stateFile is not null && lifetime is not null)
        {
            // Graceful shutdown (ollamarouter stop / /api/router/admin/shutdown) flushes all
            // pending agent statistics to disk synchronously.
            lifetime.ApplicationStopped.Register(Save);
        }
    }

    /// <summary>
    /// Records the entry's contribution toward the per-agent daily statistics with the
    /// EXACT <see cref="ActivityStatisticsService.Add"/> counting semantics (task #84 +
    /// #178): every COMPLETED SUCCESSFUL request accumulates its wall-clock elapsed time
    /// (defensively clamped to >= 0); the request/token counters are recorded only when the
    /// router reported actual response tokens (prompt falls back to the estimate; a missing
    /// cached count counts as 0, a corrupt cached > input is clamped). The SAME values are
    /// incremented at BOTH the target level and the model level (the per-model dictionaries
    /// are the source of truth for the cost math; the target counters always equal the sum
    /// over their per-model entries by construction). Failed requests contribute NOTHING.
    /// </summary>
    public void Add(ActivityLogEntry entry)
    {
        if (!entry.Success)
        {
            return;
        }

        var agentKey = AgentIdentity.KeyOf(entry.AgentId);
        var model = ModelUsage.KeyOf(entry.Model);
        var elapsedMs = Math.Max(0.0, (double)entry.ElapsedMilliseconds);
        var actualOutput = entry.ActualResponseTokens;

        // Add runs LOCK-FREE on the request path (no class gate): every structural mutation
        // below is an atomic GetOrAdd and every counter an Interlocked — the three levels
        // (Agents, Targets, Models) must ALL be ConcurrentDictionaries because
        // GetSnapshot/TryGetAgent/Save enumerate them concurrently under the class gate.
        var current = GetToday();
        var agentEntry = current.Agents.GetOrAdd(agentKey, _ => new AgentStatisticsEntry());
        var targetCounters = agentEntry.Targets.GetOrAdd(entry.Target, _ => new AgentStatisticsCounters());
        var modelCounters = targetCounters.Models.GetOrAdd(model, _ => new AgentStatisticsCounters());

        // Display-only assignment (benign concurrent race — last write wins the timestamp).
        agentEntry.LastSeenUtc = entry.Timestamp;

        if (actualOutput is null)
        {
            // Electricity flows even when the daemon reports no usage (task #84); the
            // request/token counters stay untouched. The elapsed time IS attributed to the
            // model key (task #178) with zero request/token counters.
            Interlocked.Add(ref targetCounters.TotalElapsedMilliseconds, (long)elapsedMs);
            Interlocked.Add(ref modelCounters.TotalElapsedMilliseconds, (long)elapsedMs);
        }
        else
        {
            var actualInput = entry.ActualPromptTokens ?? entry.EstimatedPromptTokens;
            var cachedInput = Math.Clamp(entry.CachedInputTokens ?? 0, 0, actualInput);

            Interlocked.Increment(ref targetCounters.TotalRequests);
            Interlocked.Add(ref targetCounters.TotalInputTokens, actualInput);
            Interlocked.Add(ref targetCounters.TotalOutputTokens, actualOutput.Value);
            Interlocked.Add(ref targetCounters.TotalCachedInputTokens, cachedInput);
            Interlocked.Add(ref targetCounters.TotalElapsedMilliseconds, (long)elapsedMs);
            Interlocked.Increment(ref modelCounters.TotalRequests);
            Interlocked.Add(ref modelCounters.TotalInputTokens, actualInput);
            Interlocked.Add(ref modelCounters.TotalOutputTokens, actualOutput.Value);
            Interlocked.Add(ref modelCounters.TotalCachedInputTokens, cachedInput);
            Interlocked.Add(ref modelCounters.TotalElapsedMilliseconds, (long)elapsedMs);
        }

        SaveThrottled();
    }

    /// <inheritdoc/>
    public AgentStatisticsSnapshot GetSnapshot()
    {
        lock (gate)
        {
            EnsureLoaded();
            return BuildAgentRows();
        }
    }

    /// <inheritdoc/>
    public AgentStatisticsDetail? TryGetAgent(string agentId)
    {
        var key = AgentIdentity.KeyOf(agentId);
        lock (gate)
        {
            EnsureLoaded();
            if (FindStoredKey(key) is not { } storedKey)
            {
                return null;
            }

            // Collect the agent's per-day entries + the lifetime per-target → per-model
            // merge; the day rows are emitted ASCENDING (defensive against hand-edited,
            // out-of-order persisted files).
            var days = new List<AgentUsageDay>();
            // Default comparer: RoutingTarget's own case-insensitive Equals/GetHashCode.
            var mutableTargets = new Dictionary<RoutingTarget, (AgentUsageTotals Totals, Dictionary<string, AgentUsageTotals> Models)>();
            DateTimeOffset lastSeen = default;
            var todayDate = DateTime.Now.Date;
            var last7Start = todayDate.AddDays(-6);

            foreach (var day in all)
            {
                if (!day.Agents.TryGetValue(key, out var agentEntry))
                {
                    continue;
                }

                if (agentEntry.LastSeenUtc > lastSeen)
                {
                    lastSeen = agentEntry.LastSeenUtc;
                }

                var dayTotals = SumAgentDay(agentEntry);
                days.Add(new AgentUsageDay(day.Date, dayTotals));

                foreach (var (target, counters) in agentEntry.Targets)
                {
                    if (!mutableTargets.TryGetValue(target, out var current))
                    {
                        current = (ZeroTotals, new Dictionary<string, AgentUsageTotals>());
                        mutableTargets[target] = current;
                    }

                    var models = current.Models;
                    foreach (var (model, modelCounters) in counters.Models)
                    {
                        var modelCurrent = models.TryGetValue(model, out var found) ? found : ZeroTotals;
                        models[model] = AddTotals(modelCurrent, CountersToTotals(modelCounters));
                    }
                    mutableTargets[target] = (AddTotals(current.Totals, CountersToTotals(counters)), models);
                }
            }

            days.Sort((a, b) => a.Date.CompareTo(b.Date));

            var targets = mutableTargets
                .OrderBy(pair => pair.Key.Value, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new AgentUsageTarget(
                    pair.Key.Value,
                    pair.Value.Totals,
                    pair.Value.Models
                        .OrderBy(m => m.Key, StringComparer.Ordinal)
                        .Select(m => new AgentUsageModel(m.Key, m.Value))
                        .ToList()))
                .ToList();

            return new AgentStatisticsDetail(
                storedKey,
                lastSeen,
                SumDays(days, day => day.Date == todayDate),
                SumDays(days, day => day.Date >= last7Start),
                SumDays(days, _ => true),
                days,
                targets);
        }
    }

    /// <inheritdoc/>
    public AgentUsageTotals? TryGetAgentTotals(string agentId, DateOnly from, DateOnly to)
    {
        var key = AgentIdentity.KeyOf(agentId);
        lock (gate)
        {
            EnsureLoaded();
            if (FindStoredKey(key) is null)
            {
                return null; // unknown agent (a zero-totals record is reserved for KNOWN agents)
            }

            var totals = ZeroTotals;
            foreach (var day in all)
            {
                if (day.Agents.TryGetValue(key, out var agentEntry) &&
                    DateOnly.FromDateTime(day.Date) >= from &&
                    DateOnly.FromDateTime(day.Date) <= to)
                {
                    totals = AddTotals(totals, SumAgentDay(agentEntry));
                }
            }

            return totals;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<AgentUsageTargetModels>? TryGetAgentWindowTargetModels(string agentId, DateOnly? from, DateOnly? to)
    {
        var key = AgentIdentity.KeyOf(agentId);
        lock (gate)
        {
            EnsureLoaded();
            if (FindStoredKey(key) is null)
            {
                return null; // unknown agent (an EMPTY list is reserved for KNOWN agents)
            }

            // Merge the per-(target, model) counters of every matching day. The target level
            // uses the default comparer (RoutingTarget's own case-insensitive Equals/GetHashCode,
            // mirroring TryGetAgent); the model level is case-SENSITIVE Ordinal (the stored
            // ModelUsage.KeyOf contract).
            var merged = new Dictionary<RoutingTarget, Dictionary<string, AgentUsageTotals>>();
            foreach (var day in all)
            {
                var dayDate = DateOnly.FromDateTime(day.Date);
                if (from is { } lower && dayDate < lower)
                {
                    continue;
                }

                if (to is { } upper && dayDate > upper)
                {
                    continue;
                }

                if (!day.Agents.TryGetValue(key, out var agentEntry))
                {
                    continue;
                }

                foreach (var (target, counters) in agentEntry.Targets)
                {
                    if (!merged.TryGetValue(target, out var models))
                    {
                        models = new Dictionary<string, AgentUsageTotals>(StringComparer.Ordinal);
                        merged[target] = models;
                    }

                    foreach (var (model, modelCounters) in counters.Models)
                    {
                        var current = models.TryGetValue(model, out var found) ? found : ZeroTotals;
                        models[model] = AddTotals(current, CountersToTotals(modelCounters));
                    }
                }
            }

            // Deterministic ordering (mirrors TryGetAgent): target name OrdinalIgnoreCase,
            // then model key Ordinal.
            return merged
                .OrderBy(pair => pair.Key.Value, StringComparer.OrdinalIgnoreCase)
                .SelectMany(pair => pair.Value
                    .OrderBy(model => model.Key, StringComparer.Ordinal)
                    .Select(model => new AgentUsageTargetModels(pair.Key, model.Key, model.Value)))
                .ToList();
        }
    }

    /// <summary>
    /// Persists all day buckets (raw counters only) to the state file (creating the directory
    /// when necessary) via an atomic same-directory temp-file write (the
    /// <see cref="SessionUsageStore"/> variant — strictly stronger than a direct
    /// <c>WriteAllText</c>). No-op when the store is in-memory only. Registered on
    /// application shutdown, fired on day rollover and called periodically by
    /// <see cref="SaveThrottled"/>; I/O errors are logged, not thrown.
    /// </summary>
    public void Save()
    {
        if (stateFile is null)
        {
            return;
        }

        lock (gate)
        {
            EnsureLoaded();
            try
            {
                var directory = Path.GetDirectoryName(stateFile);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var tempPath = Path.Combine(directory ?? ".", $"agent-statistics.json.tmp-{Guid.NewGuid():N}");
                try
                {
                    File.WriteAllText(
                        tempPath,
                        JsonSerializer.Serialize(all, OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate));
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
                logger.LogError(ex, "Error saving agent statistics");
            }
        }
    }

    // Lock-free throttled save: the first caller that wins the CompareExchange on lastSaveAt
    // triggers an async Save; every other caller within SaveInterval returns immediately.
    // No-op when the store is in-memory only (also the no-Task.Run guarantee for unit tests).
    private void SaveThrottled()
    {
        if (stateFile is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastSaveAt);
        if (now - last < SaveInterval.TotalMilliseconds ||
            Interlocked.CompareExchange(ref lastSaveAt, now, last) != last)
        {
            return;
        }

        Task.Run(Save);
    }

    // Returns today's day bucket, creating a new one under gate when the calendar day has
    // rolled over. Double-checked locking keeps the fast path on the hot request path
    // lock-free. When a new bucket is added it is persisted asynchronously so the day
    // boundary survives a crash.
    private AgentStatisticsDate GetToday()
    {
        var date = DateTime.Now.Date;
        if (today is { } current && current.Date == date)
        {
            return current;
        }

        lock (gate)
        {
            if (!isLoaded)
            {
                Load();
            }
            if (today is null || today.Date != date)
            {
                today = new AgentStatisticsDate { Date = date };
                all.Add(today);

                if (stateFile is not null)
                {
                    Task.Run(Save);
                }
            }
        }
        return today;
    }

    // Loads the persisted day buckets once (must be called with gate held). A missing file
    // is a silent first run; a corrupt/unreadable file is logged and treated as an empty
    // store (fail open — never thrown, never blocks startup). No legacy migration: this is
    // a brand-new file (task #179).
    private void Load()
    {
        isLoaded = true;
        if (stateFile is null)
        {
            return;
        }

        if (!File.Exists(stateFile))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(stateFile);
            var loaded = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate);
            if (loaded == null)
            {
                return;
            }

            // The source-generated deserializer REPLACES settable collection properties with
            // fresh parameterless-constructor instances — so the loaded day's Agents dictionary
            // carries the default case-SENSITIVE comparer and would break the case-INSENSITIVE,
            // first-seen-casing contract on every lookup after a restart. Re-key each day's
            // agents into a live dictionary with the OrdinalIgnoreCase comparer (the loaded
            // AgentStatisticsEntry instances are reused as-is: their Targets/Models levels
            // already carry the correct default comparers).
            foreach (var day in loaded)
            {
                var liveDay = new AgentStatisticsDate { Date = day.Date };
                foreach (var (agent, entry) in day.Agents)
                {
                    liveDay.Agents[agent] = entry;
                }
                all.Add(liveDay);
            }
            today = all.LastOrDefault();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load persisted agent statistics from {Path}; starting with an empty store.", stateFile);
        }
    }

    // Idempotent with gate held (a no-op once loaded or when the store is in-memory only).
    private void EnsureLoaded()
    {
        if (!isLoaded)
        {
            Load();
        }
    }

    // Case-insensitive lookup of the stored (first-seen-casing) agent key for the given
    // normalized key (must be called with gate held); null when the agent is unknown.
    private string? FindStoredKey(string key)
    {
        foreach (var day in all)
        {
            foreach (var (stored, _) in day.Agents)
            {
                if (string.Equals(stored, key, StringComparison.OrdinalIgnoreCase))
                {
                    return stored;
                }
            }
        }
        return null;
    }

    // Builds the per-agent snapshot rows over all stored days (must be called with gate
    // held). Windows: "today" = the current calendar day; "last 7 days" = today + the
    // previous 6 days (exact ActivityStatisticsService semantics); "total" = ALL stored
    // days (the agent's lifetime — decision D1).
    private AgentStatisticsSnapshot BuildAgentRows()
    {
        var todayDate = DateTime.Now.Date;
        var last7Start = todayDate.AddDays(-6);

        var perAgent = new Dictionary<string, (DateTimeOffset LastSeen, AgentUsageTotals Today, AgentUsageTotals Last7Days, AgentUsageTotals Total)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var day in all)
        {
            var isToday = day.Date == todayDate;
            var inLast7 = day.Date >= last7Start;
            foreach (var (agentKey, agentEntry) in day.Agents)
            {
                var dayTotals = SumAgentDay(agentEntry);
                var (lastSeen, todayTotals, last7Totals, total) = perAgent.TryGetValue(agentKey, out var existing)
                    ? existing
                    : (default, ZeroTotals, ZeroTotals, ZeroTotals);
                perAgent[agentKey] = (
                    agentEntry.LastSeenUtc > lastSeen ? agentEntry.LastSeenUtc : lastSeen,
                    isToday ? AddTotals(todayTotals, dayTotals) : todayTotals,
                    inLast7 ? AddTotals(last7Totals, dayTotals) : last7Totals,
                    AddTotals(total, dayTotals));
            }
        }

        var agents = perAgent.Select(pair => new AgentStatisticsAgent(
            pair.Key,
            pair.Value.LastSeen,
            pair.Value.Today,
            pair.Value.Last7Days,
            pair.Value.Total)).ToList();
        return new AgentStatisticsSnapshot(agents);
    }

    // Sums one agent's per-day entry into a single total (the per-target counters are
    // authoritative for display and always equal the per-model sums by construction).
    private static AgentUsageTotals SumAgentDay(AgentStatisticsEntry agentEntry)
    {
        var totals = ZeroTotals;
        foreach (var (_, counters) in agentEntry.Targets)
        {
            totals = AddTotals(totals, CountersToTotals(counters));
        }
        return totals;
    }

    private static AgentUsageTotals CountersToTotals(AgentStatisticsCounters c) =>
        new(c.TotalRequests, c.TotalInputTokens, c.TotalCachedInputTokens, c.TotalOutputTokens, c.TotalElapsedMilliseconds);

    private static AgentUsageTotals AddTotals(AgentUsageTotals a, AgentUsageTotals b) =>
        new(a.Requests + b.Requests, a.InputTokens + b.InputTokens, a.CachedInputTokens + b.CachedInputTokens,
            a.OutputTokens + b.OutputTokens, a.ElapsedMilliseconds + b.ElapsedMilliseconds);

    private static AgentUsageTotals SumDays(IReadOnlyList<AgentUsageDay> days, Func<AgentUsageDay, bool> predicate)
    {
        var totals = ZeroTotals;
        foreach (var day in days)
        {
            if (predicate(day))
            {
                totals = AddTotals(totals, day.Totals);
            }
        }
        return totals;
    }
}

/// <summary>
/// One calendar day of per-agent statistics (task #179): the date plus one entry per agent
/// active on that day (created on first attribution — there is no fleet pre-population; the
/// keying is by agent, not by target).
/// </summary>
public class AgentStatisticsDate
{
    public DateTime Date { get; set; }

    /// <summary>
    /// The per-agent entries of this day, keyed by the normalized agent key
    /// (<see cref="AgentIdentity.KeyOf"/>; first-seen casing preserved, OrdinalIgnoreCase
    /// keying). A <see cref="ConcurrentDictionary{TKey,TValue}"/>: <see cref="AgentStatisticsService.Add"/>
    /// mutates it lock-free from the request path while reads/Save enumerate it under the
    /// class gate. Serializes to the same JSON object shape as a plain dictionary.
    /// </summary>
    /// <remarks>
    /// The OrdinalIgnoreCase comparer is what makes keying case-INSENSITIVE (first-seen
    /// casing preserved). Note the source-generated deserializer replaces a settable
    /// collection property with a fresh parameterless-constructor instance (default,
    /// case-SENSITIVE comparer) — <see cref="AgentStatisticsService"/>'s Load therefore
    /// RE-KEYS the loaded days into live instances that carry this comparer.
    /// </remarks>
    public ConcurrentDictionary<string, AgentStatisticsEntry> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// One agent within one day (task #179): the last-seen timestamp (display-only) and the
/// per-target raw-counter breakdown.
/// </summary>
public class AgentStatisticsEntry
{
    [JsonInclude]
    public DateTimeOffset LastSeenUtc;

    /// <summary>
    /// The per-target counters of this agent on this day (keyed by the served target name;
    /// the Cloud pseudo-target is a first-class key). <see cref="ConcurrentDictionary{TKey,TValue}"/>
    /// for the same lock-free request-path reason as <see cref="AgentStatisticsDate.Agents"/>.
    /// The default comparer is <see cref="RoutingTarget"/>'s own case-insensitive
    /// Equals/GetHashCode, so no re-keying is needed on load for this level.
    /// </summary>
    public ConcurrentDictionary<RoutingTarget, AgentStatisticsCounters> Targets { get; set; } = new();
}

/// <summary>
/// Raw counters for one (day, agent, target) — and, self-recursively, one (day, agent,
/// target, model) (task #179; identical counter shape to <see cref="ActivityStatisticsEntry"/>).
/// Counters are Interlocked-mutated public fields; <see cref="JsonInclude"/> makes them
/// (de)serializable without IncludeFields.
/// </summary>
public class AgentStatisticsCounters
{
    [JsonInclude]
    public int TotalRequests;

    [JsonInclude]
    public int TotalInputTokens;

    [JsonInclude]
    public int TotalCachedInputTokens;

    [JsonInclude]
    public int TotalOutputTokens;

    [JsonInclude]
    public long TotalElapsedMilliseconds;

    /// <summary>
    /// The same raw counters broken down by the model that produced them (self-recursive
    /// reuse of this class; the model keys are the RAW trimmed names via
    /// <see cref="ModelUsage.KeyOf"/> — case-SENSITIVE, the default comparer is correct).
    /// <see cref="ConcurrentDictionary{TKey,TValue}"/> — the third lock-free structural
    /// level (see <see cref="AgentStatisticsDate.Agents"/>).
    /// </summary>
    public ConcurrentDictionary<string, AgentStatisticsCounters> Models { get; set; } = new();
}
