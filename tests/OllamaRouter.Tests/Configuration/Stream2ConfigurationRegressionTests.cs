using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaRouter.Configuration;
using OllamaRouter.Extensions;
using OllamaRouter.Options;

namespace OllamaRouter.Tests.Configuration;

public sealed class Stream2ConfigurationRegressionTests : IDisposable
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

    private (string ContentRoot, string UserConfigPath, string StateDir) CreateLayeredRoot(
        string factoryJson,
        string userJson)
    {
        var root = Directory.CreateTempSubdirectory("stream2-cfg-").FullName;
        var stateDir = Directory.CreateTempSubdirectory("stream2-state-").FullName;
        _tempDirs.Add(root);
        _tempDirs.Add(stateDir);

        File.WriteAllText(Path.Combine(root, "appsettings.json"), factoryJson);
        var configDir = Path.Combine(root, "config");
        Directory.CreateDirectory(configDir);
        var userPath = Path.Combine(configDir, "config.json");
        File.WriteAllText(userPath, userJson);

        return (root, userPath, stateDir);
    }

    private static IConfigurationRoot BuildConfiguration(string contentRoot)
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(contentRoot)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        var status = RouterConfigurationSources.AddUserConfiguration(builder, contentRoot);
        Assert.Equal(UserConfigLoadStatus.Loaded, status);
        return builder.Build();
    }

    // ---- C2: Empty Targets array in user config must not resurrect factory Targets ----

    [Fact]
    public void C2_DeletingLastTarget_EmptyArrayInUserConfig_DoesNotResurrectFactoryTargets_OnReload()
    {
        const string factoryJson = """
            {
              "OllamaRouter": {
                "Targets": [
                  { "Name": "Local", "Url": "http://127.0.0.1:11435" }
                ]
              }
            }
            """;
        const string userJson = """
            {
              "OllamaRouter": {
                "Targets": []
              }
            }
            """;

        var (root, _, stateDir) = CreateLayeredRoot(factoryJson, userJson);
        var configuration = BuildConfiguration(root);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaRouter(configuration, stateDirectory: stateDir, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>();

        configuration.Reload();

        Assert.Empty(monitor.CurrentValue.Targets);
    }

    [Fact]
    public void C2_HigherPriorityTargetsOverride_SurvivesEmptyUserTargetsArray_AndReload()
    {
        const string factoryJson = """
            {
              "OllamaRouter": {
                "Targets": [
                  { "Name": "Local", "Url": "http://127.0.0.1:11435" }
                ]
              }
            }
            """;
        const string userJson = """
            {
              "OllamaRouter": {
                "Targets": []
              }
            }
            """;

        var (root, userPath, stateDir) = CreateLayeredRoot(factoryJson, userJson);
        var overrideValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OllamaRouter:Targets:0:Name"] = "EnvTarget",
            ["OllamaRouter:Targets:0:Url"] = "http://env-target:11434"
        };

        var builder = new ConfigurationBuilder()
            .SetBasePath(root)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        Assert.Equal(UserConfigLoadStatus.Loaded, RouterConfigurationSources.AddUserConfiguration(builder, root));
        builder.AddInMemoryCollection(overrideValues);
        var configuration = builder.Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaRouter(configuration, stateDirectory: stateDir, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>();

        var initial = Assert.Single(monitor.CurrentValue.Targets);
        Assert.Equal("EnvTarget", initial.Name);

        File.WriteAllText(userPath, """
            {
              "OllamaRouter": {
                "Targets": []
              }
            }
            """);
        configuration.Reload();

        var reloaded = Assert.Single(monitor.CurrentValue.Targets);
        Assert.Equal("EnvTarget", reloaded.Name);

        overrideValues.Clear();
        configuration.Reload();

        // Reloading the mutable in-memory dictionary does not remove already-loaded entries in
        // MemoryConfigurationProvider; verify a fresh config with no override still clears Targets.
        var noOverrideConfig = BuildConfiguration(root);
        var noOverrideServices = new ServiceCollection();
        noOverrideServices.AddLogging();
        noOverrideServices.AddOllamaRouter(noOverrideConfig, stateDirectory: stateDir, enableTui: false);
        using var noOverrideProvider = noOverrideServices.BuildServiceProvider();
        Assert.Empty(noOverrideProvider.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>().CurrentValue.Targets);
    }

    // ---- C6: HasExplicitNullModelCatalogUrl evaluated once at startup ----

    [Fact]
    public void C6_ModelCatalogUrl_StartWithUrl_ReloadToExplicitNull_BecomesNull()
    {
        const string factoryJson = """
            {
              "OllamaRouter": {
                "ModelCatalog": {
                  "Url": "https://example.com/models.json"
                }
              }
            }
            """;
        const string initialUserJson = """
            {
              "OllamaRouter": {
                "ModelCatalog": {
                  "Url": "https://example.com/models.json"
                }
              }
            }
            """;

        var (root, userPath, stateDir) = CreateLayeredRoot(factoryJson, initialUserJson);
        var configuration = BuildConfiguration(root);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaRouter(configuration, stateDirectory: stateDir, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>();

        Assert.Equal("https://example.com/models.json", monitor.CurrentValue.ModelCatalog.Url);

        File.WriteAllText(userPath, """
            {
              "OllamaRouter": {
                "ModelCatalog": {
                  "Url": null
                }
              }
            }
            """);
        configuration.Reload();

        Assert.Null(monitor.CurrentValue.ModelCatalog.Url);
    }

    [Fact]
    public void C6_ModelCatalogUrl_StartWithExplicitNull_ReloadToUrl_BecomesUrl()
    {
        const string factoryJson = """
            {
              "OllamaRouter": {
                "ModelCatalog": {
                  "Url": "https://factory.example.com/models.json"
                }
              }
            }
            """;
        const string initialUserJson = """
            {
              "OllamaRouter": {
                "ModelCatalog": {
                  "Url": null
                }
              }
            }
            """;

        var (root, userPath, stateDir) = CreateLayeredRoot(factoryJson, initialUserJson);
        var configuration = BuildConfiguration(root);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaRouter(configuration, stateDirectory: stateDir, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>();

        Assert.Null(monitor.CurrentValue.ModelCatalog.Url);

        File.WriteAllText(userPath, """
            {
              "OllamaRouter": {
                "ModelCatalog": {
                  "Url": "https://example.com/models.json"
                }
              }
            }
            """);
        configuration.Reload();

        Assert.Equal("https://example.com/models.json", monitor.CurrentValue.ModelCatalog.Url);
    }
}
