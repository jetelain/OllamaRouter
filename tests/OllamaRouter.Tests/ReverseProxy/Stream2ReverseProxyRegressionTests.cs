using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OllamaRouter.Configuration;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.ReverseProxy;
using Yarp.ReverseProxy.Configuration;

namespace OllamaRouter.Tests.ReverseProxy;

public sealed class Stream2ReverseProxyRegressionTests : IDisposable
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

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "OllamaRouter";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private (string ContentRoot, string UserConfigPath, string StateDir) CreateLayeredRoot()
    {
        var root = Directory.CreateTempSubdirectory("stream2-yarp-").FullName;
        var stateDir = Directory.CreateTempSubdirectory("stream2-yarp-state-").FullName;
        _tempDirs.Add(root);
        _tempDirs.Add(stateDir);

        File.WriteAllText(Path.Combine(root, "appsettings.json"), """
            {
              "OllamaRouter": {
                "Targets": [
                  { "Name": "Local", "Url": "http://127.0.0.1:11435" }
                ]
              }
            }
            """);

        var configDir = Path.Combine(root, "config");
        Directory.CreateDirectory(configDir);
        var userPath = Path.Combine(configDir, "config.json");
        File.WriteAllText(userPath, """
            {
              "OllamaRouter": {
                "Targets": [
                  { "Name": "Local", "Url": "http://127.0.0.1:11435" }
                ]
              }
            }
            """);

        return (root, userPath, stateDir);
    }

    // ---- R5: Strip inbound Authorization header ----

    [Fact]
    public void R5_Build_StripsInboundAuthorizationHeader()
    {
        var options = new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "Local", Url = "http://127.0.0.1:11435" }]
        };

        var (routes, _) = OllamaReverseProxyConfig.Build(options);
        var route = Assert.Single(routes);

        Assert.NotNull(route.Transforms);
        Assert.Contains(
            route.Transforms!,
            t => t.TryGetValue("RequestHeaderRemove", out var header) &&
                 string.Equals(header, "Authorization", StringComparison.OrdinalIgnoreCase));
    }

    // ---- R5: YARP dynamic topology reload ----

    [Fact]
    public void R5_ProxyConfigProvider_UpdatesRoutesAndClusters_WhenConfigurationReloads()
    {
        var (root, userPath, stateDir) = CreateLayeredRoot();
        var builder = new ConfigurationBuilder()
            .SetBasePath(root)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        Assert.Equal(UserConfigLoadStatus.Loaded, RouterConfigurationSources.AddUserConfiguration(builder, root));
        var configuration = builder.Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(root));
        services.AddOllamaRouter(configuration, stateDirectory: stateDir, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var proxyConfigProvider = provider.GetRequiredService<IProxyConfigProvider>();

        var before = proxyConfigProvider.GetConfig();
        Assert.Single(before.Clusters);
        Assert.Equal("http://127.0.0.1:11435", before.Clusters.Single().Destinations!.Values.Single().Address);

        File.WriteAllText(userPath, """
            {
              "OllamaRouter": {
                "Targets": [
                  { "Name": "Local", "Url": "http://127.0.0.1:22435" },
                  { "Name": "Remote", "Url": "http://192.168.1.50:11434" }
                ]
              }
            }
            """);
        configuration.Reload();

        var after = proxyConfigProvider.GetConfig();
        Assert.True(before.ChangeToken.HasChanged);
        Assert.Equal(2, after.Routes.Count);
        Assert.Equal(2, after.Clusters.Count);
        Assert.Equal(
            "http://127.0.0.1:22435",
            after.Clusters.Single(c => c.ClusterId == "LocalCluster").Destinations!.Values.Single().Address);
        Assert.Equal(
            "http://192.168.1.50:11434",
            after.Clusters.Single(c => c.ClusterId == "RemoteCluster").Destinations!.Values.Single().Address);
    }

    [Fact]
    public async Task R5_ProxyConfigProvider_UpdatesRoutesAndClusters_AfterPersistTargetsAsync()
    {
        var (root, _, stateDir) = CreateLayeredRoot();
        var builder = new ConfigurationBuilder()
            .SetBasePath(root)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        Assert.Equal(UserConfigLoadStatus.Loaded, RouterConfigurationSources.AddUserConfiguration(builder, root));
        var configuration = builder.Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(root));
        services.AddOllamaRouter(configuration, stateDirectory: stateDir, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var proxyConfigProvider = provider.GetRequiredService<IProxyConfigProvider>();
        var persistence = provider.GetRequiredService<IRouterConfigPersistence>();

        var before = proxyConfigProvider.GetConfig();
        Assert.Single(before.Clusters);

        var result = await persistence.PersistTargetsAsync(
        [
            new OllamaTargetOptions { Name = "Local", Url = "http://127.0.0.1:22435", Enabled = true },
            new OllamaTargetOptions { Name = "Remote", Url = "http://192.168.1.50:11434", Enabled = true }
        ]);
        Assert.True(result.Success, result.Error);

        var after = proxyConfigProvider.GetConfig();
        Assert.True(before.ChangeToken.HasChanged);
        Assert.Equal(2, after.Routes.Count);
        Assert.Equal(2, after.Clusters.Count);
        Assert.Contains(after.Clusters, c => c.ClusterId == "RemoteCluster");
        Assert.Equal(
            "http://127.0.0.1:22435",
            after.Clusters.Single(c => c.ClusterId == "LocalCluster").Destinations!.Values.Single().Address);
    }
}
