using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OllamaRouter.Options;

namespace OllamaRouter.Tests.Options;

public class OllamaRouterOptionsTests
{
    [Fact]
    public void GetEffectiveTargets_ConfiguredFleet_PassesThroughInOrderAndSkipsInvalidEntries()
    {
#pragma warning disable CS0618
        var options = new OllamaRouterOptions
        {
            LocalUrl = "http://127.0.0.1:11435",
            RemoteUrl = "http://aiserver.local:11434",
            Targets =
            [
                new OllamaTargetOptions { Name = "desktop", Url = "http://127.0.0.1:11435" },
                new OllamaTargetOptions { Name = null, Url = "http://192.168.1.30:11434" },
                new OllamaTargetOptions { Name = "laptop", Url = "  " },
                new OllamaTargetOptions { Name = "server1", Url = "http://aiserver.local:11434" }
            ]
        };
#pragma warning restore CS0618

        var effective = options.GetEffectiveTargets();

        Assert.Equal(["desktop", "server1"], effective.Select(t => t.Name).ToList());
        // Configured targets win over the legacy URLs.
        Assert.DoesNotContain(effective, t => t.Name == "Local");
        Assert.DoesNotContain(effective, t => t.Name == "Remote");
    }

    [Fact]
    public void GetEffectiveTargets_EmptyTargetsListWithNoUrls_ReturnsEmpty()
    {
        var options = new OllamaRouterOptions();

        Assert.Empty(options.GetEffectiveTargets());
    }

    [Fact]
    public void GetEffectiveTargets_LegacyConfig_SynthesizesLocalAndRemoteOnly()
    {
#pragma warning disable CS0618
        var options = new OllamaRouterOptions
        {
            LocalUrl = "http://127.0.0.1:11435",
            RemoteUrl = "http://aiserver.local:11434"
        };

        var effective = options.GetEffectiveTargets();

        Assert.Equal(["Local", "Remote"], effective.Select(t => t.Name).ToList());
        foreach (var target in effective)
        {
            Assert.Null(target.MaxVramMB);
            Assert.Equal(1, target.MaxParallel);
            Assert.True(target.Enabled);
        }
        Assert.Equal(options.LocalUrl, effective[0].Url);
        Assert.Equal(options.RemoteUrl, effective[1].Url);
#pragma warning restore CS0618
    }

    [Fact]
    public void GetEffectiveTargets_LegacyConfigWithOnlyLocalUrl_SynthesizesLocalOnly()
    {
#pragma warning disable CS0618
        var options = new OllamaRouterOptions
        {
            LocalUrl = "http://127.0.0.1:11435"
        };
#pragma warning restore CS0618

        var effective = options.GetEffectiveTargets();

        Assert.Single(effective);
        Assert.Equal("Local", effective[0].Name);
        Assert.Equal("http://127.0.0.1:11435", effective[0].Url);
    }

    [Fact]
    public void GetEffectiveTargets_LegacyConfigWithOnlyRemoteUrl_SynthesizesRemoteOnly()
    {
#pragma warning disable CS0618
        var options = new OllamaRouterOptions
        {
            RemoteUrl = "http://aiserver.local:11434"
        };
#pragma warning restore CS0618

        var effective = options.GetEffectiveTargets();

        Assert.Single(effective);
        Assert.Equal("Remote", effective[0].Name);
    }

    [Fact]
    public void GetEffectiveMaxVramMB_ExplicitMaxVramMB_ReturnsConfiguredValue()
    {
        var target = new OllamaTargetOptions
        {
            MaxVramMB = 12288
        };

        Assert.Equal(12288, target.GetEffectiveMaxVramMB());
    }

    [Fact]
    public void GetEffectiveMaxVramMB_MissingMaxVramMB_DelegatesToFleetHardware()
    {
        var target = new OllamaTargetOptions { Name = "NodeA", Url = "http://x" };
        var mockFleet = new Moq.Mock<OllamaRouter.Services.Hardware.IFleetHardwareService>();
        mockFleet.Setup(f => f.GetEffectiveMaxVramMB(target)).Returns(24576);

        Assert.Equal(24576, target.GetEffectiveMaxVramMB(mockFleet.Object));
    }

    [Fact]
    public void GetEffectiveMaxVramMB_MissingMaxVramMBAndNoFleetHardware_ReturnsNull()
    {
        var target = new OllamaTargetOptions { Name = "NodeA", Url = "http://x" };
        Assert.Null(target.GetEffectiveMaxVramMB(null));
    }

    [Fact]
    public void GetEffectiveTargets_InvalidEntries_LogOneWarningPerSkippedEntry()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "desktop", Url = "http://127.0.0.1:11435" },
                new OllamaTargetOptions { Name = null, Url = "http://192.168.1.30:11434" },
                new OllamaTargetOptions { Name = "laptop", Url = "" }
            ]
        };

        var warnings = new List<string>();
        var logger = new CapturingLogger(warnings);

        var effective = options.GetEffectiveTargets(logger);

        Assert.Equal(["desktop"], effective.Select(t => t.Name).ToList());
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, message => Assert.Contains("skipped", message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StateDirectory_DefaultsToNull()
    {
        var options = new OllamaRouterOptions();
        Assert.Null(options.StateDirectory);
    }

    [Fact]
    public void ContextFitMarginTokens_DefaultsTo8192()
    {
        var options = new OllamaRouterOptions();
        Assert.Equal(8192, options.ContextFitMarginTokens);
    }

    [Fact]
    public void Normalize_NegativeContextFitMarginTokens_ClampedToZero()
    {
        var options = new OllamaRouterOptions { ContextFitMarginTokens = -1 };

        options.Normalize();

        Assert.Equal(0, options.ContextFitMarginTokens);
    }

    [Fact]
    public void Normalize_NonNegativeContextFitMarginTokens_Unchanged()
    {
        var options = new OllamaRouterOptions { ContextFitMarginTokens = 10_240 };

        options.Normalize();

        Assert.Equal(10_240, options.ContextFitMarginTokens);
    }

    [Fact]
    public void SessionReservationOptions_Defaults()
    {
        var options = new OllamaRouterOptions();

        Assert.Equal(OllamaRouterOptions.DefaultSessionReservationWindowSeconds, options.SessionReservationWindowSeconds);
        Assert.Equal(30, options.SessionReservationWindowSeconds);
        Assert.Equal(120, options.OtherSessionReservationPenalty);
        Assert.Equal(220, options.MaxParallelCliffPenalty);
    }

    [Fact]
    public void Normalize_NegativeSessionReservationOptions_ResetToDefaults()
    {
        // Task #77: negative reservation-window / contention / cliff values are invalid and
        // reset to their defaults on normalize (re-applied on every config reload).
        var options = new OllamaRouterOptions
        {
            SessionReservationWindowSeconds = -5,
            OtherSessionReservationPenalty = -1,
            MaxParallelCliffPenalty = -99
        };

        options.Normalize();

        Assert.Equal(OllamaRouterOptions.DefaultSessionReservationWindowSeconds, options.SessionReservationWindowSeconds);
        Assert.Equal(120, options.OtherSessionReservationPenalty);
        Assert.Equal(220, options.MaxParallelCliffPenalty);
    }

    [Fact]
    public void Normalize_SessionUsageMaxSessions_InvalidResetsToDefault_CustomKept()
    {
        // Task #85: a non-positive session-usage cap is invalid → the 1000-session default;
        // positive custom values survive normalization.
        var options = new OllamaRouterOptions { SessionUsageMaxSessions = -5 };
        options.Normalize();
        Assert.Equal(1000, options.SessionUsageMaxSessions);

        options = new OllamaRouterOptions { SessionUsageMaxSessions = 0 };
        options.Normalize();
        Assert.Equal(1000, options.SessionUsageMaxSessions);

        options = new OllamaRouterOptions { SessionUsageMaxSessions = 7 };
        options.Normalize();
        Assert.Equal(7, options.SessionUsageMaxSessions);

        Assert.Equal(1000, new OllamaRouterOptions().SessionUsageMaxSessions); // default
    }

    [Fact]
    public void Normalize_ZeroSessionReservationOptions_StayZero_Disabled()
    {
        // 0 is a meaningful opt-out (the reservation window / contention / cliff terms are
        // disabled) and must survive normalization; positive custom values are kept too.
        var options = new OllamaRouterOptions
        {
            SessionReservationWindowSeconds = 0,
            OtherSessionReservationPenalty = 0,
            MaxParallelCliffPenalty = 0
        };

        options.Normalize();

        Assert.Equal(0, options.SessionReservationWindowSeconds);
        Assert.Equal(0, options.OtherSessionReservationPenalty);
        Assert.Equal(0, options.MaxParallelCliffPenalty);

        var custom = new OllamaRouterOptions
        {
            SessionReservationWindowSeconds = 15,
            OtherSessionReservationPenalty = 80,
            MaxParallelCliffPenalty = 250
        };

        custom.Normalize();

        Assert.Equal(15, custom.SessionReservationWindowSeconds);
        Assert.Equal(80, custom.OtherSessionReservationPenalty);
        Assert.Equal(250, custom.MaxParallelCliffPenalty);
    }

    [Fact]
    public void FailureStreakCircuitBreaker_Options_HaveDocumentedDefaults()
    {
        // Task #94: the circuit-breaker knobs default to a 60 s cooldown and an enabled
        // liveness-recovery streak reset.
        var options = new OllamaRouterOptions();

        Assert.Equal(60, OllamaRouterOptions.DefaultFailureStreakCooldownSeconds);
        Assert.Equal(60, options.FailureStreakCooldownSeconds);
        Assert.True(options.ResetStreakOnLivenessRecovery);
    }

    [Fact]
    public void Normalize_FailureStreakCooldownSeconds_NegativeResetsToDefault_ZeroStaysDisabled_PositiveKept()
    {
        // Task #94 (maintainer-confirmed contract): a NEGATIVE window is invalid → the 60 s
        // default; 0 is meaningful (the cooldown window is DISABLED — tripped targets are
        // immediately half-open) and stays 0; positive custom values are kept.
        var options = new OllamaRouterOptions { FailureStreakCooldownSeconds = -30 };
        options.Normalize();
        Assert.Equal(60, options.FailureStreakCooldownSeconds);

        options = new OllamaRouterOptions { FailureStreakCooldownSeconds = 0 };
        options.Normalize();
        Assert.Equal(0, options.FailureStreakCooldownSeconds);

        options = new OllamaRouterOptions { FailureStreakCooldownSeconds = 120 };
        options.Normalize();
        Assert.Equal(120, options.FailureStreakCooldownSeconds);
    }

    [Fact]
    public void ContextFitMarginTokens_BindsFromConfiguration()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllamaRouter:ContextFitMarginTokens"] = "12345"
            })
            .Build();

        var options = configuration.GetSection(OllamaRouterOptions.SectionName).Get<OllamaRouterOptions>();

        Assert.NotNull(options);
        Assert.Equal(12345, options!.ContextFitMarginTokens);
    }

    [Fact]
    public void DispatchToLargestCapacityOnOverflow_DefaultsToTrue()
    {
        var options = new OllamaRouterOptions();
        Assert.True(options.DispatchToLargestCapacityOnOverflow);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void DispatchToLargestCapacityOnOverflow_BindsFromConfiguration(string configValue, bool expected)
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllamaRouter:DispatchToLargestCapacityOnOverflow"] = configValue
            })
            .Build();

        var options = configuration.GetSection(OllamaRouterOptions.SectionName).Get<OllamaRouterOptions>();

        Assert.NotNull(options);
        Assert.Equal(expected, options!.DispatchToLargestCapacityOnOverflow);
    }

    [Fact]
    public void SpeedFactor_DefaultsToOne()
    {
        Assert.Equal(1.0, new OllamaTargetOptions().SpeedFactor);
    }

    [Fact]
    public void SpeedFactor_BindsFromConfigurationPath()
    {
        // The .NET configuration binder accepts colon-free segment keys; the target list index
        // is the second segment (OllamaRouter:Targets:0:SpeedFactor).
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllamaRouter:Targets:0:Name"] = "Local",
                ["OllamaRouter:Targets:0:Url"] = "http://127.0.0.1:11435",
                ["OllamaRouter:Targets:0:SpeedFactor"] = "2.0"
            })
            .Build();
        var options = new OllamaRouterOptions();
        config.Bind("OllamaRouter", options);

        var target = Assert.Single(options.Targets);
        Assert.Equal(2.0, target.SpeedFactor);
        Assert.Equal(2.0, target.GetEffectiveSpeedFactor());
    }

    [Fact]
    public void Type_DefaultsToOllama_OnNewAndBoundTargets()
    {
        // Task #61 (AC1/AC8): an omitted Type binds to Ollama — existing configs are
        // byte-identical in behavior.
        Assert.Equal(TargetType.Ollama, new OllamaTargetOptions().Type);
        Assert.Null(new OllamaTargetOptions().ApiKey);
        Assert.Null(new OllamaTargetOptions().Provider);
        Assert.Empty(new OllamaTargetOptions().Models);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["OllamaRouter:Targets:0:Name"] = "legacy",
                ["OllamaRouter:Targets:0:Url"] = "http://127.0.0.1:11434"
            }).Build();
        var legacy = new OllamaRouterOptions();
        configuration.GetSection("OllamaRouter").Bind(legacy);

        var legacyTarget = legacy.GetEffectiveTargets().Single();
        Assert.Equal(TargetType.Ollama, legacyTarget.Type);
        Assert.Null(legacyTarget.ApiKey);
        Assert.Empty(legacyTarget.Models);
    }

    [Fact]
    public void HeterogeneousFields_BindFromConfiguration_IncludingModelsRoster()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["OllamaRouter:Targets:0:Name"] = "provider",
                ["OllamaRouter:Targets:0:Url"] = "http://h:8000/v1",
                ["OllamaRouter:Targets:0:Type"] = "OpenAI",
                ["OllamaRouter:Targets:0:ApiKey"] = "sk-test",
                ["OllamaRouter:Targets:0:Provider"] = "openrouter",
                ["OllamaRouter:Targets:0:Models:0:Name"] = "openai/gpt-4o",
                ["OllamaRouter:Targets:0:Models:0:ContextLength"] = "128000",
                ["OllamaRouter:Targets:0:Models:0:Quantization"] = "bfloat16",
                ["OllamaRouter:Targets:0:Models:1:Name"] = "anthropic/claude-sonnet-4.5"
            }).Build();

        var options = new OllamaRouterOptions();
        configuration.GetSection("OllamaRouter").Bind(options);

        var target = options.GetEffectiveTargets().Single();
        Assert.Equal(TargetType.OpenAI, target.Type);
        Assert.Equal("sk-test", target.ApiKey);
        Assert.Equal("openrouter", target.Provider);
        Assert.Equal(2, target.Models.Count);
        Assert.Equal("openai/gpt-4o", target.Models[0].Name);
        Assert.Equal(128000, target.Models[0].ContextLength);
        Assert.Equal("bfloat16", target.Models[0].Quantization);
        Assert.Equal("anthropic/claude-sonnet-4.5", target.Models[1].Name);
        Assert.Null(target.Models[1].ContextLength);
    }

    [Fact]
    public void Type_BindsCaseInsensitively_FromConfiguredEnumNames()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["OllamaRouter:Targets:0:Name"] = "a",
                ["OllamaRouter:Targets:0:Url"] = "http://a",
                ["OllamaRouter:Targets:0:Type"] = "openai",
                ["OllamaRouter:Targets:1:Name"] = "b",
                ["OllamaRouter:Targets:1:Url"] = "http://b",
                ["OllamaRouter:Targets:1:Type"] = "Osnative"
            }).Build();

        var options = new OllamaRouterOptions();
        configuration.GetSection("OllamaRouter").Bind(options);

        var targets = options.GetEffectiveTargets();
        Assert.Equal(TargetType.OpenAI, targets[0].Type);
        Assert.Equal(TargetType.OsNative, targets[1].Type);
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void GetEffectiveSpeedFactor_NonFiniteOrBelowBaseline_ClampsToOne(double factor)
    {
        var target = new OllamaTargetOptions { SpeedFactor = factor };
        Assert.Equal(1.0, target.GetEffectiveSpeedFactor());
    }

    [Theory]
    [InlineData(2.0, 2.0)]
    [InlineData(1.5, 1.5)]
    [InlineData(3.75, 3.75)]
    public void GetEffectiveSpeedFactor_AboveBaseline_PassesThrough(double factor, double expected)
    {
        var target = new OllamaTargetOptions { SpeedFactor = factor };
        Assert.Equal(expected, target.GetEffectiveSpeedFactor());
    }

    [Fact]
    public void GetEffectiveTargets_LegacyConfig_SynthesizedTargetsKeepDefaultSpeedFactor()
    {
#pragma warning disable CS0618
        var options = new OllamaRouterOptions
        {
            LocalUrl = "http://127.0.0.1:11435",
            RemoteUrl = "http://aiserver.local:11434"
        };
#pragma warning restore CS0618

        var effective = options.GetEffectiveTargets();

        Assert.All(effective, t => Assert.Equal(1.0, t.GetEffectiveSpeedFactor()));
    }

    [Fact]
    public void AddOllamaRouter_UsesOptionsStateDirectory_WhenParameterIsNull()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var options = new OllamaRouterOptions { StateDirectory = @"C:\custom\state" };

        OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.AddOllamaRouter(services, options, stateDirectory: null, enableTui: false);

        Assert.Equal(@"C:\custom\state", options.StateDirectory);
    }

    [Fact]
    public void AddOllamaRouter_ExplicitParameterOverridesOptionsStateDirectory()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var options = new OllamaRouterOptions { StateDirectory = @"C:\custom\state" };

        OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.AddOllamaRouter(services, options, stateDirectory: @"C:\override\state", enableTui: false);

        Assert.Equal(@"C:\override\state", options.StateDirectory);
    }

    [Fact]
    public void AddOllamaRouter_ConfigOverload_BindsSection_NormalizesAndEnforcesNoTui()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OllamaRouter:MaxConsecutiveFailures"] = "6",
            ["OllamaRouter:ContextFitMarginTokens"] = "-1",
            ["OllamaRouter:DynamicContext:AutoShrinkIdleTimeoutSeconds"] = "-5"
        }).Build();

        OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.AddOllamaRouter(
            services, configuration, stateDirectory: null, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var value = provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<OllamaRouterOptions>>().CurrentValue;

        Assert.Equal(6, value.MaxConsecutiveFailures);
        Assert.Equal(0, value.ContextFitMarginTokens); // normalizer clamp on bind
        Assert.Equal(60, value.DynamicContext.AutoShrinkIdleTimeoutSeconds); // normalizer clamp on bind
        Assert.False(value.TerminalMonitoring.Enabled); // enableTui: false PostConfigure
    }

    // ------------------------------------------------------------------
    //  Preload load-call timeout (task #75)
    // ------------------------------------------------------------------

    [Fact]
    public void PreloadLoadTimeoutSeconds_DefaultsTo120()
    {
        var options = new OllamaRouterOptions();

        Assert.Equal(120, options.PreloadLoadTimeoutSeconds);
        Assert.Equal(120, OllamaRouterOptions.DefaultPreloadLoadTimeoutSeconds);
    }

    [Fact]
    public void Normalize_PreloadLoadTimeoutSeconds_NonPositiveValuesNormalizeToDefault_PositiveValuesKept()
    {
        var zero = new OllamaRouterOptions { PreloadLoadTimeoutSeconds = 0 };
        zero.Normalize();
        Assert.Equal(120, zero.PreloadLoadTimeoutSeconds);

        var negative = new OllamaRouterOptions { PreloadLoadTimeoutSeconds = -5 };
        negative.Normalize();
        Assert.Equal(120, negative.PreloadLoadTimeoutSeconds);

        var raised = new OllamaRouterOptions { PreloadLoadTimeoutSeconds = 180 };
        raised.Normalize();
        Assert.Equal(180, raised.PreloadLoadTimeoutSeconds); // AC5: raising it takes effect without code changes
    }

    [Fact]
    public void PreloadLoadTimeoutSeconds_BindsFromConfigJsonFile()
    {
        // The real config.json layer (AddJsonFile, the user-owned config/config.json shape):
        // the new top-level key binds like every other top-level option.
        var configDir = Path.Combine(Path.GetTempPath(), $"ollamarouter-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configDir);
        try
        {
            File.WriteAllText(Path.Combine(configDir, "config.json"),
                """{ "OllamaRouter": { "PreloadLoadTimeoutSeconds": 42 } }""");

            var configuration = new ConfigurationBuilder()
                .SetBasePath(configDir)
                .AddJsonFile("config.json", optional: false, reloadOnChange: false)
                .Build();

            var options = configuration.GetSection(OllamaRouterOptions.SectionName).Get<OllamaRouterOptions>();

            Assert.NotNull(options);
            Assert.Equal(42, options!.PreloadLoadTimeoutSeconds);
        }
        finally
        {
            try { Directory.Delete(configDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void AddOllamaRouter_ConfigOverload_BindsPreloadLoadTimeoutSeconds_NormalizesNonPositiveOnBind()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OllamaRouter:PreloadLoadTimeoutSeconds"] = "0"
        }).Build();

        OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.AddOllamaRouter(
            services, configuration, stateDirectory: null, enableTui: false);

        using var provider = services.BuildServiceProvider();
        var value = provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<OllamaRouterOptions>>().CurrentValue;

        Assert.Equal(120, value.PreloadLoadTimeoutSeconds); // normalizer clamp on bind
    }

    // ------------------------------------------------------------------
    //  Preload keep-alive resolver + normalization (task #44)
    // ------------------------------------------------------------------

    [Fact]
    public void GetEffectivePreloadKeepAliveSeconds_ExplicitOverride_WinsVerbatimIncludingMinusOneOnDesktop()
    {
        var options = new OllamaRouterOptions();
        var desktop = new OllamaTargetOptions { Name = "Desktop", Url = "http://127.0.0.1:11435", MaxVramMB = 16384, KeepAliveSeconds = -1 };
        var cloud = new OllamaTargetOptions { Name = "Cloud", Location = OllamaRouter.Services.Routing.TargetLocation.Cloud, KeepAliveSeconds = 300 };

        // Explicit values are honored verbatim (-1 on a desktop-class node stays -1, Open Q5).
        Assert.Equal(-1, desktop.GetEffectivePreloadKeepAliveSeconds(options));
        Assert.Equal(300, cloud.GetEffectivePreloadKeepAliveSeconds(options));
    }

    [Fact]
    public void GetEffectivePreloadKeepAliveSeconds_CloudClassWithoutOverride_ResolvesToIndefinite()
    {
        var options = new OllamaRouterOptions();
        var cloud = new OllamaTargetOptions { Name = "Cloud", Location = OllamaRouter.Services.Routing.TargetLocation.Cloud, MaxVramMB = 16384 };

        // Cloud class wins over the (desktop-range) VRAM: resident indefinitely.
        Assert.Equal(-1, cloud.GetEffectivePreloadKeepAliveSeconds(options));
    }

    [Fact]
    public void GetEffectivePreloadKeepAliveSeconds_ServerVramWithoutOverride_ResolvesToIndefinite()
    {
        var options = new OllamaRouterOptions();
        var atThreshold = new OllamaTargetOptions { Name = "Server", Url = "http://192.168.1.10:11434", MaxVramMB = OllamaRouter.Services.ContextSizing.DynamicContextSizingEngine.ServerClassVramThresholdMB };
        var aboveThreshold = new OllamaTargetOptions { Name = "Server2", Url = "http://192.168.1.11:11434", MaxVramMB = 65536 };

        Assert.Equal(-1, atThreshold.GetEffectivePreloadKeepAliveSeconds(options));
        Assert.Equal(-1, aboveThreshold.GetEffectivePreloadKeepAliveSeconds(options));
    }

    [Fact]
    public void GetEffectivePreloadKeepAliveSeconds_DesktopVramWithoutOverride_ResolvesTo15Minutes()
    {
        var options = new OllamaRouterOptions();
        var desktop = new OllamaTargetOptions { Name = "Desktop", Url = "http://127.0.0.1:11435", MaxVramMB = 16384 };
        var laptop = new OllamaTargetOptions { Name = "Laptop", Url = "http://192.168.1.20:11435", MaxVramMB = 8192 };

        Assert.Equal(900, desktop.GetEffectivePreloadKeepAliveSeconds(options));
        Assert.Equal(900, laptop.GetEffectivePreloadKeepAliveSeconds(options));
    }

    [Fact]
    public void GetEffectivePreloadKeepAliveSeconds_UnknownVramNonCloud_FallsBackToRouterDefault()
    {
        var options = new OllamaRouterOptions { PreloadDefaultKeepAliveSeconds = 120 };
        var unknown = new OllamaTargetOptions { Name = "Mystery", Url = "http://192.168.1.30:11434" };

        Assert.Equal(120, unknown.GetEffectivePreloadKeepAliveSeconds(options));
    }

    [Fact]
    public void Normalize_PerNodeKeepAliveSeconds_InvalidValuesResetToNull_ValidValuesKept()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "A", Url = "http://127.0.0.1:11435", KeepAliveSeconds = 0 },
                new OllamaTargetOptions { Name = "B", Url = "http://127.0.0.1:11435", KeepAliveSeconds = -5 },
                new OllamaTargetOptions { Name = "C", Url = "http://127.0.0.1:11435", KeepAliveSeconds = -1 },
                new OllamaTargetOptions { Name = "D", Url = "http://127.0.0.1:11435", KeepAliveSeconds = 300 },
                new OllamaTargetOptions { Name = "E", Url = "http://127.0.0.1:11435", KeepAliveSeconds = null }
            ]
        };

        options.Normalize();

        Assert.Null(options.Targets[0]!.KeepAliveSeconds); // 0 = not a preload intent
        Assert.Null(options.Targets[1]!.KeepAliveSeconds); // <= -2 is invalid
        Assert.Equal(-1, options.Targets[2]!.KeepAliveSeconds);
        Assert.Equal(300, options.Targets[3]!.KeepAliveSeconds);
        Assert.Null(options.Targets[4]!.KeepAliveSeconds);
    }

    [Fact]
    public void Normalize_RouterDefaultKeepAliveSeconds_InvalidValuesClampTo900_LegitValuesKept()
    {
        var bad = new OllamaRouterOptions { PreloadDefaultKeepAliveSeconds = -7 };
        bad.Normalize();
        Assert.Equal(900, bad.PreloadDefaultKeepAliveSeconds);

        var zero = new OllamaRouterOptions { PreloadDefaultKeepAliveSeconds = 0 };
        zero.Normalize();
        Assert.Equal(0, zero.PreloadDefaultKeepAliveSeconds); // 0 = no extra retention (legitimate router policy)

        var indefinite = new OllamaRouterOptions { PreloadDefaultKeepAliveSeconds = -1 };
        indefinite.Normalize();
        Assert.Equal(-1, indefinite.PreloadDefaultKeepAliveSeconds);
    }

    [Fact]
    public void Pricing_CachedInputPricePerMillion_AliasMirrorsCachedPromptPricePerMillion()
    {
        var pricing = new PricingOptions();

        pricing.CachedInputPricePerMillion = 0.05;
        Assert.Equal(0.05, pricing.CachedPromptPricePerMillion);

        pricing.CachedPromptPricePerMillion = 0.10;
        Assert.Equal(0.10, pricing.CachedInputPricePerMillion);
    }

    [Fact]
    public void Pricing_IsConfigured_WithCachedOnlyPrice_ReturnsTrue()
    {
        Assert.False(new PricingOptions().IsConfigured);
        Assert.True(new PricingOptions { CachedPromptPricePerMillion = 0.05 }.IsConfigured);
        Assert.True(new PricingOptions { CachedPromptPricePerMillion = 0.0 }.IsConfigured);
        // Unset cached does not count on its own.
        Assert.False(new PricingOptions { PromptPricePerMillion = null }.IsConfigured);
    }

    [Fact]
    public void Pricing_IsConfigured_ElectricityKnobsAlone_DeliberatelyNotConfigured()
    {
        // Task #84 decision 2: the electricity price alone never surfaces the cost section.
        Assert.False(new PricingOptions { ElectricityPricePerKwh = 0.20 }.IsConfigured);
        Assert.False(new PricingOptions { DefaultNodePowerWatts = 150 }.IsConfigured);
        Assert.True(new PricingOptions { PricePerMillion = 0.0, ElectricityPricePerKwh = 0.20 }.IsConfigured);
    }

    [Fact]
    public void Normalize_PerNodePowerWatts_NegativeOrNonFiniteResetToNull_ZeroAndPositiveKept()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "A", Url = "http://127.0.0.1:11435", PowerWatts = -10 },
                new OllamaTargetOptions { Name = "B", Url = "http://127.0.0.1:11435", PowerWatts = double.NaN },
                new OllamaTargetOptions { Name = "C", Url = "http://127.0.0.1:11435", PowerWatts = double.PositiveInfinity },
                new OllamaTargetOptions { Name = "D", Url = "http://127.0.0.1:11435", PowerWatts = 0 },
                new OllamaTargetOptions { Name = "E", Url = "http://127.0.0.1:11435", PowerWatts = 400 },
                new OllamaTargetOptions { Name = "F", Url = "http://127.0.0.1:11435", PowerWatts = null }
            ]
        };

        options.Normalize();

        Assert.Null(options.Targets[0]!.PowerWatts);
        Assert.Null(options.Targets[1]!.PowerWatts);
        Assert.Null(options.Targets[2]!.PowerWatts);
        Assert.Equal(0, options.Targets[3]!.PowerWatts); // 0 = zero-consumption node (valid)
        Assert.Equal(400, options.Targets[4]!.PowerWatts);
        Assert.Null(options.Targets[5]!.PowerWatts);
    }

    [Fact]
    public void Normalize_PricingElectricityKnobs_NegativeOrNonFiniteResetToNull_ValidKept()
    {
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions { ElectricityPricePerKwh = -0.1, DefaultNodePowerWatts = double.NaN }
        };

        options.Normalize();

        Assert.Null(options.Pricing!.ElectricityPricePerKwh);
        Assert.Null(options.Pricing.DefaultNodePowerWatts);

        var good = new OllamaRouterOptions
        {
            Pricing = new PricingOptions { ElectricityPricePerKwh = 0.30, DefaultNodePowerWatts = 0 }
        };

        good.Normalize();

        Assert.Equal(0.30, good.Pricing!.ElectricityPricePerKwh);
        Assert.Equal(0, good.Pricing.DefaultNodePowerWatts); // 0 W default is valid
    }

    [Fact]
    public void GetEffectivePowerWatts_ResolutionChain_OverrideThenPricingDefaultThen150()
    {
        // The explicit override wins verbatim (including 0 = zero-consumption node).
        Assert.Equal(130.0, new OllamaTargetOptions { PowerWatts = 130 }
            .GetEffectivePowerWatts(new PricingOptions { DefaultNodePowerWatts = 999 }));
        Assert.Equal(0.0, new OllamaTargetOptions { PowerWatts = 0 }.GetEffectivePowerWatts(null));

        // Without a (valid) override the pricing default applies…
        Assert.Equal(400.0, new OllamaTargetOptions().GetEffectivePowerWatts(new PricingOptions { DefaultNodePowerWatts = 400 }));
        // …and with no pricing section (or an unset knob) the 150 W fallback.
        Assert.Equal(150.0, new OllamaTargetOptions().GetEffectivePowerWatts(new PricingOptions()));
        Assert.Equal(150.0, new OllamaTargetOptions().GetEffectivePowerWatts(null));

        // Invalid overrides (non-finite / negative) fall through the chain.
        Assert.Equal(400.0, new OllamaTargetOptions { PowerWatts = double.NaN }
            .GetEffectivePowerWatts(new PricingOptions { DefaultNodePowerWatts = 400 }));
        Assert.Equal(150.0, new OllamaTargetOptions { PowerWatts = -5 }.GetEffectivePowerWatts(new PricingOptions()));
    }

    [Fact]
    public void Pricing_EffectiveElectricityPrice_UnsetOrInvalidFallsBackTo020()
    {
        Assert.Equal(0.20, new PricingOptions().GetEffectiveElectricityPricePerKwh());
        Assert.Equal(0.20, new PricingOptions { ElectricityPricePerKwh = -1 }.GetEffectiveElectricityPricePerKwh());
        Assert.Equal(0.20, new PricingOptions { ElectricityPricePerKwh = double.NaN }.GetEffectiveElectricityPricePerKwh());
        Assert.Equal(0.25, new PricingOptions { ElectricityPricePerKwh = 0.25 }.GetEffectiveElectricityPricePerKwh());
        Assert.Equal(0.0, new PricingOptions { ElectricityPricePerKwh = 0.0 }.GetEffectiveElectricityPricePerKwh());

        Assert.Equal(150.0, new PricingOptions().GetEffectiveDefaultNodePowerWatts());
        Assert.Equal(150.0, new PricingOptions { DefaultNodePowerWatts = -1 }.GetEffectiveDefaultNodePowerWatts());
        Assert.Equal(300.0, new PricingOptions { DefaultNodePowerWatts = 300 }.GetEffectiveDefaultNodePowerWatts());
    }

    [Fact]
    public void Normalize_PricingModels_KeysNormalized_RatesClamped_BlankDropped()
    {
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    // :cloud / -cloud suffixes (any case) stripped; other tags preserved.
                    ["  GPT-OSS:20B  "] = new ModelPricingOptions { InputPricePerMillion = 0.05, OutputPricePerMillion = 0.25 },
                    ["beam:cloud"] = new ModelPricingOptions { InputPricePerMillion = 1.0 },
                    ["deepseek-v4.1-flash-cloud"] = new ModelPricingOptions { CachedInputPricePerMillion = -1 },
                    // Negative / non-finite rates → null; 0 kept.
                    ["kimi-k3"] = new ModelPricingOptions { InputPricePerMillion = double.NaN, OutputPricePerMillion = 0.0 },
                    // Blank key → dropped (no table match).
                    ["   "] = new ModelPricingOptions { InputPricePerMillion = 9.9 }
                }
            }
        };

        options.Normalize();

        var models = options.Pricing!.Models!;

        // Blank key dropped; 4 entries remain.
        Assert.Equal(4, models.Count);
        Assert.False(models.ContainsKey("   "));

        // Keys normalized (trimmed + suffix-stripped); case preserved.
        Assert.True(models.ContainsKey("GPT-OSS:20B"));
        Assert.True(models.ContainsKey("beam"));
        Assert.True(models.ContainsKey("deepseek-v4.1-flash"));
        Assert.True(models.ContainsKey("kimi-k3"));

        // Rates clamped: negative / non-finite → null; 0 and valid kept.
        Assert.Equal(0.05, models["GPT-OSS:20B"].InputPricePerMillion);
        Assert.Equal(0.25, models["GPT-OSS:20B"].OutputPricePerMillion);
        Assert.Equal(1.0, models["beam"].InputPricePerMillion);
        Assert.Null(models["deepseek-v4.1-flash"].CachedInputPricePerMillion);
        Assert.Null(models["kimi-k3"].InputPricePerMillion); // NaN → null
        Assert.Equal(0.0, models["kimi-k3"].OutputPricePerMillion); // 0 kept

        // The rebuilt dictionary uses a case-insensitive comparer.
        Assert.True(models.ContainsKey("gpt-oss:20b"));
        Assert.True(models.ContainsKey("BEAM"));
    }

    [Fact]
    public void Normalize_PricingModels_DoubleNormalizeIsIdempotent()
    {
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["Beam:CLOUD"] = new ModelPricingOptions { InputPricePerMillion = 0.5, OutputPricePerMillion = -3 },
                    ["gpt-oss:20b"] = new ModelPricingOptions { CachedInputPricePerMillion = double.PositiveInfinity }
                }
            }
        };

        options.Normalize();
        var keysAfterFirst = string.Join(",", options.Pricing!.Models!.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        var valuesAfterFirst = string.Join(
            ",",
            options.Pricing.Models.OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => $"{kvp.Key}={kvp.Value.InputPricePerMillion}|{kvp.Value.CachedInputPricePerMillion}|{kvp.Value.OutputPricePerMillion}"));

        options.Normalize(); // second pass must be a no-op

        Assert.Equal(keysAfterFirst, string.Join(",", options.Pricing.Models!.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)));
        Assert.Equal(valuesAfterFirst, string.Join(
            ",",
            options.Pricing.Models.OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => $"{kvp.Key}={kvp.Value.InputPricePerMillion}|{kvp.Value.CachedInputPricePerMillion}|{kvp.Value.OutputPricePerMillion}")));
    }

    [Fact]
    public void Pricing_Models_BindsFromConfigDictionary()
    {
        // NOTE: .NET configuration uses ':' as the path separator, so a model name that
        // CONTAINS a colon (e.g. gpt-oss:20b) CANNOT be a Pricing:Models dictionary key
        // (the same constraint as the existing OllamaRouterOptions.Models thresholds).
        // Tagged models are overridden via the external config/ollama-cloud-pricing.json file
        // instead (parsed by System.Text.Json, colon names verbatim); the lookup path
        // (ResolveModel("gpt-oss:20b")) works against the embedded table regardless.
        // Colon-FREE model names bind here as normal.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OllamaRouter:Pricing:PromptPricePerMillion"] = "1.0",
                ["OllamaRouter:Pricing:Models:beam:InputPricePerMillion"] = "0.05",
                ["OllamaRouter:Pricing:Models:beam:OutputPricePerMillion"] = "0.25",
                ["OllamaRouter:Pricing:Models:kimi-k3:CachedInputPricePerMillion"] = "0.02"
            })
            .Build();

        var options = new OllamaRouterOptions();
        config.GetSection(OllamaRouterOptions.SectionName).Bind(options);

        Assert.NotNull(options.Pricing);
        Assert.Equal(1.0, options.Pricing!.PromptPricePerMillion);
        Assert.NotNull(options.Pricing.Models);
        Assert.Equal(2, options.Pricing.Models!.Count);
        Assert.Equal(0.05, options.Pricing.Models["beam"].InputPricePerMillion);
        Assert.Equal(0.25, options.Pricing.Models["beam"].OutputPricePerMillion);
        Assert.Equal(0.02, options.Pricing.Models["kimi-k3"].CachedInputPricePerMillion);
    }

    [Theory]
    [InlineData("""{"OllamaRouter":{}}""", ModelCatalogOptions.DefaultUrl, ModelCatalogOptions.DefaultRefreshIntervalHours, ModelCatalogOptions.DefaultHttpTimeoutSeconds)]
    [InlineData("""{"OllamaRouter":{"ModelCatalog":{}}}""", ModelCatalogOptions.DefaultUrl, ModelCatalogOptions.DefaultRefreshIntervalHours, ModelCatalogOptions.DefaultHttpTimeoutSeconds)]
    [InlineData("""{"OllamaRouter":{"ModelCatalog":{"Url":""}}}""", null, ModelCatalogOptions.DefaultRefreshIntervalHours, ModelCatalogOptions.DefaultHttpTimeoutSeconds)]
    [InlineData("""{"OllamaRouter":{"ModelCatalog":{"Url":null}}}""", null, ModelCatalogOptions.DefaultRefreshIntervalHours, ModelCatalogOptions.DefaultHttpTimeoutSeconds)]
    [InlineData("""{"OllamaRouter":{"ModelCatalog":{"Url":" https://example.test/models.json ","RefreshIntervalHours":5000,"HttpTimeoutSeconds":0}}}""", "https://example.test/models.json", ModelCatalogOptions.MaxRefreshIntervalHours, ModelCatalogOptions.DefaultHttpTimeoutSeconds)]
    [InlineData("""{"OllamaRouter":{"ModelCatalog":{"HttpTimeoutSeconds":99999}}}""", ModelCatalogOptions.DefaultUrl, ModelCatalogOptions.DefaultRefreshIntervalHours, ModelCatalogOptions.MaxHttpTimeoutSeconds)]
    public void AddOllamaRouter_ConfigOverload_ModelCatalogBindsAndNormalizesCorrectly(
        string json,
        string? expectedUrl,
        int expectedRefreshHours,
        int expectedTimeoutSeconds)
    {
        var configDir = Path.Combine(Path.GetTempPath(), $"ollamarouter-catcfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configDir);
        try
        {
            File.WriteAllText(Path.Combine(configDir, "config.json"), json);

            var configuration = new ConfigurationBuilder()
                .SetBasePath(configDir)
                .AddJsonFile("config.json", optional: false, reloadOnChange: false)
                .Build();

            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.AddOllamaRouter(
                services, configuration, stateDirectory: configDir, enableTui: false);

            using var provider = services.BuildServiceProvider();
            var value = provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<OllamaRouterOptions>>().CurrentValue;

            Assert.Equal(expectedUrl, value.ModelCatalog.Url);
            Assert.Equal(expectedRefreshHours, value.ModelCatalog.RefreshIntervalHours);
            Assert.Equal(expectedTimeoutSeconds, value.ModelCatalog.HttpTimeoutSeconds);
        }
        finally
        {
            try { Directory.Delete(configDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void BuildFleetTargets_DeduplicatesCaseInsensitively_WorksWithNullLogger_AndEnsuresCloudOnce()
    {
        var withCloudOptions = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = "http://localhost:11434" },
                new OllamaTargetOptions { Name = "local", Url = "http://localhost:11435" },
                new OllamaTargetOptions { Name = "AIServer1", Url = "http://aiserver1:11434" },
                new OllamaTargetOptions { Name = "Invalid", Url = " " },
                new OllamaTargetOptions { Name = "cloud", Url = "http://cloud-relay:11434" }
            ]
        };

        var withCloudResult = OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.BuildFleetTargets(withCloudOptions);
        Assert.Equal(["Local", "AIServer1", "cloud"], withCloudResult.Select(t => t.Value).ToList());

        var withoutCloudOptions = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "Local", Url = "http://localhost:11434" },
                new OllamaTargetOptions { Name = "AIServer1", Url = "http://aiserver1:11434" }
            ]
        };

        var withoutCloudResult = OllamaRouter.Extensions.OllamaRouterServiceCollectionExtensions.BuildFleetTargets(withoutCloudOptions);
        Assert.Equal(["Local", "AIServer1", "Cloud"], withoutCloudResult.Select(t => t.Value).ToList());
    }

    // ------------------------------------------------------------------
    //  Task #197: Wallets normalization (OllamaRouter:Wallets)
    // ------------------------------------------------------------------

    [Fact]
    public void Normalize_Wallets_EnforcementUnspecifiedDefaultsToWarn_ExplicitValuesPreserved()
    {
        var options = new OllamaRouterOptions
        {
            Wallets =
            {
                Agents =
                {
                    ["warn-agent"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 5 },
                    ["block-agent"] = new AgentWalletPolicyOptions { Enforcement = WalletEnforcement.BlockCloud },
                    ["strict-agent"] = new AgentWalletPolicyOptions { Enforcement = WalletEnforcement.StrictBlock }
                }
            }
        };

        options.Normalize();

        Assert.Equal(WalletEnforcement.Warn, options.Wallets.Agents["warn-agent"].Enforcement);
        Assert.Equal(WalletEnforcement.BlockCloud, options.Wallets.Agents["block-agent"].Enforcement);
        Assert.Equal(WalletEnforcement.StrictBlock, options.Wallets.Agents["strict-agent"].Enforcement);
    }

    [Fact]
    public void Normalize_Wallets_EstimatedOutputTokens_NonPositiveResetsToDefault_PositiveKept()
    {
        var zero = new OllamaRouterOptions { Wallets = { EstimatedOutputTokens = 0 } };
        var negative = new OllamaRouterOptions { Wallets = { EstimatedOutputTokens = -5 } };
        var positive = new OllamaRouterOptions { Wallets = { EstimatedOutputTokens = 2048 } };

        zero.Normalize();
        negative.Normalize();
        positive.Normalize();

        Assert.Equal(WalletOptions.DefaultEstimatedOutputTokens, zero.Wallets.EstimatedOutputTokens);
        Assert.Equal(WalletOptions.DefaultEstimatedOutputTokens, negative.Wallets.EstimatedOutputTokens);
        Assert.Equal(2048, positive.Wallets.EstimatedOutputTokens);
        Assert.Equal(1024, WalletOptions.DefaultEstimatedOutputTokens);
    }

    [Fact]
    public void Normalize_Wallets_Limits_NonFiniteOrNegativeResetToNull_ZeroAndPositiveKept()
    {
        var options = new OllamaRouterOptions
        {
            Wallets =
            {
                Agents =
                {
                    ["bad"] = new AgentWalletPolicyOptions
                    {
                        GlobalLimitUsd = double.NaN,
                        WindowLimitUsd = -0.01
                    },
                    ["infinite"] = new AgentWalletPolicyOptions
                    {
                        GlobalLimitUsd = double.PositiveInfinity,
                        WindowLimitUsd = double.NegativeInfinity
                    },
                    ["valid"] = new AgentWalletPolicyOptions
                    {
                        GlobalLimitUsd = 0, // a zero cap is legal (blocks everything immediately)
                        WindowLimitUsd = 12.5
                    }
                }
            }
        };

        options.Normalize();

        Assert.Null(options.Wallets.Agents["bad"].GlobalLimitUsd);
        Assert.Null(options.Wallets.Agents["bad"].WindowLimitUsd);
        Assert.Null(options.Wallets.Agents["infinite"].GlobalLimitUsd);
        Assert.Null(options.Wallets.Agents["infinite"].WindowLimitUsd);
        Assert.Equal(0, options.Wallets.Agents["valid"].GlobalLimitUsd);
        Assert.Equal(12.5, options.Wallets.Agents["valid"].WindowLimitUsd);
    }

    [Fact]
    public void Normalize_Wallets_WindowDays_LessThanOneResetsToNull_ValidKept()
    {
        var options = new OllamaRouterOptions
        {
            Wallets =
            {
                Agents =
                {
                    ["zero-days"] = new AgentWalletPolicyOptions { WindowLimitUsd = 5, WindowDays = 0 },
                    ["neg-days"] = new AgentWalletPolicyOptions { WindowLimitUsd = 5, WindowDays = -3 },
                    ["one-day"] = new AgentWalletPolicyOptions { WindowLimitUsd = 5, WindowDays = 1 },
                    ["week"] = new AgentWalletPolicyOptions { WindowLimitUsd = 5, WindowDays = 7 }
                }
            }
        };

        options.Normalize();

        Assert.Null(options.Wallets.Agents["zero-days"].WindowDays);
        Assert.Null(options.Wallets.Agents["neg-days"].WindowDays);
        Assert.Equal(1, options.Wallets.Agents["one-day"].WindowDays);
        Assert.Equal(7, options.Wallets.Agents["week"].WindowDays);
        // The limit fields stay independent (the cap is ACTIVE only when BOTH are set —
        // an evaluator-side conjunction that keeps normalization idempotent).
        Assert.Equal(5, options.Wallets.Agents["zero-days"].WindowLimitUsd);
    }

    [Fact]
    public void Normalize_Wallets_AgentKeys_ReKeyedCaseInsensitive_LongTruncated_BlankDropped_WildcardPreserved()
    {
        var longKey = new string('x', 300);
        var options = new OllamaRouterOptions
        {
            Wallets =
            {
                Agents =
                {
                    ["  MixedCase  "] = new AgentWalletPolicyOptions { GlobalLimitUsd = 1 },
                    [longKey] = new AgentWalletPolicyOptions { GlobalLimitUsd = 2 },
                    ["   "] = new AgentWalletPolicyOptions { GlobalLimitUsd = 3 }, // blank ⇒ DROPPED
                    [WalletOptions.WildcardKey] = new AgentWalletPolicyOptions { GlobalLimitUsd = 4 }
                }
            }
        };

        options.Normalize();

        // Keys are trimmed, case-insensitively keyed and (for long keys) truncated to the
        // AgentIdentity.KeyOf 256-char cap so policy keys align with statistics keys.
        Assert.Equal(StringComparer.OrdinalIgnoreCase, options.Wallets.Agents.Comparer);
        Assert.True(options.Wallets.Agents.ContainsKey("mixedcase"));
        Assert.True(options.Wallets.Agents.ContainsKey("MIXEDCASE"));
        Assert.True(options.Wallets.Agents.ContainsKey(longKey[..256]));
        Assert.False(options.Wallets.Agents.ContainsKey("_unattributed")); // a blank key NEVER becomes the well-known row
        Assert.Equal(3, options.Wallets.Agents.Count); // mixedcase + truncated + "*"

        // The wildcard template survives verbatim.
        Assert.Equal(4, options.Wallets.Agents[WalletOptions.WildcardKey].GlobalLimitUsd);
        Assert.Equal(1, options.Wallets.Agents["MixedCase"].GlobalLimitUsd);
        Assert.Equal(2, options.Wallets.Agents[longKey[..256]].GlobalLimitUsd);
    }

    [Fact]
    public void Normalize_Wallets_DoubleNormalizeIsIdempotent()
    {
        var options = new OllamaRouterOptions
        {
            Wallets =
            {
                EstimatedOutputTokens = -1,
                Agents =
                {
                    [" agent-a "] = new AgentWalletPolicyOptions
                    {
                        GlobalLimitUsd = -5,
                        WindowLimitUsd = double.NaN,
                        WindowDays = 0,
                        Enforcement = null
                    },
                    [WalletOptions.WildcardKey] = new AgentWalletPolicyOptions { GlobalLimitUsd = 9 }
                }
            }
        };

        options.Normalize();
        var first = CloneSnapshot(options);
        options.Normalize();
        var second = CloneSnapshot(options);

        Assert.Equal(first, second);
        Assert.Equal(WalletOptions.DefaultEstimatedOutputTokens, options.Wallets.EstimatedOutputTokens);
        Assert.Single(options.Wallets.Agents, pair => pair.Key != WalletOptions.WildcardKey);
        var policy = options.Wallets.Agents["agent-a"];
        Assert.Null(policy.GlobalLimitUsd);
        Assert.Null(policy.WindowLimitUsd);
        Assert.Null(policy.WindowDays);
        Assert.Equal(WalletEnforcement.Warn, policy.Enforcement);
        Assert.Equal(9, options.Wallets.Agents[WalletOptions.WildcardKey].GlobalLimitUsd);
    }

    [Fact]
    public void Normalize_Wallets_NullPolicyEntry_Dropped_ValidEntriesKept()
    {
        // An explicitly null policy entry (e.g. a JSON "agent": null) is DROPPED — Normalize
        // must never NRE on it; valid entries survive with their defaults applied.
        var options = new OllamaRouterOptions
        {
            Wallets =
            {
                Agents =
                {
                    ["null-agent"] = null!,
                    ["valid-agent"] = new AgentWalletPolicyOptions { GlobalLimitUsd = 3 }
                }
            }
        };

        options.Normalize();

        Assert.False(options.Wallets.Agents.ContainsKey("null-agent"));
        Assert.Equal(3, options.Wallets.Agents["valid-agent"].GlobalLimitUsd);
        Assert.Equal(WalletEnforcement.Warn, options.Wallets.Agents["valid-agent"].Enforcement);
    }

    [Fact]
    public void Normalize_ApiSecurity_KeyRotationHours_NonPositiveResetsToDefault_PositiveKept()
    {
        var zero = new OllamaRouterOptions { ApiSecurity = { DefaultKeyRotationHours = 0 } };
        var negative = new OllamaRouterOptions { ApiSecurity = { DefaultKeyRotationHours = -3 } };
        var positive = new OllamaRouterOptions { ApiSecurity = { DefaultKeyRotationHours = 48 } };

        zero.Normalize();
        negative.Normalize();
        positive.Normalize();

        Assert.Equal(24, zero.ApiSecurity.DefaultKeyRotationHours);
        Assert.Equal(24, negative.ApiSecurity.DefaultKeyRotationHours);
        Assert.Equal(48, positive.ApiSecurity.DefaultKeyRotationHours);
    }

    private static (int EstimatedOutputTokens, string Keys, string Payload) CloneSnapshot(OllamaRouterOptions options)
    {
        var wallets = options.Wallets;
        var keys = string.Join(",", wallets.Agents.Keys.OrderBy(k => k, StringComparer.Ordinal));
        var payload = string.Join(",", wallets.Agents.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k =>
        {
            var policy = wallets.Agents[k];
            return $"{policy.GlobalLimitUsd}|{policy.WindowLimitUsd}|{policy.WindowDays}|{policy.Enforcement}";
        }));
        return (wallets.EstimatedOutputTokens, keys, payload);
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly List<string> warnings;

        public CapturingLogger(List<string> warnings) => this.warnings = warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                warnings.Add(formatter(state, exception));
            }
        }
    }
}
