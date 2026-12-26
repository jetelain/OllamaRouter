using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Catalog;

public sealed class CandidateModelCatalogServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _defaultLocalPath;

    public CandidateModelCatalogServiceTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("catalogsvc-").FullName;
        _defaultLocalPath = Path.Combine(_tempDir, "models.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public int RequestCount { get; private set; }
        public HttpRequestHeaders? LastRequestHeaders { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequestHeaders = request.Headers;
            return _handler(request, cancellationToken);
        }
    }

    private static string BuildSampleCatalogJson(
        bool includeInkling = true,
        bool includeQwen4 = true,
        bool includeCustomRolePreference = false)
    {
        var models = new List<CandidateModel>
        {
            new(
                Name: "jetelain/Qwen3.6-35B-A3B:q4",
                Roles: [UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
                Architecture: "MoE",
                TotalParams: 35_000_000_000,
                ActiveParams: 3_200_000_000,
                Quantization: "UD-Q4_K_XL",
                BitsPerWeight: 4,
                Layers: 41,
                KvHeads: 2,
                HeadDim: 128,
                NativeContext: 262_144,
                DefaultContext: 65_536,
                ModelClass: CandidateModelClass.MoE,
                AllowCpuOffload: true,
                EstimatedWeightsMB: 22_528,
                KvBytesPerToken: 22_528,
                Family: "Qwen3.6-35B-A3B",
                QualityRank: 5)
        };

        if (includeInkling)
        {
            models.Add(new CandidateModel(
                Name: "jetelain/Inkling-2-Mini:q4",
                Roles: [UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
                Architecture: "MoE",
                TotalParams: 26_200_000_000,
                ActiveParams: 5_400_000_000,
                Quantization: "UD-Q4_K_XL",
                BitsPerWeight: 4,
                Layers: 24,
                KvHeads: 2,
                HeadDim: 128,
                NativeContext: 262_144,
                DefaultContext: 16_384,
                ModelClass: CandidateModelClass.MoE,
                AllowCpuOffload: false,
                EstimatedWeightsMB: 18_022,
                KvBytesPerToken: 16_384,
                Family: "Inkling-2-Mini",
                QualityRank: 4));
            models.Add(new CandidateModel(
                Name: "jetelain/Inkling-2-Mini:q8",
                Roles: [UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
                Architecture: "MoE",
                TotalParams: 26_200_000_000,
                ActiveParams: 5_400_000_000,
                Quantization: "UD-Q8_K_XL",
                BitsPerWeight: 8,
                Layers: 24,
                KvHeads: 2,
                HeadDim: 128,
                NativeContext: 262_144,
                DefaultContext: 8_192,
                ModelClass: CandidateModelClass.MoE,
                AllowCpuOffload: false,
                EstimatedWeightsMB: 23_450,
                KvBytesPerToken: 16_384,
                Family: "Inkling-2-Mini",
                QualityRank: 3));
        }

        if (includeQwen4)
        {
            models.Add(new CandidateModel(
                Name: "jetelain/Qwen4-35B-A3B:q4",
                Roles: [UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
                Architecture: "MoE",
                TotalParams: 35_000_000_000,
                ActiveParams: 3_000_000_000,
                Quantization: "UD-Q4_K_XL",
                BitsPerWeight: 4,
                Layers: 40,
                KvHeads: 2,
                HeadDim: 256,
                NativeContext: 262_144,
                DefaultContext: 114_688,
                ModelClass: CandidateModelClass.MoE,
                AllowCpuOffload: true,
                EstimatedWeightsMB: 37_069,
                KvBytesPerToken: 12_288,
                Family: "Qwen4-35B-A3B",
                QualityRank: 4));
        }

        var rolePref = includeCustomRolePreference
            ? new Dictionary<string, IReadOnlyList<string>>
            {
                ["BasicModel"] = ["Qwen4-35B-A3B", "Qwen3.6-35B-A3B"]
            }
            : null;

        var doc = new CandidateModelCatalogDocument(
            SchemaVersion: 1,
            UpdatedAt: new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero),
            BenchmarkContextLadder: [32768, 65536, 131072, 262144],
            RoleFamilyPreference: rolePref,
            Models: models);

        return JsonSerializer.Serialize(doc, OllamaRouterJsonSerializerContext.Default.CandidateModelCatalogDocument);
    }

    private CandidateModelCatalogService CreateService(
        OllamaRouterOptions? options = null,
        HttpMessageHandler? handler = null,
        string? localPath = null,
        TimeProvider? timeProvider = null)
    {
        var opts = options ?? new OllamaRouterOptions();
        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(opts);
        var httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        return new CandidateModelCatalogService(
            monitor,
            httpClient,
            NullLogger<CandidateModelCatalogService>.Instance,
            localPath ?? _defaultLocalPath,
            timeProvider);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_lock)
            {
                _timers.Add(timer);
                timer.SetScheduleLocked(_now, dueTime, period);
            }

            return timer;
        }

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    return _timers.Count(t => !t.Disposed && t.NextFireUtc.HasValue);
                }
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> toFire = [];
            lock (_lock)
            {
                _now += delta;
                foreach (var timer in _timers)
                {
                    if (!timer.Disposed && timer.NextFireUtc is { } fireAt && fireAt <= _now)
                    {
                        toFire.Add((timer.Callback, timer.State));
                        if (timer.Period > TimeSpan.Zero && timer.Period != Timeout.InfiniteTimeSpan)
                        {
                            timer.NextFireUtc = _now + timer.Period;
                        }
                        else
                        {
                            timer.NextFireUtc = null;
                        }
                    }
                }
            }

            foreach (var (cb, st) in toFire)
            {
                cb(st);
            }
        }

        private void RemoveTimer(ManualTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? NextFireUtc { get; set; }
            public TimeSpan Period { get; private set; }
            public bool Disposed { get; private set; }

            public void SetScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                Period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    NextFireUtc = null;
                }
                else
                {
                    NextFireUtc = now + (dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    SetScheduleLocked(owner._now, dueTime, period);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._lock)
                {
                    Disposed = true;
                    NextFireUtc = null;
                    owner.RemoveTimer(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public void Startup_EmbeddedFallback_LoadsCuratedEightModelsAndDefaults()
    {
        using var service = CreateService();

        var snapshot = service.GetSnapshot();
        Assert.Equal(CandidateCatalogSource.Embedded, snapshot.Source);
        Assert.Equal(12, snapshot.Catalog.Models.Count);
        Assert.Equal(8, snapshot.Catalog.BenchmarkContextLadder.Count);
        Assert.Equal(5, snapshot.Catalog.RoleFamilyPreference.Count);
        Assert.Equal(
            CandidateModelCatalogOptions.DefaultModels.Select(m => m.Name).ToList(),
            snapshot.Catalog.Models.Select(m => m.Name).ToList());
        Assert.Equal(
            CandidateModelCatalogOptions.DefaultBenchmarkContextLadder,
            snapshot.Catalog.BenchmarkContextLadder);
        foreach (var (role, expectedFamilies) in CandidateModelCatalogOptions.DefaultRoleFamilyPreference)
        {
            Assert.Equal(expectedFamilies, snapshot.Catalog.RoleFamilyPreference[role]);
        }
    }

    [Fact]
    public async Task AirGappedMode_LoadsValidAppDataFile_AndFallsBackWhenInvalidOrMissing()
    {
        var json = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true, includeCustomRolePreference: true);
        await File.WriteAllTextAsync(_defaultLocalPath, json, Encoding.UTF8);

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions { Url = "" }
        };
        using var service = CreateService(options);

        var snapshot = service.GetSnapshot();
        Assert.Equal(CandidateCatalogSource.LocalFile, snapshot.Source);
        Assert.Equal(4, snapshot.Catalog.Models.Count);
        Assert.Equal(["Qwen4-35B-A3B", "Qwen3.6-35B-A3B"], snapshot.Catalog.RoleFamilyPreference[UsageRole.BasicModel]);

        // Removing the local file in air-gapped mode and refreshing falls back to embedded.
        File.Delete(_defaultLocalPath);
        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
        Assert.Equal(12, service.Current.Models.Count);

        // Corrupt local file is ignored and keeps embedded fallback.
        await File.WriteAllTextAsync(_defaultLocalPath, "{not valid json", Encoding.UTF8);
        Assert.False(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
    }

    [Fact]
    public async Task RemoteFetch_ValidPayload_UpdatesLiveCatalogAndPersistsCache_WithETag304Support()
    {
        var remoteJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true);
        var returnNotModified = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            if (returnNotModified)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            return Task.FromResult(response);
        });

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions
            {
                Url = "https://nightcodeforge.dev/models.json",
                RefreshIntervalHours = 0
            }
        };
        using var service = CreateService(options, handler);
        IOptions<CandidateModelCatalogOptions> liveOptions = new LiveCandidateModelCatalogOptions(service);

        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
        Assert.Equal(12, liveOptions.Value.Models.Count);

        var updated = await service.RefreshAsync();
        Assert.True(updated);
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.Equal(4, service.Current.Models.Count);
        Assert.Equal(4, liveOptions.Value.Models.Count);
        Assert.True(File.Exists(_defaultLocalPath));
        Assert.Equal(remoteJson, await File.ReadAllTextAsync(_defaultLocalPath));

        // Second refresh sends If-None-Match and handles 304 Not Modified without changing state.
        returnNotModified = true;
        Assert.False(await service.RefreshAsync());
        Assert.NotNull(handler.LastRequestHeaders);
        Assert.Contains(handler.LastRequestHeaders!.IfNoneMatch, e => e.Tag == "\"v2\"");
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
    }

    [Fact]
    public async Task RemoteFetch_FailureOrInvalidPayload_FallsBackToAppDataAndDoesNotOverwriteValidCache()
    {
        var cachedJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: false);
        await File.WriteAllTextAsync(_defaultLocalPath, cachedJson, Encoding.UTF8);

        var responseToReturn = HttpStatusCode.InternalServerError;
        var bodyToReturn = "{}";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(responseToReturn)
        {
            Content = new StringContent(bodyToReturn, Encoding.UTF8, "application/json")
        }));

        using var service = CreateService(handler: handler);
        Assert.Equal(CandidateCatalogSource.LocalFile, service.GetSnapshot().Source);
        Assert.Equal(3, service.Current.Models.Count);

        // HTTP 500 keeps LocalFile cache intact.
        Assert.False(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.LocalFile, service.GetSnapshot().Source);
        Assert.Equal(cachedJson, await File.ReadAllTextAsync(_defaultLocalPath));

        // HTTP 200 with invalid schema/empty models does NOT overwrite the valid LocalFile cache.
        responseToReturn = HttpStatusCode.OK;
        bodyToReturn = """{"schemaVersion":1,"models":[]}""";
        Assert.False(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.LocalFile, service.GetSnapshot().Source);
        Assert.Equal(cachedJson, await File.ReadAllTextAsync(_defaultLocalPath));
    }

    [Fact]
    public async Task RemoteFetch_NonHttpSchemeOrOversizedPayload_IsRejectedSafely()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var oversized = new string(' ', CandidateModelCatalogService.MaxCatalogBytes + 64);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(oversized, Encoding.UTF8, "application/json")
            });
        });

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions { Url = "file:///etc/passwd" }
        };
        using var service = CreateService(options, handler);

        Assert.False(await service.RefreshAsync());
        Assert.Equal(0, handler.RequestCount);

        options.ModelCatalog.Url = "https://nightcodeforge.dev/models.json";
        Assert.False(await service.RefreshAsync());
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
    }

    [Fact]
    public async Task FindModelAndTryResolveCpuOffload_HandleExactAliasesNamespacesAndAmbiguity()
    {
        var json = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true);
        await File.WriteAllTextAsync(_defaultLocalPath, json, Encoding.UTF8);

        var options = new OllamaRouterOptions { ModelCatalog = new ModelCatalogOptions { Url = "" } };
        using var service = CreateService(options);

        // Exact match
        Assert.NotNull(service.FindModel("jetelain/Inkling-2-Mini:q4"));
        Assert.True(service.TryResolveCpuOffload("jetelain/Inkling-2-Mini:q4", out var allowInkling, out _));
        Assert.False(allowInkling);

        // Namespace-stripped tag match
        Assert.NotNull(service.FindModel("Inkling-2-Mini:q8"));
        Assert.True(service.TryResolveCpuOffload("Inkling-2-Mini:q8", out var allowInklingQ8, out _));
        Assert.False(allowInklingQ8);

        // Alias without tag when all variants share AllowCpuOffload=false
        Assert.Null(service.FindModel("Inkling-2-Mini-Q8")); // two Inkling variants exist in catalog
        Assert.True(service.TryResolveCpuOffload("Inkling-2-Mini-Q8", out var allowAlias, out _));
        Assert.False(allowAlias);

        // CPU-offloadable MoE Qwen4
        Assert.True(service.TryResolveCpuOffload("Qwen4-35B-A3B", out var allowQwen4, out _));
        Assert.True(allowQwen4);

        // Undelimited prefix extension must NOT false-match
        Assert.False(service.TryResolveCpuOffload("Qwen4-35B-A3BExtra", out _, out _));

        // Ambiguous variants with conflicting AllowCpuOffload return false
        var mixedJson = """
        {
          "schemaVersion": 1,
          "models": [
            {
              "name": "jetelain/HybridFam:q4",
              "roles": ["AgenticChat"],
              "architecture": "MoE",
              "totalParams": 20000000000,
              "activeParams": 3000000000,
              "quantization": "Q4",
              "bitsPerWeight": 4,
              "layers": 32,
              "kvHeads": 2,
              "headDim": 128,
              "nativeContext": 131072,
              "defaultContext": 32768,
              "allowCpuOffload": true,
              "family": "HybridFam"
            },
            {
              "name": "jetelain/HybridFam:q8",
              "roles": ["AgenticChat"],
              "architecture": "MoE",
              "totalParams": 20000000000,
              "activeParams": 3000000000,
              "quantization": "Q8",
              "bitsPerWeight": 8,
              "layers": 32,
              "kvHeads": 2,
              "headDim": 128,
              "nativeContext": 131072,
              "defaultContext": 32768,
              "allowCpuOffload": false,
              "family": "HybridFam"
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(_defaultLocalPath, mixedJson, Encoding.UTF8);
        Assert.True(await service.RefreshAsync());
        Assert.False(service.TryResolveCpuOffload("HybridFam", out _, out _));
        Assert.True(service.TryResolveCpuOffload("HybridFam:q4", out var q4Allow, out _));
        Assert.True(q4Allow);
        Assert.True(service.TryResolveCpuOffload("HybridFam:q8", out var q8Allow, out _));
        Assert.False(q8Allow);
    }

    [Fact]
    public async Task HostedService_StartAndStop_CompletesWithoutBlocking()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions
            {
                Url = "https://nightcodeforge.dev/models.json",
                RefreshIntervalHours = 24
            }
        };
        using var service = CreateService(options, handler);

        var startTask = service.StartAsync(CancellationToken.None);
        Assert.True(startTask.IsCompleted);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await service.StopAsync(stopCts.Token);
    }

    [Fact]
    public void EmbeddedCatalog_Models_ContainExpectedProvisionalBenchmarks()
    {
        using var service = CreateService();
        var byName = service.Current.Models.ToDictionary(m => m.Name, StringComparer.Ordinal);

        Assert.Equal(0.901, Assert.Single(byName["jetelain/Muse-Glimmer-1.5:q4"].Benchmarks!).Score);
        Assert.Equal(0.89, Assert.Single(byName["jetelain/Inkling-2-Mini:q8"].Benchmarks!).Score);
        Assert.Equal(0.879, Assert.Single(byName["jetelain/Muse-Glimmer-1.5:i3"].Benchmarks!).Score);
        Assert.Equal(0.879, Assert.Single(byName["jetelain/Inkling-2-Mini:q4"].Benchmarks!).Score);
        Assert.Equal(0.868, Assert.Single(byName["jetelain/Qwen4-35B-A3B:q4"].Benchmarks!).Score);
        Assert.Equal(0.824, Assert.Single(byName["jetelain/Qwen4-35B-A3B:q8"].Benchmarks!).Score);
        Assert.Equal(0.769, Assert.Single(byName["jetelain/Qwen3.8-27B:latest"].Benchmarks!).Score);
        Assert.Equal(0.725, Assert.Single(byName["jetelain/Qwen3.8-27B:iq3"].Benchmarks!).Score);
        Assert.Equal(0.681, Assert.Single(byName["jetelain/Qwen3.6-35B-A3B:code"].Benchmarks!).Score);
        Assert.Equal(0.659, Assert.Single(byName["jetelain/Qwen3.6-35B-A3B:q4"].Benchmarks!).Score);
        Assert.Equal(0.582, Assert.Single(byName["jetelain/Flint:q4"].Benchmarks!).Score);
        Assert.Equal(0.527, Assert.Single(byName["jetelain/Flint:q8"].Benchmarks!).Score);

        foreach (var benchName in new[]
        {
            "jetelain/Muse-Glimmer-1.5:q4",
            "jetelain/Inkling-2-Mini:q8",
            "jetelain/Muse-Glimmer-1.5:i3",
            "jetelain/Inkling-2-Mini:q4",
            "jetelain/Qwen4-35B-A3B:q4",
            "jetelain/Qwen4-35B-A3B:q8",
            "jetelain/Qwen3.8-27B:latest",
            "jetelain/Qwen3.8-27B:iq3",
            "jetelain/Qwen3.6-35B-A3B:code",
            "jetelain/Qwen3.6-35B-A3B:q4",
            "jetelain/Flint:q4",
            "jetelain/Flint:q8"
        })
        {
            var entry = Assert.Single(byName[benchName].Benchmarks!);
            Assert.Equal("NightCodeForge-v1-full", entry.Name);
            Assert.True(entry.InputTokens > 0);
            Assert.True(entry.CachedInputTokens > 0);
            Assert.True(entry.OutputTokens > 0);
            Assert.False(string.IsNullOrWhiteSpace(entry.Hardware));
            Assert.True(entry.DurationSeconds > 0);
            Assert.True(entry.OutputTokensPerSecond > 0);
            Assert.True(entry.InputTokensPerSecond > 0);

            Assert.True(BenchmarkPerformancePredictor.TryPredict(entry, entry.OutputTokensPerSecond, out var prediction, entry.InputTokensPerSecond));
            Assert.Equal(entry.DurationSeconds, prediction!.PredictedDurationSeconds, precision: 6);
            Assert.True(prediction.OverheadSeconds > 0);
            Assert.True(prediction.UsedPrefillScaling);
        }

        Assert.Equal(
            Enumerable.Range(1, 12),
            service.Current.Models.Select(m => m.QualityRank).Order().ToList());
        Assert.True(byName["jetelain/Muse-Glimmer-1.5:q4"].Benchmarks![0].Score > byName["jetelain/Inkling-2-Mini:q8"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Inkling-2-Mini:q8"].Benchmarks![0].Score > byName["jetelain/Muse-Glimmer-1.5:i3"].Benchmarks![0].Score);
        Assert.Equal(byName["jetelain/Muse-Glimmer-1.5:i3"].Benchmarks![0].Score, byName["jetelain/Inkling-2-Mini:q4"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Inkling-2-Mini:q4"].Benchmarks![0].Score > byName["jetelain/Qwen4-35B-A3B:q4"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Qwen4-35B-A3B:q4"].Benchmarks![0].Score > byName["jetelain/Qwen4-35B-A3B:q8"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Qwen4-35B-A3B:q8"].Benchmarks![0].Score > byName["jetelain/Qwen3.8-27B:latest"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Qwen3.8-27B:latest"].Benchmarks![0].Score > byName["jetelain/Qwen3.8-27B:iq3"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Qwen3.8-27B:iq3"].Benchmarks![0].Score > byName["jetelain/Qwen3.6-35B-A3B:code"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Qwen3.6-35B-A3B:code"].Benchmarks![0].Score > byName["jetelain/Qwen3.6-35B-A3B:q4"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Qwen3.6-35B-A3B:q4"].Benchmarks![0].Score > byName["jetelain/Flint:q4"].Benchmarks![0].Score);
        Assert.True(byName["jetelain/Flint:q4"].Benchmarks![0].Score > byName["jetelain/Flint:q8"].Benchmarks![0].Score);
    }

    [Fact]
    public void ParseAndValidate_ValidBenchmarks_PreservesAllFieldsAndRoundTrips()
    {
        var json = """
        {
          "schemaVersion": 1,
          "models": [
            {
              "name": "jetelain/Flint:q4",
              "roles": ["AgenticChat"],
              "architecture": "MoE",
              "totalParams": 39800000000,
              "activeParams": 2500000000,
              "quantization": "UD-Q4_K_XL",
              "bitsPerWeight": 4,
              "layers": 49,
              "kvHeads": 2,
              "headDim": 128,
              "nativeContext": 262144,
              "defaultContext": 131072,
              "modelClass": "MoE",
              "allowCpuOffload": true,
              "benchmarks": [
                {
                  "name": "NightCodeForge-v1",
                  "score": 0.78,
                  "inputTokens": 120000,
                  "cachedInputTokens": 850000,
                  "outputTokens": 45000,
                  "durationSeconds": 1800.5,
                  "outputTokensPerSecond": 53.6,
                  "hardware": "Evo-X2 96GB ROCm",
                  "inputTokensPerSecond": 143.6
                },
                {
                  "name": "Terminal-Bench-2.1",
                  "score": 0.549,
                  "inputTokens": 90000,
                  "cachedInputTokens": null,
                  "outputTokens": 30000,
                  "durationSeconds": 950.0,
                  "outputTokensPerSecond": 64.3
                }
              ]
            }
          ]
        }
        """;

        Assert.True(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out var catalog, out _, out var error));
        Assert.Null(error);
        var model = Assert.Single(catalog!.Models);
        Assert.NotNull(model.Benchmarks);
        Assert.Equal(2, model.Benchmarks!.Count);

        var first = model.Benchmarks[0];
        Assert.Equal("NightCodeForge-v1", first.Name);
        Assert.Equal(0.78, first.Score);
        Assert.Equal(120_000, first.InputTokens);
        Assert.Equal(850_000, first.CachedInputTokens);
        Assert.Equal(45_000, first.OutputTokens);
        Assert.Equal(1_800.5, first.DurationSeconds);
        Assert.Equal(53.6, first.OutputTokensPerSecond);
        Assert.Equal("Evo-X2 96GB ROCm", first.Hardware);
        Assert.Equal(143.6, first.InputTokensPerSecond);

        var second = model.Benchmarks[1];
        Assert.Equal("Terminal-Bench-2.1", second.Name);
        Assert.Null(second.CachedInputTokens);
        Assert.Null(second.Hardware);
        Assert.Null(second.InputTokensPerSecond);

        var roundTrippedJson = JsonSerializer.Serialize(model, OllamaRouterJsonSerializerContext.Default.CandidateModel);
        var roundTripped = JsonSerializer.Deserialize(roundTrippedJson, OllamaRouterJsonSerializerContext.Default.CandidateModel);
        Assert.NotNull(roundTripped);
        Assert.Equal(2, roundTripped!.Benchmarks!.Count);
        Assert.Equal(first, roundTripped.Benchmarks[0]);
        Assert.Equal(second, roundTripped.Benchmarks[1]);
    }

    [Theory]
    [InlineData("""{"name":"","score":0.5,"inputTokens":10,"cachedInputTokens":0,"outputTokens":10,"durationSeconds":10,"outputTokensPerSecond":20}""")]
    [InlineData("""{"name":"B1","score":-0.1,"inputTokens":10,"cachedInputTokens":0,"outputTokens":10,"durationSeconds":10,"outputTokensPerSecond":20}""")]
    [InlineData("""{"name":"B1","score":0.5,"inputTokens":-1,"cachedInputTokens":0,"outputTokens":10,"durationSeconds":10,"outputTokensPerSecond":20}""")]
    [InlineData("""{"name":"B1","score":0.5,"inputTokens":10,"cachedInputTokens":-5,"outputTokens":10,"durationSeconds":10,"outputTokensPerSecond":20}""")]
    [InlineData("""{"name":"B1","score":0.5,"inputTokens":10,"cachedInputTokens":0,"outputTokens":-1,"durationSeconds":10,"outputTokensPerSecond":20}""")]
    [InlineData("""{"name":"B1","score":0.5,"inputTokens":10,"cachedInputTokens":0,"outputTokens":10,"durationSeconds":0,"outputTokensPerSecond":20}""")]
    [InlineData("""{"name":"B1","score":0.5,"inputTokens":10,"cachedInputTokens":0,"outputTokens":10,"durationSeconds":10,"outputTokensPerSecond":0}""")]
    [InlineData("""{"name":"B1","score":0.5,"inputTokens":10,"cachedInputTokens":0,"outputTokens":10,"durationSeconds":10,"outputTokensPerSecond":20,"inputTokensPerSecond":0}""")]
    public void ParseAndValidate_InvalidBenchmarkEntry_ReturnsFalse(string benchmarkJson)
    {
        var json = $$"""
        {
          "schemaVersion": 1,
          "models": [
            {
              "name": "jetelain/Flint:q4",
              "roles": ["AgenticChat"],
              "architecture": "MoE",
              "totalParams": 39800000000,
              "activeParams": 2500000000,
              "quantization": "UD-Q4_K_XL",
              "bitsPerWeight": 4,
              "layers": 49,
              "kvHeads": 2,
              "headDim": 128,
              "nativeContext": 262144,
              "defaultContext": 131072,
              "benchmarks": [{{benchmarkJson}}]
            }
          ]
        }
        """;

        Assert.False(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out _, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void ParseAndValidate_DuplicateBenchmarkNameAndHardware_ReturnsFalse()
    {
        var json = """
        {
          "schemaVersion": 1,
          "models": [
            {
              "name": "jetelain/Flint:q4",
              "roles": ["AgenticChat"],
              "architecture": "MoE",
              "totalParams": 39800000000,
              "activeParams": 2500000000,
              "quantization": "UD-Q4_K_XL",
              "bitsPerWeight": 4,
              "layers": 49,
              "kvHeads": 2,
              "headDim": 128,
              "nativeContext": 262144,
              "defaultContext": 131072,
              "benchmarks": [
                {"name":"NCF","score":0.8,"inputTokens":100,"cachedInputTokens":50,"outputTokens":40,"durationSeconds":12,"outputTokensPerSecond":30,"hardware":"RTX 4080"},
                {"name":"ncf","score":0.82,"inputTokens":100,"cachedInputTokens":50,"outputTokens":40,"durationSeconds":11,"outputTokensPerSecond":32,"hardware":"rtx 4080"}
              ]
            }
          ]
        }
        """;

        Assert.False(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out _, out _, out var error));
        Assert.Contains("duplicate benchmark", error, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    //  Task #182: mmapOffloadableWeightsMB catalog metadata validation
    // ------------------------------------------------------------------

    /// <summary>
    /// Flint:q4-shaped entry with an explicit <c>estimatedWeightsMB: 35422</c> anchor; the
    /// trailing <c>mmapOffloadableWeightsMB</c> line is injected raw (null = the key is
    /// omitted entirely — the pre-#182 wire/file shape).
    /// </summary>
    private static string BuildMmapMetadataCatalogJson(string? mmapOffloadableLiteral)
    {
        var mmapLine = mmapOffloadableLiteral is null
            ? string.Empty
            : $",\n          \"mmapOffloadableWeightsMB\": {mmapOffloadableLiteral}";
        return $$"""
        {
          "schemaVersion": 1,
          "models": [
            {
              "name": "jetelain/Flint:q4",
              "roles": ["AgenticChat"],
              "architecture": "MoE",
              "totalParams": 39800000000,
              "activeParams": 2500000000,
              "quantization": "UD-Q4_K_XL",
              "bitsPerWeight": 4,
              "layers": 49,
              "kvHeads": 2,
              "headDim": 128,
              "nativeContext": 262144,
              "defaultContext": 131072,
              "modelClass": "MoE",
              "allowCpuOffload": true,
              "estimatedWeightsMB": 35422{{mmapLine}}
            }
          ]
        }
        """;
    }

    [Fact]
    public void ParseAndValidate_ValidMmapOffloadableWeights_LoadsAndRoundTrips()
    {
        var json = BuildMmapMetadataCatalogJson("10987");
        Assert.True(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out var catalog, out _, out var error));
        Assert.Null(error);
        var model = Assert.Single(catalog!.Models);
        Assert.Equal(10_987.0, model.MmapOffloadableWeightsMB);

        var roundTripped = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(model, OllamaRouterJsonSerializerContext.Default.CandidateModel),
            OllamaRouterJsonSerializerContext.Default.CandidateModel);
        Assert.NotNull(roundTripped);
        // Field-wise pins (whole-record equality compares the two Roles list instances by
        // reference — a pre-existing STJ/record-shape quirk, unrelated to #182).
        Assert.Equal(model.Name, roundTripped!.Name);
        Assert.Equal(10_987.0, roundTripped.MmapOffloadableWeightsMB);
    }

    [Theory]
    [InlineData("0")]      // non-positive
    [InlineData("-5")]     // negative
    [InlineData("1e999")]  // STJ parses to +∞ (no throw) → the non-finite branch
    [InlineData("35422")]  // EQUAL to estimatedWeightsMB → strictly-less bound rejects it
    [InlineData("40000")]  // greater than the effective weights
    public void ParseAndValidate_InvalidMmapOffloadableWeights_ReturnsFalse(string mmapLiteral)
    {
        var json = BuildMmapMetadataCatalogJson(mmapLiteral);
        Assert.False(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out _, out _, out var error));
        Assert.Contains("mmapOffloadableWeightsMB", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseAndValidate_EntryWithoutMmapKey_Loads_WithNullMmapMetadata()
    {
        // Backward compatibility: pre-#182 persisted/remote catalog files omit the key and
        // deserialize to null (not offloadable).
        var json = BuildMmapMetadataCatalogJson(mmapOffloadableLiteral: null);
        Assert.DoesNotContain("mmapOffloadableWeightsMB", json, StringComparison.Ordinal);
        Assert.True(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out var catalog, out _, out var error));
        Assert.Null(error);
        var model = Assert.Single(catalog!.Models);
        Assert.Null(model.MmapOffloadableWeightsMB);
    }

    [Fact]
    public async Task StartAsync_CancelledStartupToken_DoesNotStopBackgroundRefreshLoop()
    {
        var timeProvider = new ManualTimeProvider();
        var requestCount = 0;
        var secondFetchTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true);

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var count = Interlocked.Increment(ref requestCount);
            if (count >= 2)
            {
                secondFetchTcs.TrySetResult();
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
            });
        });

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions
            {
                Url = "https://nightcodeforge.dev/models.json",
                RefreshIntervalHours = 1
            }
        };
        using var service = CreateService(options, handler, timeProvider: timeProvider);

        using (var startupCts = new CancellationTokenSource())
        {
            await service.StartAsync(startupCts.Token);
            startupCts.Cancel();
        }

        // Wait for the periodic timer to be armed after the initial startup fetch completes.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((Volatile.Read(ref requestCount) < 1 || timeProvider.ActiveTimerCount == 0) &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(Volatile.Read(ref requestCount) >= 1);
        Assert.True(timeProvider.ActiveTimerCount >= 1);

        timeProvider.Advance(TimeSpan.FromHours(1));
        await secondFetchTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref requestCount) >= 2);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await service.StopAsync(stopCts.Token);
    }

    [Fact]
    public async Task RefreshAsync_RemoteFailureWhenRemoteActive_KeepsRemoteSnapshotWithoutDowngradingToLocalFile()
    {
        var staleLocalJson = BuildSampleCatalogJson(includeInkling: false, includeQwen4: false); // 1 model
        await File.WriteAllTextAsync(_defaultLocalPath, staleLocalJson, Encoding.UTF8);

        var remoteJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true); // 4 models
        var returnError = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            if (returnError)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
            });
        });

        using var service = CreateService(handler: handler);
        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.Equal(4, service.Current.Models.Count);

        // Overwrite local file with an older catalog to prove remote failure does NOT downgrade Remote -> LocalFile.
        await File.WriteAllTextAsync(_defaultLocalPath, staleLocalJson, Encoding.UTF8);
        returnError = true;

        Assert.False(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.Equal(4, service.Current.Models.Count);
    }

    [Fact]
    public async Task RefreshAsync_SwitchRemoteToAirGappedAndBack_ClearsStaleETagAndRestoresRemote()
    {
        var remoteJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true); // 4 models
        var localJson = BuildSampleCatalogJson(includeInkling: false, includeQwen4: false); // 1 model
        var sawIfNoneMatchOnLastRequest = false;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            sawIfNoneMatchOnLastRequest = req.Headers.IfNoneMatch.Count > 0;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            return Task.FromResult(response);
        });

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions { Url = "https://nightcodeforge.dev/models.json" }
        };
        using var service = CreateService(options, handler);

        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.Equal(4, service.Current.Models.Count);

        // Switch to air-gapped mode with a different local file.
        await File.WriteAllTextAsync(_defaultLocalPath, localJson, Encoding.UTF8);
        options.ModelCatalog.Url = "";
        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.LocalFile, service.GetSnapshot().Source);
        Assert.Single(service.Current.Models);

        // Re-enable remote URL: stale ETag must NOT be sent because LocalFile became active.
        options.ModelCatalog.Url = "https://nightcodeforge.dev/models.json";
        Assert.True(await service.RefreshAsync());
        Assert.False(sawIfNoneMatchOnLastRequest);
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.Equal(4, service.Current.Models.Count);
    }

    [Fact]
    public async Task RefreshAsync_SwitchRemoteToAirGappedWithoutLocalFile_FallsBackToEmbedded()
    {
        var remoteJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true); // 4 models
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
        }));

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions { Url = "https://nightcodeforge.dev/models.json" }
        };
        using var service = CreateService(options, handler);

        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.True(File.Exists(_defaultLocalPath));

        File.Delete(_defaultLocalPath);
        options.ModelCatalog.Url = null;

        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
        Assert.Equal(12, service.Current.Models.Count);
    }

    [Fact]
    public async Task RefreshAsync_AirGappedUnchangedLocalFile_ReturnsFalse_AndReloadsWhenContentChanges()
    {
        var jsonV1 = BuildSampleCatalogJson(includeInkling: false, includeQwen4: false); // 1 model
        var jsonV2 = BuildSampleCatalogJson(includeInkling: true, includeQwen4: true); // 4 models
        await File.WriteAllTextAsync(_defaultLocalPath, jsonV1, Encoding.UTF8);

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions { Url = "" }
        };
        using var service = CreateService(options);

        Assert.Equal(CandidateCatalogSource.LocalFile, service.GetSnapshot().Source);
        Assert.Single(service.Current.Models);

        // Unchanged local file returns false without redundant reload.
        Assert.False(await service.RefreshAsync());
        Assert.Single(service.Current.Models);

        // Updated content on disk reloads cleanly.
        await File.WriteAllTextAsync(_defaultLocalPath, jsonV2, Encoding.UTF8);
        Assert.True(await service.RefreshAsync());
        Assert.Equal(4, service.Current.Models.Count);
        Assert.False(await service.RefreshAsync());
    }

    [Fact]
    public async Task RefreshAsync_HugeRefreshIntervalHours_ClampsAndDoesNotSpin()
    {
        var timeProvider = new ManualTimeProvider();
        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions
            {
                Url = "",
                RefreshIntervalHours = 10_000
            }
        };
        options.Normalize();
        Assert.Equal(ModelCatalogOptions.MaxRefreshIntervalHours, options.ModelCatalog.RefreshIntervalHours);

        using var service = CreateService(options, timeProvider: timeProvider);
        await service.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (timeProvider.ActiveTimerCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1, timeProvider.ActiveTimerCount);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await service.StopAsync(stopCts.Token);
    }

    [Fact]
    public async Task RefreshAsync_LiveHttpTimeoutSeconds_TimesOutSlowRemoteAndFallsBack()
    {
        var timeProvider = new ManualTimeProvider();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions
            {
                Url = "https://nightcodeforge.dev/models.json",
                HttpTimeoutSeconds = 3
            }
        };
        using var service = CreateService(options, handler, timeProvider: timeProvider);

        var refreshTask = service.RefreshAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(refreshTask.IsCompleted);

        // Advancing our ManualTimeProvider triggers the live HttpTimeoutSeconds CTS immediately.
        timeProvider.Advance(TimeSpan.FromSeconds(3));
        var updated = await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(updated);
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
    }

    [Fact]
    public async Task RefreshAsync_BomPrefixedRemotePayload_ParsesSuccessfully_AndPersistsWithoutBom()
    {
        var rawJson = BuildSampleCatalogJson(includeInkling: true, includeQwen4: false);
        var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(rawJson)).ToArray();
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bomBytes)
        }));

        using var service = CreateService(handler: handler);
        Assert.True(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Remote, service.GetSnapshot().Source);
        Assert.Equal(3, service.Current.Models.Count);

        var savedBytes = await File.ReadAllBytesAsync(_defaultLocalPath);
        Assert.False(savedBytes.Length >= 3 && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF);
    }

    [Fact]
    public async Task StartupAndRefresh_InvalidLocalFilePath_DoesNotThrowAndFallsBack()
    {
        var invalidPath = Path.Combine(_tempDir, "bad\0path", "models.json");
        var options = new OllamaRouterOptions
        {
            ModelCatalog = new ModelCatalogOptions
            {
                Url = "",
                LocalFilePath = invalidPath
            }
        };

        using var service = CreateService(options);
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
        Assert.Equal(12, service.Current.Models.Count);
        Assert.False(await service.RefreshAsync());
        Assert.Equal(CandidateCatalogSource.Embedded, service.GetSnapshot().Source);
    }

    [Fact]
    public async Task Dispose_WhileRefreshInFlight_DoesNotThrowObjectDisposedException()
    {
        var enteredHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteJson = BuildSampleCatalogJson(includeInkling: false, includeQwen4: false);

        var handler = new StubHttpMessageHandler(async (_, _) =>
        {
            enteredHandler.TrySetResult();
            await releaseHandler.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
            };
        });

        var service = CreateService(handler: handler);
        var refreshTask = service.RefreshAsync();
        await enteredHandler.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.Dispose();
        releaseHandler.TrySetResult();

        var result = await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result);
        Assert.False(await service.RefreshAsync());
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"models":[{"name":"jetelain/Flint:q4","roles":[999],"architecture":"MoE","totalParams":39800000000,"quantization":"Q4","bitsPerWeight":4,"layers":49,"kvHeads":2,"headDim":128,"nativeContext":262144,"defaultContext":131072}]}""")]
    [InlineData("""{"schemaVersion":1,"models":[{"name":"jetelain/Flint:q4","roles":["AgenticChat"],"architecture":"MoE","totalParams":39800000000,"quantization":"Q4","bitsPerWeight":4,"layers":49,"kvHeads":2,"headDim":128,"nativeContext":262144,"defaultContext":131072,"modelClass":99}]}""")]
    [InlineData("""{"schemaVersion":1,"models":[{"name":"jetelain/Flint:q4","roles":["AgenticChat"],"architecture":"MoE","totalParams":39800000000,"quantization":"","bitsPerWeight":4,"layers":49,"kvHeads":2,"headDim":128,"nativeContext":262144,"defaultContext":131072}]}""")]
    [InlineData("""{"schemaVersion":1,"models":[{"name":"jetelain/Flint:q4","roles":["AgenticChat"],"architecture":"MoE","totalParams":39800000000,"quantization":"Q4","bitsPerWeight":4,"layers":49,"kvHeads":2,"headDim":128,"nativeContext":262144,"defaultContext":131072},{"name":" jetelain/Flint:q4 ","roles":["AgenticChat"],"architecture":"MoE","totalParams":39800000000,"quantization":"Q4","bitsPerWeight":4,"layers":49,"kvHeads":2,"headDim":128,"nativeContext":262144,"defaultContext":131072}]}""")]
    public void ParseAndValidate_InvalidEnumOrMissingQuantizationOrWhitespaceDuplicateName_ReturnsFalse(string json)
    {
        Assert.False(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out _, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void ParseAndValidate_NegativeQualityRank_ReturnsFalse()
    {
        const string json = """{"schemaVersion":1,"models":[{"name":"jetelain/Flint:q4","roles":["AgenticChat"],"architecture":"MoE","totalParams":39800000000,"quantization":"Q4","bitsPerWeight":4,"layers":49,"kvHeads":2,"headDim":128,"nativeContext":262144,"defaultContext":131072,"qualityRank":-1}]}""";
        Assert.False(CandidateModelCatalogOptions.TryParseAndValidateDocument(json, out _, out _, out var error));
        Assert.Contains("qualityRank", error, StringComparison.OrdinalIgnoreCase);
    }
}
