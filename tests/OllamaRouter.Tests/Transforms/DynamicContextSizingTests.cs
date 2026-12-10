using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Transforms;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;

namespace OllamaRouter.Tests.Transforms;

/// <summary>
/// Two-bucket MoE ladder and dense clamp-only sizing tests (task #26).
/// </summary>
public class DynamicContextSizingTests
{
    private static DynamicContextOptions DefaultOptions() => new();

    // MoE capability helper: pre-configured (Modelfile) num_ctx, native context, CMax.
    private static TargetModelCapability MoeCap(int? modelfileNumCtx, int? native, int? cMaxOverride = null)
    {
        var cDefault = modelfileNumCtx ?? 4_096;
        var cMax = cMaxOverride ?? modelfileNumCtx ?? native ?? 131_072;
        return new TargetModelCapability("t", ModelArchitectureKind.Moe, ArchitectureDetectionSource.MoeExpertCount,
            cDefault, cMax, true, null, native);
    }

    private static TargetModelCapability DenseCap(int? modelfileNumCtx, int? native, ModelArchitectureKind kind = ModelArchitectureKind.LargeDense)
    {
        var cDefault = modelfileNumCtx ?? 4_096;
        var cMax = modelfileNumCtx ?? native ?? 131_072;
        return new TargetModelCapability("t", kind, ArchitectureDetectionSource.DenseParameterCount,
            cDefault, cMax, true, null, native);
    }

    // ================================================================================
    //  MoE two-bucket ladder (Decide)
    // ================================================================================

    [Theory]
    // Below baseline (184,320): requirement 100k+8,192=108,192 ≤ 184,320 → Baseline.
    [InlineData(100_000, null, 184_320, 262_144, ContextSizingMode.Baseline, 184_320)]
    // At baseline exactly: 176,128 + 8,192 = 184,320 ≤ 184,320 → Baseline.
    [InlineData(176_128, null, 184_320, 262_144, ContextSizingMode.Baseline, 184_320)]
    // Above baseline: 190k + 8,192 = 198,192 > 184,320 → Expanded to extensible 262,144.
    [InlineData(190_000, null, 184_320, 262_144, ContextSizingMode.Expanded, 262_144)]
    // Way above: 250k → Expanded.
    [InlineData(250_000, null, 184_320, 262_144, ContextSizingMode.Expanded, 262_144)]
    public void Decide_Moe_TwoBucketLadder(
        long tokens, int? clientNumCtx, int modelfile, int native, ContextSizingMode expectedMode, int expectedInjected)
    {
        var cap = MoeCap(modelfile, native);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, tokens, clientNumCtx, 8_192, null);

        Assert.Equal(expectedMode, d.Mode);
        Assert.Equal(expectedInjected, d.InjectedNumCtx);
        Assert.Equal("Moe", d.ProfileName);
        Assert.Equal(native, d.EffectiveCeiling); // extensible = min(native, ∞)
        Assert.Equal(modelfile, d.BaselineBucket);
        Assert.False(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Moe_ClientNumCtx_LowersRequirement_ToBaseline()
    {
        // 190k prompt + 8,192 margin = 198,192 > 184,320, but client num_ctx 150,000
        // lowers requirement to 150,000 ≤ 184,320 → Baseline.
        var cap = MoeCap(184_320, 262_144);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 190_000, 150_000, 8_192, null);

        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(184_320, d.InjectedNumCtx);
    }

    [Fact]
    public void Decide_Moe_ClientNumCtxAboveInjected_IsReportedClamped()
    {
        // 100k prompt → baseline 184,320, but client requested 200,000 → clamped flag.
        var cap = MoeCap(184_320, 262_144);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 100_000, 200_000, 8_192, null);

        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(184_320, d.InjectedNumCtx);
        Assert.True(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Moe_NoModelfile_UsesNativeAsBaseline()
    {
        // No Modelfile num_ctx, native 262,144: baseline = 262,144, extensible = 262,144.
        // Every request is Baseline (no expansion possible).
        var cap = MoeCap(null, 262_144);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 100_000, null, 8_192, null);

        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(262_144, d.InjectedNumCtx);
        Assert.Equal(262_144, d.BaselineBucket);
        Assert.Equal(262_144, d.EffectiveCeiling);
    }

    [Fact]
    public void Decide_Moe_NoModelfileNoNative_FallsBackTo128k()
    {
        // No Modelfile, no native: baseline = 128k, extensible = 128k.
        var cap = MoeCap(null, null);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 50_000, null, 8_192, null);

        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(131_072, d.InjectedNumCtx);
        Assert.Equal(131_072, d.BaselineBucket);
        Assert.Equal(131_072, d.EffectiveCeiling);
    }

    [Fact]
    public void Decide_Moe_MaxContextTokens_CapsExtensibleLimit()
    {
        // Modelfile 184,320, native 262,144, MaxContextTokens 200,000:
        // extensible = min(262,144, 200,000) = 200,000.
        // 190k + 8,192 = 198,192 > 184,320 → Expanded to 200,000.
        var cap = MoeCap(184_320, 262_144);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 190_000, null, 8_192, 200_000);

        Assert.Equal(ContextSizingMode.Expanded, d.Mode);
        Assert.Equal(200_000, d.InjectedNumCtx);
        Assert.Equal(200_000, d.EffectiveCeiling);
    }

    [Fact]
    public void Decide_Moe_MaxContextTokensBelowModelfile_BaselineInjectsCap()
    {
        // Modelfile 200,000, native 262,144, MaxContextTokens 150,000:
        // extensible = min(262,144, 150,000) = 150,000.
        // baseline = 200,000. requirement 50k ≤ 200,000 → Baseline.
        // injected = min(200,000, 150,000) = 150,000.
        var cap = MoeCap(200_000, 262_144);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 50_000, null, 8_192, 150_000);

        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(150_000, d.InjectedNumCtx);
        Assert.Equal(150_000, d.EffectiveCeiling);
        Assert.Equal(200_000, d.BaselineBucket);
    }

    // ================================================================================
    //  Dense clamp-only pass-through (Decide)
    // ================================================================================

    [Fact]
    public void Decide_Dense_ClientAboveBaseline_Clamped()
    {
        // Dense, Modelfile 49,152, client num_ctx 131,072 → Clamped to 49,152.
        var cap = DenseCap(49_152, 49_152);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 131_072, 8_192, null);

        Assert.Equal(ContextSizingMode.Clamped, d.Mode);
        Assert.Equal(49_152, d.InjectedNumCtx);
        Assert.Equal(49_152, d.EffectiveCeiling); // CMax
        Assert.True(d.ClientRequestedClamped);
        Assert.Equal(49_152, d.BaselineBucket);
    }

    [Fact]
    public void Decide_Dense_ClientBelowBaseline_PassThrough()
    {
        // Dense, Modelfile 49,152, client num_ctx 40,000 (≤ 49,152) → PassThrough.
        var cap = DenseCap(49_152, 49_152);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 40_000, 8_192, null);

        Assert.Equal(ContextSizingMode.PassThrough, d.Mode);
        Assert.Equal(0, d.InjectedNumCtx); // sentinel: no rewrite
        Assert.Equal(49_152, d.EffectiveCeiling);
        Assert.False(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Dense_NoClientNumCtx_PassThrough()
    {
        // Dense, Modelfile 49,152, no client num_ctx → PassThrough.
        var cap = DenseCap(49_152, 49_152);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, null, 8_192, null);

        Assert.Equal(ContextSizingMode.PassThrough, d.Mode);
        Assert.Equal(0, d.InjectedNumCtx);
    }

    [Fact]
    public void Decide_Dense_DenseClampDisabled_ClientAboveBaseline_PassThrough()
    {
        // DenseClampEnabled = false → even oversized client value → PassThrough.
        var opts = new DynamicContextOptions { DenseClampEnabled = false };
        var cap = DenseCap(49_152, 49_152);
        var d = DynamicContextSizingEngine.Decide(opts, cap, 2_000, 131_072, 8_192, null);

        Assert.Equal(ContextSizingMode.PassThrough, d.Mode);
        Assert.Equal(0, d.InjectedNumCtx);
    }

    [Fact]
    public void Decide_SmallDense_Clamped()
    {
        // SmallDense also gets clamp-only.
        var cap = DenseCap(32_768, 32_768, ModelArchitectureKind.SmallDense);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 5_000, 131_072, 8_192, null);

        Assert.Equal(ContextSizingMode.Clamped, d.Mode);
        Assert.Equal(32_768, d.InjectedNumCtx);
    }

    // ================================================================================
    //  Recommendation ceilings (task #66): lower-only parameters
    // ================================================================================

    [Fact]
    public void Decide_Dense_ActiveCeiling_ClientAboveCeiling_ClampedToCeiling()
    {
        // CMax 131,072, active ceiling 49,152, client num_ctx 131,072 → clamped DOWN to the
        // tighter ceiling (49,152), not the legacy CMax.
        var cap = DenseCap(null, 131_072);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 131_072, 8_192, null, activeCeiling: 49_152);

        Assert.Equal(ContextSizingMode.Clamped, d.Mode);
        Assert.Equal(49_152, d.InjectedNumCtx);
        Assert.True(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Dense_ActiveCeiling_NoClientNumCtx_InjectsRecommendedCeiling()
    {
        // No client num_ctx and the active ceiling (49,152) is strictly below CMax (131,072)
        // → inject the ceiling with the NEW RecommendedCeiling mode (serialized lowercase as
        // "recommended_ceiling" by the context sizing preview's default switch arm).
        var cap = DenseCap(null, 131_072);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, null, 8_192, null, activeCeiling: 49_152);

        Assert.Equal(ContextSizingMode.RecommendedCeiling, d.Mode);
        Assert.Equal(49_152, d.InjectedNumCtx);
        Assert.False(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Dense_ActiveCeiling_ClientAtOrBelowCeiling_PassThroughUntouched()
    {
        // Client num_ctx 32,768 ≤ ceiling 49,152 ≤ CMax → never raised: PassThrough, no rewrite.
        var cap = DenseCap(null, 131_072);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 32_768, 8_192, null, activeCeiling: 49_152);

        Assert.Equal(ContextSizingMode.PassThrough, d.Mode);
        Assert.Equal(0, d.InjectedNumCtx);
    }

    [Fact]
    public void Decide_Dense_CeilingAtOrAboveCMax_NoEffect_PassThroughUnchanged()
    {
        // A ceiling at/above CMax never RAISES the effective default: no client num_ctx +
        // ceiling 262,144 ≥ CMax 131,072 → unchanged PassThrough (no injection).
        var cap = DenseCap(null, 131_072);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, null, 8_192, null, activeCeiling: 262_144);

        Assert.Equal(ContextSizingMode.PassThrough, d.Mode);
        Assert.Equal(0, d.InjectedNumCtx);

        // And the legacy clamp target is unchanged (client > CMax still clamps to CMax).
        var clamped = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 131_072, 8_192, null, activeCeiling: 262_144);
        Assert.Equal(ContextSizingMode.PassThrough, clamped.Mode); // 131,072 is NOT above the ceiling
    }

    [Fact]
    public void Decide_Moe_RecommendedBaseline_LowersBaselineBucket_ExtensibleCeilingLowers()
    {
        // Modelfile 131,072 baseline; recommended baseline 65,536 → a small prompt injects the
        // LOWERED baseline (the Auto-Shrink shrink target inherits it).
        var cap = MoeCap(131_072, 131_072);
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, null, 8_192, null, activeCeiling: null, recommendedBaselineTokens: 65_536);

        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(65_536, d.InjectedNumCtx);
        Assert.Equal(65_536, d.BaselineBucket);
        Assert.Equal(131_072, d.EffectiveCeiling);

        // An active ceiling also LOWERS the extensible limit: expanded prompts inject the
        // ceiling, never the native limit.
        var expanded = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 100_000, null, 8_192, null, activeCeiling: 98_304, recommendedBaselineTokens: 65_536);
        Assert.Equal(ContextSizingMode.Expanded, expanded.Mode);
        Assert.Equal(98_304, expanded.InjectedNumCtx);
        Assert.Equal(98_304, expanded.EffectiveCeiling);
        Assert.True(expanded.ClientRequestedClamped == false);

        // No ceilings (null): byte-identical legacy decisions.
        var legacy = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, null, 8_192, null);
        Assert.Equal(131_072, legacy.InjectedNumCtx);
    }

    // ================================================================================
    //  SelectBucket (public two-bucket helper)
    // ================================================================================

    [Theory]
    [InlineData(100_000, null, ContextSizingMode.Baseline, 184_320)]
    [InlineData(190_000, null, ContextSizingMode.Expanded, 262_144)]
    [InlineData(250_000, null, ContextSizingMode.Expanded, 262_144)]
    public void SelectBucket_Moe_TwoBucket(
        long tokens, int? clientNumCtx, ContextSizingMode expectedMode, int expectedInjected)
    {
        var cap = MoeCap(184_320, 262_144);
        var (mode, injected, baseline, extensibleMax) =
            DynamicContextSizingEngine.SelectBucket(cap, tokens, clientNumCtx, 8_192, null);

        Assert.Equal(expectedMode, mode);
        Assert.Equal(expectedInjected, injected);
        Assert.Equal(184_320, baseline);
        Assert.Equal(262_144, extensibleMax);
    }

    [Fact]
    public void SelectBucket_Moe_MaxContextTokens_CapsExtensible()
    {
        var cap = MoeCap(184_320, 262_144);
        var (_, injected, _, extensibleMax) =
            DynamicContextSizingEngine.SelectBucket(cap, 190_000, null, 8_192, 200_000);

        Assert.Equal(200_000, injected);
        Assert.Equal(200_000, extensibleMax);
    }

    // ================================================================================
    //  BaselineBucket / ModelfileNumCtx / EffectiveNativeContext helpers
    // ================================================================================

    [Theory]
    [InlineData(184_320, 262_144, 184_320)]  // Modelfile present → uses it.
    [InlineData(null, 262_144, 262_144)]     // No Modelfile → native.
    [InlineData(null, null, 131_072)]         // Neither → 128k fallback.
    public void BaselineBucket_Resolution(int? modelfile, int? native, int expected)
    {
        var cap = MoeCap(modelfile, native);
        Assert.Equal(expected, DynamicContextSizingEngine.BaselineBucket(cap));
    }

    // ================================================================================
    //  ModelfileNumCtx: explicit pin disambiguation at/below 4096 (task #214)
    // ================================================================================
    //
    //  DeriveCapability sets CDefault = ModelfileNumCtx ?? 4096 and
    //  CMax = ModelfileNumCtx ?? native ?? 128k. The disambiguation invariants:
    //    - CDefault < 4096 can ONLY be an explicit pin (the no-pin sentinel IS 4096).
    //    - CDefault == 4096 is AMBIGUOUS; CMax < (native ?? 128k) proves an explicit pin
    //      (whose CMax == CDefault == 4096), because unpinned CMax is the unconstrained
    //      capacity. Task #214: pins at/below 4096 were previously LOST (collapsed to the
    //      no-pin sentinel), so a Dense model with `num_ctx 4096` fell back to its native
    //      context instead of clamping an oversized client num_ctx.

    [Theory]
    [InlineData(4_096, 131_072, 4_096)]   // explicit 4096 pin: CMax < native ⇒ pin (was lost pre-fix)
    [InlineData(2_048, 131_072, 2_048)]   // explicit pin below 4096: unambiguous (was lost pre-fix)
    [InlineData(8_192, 131_072, 8_192)]   // explicit pin above 4096: CDefault carries it (unchanged)
    [InlineData(4_096, null, 4_096)]      // explicit 4096 pin, native unknown: CMax < 128k fallback ⇒ pin
    [InlineData(4_096, 8_192, 4_096)]     // explicit 4096 pin on an 8k-native model: CMax < native ⇒ pin
    [InlineData(null, 131_072, null)]     // unpinned: CMax == native ⇒ no pin (unchanged)
    [InlineData(null, null, null)]        // unpinned, no native: CMax == 128k fallback ⇒ no pin (unchanged)
    [InlineData(null, 4_096, null)]       // unpinned on a 4k-native model: CMax == unconstrained ⇒ no pin
    public void ModelfileNumCtx_PreservesExplicitPinsAtOrBelow4096(int? modelfileNumCtx, int? native, int? expected)
    {
        var cap = DenseCap(modelfileNumCtx, native);
        Assert.Equal(expected, DynamicContextSizingEngine.ModelfileNumCtx(cap));
    }

    [Fact]
    public void Decide_Dense_Explicit4096Pin_ClampsOversizedClientNumCtx_ToThePin()
    {
        // Task #214 core regression: a Dense model whose Modelfile explicitly pins
        // `num_ctx 4096` (CDefault == CMax == 4096, native 131,072) now clamps an
        // oversized client num_ctx DOWN to the pin — pre-fix the pin collapsed to the
        // no-pin sentinel, the baseline fell through to the native context and the
        // clamp never fired (KV-cache OOM risk on the smaller window).
        var cap = DenseCap(4_096, 131_072);

        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 32_768, 8_192, null);

        Assert.Equal(ContextSizingMode.Clamped, d.Mode);
        Assert.Equal(4_096, d.InjectedNumCtx);
        Assert.Equal(4_096, d.BaselineBucket);
        Assert.True(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Dense_Explicit2048Pin_ClampsOversizedClientNumCtx_ToThePin()
    {
        // An explicit pin BELOW the Ollama default (`num_ctx 2048`) is equally preserved.
        var cap = DenseCap(2_048, 131_072);

        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 8_192, 8_192, null);

        Assert.Equal(ContextSizingMode.Clamped, d.Mode);
        Assert.Equal(2_048, d.InjectedNumCtx);
        Assert.True(d.ClientRequestedClamped);
    }

    [Fact]
    public void Decide_Dense_Unpinned_BaselineStaysNative_NoClampWithinNativeWindow()
    {
        // Byte-identity guard: the unpinned capability (CDefault == 4096 sentinel, CMax ==
        // native) keeps the legacy baseline — no clamp fires for a client value within the
        // native window (pre-fix and post-fix compute identically).
        var cap = DenseCap(null, 131_072);
        Assert.Equal(131_072, DynamicContextSizingEngine.BaselineBucket(cap));

        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 2_000, 100_000, 8_192, null);
        Assert.Equal(ContextSizingMode.PassThrough, d.Mode);
        Assert.Equal(0, d.InjectedNumCtx);
    }

    [Fact]
    public void Decide_Moe_ExplicitPinAtOrBelow4096_LowersBaselineBucket_ExtensibleUnchanged()
    {
        // MoE with an explicit 2048 pin: the two-bucket baseline (and the Auto-Shrink
        // shrink target that inherits it) is the pin, while the extensible capacity stays
        // native-dominated (GetMoeExtensibleCapacity = max(CMax, baseline, native) — the
        // CMax/native floor dominates for small pins, value unchanged by the fix).
        var cap = MoeCap(2_048, 131_072);
        Assert.Equal(2_048, DynamicContextSizingEngine.BaselineBucket(cap));

        // Small prompt (margin 0 ⇒ requirement 1000 ≤ baseline 2048): Baseline bucket.
        var d = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 1_000, null, 0, null);
        Assert.Equal(ContextSizingMode.Baseline, d.Mode);
        Assert.Equal(2_048, d.InjectedNumCtx);       // min(baseline, extensible) = the pin
        Assert.Equal(2_048, d.BaselineBucket);
        Assert.Equal(131_072, d.EffectiveCeiling);   // extensible = native (unchanged)

        // A large prompt still expands to the extensible bucket (never below the pin).
        var expanded = DynamicContextSizingEngine.Decide(DefaultOptions(), cap, 200_000, null, 8_192, null);
        Assert.Equal(ContextSizingMode.Expanded, expanded.Mode);
        Assert.Equal(131_072, expanded.InjectedNumCtx);
    }

    // ================================================================================
    //  IsHardwareSuitable: Stage-1 hard filter
    // ================================================================================

    [Fact]
    public void IsHardwareSuitable_27BDenseOn8GB_IsExcludedEvenWhenIdle()
    {
        var capability = new TargetModelCapability("t", ModelArchitectureKind.LargeDense,
            ArchitectureDetectionSource.DenseParameterCount, 4_096, 262_144, false, null, null);
        Assert.False(DynamicContextSizingEngine.IsHardwareSuitable(capability));
    }

    [Fact]
    public void IsHardwareSuitable_27BDenseOn16GB_IsSuitable()
    {
        var capability = new TargetModelCapability("t", ModelArchitectureKind.LargeDense,
            ArchitectureDetectionSource.DenseParameterCount, 4_096, 49_152, true, null, null);
        Assert.True(DynamicContextSizingEngine.IsHardwareSuitable(capability));
    }

    [Fact]
    public void IsHardwareSuitable_MoeOn8GB_IsSuitable()
    {
        var capability = new TargetModelCapability("t", ModelArchitectureKind.Moe,
            ArchitectureDetectionSource.MoeExpertCount, 4_096, 262_144, true, null, null);
        Assert.True(DynamicContextSizingEngine.IsHardwareSuitable(capability));
    }

    // ================================================================================
    //  DynamicContextOptions (task #26 changes)
    // ================================================================================

    [Fact]
    public void Options_Defaults()
    {
        var options = new DynamicContextOptions();

        Assert.False(options.Enabled);
        Assert.True(options.DenseClampEnabled);
        Assert.Equal(3, options.AutoShrinkCooldownTurns);
        Assert.Equal(60, options.AutoShrinkIdleTimeoutSeconds);
    }

    [Fact]
    public void Options_Normalize_ClampsNonPositiveValues()
    {
        var options = new DynamicContextOptions
        {
            AutoShrinkCooldownTurns = -1,
            AutoShrinkIdleTimeoutSeconds = -10
        };

        options.Normalize();

        Assert.Equal(3, options.AutoShrinkCooldownTurns);
        Assert.Equal(60, options.AutoShrinkIdleTimeoutSeconds);
    }

    [Fact]
    public void ModelThresholds_MaxContextTokens_DefaultsToNull()
    {
        var thresholds = new ModelThresholds();
        Assert.Null(thresholds.MaxContextTokens);
    }

    // ================================================================================
    //  ExtractClientNumCtx
    // ================================================================================

    [Theory]
    [InlineData("{ \"model\":\"x\",\"options\":{\"num_ctx\":131072}}", 131072)]
    [InlineData("{ \"model\":\"x\",\"options\":{\"num_ctx\":8192,\"temperature\":0.2}}", 8192)]
    [InlineData("{ \"model\":\"x\"}", null)]
    [InlineData("{ \"model\":\"x\",\"options\":{}}", null)]
    [InlineData("{ \"model\":\"x\",\"options\":{\"num_ctx\":\"8192\"}}", null)]   // Non-numeric.
    [InlineData("{ \"model\":\"x\",\"options\":{\"num_ctx\":0}}", null)]        // Non-positive.
    [InlineData("not-json", null)]
    [InlineData("[1,2,3]", null)]                                              // Non-object root.
    public void ExtractClientNumCtx_ReadsTolerantly(string body, int? expected)
    {
        Assert.Equal(expected, DynamicContextPayloadTransformer.ExtractClientNumCtx(body));
    }

    // ================================================================================
    //  Transformer Apply
    // ================================================================================

    [Fact]
    public void Apply_InjectsNumCtx_WhenOptionsAbsent()
    {
        const string body = """{"model":"qwen3.6-35b-a3b","messages":[{"role":"user","content":"hi"}]}""";
        var decision = new ContextSizingDecision("Moe", 262_144, 262_144, false, ContextSizingMode.Expanded, 184_320);

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, decision, new DynamicContextOptions { Enabled = true });

        Assert.Equal(262_144, injected);
        using var doc = JsonDocument.Parse(newBody);
        Assert.Equal("qwen3.6-35b-a3b", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("messages").GetArrayLength());
        Assert.Equal(262_144, doc.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
    }

    [Fact]
    public void Apply_OverwritesExistingNumCtx_PreservesOtherOptionKeys()
    {
        const string body = """{"model":"m","options":{"num_ctx":131072,"temperature":0.1}}""";
        var decision = new ContextSizingDecision("Moe", 49_152, 49_152, true, ContextSizingMode.Clamped, 49_152);

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, decision, new DynamicContextOptions { Enabled = true });

        Assert.Equal(49_152, injected);
        using var doc = JsonDocument.Parse(newBody);
        var options = doc.RootElement.GetProperty("options");
        Assert.Equal(49_152, options.GetProperty("num_ctx").GetInt32());
        Assert.Equal(0.1, options.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal("m", doc.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public void Apply_Disabled_ReturnsBodyUnchanged()
    {
        const string body = """{"model":"m"}""";
        var decision = new ContextSizingDecision("Moe", 262_144, 262_144, false, ContextSizingMode.Expanded, 184_320);
        var options = new DynamicContextOptions { Enabled = false };

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, decision, options);

        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    [Fact]
    public void Apply_PassThroughZeroInjected_ReturnsBodyUnchanged()
    {
        // InjectedNumCtx = 0 (PassThrough sentinel): body is untouched.
        const string body = """{"model":"m","options":{"num_ctx":131072}}""";
        var decision = new ContextSizingDecision("Moe", 0, 49_152, false, ContextSizingMode.PassThrough, 49_152);

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, decision, new DynamicContextOptions { Enabled = true });

        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    [Fact]
    public void Apply_UnparseableBody_ReturnsBodyUnchanged()
    {
        const string body = "this is not json";
        var decision = new ContextSizingDecision("Moe", 262_144, 262_144, false, ContextSizingMode.Expanded, 184_320);

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, decision, new DynamicContextOptions());

        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    [Fact]
    public void Apply_NonObjectRoot_ReturnsBodyUnchanged()
    {
        const string body = "[1,2,3]";
        var decision = new ContextSizingDecision("Moe", 262_144, 262_144, false, ContextSizingMode.Expanded, 184_320);

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, decision, new DynamicContextOptions());

        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    // ================================================================================
    //  ApplyExplicitNumCtx
    // ================================================================================

    [Fact]
    public void ApplyExplicitNumCtx_InjectsOptionsAndNumCtx_WhenOptionsMissing()
    {
        const string body = """{"model":"qwen3.8-27b","prompt":"hello"}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyExplicitNumCtx(body, 65_536);

        Assert.Equal(65_536, injected);
        using var doc = JsonDocument.Parse(newBody);
        Assert.Equal(65_536, doc.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
    }

    [Fact]
    public void ApplyExplicitNumCtx_OverwritesNumCtx_WhenOptionsAlreadyHasNumCtx()
    {
        const string body = """{"model":"qwen3.8-27b","options":{"num_ctx":131072,"temperature":0.7}}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyExplicitNumCtx(body, 49_152);

        Assert.Equal(49_152, injected);
        using var doc = JsonDocument.Parse(newBody);
        var options = doc.RootElement.GetProperty("options");
        Assert.Equal(49_152, options.GetProperty("num_ctx").GetInt32());
        Assert.Equal(0.7, options.GetProperty("temperature").GetDouble());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void ApplyExplicitNumCtx_NonPositiveValue_ReturnsBodyUnchanged(int invalidVal)
    {
        const string body = """{"model":"m"}""";
        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyExplicitNumCtx(body, invalidVal);
        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    // ================================================================================
    //  RemoveNumCtx (task #214 — cloud hygiene: the fleet/client num_ctx never rides to Cloud)
    // ================================================================================

    [Fact]
    public void RemoveNumCtx_RemovesNumCtx_PreservesSiblingOptions()
    {
        const string body = """{"model":"m","prompt":"hi","options":{"num_ctx":65536,"temperature":0.7}}""";

        var (newBody, removed) = DynamicContextPayloadTransformer.RemoveNumCtx(body);

        Assert.True(removed);
        using var doc = JsonDocument.Parse(newBody);
        Assert.Equal("m", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("hi", doc.RootElement.GetProperty("prompt").GetString());
        var options = doc.RootElement.GetProperty("options");
        Assert.False(options.TryGetProperty("num_ctx", out _));
        Assert.Equal(0.7, options.GetProperty("temperature").GetDouble());
    }

    [Theory]
    [InlineData("this is not json")]                          // unparseable
    [InlineData("[1,2,3]")]                                   // non-object root
    [InlineData("""{"model":"m"}""")]                          // no options at all
    [InlineData("""{"model":"m","options":{}}""")]             // options without num_ctx
    [InlineData("""{"model":"m","options":{"temperature":0.7}}""")] // siblings only
    [InlineData("""{"model":"m","options":"oops"}""")]        // non-object options
    [InlineData("")]
    [InlineData("   ")]
    public void RemoveNumCtx_NoNumCtxOrUnparseable_ReturnsBodyUnchanged(string body)
    {
        // Tolerance (same contract as ApplyExplicitNumCtx): the strip NEVER breaks a request.
        var (newBody, removed) = DynamicContextPayloadTransformer.RemoveNumCtx(body);

        Assert.False(removed);
        Assert.Same(body, newBody);
    }

    [Fact]
    public void RemoveNumCtx_RemoveEmptyOptionsTrue_DropsEmptiedOptionsObject()
    {
        const string body = """{"model":"m","messages":[{"role":"user","content":"hi"}],"options":{"num_ctx":32768}}""";

        var (newBody, removed) = DynamicContextPayloadTransformer.RemoveNumCtx(body, removeEmptyOptions: true);

        Assert.True(removed);
        using var doc = JsonDocument.Parse(newBody);
        Assert.False(doc.RootElement.TryGetProperty("options", out _));
    }

    // ================================================================================
    //  ApplyOptionFlags (task #184 — SSD engram offloading: the dispatch-loop injector)
    // ================================================================================

    [Fact]
    public void ApplyOptionFlags_UseMmapOnly_InjectsUseMmap_CreatesOptions()
    {
        const string body = """{"model":"qwen3.8-27b","messages":[{"role":"user","content":"hi"}]}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: null, useMmap: true);

        Assert.Null(injected); // no num_ctx injected
        using var doc = JsonDocument.Parse(newBody);
        Assert.Equal("qwen3.8-27b", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("messages").GetArrayLength());
        Assert.True(doc.RootElement.GetProperty("options").GetProperty("use_mmap").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("options").TryGetProperty("num_ctx", out _));
    }

    [Fact]
    public void ApplyOptionFlags_BothFlags_InjectsUseMmapAndNumCtx_PreservesOtherKeys()
    {
        const string body = """{"model":"m","options":{"temperature":0.7}}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: 65_536, useMmap: true);

        Assert.Equal(65_536, injected);
        using var doc = JsonDocument.Parse(newBody);
        var options = doc.RootElement.GetProperty("options");
        Assert.True(options.GetProperty("use_mmap").GetBoolean());
        Assert.Equal(65_536, options.GetProperty("num_ctx").GetInt32());
        Assert.Equal(0.7, options.GetProperty("temperature").GetDouble());
    }

    [Fact]
    public void ApplyOptionFlags_NumCtxOnly_NoUseMmapKey()
    {
        const string body = """{"model":"m"}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: 49_152, useMmap: false);

        Assert.Equal(49_152, injected);
        using var doc = JsonDocument.Parse(newBody);
        var options = doc.RootElement.GetProperty("options");
        Assert.Equal(49_152, options.GetProperty("num_ctx").GetInt32());
        Assert.False(options.TryGetProperty("use_mmap", out _));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, 0)]
    [InlineData(false, -5)]
    public void ApplyOptionFlags_NoFlags_NoOp_ReturnsIdenticalStringWithoutParse(bool useMmap, int? injectedNumCtx)
    {
        // The no-op fast path: NO parse — the byte-identical invariant for the no-op case
        // (the same string REFERENCE comes back, proving no rewrite happened).
        const string body = """{"model":"m","options":{"num_ctx":131072}}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx, useMmap);

        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("[1,2,3]")]          // non-object root
    [InlineData("")]
    [InlineData("   ")]
    public void ApplyOptionFlags_UnparseableBody_ReturnsBodyUnchanged(string body)
    {
        // Tolerance (same shape as ApplyExplicitNumCtx): injection NEVER breaks a request.
        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: null, useMmap: true);

        Assert.Same(body, newBody);
        Assert.Null(injected);
    }

    [Fact]
    public void ApplyOptionFlags_NonObjectOptions_ReplacedWithObject()
    {
        // Mirrors ApplyExplicitNumCtx tolerance: a non-object options value is replaced.
        const string body = """{"model":"m","options":"oops"}""";

        var (newBody, injected) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: null, useMmap: true);

        Assert.Null(injected);
        using var doc = JsonDocument.Parse(newBody);
        var options = doc.RootElement.GetProperty("options");
        Assert.Equal(JsonValueKind.Object, options.ValueKind);
        Assert.True(options.GetProperty("use_mmap").GetBoolean());
    }

    [Fact]
    public void ApplyOptionFlags_ClientSentUseMmapFalse_OverwrittenToTrue_Idempotent()
    {
        // Always set (idempotent even when the client already sent it): the injection is
        // authoritative — a client-sent use_mmap:false is overwritten to true.
        const string body = """{"model":"m","options":{"use_mmap":false}}""";

        var (newBody, _) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: null, useMmap: true);

        using var doc = JsonDocument.Parse(newBody);
        Assert.True(doc.RootElement.GetProperty("options").GetProperty("use_mmap").GetBoolean());
    }

    [Fact]
    public void ApplyOptionFlags_DynamicContextDisabled_StillInjects()
    {
        // The helper does NOT consult DynamicContextOptions.Enabled (like ApplyExplicitNumCtx):
        // the mmap injection must work with sizing DISABLED / PassThrough (the middleware
        // injection lives in the dispatch loop, not in the sizing path).
        const string body = """{"model":"m"}""";
        var disabled = new DynamicContextOptions { Enabled = false };

        var (newBody, injected) = DynamicContextPayloadTransformer.Apply(body, new ContextSizingDecision("Moe", 0, 49_152, false, ContextSizingMode.PassThrough, 49_152), disabled);
        Assert.Same(body, newBody); // sizing path: disabled → untouched …

        var (flagBody, _) = DynamicContextPayloadTransformer.ApplyOptionFlags(body, injectedNumCtx: null, useMmap: true);
        using var doc = JsonDocument.Parse(flagBody);
        Assert.True(doc.RootElement.GetProperty("options").GetProperty("use_mmap").GetBoolean()); // … injection path: still injects
    }

    // ================================================================================
    //  GetMoeExtensibleCapacity
    // ================================================================================

    [Theory]
    [InlineData(262_144, null, 262_144)]   // native, no cap
    [InlineData(262_144, 200_000, 200_000)] // cap below native
    [InlineData(262_144, 300_000, 262_144)] // cap above native → native wins
    [InlineData(null, null, 131_072)]       // no native → 128k fallback
    [InlineData(null, 100_000, 100_000)]    // no native, cap → cap
    [InlineData(262_144, 0, 262_144)]       // cap ≤ 0 ignored
    [InlineData(262_144, -1, 262_144)]      // cap ≤ 0 ignored
    public void GetMoeExtensibleCapacity_Cases(int? native, int? cap, int expected)
    {
        var cap2 = new TargetModelCapability("t", ModelArchitectureKind.Moe,
            ArchitectureDetectionSource.MoeExpertCount, 4_096, native ?? 131_072, true, null, native);
        Assert.Equal(expected, ModelCapabilityEngine.GetMoeExtensibleCapacity(cap2, cap));
    }

    [Theory]
    [InlineData(262_144, 1_048_576, null, 262_144)]    // pinned num_ctx < native → alias num_ctx wins
    [InlineData(262_144, 1_048_576, 200_000, 200_000)] // MaxContextTokens below CMax → capped
    [InlineData(262_144, 1_048_576, 500_000, 262_144)] // MaxContextTokens above CMax → CMax wins
    [InlineData(262_144, 1_048_576, 0, 262_144)]       // cap <= 0 ignored
    [InlineData(262_144, 1_048_576, -1, 262_144)]      // cap <= 0 ignored
    [InlineData(null, 1_048_576, null, 1_048_576)]     // unpinned → native context wins
    [InlineData(null, null, null, 131_072)]            // unpinned, no native → 128k fallback
    [InlineData(null, null, 65_536, 65_536)]           // unpinned, no native, cap < fallback → cap wins
    public void GetRecommendedContextCapacity_Cases(int? modelfileNumCtx, int? native, int? cap, int expected)
    {
        var capability = MoeCap(modelfileNumCtx, native);
        Assert.Equal(expected, ModelCapabilityEngine.GetRecommendedContextCapacity(capability, cap));
    }

    [Theory]
    [InlineData(4_096, 2_048, null, 4_096)]
    [InlineData(3_072, 2_048, null, 3_072)]
    [InlineData(4_096, 2_048, 3_000, 3_000)]
    [InlineData(2_048, 1_024, null, 2_048)]
    public void GetMoeExtensibleCapacity_NeverBelowRecommendedCapacity_WhenModelfilePinIsAtOrBelow4096(
        int modelfileNumCtx,
        int native,
        int? cap,
        int expected)
    {
        var capability = MoeCap(modelfileNumCtx, native);
        var extensible = ModelCapabilityEngine.GetMoeExtensibleCapacity(capability, cap);
        var recommended = ModelCapabilityEngine.GetRecommendedContextCapacity(capability, cap);
        Assert.Equal(expected, extensible);
        Assert.True(extensible >= recommended);
    }

    [Theory]
    [InlineData(49_152, 262_144, null, 49_152)]
    [InlineData(49_152, 262_144, 32_768, 32_768)]
    [InlineData(49_152, 262_144, 100_000, 49_152)]
    [InlineData(2_048, 262_144, null, 2_048)]
    [InlineData(null, 262_144, null, 262_144)]
    public void GetRecommendedContextCapacity_DenseCases(int? modelfileNumCtx, int? native, int? cap, int expected)
    {
        var capability = DenseCap(modelfileNumCtx, native);
        Assert.Equal(expected, ModelCapabilityEngine.GetRecommendedContextCapacity(capability, cap));
    }

    [Fact]
    public void Decide_NonOffloadableMoe_UsesStrictClampInsteadOfTwoBucketExpansion()
    {
        var nonOffloadMoe = new TargetModelCapability(
            "desktop",
            ModelArchitectureKind.Moe,
            ArchitectureDetectionSource.MoeExpertCount,
            CDefault: 16_384,
            CMax: 16_384,
            HardwareCapable: true,
            AvailableVramForKVCacheMB: null,
            NativeContextLimit: 262_144,
            AllowCpuOffload: false);

        Assert.False(nonOffloadMoe.IsCpuOffloadCapable);
        Assert.Equal(16_384, OllamaRouter.Services.Routing.RoutingDecisionService.ContextCapacityForFit(nonOffloadMoe, null));

        // Prompt smaller than CMax without client num_ctx stays PassThrough (never expanded to 262,144).
        var passThrough = DynamicContextSizingEngine.Decide(DefaultOptions(), nonOffloadMoe, 4_000, null, 8_192, null);
        Assert.Equal(ContextSizingMode.PassThrough, passThrough.Mode);
        Assert.Equal(0, passThrough.InjectedNumCtx);

        // Oversized client num_ctx clamps down to CMax (16,384).
        var clamped = DynamicContextSizingEngine.Decide(DefaultOptions(), nonOffloadMoe, 4_000, 131_072, 8_192, null);
        Assert.Equal(ContextSizingMode.Clamped, clamped.Mode);
        Assert.Equal(16_384, clamped.InjectedNumCtx);
        Assert.True(clamped.ClientRequestedClamped);
    }

    // ================================================================================
    //  Test helper logger
    // ================================================================================

    private sealed class TestLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly List<string> _messages;
        public TestLogger(List<string> messages) => _messages = messages;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                _messages.Add(formatter(state, exception));
            }
        }
    }
}
