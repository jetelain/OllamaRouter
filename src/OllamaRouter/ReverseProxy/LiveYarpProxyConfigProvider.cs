using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using OllamaRouter.Options;
using Yarp.ReverseProxy.Configuration;

namespace OllamaRouter.ReverseProxy;

/// <summary>
/// Dynamic <see cref="IProxyConfigProvider"/> backed by <see cref="IOptionsMonitor{TOptions}"/>
/// so YARP routes and clusters update automatically on configuration reload and after Setup API
/// target mutations without requiring a process restart.
/// </summary>
internal sealed class LiveYarpProxyConfigProvider : IProxyConfigProvider, IDisposable
{
    private readonly object _gate = new();
    private readonly IDisposable? _changeSubscription;
    private volatile SnapshotConfig _config;

    public LiveYarpProxyConfigProvider(IOptionsMonitor<OllamaRouterOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _config = BuildSnapshot(options.CurrentValue);
        _changeSubscription = options.OnChange(Refresh);
    }

    public IProxyConfig GetConfig() => _config;

    internal void Refresh(OllamaRouterOptions options)
    {
        SnapshotConfig previous;
        lock (_gate)
        {
            var next = BuildSnapshot(options);
            previous = _config;
            _config = next;
        }

        previous.SignalChange();
    }

    public void Dispose()
    {
        _changeSubscription?.Dispose();
    }

    private static SnapshotConfig BuildSnapshot(OllamaRouterOptions options)
    {
        var (routes, clusters) = OllamaReverseProxyConfig.Build(options);
        return new SnapshotConfig(routes, clusters);
    }

    private sealed class SnapshotConfig : IProxyConfig
    {
        private readonly CancellationTokenSource _cts = new();

        public SnapshotConfig(
            IReadOnlyList<RouteConfig> routes,
            IReadOnlyList<ClusterConfig> clusters)
        {
            Routes = routes;
            Clusters = clusters;
            ChangeToken = new CancellationChangeToken(_cts.Token);
        }

        public IReadOnlyList<RouteConfig> Routes { get; }
        public IReadOnlyList<ClusterConfig> Clusters { get; }
        public IChangeToken ChangeToken { get; }

        public void SignalChange() => _cts.Cancel();
    }
}
