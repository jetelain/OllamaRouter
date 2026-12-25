using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using OllamaRouter.App.Connection;
using OllamaRouter.App.Logging;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.ViewModels.Wizard;
using OllamaRouter.App.Views;
using OllamaRouter.App.Views.Wizard;
using OllamaRouter.Security;
using Serilog;

namespace OllamaRouter.App;

/// <summary>
/// The single composition (wiring) point of the desktop application (task #102, spec §2):
/// <list type="number">
/// <item>
/// <c>IDefaultKeyReader keyReader = OllamaRouterDefaultKeyReader.Create();</c>
/// </item>
/// <item>
/// <c>IAppConnectionService connection = new AppConnectionService(keyReader);</c> (default
/// profile = Local)
/// </item>
/// <item>
/// The five tab view models, constructed with <c>connection.GetClient</c> (a
/// <c>Func&lt;IOllamaRouterApiClient&gt;</c> accessor so a reconnection swaps the client without
/// rebuilding the tab tree)
/// </item>
/// <item>
/// The main view model + the <see cref="MainWindow"/>
/// </item>
/// </list>
/// Extension point for task #103 (Setup Wizard): <c>App</c> argument handling is deliberately
/// minimal in task #102 (unknown args ignored); the <c>--wizard</c> branch lands in #103.
/// </summary>
internal static class CompositionRoot
{
    /// <summary>Builds the connection service with the production <c>OllamaRouterDefaultKeyReader</c>
    /// (the default profile is Local). Task #159: the static Serilog logger is passed explicitly
    /// (production = explicit wiring; the unit tests construct the VMs directly with a capturing
    /// logger and never touch the static).</summary>
    public static IAppConnectionService CreateConnectionService() =>
        new AppConnectionService(OllamaRouterDefaultKeyReader.Create(), logger: Log.Logger);

    /// <summary>
    /// Builds the main window with its full view-model tree, opening on
    /// <paramref name="initialTabIndex"/> (0 = Monitor, 1 = Agents &amp; Sessions, 2 = Fleet,
    /// 3 = Cartography, 4 = Settings — the <c>MainWindow.axaml</c> <c>TabItem</c> order).
    /// </summary>
    public static MainWindow CreateMainWindow(int initialTabIndex = 0)
    {
        var connection = CreateConnectionService();
        var monitor = new MonitorViewModel(connection.GetClient);
        var sessions = new AgentSessionsViewModel(connection.GetClient);
        var fleet = new FleetTargetsViewModel(connection.GetClient);
        var cartography = new CartographyViewModel(connection.GetClient);
        var settings = new SettingsViewModel(connection.GetClient);
        var mainViewModel = new MainWindowViewModel(
            connection, monitor, sessions, fleet, cartography, settings, initialTabIndex,
            logger: Log.Logger);
        return new MainWindow { DataContext = mainViewModel };
    }

    /// <summary>
    /// Builds the 5-step Setup Wizard window with its full view-model tree (task #103, spec
    /// §3.3). The local-profile connection, the real <see cref="LocalOllamaConfigurator"/>, the
    /// step view models and the root view model (whose <c>exitSignal</c> wires to
    /// <see cref="IClassicDesktopStyleApplicationLifetime.TryShutdown"/> for the
    /// Finish=0 / abandoned=1 exit-code contract).
    /// </summary>
    public static Window CreateWizardWindow(IClassicDesktopStyleApplicationLifetime lifetime) =>
        CreateWizardWindow(code => lifetime.TryShutdown(code));

    /// <summary>
    /// Builds the interactive first-run Setup Wizard window: on Finish (<c>code == 0</c>),
    /// creates and shows <see cref="MainWindow"/> on <paramref name="initialTabIndex"/>,
    /// promotes it to <see cref="IClassicDesktopStyleApplicationLifetime.MainWindow"/>, and
    /// closes the wizard window without shutting down the app. Abandoning (<c>code != 0</c>)
    /// shuts down the app with that exit code.
    /// </summary>
    public static Window CreateFirstRunWizardWindow(
        IClassicDesktopStyleApplicationLifetime lifetime,
        int initialTabIndex = 0)
    {
        Window wizardWindow = null!;
        wizardWindow = CreateWizardWindow(code =>
            CreateFirstRunExitSignal(
                main => lifetime.MainWindow = main,
                code2 => lifetime.TryShutdown(code2),
                wizardWindow,
                CreateMainWindow,
                initialTabIndex)(code));
        return wizardWindow;
    }

    internal static Action<int> CreateFirstRunExitSignal(
        Action<Window> setMainWindow,
        Action<int> tryShutdown,
        Window wizardWindow,
        Func<int, Window> createMainWindow,
        int initialTabIndex) => code =>
    {
        if (code == 0)
        {
            var mainWindow = createMainWindow(initialTabIndex);
            setMainWindow(mainWindow);
            mainWindow.Show();
            wizardWindow.Close();
        }
        else
        {
            tryShutdown(code);
        }
    };

    /// <summary>
    /// Builds a secondary Setup Wizard window launched from inside the running dashboard
    /// (Settings → "Run Setup Wizard…"): closes only the wizard window on Finish or Abandon
    /// without shutting down the host application.
    /// </summary>
    public static Window CreateSecondaryWizardWindow(Action<int>? onExit = null)
    {
        SetupWizardWindow wizardWindow = null!;
        Action<int>? signal = null;
        wizardWindow = (SetupWizardWindow)CreateWizardWindow(code => signal!(code));
        signal = CreateSecondaryExitSignal(wizardWindow, onExit);
        wizardWindow.ShutdownOnAbandon = false;
        return wizardWindow;
    }

    internal static Action<int> CreateSecondaryExitSignal(
        SetupWizardWindow wizardWindow,
        Action<int>? onExit = null)
    {
        var exited = 0;
        return code =>
        {
            if (code == 0 || !wizardWindow.IsClosing)
            {
                wizardWindow.Close();
            }

            if (Interlocked.Exchange(ref exited, 1) == 0)
            {
                onExit?.Invoke(code);
            }
        };
    }

    /// <summary>
    /// Builds the Setup Wizard window with an explicit <paramref name="exitSignal"/> callback.
    /// </summary>
    public static Window CreateWizardWindow(Action<int> exitSignal)
    {
        var connection = CreateConnectionService();
        var configurator = new LocalOllamaConfigurator();
        var environmentStep = new WizardEnvironmentStepViewModel(configurator, connection, logger: Log.Logger);

        WizardTargetsStepViewModel targetsStep = null!;
        targetsStep = new WizardTargetsStepViewModel(
            connection.GetClient,
            ct => targetsStep.RefreshAsync(ct),
            daemonBaseUrl: () => connection.Profile.BaseUrl,
            logger: Log.Logger);

        // Task #151: the new Step 3 (Cloud & External Providers) — entry-refresh only (no
        // poller), so it needs no self-referential tick wiring.
        var cloudStep = new WizardCloudStepViewModel(
            connection.GetClient,
            daemonBaseUrl: () => connection.Profile.BaseUrl,
            logger: Log.Logger);

        WizardBenchmarkStepViewModel benchmarkStep = null!;
        benchmarkStep = new WizardBenchmarkStepViewModel(connection.GetClient, ct => benchmarkStep.RefreshAsync(ct),
            logger: Log.Logger);

        SetupWizardViewModel root = null!;
        // Task #151: the micro-benchmark is now step index 3 (Step 4).
        var recommendationsStep = new WizardRecommendationsStepViewModel(
            connection.GetClient, goToBenchmark: () => SafeRun.Run(() => root.GoToAsync(3)), logger: Log.Logger);

        root = new SetupWizardViewModel(
            connection, environmentStep, targetsStep, cloudStep, benchmarkStep, recommendationsStep,
            exitSignal: exitSignal);

        return new SetupWizardWindow { DataContext = root };
    }
}
