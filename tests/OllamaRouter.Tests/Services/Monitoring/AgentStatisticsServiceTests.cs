using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Tests.Services.Monitoring;

public class AgentStatisticsServiceTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string stateFilePath;
    private readonly FakeHostApplicationLifetime lifetime = new();

    public AgentStatisticsServiceTests()
    {
        tempDirectory = Directory.CreateTempSubdirectory("OllamaRouterAgentStats-").FullName;
        stateFilePath = Path.Combine(tempDirectory, "agent-statistics.json");
    }

    public void Dispose()
    {
        // Saves scheduled by Task.Run (rollover) are fire-and-forget; let them finish before
        // deleting the file they write.
        WaitForPendingSaves();
        Directory.Delete(tempDirectory, recursive: true);
    }

    // In-memory store (null stateFile — strict unit-test mode, no background tasks).
    private AgentStatisticsService CreateSutInMemory() =>
        new(stateFile: null, lifetime: null, NullLogger<AgentStatisticsService>.Instance);

    // File-backed store on the shared lifetime (exercises persistence + the shutdown flush).
    private AgentStatisticsService CreateSut() =>
        new(stateFilePath, lifetime, NullLogger<AgentStatisticsService>.Instance);

    private static ActivityLogEntry Entry(
        string? agentId,
        RoutingTarget target,
        int? promptTokens = 100,
        int? responseTokens = 20,
        string model = "llama3",
        bool success = true,
        long elapsedMs = 100,
        int? cached = null,
        DateTimeOffset? timestamp = null) => new(
        timestamp ?? DateTimeOffset.UtcNow,
        target,
        model,
        promptTokens ?? 0,
        promptTokens,
        responseTokens,
        elapsedMs,
        200,
        success,
        AgentId: agentId,
        CachedInputTokens: cached);

    // ------------------------------------------------------------------
    //  Aggregation (per agent × target × model; success-only semantics)
    // ------------------------------------------------------------------

    [Fact]
    public void Add_MultipleAgentsTargetsModels_LandsInExactlyTheRightBuckets()
    {
        var sut = CreateSutInMemory();

        sut.Add(Entry("agent-a", RoutingTarget.Local, 100, 20, model: "model-a", elapsedMs: 100));
        sut.Add(Entry("agent-a", RoutingTarget.Local, 50, 10, model: "model-a", elapsedMs: 50));
        sut.Add(Entry("agent-a", RoutingTarget.Local, 200, 30, model: "model-b", elapsedMs: 200, cached: 40));
        sut.Add(Entry("agent-b", RoutingTarget.Remote, 80, 5, model: "model-b", elapsedMs: 80));
        sut.Add(Entry("agent-b", RoutingTarget.Cloud, 10, 2, model: "model-c", elapsedMs: 12));

        var snapshot = sut.GetSnapshot();
        Assert.Equal(2, snapshot.Agents.Count);

        var agentA = snapshot.Agents.Single(a => a.AgentId == "agent-a");
        // agent total = Σ targets = Σ models (invariant by construction).
        Assert.Equal(new AgentUsageTotals(3, 350, 40, 60, 350), agentA.Total);
        Assert.Equal(agentA.Total, agentA.Last7Days);
        Assert.Equal(agentA.Total, agentA.Today);

        var detailA = sut.TryGetAgent("agent-a")!;
        Assert.Equal(new[] { "Local" }, detailA.Targets.Select(t => t.Target));
        var local = detailA.Targets[0];
        Assert.Equal(new AgentUsageTotals(3, 350, 40, 60, 350), local.Totals);
        Assert.Equal(2, local.Models.Count);
        Assert.Equal(new AgentUsageTotals(2, 150, 0, 30, 150), local.Models.Single(m => m.Model == "model-a").Totals);
        Assert.Equal(new AgentUsageTotals(1, 200, 40, 30, 200), local.Models.Single(m => m.Model == "model-b").Totals);
        // Target counters always equal the per-model sums.
        Assert.Equal(local.Models.Sum(m => m.Totals.Requests), local.Totals.Requests);
        Assert.Equal(local.Models.Sum(m => m.Totals.InputTokens), local.Totals.InputTokens);
        Assert.Equal(local.Models.Sum(m => m.Totals.OutputTokens), local.Totals.OutputTokens);
        Assert.Equal(local.Models.Sum(m => m.Totals.CachedInputTokens), local.Totals.CachedInputTokens);
        Assert.Equal(local.Models.Sum(m => m.Totals.ElapsedMilliseconds), local.Totals.ElapsedMilliseconds);

        // Agent B never sees agent A's counters (and vice versa).
        var agentB = snapshot.Agents.Single(a => a.AgentId == "agent-b");
        Assert.Equal(new AgentUsageTotals(2, 90, 0, 7, 92), agentB.Total);
        var detailB = sut.TryGetAgent("agent-b")!;
        Assert.Equal(new[] { "Cloud", "Remote" }, detailB.Targets.Select(t => t.Target).ToArray()); // sorted
        Assert.Equal(new AgentUsageTotals(1, 80, 0, 5, 80), detailB.Targets.Single(t => t.Target == "Remote").Totals);
        Assert.Equal(new AgentUsageTotals(1, 10, 0, 2, 12), detailB.Targets.Single(t => t.Target == "Cloud").Totals);
        Assert.Equal("model-c", detailB.Targets.Single(t => t.Target == "Cloud").Models.Single().Model);
    }

    [Fact]
    public void Add_FailedRequests_ContributeNothing_NotEvenABucket()
    {
        var sut = CreateSutInMemory();

        sut.Add(Entry("agent-a", RoutingTarget.Local, success: false, elapsedMs: 900));

        Assert.Empty(sut.GetSnapshot().Agents);
        Assert.Null(sut.TryGetAgent("agent-a"));
        Assert.Null(sut.TryGetAgentTotals("agent-a", DateOnly.MinValue, DateOnly.MaxValue));
    }

    [Fact]
    public void Add_SuccessWithoutUsage_ReportedTokens_RecordElapsedOnly_OnTheModelKey()
    {
        var sut = CreateSutInMemory();

        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, null, model: "model-a", elapsedMs: 750));

        var detail = sut.TryGetAgent("agent-a")!;
        var model = detail.Targets[0].Models.Single();
        Assert.Equal("model-a", model.Model);
        Assert.Equal(new AgentUsageTotals(0, 0, 0, 0, 750), model.Totals);
        Assert.Equal(750, detail.Total.ElapsedMilliseconds);
        Assert.Equal(0, detail.Total.Requests);
    }

    [Fact]
    public void Add_CachedExceedingPrompt_IsClamped_AndNegativeElapsed_IsClampedToZero()
    {
        var sut = CreateSutInMemory();

        sut.Add(Entry("agent-a", RoutingTarget.Local, 100, 10, elapsedMs: -50, cached: 150));
        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, 5, elapsedMs: 30));

        var detail = sut.TryGetAgent("agent-a")!;
        var model = detail.Targets[0].Models.Single();
        Assert.Equal(100, model.Totals.CachedInputTokens); // clamped to the input total
        Assert.Equal(30, model.Totals.ElapsedMilliseconds); // -50 clamped to 0
        Assert.Equal(2, model.Totals.Requests);
    }

    [Fact]
    public void Add_MissingActualPromptTokens_FallsBackToEstimate()
    {
        var sut = CreateSutInMemory();

        sut.Add(new ActivityLogEntry(
            DateTimeOffset.UtcNow, RoutingTarget.Local, "llama3", 77, null, 15, 100, 200, true, AgentId: "agent-a"));

        var detail = sut.TryGetAgent("agent-a")!;
        Assert.Equal(77, detail.Total.InputTokens);
        Assert.Equal(1, detail.Total.Requests);
    }

    // ------------------------------------------------------------------
    //  AgentId normalization (trim / case-insensitive / _unattributed / 256 cap)
    // ------------------------------------------------------------------

    [Fact]
    public void Add_NullAndWhitespaceAgentIds_LandInTheUnattributedRow()
    {
        var sut = CreateSutInMemory();

        sut.Add(Entry(null, RoutingTarget.Local, 10, 5));
        sut.Add(Entry("   ", RoutingTarget.Local, 20, 5));

        var snapshot = sut.GetSnapshot();
        var unattributed = Assert.Single(snapshot.Agents);
        Assert.Equal(AgentIdentity.UnattributedKey, unattributed.AgentId);
        Assert.Equal(new AgentUsageTotals(2, 30, 0, 10, 200), unattributed.Total);
        Assert.NotNull(sut.TryGetAgent(null!));
        Assert.NotNull(sut.TryGetAgent(""));
        Assert.NotNull(sut.TryGetAgent("_unattributed"));
    }

    [Fact]
    public void Add_DifferentCasingsOfTheSameAgent_CollapseIntoOneRow_FirstSeenCasingPreserved()
    {
        var sut = CreateSutInMemory();

        sut.Add(Entry("MyAgent", RoutingTarget.Local, 10, 5, timestamp: new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero)));
        sut.Add(Entry("myagent", RoutingTarget.Local, 20, 5, timestamp: new DateTimeOffset(2026, 11, 30, 11, 0, 0, TimeSpan.Zero)));

        var snapshot = sut.GetSnapshot();
        var agent = Assert.Single(snapshot.Agents);
        Assert.Equal("MyAgent", agent.AgentId); // first-seen casing on the wire
        Assert.Equal(new AgentUsageTotals(2, 30, 0, 10, 200), agent.Total);

        // Lookup is case-insensitive; the returned detail carries the first-seen casing.
        var detail = sut.TryGetAgent("MYAGENT")!;
        Assert.Equal("MyAgent", detail.AgentId);
        Assert.Equal(2, detail.Total.Requests);
        Assert.NotNull(sut.TryGetAgentTotals("mYaGeNt", DateOnly.MinValue, DateOnly.MaxValue));
    }

    [Fact]
    public void Add_AgentIdAtAndOverTheLengthCap_IsTruncated_NeverDropped()
    {
        var sut = CreateSutInMemory();

        var exact = new string('a', AgentIdentity.MaxAgentIdLength);
        var oversized = new string('b', AgentIdentity.MaxAgentIdLength + 44);
        sut.Add(Entry(exact, RoutingTarget.Local, 10, 5));
        sut.Add(Entry("  " + oversized + "  ", RoutingTarget.Local, 20, 5));

        var snapshot = sut.GetSnapshot();
        Assert.Equal(2, snapshot.Agents.Count);
        // Both IDs hit the 256-char cap — distinguish them by first char.
        Assert.Equal(exact, snapshot.Agents.Single(a => a.AgentId[0] == 'a').AgentId);
        Assert.Equal(
            new string('b', AgentIdentity.MaxAgentIdLength),
            snapshot.Agents.Single(a => a.AgentId[0] == 'b').AgentId);
        // The truncated (trimmed) form is the lookup key.
        Assert.NotNull(sut.TryGetAgent(oversized));
        Assert.NotNull(sut.TryGetAgent("  " + oversized + "  "));
    }

    // ------------------------------------------------------------------
    //  Windows: today / last 7 days / total + TryGetAgentTotals
    // ------------------------------------------------------------------

    [Fact]
    public void Windows_Last7Days_ExcludesOlderDays_Total_CoversAllStoredDays()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            SeedDay(today.AddDays(-8), "agent-a", 5, 500, 50),
            SeedDay(today.AddDays(-2), "agent-a", 2, 200, 20),
            SeedDay(today.AddDays(-1), "agent-a", 3, 300, 30),
        });

        var sut = CreateSut();

        var agent = Assert.Single(sut.GetSnapshot().Agents);
        Assert.Equal(new AgentUsageTotals(0, 0, 0, 0, 0), agent.Today);
        Assert.Equal(new AgentUsageTotals(5, 500, 0, 50, 0), agent.Last7Days);
        Assert.Equal(new AgentUsageTotals(10, 1000, 0, 100, 0), agent.Total);
    }

    [Fact]
    public void TryGetAgentTotals_InclusiveWindow_SumsOnlyTheDaysInside()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            SeedDay(today.AddDays(-8), "agent-a", 5, 500, 50),
            SeedDay(today.AddDays(-2), "agent-a", 2, 200, 20),
            SeedDay(today.AddDays(-1), "agent-a", 3, 300, 30),
        });

        var sut = CreateSut();

        // Inclusive window over ALL three seeded days (-8, -2, -1 all fall inside [today-8, today-1]).
        Assert.Equal(
            new AgentUsageTotals(10, 1000, 0, 100, 0),
            sut.TryGetAgentTotals("agent-a", DateOnly.FromDateTime(today.AddDays(-8)), DateOnly.FromDateTime(today.AddDays(-1)))!);
        // A tighter window excludes the oldest day.
        Assert.Equal(
            new AgentUsageTotals(5, 500, 0, 50, 0),
            sut.TryGetAgentTotals("agent-a", DateOnly.FromDateTime(today.AddDays(-3)), DateOnly.FromDateTime(today.AddDays(-1)))!);
        // A window covering exactly one seeded day (-2; -8 and -1 fall outside).
        Assert.Equal(
            new AgentUsageTotals(2, 200, 0, 20, 0),
            sut.TryGetAgentTotals("agent-a", DateOnly.FromDateTime(today.AddDays(-3)), DateOnly.FromDateTime(today.AddDays(-2)))!);
        // Case-insensitive key.
        Assert.Equal(
            new AgentUsageTotals(10, 1000, 0, 100, 0),
            sut.TryGetAgentTotals("AGENT-A", DateOnly.MinValue, DateOnly.MaxValue)!);
    }

    [Fact]
    public void TryGetAgentTotals_KnownAgentWithNoDayInWindow_ReturnsZeroTotals_UnknownReturnsNull()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[] { SeedDay(today.AddDays(-8), "agent-a", 5, 500, 50) });

        var sut = CreateSut();

        var zeros = sut.TryGetAgentTotals("agent-a", DateOnly.FromDateTime(today), DateOnly.FromDateTime(today.AddDays(1)))!;
        Assert.NotNull(zeros);
        Assert.Equal(new AgentUsageTotals(0, 0, 0, 0, 0), zeros);
        Assert.Null(sut.TryGetAgentTotals("no-such-agent", DateOnly.MinValue, DateOnly.MaxValue));
    }

    [Fact]
    public void TryGetAgent_UnknownReturnsNull_DaysAscending_PerTargetPerModelExact()
    {
        var sut = CreateSutInMemory();
        Assert.Null(sut.TryGetAgent("nope"));

        sut.Add(Entry("agent-a", RoutingTarget.Local, 30, 3, model: "m2", elapsedMs: 30, timestamp: DateTimeOffset.UtcNow.AddHours(-2)));
        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, 1, model: "m1", elapsedMs: 10, timestamp: DateTimeOffset.UtcNow));

        var detail = sut.TryGetAgent("agent-a")!;
        Assert.Single(detail.Days);
        Assert.Equal(DateTime.Now.Date, detail.Days[0].Date);
        Assert.Equal(new AgentUsageTotals(2, 40, 0, 4, 40), detail.Days[0].Totals);

        var local = detail.Targets.Single(t => t.Target == "Local");
        // Models are sorted by model key (deterministic read model).
        Assert.Equal(new[] { "m1", "m2" }, local.Models.Select(m => m.Model).ToArray());
        Assert.Equal(new AgentUsageTotals(1, 10, 0, 1, 10), local.Models[0].Totals);
        Assert.Equal(new AgentUsageTotals(1, 30, 0, 3, 30), local.Models[1].Totals);
        Assert.Equal(local.Totals, detail.Total);
        Assert.True(detail.LastSeenAt >= DateTimeOffset.UtcNow.AddHours(-2));
    }

    [Fact]
    public void TryGetAgent_DaysWithoutTheAgent_Skipped_MergesTheRest()
    {
        // Day iteration SKIPS stored days the agent does not appear in (the per-day
        // TryGetValue-miss continue) and merges only the days it actually used.
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            SeedDay(today.AddDays(-3), "agent-other", 2, 20, 2),
            SeedDay(today.AddDays(-1), "agent-a", 5, 50, 5),
        });

        var sut = CreateSut();

        var detail = sut.TryGetAgent("agent-a")!;
        var day = Assert.Single(detail.Days);
        Assert.Equal(today.AddDays(-1), day.Date);
        Assert.Equal(new AgentUsageTotals(5, 50, 0, 5, 0), day.Totals);
    }

    // ------------------------------------------------------------------
    //  TryGetAgentWindowTargetModels (task #197: windowed per-(target, model) wallet read)
    // ------------------------------------------------------------------

    [Fact]
    public void TryGetAgentWindowTargetModels_UnknownAgentReturnsNull_KnownAgentOutsideWindowReturnsEmpty()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[] { SeedDayRows(today, ("agent-a", RoutingTarget.Local, "llama3", 100, 0, 10)) });

        var sut = CreateSut();

        // Unknown agent ⇒ null (an EMPTY list is reserved for KNOWN agents).
        Assert.Null(sut.TryGetAgentWindowTargetModels("no-such-agent", null, null));

        // Known agent, but no stored day inside [tomorrow..] ⇒ empty.
        Assert.Empty(sut.TryGetAgentWindowTargetModels("agent-a", DateOnly.FromDateTime(today.AddDays(1)), null)!);
        Assert.Empty(sut.TryGetAgentWindowTargetModels("agent-a", null, DateOnly.FromDateTime(today.AddDays(-1)))!);
    }

    [Fact]
    public void TryGetAgentWindowTargetModels_InclusiveBounds_MergesMatchingDays_NullsAreUnbounded_InvertedIsEmpty()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            SeedDayRows(today.AddDays(-3), ("agent-a", RoutingTarget.Local, "llama3", 100, 0, 10)),
            SeedDayRows(today.AddDays(-2), ("agent-a", RoutingTarget.Local, "llama3", 200, 50, 20)),
            SeedDayRows(today.AddDays(-1), ("agent-a", RoutingTarget.Local, "llama3", 300, 0, 30)),
        });

        var sut = CreateSut();

        // [today-3 .. today-1]: all three days INSIDE (inclusive bounds), merged into ONE row.
        var all = sut.TryGetAgentWindowTargetModels(
            "agent-a", DateOnly.FromDateTime(today.AddDays(-3)), DateOnly.FromDateTime(today.AddDays(-1)))!;
        var row = Assert.Single(all);
        Assert.Equal(RoutingTarget.Local, row.Target);
        Assert.Equal("llama3", row.Model);
        Assert.Equal(new AgentUsageTotals(3, 600, 50, 60, 0), row.Totals);

        // from = today-2 (inclusive), to = null (unbounded): the -3 day is EXCLUDED.
        var fromLower = sut.TryGetAgentWindowTargetModels("agent-a", DateOnly.FromDateTime(today.AddDays(-2)), null)!;
        Assert.Equal(new AgentUsageTotals(2, 500, 50, 50, 0), Assert.Single(fromLower).Totals);

        // from = null (unbounded), to = today-2 (inclusive): the -1 day is EXCLUDED.
        var toUpper = sut.TryGetAgentWindowTargetModels("agent-a", null, DateOnly.FromDateTime(today.AddDays(-2)))!;
        Assert.Equal(new AgentUsageTotals(2, 300, 50, 30, 0), Assert.Single(toUpper).Totals);

        // Both null = ALL stored days.
        var unbounded = sut.TryGetAgentWindowTargetModels("agent-a", null, null)!;
        Assert.Equal(new AgentUsageTotals(3, 600, 50, 60, 0), Assert.Single(unbounded).Totals);

        // from > to (both non-null) ⇒ naturally empty (KNOWN agent).
        Assert.Empty(sut.TryGetAgentWindowTargetModels(
            "agent-a", DateOnly.FromDateTime(today.AddDays(-1)), DateOnly.FromDateTime(today.AddDays(-3)))!);
    }

    [Fact]
    public void TryGetAgentWindowTargetModels_AgentKeyIsCaseInsensitive_StatisticsStoredCasingUnchanged()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[] { SeedDayRows(today, ("Agent-A", RoutingTarget.Local, "llama3", 10, 0, 1)) });

        var sut = CreateSut();

        // The lookup is case-insensitive (AgentIdentity.KeyOf keying) — any casing hits.
        var row = Assert.Single(sut.TryGetAgentWindowTargetModels("aGEnT-a", null, null)!);
        Assert.Equal(new AgentUsageTotals(1, 10, 0, 1, 0), row.Totals);
        Assert.Single(sut.TryGetAgentWindowTargetModels("AGENT-A", null, null)!);
    }

    [Fact]
    public void TryGetAgentWindowTargetModels_TargetCaseVariantsMerge_DeterministicTargetThenModelOrder()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            // Case-variant targets of the SAME day merge case-insensitively (first-seen casing
            // of the first matching day is emitted); model keys sort Ordinal within a target.
            SeedDayRows(
                today,
                ("agent-a", new RoutingTarget("CLOUD"), "m-b", 5, 0, 5),
                ("agent-a", new RoutingTarget("cloud"), "m-a", 7, 0, 7)),
            // Multiple targets sort by name OrdinalIgnoreCase; within one target, models sort
            // Ordinal ("m1" < "m10" < "m2" — NOT numeric).
            SeedDayRows(
                today.AddDays(-1),
                ("agent-a", new RoutingTarget("zeta"), "m2", 1, 0, 1),
                ("agent-a", new RoutingTarget("Alpha"), "m10", 1, 0, 1),
                ("agent-a", new RoutingTarget("alpha"), "m1", 1, 0, 1)),
        });

        var sut = CreateSut();

        var rows = sut.TryGetAgentWindowTargetModels("agent-a", null, null)!;

        // Target order (OrdinalIgnoreCase): "Alpha" (merged with "alpha"), "CLOUD" (merged with
        // "cloud"), "zeta"; model order within each target is Ordinal.
        Assert.Equal(
            new[] { "Alpha", "CLOUD", "zeta" },
            rows.Select(r => r.Target.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.Equal("CLOUD", rows.First(r => r.Target.Value.Equals("CLOUD", StringComparison.OrdinalIgnoreCase)).Target.Value);

        var alpha = rows.Where(r => r.Target.Value.Equals("Alpha", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(new[] { "m1", "m10" }, alpha.Select(r => r.Model).ToArray());
        Assert.All(alpha, r => Assert.Equal(new AgentUsageTotals(1, 1, 0, 1, 0), r.Totals));

        var cloud = rows.Where(r => r.Target.Value.Equals("CLOUD", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(new[] { "m-a", "m-b" }, cloud.Select(r => r.Model).ToArray());
        Assert.Equal(new AgentUsageTotals(1, 7, 0, 7, 0), cloud.Single(r => r.Model == "m-a").Totals);
        Assert.Equal(new AgentUsageTotals(1, 5, 0, 5, 0), cloud.Single(r => r.Model == "m-b").Totals);

        Assert.Single(rows, r => r.Target.Value.Equals("zeta", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TryGetAgentWindowTargetModels_CrossDaySameTargetModel_MergesAcrossDays()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            SeedDayRows(
                today.AddDays(-2),
                ("agent-a", RoutingTarget.Cloud, "gpt-oss:20b", 1000, 250, 200),
                ("agent-a", RoutingTarget.Cloud, "gpt-oss:20b", 500, 0, 100)), // same (target, model), same day
            SeedDayRows(today, ("agent-a", RoutingTarget.Cloud, "gpt-oss:20b", 250, 0, 50)),
        });

        var sut = CreateSut();

        var row = Assert.Single(sut.TryGetAgentWindowTargetModels("agent-a", null, null)!);
        Assert.Equal(new AgentUsageTotals(3, 1750, 250, 350, 0), row.Totals);
    }

    // ------------------------------------------------------------------
    //  Multi-day rollover + persistence round-trip (survives restarts)
    // ------------------------------------------------------------------

    [Fact]
    public void FirstAddAfterRestart_CreatesFreshTodayBucket_AndSavePersistsOldAndNewDays()
    {
        var today = DateTime.Now.Date;
        SeedFile(new[]
        {
            SeedDay(today.AddDays(-2), "agent-a", 2, 200, 20),
        });

        var sut = CreateSut();
        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, 5, elapsedMs: 77));

        sut.Save();
        WaitForPendingSaves();

        // The file now carries the seeded day AND the fresh today bucket.
        var persisted = JsonSerializer.Deserialize(File.ReadAllText(stateFilePath), OllamaRouter.Serialization.OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate)!;
        Assert.Equal(2, persisted.Count);
        Assert.Equal(today.AddDays(-2), persisted[0].Date);
        Assert.Equal(today, persisted[1].Date);

        var agent = sut.GetSnapshot().Agents.Single();
        Assert.Equal(new AgentUsageTotals(3, 210, 0, 25, 77), agent.Total);
    }

    [Fact]
    public void Statistics_RoundTripAcrossInstances_CountersPerModelAndLastSeenIdentical()
    {
        var first = CreateSut();
        var t0 = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        first.Add(Entry("Agent-One", RoutingTarget.Remote, 1_000, 200, model: "gpt-oss:20b", elapsedMs: 300, cached: 250, timestamp: t0));
        first.Add(Entry("agent-one", RoutingTarget.Remote, 400, 40, model: "model-a", elapsedMs: 100, timestamp: t0.AddMinutes(5)));
        first.Add(Entry("Agent-Two", RoutingTarget.Cloud, 7, 2, model: "m2", elapsedMs: 25));
        first.Save();
        WaitForPendingSaves();

        // Restart: a fresh instance over the SAME file (the source-generated
        // List<AgentStatisticsDate> context round-trips ConcurrentDictionary + RoutingTarget keys).
        var second = CreateSut();
        second.Add(Entry("Agent-One", RoutingTarget.Remote, 500, 50, model: "gpt-oss:20b", elapsedMs: 50));
        second.Save();
        WaitForPendingSaves();

        var detail = second.TryGetAgent("agent-one")!;
        Assert.Equal("Agent-One", detail.AgentId); // first-seen casing survived the round-trip
        Assert.Equal(new AgentUsageTotals(3, 1_900, 250, 290, 450), detail.Total);
        var remote = detail.Targets.Single(t => t.Target == "Remote");
        Assert.Equal(new AgentUsageTotals(2, 1_500, 250, 250, 350), remote.Models.Single(m => m.Model == "gpt-oss:20b").Totals);
        Assert.Equal(new AgentUsageTotals(1, 400, 0, 40, 100), remote.Models.Single(m => m.Model == "model-a").Totals);
        Assert.Equal(new AgentUsageTotals(1, 7, 0, 2, 25), second.TryGetAgent("Agent-Two")!.Total);
    }

    [Fact]
    public void Shutdown_FlushesPendingStatisticsToDisk()
    {
        var sut = CreateSut();
        sut.Add(Entry("agent-a", RoutingTarget.Cloud, 11, 4));

        lifetime.StopApplication();

        Assert.True(File.Exists(stateFilePath));
        var persisted = JsonSerializer.Deserialize(File.ReadAllText(stateFilePath), OllamaRouter.Serialization.OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate)!;
        var todayBucket = persisted.Single(d => d.Date == DateTime.Now.Date);
        Assert.Equal(11, todayBucket.Agents["agent-a"].Targets[RoutingTarget.Cloud].TotalInputTokens);
    }

    // ------------------------------------------------------------------
    //  Fail-open load + in-memory mode
    // ------------------------------------------------------------------

    [Fact]
    public void Load_CorruptFile_StartsEmpty_NoThrow()
    {
        File.WriteAllText(stateFilePath, "{ this is not json at all ]");

        var sut = CreateSut();

        Assert.Empty(sut.GetSnapshot().Agents);
        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, 5)); // still usable
        Assert.Single(sut.GetSnapshot().Agents);
    }

    [Fact]
    public void Load_NullJsonDocument_StartsEmpty_NoThrow()
    {
        // A valid JSON document that deserializes to null (the literal "null") is treated
        // like an empty store (fail open — never thrown, never blocks startup).
        File.WriteAllText(stateFilePath, "null");

        var sut = CreateSut();

        Assert.Empty(sut.GetSnapshot().Agents);
        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, 5)); // still usable
        Assert.Single(sut.GetSnapshot().Agents);
    }

    [Fact]
    public void Load_MissingFile_IsASilentFirstRun()
    {
        var sut = CreateSut();
        Assert.False(File.Exists(stateFilePath)); // the store never creates the file before the first Save
        Assert.Empty(sut.GetSnapshot().Agents);
    }

    [Fact]
    public void InMemoryMode_SaveIsANoop_NoFileIsCreated()
    {
        var sut = CreateSutInMemory();
        sut.Add(Entry("agent-a", RoutingTarget.Local, 10, 5));

        sut.Save();
        WaitForPendingSaves();

        Assert.Empty(Directory.GetFiles(tempDirectory));
        Assert.Single(sut.GetSnapshot().Agents); // the data lives on in memory
    }

    [Fact]
    public void Save_StateFileIsDirectory_TempCleanedUp_NoThrow()
    {
        // A DIRECTORY at the state-file path makes the atomic File.Move fail (the same-directory
        // temp write succeeds): the finally branch deletes the temp residue and the outer catch
        // swallows the I/O error (Save never throws — the shutdown flush must not crash hosts).
        Directory.CreateDirectory(stateFilePath);

        var sut = CreateSut();
        sut.Save();

        Assert.Empty(Directory.GetFiles(tempDirectory, "agent-statistics.json.tmp-*")); // temp cleaned
        Assert.True(Directory.Exists(stateFilePath)); // the blocker is untouched
    }

    // ------------------------------------------------------------------
    //  Concurrency (Add runs lock-free on the request path)
    // ------------------------------------------------------------------

    [Fact]
    public void Add_ConcurrentAgentsTargetsModels_WithConcurrentReads_NoLostCounters_NoThrow()
    {
        // Regression gate (the task-#178 pattern): Add mutates THREE structural levels
        // (Agents/Targets/Models — all ConcurrentDictionary, atomic GetOrAdd) + Interlocked
        // counters while GetSnapshot/TryGetAgent enumerate them under the gate. With plain
        // Dictionaries, concurrent first-inserts of the same key lose increments and the
        // enumeration can throw.
        var sut = CreateSutInMemory();
        var errors = new ConcurrentBag<Exception>();
        var workers = new List<Thread>();
        for (var t = 0; t < 8; t++)
        {
            var thread = t;
            workers.Add(new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < 120; i++)
                    {
                        // Two agents × two models per target; concurrent first-inserts of the
                        // SAME keys at ALL THREE levels are the contended case.
                        var agent = thread % 2 == 0 ? "agent-a" : "agent-b";
                        sut.Add(Entry(agent, RoutingTarget.Local, 10, 2, model: thread % 2 == 0 ? "model-a" : "model-b", elapsedMs: 1));
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }));
        }

        var reader = new Thread(() =>
        {
            try
            {
                for (var i = 0; i < 200; i++)
                {
                    sut.GetSnapshot();
                    sut.TryGetAgent("agent-a");
                    Thread.SpinWait(100);
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        reader.Start();
        foreach (var worker in workers)
        {
            worker.Start();
        }
        foreach (var worker in workers)
        {
            worker.Join();
        }
        reader.Join();

        Assert.Empty(errors);

        // 8 threads × 120 = 960 requests, 480 per agent — exact (no lost increments).
        var snapshot = sut.GetSnapshot();
        var agentA = snapshot.Agents.Single(a => a.AgentId == "agent-a");
        Assert.Equal(480, agentA.Total.Requests);
        Assert.Equal(4_800, agentA.Total.InputTokens);
        var detailA = sut.TryGetAgent("agent-a")!;
        Assert.Equal(agentA.Total.Requests, detailA.Targets[0].Models.Sum(m => m.Totals.Requests));
        Assert.Equal(agentA.Total.InputTokens, detailA.Targets[0].Models.Sum(m => m.Totals.InputTokens));
    }

    // ------------------------------------------------------------------
    //  helpers
    // ------------------------------------------------------------------

    // Writes one persisted day bucket (single agent, single target "Local", single model)
    // through the SAME source-generated context the store uses.
    private static AgentStatisticsDate SeedDay(DateTime date, string agent, int requests, int input, int output)
    {
        var counters = new AgentStatisticsCounters
        {
            TotalRequests = requests,
            TotalInputTokens = input,
            TotalOutputTokens = output,
            TotalCachedInputTokens = 0,
            TotalElapsedMilliseconds = 0,
            Models =
            {
                ["llama3"] = new AgentStatisticsCounters
                {
                    TotalRequests = requests,
                    TotalInputTokens = input,
                    TotalOutputTokens = output,
                    TotalCachedInputTokens = 0,
                    TotalElapsedMilliseconds = 0
                }
            }
        };
        return new AgentStatisticsDate
        {
            Date = date,
            Agents =
            {
                [agent] = new AgentStatisticsEntry
                {
                    LastSeenUtc = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc), TimeSpan.Zero),
                    Targets =
                    {
                        [RoutingTarget.Local] = counters
                    }
                }
            }
        };
    }

    private void SeedFile(IEnumerable<AgentStatisticsDate> days) =>
        File.WriteAllText(stateFilePath, JsonSerializer.Serialize(days.ToList(), OllamaRouter.Serialization.OllamaRouterJsonSerializerContext.Default.ListAgentStatisticsDate));

    // Task #197: flexible per-(agent, target, model) day seeding for the windowed read-model
    // tests (SeedDay is fixed to Local/llama3). Rows sharing (agent, target) MERGE into one
    // target entry; rows sharing (agent, target, model) ACCUMULATE (mirroring Add's counter
    // semantics). Elapsed stays 0 (the window read model is token-driven).
    private static AgentStatisticsDate SeedDayRows(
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

            if (counters.Models.TryGetValue(model, out var existing))
            {
                existing.TotalRequests++;
                existing.TotalInputTokens += input;
                existing.TotalCachedInputTokens += cached;
                existing.TotalOutputTokens += output;
            }
            else
            {
                counters.Models[model] = new AgentStatisticsCounters
                {
                    TotalRequests = 1,
                    TotalInputTokens = input,
                    TotalCachedInputTokens = cached,
                    TotalOutputTokens = output,
                    TotalElapsedMilliseconds = 0
                };
            }
        }

        return day;
    }

    // Gives fire-and-forget saves (Task.Run) time to finish so the state file is stable to read.
    private static void WaitForPendingSaves() => Thread.Sleep(250);

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted { get; } = CancellationToken.None;
        public CancellationToken ApplicationStarting { get; } = CancellationToken.None;
        public CancellationToken ApplicationStopping { get; } = CancellationToken.None;
        public CancellationToken ApplicationStopped => stopped.Token;

        public void StopApplication() => stopped.Cancel();
    }
}
