using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OllamaRouter.Configuration;
using OllamaRouter.Endpoints;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Targets;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Recommendations;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace OllamaRouter.Tests.Endpoints;

public sealed class Stream2EndpointsRegressionTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private sealed class StubRunner(IReadOnlyList<BenchmarkTargetResult> results) : IMicroBenchmarkRunner
    {
        public bool TryStartRun(
            RoutingTarget? target,
            IEnumerable<UsageRole>? roles,
            string? model,
            IReadOnlyDictionary<string, IReadOnlyList<string>>? excludedModels = null) => true;

        public Task<BenchmarkTargetResult?> GetStatusAsync(RoutingTarget target) =>
            Task.FromResult<BenchmarkTargetResult?>(null);

        public IReadOnlyList<BenchmarkTargetResult> GetAllResults() => results;
        public IReadOnlyList<string> GetEffectiveTargetNames() => ["Desktop"];
        public RouterBenchmarkCandidatesResponse GetBenchmarkCandidates() => new([]);
        public void ClearResults(bool keepRunning = false) { }
    }

    private sealed class StubHardware(NodeHardwareProfile profile) : IFleetHardwareService
    {
        public NodeHardwareProfile? GetProfile(string targetName) => profile;
        public int? GetEffectiveMaxVramMB(OllamaTargetOptions target) => null;
        public Task<IReadOnlyList<FleetHardwareNode>> GetFleetHardwareAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FleetHardwareNode>>([]);
        public Task<bool> UpsertProfileAsync(string targetName, NodeHardwareProfile profile, CancellationToken ct = default) =>
            Task.FromResult(false);
        public Task<bool> StoreProbeProfileAsync(
            string targetName, NodeHardwareProfile profile, string source, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    // ---- B2: PersistAtomically crashes on relative RecommendationStore.FilePath ----

    [Fact]
    public async Task B2_PostRecommendationsGenerate_WithRelativeRecommendationStorePath_SucceedsAndPersists()
    {
        // Use a unique relative path under the current working directory (no CWD mutation,
        // safe under parallel test execution).
        var relativeRoot = $"stream2-b2-{Guid.NewGuid():N}";
        var absoluteRoot = Path.GetFullPath(relativeRoot);
        _tempDirs.Add(absoluteRoot);

        var relativeFilePath = Path.Combine(relativeRoot, "state", "recommended.json");
        var absoluteFilePath = Path.GetFullPath(relativeFilePath);

        var profile = new NodeHardwareProfile(
            "Desktop", "linux", "x64", false, 32_768, SystemRamType.Ddr5,
            [new GpuDeviceProfile("Nvidia", "GeForce", 24_576, "GDDR6", 256, 448)],
            24_576, 448.0);

        var results = new List<BenchmarkTargetResult>
        {
            new(
                "Desktop",
                BenchmarkRunStatus.Succeeded,
                DateTimeOffset.UtcNow.AddMinutes(-2),
                DateTimeOffset.UtcNow,
                [
                    new BenchmarkContextResult(
                        "jetelain/Flint:q4", UsageRole.BasicModel, 131_072,
                        64, (long)(64e9 / 60.0), 60.0, 4_000, Viable: true, Reason: null)
                ])
        };

        var flintQ4 = CandidateModelCatalogOptions.DefaultModels.Single(m => m.Name == "jetelain/Flint:q4");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(opt =>
            opt.SerializerOptions.TypeInfoResolverChain.Insert(0, OllamaRouterJsonSerializerContext.Default));
        builder.Services.AddSingleton<IOptionsMonitor<OllamaRouterOptions>>(
            new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
            {
                Targets = [new OllamaTargetOptions { Name = "Desktop", Url = "http://127.0.0.1:11435" }]
            }));
        builder.Services.AddSingleton<IMicroBenchmarkRunner>(new StubRunner(results));
        builder.Services.AddSingleton<IFleetHardwareService>(new StubHardware(profile));
        builder.Services.AddSingleton<IRecommendationEngine, RecommendationEngine>();
        builder.Services.AddSingleton<IOptions<CandidateModelCatalogOptions>>(
            MsOptions.Create(new CandidateModelCatalogOptions { Models = [flintQ4] }));
        builder.Services.AddSingleton<IRecommendationStore>(new RecommendationStore(relativeFilePath));

        var app = builder.Build();
        app.MapOllamaRouterApiEndpoints();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var response = await client.PostAsync("/api/router/recommendations/generate", null);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(File.Exists(absoluteFilePath));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // ---- C5: AddTargetHandler mutates live options.CurrentValue.Targets before probe completes ----

    [Fact]
    public async Task C5_AddTargetHandler_DoesNotMutateLiveOptionsTargets_BeforeProbeCompletesOrOnFailure()
    {
        var initialTarget = new OllamaTargetOptions
        {
            Name = "Existing",
            Url = "http://127.0.0.1:11435",
            Enabled = true
        };
        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets = [initialTarget]
        });

        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.EnsureKnownAsync(It.IsAny<RoutingTarget>(), It.IsAny<CancellationToken>()))
            .Returns(async (RoutingTarget _, CancellationToken ct) =>
            {
                probeStarted.TrySetResult();
                await releaseProbe.Task.WaitAsync(ct);
                return TargetLivenessState.Offline;
            });
        liveness.Setup(l => l.GetEntries())
            .Returns(new Dictionary<RoutingTarget, TargetLivenessEntry>());

        var persistence = new Mock<IRouterConfigPersistence>();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(opt =>
            opt.SerializerOptions.TypeInfoResolverChain.Insert(0, OllamaRouterJsonSerializerContext.Default));
        builder.Services.AddSingleton<IOptionsMonitor<OllamaRouterOptions>>(monitor);
        builder.Services.AddSingleton(liveness.Object);
        builder.Services.AddSingleton(persistence.Object);

        var app = builder.Build();
        app.MapRouterTargetsEndpoints();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            var payload = new JsonObject
            {
                ["name"] = "Unverified",
                ["url"] = "http://unverified:11434",
                ["testConnectionFirst"] = true
            };
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            var postTask = client.PostAsync("/api/router/targets", content);

            // Wait until the handler is blocked inside the liveness probe.
            await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var liveNamesDuringProbe = monitor.CurrentValue.Targets.Select(t => t.Name).ToList();
            Assert.DoesNotContain("Unverified", liveNamesDuringProbe, StringComparer.OrdinalIgnoreCase);

            releaseProbe.TrySetResult();
            using var response = await postTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(["Existing"], monitor.CurrentValue.Targets.Select(t => t.Name).ToList());
            persistence.Verify(
                p => p.PersistTargetsAsync(It.IsAny<IReadOnlyList<OllamaTargetOptions>>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
        finally
        {
            releaseProbe.TrySetResult();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
