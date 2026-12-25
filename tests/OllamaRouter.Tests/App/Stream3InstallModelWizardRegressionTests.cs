using Moq;
using OllamaRouter.App.ViewModels.InstallModelWizard;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Cartography;
using OllamaRouter.Endpoints.RouterApi.Config;
using OllamaRouter.Endpoints.RouterApi.Fleet;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Services.Hardware;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 3 (I1, I3, I4, I5, I6, I7) — deterministic regression tests reproducing
/// Install Model Wizard bugs.
/// </summary>
public sealed class Stream3InstallModelWizardRegressionTests
{
    private static RouterTargetItem Target(string name, string liveness = "Online", string location = "remote") =>
        new(
            name,
            $"http://{name}:11435",
            true,
            liveness,
            null,
            location,
            new RouterTargetHardware("NVIDIA", ["RTX 4090"], 24564, 1, null, false, null, null, 1.0, "RTX 4090"),
            new RouterTargetExecution(0, null, "none"));

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int maxBeats = 200_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var beats = 0;
        while (true)
        {
            if (condition())
            {
                return;
            }

            if (beats >= maxBeats && sw.Elapsed >= TimeSpan.FromSeconds(5))
            {
                break;
            }

            beats++;
            await Task.Yield();
        }

        Assert.True(condition(), $"Condition not met: {what}");
    }

    // ------------------------------------------------------------------
    //  I1 — InstallModelStepViewModel.RefreshAssistAsync drops keystrokes
    //       and overwrites ModelReference with stale response
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_I1_InstallModelStep_TypingDuringAssist_RefetchesLatestAndDoesNotOverwriteWithStale()
    {
        var firstDetailStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstDetail = new TaskCompletionSource<RouterModelDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestedModels = new List<string>();
        var sync = new object();

        var mock = new Mock<IOllamaRouterApiClient>();
        mock.Setup(c => c.GetModelDetailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string model, CancellationToken _) =>
            {
                lock (sync)
                {
                    requestedModels.Add(model);
                }

                if (model == "q")
                {
                    firstDetailStarted.TrySetResult();
                    return releaseFirstDetail.Task;
                }

                return Task.FromResult(new RouterModelDetailResponse(model, "Dense", 8_000_000_000L, 8192, 32768, []));
            });
        mock.Setup(c => c.GetCartographyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterCartographyResponse(
                [],
                [new CartographyModelRow("q:7b-q4_K_M", "q", 4_000_000_000L, 8192, 32768, false, [], null, "7b-q4_K_M")],
                []));

        var step = new InstallModelStepViewModel(() => mock.Object)
        {
            Assisted = true,
            ModelReference = "q",
        };

        await firstDetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // User types more characters while "q" lookup is still in flight.
        step.ModelReference = "qwen3";

        // Release stale response for "q".
        releaseFirstDetail.TrySetResult(new RouterModelDetailResponse("q", "Dense", 4_000_000_000L, 8192, 16384, []));

        await WaitUntilAsync(() => step.FleetMessage is not null, "assist fetch to finish");
        await step.DisposeAsync();

        Assert.Equal("qwen3", step.ModelReference);
        lock (sync)
        {
            Assert.Contains("qwen3", requestedModels);
        }
    }

    [Fact]
    public async Task Stream3_I1_InstallModelStep_SwitchingToManualMidFlight_DoesNotOverwriteModelReference()
    {
        var firstDetailStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstDetail = new TaskCompletionSource<RouterModelDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var mock = new Mock<IOllamaRouterApiClient>();
        mock.Setup(c => c.GetModelDetailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                firstDetailStarted.TrySetResult();
                return releaseFirstDetail.Task;
            });
        mock.Setup(c => c.GetCartographyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterCartographyResponse(
                [],
                [new CartographyModelRow("q:7b-q4_K_M", "q", 4_000_000_000L, 8192, 32768, false, [], null, "7b-q4_K_M")],
                []));

        var step = new InstallModelStepViewModel(() => mock.Object)
        {
            Assisted = true,
            ModelReference = "q",
        };

        await firstDetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch back to Manual before the in-flight response lands.
        step.Assisted = false;
        releaseFirstDetail.TrySetResult(new RouterModelDetailResponse("q", "Dense", 4_000_000_000L, 8192, 16384, []));
        await Task.Yield();
        await Task.Yield();
        await WaitUntilAsync(() => true, "noop");

        // Wait briefly via a second deterministic completion check on the task itself if exposed.
        for (var i = 0; i < 1000; i++)
        {
            await Task.Yield();
        }

        Assert.Equal("q", step.ModelReference);
        Assert.Null(step.FleetMessage);
        await step.DisposeAsync();
    }

    // ------------------------------------------------------------------
    //  I3 & I5 — InstallRunRowVm benchmark progress & SetRunning reset
    // ------------------------------------------------------------------

    [Fact]
    public void Stream3_I3_InstallRunRowVm_IndeterminateBenchmarkProgress_HasConsistentVisibilityFlags()
    {
        var row = new InstallRunRowVm("Alpha", "llama3.2:8b", "llama3.2:8b-8k", 8192, false, "Online");

        // 1. Idle (no note, -1 sentinel, no summary): hidden.
        Assert.False(row.ShowBenchmarkProgressBar);
        Assert.False(row.HasBenchmarkProgress);
        Assert.False(row.BenchmarkProgressIndeterminate);

        // 2. Indeterminate with live note: visible and indeterminate.
        row.BenchmarkNote = "Queued benchmark…";
        row.BenchmarkProgressValue = -1;
        Assert.True(row.BenchmarkProgressIndeterminate);
        Assert.True(row.HasBenchmarkProgress);
        Assert.True(row.ShowBenchmarkProgressBar);

        // 3. Determinate progress: visible and determinate.
        row.BenchmarkProgressValue = 42;
        Assert.False(row.BenchmarkProgressIndeterminate);
        Assert.True(row.HasBenchmarkProgress);
        Assert.True(row.ShowBenchmarkProgressBar);

        // 4. Terminal summary: hidden.
        row.BenchmarkNote = null;
        row.BenchmarkProgressValue = -1;
        row.BenchmarkSummaryText = "max viable ctx 8192 @ 25.0 t/s";
        Assert.False(row.ShowBenchmarkProgressBar);
        Assert.False(row.HasBenchmarkProgress);
        Assert.False(row.BenchmarkProgressIndeterminate);
    }

    [Fact]
    public void Stream3_I5_InstallRunRowVm_SetRunning_ResetsBenchmarkState()
    {
        var row = new InstallRunRowVm("Alpha", "llama3.2:8b", "llama3.2:8b-8k", 8192, false, "Online")
        {
            BenchmarkNote = "old note",
            BenchmarkProgressValue = 42,
            BenchmarkSummaryText = "old summary",
        };

        row.SetRunning();

        Assert.Null(row.BenchmarkNote);
        Assert.Equal(-1, row.BenchmarkProgressValue);
        Assert.Null(row.BenchmarkSummaryText);
    }

    // ------------------------------------------------------------------
    //  I4 — Back from Step 3 to Step 2 for the same model preserves edits
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_I4_InstallModelWizard_BackFromReviewToTargets_SameModel_PreservesUserEdits()
    {
        var fake = new FakeRouterApiClient
        {
            FleetResponse = new RouterFleetResponse([Target("Alpha"), Target("Beta")]),
        };
        var vm = new InstallModelWizardViewModel(() => fake);

        vm.ModelStep.ModelReference = "llama3.2:8b";
        vm.NextCommand.Execute(null);
        await WaitUntilAsync(() => !vm.TargetsStep.IsFetching && vm.TargetsStep.Rows.Count == 2, "initial targets load");

        var alpha = vm.TargetsStep.Rows[0];
        alpha.Selected = true;
        alpha.QuantTag = "q8_0";
        alpha.Context = "16384";
        alpha.UseMmap = true;
        vm.TargetsStep.RefreshGate();
        Assert.True(vm.TargetsStep.IsValid);

        // Advance to Step 3 (Review) then go Back to Step 2 (Targets) for the same model.
        vm.NextCommand.Execute(null);
        await WaitUntilAsync(() => vm.SelectedStep == 2 && vm.ReviewStep.Rows.Count == 1, "review step loaded");

        vm.BackCommand.Execute(null);
        await WaitUntilAsync(() => vm.SelectedStep == 1 && !vm.TargetsStep.IsFetching && vm.TargetsStep.Rows.Count == 2, "targets step reloaded");

        var alphaAfterBack = vm.TargetsStep.Rows[0];
        Assert.True(alphaAfterBack.Selected);
        Assert.Equal("q8_0", alphaAfterBack.QuantTag);
        Assert.Equal("16384", alphaAfterBack.Context);
        Assert.True(alphaAfterBack.UseMmap);

        await vm.DisposeAsync();
    }

    // ------------------------------------------------------------------
    //  I6 — Tagless reference must not falsely match another tag as present
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_I6_InstallTargetsStep_TaglessReference_DoesNotMarkDifferentTagAsPresent()
    {
        var fake = new FakeRouterApiClient
        {
            FleetResponse = new RouterFleetResponse([Target("Alpha")]),
            CartographyResponse = new RouterCartographyResponse(
                [],
                [
                    new CartographyModelRow(
                        "llama3.2:1b",
                        "llama",
                        1_300_000_000L,
                        8192,
                        8192,
                        false,
                        [new CartographyDeploymentRow("Alpha", true, true, 8192, false, 0, null, null, "q4_K_M")],
                        null,
                        "1b"),
                ],
                []),
        };

        var step = new InstallTargetsStepViewModel(() => fake, () => "llama3.2", () => false);
        await step.OnStepEnteredAsync();
        await WaitUntilAsync(() => !step.IsFetching && step.Rows.Count == 1, "target row loaded");

        Assert.False(step.Rows[0].Present,
            "Tagless 'llama3.2' (effective 'llama3.2:latest') was falsely marked present because fleet has 'llama3.2:1b'.");
        await step.DisposeAsync();
    }

    // ------------------------------------------------------------------
    //  I7 — InstallTargetsStepViewModel.DisposeAsync invalidates in-flight probes
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_I7_InstallTargetsStep_DisposeAsync_InvalidatesInFlightProbe()
    {
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<NodeHardwareProfile?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var config = new RouterConfigResponse(
            [new RouterTargetConfigDto("Alpha", "http://Alpha:11435", true, null, 1, "ollama", SshUser: "ubuntu")],
            new RouterCloudConfigDto(false, null, "Local", false),
            new RouterDynamicContextConfigDto(true, true, 10, 300),
            new RouterRecordingConfigDto(false, null),
            new RouterResilienceConfigDto(3, 4000),
            new RouterPricingConfigDto(null, null, null, "$", null, null, null),
            new ApiSecurityConfigDto(false, 24));

        var mock = new Mock<IOllamaRouterApiClient>();
        mock.Setup(c => c.GetFleetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterFleetResponse([Target("Alpha", location: "remote")]));
        mock.Setup(c => c.GetCartographyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterCartographyResponse([], [], []));
        mock.Setup(c => c.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        mock.Setup(c => c.GetFleetHardwareAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterFleetHardwareResponse([
                new FleetHardwareNode("Alpha", "none", null, true),
            ]));
        mock.Setup(c => c.GetBenchmarkResultsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterBenchmarkResultsResponse([]));
        mock.Setup(c => c.GetModelDetailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterModelDetailResponse("llama3.2:8b", "Dense", 4_000_000_000L, 8192, 8192, []));
        mock.Setup(c => c.ProbeTargetHardwareAsync("Alpha", It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken _) =>
            {
                probeStarted.TrySetResult();
                try
                {
                    return (await releaseProbe.Task)!;
                }
                finally
                {
                    probeFinished.TrySetResult();
                }
            });

        var step = new InstallTargetsStepViewModel(() => mock.Object, () => "llama3.2:8b", () => false);
        await step.OnStepEnteredAsync();
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var row = Assert.Single(step.Rows);
        Assert.True(row.ProbingHardware);

        await step.DisposeAsync();

        releaseProbe.TrySetResult(new NodeHardwareProfile(
            "Alpha",
            "linux",
            "x64",
            false,
            65536,
            SystemRamType.Ddr5,
            [new GpuDeviceProfile("NVIDIA", "RTX 5090", 32768, "GDDR7", 512, 1200)],
            32768,
            1200));
        await probeFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 1000; i++)
        {
            await Task.Yield();
        }

        Assert.DoesNotContain("RTX 5090", row.HardwareText);
        Assert.True(row.ProbingHardware,
            "DisposeAsync did not bump _fetchGeneration, so the in-flight probe mutated the row after disposal.");
    }
}
