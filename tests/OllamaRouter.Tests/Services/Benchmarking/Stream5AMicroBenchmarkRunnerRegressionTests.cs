using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Tests.TestHelpers;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace OllamaRouter.Tests.Services.Benchmarking;

public sealed class Stream5AMicroBenchmarkRunnerRegressionTests : IDisposable
{
    private readonly string _stateDir;
    private readonly string _benchmarksPath;
    private readonly string _speedPath;

    public Stream5AMicroBenchmarkRunnerRegressionTests()
    {
        _stateDir = Directory.CreateTempSubdirectory("stream5a-bench-").FullName;
        _benchmarksPath = Path.Combine(_stateDir, "benchmarks.json");
        _speedPath = Path.Combine(_stateDir, "targets-speed.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_stateDir))
            {
                Directory.Delete(_stateDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private MicroBenchmarkRunner CreateRunner()
    {
        var routerOptions = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "bench-node", Url = "http://bench-node:11434", Enabled = true }]
        });

        var hardware = new Mock<IFleetHardwareService>();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(CancellationToken.None);

        return new MicroBenchmarkRunner(
            MsOptions.Create(new CandidateModelCatalogOptions()),
            hardware.Object,
            new HeuristicTokenEstimator(),
            routerOptions,
            new Mock<IOllamaModelCatalogClient>().Object,
            new HttpClient(),
            lifetime.Object,
            NullLogger<MicroBenchmarkRunner>.Instance,
            _benchmarksPath,
            _speedPath);
    }

    // B7: Sanity/regression check for PersistStateSafe — verifies writing and overwriting a
    // valid path produces valid JSON and leaves no leftover *.tmp files.
    // Note: mid-write failure of File.WriteAllText cannot be deterministically reproduced
    // without fault injection; the temp-file + atomic replace requirement is best verified
    // by code review.
    [Fact]
    public void Stream5A_B7_PersistStateSafe_WritesValidJsonAndLeavesNoTempFiles()
    {
        var runner = CreateRunner();
        var setState = typeof(MicroBenchmarkRunner).GetMethod(
            "SetTargetState",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var persist = typeof(MicroBenchmarkRunner).GetMethod(
            "PersistStateSafe",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(setState);
        Assert.NotNull(persist);

        var now = DateTimeOffset.UtcNow;
        var initial = new BenchmarkTargetState("bench-node", BenchmarkRunStatus.Running, now, null, now, "assumed", []);
        setState.Invoke(runner, ["bench-node", initial]);
        persist.Invoke(runner, null);

        Assert.True(File.Exists(_benchmarksPath));
        Assert.Empty(Directory.GetFiles(_stateDir, "*.tmp"));
        var firstJson = JsonNode.Parse(File.ReadAllText(_benchmarksPath))!.AsObject();
        Assert.Equal("Running", firstJson["bench-node"]!["status"]!.GetValue<string>());

        var finished = new BenchmarkTargetState("bench-node", BenchmarkRunStatus.Succeeded, now, now, now, "profile", []);
        setState.Invoke(runner, ["bench-node", finished]);
        persist.Invoke(runner, null);

        Assert.Empty(Directory.GetFiles(_stateDir, "*.tmp"));
        var secondJson = JsonNode.Parse(File.ReadAllText(_benchmarksPath))!.AsObject();
        Assert.Equal("Succeeded", secondJson["bench-node"]!["status"]!.GetValue<string>());
    }
}
