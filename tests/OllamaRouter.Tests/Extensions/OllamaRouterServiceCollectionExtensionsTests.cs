using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Wallets;
using Xunit;

namespace OllamaRouter.Tests.Extensions;

/// <summary>
/// Task #197 — production DI wiring tests for the <c>AddOllamaRouter</c> graph (the options
/// overload on a throw-away state directory): the DI-time <c>TokenEstimator</c> branch
/// selection, the named HTTP clients that materialize their configure + primary-handler
/// delegates on <c>CreateClient</c> (no network I/O at construction), and the wallet
/// singleton registration (lazy — resolving the service never creates <c>wallets.json</c>).
/// </summary>
public class OllamaRouterServiceCollectionExtensionsTests : IDisposable
{
    private readonly string stateDirectory;

    public OllamaRouterServiceCollectionExtensionsTests() =>
        stateDirectory = Directory.CreateTempSubdirectory("OllamaRouterDiWiring-").FullName;

    public void Dispose() => Directory.Delete(stateDirectory, recursive: true);

    [Fact]
    public void AddOllamaRouter_TiktokenBranch_NamedClients_WalletSingleton_AreWired()
    {
        var options = new OllamaRouterOptions
        {
            TokenEstimator = "Tiktoken", // the DI-time branch selector (default: Heuristic)
            TerminalMonitoring = new TerminalMonitoringOptions { Enabled = false }
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaRouter(options, stateDirectory: stateDirectory, enableTui: false);

        // The Tiktoken branch registers the Tiktoken estimator AT REGISTRATION TIME (the
        // singleton is NOT resolved here — engine initialization is out of scope).
        Assert.Contains(services, d =>
            d.ServiceType == typeof(ITokenEstimator) && d.ImplementationType == typeof(TiktokenTokenEstimator));

        using var provider = services.BuildServiceProvider();

        // The named clients run their configure + primary-handler delegates on CreateClient
        // (a pooled-handler wrapper — nothing touches the network at construction).
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using (var cloud = factory.CreateClient("OllamaCloudCatalog"))
        {
            Assert.Equal(TimeSpan.FromSeconds(5), cloud.Timeout);
        }

        using (var pull = factory.CreateClient("ModelPull"))
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, pull.Timeout);
        }

        // Task #197: the wallet singleton resolves from the production graph and is LAZY —
        // constructing it never creates wallets.json (the first adjustment/read does).
        var wallet = provider.GetRequiredService<IAgentWalletService>();
        Assert.IsType<AgentWalletService>(wallet);
        Assert.False(File.Exists(Path.Combine(stateDirectory, "wallets.json")));
    }
}
