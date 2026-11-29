using System.Text.Json.Nodes;
using OllamaRouter.Services.Monitoring;

namespace OllamaRouter.Tests.Services.Monitoring;

/// <summary>
/// Task #177 — <see cref="ModelPricingDiscoveryService"/>: OpenRouter-style
/// <c>/models</c> payload parsing (per-token <c>pricing.prompt</c> /
/// <c>pricing.completion</c> / <c>pricing.input_cache_read</c> as JSON strings AND numbers →
/// per-1M conversion via × 1_000_000), free-"0" rates, malformed-pricing robustness
/// (missing / null / wrong-shape / non-numeric / negative fields — never throws),
/// upsert-only never-clear store semantics (stale retention), case-insensitive +
/// <c>:cloud</c>-stripped (target, model) lookups, and target scoping. Pure in-memory +
/// static parser — no HTTP.
/// </summary>
public class ModelPricingDiscoveryServiceTests
{
    // OpenRouter's canonical gpt-4o /models entry: per-token STRING pricing plus the unknown
    // properties OpenRouter actually sends (request / image / web_search / internal_reasoning /
    // input_cache_write) — all of which must be IGNORED (decision D7 forward-compatibility).
    // NOTE: completion is "0.0000015" so the AC1 fixture resolves to the AC1-asserted rates
    // input 0.5 / cached 0.125 / output 1.5 per 1M (the spec's illustrative "0.00000015"
    // would convert to 0.15, contradicting its own × 1_000_000 rule).
    private const string OpenRouterGpt4o = """
        {
          "id": "openai/gpt-4o",
          "name": "GPT-4o",
          "created": 1715558400,
          "owned_by": "openai",
          "pricing": {
            "prompt": "0.0000005",
            "completion": "0.0000015",
            "request": "0",
            "image": "null",
            "web_search": "0.01",
            "internal_reasoning": "0.0000006",
            "input_cache_read": "0.000000125",
            "input_cache_write": "0.000000625"
          }
        }
        """;

    private static JsonArray ParseArray(string itemsJson) => (JsonNode.Parse(itemsJson) as JsonArray)!;

    private static JsonObject ParseObject(string json) => (JsonNode.Parse(json) as JsonObject)!;

    // ------------------------------------------------------------------
    //  Parser: string + numeric rates, conversion math (AC1, AC2)
    // ------------------------------------------------------------------

    [Fact]
    public void TryExtractPricing_OpenRouterStringRates_ConvertsPerTokenToPerMillion()
    {
        // AC1: the canonical OpenRouter string shape resolves to (0.5, 0.125, 1.5) per 1M.
        var entry = ModelPricingDiscoveryService.TryExtractPricing(ParseObject(OpenRouterGpt4o));

        Assert.NotNull(entry);
        Assert.Equal(0.5, entry!.InputPricePerMillion);
        Assert.Equal(0.125, entry.CachedInputPricePerMillion);
        Assert.Equal(1.5, entry.OutputPricePerMillion);
    }

    [Fact]
    public void TryExtractPricing_NumericRates_IdenticalConversion()
    {
        // AC2: JSON numeric values convert identically to the string shape.
        var node = ParseObject("""
            {
              "id": "openai/gpt-4o",
              "pricing": {
                "prompt": 0.0000005,
                "completion": 0.0000015,
                "input_cache_read": 0.000000125
              }
            }
            """);

        var entry = ModelPricingDiscoveryService.TryExtractPricing(node);

        Assert.NotNull(entry);
        Assert.Equal(0.5, entry!.InputPricePerMillion);
        Assert.Equal(0.125, entry.CachedInputPricePerMillion);
        Assert.Equal(1.5, entry.OutputPricePerMillion);
    }

    [Fact]
    public void TryExtractPricing_StringFormats_ExponentWhitespaceTrimmed()
    {
        // InvariantCulture decimal parse (NumberStyles.Float): exponent + surrounding
        // whitespace are legal in OpenRouter-style strings.
        Assert.Equal(0.5, TrySingle("  5e-7  "));
        Assert.Equal(0.25, TrySingle("0.00000025"));
        Assert.Equal(3.0, TrySingle("0.000003"));
    }

    private static double? TrySingle(string prompt)
    {
        var quoted = System.Text.Json.JsonSerializer.Serialize(prompt);
        var node = ParseObject("{\"id\":\"m\",\"pricing\":{\"prompt\":" + quoted + "}}");
        return ModelPricingDiscoveryService.TryExtractPricing(node)?.InputPricePerMillion;
    }

    // ------------------------------------------------------------------
    //  Free "0" rates (AC3)
    // ------------------------------------------------------------------

    [Fact]
    public void TryExtractPricing_FreeModel_ZeroIsAValidKeptRate()
    {
        // "0" (string) and 0 (number) are VALID free rates — kept as exact 0.0, not clamped
        // to null (mirrors #176's ClampRate contract).
        var str = ModelPricingDiscoveryService.TryExtractPricing(ParseObject(
            """{"id":"free","pricing":{"prompt":"0","completion":"0","input_cache_read":"0"}}"""));
        Assert.NotNull(str);
        Assert.Equal(0.0, str!.InputPricePerMillion);
        Assert.Equal(0.0, str.CachedInputPricePerMillion);
        Assert.Equal(0.0, str.OutputPricePerMillion);

        var num = ModelPricingDiscoveryService.TryExtractPricing(ParseObject(
            """{"id":"free","pricing":{"prompt":0,"completion":0}}"""));
        Assert.NotNull(num);
        Assert.Equal(0.0, num!.InputPricePerMillion);
        Assert.Equal(0.0, num.OutputPricePerMillion);
        Assert.Null(num.CachedInputPricePerMillion); // absent field → null (not 0)
    }

    // ------------------------------------------------------------------
    //  Malformed robustness (AC4)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("""{"id":"m"}""")]                                            // pricing missing
    [InlineData("""{"id":"m","pricing":null}""")]                              // pricing null
    [InlineData("""{"id":"m","pricing":"0.5"}""")]                             // pricing string
    [InlineData("""{"id":"m","pricing":[1]}""")]                               // pricing array
    [InlineData("""{"id":"m","pricing":3}""")]                                 // pricing number
    [InlineData("""{"id":"m","pricing":{"image":"null"}}""")]                  // unknown-only fields
    [InlineData("""{"id":"m","pricing":{"prompt":null,"completion":null,"input_cache_read":null}}""")] // all null
    [InlineData("""{"id":"m","pricing":{"prompt":"abc"}}""")]                  // non-numeric string
    [InlineData("""{"id":"m","pricing":{"prompt":"NaN"}}""")]                  // decimal cannot be NaN
    [InlineData("""{"id":"m","pricing":{"prompt":"Infinity"}}""")]             // decimal cannot be Infinity
    [InlineData("""{"id":"m","pricing":{"prompt":-0.0000005}}""")]             // negative number
    [InlineData("""{"id":"m","pricing":{"prompt":"-0.0000005"}}""")]           // negative string
    [InlineData("""{"id":"m","pricing":{"prompt":true}}""")]                   // boolean
    [InlineData("""{"pricing":{"prompt":"0.0000005"}}""")]                     // missing id
    [InlineData("""{"id":"   ","pricing":{"prompt":"0.0000005"}}""")]          // blank id
    [InlineData("""{"id":123,"pricing":{"prompt":"0.0000005"}}""")]            // non-string id
    [InlineData("""{"id":null,"pricing":{"prompt":"0.0000005"}}""")]           // null id
    public void TryExtractPricing_MalformedInput_NoEntry(string modelJson)
    {
        Assert.Null(ModelPricingDiscoveryService.TryExtractPricing(ParseObject(modelJson)));
    }

    [Fact]
    public void TryExtractPricing_PartiallyInvalidFields_ValidFieldsKept()
    {
        // prompt non-numeric → null; completion negative → clamped null; input_cache_read
        // valid → kept. At least one valid field → the model IS stored (per-field nulls).
        var entry = ModelPricingDiscoveryService.TryExtractPricing(ParseObject("""
            {
              "id": "partial",
              "pricing": { "prompt": "abc", "completion": -0.000001, "input_cache_read": "0.000000125" }
            }
            """));

        Assert.NotNull(entry);
        Assert.Null(entry!.InputPricePerMillion);
        Assert.Equal(0.125, entry.CachedInputPricePerMillion);
        Assert.Null(entry.OutputPricePerMillion);
    }

    [Fact]
    public void RecordModels_MalformedPayload_NeverThrows_OthersStillRecorded()
    {
        // AC4: a payload mixing every malformation with valid entries never throws and still
        // records the valid models.
        var svc = new ModelPricingDiscoveryService();
        var data = ParseArray("""
            [
              {"id": "openai/gpt-4o", "pricing": {"prompt": "0.0000005", "completion": "0.0000015", "input_cache_read": "0.000000125"}},
              {"id": "no-pricing"},
              {"id": "null-pricing", "pricing": null},
              {"id": "string-pricing", "pricing": "0.5"},
              {"id": "array-pricing", "pricing": [1]},
              {"id": "bad-fields", "pricing": {"prompt": "abc", "completion": -0.000001, "input_cache_read": true}},
              {"pricing": {"prompt": "0.0000005"}},
              {"id": "   ", "pricing": {"prompt": "0.0000005"}},
              {"id": 123, "pricing": {"prompt": "0.0000005"}},
              "not-an-object",
              null,
              {"id": "free-model", "pricing": {"prompt": "0", "completion": "0"}}
            ]
            """);

        // Must not throw.
        svc.RecordModels("openrouter", data);

        var gpt = svc.TryGet("openrouter", "openai/gpt-4o");
        Assert.NotNull(gpt);
        Assert.Equal(0.5, gpt!.InputPricePerMillion);
        Assert.Equal(0.125, gpt.CachedInputPricePerMillion);
        Assert.Equal(1.5, gpt.OutputPricePerMillion);

        var free = svc.TryGet("openrouter", "free-model");
        Assert.NotNull(free);
        Assert.Equal(0.0, free!.InputPricePerMillion);
        Assert.Equal(0.0, free.OutputPricePerMillion);

        // Every malformed model yields NO entry.
        Assert.Null(svc.TryGet("openrouter", "no-pricing"));
        Assert.Null(svc.TryGet("openrouter", "null-pricing"));
        Assert.Null(svc.TryGet("openrouter", "string-pricing"));
        Assert.Null(svc.TryGet("openrouter", "array-pricing"));
        Assert.Null(svc.TryGet("openrouter", "bad-fields"));
    }

    // ------------------------------------------------------------------
    //  Store semantics: upsert-only, never-clear, stale retention (AC7)
    // ------------------------------------------------------------------

    [Fact]
    public void RecordModels_Upsert_ChangedRatesOverwritten_AbsentModelsRetained()
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("t", ParseArray("""
            [
              {"id": "a", "pricing": {"prompt": "0.0000001"}},
              {"id": "b", "pricing": {"prompt": "0.0000002"}}
            ]
            """));

        // A newer successful response: "a" re-priced, "c" new, "b" ABSENT.
        svc.RecordModels("t", ParseArray("""
            [
              {"id": "a", "pricing": {"prompt": "0.0000003"}},
              {"id": "c", "pricing": {"completion": "0.0000004"}}
            ]
            """));

        Assert.Equal(0.3, svc.TryGet("t", "a")!.InputPricePerMillion); // overwritten
        Assert.Equal(0.2, svc.TryGet("t", "b")!.InputPricePerMillion); // retained (absent from v2)
        Assert.Null(svc.TryGet("t", "c")?.InputPricePerMillion);       // c has no prompt
        Assert.Equal(0.4, svc.TryGet("t", "c")!.OutputPricePerMillion);
    }

    [Fact]
    public void RecordModels_FailedOrEmptyOrAllInvalidResponses_NeverClears()
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("t", ParseArray("""
            [ {"id": "a", "pricing": {"prompt": "0.0000001"}} ]
            """));

        // Empty array (a provider hiccup that still returned 200 []).
        svc.RecordModels("t", new JsonArray());
        Assert.Equal(0.1, svc.TryGet("t", "a")!.InputPricePerMillion);

        // A successful response where NOTHING is usable (provider without pricing).
        svc.RecordModels("t", ParseArray("""
            [ {"id": "x"}, {"id": "y", "pricing": null} ]
            """));
        Assert.Equal(0.1, svc.TryGet("t", "a")!.InputPricePerMillion);

        // null / blank target and null data are no-ops.
        svc.RecordModels(null, ParseArray("""[ {"id": "z", "pricing": {"prompt": "1"}} ]"""));
        svc.RecordModels("   ", ParseArray("""[ {"id": "z", "pricing": {"prompt": "1"}} ]"""));
        svc.RecordModels("t", null);
        Assert.Equal(0.1, svc.TryGet("t", "a")!.InputPricePerMillion);
        Assert.Equal(new[] { "t" }, svc.TargetsWithPricing);
    }

    [Fact]
    public void RecordModels_AllInvalidFirst_CreatesNoTarget()
    {
        // A provider that omits pricing entirely: no target entry is ever created, so
        // TargetsWithPricing stays empty and TryGet stays null (AC5 clean fallback).
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("Provider", ParseArray("""
            [ {"id": "m1"}, {"id": "m2", "pricing": {"image": "null"}} ]
            """));

        Assert.Empty(svc.TargetsWithPricing);
        Assert.Null(svc.TryGet("Provider", "m1"));
    }

    [Fact]
    public void RecordModels_DuplicateIdInPayload_LastWins()
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("t", ParseArray("""
            [
              {"id": "m", "pricing": {"prompt": "0.0000001"}},
              {"id": "m", "pricing": {"prompt": "0.0000002"}}
            ]
            """));

        Assert.Equal(0.2, svc.TryGet("t", "m")!.InputPricePerMillion);
    }

    [Fact]
    public async Task RecordModels_ParallelFanOut_SameTarget_StoreStaysConsistent()
    {
        // The discovery hooks run concurrently (FleetAggregationService's Task.WhenAll
        // fan-out can hit the same target from /api/tags and /v1/models polls): the
        // atomic per-target snapshot swap must not lose distinct-key updates.
        var svc = new ModelPricingDiscoveryService();
        var tasks = Enumerable.Range(0, 8)
            .Select(i => Task.Run(async () =>
            {
                for (var j = 0; j < 25; j++)
                {
                    // "0.000000" + 3 fixed digits → per-token (i*100+j)×1e-9 → per-1M (i*100+j)/1000.
                    var prompt = "0.000000" + (i * 100 + j).ToString("D3");
                    var item = $"{{\"id\": \"m{i}_{j}\", \"pricing\": {{\"prompt\": \"{prompt}\"}}}}";
                    svc.RecordModels("t", ParseArray("[" + item + "]"));
                    await Task.Delay(1);
                }
            }));

        await Task.WhenAll(tasks);

        Assert.Single(svc.TargetsWithPricing); // exactly one target ("t")
        for (var i = 0; i < 8; i++)
        {
            for (var j = 0; j < 25; j++)
            {
                var rate = (i * 100 + j) / 1000.0;
                var actual = svc.TryGet("t", $"m{i}_{j}")?.InputPricePerMillion;
                Assert.True(actual is { } value && Math.Abs(value - rate) < 1e-9,
                    $"m{i}_{j}: expected {rate}, got {actual}");
            }
        }
    }

    // ------------------------------------------------------------------
    //  Lookups: case-insensitivity, :cloud stripping, target scoping
    // ------------------------------------------------------------------

    [Fact]
    public void TryGet_Lookup_IsCaseInsensitive_TargetAndModel()
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("OpenRouter", ParseArray("""
            [ {"id": "openai/gpt-4o", "pricing": {"prompt": "0.0000005"}} ]
            """));

        Assert.Equal(0.5, svc.TryGet("openrouter", "openai/gpt-4o")!.InputPricePerMillion);
        Assert.Equal(0.5, svc.TryGet("OPENROUTER", "OPENAI/GPT-4O")!.InputPricePerMillion);
        Assert.Equal(0.5, svc.TryGet("  openrouter  ", "openai/gpt-4o")!.InputPricePerMillion);
        Assert.Null(svc.TryGet("OtherTarget", "openai/gpt-4o")); // target scoping
        Assert.Null(svc.TryGet("openrouter", "unknown-model"));
    }

    [Fact]
    public void TryGet_ModelCloudSuffixStripped_OnBothSides()
    {
        // The provider id is normalized at record time (gpt-4o:cloud → gpt-4o), and the
        // lookup normalizes the same way — either form resolves to the same entry.
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("t", ParseArray("""
            [
              {"id": "gpt-4o", "pricing": {"prompt": "0.0000005"}},
              {"id": "m2:cloud", "pricing": {"completion": "0.0000015"}}
            ]
            """));

        Assert.Equal(0.5, svc.TryGet("t", "gpt-4o")!.InputPricePerMillion);
        Assert.Equal(0.5, svc.TryGet("t", "GPT-4O:CLOUD")!.InputPricePerMillion);
        Assert.Equal(1.5, svc.TryGet("t", "m2")!.OutputPricePerMillion);
        Assert.Null(svc.TryGet("t", "m2:cloudx")); // only :cloud / -cloud is stripped
    }

    [Theory]
    [InlineData(null, "m")]
    [InlineData("", "m")]
    [InlineData("   ", "m")]
    [InlineData("t", null)]
    [InlineData("t", "")]
    [InlineData("t", "   ")]
    [InlineData("t", ":cloud")]
    public void TryGet_NullOrBlankArguments_ReturnsNull(string? target, string? model)
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("t", ParseArray("""
            [ {"id": "m", "pricing": {"prompt": "0.0000005"}} ]
            """));

        Assert.Null(svc.TryGet(target, model));
    }

    [Fact]
    public void TargetsWithPricing_ListsRecordedTargets()
    {
        var svc = new ModelPricingDiscoveryService();
        svc.RecordModels("A", ParseArray("""[ {"id": "m", "pricing": {"prompt": "1"}} ]"""));
        svc.RecordModels("B", ParseArray("""[ {"id": "n", "pricing": {"prompt": "1"}} ]"""));
        // Same target recorded again (case-variant) does NOT duplicate.
        svc.RecordModels("a", ParseArray("""[ {"id": "m", "pricing": {"prompt": "1"}} ]"""));

        var targets = svc.TargetsWithPricing;
        Assert.Equal(2, targets.Count);
        Assert.Contains("A", targets);
        Assert.Contains("B", targets);
    }
}
