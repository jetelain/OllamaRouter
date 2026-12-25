using System.Net;
using System.Net.Sockets;
using Moq;
using OllamaRouter.App;
using OllamaRouter.App.Connection;
using OllamaRouter.App.ViewModels.Wizard;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Config;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Endpoints.RouterApi.Recommendations;
using OllamaRouter.Endpoints.RouterApi.Targets;
using OllamaRouter.Options;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Recommendations;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 3 (W3–W11) — deterministic regression tests reproducing Setup Wizard bugs.
/// </summary>
public sealed class Stream3SetupWizardRegressionTests
{
    private static Task GatedDelay(TimeSpan _, CancellationToken ct) =>
        Task.Delay(Timeout.InfiniteTimeSpan, ct);

    private sealed class RecordingSyncContext : SynchronizationContext
    {
        public int PostCount;

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref PostCount);
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    private static IAppConnectionService FakeConnection(
        FakeRouterApiClient? client = null,
        FakeDaemonLauncher? launcher = null)
    {
        var mock = new Mock<IAppConnectionService>();
        if (client is not null)
        {
            mock.SetupGet(c => c.GetClient).Returns(() => client);
            mock.SetupGet(c => c.Client).Returns(() => client);
        }

        mock.SetupGet(c => c.DaemonLauncher).Returns(launcher);
        return mock.Object;
    }

    private static RouterConfigResponse CloudConfig(string? defaultModel, bool enabled = true) =>
        new(
            [],
            new RouterCloudConfigDto(enabled, defaultModel, "Local", false),
            new RouterDynamicContextConfigDto(true, true, 10, 300),
            new RouterRecordingConfigDto(false, null),
            new RouterResilienceConfigDto(3, 4000),
            new RouterPricingConfigDto(null, null, null, "$", null, null, null),
            new ApiSecurityConfigDto(false, 24));

    private static FleetRecommendations SingleRoleMatrix(string model = "qwen3:8b", string target = "Local") =>
        new(
            DateTimeOffset.UtcNow,
            new Dictionary<string, RoleRecommendation>
            {
                ["basic"] = new RoleRecommendation(
                    "basic",
                    model,
                    16384,
                    "Basic role",
                    [new NodeRoleProfile(target, 16384, 16384, 30.0, 24564, Alias: $"{model}-16k")],
                    Alias: $"{model}-16k"),
            },
            new Dictionary<string, ModelNodeProfile>
            {
                [model] = new ModelNodeProfile(
                    model,
                    "qwen3",
                    32768,
                    "Q4_K_M",
                    [new NodeRoleProfile(target, 16384, 16384, 30.0, 24564, Alias: $"{model}-16k")]),
            });

    // ------------------------------------------------------------------
    //  W3 — SetupWizardViewModel.GoToAsync resumes off UI thread
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_W3_GoToAsync_AfterIncompleteInitialStepEntry_ResumesOnCapturedSyncContext()
    {
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            BinaryProbe = _ =>
            {
                probeStarted.TrySetResult();
                releaseProbe.Task.GetAwaiter().GetResult();
                return new OllamaDetection(true, "/fake/ollama", true);
            },
            ProcessNames = _ => [],
            PortProbe = _ => false,
            Delay = _ => Task.CompletedTask,
            OllamaHostReader = () => null,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
            LaunchctlGetenv = _ => null,
        };

        var fake = new FakeRouterApiClient();
        var connection = FakeConnection(fake);
        var env = new WizardEnvironmentStepViewModel(configurator, connection);
        WizardTargetsStepViewModel targets = null!;
        targets = new WizardTargetsStepViewModel(() => fake, ct => targets.RefreshAsync(ct), GatedDelay);
        var cloud = new WizardCloudStepViewModel(() => fake);
        WizardBenchmarkStepViewModel bench = null!;
        bench = new WizardBenchmarkStepViewModel(() => fake, ct => bench.RefreshAsync(ct), GatedDelay);
        var rec = new WizardRecommendationsStepViewModel(() => fake);
        var root = new SetupWizardViewModel(connection, env, targets, cloud, bench, rec, _ => { }, () => { });

        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var uiContext = new RecordingSyncContext();
        var previousContext = SynchronizationContext.Current;
        var isTransitioningSyncContextMatches = false;
        var observedTransition = false;
        root.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SetupWizardViewModel.IsTransitioning) && root.IsTransitioning)
            {
                observedTransition = true;
                isTransitioningSyncContextMatches = ReferenceEquals(SynchronizationContext.Current, uiContext);
            }
        };

        Task goToTask;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        try
        {
            goToTask = root.GoToAsync(1);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        Assert.False(root.InitialStepEntry.IsCompleted);
        releaseProbe.TrySetResult();
        await goToTask.WaitAsync(TimeSpan.FromSeconds(5));
        await root.DisposeAsync();

        Assert.True(observedTransition);
        Assert.True(isTransitioningSyncContextMatches,
            "GoToAsync resumed off the captured SynchronizationContext after InitialStepEntry.ConfigureAwait(false).");
        Assert.True(Volatile.Read(ref uiContext.PostCount) > 0,
            "GoToAsync did not post its continuation back to the UI SynchronizationContext.");
    }

    // ------------------------------------------------------------------
    //  W4 — WizardCloudStepViewModel.RevertSelection case + UI thread
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_W4_CloudStep_RevertSelection_UsesCaseInsensitiveCloudModelsItem()
    {
        var fake = new FakeRouterApiClient
        {
            ConfigResponse = CloudConfig("gemma3:cloud"),
            CloudModelsResponse = new RouterCloudModelsResponse(["Gemma3:cloud", "other:cloud"], "live"),
        };
        var vm = new WizardCloudStepViewModel(() => fake);
        await vm.RefreshAsync();
        Assert.Equal("Gemma3:cloud", vm.SelectedCloudModel);

        fake.NextCallException = new OllamaRouterApiException(HttpStatusCode.InternalServerError, "boom");
        await vm.SelectCloudModelCommand.ExecuteAsync("other:cloud");

        Assert.Equal("Gemma3:cloud", vm.SelectedCloudModel);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Stream3_W4_CloudStep_RevertSelection_RunsOnCapturedSyncContext()
    {
        var updateTcs = new TaskCompletionSource<UpdateRouterConfigResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mock = new Mock<IOllamaRouterApiClient>();
        mock.Setup(c => c.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CloudConfig("gemma3:cloud"));
        mock.Setup(c => c.GetCloudModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterCloudModelsResponse(["Gemma3:cloud", "other:cloud"], "live"));
        mock.Setup(c => c.UpdateConfigAsync(It.IsAny<UpdateRouterConfigRequest>(), It.IsAny<CancellationToken>()))
            .Returns(updateTcs.Task);

        var vm = new WizardCloudStepViewModel(() => mock.Object);
        await vm.RefreshAsync();
        // Simulate the ComboBox two-way binding setting the newly picked item before SelectionChanged fires.
        vm.SelectedCloudModel = "other:cloud";

        var uiContext = new RecordingSyncContext();
        var previousContext = SynchronizationContext.Current;
        var revertedOnUiContext = false;
        var sawRevert = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WizardCloudStepViewModel.SelectedCloudModel))
            {
                sawRevert = true;
                revertedOnUiContext = ReferenceEquals(SynchronizationContext.Current, uiContext);
            }
        };

        Task selectTask;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        try
        {
            selectTask = vm.SelectCloudModelCommand.ExecuteAsync("other:cloud");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        _ = Task.Run(() => updateTcs.TrySetException(
            new OllamaRouterApiException(HttpStatusCode.InternalServerError, "boom")));
        await selectTask.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.DisposeAsync();

        Assert.True(sawRevert);
        Assert.True(revertedOnUiContext,
            "RevertSelection updated SelectedCloudModel off the captured UI SynchronizationContext.");
    }

    // ------------------------------------------------------------------
    //  W5 — WizardBenchmarkStepViewModel CanExecute + Clear Error
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_W5_BenchmarkStep_Running_DisablesRunAndClearCommands()
    {
        var fake = new FakeRouterApiClient
        {
            CandidatesResponse = new RouterBenchmarkCandidatesResponse([
                new RouterBenchmarkCandidateTarget(
                    "Local",
                    null,
                    [new RouterBenchmarkCandidateModel("qwen3:8b", [UsageRole.BasicModel], "q4_K_M", "qwen3", 4500, null, 8192, BenchmarkCandidateFit.Fits, 8192)]),
            ]),
            BenchmarkResults = new RouterBenchmarkResultsResponse([
                new BenchmarkTargetResult("Local", BenchmarkRunStatus.Running, DateTimeOffset.UtcNow, null, []),
            ]),
        };

        WizardBenchmarkStepViewModel vm = null!;
        vm = new WizardBenchmarkStepViewModel(() => fake, ct => vm.RefreshAsync(ct), GatedDelay);
        await vm.RefreshAsync();

        Assert.True(vm.IsBenchmarkRunning);
        Assert.False(vm.IsBusy);
        Assert.False(vm.RunBenchmarksCommand.CanExecute(null));
        Assert.False(vm.ClearResultsCommand.CanExecute(null));

        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Stream3_W5_BenchmarkStep_NoResults_DisablesClearCommand()
    {
        var fake = new FakeRouterApiClient
        {
            BenchmarkResults = new RouterBenchmarkResultsResponse([]),
        };
        WizardBenchmarkStepViewModel vm = null!;
        vm = new WizardBenchmarkStepViewModel(() => fake, ct => vm.RefreshAsync(ct), GatedDelay);

        Assert.False(vm.HasResultRows);
        Assert.False(vm.ClearResultsCommand.CanExecute(null));

        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Stream3_W5_BenchmarkStep_ClearResults_ClearsPreviousErrorBeforeRefresh()
    {
        var mock = new Mock<IOllamaRouterApiClient>();
        string? errorSeenDuringRefresh = "not-checked";
        WizardBenchmarkStepViewModel vm = null!;

        mock.Setup(c => c.GetBenchmarkCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterBenchmarkCandidatesResponse([]));
        mock.Setup(c => c.ClearBenchmarkResultsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterBenchmarkClearedResponse(true));
        mock.Setup(c => c.GetBenchmarkResultsAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                errorSeenDuringRefresh = vm.Error;
                return Task.FromResult(new RouterBenchmarkResultsResponse([]));
            });

        vm = new WizardBenchmarkStepViewModel(() => mock.Object, ct => vm.RefreshAsync(ct), GatedDelay);
        vm.Error = "previous error";

        await vm.ClearResultsCommand.ExecuteAsync(null);

        Assert.Null(errorSeenDuringRefresh);
        await vm.DisposeAsync();
    }

    // ------------------------------------------------------------------
    //  W6 — WizardRecommendationsStepViewModel
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_W6_Recommendations_Generate409_RaisesShowGoToBenchmarkPropertyChanged()
    {
        var fake = new FakeRouterApiClient { GenerateError = (HttpStatusCode.Conflict, "none") };
        var vm = new WizardRecommendationsStepViewModel(() => fake);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await vm.GenerateCommand.ExecuteAsync(null);

        Assert.True(vm.ShowGoToBenchmark);
        Assert.Contains(nameof(WizardRecommendationsStepViewModel.ShowGoToBenchmark), raised);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Stream3_W6_Recommendations_DisposeAsync_CancelsInFlightPullToken()
    {
        var pullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        var matrix = SingleRoleMatrix();

        var mock = new Mock<IOllamaRouterApiClient>();
        mock.Setup(c => c.GenerateRecommendationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterRecommendationsGeneratedResponse(true, DateTimeOffset.UtcNow, 1, 1, ["Local"], matrix));
        mock.Setup(c => c.ApplyRecommendationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterRecommendationsAppliedResponse(true, DateTimeOffset.UtcNow, [new RouterRecommendationsAppliedTarget("Local", 1, 16384)]));
        mock.Setup(c => c.PullModelAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IProgress<OllamaRouterModelPullProgress>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool?>()))
            .Returns(async (string model, string? target, int? ctx, IProgress<OllamaRouterModelPullProgress>? _, CancellationToken ct, bool? _) =>
            {
                observedToken = ct;
                pullStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new OllamaRouterModelPullResult(true, target ?? "Local", model, "alias", ctx, null, 0);
            });

        var vm = new WizardRecommendationsStepViewModel(() => mock.Object);
        var runTask = vm.GenerateAndApplyCommand.ExecuteAsync(null);
        await pullStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(observedToken.CanBeCanceled,
            "CreateAliasesForMatrixAsync passed a non-cancellable token (CancellationToken.None) to PullModelAsync.");

        await vm.DisposeAsync();
        Assert.True(observedToken.IsCancellationRequested);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Stream3_W6_Recommendations_DisposeAsync_BeforeCreateAliases_DoesNotThrowObjectDisposedOrPull()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource<RouterRecommendationsAppliedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullCalls = 0;
        var matrix = SingleRoleMatrix();

        var mock = new Mock<IOllamaRouterApiClient>();
        mock.Setup(c => c.GenerateRecommendationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterRecommendationsGeneratedResponse(true, DateTimeOffset.UtcNow, 1, 1, ["Local"], matrix));
        mock.Setup(c => c.ApplyRecommendationsAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                applyStarted.TrySetResult();
                return releaseApply.Task;
            });
        mock.Setup(c => c.PullModelAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IProgress<OllamaRouterModelPullProgress>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool?>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref pullCalls);
                return Task.FromResult(new OllamaRouterModelPullResult(true, "Local", "qwen3:8b", "alias", 16384, null, 0));
            });

        var vm = new WizardRecommendationsStepViewModel(() => mock.Object);
        var runTask = vm.GenerateAndApplyCommand.ExecuteAsync(null);
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.DisposeAsync();
        releaseApply.TrySetResult(new RouterRecommendationsAppliedResponse(true, DateTimeOffset.UtcNow, [new RouterRecommendationsAppliedTarget("Local", 1, 16384)]));

        var ex = await Record.ExceptionAsync(() => runTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(ex);
        Assert.Equal(0, Volatile.Read(ref pullCalls));
    }

    [Theory]
    [InlineData(typeof(SocketException))]
    [InlineData(typeof(IOException))]
    public async Task Stream3_W6_Recommendations_AllCommands_CatchSocketAndIoExceptions(Type exceptionType)
    {
        static Exception NewEx(Type type) => (Exception)Activator.CreateInstance(type)!;

        // RefreshAsync
        var vm1 = new WizardRecommendationsStepViewModel(() => new FakeRouterApiClient { NextCallException = NewEx(exceptionType) });
        var refreshEx = await Record.ExceptionAsync(() => vm1.RefreshAsync());
        Assert.Null(refreshEx);
        Assert.True(vm1.MessageIsError);
        await vm1.DisposeAsync();

        // Generate
        var vm2 = new WizardRecommendationsStepViewModel(() => new FakeRouterApiClient { NextCallException = NewEx(exceptionType) });
        var genEx = await Record.ExceptionAsync(() => vm2.GenerateCommand.ExecuteAsync(null));
        Assert.Null(genEx);
        Assert.True(vm2.MessageIsError);
        await vm2.DisposeAsync();

        // Apply
        var vm3 = new WizardRecommendationsStepViewModel(() => new FakeRouterApiClient { NextCallException = NewEx(exceptionType) });
        var applyEx = await Record.ExceptionAsync(() => vm3.ApplyCommand.ExecuteAsync(null));
        Assert.Null(applyEx);
        Assert.True(vm3.MessageIsError);
        await vm3.DisposeAsync();

        // GenerateAndApply
        var vm4 = new WizardRecommendationsStepViewModel(() => new FakeRouterApiClient { NextCallException = NewEx(exceptionType) });
        var gaEx = await Record.ExceptionAsync(() => vm4.GenerateAndApplyCommand.ExecuteAsync(null));
        Assert.Null(gaEx);
        Assert.True(vm4.MessageIsError);
        await vm4.DisposeAsync();
    }

    [Fact]
    public async Task Stream3_W6_Recommendations_RefreshAsync_PopulatesCountsAndSummaryText()
    {
        var matrix = SingleRoleMatrix();
        var fake = new FakeRouterApiClient { Recommendations = matrix };
        var vm = new WizardRecommendationsStepViewModel(() => fake);

        await vm.RefreshAsync();

        Assert.Equal(1, vm.RolesAssigned);
        Assert.Equal(1, vm.NodesConfigured);
        Assert.Equal(1, vm.TotalContextCeilings);
        Assert.NotEmpty(vm.SummaryText);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Stream3_W6_Recommendations_Apply_NotifiesIsGenerateAndApplyPrimary_AndPopulatesRoleRows()
    {
        var matrix = SingleRoleMatrix();
        var fake = new FakeRouterApiClient { Recommendations = matrix };
        var vm = new WizardRecommendationsStepViewModel(() => fake);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.Empty(vm.RoleRows);
        await vm.ApplyCommand.ExecuteAsync(null);

        Assert.Contains(nameof(WizardRecommendationsStepViewModel.IsGenerateAndApplyPrimary), raised);
        Assert.NotEmpty(vm.RoleRows);
        await vm.DisposeAsync();
    }

    // ------------------------------------------------------------------
    //  W7 — LocalOllamaConfigurator.StopOllamaProcessesAsync kill order
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_W7_StopOllamaProcesses_Windows_KillsParentAppBeforeChildOllama()
    {
        var kills = new List<(string Name, int Pid)>();
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            EnvWriter = (_, _, _) => { },
            ProcessNames = name => name switch
            {
                "ollama app" => ["200"],
                "ollama" => ["100"],
                _ => [],
            },
            ProcessKiller = (name, pid) =>
            {
                kills.Add((name, pid));
                return true;
            },
            ProcessExitWaiter = (_, _) => Task.CompletedTask,
            BinaryProbe = _ => new OllamaDetection(true, LocalOllamaConfigurator.WindowsTrayAppPath, true),
            ProcessStarter = _ => "handle-1",
            PortProbe = _ => true,
            Delay = _ => Task.CompletedTask,
            OllamaHostReader = () => null,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
            LaunchctlGetenv = _ => null,
        };

        await configurator.StartOllamaOnlyAsync(lanMesh: false, CancellationToken.None);

        Assert.Equal([("ollama app", 200), ("ollama", 100)], kills);
    }

    // ------------------------------------------------------------------
    //  W8 — TryParseOllamaHostLanState & TryParseOllamaHostPort formats
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("0.0.0.0", OllamaLanState.Lan)]
    [InlineData("::", OllamaLanState.Lan)]
    [InlineData("http://0.0.0.0:11435", OllamaLanState.Lan)]
    [InlineData("http://127.0.0.1:11435", OllamaLanState.Loopback)]
    [InlineData("[::1]:11435", OllamaLanState.Loopback)]
    public void Stream3_W8_TryParseOllamaHostLanState_HandlesValidFormats(string host, OllamaLanState expected)
    {
        Assert.Equal(expected, LocalOllamaConfigurator.TryParseOllamaHostLanState(host));
    }

    [Theory]
    [InlineData("0.0.0.0", 11434)]
    [InlineData("http://0.0.0.0:11435", 11435)]
    [InlineData("http://127.0.0.1:11435", 11435)]
    [InlineData("[::1]:11435", 11435)]
    public void Stream3_W8_TryParseOllamaHostPort_HandlesValidFormats(string host, int expected)
    {
        Assert.Equal(expected, LocalOllamaConfigurator.TryParseOllamaHostPort(host));
    }

    // ------------------------------------------------------------------
    //  W9 — DetectPortCore macOS LaunchctlGetenv & LanStateForRunning all addresses
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stream3_W9_DetectPortAsync_MacOS_UsesLaunchctlGetenvPort()
    {
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => false,
            IsMacOS = _ => true,
            BinaryProbe = _ => new OllamaDetection(true, "/Applications/Ollama.app", true),
            OllamaHostReader = () => null,
            LaunchctlGetenv = name => name == LocalOllamaConfigurator.HostEnvVar ? "0.0.0.0:12345" : null,
            PortProbe = port => port == 12345,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
        };

        var check = await configurator.DetectPortAsync(CancellationToken.None);

        Assert.True(check.OllamaRunning);
        Assert.Equal(12345, check.DetectedPort);
    }

    [Fact]
    public async Task Stream3_W9_DetectPortAsync_LanStateForRunning_ProbesBeyondFirstAddress()
    {
        var ip1 = IPAddress.Parse("10.0.0.1");
        var ip2 = IPAddress.Parse("192.168.1.2");
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            BinaryProbe = _ => new OllamaDetection(true, LocalOllamaConfigurator.WindowsTrayAppPath, true),
            OllamaHostReader = () => null,
            LaunchctlGetenv = _ => null,
            PortProbe = port => port == 11435,
            NonLoopbackLocalAddresses = () => [ip1, ip2],
            LanBindProbe = (ip, port) => ip == "192.168.1.2" && port == 11435,
        };

        var check = await configurator.DetectPortAsync(CancellationToken.None);

        Assert.True(check.OllamaRunning);
        Assert.Equal(11435, check.DetectedPort);
        Assert.Equal(OllamaLanState.Lan, check.LanState);
    }

    // ------------------------------------------------------------------
    //  W10 — WizardBenchmarkStepViewModel server Viable
    //  (BandwidthText stays in MB/s as pinned by SetupWizardViewModelsTests.)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(15.0, true)]
    [InlineData(30.0, false)]
    public async Task Stream3_W10_BenchmarkStep_ResultRow_UsesServerViableFlag(double tps, bool serverViable)
    {
        var fake = new FakeRouterApiClient
        {
            CandidatesResponse = new RouterBenchmarkCandidatesResponse([]),
            BenchmarkResults = new RouterBenchmarkResultsResponse([
                new BenchmarkTargetResult("Local", BenchmarkRunStatus.Succeeded, null, null,
                [
                    new BenchmarkContextResult("qwen3:8b", UsageRole.BasicModel, 8192, 100, 1_000_000_000, tps, 500.0, serverViable, null),
                ]),
            ]),
        };

        WizardBenchmarkStepViewModel vm = null!;
        vm = new WizardBenchmarkStepViewModel(() => fake, ct => vm.RefreshAsync(ct), GatedDelay);
        await vm.RefreshAsync();

        var row = Assert.Single(vm.ResultRows);
        Assert.Equal(serverViable, row.Viable);
        await vm.DisposeAsync();
    }
}
