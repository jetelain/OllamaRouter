using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OllamaRouter.App.Connection;
using OllamaRouter.App.Logging;
using OllamaRouter.Client;
using OllamaRouter.Client.Process;
using OllamaRouter.Endpoints.RouterApi.Info;
using Serilog;

namespace OllamaRouter.App.ViewModels;

/// <summary>
/// The main window view model (task #102, spec §3): the connection bar (daemon status /
/// PID / version / uptime / bind address, Start/Stop/Restart in local mode only, remote
/// connect with a session-only key), the tab ownership and the polling orchestration.
/// <para>
/// Startup (local): <c>EnsureRunningAsync</c> (never throws on a foreign port — returns
/// <c>PortOccupiedByOtherService</c>) then the status probe; the client authenticates
/// seamlessly through the <c>DefaultKeyReader</c> (NO API-key prompt). Remote: no daemon
/// management; the probe surfaces 401 as a key-locked hint.
/// </para>
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IAppConnectionService _connection;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    // Task #159: the observed RouterDaemonState transition gate (D8): log STATE CHANGES only
    // (null = not yet observed) — a stopped/running daemon must not re-log every 2–3 s probe.
    private RouterDaemonState? _lastDaemonState;
    private readonly object _statusPollGate = new();
    private bool _disposed;
    private bool _suppressConnectionChangedRefresh;
    private CancellationTokenSource? _statusPollCts;
    private Task? _statusPollTask;
    // Task #159: the resolved logger (the seam defaults to the static Serilog.Log.Logger).
    private readonly ILogger _logger;

    /// <summary>
    /// Creates the main view model over the composition-root connection service and the five
    /// tab view models, opening on <paramref name="initialTabIndex"/> (0 = Monitor, 1 = Agents
    /// &amp; Sessions, 2 = Fleet, 3 = Cartography, 4 = Settings — the <c>MainWindow.axaml</c>
    /// <c>TabItem</c> order; default 0).
    /// </summary>
    public MainWindowViewModel(
        IAppConnectionService connection,
        MonitorViewModel monitor,
        AgentSessionsViewModel sessions,
        FleetTargetsViewModel fleet,
        CartographyViewModel cartography,
        SettingsViewModel settings,
        int initialTabIndex = 0,
        ILogger? logger = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _logger = logger ?? Log.Logger;
        MonitorTab = monitor ?? throw new ArgumentNullException(nameof(monitor));
        SessionsTab = sessions ?? throw new ArgumentNullException(nameof(sessions));
        FleetTab = fleet ?? throw new ArgumentNullException(nameof(fleet));
        CartographyTab = cartography ?? throw new ArgumentNullException(nameof(cartography));
        SettingsTab = settings ?? throw new ArgumentNullException(nameof(settings));
        _selectedTabIndex = initialTabIndex;
        _connection.ConnectionChanged += OnConnectionChanged;
    }

    /// <summary>The Monitor &amp; Savings tab.</summary>
    public MonitorViewModel MonitorTab { get; }

    /// <summary>The Agents &amp; Sessions tab (task #124: per-agent token usage &amp; cost).</summary>
    public AgentSessionsViewModel SessionsTab { get; }

    /// <summary>The Fleet &amp; Cloud Targets tab.</summary>
    public FleetTargetsViewModel FleetTab { get; }

    /// <summary>The Model Cartography &amp; Preload tab.</summary>
    public CartographyViewModel CartographyTab { get; }

    /// <summary>The Settings &amp; API Keys tab.</summary>
    public SettingsViewModel SettingsTab { get; }

    /// <summary>The connection bar daemon state (task #173) — the single source of truth
    /// for the status text and the status-dot brush (green/amber/crimson).</summary>
    [ObservableProperty]
    private DaemonStatus _daemonStatus = DaemonStatus.Connecting;

    /// <summary>The connection bar status text
    /// ("Running" / "Stopped" / "Port Conflict" / "Remote" / "Disconnected").</summary>
    [ObservableProperty]
    private string _statusText = "Connecting\u2026";

    /// <summary>The connection bar detail (PID, version, uptime, bind address, or the
    /// port-conflict / key-locked hint).</summary>
    [ObservableProperty]
    private string _statusDetail = string.Empty;

    /// <summary>Whether the port is foreign-owned (Start disabled — the launcher never
    /// launches against or kills a foreign port owner).</summary>
    [ObservableProperty]
    private bool _isPortConflict;

    /// <summary>Whether a daemon/connect command is in flight (busy guard).</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>Whether the local router daemon is currently running (drives the
    /// Start/Stop button visibility in the header control cluster).</summary>
    [ObservableProperty]
    private bool _isDaemonRunning;

    /// <summary>Whether the active profile is Local (daemon management enabled).</summary>
    public bool IsLocalMode => _connection.Profile.Mode == RouterConnectionMode.Local;

    /// <summary>Header cluster: the Start button is visible only in local mode while the
    /// daemon is NOT running.</summary>
    public bool ShowStartButton => IsLocalMode && !IsDaemonRunning;

    /// <summary>Header cluster: the Stop button is visible only in local mode while the
    /// daemon IS running.</summary>
    public bool ShowStopButton => IsLocalMode && IsDaemonRunning;

    /// <summary>
    /// Raised by the source-generated <c>OnIsDaemonRunningChanged</c> hook and by
    /// <c>IsLocalModeChanged()</c> (connection switches) — the two inputs of the derived
    /// visibility flags.
    /// </summary>
    private void RaiseButtonVisibility()
    {
        OnPropertyChanged(nameof(ShowStartButton));
        OnPropertyChanged(nameof(ShowStopButton));
    }

    partial void OnIsDaemonRunningChanged(bool value) => RaiseButtonVisibility();

    /// <summary>The connection base URL (bind address) of the active profile.</summary>
    public string BaseUrl => _connection.Profile.BaseUrl.ToString();

    /// <summary>The remote-connect form: the router URL (absolute http(s)).</summary>
    [ObservableProperty]
    private string _remoteUrl = string.Empty;

    /// <summary>The remote-connect form: the API key (held in MEMORY FOR THE SESSION ONLY —
    /// never persisted to disk).</summary>
    [ObservableProperty]
    private string _remoteApiKey = string.Empty;

    /// <summary>The selected tab index.</summary>
    [ObservableProperty]
    private int _selectedTabIndex;

    // -- Commands --------------------------------------------------------------

    /// <summary>Re-probes the daemon (local) or the router (remote) status.</summary>
    [RelayCommand(CanExecute = nameof(CanRunCommand))]
    private Task RefreshStatusAsync(CancellationToken ct = default)
    {
        return RunGuardedAsync(RefreshStatusCoreAsync, ct);
    }

    /// <summary>
    /// Starts the daemon (local only; idempotent). Foreign-owned port → Port Conflict state
    /// (the launcher refuses); missing executable / start timeout → detail text.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStartDaemon))]
    private async Task StartDaemonAsync(CancellationToken ct = default)
    {
        await RunGuardedAsync(async token =>
        {
            _logger.Information("Daemon start requested");
            try
            {
                var status = await _connection.DaemonLauncher!.StartAsync(token).ConfigureAwait(false);
                _logger.Information("Daemon start → {State}", status.State.ToString());
                ApplyDaemonStatus(status);
            }
            catch (RouterDaemonPortOccupiedException ex)
            {
                _logger.Warning(ex, "Daemon start failed: port occupied by a non-router service");
                ApplyForeignPortStatus(ex.Status);
            }
            catch (RouterDaemonExecutableNotFoundException ex)
            {
                _logger.Warning(ex, "Daemon start failed: {Message}", ex.Message);
                ApplyStoppedStatus(ex.Message);
            }
            catch (RouterDaemonStartTimeoutException ex)
            {
                _logger.Warning(ex, "Daemon start failed: {Message}", ex.Message);
                ApplyStoppedStatus(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Daemon start failed: {Message}", ex.Message);
                ApplyStoppedStatus(ex.Message);
            }
        }, ct);
    }

    /// <summary>Stops the daemon gracefully (local only).</summary>
    [RelayCommand(CanExecute = nameof(CanManageDaemon))]
    private async Task StopDaemonAsync(CancellationToken ct = default)
    {
        await RunGuardedAsync(async token =>
        {
            _logger.Information("Daemon stop requested");
            try
            {
                var status = await _connection.DaemonLauncher!.StopAsync(token).ConfigureAwait(false);
                _logger.Information("Daemon stop → {State}", status.State.ToString());
                ApplyDaemonStatus(status);
            }
            catch (RouterDaemonException ex)
            {
                _logger.Warning(ex, "Daemon stop failed: {Message}", ex.Message);
                ApplyStoppedStatus(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Daemon stop failed: {Message}", ex.Message);
                ApplyStoppedStatus(ex.Message);
            }
        }, ct);
    }

    /// <summary>Restarts the daemon (local only): sequential <c>StopAsync</c> →
    /// <c>StartAsync</c>, busy-guarded.</summary>
    [RelayCommand(CanExecute = nameof(CanManageDaemon))]
    private async Task RestartDaemonAsync(CancellationToken ct = default)
    {
        await RunGuardedAsync(async token =>
        {
            _logger.Information("Daemon restart requested");
            try
            {
                var launcher = _connection.DaemonLauncher!;
                await launcher.StopAsync(token).ConfigureAwait(false);
                var status = await launcher.StartAsync(token).ConfigureAwait(false);
                _logger.Information("Daemon restart → {State}", status.State.ToString());
                ApplyDaemonStatus(status);
            }
            catch (RouterDaemonPortOccupiedException ex)
            {
                _logger.Warning(ex, "Daemon restart failed: port occupied by a non-router service");
                ApplyForeignPortStatus(ex.Status);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Daemon restart failed: {Message}", ex.Message);
                ApplyStoppedStatus(ex.Message);
            }
        }, ct);
    }

    /// <summary>Switches back to the local connection (daemon URL + key-reader auth) and
    /// auto-starts the daemon when stopped.</summary>
    [RelayCommand(CanExecute = nameof(CanRunCommand))]
    private async Task ConnectLocalAsync(CancellationToken ct = default)
    {
        await RunGuardedAsync(async token =>
        {
            _logger.Information("Connecting to local daemon");
            _suppressConnectionChangedRefresh = true;
            try
            {
                await _connection
                    .SwitchConnectionAsync(AppConnectionService.LocalProfile(), token).ConfigureAwait(false);
            }
            finally
            {
                _suppressConnectionChangedRefresh = false;
            }

            IsLocalModeChanged();
            await LocalInitializeAsync(token).ConfigureAwait(false);
            await SettingsTab.RefreshAsync(token).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// Switches to a remote LAN router (URL + API key, validated; the key is kept in memory
    /// for the session only). Daemon management is disabled in remote mode.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunCommand))]
    private async Task ConnectRemoteAsync(CancellationToken ct = default)
    {
        if (!Uri.TryCreate(RemoteUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusDetail = "The remote URL must be an absolute http(s) URI.";
            return;
        }

        if (string.IsNullOrWhiteSpace(RemoteApiKey))
        {
            StatusDetail = "An API key is required for remote connections.";
            return;
        }

        await RunGuardedAsync(async token =>
        {
            // Task #159: the key value NEVER reaches the log directly — SecretsMasker only (AC7).
            _logger.Information(
                "Connecting to remote router at {BaseUrl} (API key: {ApiKey})",
                uri, SecretsMasker.Mask(RemoteApiKey));
            _suppressConnectionChangedRefresh = true;
            try
            {
                await _connection
                    .SwitchConnectionAsync(
                        new RouterConnectionProfile(RouterConnectionMode.Remote, uri, RemoteApiKey), token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _suppressConnectionChangedRefresh = false;
            }

            IsLocalModeChanged();
            await ProbeRemoteAsync(token).ConfigureAwait(false);
            await SettingsTab.RefreshAsync(token).ConfigureAwait(false);
        }, ct);
    }

    // -- Lifecycle -------------------------------------------------------------

    /// <summary>
    /// Window-open lifecycle (local): <c>EnsureRunningAsync</c> EXACTLY ONCE (auto-start; a
    /// foreign port is returned, never thrown) then the status application. Then the tabs
    /// start polling and the Settings tab loads on demand.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        IsBusy = true;
        SetStatus(DaemonStatus.Connecting, "Checking local router daemon\u2026");
        RaiseCommandAvailability();
        try
        {
            if (IsLocalMode)
            {
                await LocalInitializeAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await ProbeRemoteAsync(ct).ConfigureAwait(false);
            }

            var monitorTask = MonitorTab.StartPollingAsync(ct);
            var sessionsTask = SessionsTab.StartPollingAsync(ct);
            var fleetTask = FleetTab.StartPollingAsync(ct);
            var cartographyTask = CartographyTab.StartPollingAsync(ct);
            var settingsTask = SettingsTab.RefreshAsync(ct);
            await Task.WhenAll(monitorTask, sessionsTask, fleetTask, cartographyTask, settingsTask).ConfigureAwait(false);
            StartStatusPolling();
        }
        finally
        {
            IsBusy = false;
            RaiseCommandAvailability();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? statusPollCts;
        Task? statusPollTask;
        lock (_statusPollGate)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            statusPollCts = _statusPollCts;
            _statusPollCts = null;
            statusPollTask = _statusPollTask;
            _statusPollTask = null;
        }

        _connection.ConnectionChanged -= OnConnectionChanged;

        if (statusPollCts is not null)
        {
            await statusPollCts.CancelAsync().ConfigureAwait(false);
        }

        if (statusPollTask is not null)
        {
            try
            {
                await statusPollTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        statusPollCts?.Dispose();
        _connection.Dispose();
        await MonitorTab.DisposeAsync().ConfigureAwait(false);
        await SessionsTab.DisposeAsync().ConfigureAwait(false);
        await FleetTab.DisposeAsync().ConfigureAwait(false);
        await CartographyTab.DisposeAsync().ConfigureAwait(false);
        await SettingsTab.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private void StartStatusPolling()
    {
        lock (_statusPollGate)
        {
            if (Volatile.Read(ref _disposed) || _statusPollCts is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _statusPollCts = cts;
            _statusPollTask = PollStatusLoopAsync(cts.Token);
        }
    }

    private async Task PollStatusLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _disposed) || ct.IsCancellationRequested)
                {
                    break;
                }

                await RefreshStatusAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    // -- Internals ---------------------------------------------------------------

    /// <summary>
    /// The manual refresh: a pure PROBE (local: <c>GetStatusAsync</c> — a stopped daemon stays
    /// stopped; only startup / ConnectLocal auto-start via <c>EnsureRunningAsync</c>).
    /// </summary>
    private async Task RefreshStatusCoreAsync(CancellationToken ct)
    {
        if (IsLocalMode)
        {
            try
            {
                var launcher = _connection.DaemonLauncher
                    ?? throw new InvalidOperationException("No daemon launcher for the local profile.");
                var status = await launcher.GetStatusAsync(ct).ConfigureAwait(false);
                ApplyDaemonStatus(status);
            }
            catch (RouterDaemonException ex)
            {
                ApplyStoppedStatus(ex.Message);
            }
            catch (Exception ex)
            {
                SetStatus(DaemonStatus.Disconnected, ex.Message);
                IsDaemonRunning = false;
                RaiseCommandAvailability();
            }
        }
        else
        {
            await ProbeRemoteAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The local startup path: <c>EnsureRunningAsync</c> (auto-start; never throws
    /// on a foreign port) then status application.</summary>
    private async Task LocalInitializeAsync(CancellationToken ct)
    {
        try
        {
            var launcher = _connection.DaemonLauncher
                ?? throw new InvalidOperationException("No daemon launcher for the local profile.");
            var status = await launcher.EnsureRunningAsync(ct).ConfigureAwait(false);
            ApplyDaemonStatus(status);
        }
        catch (RouterDaemonException ex)
        {
            ApplyStoppedStatus(ex.Message);
        }
        catch (Exception ex)
        {
            SetStatus(DaemonStatus.Disconnected, ex.Message);
            IsDaemonRunning = false;
            RaiseCommandAvailability();
        }
    }

    /// <summary>The remote probe: 200 → version/PID/uptime; 401 → key-locked hint; anything
    /// else → Disconnected.</summary>
    private async Task ProbeRemoteAsync(CancellationToken ct)
    {
        try
        {
            var info = await _connection.Client.GetInfoAsync(ct).ConfigureAwait(false);
            IsPortConflict = false;
            IsDaemonRunning = false;
            SetStatus(DaemonStatus.Remote, BuildRemoteDetail(info));
            RaiseCommandAvailability();
        }
        catch (OllamaRouterApiException ex) when (
            ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            IsPortConflict = false;
            IsDaemonRunning = false;
            SetStatus(
                DaemonStatus.Remote,
                "The router is key-locked and rejected the configured key — enter a valid API " +
                $"key (connect → remote) at {BaseUrl}.");
            RaiseCommandAvailability();
        }
        catch (Exception ex)
        {
            IsPortConflict = false;
            IsDaemonRunning = false;
            SetStatus(DaemonStatus.Disconnected, ex.Message);
            RaiseCommandAvailability();
        }
    }

    private void ApplyDaemonStatus(RouterDaemonStatus status)
    {
        LogDaemonStateTransition(status.State, status.Detail);

        switch (status.State)
        {
            case RouterDaemonState.Running:
                IsPortConflict = false;
                IsDaemonRunning = true;
                SetStatus(DaemonStatus.Running, BuildLocalDetail(status.Info));
                break;
            case RouterDaemonState.Stopped:
                IsPortConflict = false;
                IsDaemonRunning = false;
                SetStatus(
                    DaemonStatus.Stopped,
                    string.IsNullOrWhiteSpace(status.Detail)
                        ? $"The daemon is not running at {BaseUrl}."
                        : $"The daemon is not running at {BaseUrl} ({status.Detail}).");
                break;
            default: // PortOccupiedByOtherService
                ApplyForeignPortStatus(status);
                break;
        }

        RaiseCommandAvailability();
    }

    /// <summary>
    /// Task #159 — the observed <see cref="RouterDaemonState"/> transition gate (D8, the same
    /// pattern as the wizard step-2/4 poll gates): logs each state CHANGE exactly once
    /// (null = first observation) and stays silent while the state is unchanged — the
    /// 2–3 s probes never spam. The detail is appended only for a non-Running target state.
    /// </summary>
    private void LogDaemonStateTransition(RouterDaemonState state, string? detail)
    {
        if (_lastDaemonState is { } last && last == state)
        {
            return;
        }

        var from = _lastDaemonState?.ToString() ?? "unknown";
        if (state != RouterDaemonState.Running && !string.IsNullOrWhiteSpace(detail))
        {
            _logger.Information("Router daemon state: {From} → {To} ({Detail})", from, state.ToString(), detail);
        }
        else
        {
            _logger.Information("Router daemon state: {From} → {To}", from, state.ToString());
        }

        _lastDaemonState = state;
    }

    private void ApplyForeignPortStatus(RouterDaemonStatus status)
    {
        LogDaemonStateTransition(status.State, status.Detail);
        IsPortConflict = true;
        IsDaemonRunning = false;
        var detail = string.IsNullOrWhiteSpace(status.Detail) ? "port occupied" : status.Detail;
        SetStatus(
            DaemonStatus.PortConflict,
            $"{BaseUrl}: {detail} — a NON-router service owns this port. The launcher never " +
            "launches against or kills a foreign port owner; move the raw 'ollama' off " +
            ":11434 (or connect to the router via its actual URL → remote).");
        RaiseCommandAvailability();
    }

    private void ApplyStoppedStatus(string message)
    {
        IsPortConflict = false;
        IsDaemonRunning = false;
        SetStatus(DaemonStatus.Stopped, message);
        RaiseCommandAvailability();
    }

    private string BuildLocalDetail(RouterInfoResponse? info)
    {
        var parts = new List<string>();
        if (info is not null)
        {
            if (info.ProcessId > 0)
            {
                parts.Add($"PID {info.ProcessId}");
            }

            if (!string.IsNullOrWhiteSpace(info.Version))
            {
                parts.Add($"v{info.Version}");
            }

            if (info.UptimeSeconds > 0)
            {
                parts.Add($"uptime {FormatUptime(info.UptimeSeconds)}");
            }
        }

        parts.Add($"bind {BaseUrl}");
        return string.Join(" · ", parts);
    }

    private string BuildRemoteDetail(RouterInfoResponse info)
    {
        var parts = new List<string>();
        if (info.ProcessId > 0)
        {
            parts.Add($"PID {info.ProcessId}");
        }

        if (!string.IsNullOrWhiteSpace(info.Version))
        {
            parts.Add($"v{info.Version}");
        }

        if (info.UptimeSeconds > 0)
        {
            parts.Add($"uptime {FormatUptime(info.UptimeSeconds)}");
        }

        parts.Add($"remote {BaseUrl}");
        return string.Join(" · ", parts);
    }

    private string FormatUptime(double seconds)
    {
        var timeSpan = TimeSpan.FromSeconds(seconds);
        if (timeSpan.TotalHours >= 1)
        {
            return $"{(int)timeSpan.TotalHours}h {(int)timeSpan.TotalMinutes % 60}m";
        }

        if (timeSpan.TotalMinutes >= 1)
        {
            return $"{(int)timeSpan.TotalMinutes}m {timeSpan.Seconds}s";
        }

        return $"{timeSpan.Seconds}s";
    }

    private bool CanRunCommand() => !IsBusy;

    private bool CanManageDaemon() => IsLocalMode && !IsBusy;

    private bool CanStartDaemon() => IsLocalMode && !IsPortConflict && !IsBusy;

    private void IsLocalModeChanged()
    {
        OnPropertyChanged(nameof(IsLocalMode));
        OnPropertyChanged(nameof(BaseUrl));
        RaiseCommandAvailability();
        RaiseButtonVisibility();
    }

    private void RaiseCommandAvailability()
    {
        void Notify()
        {
            RefreshStatusCommand.NotifyCanExecuteChanged();
            StartDaemonCommand.NotifyCanExecuteChanged();
            StopDaemonCommand.NotifyCanExecuteChanged();
            RestartDaemonCommand.NotifyCanExecuteChanged();
            ConnectLocalCommand.NotifyCanExecuteChanged();
            ConnectRemoteCommand.NotifyCanExecuteChanged();
        }

        // Task #173: marshal through the shared UI-thread helper (Avalonia's Button
        // CanExecuteChanged handler runs on the CALLING thread — an unguarded
        // NotifyCanExecuteChanged from a pool thread throws cross-thread).
        AppUiThread.InvokeOrPost(Notify);
    }

    /// <summary>Sets the connection-bar state atomically (task #173): status kind → derived
    /// status text + detail in a single mutation point.</summary>
    private void SetStatus(DaemonStatus status, string detail)
    {
        DaemonStatus = status;
        StatusText = status switch
        {
            DaemonStatus.Running => "Running",
            DaemonStatus.Remote => "Remote",
            DaemonStatus.PortConflict => "Port Conflict",
            DaemonStatus.Stopped => "Stopped",
            DaemonStatus.Disconnected => "Disconnected",
            _ => "Connecting\u2026", // Connecting
        };
        StatusDetail = detail;
    }

    /// <summary>
    /// Single-flight command execution: overlapping command invocations QUEUE (never overlap),
    /// so an explicit refresh after a connection switch is always deterministic.
    /// </summary>
    private async Task RunGuardedAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        try
        {
            await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return; // The view model was disposed while the command was queued.
        }

        try
        {
            if (Volatile.Read(ref _disposed))
            {
                return; // The view model was disposed while the command was queued.
            }

            IsBusy = true;
            RaiseCommandAvailability();
            await action(ct).ConfigureAwait(false);
        }
        finally
        {
            IsBusy = false;
            RaiseCommandAvailability();
            try
            {
                _commandGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposed concurrently.
            }
        }
    }

    private void OnConnectionChanged()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Views.TargetLocationVisuals.Clear();
        SettingsTab.ResetForConnectionSwitch();
        IsLocalModeChanged();
        SetStatus(DaemonStatus.Connecting, string.Empty);
        IsDaemonRunning = false;
        RaiseCommandAvailability();
        if (!_suppressConnectionChangedRefresh)
        {
            _ = RefreshStatusAsync(CancellationToken.None);
            _ = SettingsTab.RefreshAsync(CancellationToken.None);
        }
    }
}
