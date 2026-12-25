using System.Net;
using OllamaRouter.App.Connection;
using OllamaRouter.App.ViewModels;
using OllamaRouter.Client;
using OllamaRouter.Client.Process;
using OllamaRouter.Endpoints;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Cartography;
using OllamaRouter.Endpoints.RouterApi.Config;
using OllamaRouter.Endpoints.RouterApi.Fleet;
using OllamaRouter.Endpoints.RouterApi.Info;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Endpoints.RouterApi.Preload;
using OllamaRouter.Endpoints.RouterApi.Recommendations;
using OllamaRouter.Endpoints.RouterApi.SessionAffinity;
using OllamaRouter.Endpoints.RouterApi.Sessions;
using OllamaRouter.Endpoints.RouterApi.Targets;
using OllamaRouter.Endpoints.RouterApi.Vram;
using OllamaRouter.Endpoints.RouterApi.Wallets;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Recommendations;
using Pmad.LocalApi.Security;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 4 regression tests for <see cref="MainWindowViewModel"/>,
/// <see cref="RouterTabViewModel"/>, and <see cref="AppConnectionService"/>
/// (bugs A4, A10, A11, A14, A15, and A23).
/// </summary>
public sealed class Stream4MainWindowAndConnectionTests : IAsyncLifetime
{
    private readonly FakeRouterApiClient _client = new();
    private readonly FakeDaemonLauncher _launcher = new();
    private readonly AppConnectionHarness _harness;
    private MainWindowViewModel? _viewModel;

    public Stream4MainWindowAndConnectionTests()
    {
        _harness = new AppConnectionHarness(new FakeDefaultKeyReader(), () => _client, () => _launcher);
    }

    private static Task GatedDelay(TimeSpan span, CancellationToken ct) =>
        new Task(static () => { }, ct);

    [Fact]
    public async Task A4_ConnectRemoteCommand_RefreshesSettingsTab_AndClearsStaleKeyPanels()
    {
        SettingsViewModelTests.SeedConfig(_client);
        var vm = CreateViewModel();
        await vm.StartAsync();

        vm.SettingsTab.CreateKeyName = "temp-key";
        await vm.SettingsTab.CreateKeyCommand.ExecuteAsync(null);
        await vm.SettingsTab.RotateDefaultKeyCommand.ExecuteAsync(null);
        Assert.True(vm.SettingsTab.IsCreatedKeyPanelVisible);
        Assert.True(vm.SettingsTab.IsRotatedKeyPanelVisible);

        var configCallsBefore = _client.Calls.Count(c => c == nameof(IOllamaRouterApiClient.GetConfigAsync));
        var keyCallsBefore = _client.Calls.Count(c => c == nameof(IOllamaRouterApiClient.GetApiKeysAsync));

        vm.RemoteUrl = "http://192.168.1.50:11434";
        vm.RemoteApiKey = "remote-key";
        _client.InfoResponse = FakeDaemonLauncher.RunningStatus(99, "1.0.0", 12).Info!;
        await vm.ConnectRemoteCommand.ExecuteAsync(null);

        Assert.Null(vm.SettingsTab.CreatedKey);
        Assert.False(vm.SettingsTab.IsCreatedKeyPanelVisible);
        Assert.Null(vm.SettingsTab.RotatedKey);
        Assert.False(vm.SettingsTab.IsRotatedKeyPanelVisible);
        Assert.True(_client.Calls.Count(c => c == nameof(IOllamaRouterApiClient.GetConfigAsync)) > configCallsBefore);
        Assert.True(_client.Calls.Count(c => c == nameof(IOllamaRouterApiClient.GetApiKeysAsync)) > keyCallsBefore);
    }

    [Fact]
    public async Task A23_ConnectRemoteCommand_ProbesRemoteStatusExactlyOnce()
    {
        var vm = CreateViewModel();
        await vm.StartAsync();
        _client.Calls.Clear();

        vm.RemoteUrl = "http://192.168.1.50:11434";
        vm.RemoteApiKey = "remote-key";
        _client.InfoResponse = FakeDaemonLauncher.RunningStatus(99, "1.0.0", 12).Info!;
        await vm.ConnectRemoteCommand.ExecuteAsync(null);

        // Sentinel refresh: drains any fire-and-forget RefreshStatusAsync queued by
        // OnConnectionChanged through _commandGate before we inspect the count.
        // Expect 1 (connect) + 1 (sentinel) = 2; the double-probe bug issues 3.
        await vm.RefreshStatusCommand.ExecuteAsync(null);

        var infoCalls = _client.Calls.Count(c => c == nameof(IOllamaRouterApiClient.GetInfoAsync));
        Assert.Equal(2, infoCalls);
    }

    [Fact]
    public async Task A11_ConnectRemoteCommand_NotifiesIsLocalModeAndBaseUrl()
    {
        var vm = CreateViewModel();
        await vm.StartAsync();

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.RemoteUrl = "http://192.168.1.50:11434";
        vm.RemoteApiKey = "remote-key";
        _client.InfoResponse = FakeDaemonLauncher.RunningStatus(99, "1.0.0", 12).Info!;
        await vm.ConnectRemoteCommand.ExecuteAsync(null);

        Assert.Contains(nameof(MainWindowViewModel.IsLocalMode), changed);
        Assert.Contains(nameof(MainWindowViewModel.BaseUrl), changed);
    }

    [Fact]
    public async Task A10_MainWindowViewModel_DisposeAsync_WhileCommandInFlight_DoesNotThrow()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RouterDaemonStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingLauncher = new BlockingStatusLauncher(entered, release.Task);

        using var connection = new AppConnectionService(
            new FakeDefaultKeyReader(),
            initial: null,
            clientFactory: (_, _, _) => _client,
            launcherFactory: (_, _) => blockingLauncher);
        var vm = new MainWindowViewModel(
            connection,
            new MonitorViewModel(() => _client, GatedDelay),
            new AgentSessionsViewModel(() => _client, GatedDelay),
            new FleetTargetsViewModel(() => _client, GatedDelay),
            new CartographyViewModel(() => _client, GatedDelay),
            new SettingsViewModel(() => _client, GatedDelay));

        var refreshTask = vm.RefreshStatusCommand.ExecuteAsync(null);
        await entered.Task;

        await vm.DisposeAsync();
        release.SetResult(FakeDaemonLauncher.RunningStatus());

        var ex = await Record.ExceptionAsync(() => refreshTask);
        Assert.Null(ex);
    }

    [Fact]
    public async Task A10_RouterTabViewModel_DisposeAsync_WhileRefreshInFlight_DoesNotThrow()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingClient = new DelegatingRouterApiClient(_client)
        {
            OnGetMonitorState = async ct =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return _client.MonitorState;
            },
        };

        var tab = new MonitorViewModel(() => blockingClient, GatedDelay);
        var refreshTask = tab.RefreshAsync();
        await entered.Task;

        await tab.DisposeAsync();
        release.SetResult();

        var ex = await Record.ExceptionAsync(() => refreshTask);
        Assert.Null(ex);
    }

    [Fact]
    public async Task A14_MainWindowViewModel_DisposeAsync_DisposesConnectionService()
    {
        var spy = new SpyAppConnectionService(_harness.Service);
        var vm = new MainWindowViewModel(
            spy,
            new MonitorViewModel(() => _client, GatedDelay),
            new AgentSessionsViewModel(() => _client, GatedDelay),
            new FleetTargetsViewModel(() => _client, GatedDelay),
            new CartographyViewModel(() => _client, GatedDelay),
            new SettingsViewModel(() => _client, GatedDelay));

        await vm.DisposeAsync();

        Assert.Equal(1, spy.DisposeCount);
    }

    [Fact]
    public async Task A15_AppConnectionService_SwitchConnectionAsync_DisposesOldClientOnlyAfterSwap()
    {
        var created = new List<FakeRouterApiClient>();
        AppConnectionService? service = null;
        bool? oldClientDisposedDuringFactory = null;
        IOllamaRouterApiClient? observedClientDuringFactory = null;

        service = new AppConnectionService(
            new FakeDefaultKeyReader(),
            initial: null,
            clientFactory: (_, _, _) =>
            {
                if (created.Count > 0)
                {
                    oldClientDisposedDuringFactory = created[0].Disposed;
                    observedClientDuringFactory = service!.GetClient();
                }

                var next = new FakeRouterApiClient();
                created.Add(next);
                return next;
            },
            launcherFactory: (_, _) => new FakeDaemonLauncher());

        try
        {
            var first = created[0];
            bool? firstDisposedInEvent = null;
            IOllamaRouterApiClient? activeInEvent = null;
            service.ConnectionChanged += () =>
            {
                firstDisposedInEvent = first.Disposed;
                activeInEvent = service.GetClient();
            };

            await service.SwitchConnectionAsync(new RouterConnectionProfile(
                RouterConnectionMode.Remote, new Uri("http://192.168.1.50:11434/"), "key"));

            Assert.False(oldClientDisposedDuringFactory);
            Assert.NotNull(observedClientDuringFactory);
            Assert.Same(first, observedClientDuringFactory);
            Assert.NotNull(activeInEvent);
            Assert.Same(created[1], activeInEvent);
            Assert.True(firstDisposedInEvent);
            Assert.True(first.Disposed);
        }
        finally
        {
            service.Dispose();
        }
    }

    private MainWindowViewModel CreateViewModel()
    {
        _viewModel = new MainWindowViewModel(
            _harness.Service,
            new MonitorViewModel(() => _client, GatedDelay),
            new AgentSessionsViewModel(() => _client, GatedDelay),
            new FleetTargetsViewModel(() => _client, GatedDelay),
            new CartographyViewModel(() => _client, GatedDelay),
            new SettingsViewModel(() => _client, GatedDelay));
        return _viewModel;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_viewModel is not null)
        {
            await _viewModel.DisposeAsync();
        }

        _harness.Dispose();
    }

    private sealed class BlockingStatusLauncher(
        TaskCompletionSource entered,
        Task<RouterDaemonStatus> releaseTask) : IOllamaRouterDaemonLauncher
    {
        public Task<RouterDaemonStatus> GetStatusAsync(CancellationToken ct = default)
        {
            entered.TrySetResult();
            return releaseTask;
        }

        public Task<RouterDaemonStatus> EnsureRunningAsync(CancellationToken ct = default) =>
            Task.FromResult(FakeDaemonLauncher.RunningStatus());

        public Task<RouterDaemonStatus> StartAsync(CancellationToken ct = default) =>
            Task.FromResult(FakeDaemonLauncher.RunningStatus());

        public Task<RouterDaemonStatus> StopAsync(CancellationToken ct = default) =>
            Task.FromResult(new RouterDaemonStatus(RouterDaemonState.Stopped, null, null));
    }

    private sealed class SpyAppConnectionService(IAppConnectionService inner) : IAppConnectionService
    {
        public int DisposeCount { get; private set; }

        public RouterConnectionProfile Profile => inner.Profile;
        public IOllamaRouterApiClient Client => inner.Client;
        public IDefaultKeyReader? KeyReader => inner.KeyReader;
        public IOllamaRouterDaemonLauncher? DaemonLauncher => inner.DaemonLauncher;
        public Func<IOllamaRouterApiClient> GetClient => inner.GetClient;

        public event Action? ConnectionChanged
        {
            add => inner.ConnectionChanged += value;
            remove => inner.ConnectionChanged -= value;
        }

        public Task SwitchConnectionAsync(RouterConnectionProfile profile, CancellationToken ct = default) =>
            inner.SwitchConnectionAsync(profile, ct);

        public void Dispose() => DisposeCount++;
    }
}

/// <summary>
/// Minimal delegating wrapper around <see cref="FakeRouterApiClient"/> so Stream 4 tests can
/// intercept specific calls without modifying the shared fake.
/// </summary>
internal sealed class DelegatingRouterApiClient(IOllamaRouterApiClient inner) : IOllamaRouterApiClient
{
    public Func<CancellationToken, Task<MonitorStateResponse>>? OnGetMonitorState { get; init; }
    public Func<CancellationToken, Task<RouterFleetResponse>>? OnGetFleet { get; init; }
    public Func<CancellationToken, Task<RouterSessionUsageListResponse>>? OnGetSessions { get; init; }
    public Func<CancellationToken, Task<RouterWalletListResponse>>? OnGetWallets { get; init; }
    public Func<int?, CancellationToken, Task<RouterAgentUsageListResponse>>? OnGetAgents { get; init; }
    public Func<string, UpdateTargetRequest, CancellationToken, Task<UpdateTargetResponse>>? OnUpdateTarget { get; init; }

    public Task<RouterInfoResponse> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);
    public Task<RouterShutdownResponse> ShutdownAsync(CancellationToken ct = default) => inner.ShutdownAsync(ct);
    public Task<MonitorStateResponse> GetMonitorStateAsync(CancellationToken ct = default) =>
        OnGetMonitorState is not null ? OnGetMonitorState(ct) : inner.GetMonitorStateAsync(ct);
    public Task<IReadOnlyDictionary<string, bool>> UpdateTargetAvailabilityAsync(IReadOnlyDictionary<string, bool> flags, CancellationToken ct = default) =>
        inner.UpdateTargetAvailabilityAsync(flags, ct);
    public Task<RouterFleetResponse> GetFleetAsync(CancellationToken ct = default) =>
        OnGetFleet is not null ? OnGetFleet(ct) : inner.GetFleetAsync(ct);
    public Task<RouterFleetHardwareResponse> GetFleetHardwareAsync(CancellationToken ct = default) => inner.GetFleetHardwareAsync(ct);
    public Task<NodeHardwareProfile> UpdateTargetHardwareAsync(string target, NodeHardwareProfile profile, CancellationToken ct = default) =>
        inner.UpdateTargetHardwareAsync(target, profile, ct);
    public Task<NodeHardwareProfile> ProbeTargetHardwareAsync(string target, CancellationToken ct = default) =>
        inner.ProbeTargetHardwareAsync(target, ct);
    public Task<RouterCartographyResponse> GetCartographyAsync(CancellationToken ct = default) => inner.GetCartographyAsync(ct);
    public Task<RouterModelsResponse> GetModelsAsync(CancellationToken ct = default) => inner.GetModelsAsync(ct);
    public Task<RouterCloudModelsResponse> GetCloudModelsAsync(CancellationToken ct = default) => inner.GetCloudModelsAsync(ct);
    public Task<RouterModelDetailResponse> GetModelDetailAsync(string modelName, CancellationToken ct = default) => inner.GetModelDetailAsync(modelName, ct);
    public Task<OllamaRouterModelPullResult> PullModelAsync(string model, string? target = null, int? aliasContext = null, IProgress<OllamaRouterModelPullProgress>? progress = null, CancellationToken ct = default, bool? useMmap = null) =>
        inner.PullModelAsync(model, target, aliasContext, progress, ct, useMmap);
    public Task<RouterModelPreloadResponse> PreloadModelAsync(string modelName, RouterModelPreloadRequest? request, CancellationToken ct = default) =>
        inner.PreloadModelAsync(modelName, request, ct);
    public Task<RouterModelUninstallResponse> UninstallModelAsync(string model, IReadOnlyList<string> targets, CancellationToken ct = default) =>
        inner.UninstallModelAsync(model, targets, ct);
    public Task<RouterModelPreloadResponse> PreviewPreloadAsync(string model, int? keepAliveSeconds, int? contextIntentTokens, string? target, CancellationToken ct = default) =>
        inner.PreviewPreloadAsync(model, keepAliveSeconds, contextIntentTokens, target, ct);
    public Task<RouterVramReclaimResponse> ReclaimVramAsync(RouterVramReclaimRequest? request, CancellationToken ct = default) =>
        inner.ReclaimVramAsync(request, ct);
    public Task<RouterConfigResponse> GetConfigAsync(CancellationToken ct = default) => inner.GetConfigAsync(ct);
    public Task<UpdateRouterConfigResponse> UpdateConfigAsync(UpdateRouterConfigRequest request, CancellationToken ct = default) =>
        inner.UpdateConfigAsync(request, ct);
    public Task<AddTargetResponse> AddTargetAsync(AddTargetRequest request, CancellationToken ct = default) => inner.AddTargetAsync(request, ct);
    public Task<UpdateTargetResponse> UpdateTargetAsync(string name, UpdateTargetRequest request, CancellationToken ct = default) =>
        OnUpdateTarget is not null ? OnUpdateTarget(name, request, ct) : inner.UpdateTargetAsync(name, request, ct);
    public Task<DeleteTargetResponse> DeleteTargetAsync(string name, CancellationToken ct = default) => inner.DeleteTargetAsync(name, ct);
    public Task<ResetTargetStreakResponse> ResetTargetStreakAsync(string name, CancellationToken ct = default) => inner.ResetTargetStreakAsync(name, ct);
    public Task<ResetFleetStreaksResponse> ResetFleetStreaksAsync(CancellationToken ct = default) => inner.ResetFleetStreaksAsync(ct);
    public Task<RouterBenchmarkRunResponse> StartBenchmarkAsync(RouterBenchmarkRequest? request, CancellationToken ct = default) =>
        inner.StartBenchmarkAsync(request, ct);
    public Task<RouterBenchmarkCandidatesResponse> GetBenchmarkCandidatesAsync(CancellationToken ct = default) =>
        inner.GetBenchmarkCandidatesAsync(ct);
    public Task<RouterBenchmarkResultsResponse> GetBenchmarkResultsAsync(CancellationToken ct = default) =>
        inner.GetBenchmarkResultsAsync(ct);
    public Task<RouterBenchmarkClearedResponse> ClearBenchmarkResultsAsync(CancellationToken ct = default) =>
        inner.ClearBenchmarkResultsAsync(ct);
    public Task<RouterSessionUsageListResponse> GetSessionsAsync(CancellationToken ct = default) =>
        OnGetSessions is not null ? OnGetSessions(ct) : inner.GetSessionsAsync(ct);
    public Task<RouterSessionUsageDetailResponse> GetSessionDetailAsync(string sessionId, CancellationToken ct = default) =>
        inner.GetSessionDetailAsync(sessionId, ct);
    public Task<RouterSessionAffinityReleaseResponse> ReleaseSessionAffinityAsync(string sessionId, CancellationToken ct = default) =>
        inner.ReleaseSessionAffinityAsync(sessionId, ct);
    public Task<RouterAgentUsageListResponse> GetAgentsAsync(int? days = null, CancellationToken ct = default) =>
        OnGetAgents is not null ? OnGetAgents(days, ct) : inner.GetAgentsAsync(days, ct);
    public Task<RouterAgentUsageDetailResponse> GetAgentDetailAsync(string agentId, int? days = null, CancellationToken ct = default) =>
        inner.GetAgentDetailAsync(agentId, days, ct);
    public Task<RouterWalletListResponse> GetWalletsAsync(CancellationToken ct = default) =>
        OnGetWallets is not null ? OnGetWallets(ct) : inner.GetWalletsAsync(ct);
    public Task<RouterWalletItem> GetWalletAsync(string agentId, CancellationToken ct = default) =>
        inner.GetWalletAsync(agentId, ct);
    public Task<RouterWalletMutationResponse> SetWalletPolicyAsync(string agentId, SetWalletPolicyRequest request, CancellationToken ct = default) =>
        inner.SetWalletPolicyAsync(agentId, request, ct);
    public Task<RouterWalletMutationResponse> AdjustWalletAsync(string agentId, AdjustWalletRequest request, CancellationToken ct = default) =>
        inner.AdjustWalletAsync(agentId, request, ct);
    public Task<RouterWalletMutationResponse> DeleteWalletPolicyAsync(string agentId, CancellationToken ct = default) =>
        inner.DeleteWalletPolicyAsync(agentId, ct);
    public Task<ApiKeysListResponse> GetApiKeysAsync(CancellationToken ct = default) => inner.GetApiKeysAsync(ct);
    public Task<ApiKeyCreatedResponse> CreateApiKeyAsync(ApiKeyCreateRequest request, CancellationToken ct = default) =>
        inner.CreateApiKeyAsync(request, ct);
    public Task<ApiKeyDeletedResponse> DeleteApiKeyAsync(string name, CancellationToken ct = default) => inner.DeleteApiKeyAsync(name, ct);
    public Task<ApiKeyRotatedResponse> RotateDefaultKeyAsync(CancellationToken ct = default) => inner.RotateDefaultKeyAsync(ct);
    public Task<FleetRecommendations> GetRecommendationsAsync(CancellationToken ct = default) => inner.GetRecommendationsAsync(ct);
    public Task<RouterRecommendationsGeneratedResponse> GenerateRecommendationsAsync(CancellationToken ct = default) =>
        inner.GenerateRecommendationsAsync(ct);
    public Task<RouterRecommendationsAppliedResponse> ApplyRecommendationsAsync(CancellationToken ct = default) =>
        inner.ApplyRecommendationsAsync(ct);
}
