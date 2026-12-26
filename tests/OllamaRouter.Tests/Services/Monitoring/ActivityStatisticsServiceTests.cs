using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Monitoring;

public class ActivityStatisticsServiceTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string statsFilePath;
    private readonly FakeHostApplicationLifetime lifetime = new();

    public ActivityStatisticsServiceTests()
    {
        tempDirectory = Directory.CreateTempSubdirectory("OllamaRouterTests").FullName;
        statsFilePath = Path.Combine(tempDirectory, "activity-statistics.json");
    }

    public void Dispose()
    {
        // Saves scheduled by Task.Run (rollover, throttling) are fire-and-forget; let them
        // finish before deleting the file they write.
        WaitForPendingSaves();

        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, recursive: true);
                }
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 19)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static IReadOnlyList<RoutingTarget> LegacyTargets() =>
        [RoutingTarget.Local, RoutingTarget.Remote, RoutingTarget.Cloud];

    private ActivityStatisticsService CreateSut(IReadOnlyList<RoutingTarget>? targets = null)
    {
        return new ActivityStatisticsService(statsFilePath, targets ?? LegacyTargets(), lifetime, NullLogger<ActivityStatisticsService>.Instance);
    }

    private static ActivityLogEntry Entry(RoutingTarget target, int? promptTokens, int? responseTokens, bool success = true, double elapsedMs = 100)
    {
        return new ActivityLogEntry(
            DateTimeOffset.UtcNow,
            target,
            "llama3",
            promptTokens ?? 0,
            promptTokens,
            responseTokens,
            (long)elapsedMs,
            200,
            success);
    }

    private static ActivityLogEntry EntryWithCached(RoutingTarget target, int prompt, int response, int? cached)
    {
        return new ActivityLogEntry(
            DateTimeOffset.UtcNow,
            target,
            "llama3",
            prompt,
            prompt,
            response,
            100,
            200,
            true,
            CachedInputTokens: cached);
    }

    // Task #178: entry factory with an explicit model name (the per-model tests).
    private static ActivityLogEntry EntryModel(RoutingTarget target, string model, int? promptTokens, int? responseTokens, double elapsedMs = 100, int? cached = null)
    {
        return new ActivityLogEntry(
            DateTimeOffset.UtcNow,
            target,
            model,
            promptTokens ?? 0,
            promptTokens,
            responseTokens,
            (long)elapsedMs,
            200,
            true,
            CachedInputTokens: cached);
    }

    [Fact]
    public void GetSnapshot_NoData_ReturnsZeros()
    {
        var sut = CreateSut();

        var snapshot = sut.GetSnapshot();

        Assert.Equal(0, snapshot.TodayTotal.Requests);
        Assert.Equal(0, snapshot.TodayTotal.InputTokens);
        Assert.Equal(0, snapshot.TodayTotal.OutputTokens);
        Assert.Equal(0, snapshot.Last7DaysTotal.Requests);
        Assert.All(snapshot.Today.Values, t => Assert.Equal(0, t.Requests));
    }

    [Fact]
    public void Add_SuccessfulRequestsWithTokens_CountsRequestsAndTokensPerTarget()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 100, 20));
        sut.Add(Entry(RoutingTarget.Local, 50, 10));
        sut.Add(Entry(RoutingTarget.Remote, 200, 30));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(2, snapshot.Today[RoutingTarget.Local].Requests);
        Assert.Equal(150, snapshot.Today[RoutingTarget.Local].InputTokens);
        Assert.Equal(30, snapshot.Today[RoutingTarget.Local].OutputTokens);
        Assert.Equal(1, snapshot.Today[RoutingTarget.Remote].Requests);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Cloud].Requests);
        Assert.Equal(3, snapshot.TodayTotal.Requests);
        Assert.Equal(350, snapshot.TodayTotal.InputTokens);
        Assert.Equal(60, snapshot.TodayTotal.OutputTokens);
    }

    [Fact]
    public void Add_WithCachedInputTokens_AggregatesCachedPerTargetAndTotal()
    {
        var sut = CreateSut();

        sut.Add(EntryWithCached(RoutingTarget.Local, prompt: 1000, response: 100, cached: 800));
        sut.Add(EntryWithCached(RoutingTarget.Local, prompt: 500, response: 50, cached: 100));
        sut.Add(EntryWithCached(RoutingTarget.Remote, prompt: 200, response: 30, cached: null));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(900, snapshot.Today[RoutingTarget.Local].CachedInputTokens);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Remote].CachedInputTokens);
        Assert.Equal(900, snapshot.TodayTotal.CachedInputTokens);
        Assert.Equal(900, snapshot.Last7Days[RoutingTarget.Local].CachedInputTokens);
        Assert.Equal(900, snapshot.Last7DaysTotal.CachedInputTokens);
    }

    [Fact]
    public void Add_CachedExceedingPrompt_ClampsToInputTotal()
    {
        var sut = CreateSut();

        sut.Add(EntryWithCached(RoutingTarget.Local, prompt: 100, response: 10, cached: 150));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(100, snapshot.Today[RoutingTarget.Local].CachedInputTokens);
    }

    [Fact]
    public void Save_WritesCachedTokenCounterToJsonFile()
    {
        var sut = CreateSut();

        sut.Add(EntryWithCached(RoutingTarget.Local, prompt: 1000, response: 100, cached: 800));
        sut.Save();
        WaitForPendingSaves();

        var persisted = File.ReadAllText(statsFilePath);
        Assert.Contains("\"TotalCachedInputTokens\": 800", persisted);
    }

    [Fact]
    public void Statistics_CachedTokens_RoundTripAcrossInstances()
    {
        var first = CreateSut();
        first.Add(EntryWithCached(RoutingTarget.Remote, prompt: 1000, response: 100, cached: 700));
        first.Save();
        WaitForPendingSaves();

        var second = CreateSut();
        second.Add(EntryWithCached(RoutingTarget.Remote, prompt: 100, response: 10, cached: 50));
        WaitForPendingSaves();

        var snapshot = second.GetSnapshot();

        Assert.Equal(1100, snapshot.Today[RoutingTarget.Remote].InputTokens);
        Assert.Equal(750, snapshot.Today[RoutingTarget.Remote].CachedInputTokens);
    }

    [Fact]
    public void Load_LegacyFileWithoutCachedField_DefaultsToZero()
    {
        var today = DateTime.Now.Date;
        var days = new List<ActivityStatisticsDate>
        {
            new()
            {
                Date = today,
                Statistics =
                {
                    [RoutingTarget.Local] = new ActivityStatisticsEntry { TotalRequests = 1, TotalInputTokens = 1000, TotalOutputTokens = 100 }
                }
            }
        };
        // No TotalCachedInputTokens property in the persisted JSON (legacy file).
        File.WriteAllText(statsFilePath, JsonSerializer.Serialize(days, new JsonSerializerOptions { IncludeFields = true }));

        var sut = CreateSut();

        var snapshot = sut.GetSnapshot();

        Assert.Equal(1000, snapshot.Today[RoutingTarget.Local].InputTokens);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].CachedInputTokens);
    }

    [Fact]
    public void Add_MissingActualPromptTokens_FallsBackToEstimate()
    {
        var sut = CreateSut();

        sut.Add(new ActivityLogEntry(DateTimeOffset.UtcNow, RoutingTarget.Local, "llama3", 77, null, 15, 100, 200, true));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(77, snapshot.Today[RoutingTarget.Local].InputTokens);
        Assert.Equal(1, snapshot.Today[RoutingTarget.Local].Requests);
    }

    [Fact]
    public void Add_IgnoresFailedRequestsAndRequestsWithoutOutputTokens()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 10, 10, success: false));
        sut.Add(Entry(RoutingTarget.Local, 10, null));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(0, snapshot.TodayTotal.Requests);
        Assert.Equal(0, snapshot.TodayTotal.InputTokens);
        Assert.Equal(0, snapshot.TodayTotal.OutputTokens);
    }

    // ------------------------------------------------------------------
    //  Task #84: cumulative GPU time (elapsedMs) accounting
    // ------------------------------------------------------------------

    [Fact]
    public void Add_SuccessfulRequests_AccumulateElapsedMsPerTargetAndTotal()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 100, 20, elapsedMs: 1_000));
        sut.Add(Entry(RoutingTarget.Local, 50, 10, elapsedMs: 500));
        sut.Add(Entry(RoutingTarget.Remote, 200, 30, elapsedMs: 2_500));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(1_500, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(2_500, snapshot.Today[RoutingTarget.Remote].ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Cloud].ElapsedMilliseconds);
        Assert.Equal(4_000, snapshot.TodayTotal.ElapsedMilliseconds);
        Assert.Equal(1_500, snapshot.Last7Days[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(4_000, snapshot.Last7DaysTotal.ElapsedMilliseconds);
    }

    [Fact]
    public void Add_FailedRequests_NeverCountElapsed()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 10, 10, success: false, elapsedMs: 900));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(0, snapshot.TodayTotal.ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Last7DaysTotal.ElapsedMilliseconds);
    }

    [Fact]
    public void Add_SuccessWithoutUsageReport_CountsElapsedButNoTokensOrRequests()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 10, null, elapsedMs: 750));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(750, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(750, snapshot.TodayTotal.ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].Requests);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].InputTokens);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].OutputTokens);
    }

    [Fact]
    public void Add_NegativeElapsedMs_ClampsToZero()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 10, 5, elapsedMs: -50));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(1, snapshot.Today[RoutingTarget.Local].Requests); // the usage path is unaffected
    }

    [Fact]
    public void Save_WritesElapsedCounterToJsonFile()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 100, 20, elapsedMs: 1_234));
        sut.Save();
        WaitForPendingSaves();

        var persisted = File.ReadAllText(statsFilePath);
        Assert.Contains("\"TotalElapsedMilliseconds\": 1234", persisted);
    }

    [Fact]
    public void Statistics_ElapsedMs_RoundTripsAcrossInstances()
    {
        var first = CreateSut();
        first.Add(Entry(RoutingTarget.Remote, 100, 10, elapsedMs: 2_000));
        first.Save();
        WaitForPendingSaves();

        var second = CreateSut();
        second.Add(Entry(RoutingTarget.Remote, 10, 1, elapsedMs: 3_000));
        WaitForPendingSaves();

        var snapshot = second.GetSnapshot();

        Assert.Equal(5_000, snapshot.Today[RoutingTarget.Remote].ElapsedMilliseconds);
        Assert.Equal(5_000, snapshot.Last7DaysTotal.ElapsedMilliseconds);
    }

    [Fact]
    public void Load_LegacyFileWithoutElapsedField_DefaultsToZero()
    {
        // Hand-written legacy JSON: the per-entry objects carry NO TotalElapsedMilliseconds
        // (pre-task-#84 file shape).
        var today = DateTime.Now.Date.ToString("o");
        File.WriteAllText(statsFilePath,
            "[{ \"Date\": \"" + today + "\", \"Statistics\": { \"Local\": { \"TotalRequests\": 2, \"TotalInputTokens\": 500, \"TotalOutputTokens\": 50 } } }]");

        var sut = CreateSut();

        var snapshot = sut.GetSnapshot();

        Assert.Equal(2, snapshot.Today[RoutingTarget.Local].Requests);
        Assert.Equal(500, snapshot.Today[RoutingTarget.Local].InputTokens);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Last7DaysTotal.ElapsedMilliseconds);
    }

    [Fact]
    public void GetSnapshot_Last7Days_AggregatesWithToday()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 10, 5));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(1, snapshot.Last7Days[RoutingTarget.Local].Requests);
        Assert.Equal(1, snapshot.Last7DaysTotal.Requests);
        Assert.Equal(snapshot.Today[RoutingTarget.Local].Requests, snapshot.Last7Days[RoutingTarget.Local].Requests);
    }

    [Fact]
    public void GetSnapshot_Last7Days_ExcludesOlderDays()
    {
        var today = DateTime.Now.Date;
        var days = new List<ActivityStatisticsDate>
        {
            new()
            {
                Date = today.AddDays(-8),
                Statistics =
                {
                    [RoutingTarget.Local] = new ActivityStatisticsEntry { TotalRequests = 5, TotalInputTokens = 500, TotalOutputTokens = 50 }
                }
            },
            new()
            {
                Date = today.AddDays(-2),
                Statistics =
                {
                    [RoutingTarget.Local] = new ActivityStatisticsEntry { TotalRequests = 2, TotalInputTokens = 200, TotalOutputTokens = 20, TotalElapsedMilliseconds = 900 }
                }
            }
        };
        File.WriteAllText(statsFilePath, JsonSerializer.Serialize(days, new JsonSerializerOptions { IncludeFields = true }));

        var sut = CreateSut();

        var snapshot = sut.GetSnapshot();

        Assert.Equal(2, snapshot.Last7Days[RoutingTarget.Local].Requests);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].Requests);
        Assert.Equal(200, snapshot.Last7DaysTotal.InputTokens);
        Assert.Equal(20, snapshot.Last7DaysTotal.OutputTokens);
        // Task #84: the 7-day aggregation carries the elapsed time of the included days only.
        Assert.Equal(900, snapshot.Last7Days[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(900, snapshot.Last7DaysTotal.ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
    }

    [Fact]
    public void Save_WritesTokenCountersToJsonFile()
    {
        var sut = CreateSut();

        sut.Add(Entry(RoutingTarget.Local, 100, 20));
        sut.Save();
        WaitForPendingSaves();

        var persisted = File.ReadAllText(statsFilePath);
        Assert.Contains("\"TotalInputTokens\": 100", persisted);
        Assert.Contains("\"TotalOutputTokens\": 20", persisted);
        Assert.Contains("\"TotalRequests\": 1", persisted);
    }

    [Fact]
    public void Statistics_AreRestoredAcrossInstances()
    {
        var first = CreateSut();
        first.Add(Entry(RoutingTarget.Remote, 123, 45));
        first.Save();
        WaitForPendingSaves();

        var second = CreateSut();
        second.Add(Entry(RoutingTarget.Remote, 7, 2));
        WaitForPendingSaves();

        var snapshot = second.GetSnapshot();

        Assert.Equal(2, snapshot.Today[RoutingTarget.Remote].Requests);
        Assert.Equal(130, snapshot.Today[RoutingTarget.Remote].InputTokens);
        Assert.Equal(47, snapshot.Today[RoutingTarget.Remote].OutputTokens);
    }

    [Fact]
    public void Shutdown_SavesPendingStatistics()
    {
        var sut = CreateSut();
        sut.Add(Entry(RoutingTarget.Cloud, 11, 4));

        // Let the fire-and-forget saves triggered by Add finish writing before shutdown fires.
        WaitForPendingSaves();

        lifetime.StopApplication();

        // A fresh lifetime: the shared one is already stopped, which would immediately fire
        // this instance's registered Save with its still-empty state and wipe the file.
        var second = new ActivityStatisticsService(statsFilePath, LegacyTargets(), new FakeHostApplicationLifetime(), NullLogger<ActivityStatisticsService>.Instance);

        Assert.Equal(1, second.GetSnapshot().Today[RoutingTarget.Cloud].Requests);
    }

    [Fact]
    public void NewDayBucket_IsPrePopulatedWithConfiguredTargetsAndCloud()
    {
        var sut = CreateSut();

        var snapshot = sut.GetSnapshot();

        // Cloud is always present; legacy fleet targets are synthesized from the configuration.
        Assert.True(snapshot.Today.ContainsKey(RoutingTarget.Local));
        Assert.True(snapshot.Today.ContainsKey(RoutingTarget.Remote));
        Assert.True(snapshot.Today.ContainsKey(RoutingTarget.Cloud));
        Assert.Equal(0, snapshot.Today[RoutingTarget.Cloud].Requests);
    }

    [Fact]
    public void GetSnapshot_ThreeTargetFleet_ZeroFillsTargetsWithoutTraffic()
    {
        var fleet = new[] { new RoutingTarget("desktop"), new RoutingTarget("laptop"), new RoutingTarget("server1"), RoutingTarget.Cloud };
        var sut = CreateSut(fleet);

        sut.Add(Entry(new RoutingTarget("desktop"), 10, 5));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(1, snapshot.Today[new RoutingTarget("desktop")].Requests);
        // Zero-filled entries for the targets without traffic.
        Assert.Equal(0, snapshot.Today[new RoutingTarget("laptop")].Requests);
        Assert.Equal(0, snapshot.Today[new RoutingTarget("server1")].Requests);
        Assert.Equal(0, snapshot.Today[RoutingTarget.Cloud].Requests);
        Assert.Equal(1, snapshot.TodayTotal.Requests);

        Assert.Equal(1, snapshot.Last7Days[new RoutingTarget("desktop")].Requests);
        Assert.Equal(0, snapshot.Last7Days[new RoutingTarget("laptop")].Requests);
        Assert.Equal(0, snapshot.Last7Days[RoutingTarget.Cloud].Requests);
        Assert.Equal(1, snapshot.Last7DaysTotal.Requests);
        // Task #84: zero-fill entries carry 0 elapsed time as well.
        Assert.Equal(100, snapshot.Today[new RoutingTarget("desktop")].ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Today[new RoutingTarget("laptop")].ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Last7Days[RoutingTarget.Cloud].ElapsedMilliseconds);
        Assert.Equal(100, snapshot.Last7DaysTotal.ElapsedMilliseconds);
    }

    // ------------------------------------------------------------------
    //  Task #178: per-model counters (Models breakdown + legacy migration)
    // ------------------------------------------------------------------

    [Fact]
    public void Add_MultipleModels_PerTargetAndPerModel_CounterSumInvariant()
    {
        var sut = CreateSut();

        sut.Add(EntryModel(RoutingTarget.Local, "model-a", 100, 20, elapsedMs: 100));
        sut.Add(EntryModel(RoutingTarget.Local, "model-a", 50, 10, elapsedMs: 50));
        sut.Add(EntryModel(RoutingTarget.Local, "model-b", 200, 30, elapsedMs: 200, cached: 40));
        sut.Add(EntryModel(RoutingTarget.Remote, "model-b", 80, 5, elapsedMs: 80));

        var snapshot = sut.GetSnapshot();

        var byModel = snapshot.Last7DaysByModel!;
        Assert.Equal([RoutingTarget.Local, RoutingTarget.Remote], byModel.Keys.OrderBy(k => k.Value).ToArray());
        var local = byModel[RoutingTarget.Local];
        Assert.Equal(["model-a", "model-b"], local.Keys.OrderBy(k => k).ToArray());
        Assert.Equal(new ActivityStatisticsTotals(2, 150, 30, 0, 150), local["model-a"]);
        Assert.Equal(new ActivityStatisticsTotals(1, 200, 30, 40, 200), local["model-b"]);
        Assert.Equal(new ActivityStatisticsTotals(1, 80, 5, 0, 80), byModel[RoutingTarget.Remote]["model-b"]);

        // TodayByModel carries the same breakdown for today's window.
        Assert.Equal(new ActivityStatisticsTotals(2, 150, 30, 0, 150), snapshot.TodayByModel![RoutingTarget.Local]["model-a"]);

        // The per-target counters stay authoritative and equal the per-model sums (invariant
        // by construction) — the target-level math is unchanged vs. today.
        Assert.Equal(new ActivityStatisticsTotals(3, 350, 60, 40, 350), snapshot.Last7Days[RoutingTarget.Local]);
        Assert.Equal(local.Values.Sum(t => t.Requests), snapshot.Last7Days[RoutingTarget.Local].Requests);
        Assert.Equal(local.Values.Sum(t => t.InputTokens), snapshot.Last7Days[RoutingTarget.Local].InputTokens);
        Assert.Equal(local.Values.Sum(t => t.OutputTokens), snapshot.Last7Days[RoutingTarget.Local].OutputTokens);
        Assert.Equal(local.Values.Sum(t => t.CachedInputTokens), snapshot.Last7Days[RoutingTarget.Local].CachedInputTokens);
        Assert.Equal(local.Values.Sum(t => t.ElapsedMilliseconds), snapshot.Last7Days[RoutingTarget.Local].ElapsedMilliseconds);
        // Total includes the Remote model-b request too (3 Local + 1 Remote).
        Assert.Equal(4, snapshot.Last7DaysTotal.Requests);
    }

    [Fact]
    public void Add_UsagelessSuccess_ElapsedAttributedToModelKey_WithZeroCounters()
    {
        var sut = CreateSut();

        sut.Add(EntryModel(RoutingTarget.Local, "model-a", 10, null, elapsedMs: 750));

        var snapshot = sut.GetSnapshot();

        Assert.Equal(new ActivityStatisticsTotals(0, 0, 0, 0, 750), snapshot.Last7DaysByModel![RoutingTarget.Local]["model-a"]);
        Assert.Equal(750, snapshot.Last7Days[RoutingTarget.Local].ElapsedMilliseconds);
        Assert.Equal(0, snapshot.Last7Days[RoutingTarget.Local].Requests);
    }

    [Fact]
    public void Add_EmptyOrWhitespaceModelName_UsesFallbackKey()
    {
        var sut = CreateSut();

        sut.Add(EntryModel(RoutingTarget.Local, "", 10, 5));
        sut.Add(EntryModel(RoutingTarget.Local, "   ", 20, 10));

        var byModel = sut.GetSnapshot().Last7DaysByModel![RoutingTarget.Local];

        Assert.Equal([ModelUsage.FallbackKey], byModel.Keys.OrderBy(k => k).ToArray());
        Assert.Equal(new ActivityStatisticsTotals(2, 30, 15, 0, 200), byModel[ModelUsage.FallbackKey]);
    }

    [Fact]
    public void Add_UnknownModelName_IsLegitimateKey_NotMergedIntoFallback()
    {
        var sut = CreateSut();

        sut.Add(EntryModel(RoutingTarget.Local, "unknown", 10, 5));

        var byModel = sut.GetSnapshot().Last7DaysByModel![RoutingTarget.Local];

        Assert.Equal(["unknown"], byModel.Keys.OrderBy(k => k).ToArray());
        Assert.Equal(new ActivityStatisticsTotals(1, 10, 5, 0, 100), byModel["unknown"]);
    }

    [Fact]
    public void Load_LegacyFileWithoutModels_MigratesNonZeroTotalsToFallbackKey_AndSaveWritesUpgradedShape()
    {
        // Hand-written legacy file (pre-task-#178 shape): no "Models" property at all.
        var today = DateTime.Now.Date.ToString("o");
        File.WriteAllText(statsFilePath,
            "[{ \"Date\": \"" + today + "\", \"Statistics\": { \"Local\": { \"TotalRequests\": 2, \"TotalInputTokens\": 500, \"TotalOutputTokens\": 50, \"TotalCachedInputTokens\": 10, \"TotalElapsedMilliseconds\": 120 }, \"Remote\": { \"TotalRequests\": 0 } } }]");

        var sut = CreateSut();

        var snapshot = sut.GetSnapshot();

        // The legacy totals migrate into the fallback key EXACTLY (no data loss) and the
        // per-target totals stay identical.
        Assert.Equal(new ActivityStatisticsTotals(2, 500, 50, 10, 120), snapshot.Last7DaysByModel![RoutingTarget.Local][ModelUsage.FallbackKey]);
        Assert.Equal(new ActivityStatisticsTotals(2, 500, 50, 10, 120), snapshot.Last7Days[RoutingTarget.Local]);
        // All-zero legacy entries stay zero/empty (no fallback entry is invented).
        Assert.False(snapshot.Last7DaysByModel!.ContainsKey(RoutingTarget.Remote));

        // The next Save rewrites the file in the upgraded per-model shape (one-time migration).
        sut.Save();
        WaitForPendingSaves();

        var persisted = File.ReadAllText(statsFilePath);
        Assert.Contains("\"Models\"", persisted);
        Assert.Contains("\"*\"", persisted);
    }

    [Fact]
    public void Statistics_PerModel_RoundTripAcrossInstances_IncludingColonModelNames()
    {
        // Round-trip through the source-generated serializer context (the AOT-safety proof):
        // multiple models per target, incl. a colon-containing name (gpt-oss:20b) as a key.
        var first = CreateSut();
        first.Add(EntryModel(RoutingTarget.Remote, "gpt-oss:20b", 1_000, 200, elapsedMs: 300, cached: 250));
        first.Add(EntryModel(RoutingTarget.Remote, "model-a", 400, 40, elapsedMs: 100));
        first.Save();
        WaitForPendingSaves();

        var second = CreateSut();
        second.Add(EntryModel(RoutingTarget.Remote, "gpt-oss:20b", 500, 50, elapsedMs: 50));
        WaitForPendingSaves();

        var snapshot = second.GetSnapshot();

        var remote = snapshot.Last7DaysByModel![RoutingTarget.Remote];
        Assert.Equal(new ActivityStatisticsTotals(2, 1_500, 250, 250, 350), remote["gpt-oss:20b"]);
        Assert.Equal(new ActivityStatisticsTotals(1, 400, 40, 0, 100), remote["model-a"]);
        // Target totals equal the per-model sums across the restart.
        Assert.Equal(1_900, snapshot.Last7Days[RoutingTarget.Remote].InputTokens);
        Assert.Equal(290, snapshot.Last7Days[RoutingTarget.Remote].OutputTokens);
    }

    [Fact]
    public void Add_ConcurrentMultipleModels_AndConcurrentSnapshots_NoLostCounters_NoThrow()
    {
        // Regression gate (task #178 thread-safety): Add runs LOCK-FREE on the request path
        // while GetSnapshot enumerates the per-model dictionaries (the /monitor/api poll) — the
        // per-model map must be a ConcurrentDictionary (atomic GetOrAdd + safe enumeration);
        // with a plain Dictionary, concurrent first-inserts of the same model key lose
        // increments (breaking target total == Σ per-model) and enumeration can throw.
        var sut = CreateSut();
        var errors = new ConcurrentBag<Exception>();
        var workers = new List<Thread>();
        for (var t = 0; t < 8; t++)
        {
            var thread = t;
            workers.Add(new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < 150; i++)
                    {
                        // Two models per target; concurrent first-inserts of the SAME key
                        // are exactly the contended case.
                        sut.Add(EntryModel(RoutingTarget.Local, thread % 2 == 0 ? "model-a" : "model-b", 10, 2, elapsedMs: 1));
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }));
        }

        // The monitor-endpoint read path racing the writers (enumerates the per-model maps).
        var reader = new Thread(() =>
        {
            try
            {
                for (var i = 0; i < 300; i++)
                {
                    sut.GetSnapshot();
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

        var snapshot = sut.GetSnapshot();
        var local = snapshot.Last7DaysByModel![RoutingTarget.Local];
        // 8 threads × 150 = 1200 requests, 600 per model — exact (no lost increments), and
        // the per-target total equals the per-model sum (the A1 invariant).
        Assert.Equal(new ActivityStatisticsTotals(600, 6_000, 1_200, 0, 600), local["model-a"]);
        Assert.Equal(new ActivityStatisticsTotals(600, 6_000, 1_200, 0, 600), local["model-b"]);
        Assert.Equal(new ActivityStatisticsTotals(1_200, 12_000, 2_400, 0, 1_200), snapshot.Last7Days[RoutingTarget.Local]);
    }

    [Fact]
    public void Add_LoadedTodayBucketMissingNewlyConfiguredTarget_DoesNotThrowAndRecordsCounters()
    {
        var today = DateTime.Now.Date.ToString("o");
        File.WriteAllText(statsFilePath,
            "[{ \"Date\": \"" + today + "\", \"Statistics\": { \"Local\": { \"TotalRequests\": 1, \"TotalInputTokens\": 100, \"TotalOutputTokens\": 10 }, \"Cloud\": { \"TotalRequests\": 0 } } }]");

        var fleet = new[] { RoutingTarget.Local, new RoutingTarget("AIServer1"), new RoutingTarget("AIServer2"), RoutingTarget.Cloud };
        var sut = CreateSut(fleet);

        var aiServer2 = new RoutingTarget("AIServer2");
        sut.Add(EntryModel(aiServer2, "Qwen4-35B-A3B:latest", 200, 40, elapsedMs: 500));
        sut.Add(EntryModel(aiServer2, "Qwen4-35B-A3B:latest", 50, null, elapsedMs: 250));
        sut.Save();
        WaitForPendingSaves();

        var snapshot = sut.GetSnapshot();
        Assert.Equal(1, snapshot.Today[aiServer2].Requests);
        Assert.Equal(200, snapshot.Today[aiServer2].InputTokens);
        Assert.Equal(40, snapshot.Today[aiServer2].OutputTokens);
        Assert.Equal(750, snapshot.Today[aiServer2].ElapsedMilliseconds);
        Assert.Equal(2, snapshot.TodayTotal.Requests);

        var reloaded = CreateSut(fleet);
        var reloadedSnapshot = reloaded.GetSnapshot();
        Assert.Equal(1, reloadedSnapshot.Today[aiServer2].Requests);
        Assert.Equal(200, reloadedSnapshot.Today[aiServer2].InputTokens);
        Assert.Equal(750, reloadedSnapshot.Today[aiServer2].ElapsedMilliseconds);
    }

    [Fact]
    public void Add_TargetAddedDynamicallyViaOptionsMonitor_RecordedAndVisibleInSnapshot()
    {
        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = "http://localhost:11434" }
            ]
        });

        var sut = new ActivityStatisticsService(statsFilePath, monitor, lifetime, NullLogger<ActivityStatisticsService>.Instance);

        // Create today's bucket with only Local + Cloud.
        sut.Add(Entry(RoutingTarget.Local, 100, 20, elapsedMs: 100));

        // Dynamically add AIServer1 and AIServer2 without restarting.
        monitor.SetValue(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = "http://localhost:11434" },
                new OllamaTargetOptions { Name = "AIServer1", Url = "http://aiserver1:11434" },
                new OllamaTargetOptions { Name = "AIServer2", Url = "http://aiserver2:11434" }
            ]
        });

        var aiServer1 = new RoutingTarget("AIServer1");
        var aiServer2 = new RoutingTarget("AIServer2");
        sut.Add(EntryModel(aiServer2, "Qwen4-35B-A3B:latest", 25628, 300, elapsedMs: 2100));
        WaitForPendingSaves();

        var snapshot = sut.GetSnapshot();
        Assert.True(snapshot.Today.ContainsKey(aiServer1));
        Assert.Equal(0, snapshot.Today[aiServer1].Requests);
        Assert.Equal(1, snapshot.Today[aiServer2].Requests);
        Assert.Equal(25628, snapshot.Today[aiServer2].InputTokens);
        Assert.Equal(300, snapshot.Today[aiServer2].OutputTokens);
        Assert.Equal(2, snapshot.TodayTotal.Requests);
        Assert.Equal(2, snapshot.Last7DaysTotal.Requests);
    }

    [Fact]
    public void Add_ConcurrentNewTargets_NoThrowAndExactCounts()
    {
        var sut = CreateSut([RoutingTarget.Local, RoutingTarget.Cloud]);
        sut.Add(Entry(RoutingTarget.Local, 10, 5, elapsedMs: 10));
        sut.Save();
        WaitForPendingSaves();

        var errors = new ConcurrentBag<Exception>();
        var targetA = new RoutingTarget("AIServer1");
        var targetB = new RoutingTarget("AIServer2");
        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = "http://localhost:11434" },
                new OllamaTargetOptions { Name = "AIServer1", Url = "http://aiserver1:11434" },
                new OllamaTargetOptions { Name = "AIServer2", Url = "http://aiserver2:11434" }
            ]
        });

        var liveSut = new ActivityStatisticsService(statsFilePath, monitor, lifetime, NullLogger<ActivityStatisticsService>.Instance);
        // Trigger Load() while AIServer1/AIServer2 are absent from today's persisted bucket (only Local + Cloud exist).
        var preSnapshot = liveSut.GetSnapshot();
        Assert.Equal(1, preSnapshot.Today[RoutingTarget.Local].Requests);

        var workers = new List<Thread>();
        for (var t = 0; t < 8; t++)
        {
            var target = t % 2 == 0 ? targetA : targetB;
            workers.Add(new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < 100; i++)
                    {
                        liveSut.Add(EntryModel(target, "model-x", 10, 2, elapsedMs: 5));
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
                    liveSut.GetSnapshot();
                    Thread.SpinWait(50);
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
        WaitForPendingSaves();

        Assert.Empty(errors);
        var snapshot = liveSut.GetSnapshot();
        Assert.Equal(1, snapshot.Today[RoutingTarget.Local].Requests);
        Assert.Equal(400, snapshot.Today[targetA].Requests);
        Assert.Equal(400, snapshot.Today[targetB].Requests);
        Assert.Equal(801, snapshot.TodayTotal.Requests);
        Assert.Equal(400, snapshot.TodayByModel![targetA]["model-x"].Requests);
        Assert.Equal(400, snapshot.TodayByModel![targetB]["model-x"].Requests);
    }

    [Fact]
    public void Save_BeforeLoad_DoesNotOverwritePersistedStatistics()
    {
        var first = CreateSut();
        first.Add(Entry(RoutingTarget.Local, 120, 30, elapsedMs: 250));
        first.Save();
        WaitForPendingSaves();

        var secondLifetime = new FakeHostApplicationLifetime();
        var second = new ActivityStatisticsService(statsFilePath, LegacyTargets(), secondLifetime, NullLogger<ActivityStatisticsService>.Instance);
        // Save() and ApplicationStopped before any Add/GetSnapshot (before Load() runs).
        second.Save();
        secondLifetime.StopApplication();
        WaitForPendingSaves();

        var third = new ActivityStatisticsService(statsFilePath, LegacyTargets(), new FakeHostApplicationLifetime(), NullLogger<ActivityStatisticsService>.Instance);
        var snapshot = third.GetSnapshot();
        Assert.Equal(1, snapshot.Today[RoutingTarget.Local].Requests);
        Assert.Equal(120, snapshot.Today[RoutingTarget.Local].InputTokens);
        Assert.Equal(30, snapshot.Today[RoutingTarget.Local].OutputTokens);
        Assert.Equal(250, snapshot.Today[RoutingTarget.Local].ElapsedMilliseconds);
    }

    [Fact]
    public void Add_BlankTarget_IsIgnoredAndNotPersisted()
    {
        var sut = CreateSut([RoutingTarget.Local, RoutingTarget.Cloud]);

        sut.Add(Entry(default, 100, 20, elapsedMs: 50));
        sut.Add(Entry(new RoutingTarget("   "), 100, 20, elapsedMs: 50));
        sut.Add(Entry(RoutingTarget.Local, 40, 10, elapsedMs: 25));
        sut.Save();
        WaitForPendingSaves();

        var snapshot = sut.GetSnapshot();
        Assert.Equal(1, snapshot.TodayTotal.Requests);
        Assert.Equal(25, snapshot.TodayTotal.ElapsedMilliseconds);
        Assert.DoesNotContain(snapshot.Today.Keys, k => string.IsNullOrWhiteSpace(k.Value));
        Assert.DoesNotContain(snapshot.TodayByModel!.Keys, k => string.IsNullOrWhiteSpace(k.Value));

        var persisted = File.ReadAllText(statsFilePath);
        Assert.DoesNotContain("\"\":", persisted);
        Assert.DoesNotContain("\"   \":", persisted);
    }

    // Gives fire-and-forget saves (Task.Run) time to finish so the stats file is stable to read.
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
