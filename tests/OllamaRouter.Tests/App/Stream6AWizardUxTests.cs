using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Media;
using OllamaRouter.App;
using OllamaRouter.App.Connection;
using OllamaRouter.App.ViewModels.InstallModelWizard;
using OllamaRouter.App.ViewModels.Wizard;
using OllamaRouter.App.Views;
using OllamaRouter.App.Views.InstallModelWizard;
using OllamaRouter.App.Views.Wizard;
using OllamaRouter.Client.Process;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Recommendations;
using OllamaRouter.Options;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Recommendations;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Focused tests for Stream 6A (Wizard UX Improvements: #1, #2, #9, #10 InstallModelWizard).
/// </summary>
[Collection("Avalonia")]
public sealed class Stream6AWizardUxTests
{
    [Fact]
    public async Task Step5_SkippedBenchmarks_DoesNotAutoRunGenerateOrShowError()
    {
        var fake = new FakeRouterApiClient
        {
            BenchmarkResults = new RouterBenchmarkResultsResponse([]),
        };
        var vm = new WizardRecommendationsStepViewModel(() => fake);

        await vm.OnStepEnteredAsync();

        Assert.DoesNotContain("GenerateRecommendationsAsync", fake.Calls);
        Assert.DoesNotContain("ApplyRecommendationsAsync", fake.Calls);
        Assert.False(vm.MessageIsError);
        Assert.False(vm.HasMessage);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Step5_MatrixAlreadyLoaded_DoesNotAutoRunGenerateOnReEntry()
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var fake = new FakeRouterApiClient
        {
            BenchmarkResults = new RouterBenchmarkResultsResponse(
            [
                new BenchmarkTargetResult("Local", BenchmarkRunStatus.Succeeded, generatedAt, generatedAt,
                [
                    new BenchmarkContextResult("qwen3:8b", UsageRole.BasicModel, 8192, 512,
                        20_000_000_000L, 42.5, 900.0, true, null)
                ])
            ]),
            Recommendations = new FleetRecommendations(
                generatedAt,
                new Dictionary<string, RoleRecommendation>
                {
                    ["basic"] = new(
                        Role: "basic",
                        Model: "qwen3:8b",
                        RecommendedContextWindow: 8192,
                        Description: "Fast general role",
                        Nodes: [new NodeRoleProfile(
                            Target: "Local",
                            ContextCeiling: 8192,
                            BaselineContext: 8192,
                            TokensPerSecond: 42.5,
                            VramMB: 8000)]),
                },
                new Dictionary<string, ModelNodeProfile>()),
        };
        var vm = new WizardRecommendationsStepViewModel(() => fake);

        await vm.OnStepEnteredAsync();

        Assert.DoesNotContain("GenerateRecommendationsAsync", fake.Calls);
        Assert.DoesNotContain("ApplyRecommendationsAsync", fake.Calls);
        Assert.Empty(fake.PullCalls);
        Assert.Equal(1, vm.RolesAssigned);
        Assert.Equal(generatedAt, vm.GeneratedAt);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Step5_PartiallySucceededBenchmarks_WithEmptyMatrix_AutoRunsGenerateAndApply()
    {
        var fake = new FakeRouterApiClient
        {
            BenchmarkResults = new RouterBenchmarkResultsResponse(
            [
                new BenchmarkTargetResult("Local", BenchmarkRunStatus.PartiallySucceeded, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [
                    new BenchmarkContextResult("qwen3:8b", UsageRole.BasicModel, 8192, 512,
                        20_000_000_000L, 42.5, 900.0, true, null)
                ])
            ]),
        };
        var vm = new WizardRecommendationsStepViewModel(() => fake);

        await vm.OnStepEnteredAsync();

        Assert.Contains("GenerateRecommendationsAsync", fake.Calls);
        Assert.Contains("ApplyRecommendationsAsync", fake.Calls);
        Assert.NotEmpty(vm.AppliedTargets);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Step1_OllamaPortLabel_Distinguishes11434FromOtherWrongPort()
    {
        var fake = new FakeRouterApiClient();
        var connection = SetupWizardViewModelsTests.FakeConnection(fake, null);
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            BinaryProbe = _ => new OllamaDetection(true, LocalOllamaConfigurator.WindowsTrayAppPath, true),
            ProcessNames = _ => ["ollama"],
            PortProbe = port => port == 11436,
            Delay = _ => Task.CompletedTask,
            OllamaHostReader = () => null,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
            LaunchctlGetenv = _ => null,
        };
        var vm = new WizardEnvironmentStepViewModel(configurator, connection);

        await vm.RefreshAsync();
        Assert.Equal(OllamaPortStatus.WrongPort, vm.OllamaPortStatus);
        Assert.Equal(11436, vm.OllamaDetectedPort);
        Assert.Equal("Ollama is listening on 11436, expected 11435 for the router.", vm.OllamaPortLabel);

        configurator.PortProbe = port => port == 11434;
        await vm.RefreshAsync();
        Assert.Equal(11434, vm.OllamaDetectedPort);
        Assert.Equal("Ollama is listening on 11434, but this port should be freed for the router.", vm.OllamaPortLabel);

        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Step1_StartOllama_SetsInProgressMessage_WhileRunning()
    {
        var startGate = new TaskCompletionSource<bool>();
        string? observedMessage = null;
        bool? observedIsError = null;
        var fake = new FakeRouterApiClient();
        var connection = SetupWizardViewModelsTests.FakeConnection(fake, null);
        WizardEnvironmentStepViewModel vm = null!;
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            BinaryProbe = _ => new OllamaDetection(true, LocalOllamaConfigurator.WindowsTrayAppPath, false),
            ProcessNames = _ => [],
            PortProbe = _ => false,
            Delay = _ => Task.CompletedTask,
            OllamaHostReader = () => null,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
            LaunchctlGetenv = _ => null,
            EnvWriter = (_, _, _) => { },
            ProcessStarter = _ =>
            {
                observedMessage = vm.Message;
                observedIsError = vm.MessageIsError;
                startGate.TrySetResult(true);
                return "handle-1";
            },
            PortWaitBudget = TimeSpan.Zero,
        };
        vm = new WizardEnvironmentStepViewModel(configurator, connection);
        await vm.RefreshAsync();

        await vm.StartOllamaCommand.ExecuteAsync(CancellationToken.None);

        Assert.True(startGate.Task.IsCompleted);
        Assert.Equal("Starting Ollama…", observedMessage);
        Assert.False(observedIsError);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task Step1_ToggleLan_WhenRouterPortFree_AutoStartsRouter()
    {
        var fake = new FakeRouterApiClient();
        var launcher = new FakeDaemonLauncher
        {
            Status = new RouterDaemonStatus(RouterDaemonState.Stopped, null, null),
        };
        var connection = SetupWizardViewModelsTests.FakeConnection(fake, launcher);
        var running = false;
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            BinaryProbe = _ => new OllamaDetection(true, LocalOllamaConfigurator.WindowsTrayAppPath, running),
            ProcessNames = _ => running ? ["ollama"] : [],
            PortProbe = port => running && port == 11435,
            Delay = _ => Task.CompletedTask,
            OllamaHostReader = () => null,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
            LaunchctlGetenv = _ => null,
            EnvWriter = (_, _, _) => { },
            ProcessStarter = _ =>
            {
                running = true;
                return "handle-1";
            },
            ProcessKiller = (_, _) => { running = false; return true; },
            ProcessExitWaiter = (_, _) => Task.CompletedTask,
            PortWaitBudget = TimeSpan.FromSeconds(1),
        };
        var vm = new WizardEnvironmentStepViewModel(configurator, connection);
        await vm.RefreshAsync();
        Assert.Equal(Port11434Status.Free, vm.Port11434Status);
        Assert.True(vm.ToggleLanCommand.CanExecute(null));

        await vm.ToggleLanCommand.ExecuteAsync(CancellationToken.None);

        Assert.Equal(Port11434Status.RouterRunning, vm.Port11434Status);
        Assert.Contains("Router is running on :11434", vm.Message!);
        await vm.DisposeAsync();
    }

    [Fact]
    public async Task InstallModelStep_QuickPickTagCommand_RequiresValidModelReference()
    {
        var fake = new FakeRouterApiClient();
        var step = new InstallModelStepViewModel(() => fake);

        Assert.False(step.ParseValid);
        Assert.False(step.QuickPickTagCommand.CanExecute("q4_K_M"));

        step.ModelReference = "llama3.2";
        Assert.True(step.ParseValid);
        Assert.True(step.QuickPickTagCommand.CanExecute("q4_K_M"));

        step.Assisted = true;
        Assert.False(step.QuickPickTagCommand.CanExecute("q4_K_M"));

        step.Assisted = false;
        Assert.True(step.QuickPickTagCommand.CanExecute("q4_K_M"));

        step.ModelReference = "";
        Assert.False(step.ParseValid);
        Assert.False(step.QuickPickTagCommand.CanExecute("q4_K_M"));

        await step.DisposeAsync();
    }

    [Fact]
    public async Task InstallTargetsStep_NextGateHint_HiddenWhileFetchingOrErrored()
    {
        var fake = new FakeRouterApiClient();
        var step = new InstallTargetsStepViewModel(() => fake, () => "llama3.2:latest", () => false);

        Assert.Equal("No fleet targets to install on.", step.NextGateHint);

        var raised = new List<string?>();
        step.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        step.IsFetching = true;
        Assert.Null(step.NextGateHint);
        Assert.Contains(nameof(InstallTargetsStepViewModel.NextGateHint), raised);

        step.IsFetching = false;
        Assert.Equal("No fleet targets to install on.", step.NextGateHint);

        step.Error = "Router unavailable";
        Assert.Null(step.NextGateHint);

        step.Error = null;
        Assert.Equal("No fleet targets to install on.", step.NextGateHint);

        await step.DisposeAsync();
    }

    [Fact]
    public async Task InstallModelWizard_IsInstallPrimary_DemotedOnceRunCompletes()
    {
        var fake = new FakeRouterApiClient();
        var wizard = new InstallModelWizardViewModel(() => fake);

        Assert.False(wizard.IsInstallPrimary);

        wizard.SelectedStep = 2;
        Assert.True(wizard.IsInstallPrimary);

        wizard.ReviewStep.RunCompleted = true;
        Assert.True(wizard.ShowInstallButton);
        Assert.True(wizard.ShowDoneButton);
        Assert.False(wizard.IsInstallPrimary);

        await wizard.DisposeAsync();
    }

    [Fact]
    public void SettingsView_TopToolbar_IncludesRunSetupWizardButton()
    {
        var view = new SettingsView();
        HeadlessThemeHelper.Apply(view);
        view.ApplyTemplate();

        var buttons = view.GetLogicalDescendants().OfType<Button>()
            .Select(b => b.Content as string)
            .ToArray();
        Assert.Contains("Run Setup Wizard…", buttons);
    }

    [Fact]
    public void InstallReviewStepView_ErrorTextBlock_IsVisibilityGated()
    {
        var view = new InstallReviewStepView();
        HeadlessThemeHelper.Apply(view);
        view.ApplyTemplate();

        var itemsControl = view.GetLogicalDescendants().OfType<ItemsControl>().Single();
        var built = Assert.IsType<DataTemplate>(itemsControl.ItemTemplate).Build(null);
        var stack = Assert.IsType<StackPanel>(Assert.IsType<Border>(built).Child);
        var errorText = stack.Children.OfType<TextBlock>().Single(tb => BindingPath(tb, TextBlock.TextProperty) == "Error");
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(errorText, Visual.IsVisibleProperty));
    }

    [Fact]
    public void WizardViews_TableLayoutEmptyStatesAndDisabledText_Contracts()
    {
        // Step 2: disabled text when !Enabled
        var targetsView = new WizardTargetsStepView();
        HeadlessThemeHelper.Apply(targetsView);
        var targetsIc = targetsView.GetLogicalDescendants().OfType<ItemsControl>().Single();
        var targetsRow = targetsIc.ItemTemplate!.Build(new WizardTargetRow { Name = "node-off", Enabled = false });
        Assert.Contains(targetsRow!.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "disabled");

        // Step 4: WrapPanel header, ellipsis+tooltip on Model/RolesText, constrained Reason, headers + empty states
        var benchView = new WizardBenchmarkStepView();
        HeadlessThemeHelper.Apply(benchView);
        var benchIcs = benchView.GetLogicalDescendants().OfType<ItemsControl>().ToArray();
        var candIc = benchIcs.Single(ic => BindingPath(ic, ItemsControl.ItemsSourceProperty) == "CandidateGroups");
        var candGroup = candIc.ItemTemplate!.Build(null);
        Assert.Contains(candGroup!.GetLogicalDescendants(), d => d is WrapPanel);
        var candModelsIc = candGroup!.GetLogicalDescendants().OfType<ItemsControl>().Single();
        var candModelRow = candModelsIc.ItemTemplate!.Build(null);
        Assert.NotNull(candModelRow);
        var modelTb = candModelRow.GetLogicalDescendants().OfType<TextBlock>().Single(t => BindingPath(t, TextBlock.TextProperty) == "Model");
        var rolesTb = candModelRow.GetLogicalDescendants().OfType<TextBlock>().Single(t => BindingPath(t, TextBlock.TextProperty) == "RolesText");
        Assert.Equal(TextTrimming.CharacterEllipsis, modelTb.TextTrimming);
        Assert.Equal(TextTrimming.CharacterEllipsis, rolesTb.TextTrimming);
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(modelTb, ToolTip.TipProperty));
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(rolesTb, ToolTip.TipProperty));

        var resultsIc = benchIcs.Single(ic => BindingPath(ic, ItemsControl.ItemsSourceProperty) == "ResultRows");
        var resultRow = resultsIc.ItemTemplate!.Build(null);
        var resultGrid = Assert.IsType<Grid>(Assert.IsType<Border>(resultRow).Child);
        Assert.False(resultGrid.ColumnDefinitions[5].Width.IsAuto);
        var reasonTb = resultRow!.GetLogicalDescendants().OfType<TextBlock>().Single(t => BindingPath(t, TextBlock.TextProperty) == "Reason");
        Assert.Equal(TextWrapping.Wrap, reasonTb.TextWrapping);

        var benchTexts = benchView.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Assert.Contains("Target", benchTexts);
        Assert.Contains("Speed", benchTexts);
        Assert.Contains("No benchmark run started yet.", benchTexts);

        // Step 5: constrained wrapped StatusText + empty states
        var recView = new WizardRecommendationsStepView();
        HeadlessThemeHelper.Apply(recView);
        var rolesIc = recView.GetLogicalDescendants().OfType<ItemsControl>()
            .Single(ic => BindingPath(ic, ItemsControl.ItemsSourceProperty) == "RoleRows");
        var roleCard = rolesIc.ItemTemplate!.Build(null);
        var nodesIc = roleCard!.GetLogicalDescendants().OfType<ItemsControl>().Single();
        var nodeRow = nodesIc.ItemTemplate!.Build(null);
        var nodeGrid = Assert.IsType<Grid>(Assert.IsType<StackPanel>(nodeRow).Children[0]);
        Assert.False(nodeGrid.ColumnDefinitions[1].Width.IsAuto);
        Assert.All(
            nodeGrid.Children.OfType<TextBlock>().Where(t => BindingPath(t, TextBlock.TextProperty) == "StatusText"),
            t => Assert.Equal(TextWrapping.Wrap, t.TextWrapping));

        var recTexts = recView.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Assert.Contains("No ceilings applied yet.", recTexts);
        Assert.Contains(recTexts, t => t is not null && t.StartsWith("No models indexed yet."));
    }

    [Fact]
    public async Task SecondaryWizard_Finish_ClosesWindowOnce_AndInvokesOnExitZero()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessLayoutTestApp));
        await session.Dispatch(async () =>
        {
            var exitCodes = new List<int>();
            var closingCount = 0;
            var (root, window) = CreateFakeSetupWizardWindow(shutdownOnAbandon: false);
            root.ExitSignal = CompositionRoot.CreateSecondaryExitSignal(window, exitCodes.Add);
            window.Closing += (_, _) => closingCount++;
            window.Show();

            root.Finish();

            Assert.True(root.Finished);
            Assert.Equal([0], exitCodes);
            Assert.Equal(1, closingCount);
            Assert.False(window.IsVisible);
            await root.DisposeAsync();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SecondaryWizard_AbandonViaClose_DoesNotCancelOrReenterOnClosing_AndInvokesOnExitOne()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessLayoutTestApp));
        await session.Dispatch(async () =>
        {
            var exitCodes = new List<int>();
            var closingCount = 0;
            var (root, window) = CreateFakeSetupWizardWindow(shutdownOnAbandon: false);
            root.ExitSignal = CompositionRoot.CreateSecondaryExitSignal(window, exitCodes.Add);
            window.Closing += (_, e) =>
            {
                closingCount++;
                Assert.False(e.Cancel);
            };
            window.Show();

            window.Close();

            Assert.False(root.Finished);
            Assert.Equal([1], exitCodes);
            Assert.Equal(1, closingCount);
            Assert.False(window.IsVisible);
            await root.DisposeAsync();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FirstRunExitSignal_OnFinish_ShowsMainWindowAndClosesWizardWithoutShutdown()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessLayoutTestApp));
        await session.Dispatch(async () =>
        {
            var (root, wizardWindow) = CreateFakeSetupWizardWindow(shutdownOnAbandon: true);
            Window? mainWindow = wizardWindow;
            var shutdownCodes = new List<int>();
            Window? createdMain = null;
            var mainShown = false;
            root.ExitSignal = CompositionRoot.CreateFirstRunExitSignal(
                main => mainWindow = main,
                shutdownCodes.Add,
                wizardWindow,
                tabIndex =>
                {
                    Assert.Equal(2, tabIndex);
                    createdMain = new Window();
                    createdMain.Opened += (_, _) => mainShown = true;
                    return createdMain;
                },
                initialTabIndex: 2);
            wizardWindow.Show();

            root.Finish();

            Assert.Same(createdMain, mainWindow);
            Assert.True(mainShown);
            Assert.Empty(shutdownCodes);
            Assert.False(wizardWindow.IsVisible);
            createdMain!.Close();
            await root.DisposeAsync();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FirstRunExitSignal_OnAbandon_CallsTryShutdownWithExitOne()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessLayoutTestApp));
        await session.Dispatch(async () =>
        {
            var (root, wizardWindow) = CreateFakeSetupWizardWindow(shutdownOnAbandon: true);
            var shutdownCodes = new List<int>();
            var mainCreated = false;
            root.ExitSignal = CompositionRoot.CreateFirstRunExitSignal(
                _ => { },
                shutdownCodes.Add,
                wizardWindow,
                _ =>
                {
                    mainCreated = true;
                    return new Window();
                },
                initialTabIndex: 0);
            wizardWindow.Show();

            wizardWindow.Close();

            Assert.False(mainCreated);
            Assert.Equal([1], shutdownCodes);
            wizardWindow.Close();
            await root.DisposeAsync();
            return true;
        }, CancellationToken.None);
    }

    private static (SetupWizardViewModel Root, SetupWizardWindow Window) CreateFakeSetupWizardWindow(bool shutdownOnAbandon)
    {
        var fake = new FakeRouterApiClient();
        var connection = SetupWizardViewModelsTests.FakeConnection(fake, null);
        var configurator = new LocalOllamaConfigurator
        {
            IsWindows = _ => true,
            IsMacOS = _ => false,
            BinaryProbe = _ => new OllamaDetection(true, LocalOllamaConfigurator.WindowsTrayAppPath, false),
            ProcessNames = _ => [],
            PortProbe = _ => false,
            Delay = _ => Task.CompletedTask,
            OllamaHostReader = () => null,
            NonLoopbackLocalAddresses = () => [],
            LanBindProbe = (_, _) => null,
            LaunchctlGetenv = _ => null,
        };
        var env = new WizardEnvironmentStepViewModel(configurator, connection);
        Task GatedDelay(TimeSpan _, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        WizardTargetsStepViewModel targets = null!;
        targets = new WizardTargetsStepViewModel(() => fake, ct => targets.RefreshAsync(ct), GatedDelay);
        var cloud = new WizardCloudStepViewModel(() => fake);
        WizardBenchmarkStepViewModel bench = null!;
        bench = new WizardBenchmarkStepViewModel(() => fake, ct => bench.RefreshAsync(ct), GatedDelay);
        SetupWizardViewModel root = null!;
        var rec = new WizardRecommendationsStepViewModel(() => fake, () => _ = root.GoToAsync(3));
        root = new SetupWizardViewModel(
            connection, env, targets, cloud, bench, rec,
            persistCompletionScaffold: () => { });

        var window = new SetupWizardWindow { DataContext = root, ShutdownOnAbandon = shutdownOnAbandon };
        HeadlessThemeHelper.Apply(window);
        return (root, window);
    }

    private static string? BindingPath(Control element, AvaloniaProperty property)
    {
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        return expression?.GetType().GetProperty("Description")?.GetValue(expression) as string;
    }
}
