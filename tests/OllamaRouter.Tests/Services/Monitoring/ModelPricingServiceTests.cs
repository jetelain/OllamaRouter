using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Monitoring;

/// <summary>
/// Task #176 — <see cref="ModelPricingService"/>: the per-field precedence cascade
/// (PricingOptions.Models &gt; external file &gt; embedded table &gt; global fallback), name
/// normalization, embedded-table loading, external-file hot-reload + fail-open,
/// <see cref="IModelPricingService.ResolveCloudBaseline"/>, and the global-fallback mirror of
/// <c>MonitorStateBuilder.EffectiveRates</c>. Uses a temp directory for the external file and
/// <see cref="TestOptionsMonitor"/> for live option swaps; the embedded baseline resource is the
/// real 24-model table.
/// </summary>
public class ModelPricingServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _externalPath;

    public ModelPricingServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "task176-pricing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _externalPath = Path.Combine(_tempDir, "ollama-cloud-pricing.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Temp cleanup must never mask the test outcome.
        }
    }

    // ------------------------------------------------------------------
    //  Factories
    // ------------------------------------------------------------------

    private static ModelPricingService Service(
        OllamaRouterOptions options,
        string? externalPath,
        CapturingLogger? logger = null,
        IModelPricingDiscoveryService? discovery = null)
    {
        ILogger<ModelPricingService>? log = logger;
        return new ModelPricingService(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            externalPath,
            log ?? NullLogger<ModelPricingService>.Instance,
            discovery);
    }

    private void WriteExternal(string json) => File.WriteAllText(_externalPath, json);

    private const string ExternalBeam = """
        {
          "schemaVersion": 1,
          "source": "test",
          "scrapedAt": "2026-01-01T00:00:00Z",
          "currency": "USD",
          "models": {
            "beam": { "inputPricePerMillion": 8.8, "cachedInputPricePerMillion": null, "outputPricePerMillion": null }
          }
        }
        """;

    // ------------------------------------------------------------------
    //  Precedence cascade (per-field: config > external > embedded > global)
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveModel_Input_AllFourSources_ConfigWins()
    {
        // config=9.9, external=8.8, embedded(beam)=0.125, global=7.7 → config wins.
        WriteExternal(ExternalBeam);
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                PromptPricePerMillion = 7.7,
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["beam"] = new ModelPricingOptions { InputPricePerMillion = 9.9 }
                }
            }
        };

        var rates = Service(options, _externalPath).ResolveModel("beam");

        Assert.Equal(9.9, rates.Input);
    }

    [Fact]
    public void ResolveModel_Input_NoConfig_ExternalWinsOverEmbedded()
    {
        // no config, external=8.8, embedded(beam)=0.125, global=7.7 → external wins.
        WriteExternal(ExternalBeam);
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PromptPricePerMillion = 7.7 } };

        var rates = Service(options, _externalPath).ResolveModel("beam");

        Assert.Equal(8.8, rates.Input);
    }

    [Fact]
    public void ResolveModel_Input_NoConfigNoExternal_EmbeddedWins()
    {
        // no config, no external, embedded(beam)=0.125, global=7.7 → embedded wins.
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PromptPricePerMillion = 7.7 } };

        var rates = Service(options, externalPath: null).ResolveModel("beam");

        Assert.Equal(0.125, rates.Input);
        Assert.Equal(0.015, rates.Cached);
        Assert.Equal(0.4, rates.Output);
    }

    [Fact]
    public void ResolveModel_Input_ModelNotInTables_GlobalFallback()
    {
        // model absent from config + external + embedded → global Prompt.
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PromptPricePerMillion = 7.7 } };

        var rates = Service(options, externalPath: null).ResolveModel("zzz-unknown-model");

        Assert.Equal(7.7, rates.Input);
    }

    [Fact]
    public void ResolveModel_OutputField_CascadeConfigExternalEmbeddedGlobal()
    {
        // Output cascade: config>external>embedded>global, using a model present in embedded.
        // embedded beam output=0.4.
        var external = """
            { "models": { "beam": { "outputPricePerMillion": 3.3 } } }
            """;
        WriteExternal(external);
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                CompletionPricePerMillion = 1.1,
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["beam"] = new ModelPricingOptions { OutputPricePerMillion = 5.5 }
                }
            }
        };

        // config output wins.
        Assert.Equal(5.5, Service(options, _externalPath).ResolveModel("beam").Output);

        // remove config output → external wins.
        options.Pricing!.Models!["beam"] = new ModelPricingOptions();
        Assert.Equal(3.3, Service(options, _externalPath).ResolveModel("beam").Output);

        // no external → embedded (0.4).
        options.Pricing!.CompletionPricePerMillion = 1.1;
        Assert.Equal(0.4, Service(options, externalPath: null).ResolveModel("beam").Output);
    }

    [Fact]
    public void ResolveModel_CachedField_CascadeIncludesGlobalCached()
    {
        // Cached cascade: config>external>embedded>global.Cached.
        var external = """
            { "models": { "beam": { "cachedInputPricePerMillion": 2.2 } } }
            """;
        WriteExternal(external);
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                CachedPromptPricePerMillion = 1.1,
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["beam"] = new ModelPricingOptions { CachedInputPricePerMillion = 4.4 }
                }
            }
        };

        Assert.Equal(4.4, Service(options, _externalPath).ResolveModel("beam").Cached);

        options.Pricing!.Models!["beam"] = new ModelPricingOptions();
        Assert.Equal(2.2, Service(options, _externalPath).ResolveModel("beam").Cached);
    }

    // ------------------------------------------------------------------
    //  Per-field fallback (null in a table entry → lower source; cached → input)
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveModel_ClefStyle_NullCachedOutput_FallsBackToInputThenGlobal()
    {
        // embedded clef = (0.24, null, null); no config/external; global unset.
        var rates = Service(new OllamaRouterOptions(), externalPath: null).ResolveModel("clef");

        Assert.Equal(0.24, rates.Input);
        // cached: every source null → falls back to the resolved INPUT (0.24).
        Assert.Equal(0.24, rates.Cached);
        // output: every source null → global Completion ?? Flat ?? 0 = 0.
        Assert.Equal(0.0, rates.Output);
    }

    [Fact]
    public void ResolveModel_PartialConfigEntry_LeavesCachedOutputToLowerSources()
    {
        // config beam = { Input=5.0 } only; embedded beam = (0.125, 0.015, 0.4); no external.
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["beam"] = new ModelPricingOptions { InputPricePerMillion = 5.0 }
                }
            }
        };

        var rates = Service(options, externalPath: null).ResolveModel("beam");

        Assert.Equal(5.0, rates.Input);       // config
        Assert.Equal(0.015, rates.Cached);    // config cached null → embedded
        Assert.Equal(0.4, rates.Output);      // config output null → embedded
    }

    // ------------------------------------------------------------------
    //  Name normalization
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveModel_CaseInsensitive_MatchesEmbedded()
    {
        // gpt-oss:20b embedded = (0.07, 0.035, 0.3); lookup is case-insensitive.
        var rates = Service(new OllamaRouterOptions(), externalPath: null).ResolveModel("GPT-OSS:20B");

        Assert.Equal(0.07, rates.Input);
        Assert.Equal(0.035, rates.Cached);
        Assert.Equal(0.3, rates.Output);
    }

    [Fact]
    public void ResolveModel_CloudSuffixStripped_ColonAndDash()
    {
        // deepseek-v4.1-flash embedded input=0.3; :cloud and -cloud both strip.
        var svc = Service(new OllamaRouterOptions(), externalPath: null);
        Assert.Equal(0.3, svc.ResolveModel("deepseek-v4.1-flash:cloud").Input);
        Assert.Equal(0.3, svc.ResolveModel("deepseek-v4.1-flash-cloud").Input);
        Assert.Equal(0.3, svc.ResolveModel("DEEPSEEK-V4.1-FLASH:CLOUD").Input);
    }

    [Fact]
    public void ResolveModel_TagPreserved_NonCloudTagsNotStripped()
    {
        var svc = Service(new OllamaRouterOptions(), externalPath: null);

        // gpt-oss:20b keeps :20b (in table) → embedded rates.
        Assert.Equal(0.07, svc.ResolveModel("gpt-oss:20b").Input);

        // beam:latest does NOT match beam (tag preserved) → global fallback (all 0).
        var rates = svc.ResolveModel("beam:latest");
        Assert.Equal(0.0, rates.Input);
        Assert.Equal(0.0, rates.Cached);
        Assert.Equal(0.0, rates.Output);
    }

    [Fact]
    public void ResolveModel_TrimWhitespace()
    {
        var svc = Service(new OllamaRouterOptions(), externalPath: null);
        Assert.Equal(0.125, svc.ResolveModel("  beam  ").Input);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveModel_NullOrWhitespace_FallsBackToGlobal(string? name)
    {
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PricePerMillion = 2.5 } };
        var rates = Service(options, externalPath: null).ResolveModel(name);

        Assert.Equal(2.5, rates.Input);
        Assert.Equal(2.5, rates.Cached);
        Assert.Equal(2.5, rates.Output);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("beam", "beam")]
    [InlineData("  beam  ", "beam")]
    [InlineData("beam:cloud", "beam")]
    [InlineData("BEAM:CLOUD", "BEAM")]
    [InlineData("beam-cloud", "beam")]
    [InlineData("deepseek-v4.1-flash:cloud", "deepseek-v4.1-flash")]
    [InlineData("deepseek-v4.1-flash-cloud", "deepseek-v4.1-flash")]
    [InlineData("gpt-oss:20b", "gpt-oss:20b")]
    [InlineData("GPT-OSS:20B", "GPT-OSS:20B")]
    [InlineData("beam:latest", "beam:latest")]
    [InlineData(":cloud", null)]
    [InlineData("-cloud", null)]
    [InlineData("cloud", "cloud")]
    public static void NormalizeForLookup_Rules(string? input, string? expected)
    {
        Assert.Equal(expected, ModelPricingService.NormalizeForLookup(input));
    }

    // ------------------------------------------------------------------
    //  Embedded table loading (the real 24-model resource)
    // ------------------------------------------------------------------

    [Fact]
    public void EmbeddedResource_ManifestNameResolves_AndIsComplete()
    {
        var assembly = typeof(ModelPricingService).Assembly;
        using var stream = assembly.GetManifestResourceStream(ModelPricingService.EmbeddedResourceName)
            ?? throw new InvalidOperationException("embedded resource not found");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();

        var table = System.Text.Json.JsonSerializer.Deserialize(
            json, OllamaRouter.Serialization.OllamaRouterJsonSerializerContext.Default.OllamaCloudPricingTable)!;

        Assert.NotNull(table.Models);
        // 24 models scraped 2026-11-29.
        Assert.Equal(24, table.Models!.Count);

        // Anchor values.
        Assert.Equal(0.07, table.Models["gpt-oss:20b"].InputPricePerMillion);
        Assert.Equal(0.035, table.Models["gpt-oss:20b"].CachedInputPricePerMillion);
        Assert.Equal(0.3, table.Models["gpt-oss:20b"].OutputPricePerMillion);

        var offPeak = table.Models["deepseek-v4.1-flash"].OffPeak;
        Assert.NotNull(offPeak);
        Assert.Equal(0.15, offPeak!.InputPricePerMillion);
        Assert.Equal(0.003, offPeak.CachedInputPricePerMillion);
        Assert.Equal(0.6, offPeak.OutputPricePerMillion);

        // clef nulls.
        Assert.Equal(0.24, table.Models["clef"].InputPricePerMillion);
        Assert.Null(table.Models["clef"].CachedInputPricePerMillion);
        Assert.Null(table.Models["clef"].OutputPricePerMillion);

        // All rates finite and >= 0; no key ends with :cloud/-cloud.
        foreach (var (key, entry) in table.Models)
        {
            Assert.All(new[] { entry.InputPricePerMillion, entry.CachedInputPricePerMillion, entry.OutputPricePerMillion },
                r =>
                {
                    if (r is { } v)
                    {
                        Assert.True(double.IsFinite(v) && v >= 0, $"{key} rate {v} not finite/>=0");
                    }
                });
            Assert.False(key.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase), $"{key} ends with :cloud");
            Assert.False(key.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase), $"{key} ends with -cloud");
        }
    }

    // ------------------------------------------------------------------
    //  AOT / JSON context round-trip (source-generated, no reflection)
    // ------------------------------------------------------------------

    [Fact]
    public void AotContext_DeserializesTable_UnknownPropertiesIgnored()
    {
        const string sample = """
            {
              "schemaVersion": 1,
              "source": "https://example.com",
              "scrapedAt": "2026-11-29T00:00:00Z",
              "currency": "USD",
              "someUnknownProperty": [1, 2, 3],
              "models": {
                "gpt-oss:20b": {
                  "inputPricePerMillion": 0.07,
                  "cachedInputPricePerMillion": 0.035,
                  "outputPricePerMillion": 0.3,
                  "someUnknownModelProp": true
                },
                "clef": { "inputPricePerMillion": 0.24 }
              }
            }
            """;

        var table = System.Text.Json.JsonSerializer.Deserialize(
            sample, OllamaRouter.Serialization.OllamaRouterJsonSerializerContext.Default.OllamaCloudPricingTable)!;

        Assert.Equal(1, table.SchemaVersion);
        Assert.Equal("USD", table.Currency);
        Assert.NotNull(table.Models);
        Assert.Equal(2, table.Models!.Count);
        Assert.Equal(0.07, table.Models["gpt-oss:20b"].InputPricePerMillion);
        Assert.Equal(0.035, table.Models["gpt-oss:20b"].CachedInputPricePerMillion);
        Assert.Equal(0.3, table.Models["gpt-oss:20b"].OutputPricePerMillion);
        // clef: only input present → cached/output null.
        Assert.Equal(0.24, table.Models["clef"].InputPricePerMillion);
        Assert.Null(table.Models["clef"].CachedInputPricePerMillion);
        Assert.Null(table.Models["clef"].OutputPricePerMillion);
    }

    // ------------------------------------------------------------------
    //  External file: hot-reload + fail-open
    // ------------------------------------------------------------------

    [Fact]
    public void ExternalFile_Absent_EmbeddedApplies()
    {
        // externalPath points at a NON-existent file → embedded applies, no throw.
        var missing = Path.Combine(_tempDir, "does-not-exist.json");
        var svc = Service(new OllamaRouterOptions(), missing);

        Assert.Equal(0.125, svc.ResolveModel("beam").Input);
    }

    [Fact]
    public void ExternalFile_Corrupt_KeepsLastValid_AndLogsError_NoThrow()
    {
        var logger = new CapturingLogger();
        WriteExternal(ExternalBeam); // valid: beam input=8.8
        var svc = Service(new OllamaRouterOptions(), _externalPath, logger);

        Assert.Equal(8.8, svc.ResolveModel("beam").Input); // first read (valid)

        // Now corrupt the file (force a distinct mtime so the reload triggers).
        File.WriteAllText(_externalPath, "{ this is not valid json !!!");
        File.SetLastWriteTimeUtc(_externalPath, DateTime.UtcNow.AddMinutes(5));

        // Must NOT throw; must keep the last valid snapshot (8.8) and log an error.
        var input = svc.ResolveModel("beam").Input;
        Assert.Equal(8.8, input);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void ExternalFile_MtimeChange_NewValuesOnNextResolve()
    {
        WriteExternal(ExternalBeam); // beam input=8.8
        var svc = Service(new OllamaRouterOptions(), _externalPath);
        Assert.Equal(8.8, svc.ResolveModel("beam").Input);

        // Write a new valid value and force a later mtime (dodge clock granularity).
        File.WriteAllText(_externalPath, """
            { "models": { "beam": { "inputPricePerMillion": 2.2 } } }
            """);
        File.SetLastWriteTimeUtc(_externalPath, DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(2.2, svc.ResolveModel("beam").Input);
    }

    [Fact]
    public void ExternalFile_Deleted_EmbeddedApplies_Silently()
    {
        WriteExternal(ExternalBeam);
        var logger = new CapturingLogger();
        var svc = Service(new OllamaRouterOptions(), _externalPath, logger);
        Assert.Equal(8.8, svc.ResolveModel("beam").Input);

        File.Delete(_externalPath);

        // Deleted → snapshot cleared, embedded applies, and NO error is logged (absence is normal).
        Assert.Equal(0.125, svc.ResolveModel("beam").Input);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void ExternalFile_OverridesEmbedded_CaseInsensitiveKey()
    {
        // External key uses a different case + :cloud suffix; must match lookup "beam".
        WriteExternal("""
            { "models": { "BEAM:CLOUD": { "inputPricePerMillion": 6.6 } } }
            """);
        var svc = Service(new OllamaRouterOptions(), _externalPath);

        Assert.Equal(6.6, svc.ResolveModel("beam").Input);
    }

    // ------------------------------------------------------------------
    //  ResolveCloudBaseline
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveCloudBaseline_DefaultModelInTable_ReturnsModelRates()
    {
        var options = new OllamaRouterOptions { CloudOverflow = new CloudOverflowOptions { DefaultModel = "gpt-oss:20b" } };
        var rates = Service(options, externalPath: null).ResolveCloudBaseline();

        Assert.Equal(0.07, rates.Input);
        Assert.Equal(0.035, rates.Cached);
        Assert.Equal(0.3, rates.Output);
    }

    [Fact]
    public void ResolveCloudBaseline_DefaultModelUnpriced_GlobalFallback()
    {
        var options = new OllamaRouterOptions
        {
            CloudOverflow = new CloudOverflowOptions { DefaultModel = "some-unpriced-model" },
            Pricing = new PricingOptions { PromptPricePerMillion = 1.5, CompletionPricePerMillion = 4.5 }
        };

        var rates = Service(options, externalPath: null).ResolveCloudBaseline();

        Assert.Equal(1.5, rates.Input);
        Assert.Equal(4.5, rates.Output);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveCloudBaseline_DefaultModelNullOrEmpty_GlobalFallback(string? defaultModel)
    {
        var options = new OllamaRouterOptions
        {
            CloudOverflow = new CloudOverflowOptions { DefaultModel = defaultModel },
            Pricing = new PricingOptions { PricePerMillion = 3.0 }
        };

        var rates = Service(options, externalPath: null).ResolveCloudBaseline();

        Assert.Equal(3.0, rates.Input);
        Assert.Equal(3.0, rates.Cached);
        Assert.Equal(3.0, rates.Output);
    }

    [Fact]
    public void ResolveCloudBaseline_PricingNull_AllZeros()
    {
        var options = new OllamaRouterOptions
        {
            CloudOverflow = new CloudOverflowOptions { DefaultModel = "some-unpriced-model" },
            Pricing = null
        };

        var rates = Service(options, externalPath: null).ResolveCloudBaseline();

        Assert.Equal(0.0, rates.Input);
        Assert.Equal(0.0, rates.Cached);
        Assert.Equal(0.0, rates.Output);
    }

    // ------------------------------------------------------------------
    //  Global-fallback mirror (parity with MonitorStateBuilder.EffectiveRates)
    // ------------------------------------------------------------------

    [Fact]
    public void GlobalFallback_FlatPricePerMillion_AppliesToInputAndOutput()
    {
        // Only PricePerMillion set (flat) → input=output=flat, cached=input (EffectiveRates parity).
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PricePerMillion = 1.0 } };
        var rates = Service(options, externalPath: null).ResolveModel("unknown-model");

        Assert.Equal(1.0, rates.Input);
        Assert.Equal(1.0, rates.Cached);
        Assert.Equal(1.0, rates.Output);
    }

    [Fact]
    public void GlobalFallback_PromptCompletionCached_ResolvedPerField()
    {
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                PromptPricePerMillion = 2.0,
                CompletionPricePerMillion = 3.0,
                CachedPromptPricePerMillion = 0.5
            }
        };

        var rates = Service(options, externalPath: null).ResolveModel("unknown-model");

        Assert.Equal(2.0, rates.Input);
        Assert.Equal(0.5, rates.Cached);
        Assert.Equal(3.0, rates.Output);
    }

    [Fact]
    public void GlobalFallback_NoPricingSection_AllZeros()
    {
        var rates = Service(new OllamaRouterOptions(), externalPath: null).ResolveModel("unknown-model");

        Assert.Equal(0.0, rates.Input);
        Assert.Equal(0.0, rates.Cached);
        Assert.Equal(0.0, rates.Output);
    }

    // ------------------------------------------------------------------
    //  Task #177: target-scoped resolution (config target:model > config model >
    //  discovered > external > embedded > global, per-field)
    // ------------------------------------------------------------------

    /// <summary>
    /// Records the canonical OpenRouter-style rates for (target, "beam") — beam is ALSO in
    /// the embedded table (input 0.125 / cached 0.015 / output 0.4), so discovered-vs-embedded
    /// precedence is observable on the same model.
    /// </summary>
    private static IModelPricingDiscoveryService DiscoveryWithBeam(string target = "openrouter")
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels(target, (JsonArray)JsonNode.Parse("""
            [ {"id": "beam", "pricing": {"prompt": "0.0000015", "completion": "0.0000030", "input_cache_read": "0.00000075"}} ]
            """)!);
        return svc;
    }

    [Fact]
    public void ResolveModel_TargetScoped_ConfigTargetModelKey_WinsOverEverything()
    {
        // AC6: Pricing:Models["target:model"] beats config model > discovered > external >
        // embedded > global — per field. config "openrouter:beam" input = 11.1.
        WriteExternal(ExternalBeam); // external beam input = 8.8
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                PromptPricePerMillion = 7.7,
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["beam"] = new ModelPricingOptions { InputPricePerMillion = 9.9 },
                    ["openrouter:beam"] = new ModelPricingOptions { InputPricePerMillion = 11.1 }
                }
            }
        };

        var svc = Service(options, _externalPath, discovery: DiscoveryWithBeam()); // discovered input = 1.5
        var rates = svc.ResolveModel("openrouter", "beam");

        Assert.Equal(11.1, rates.Input);
    }

    [Fact]
    public void ResolveModel_TargetScoped_NoTargetKey_ConfigModelKeyWinsOverDiscovered()
    {
        // AC6: config Pricing:Models[model] beats discovered for the same field.
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["beam"] = new ModelPricingOptions { InputPricePerMillion = 9.9 }
                }
            }
        };

        var svc = Service(options, externalPath: null, discovery: DiscoveryWithBeam()); // discovered input = 1.5

        Assert.Equal(9.9, svc.ResolveModel("openrouter", "beam").Input);
    }

    [Fact]
    public void ResolveModel_TargetScoped_NoConfig_DiscoveredWinsOverExternalAndEmbedded()
    {
        // AC6: with no config overrides, the discovered (1.5, 0.75, 3.0) beats external
        // (8.8, -, -) and embedded (0.125, 0.015, 0.4) for every field.
        WriteExternal(ExternalBeam);
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PromptPricePerMillion = 7.7 } };

        var svc = Service(options, _externalPath, discovery: DiscoveryWithBeam());
        var rates = svc.ResolveModel("openrouter", "beam");

        Assert.Equal(1.5, rates.Input);
        Assert.Equal(0.75, rates.Cached);
        Assert.Equal(3.0, rates.Output);
    }

    [Fact]
    public void ResolveModel_TargetScoped_NoDiscoveredEntry_FallsToExternalThenEmbedded()
    {
        // AC6/AC5: the target was recorded but has NO entry for this model → external wins
        // (8.8); with no external → embedded (0.125).
        WriteExternal(ExternalBeam);
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PromptPricePerMillion = 7.7 } };
        var emptyDiscovery = new ModelPricingDiscoveryService(); // nothing recorded

        Assert.Equal(8.8, Service(options, _externalPath, discovery: emptyDiscovery).ResolveModel("openrouter", "beam").Input);
        Assert.Equal(0.125, Service(options, externalPath: null, discovery: emptyDiscovery).ResolveModel("openrouter", "beam").Input);
    }

    [Fact]
    public void ResolveModel_TargetScoped_PartialTargetConfig_OtherFieldsGoToLowerSources()
    {
        // AC6: a target:model override of ONLY input leaves cached + output to the lower
        // sources — here the discovered entry (input 1.5 is overridden; cached 0.75 +
        // output 3.0 apply).
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                PromptPricePerMillion = 7.7,
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["openrouter:beam"] = new ModelPricingOptions { InputPricePerMillion = 11.1 }
                }
            }
        };

        var svc = Service(options, externalPath: null, discovery: DiscoveryWithBeam());
        var rates = svc.ResolveModel("openrouter", "beam");

        Assert.Equal(11.1, rates.Input); // config target:model
        Assert.Equal(0.75, rates.Cached); // discovered (config cached null)
        Assert.Equal(3.0, rates.Output);  // discovered (config output null)
    }

    [Fact]
    public void ResolveModel_TargetScoped_TargetNameNull_TargetSourcesNotConsulted()
    {
        // Both the "target:model" config key and the discovered entry exist, but a null
        // targetName must ignore BOTH (the #176 cascade is unchanged): embedded beam wins.
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["openrouter:beam"] = new ModelPricingOptions { InputPricePerMillion = 11.1 }
                }
            }
        };

        var svc = Service(options, externalPath: null, discovery: DiscoveryWithBeam());

        Assert.Equal(0.125, svc.ResolveModel(null, "beam").Input);   // 2-arg, null target
        Assert.Equal(0.125, svc.ResolveModel("beam").Input);        // 1-arg delegation
    }

    [Fact]
    public void ResolveModel_Delegation_1ArgIsByteIdenticalWithDiscoveryPresent()
    {
        // AC8: with discovery + target config keys present, the 1-arg overload must produce
        // exactly the same (Input, Cached, Output) as the 2-arg call with a null target —
        // for models with AND without discovered entries.
        var options = new OllamaRouterOptions { Pricing = new PricingOptions { PricePerMillion = 2.5 } };
        var svc = Service(options, externalPath: null, discovery: DiscoveryWithBeam());

        var oneArg = svc.ResolveModel("beam");
        var twoArg = svc.ResolveModel(null, "beam");
        Assert.Equal(oneArg, twoArg);

        // A model with NO discovered entry resolves identically through both overloads.
        var plain = svc.ResolveModel("zzz-unknown");
        Assert.Equal(plain, svc.ResolveModel(null, "zzz-unknown"));
        Assert.Equal(2.5, plain.Input);
    }

    [Fact]
    public void ResolveModel_TargetScoped_OllamaTargetName_NoDiscoveredEntries_FallsThrough()
    {
        // An Ollama target name has no discovered entries (discovery records only non-Ollama
        // /models harvests) and no config keys → the unchanged #176 cascade applies.
        var discovery = DiscoveryWithBeam();
        var svc = Service(new OllamaRouterOptions(), externalPath: null, discovery: discovery);

        var rates = svc.ResolveModel("Desktop", "beam");
        Assert.Equal(0.125, rates.Input);   // embedded
        Assert.Equal(0.015, rates.Cached);  // embedded
        Assert.Equal(0.4, rates.Output);    // embedded
        Assert.Null(discovery.TryGet("Desktop", "beam")); // nothing recorded for the Ollama target
    }

    [Fact]
    public void ResolveModel_TargetScoped_TargetName_CaseInsensitiveAndTrimmed()
    {
        // The target is recorded as "OpenRouter" and the config key normalized as
        // "OPENROUTER:beam"; a padded, differently-cased target name resolves both sources.
        WriteExternal(ExternalBeam); // external beam input = 8.8 (the discovered-free check)
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions
            {
                Models = new Dictionary<string, ModelPricingOptions>
                {
                    ["OPENROUTER:beam"] = new ModelPricingOptions { OutputPricePerMillion = 42.0 }
                }
            }
        };
        options.Normalize(); // whole-key normalization as the options binder would do

        var svc = Service(options, _externalPath, discovery: DiscoveryWithBeam("OpenRouter"));
        var rates = svc.ResolveModel(" openrouter ", "beam");

        Assert.Equal(42.0, rates.Output);  // config "openrouter:beam" (case-insensitive)
        Assert.Equal(1.5, rates.Input);    // discovered ("OpenRouter" table, case-insensitive)
        Assert.Equal(0.75, rates.Cached);  // discovered
    }

    [Fact]
    public void ResolveModel_TargetScoped_DiscoveredCachedFallsBackToResolvedInput()
    {
        // A discovered entry with only an input rate: the cached field falls back through
        // (no external / embedded entry for this unlisted model) to the resolved INPUT,
        // mirroring the #176 semantics.
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("provider", (JsonArray)JsonNode.Parse("""
            [ {"id": "free-model", "pricing": {"prompt": "0.0000015"}} ]
            """)!);
        var service = Service(new OllamaRouterOptions(), externalPath: null, discovery: svc);

        var rates = service.ResolveModel("provider", "free-model");

        Assert.Equal(1.5, rates.Input);
        Assert.Equal(1.5, rates.Cached); // unresolved cached values cached tokens at the input rate
        Assert.Equal(0.0, rates.Output); // every source null → global fallback (unset = 0)
    }

    // ------------------------------------------------------------------
    //  Task #178: HasUsablePricing (the cost-section visibility gate, D2). The embedded
    //  baseline ships with the product, so EVERY fact below is true — including with no
    //  global rates configured at all (which is why the cost section surfaces even when the
    //  user never set a token price since #178).
    // ------------------------------------------------------------------

    [Fact]
    public void HasUsablePricing_EmbeddedOnly_NoGlobalNoExternalNoDiscovery_True()
    {
        // The embedded baseline table is non-empty ⇒ usable pricing even with no global rate,
        // no external file and no discovery (the intended D2 consequence).
        var service = Service(new OllamaRouterOptions(), externalPath: null);

        Assert.True(service.HasUsablePricing);
    }

    [Fact]
    public void HasUsablePricing_GlobalOnly_True()
    {
        var options = new OllamaRouterOptions
        {
            Pricing = new PricingOptions { PricePerMillion = 1.0 }
        };
        var service = Service(options, externalPath: null);

        Assert.True(service.HasUsablePricing);
    }

    [Fact]
    public void HasUsablePricing_ExternalFileOnly_True()
    {
        WriteExternal(ExternalBeam);
        var service = Service(new OllamaRouterOptions(), externalPath: _externalPath);

        Assert.True(service.HasUsablePricing);
    }

    [Fact]
    public void HasUsablePricing_DiscoveryOnly_True()
    {
        var discovery = new ModelPricingDiscoveryService();
        discovery.RecordModels("provider", (JsonArray)JsonNode.Parse("""
            [ {"id": "free-model", "pricing": {"prompt": "0.0000015"}} ]
            """)!);
        var service = Service(new OllamaRouterOptions(), externalPath: null, discovery: discovery);

        Assert.True(service.HasUsablePricing);
    }

    // ------------------------------------------------------------------
    //  Capturing logger (Microsoft.Extensions.Logging.ILogger<ModelPricingService>)
    // ------------------------------------------------------------------

    private sealed class CapturingLogger : ILogger<ModelPricingService>
    {
        private readonly object _gate = new();

        internal List<(LogLevel Level, string Message)> Entries { get; } = [];

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
