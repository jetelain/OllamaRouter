using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;

namespace OllamaRouter.Services.ContextSizing;

/// <summary>
/// Sizing mode of one (target, model, request) triple (task #26, two-bucket MoE ladder;
/// task #66 ceiling vocabulary):
/// <list type="bullet">
/// <item><see cref="Baseline"/> - MoE: the request fits the node's pre-configured context
/// (the "optimal" baseline bucket; with an active recommendation the effective baseline is
/// lowered to the recommended one, task #66); the injected value is the baseline (clamped to the
/// extensible limit when the operator cap is below it).</item>
/// <item><see cref="Expanded"/> - MoE: the request exceeds the baseline; the single
/// extensible bucket (the model's native context limit, optionally capped by
/// <see cref="ModelThresholds.MaxContextTokens"/> and the active recommendation ceiling,
/// task #66) is injected.</item>
/// <item><see cref="Clamped"/> - dense: the client's static <c>num_ctx</c> exceeded the
/// node's pre-configured context (or the active recommendation ceiling, task #66) and was
/// clamped DOWN to it (one-time KV reallocation; never raised, never bucketed, never
/// leased).</item>
/// <item><see cref="RecommendedCeiling"/> - dense (task #66): the client sent NO
/// <c>num_ctx</c> and an active recommendation lowered the effective default below the
/// node's CMax — the ceiling is injected (no separate Modelfile needed on the daemon).</item>
/// <item><see cref="PassThrough"/> - dense: the payload is untouched (no client
/// <c>num_ctx</c> and no lowering recommendation, client value ≤ effective ceiling, or
/// clamping disabled by
/// <see cref="DynamicContextOptions.DenseClampEnabled"/>) — <see cref="ContextSizingDecision.InjectedNumCtx"/>
/// carries the 0 sentinel meaning "no rewrite".</item>
/// </list>
/// </summary>
public enum ContextSizingMode
{
    Baseline,
    Expanded,
    Clamped,
    PassThrough,
    RecommendedCeiling
}

/// <summary>
/// The chosen bucket and sizing mode for one (target, model, request) triple (task #26).
/// <see cref="InjectedNumCtx"/> is the value to write into the outgoing payload's
/// <c>options.num_ctx</c> (0 for <see cref="ContextSizingMode.PassThrough"/>: the payload is
/// left untouched); <see cref="EffectiveCeiling"/> is the effective capacity of the target for
/// this request (MoE: the extensible limit <c>min(native ?? 128k, MaxContextTokens ?? ∞)</c>;
/// dense: the pre-configured <c>CMax</c>); <see cref="BaselineBucket"/> is the two-bucket
/// baseline (the node's pre-configured context, also the Auto-Shrink shrink target);
/// <see cref="ClientRequestedClamped"/> is true when the client's static <c>num_ctx</c> was
/// rewritten downward (MoE requirement clamp or dense clamp-only).
/// </summary>
public sealed record ContextSizingDecision(
    string ProfileName,
    int InjectedNumCtx,
    int EffectiveCeiling,
    bool ClientRequestedClamped,
    ContextSizingMode Mode,
    int BaselineBucket);

/// <summary>
/// Stateless dynamic context sizing engine (Phase 2, items 3-4 of the Multi-Target
/// Zero-Config Routing Plan; MoE-only two-bucket ladder after task #26): MoE requests pick
/// between EXACTLY two buckets — the node's pre-configured context (the "optimal" baseline
/// bucket) and the model's native context limit (the single "extensible" bucket, optionally
/// capped by <c>Models:{model}:MaxContextTokens</c>) — while dense requests get clamp-only
/// pass-through (a dense KV refill costs 300 s+, so dense payloads are never expanded or
/// bucketed; an oversized static client <c>num_ctx</c> is merely clamped down to the
/// pre-configured value). MoE elastic expansion (<see cref="ModelCapabilityEngine.GetMoeExtensibleCapacity"/>)
/// is strictly request-time only and does not alter the catalog/cartography
/// <c>recommendedContextWindow</c> (which reports the alias's pre-configured <c>CMax</c>).
/// Sizing is a pure function of (options, capability, request facts) -
/// lease/cooldown hysteresis state is maintained by the Auto-Shrink Manager
/// (<c>IContextAutoShrinkManager</c>, Phase 3 item 2, MoE only), which consumes this
/// engine's decision per request.
/// </summary>
public static class DynamicContextSizingEngine
{
    /// <summary>
    /// Minimum effective VRAM (in MB) of a server-class target (≥ 32 GB). After the
    /// profile-based bucketing was retired (task #26) this constant is the single source of
    /// truth ONLY for the routing decision service's <c>GetTargetClass</c> / hardware
    /// role-slot rules (Stage-2 scoring). It is NOT a capacity/ceiling source: context
    /// capacities derive from the node's pre-configured num_ctx, the model's native GGUF
    /// context length, or the assumed 128k fallback (tasks #25/#26).
    /// </summary>
    public const int ServerClassVramThresholdMB = 32_768;

    /// <summary>
    /// The node's pre-configured Modelfile <c>num_ctx</c> from a derived capability, with the
    /// task #214 disambiguation of the <c>CDefault == 4096</c> sentinel-vs-pin collision:
    /// <list type="bullet">
    /// <item>An explicit pin ABOVE the Ollama 4096 default: <c>CDefault</c> carries it
    /// (<c>DeriveCapability</c> sets <c>CDefault = ModelfileNumCtx ?? 4096</c>).</item>
    /// <item>An explicit pin BELOW the Ollama default (e.g. <c>num_ctx 2048</c>):
    /// <c>DeriveCapability</c> can only produce <c>CDefault &lt; 4096</c> from an explicit
    /// Modelfile pin (the no-pin sentinel IS 4096), so the pin is unambiguous — preserved
    /// (task #214; previously lost, falling through to the native context).</item>
    /// <item><c>CDefault == 4096</c> is AMBIGUOUS (the no-pin sentinel vs an explicit
    /// <c>num_ctx 4096</c> pin). Disambiguated via <c>CMax</c>: unpinned, <c>CMax</c> is the
    /// unconstrained capacity (<c>native ?? 128k fallback</c>), so a <c>CMax</c> strictly below
    /// that proves an explicit pin (whose <c>CMax == CDefault == 4096</c>).</item>
    /// </list>
    /// Returns null when the Modelfile sets no explicit num_ctx (every unpinned capability
    /// computes identically to the previous rule).
    /// </summary>
    internal static int? ModelfileNumCtx(TargetModelCapability capability)
    {
        // Explicit pin ABOVE the Ollama 4096 default: CDefault carries it.
        if (capability.CDefault > ModelCapabilityEngine.OllamaDefaultContext)
        {
            return capability.CDefault;
        }

        // Explicit pin BELOW the Ollama default (e.g. `num_ctx 2048`): DeriveCapability can
        // only produce CDefault < 4096 from an explicit Modelfile pin (the no-pin sentinel IS
        // 4096), so the pin is unambiguous — preserve it (task #214; previously lost).
        if (capability.CDefault > 0 && capability.CDefault < ModelCapabilityEngine.OllamaDefaultContext)
        {
            return capability.CDefault;
        }

        // CDefault == 4096 is AMBIGUOUS (no-pin sentinel vs explicit `num_ctx 4096` pin).
        // Disambiguate via CMax: unpinned, CMax == native ?? 128k fallback, so a CMax strictly
        // below that unconstrained capacity can only be an explicit pin (whose CMax == CDefault).
        var unconstrained = capability.NativeContextLimit ?? ModelCapabilityEngine.FallbackContextWindow;
        return capability.CMax > 0 && capability.CMax < unconstrained ? capability.CMax : null;
    }

    /// <summary>
    /// The model's effective native context length for capacity math: the discovered native
    /// GGUF context limit, or — when a Modelfile pre-configures an explicit num_ctx ABOVE the
    /// native length (e.g. an explicit 131,072 pin on a 32k-native model) — that larger
    /// pre-configured value (the operator declared a larger capacity than the GGUF default).
    /// Returns null when neither is known.
    /// </summary>
    internal static int? EffectiveNativeContext(TargetModelCapability capability)
    {
        var native = capability.NativeContextLimit;
        var modelfile = ModelfileNumCtx(capability);
        if (native is null)
        {
            return modelfile;
        }

        if (modelfile is { } pin && pin > native.Value)
        {
            return pin;
        }

        return native;
    }

    /// <summary>
    /// The two-bucket baseline (the "optimal" bucket): the node's pre-configured Modelfile
    /// num_ctx when present, else the model's effective native context limit, else the
    /// assumed 128k fallback (human-approved correction: the fallback is 128k, NOT the
    /// Ollama 4,096 default).
    /// </summary>
    internal static int BaselineBucket(TargetModelCapability capability)
    {
        return ModelfileNumCtx(capability)
            ?? EffectiveNativeContext(capability)
            ?? ModelCapabilityEngine.FallbackContextWindow;
    }

    /// <summary>
    /// Pure bucket selection over the two-bucket MoE ladder (task #26). The baseline bucket
    /// is the node's pre-configured context (the Modelfile num_ctx when present, else the
    /// model's effective native context limit, else the assumed 128k fallback); the single
    /// extensible bucket is <c>min(native ?? 128k, maxContextTokensOverride ?? ∞)</c>.
    /// The requirement is <c>min(estimatedTokens + contextFitMarginTokens, clientNumCtx ?? ∞)</c>
    /// (the client's static value is an upper-bound preference that can only LOWER the
    /// requirement); it is clamped to the extensible limit. Requirement ≤ baseline selects the
    /// baseline bucket (injected = <c>min(baseline, extensibleMax)</c> — a Modelfile pin ABOVE
    /// the operator cap injects the cap and still reports <see cref="ContextSizingMode.Baseline"/>);
    /// otherwise the extensible bucket is injected. No intermediate bucket, no step-grid
    /// snapping.
    /// </summary>
    public static (ContextSizingMode Mode, int Injected, int Baseline, int ExtensibleMax) SelectBucket(
        TargetModelCapability capability,
        long estimatedTokens,
        int? clientNumCtx,
        int contextFitMarginTokens,
        int? maxContextTokensOverride,
        int? recommendedBaselineTokens = null,
        int? activeCeiling = null)
    {
        // Task #66: the active recommendation can only LOWER the baseline (the MoE
        // "optimal" bucket the Auto-Shrink lease also shrinks back to) and the extensible
        // limit — never raise either.
        var baseline = BaselineBucket(capability);
        if (recommendedBaselineTokens is { } recommended && recommended > 0 && recommended < baseline)
        {
            baseline = recommended;
        }

        var extensibleMax = Math.Min(
            ModelCapabilityEngine.GetMoeExtensibleCapacity(capability, maxContextTokensOverride),
            activeCeiling ?? int.MaxValue);

        var requirement = (long)estimatedTokens + Math.Max(0, contextFitMarginTokens);
        if (clientNumCtx is { } client && client > 0)
        {
            requirement = Math.Min(requirement, client);
        }

        requirement = Math.Min(requirement, extensibleMax);

        if (requirement <= baseline)
        {
            // Baseline bucket: inject the baseline, clamped to the extensible limit (covers
            // a Modelfile pin ABOVE the operator cap: inject the cap, report Baseline).
            var injected = Math.Min(baseline, extensibleMax);
            return (ContextSizingMode.Baseline, injected, baseline, extensibleMax);
        }

        // Expanded bucket: the single extensible limit (the final clamp is inherent — the
        // requirement was already clamped to it).
        return (ContextSizingMode.Expanded, extensibleMax, baseline, extensibleMax);
    }

    /// <summary>
    /// Computes the full sizing decision for one (target, model, request) triple (task #26,
    /// MoE-only dynamic sizing):
    /// <list type="bullet">
    /// <item><b>MoE</b> — two-bucket ladder: requirement
    /// <c>min(estimated + ContextFitMarginTokens, clientNumCtx ?? ∞)</c> ≤ baseline
    /// (Modelfile num_ctx ?? native ?? 128k) → <see cref="ContextSizingMode.Baseline"/> with
    /// injected <c>min(baseline, extensibleMax)</c>; otherwise
    /// <see cref="ContextSizingMode.Expanded"/> with injected
    /// <c>extensibleMax = min(native ?? 128k, MaxContextTokens ?? ∞)</c> (which doubles as
    /// the Stage-1 MoE qualification capacity).</item>
    /// <item><b>Dense</b> — clamp-only: a client <c>num_ctx</c> ABOVE the pre-configured
    /// baseline is clamped down to it (<see cref="ContextSizingMode.Clamped"/>, injected =
    /// baseline); otherwise the payload is untouched
    /// (<see cref="ContextSizingMode.PassThrough"/>, injected = 0 sentinel). Dense values are
    /// never raised, never bucketed, never leased (a dense KV refill costs 300 s+).</item>
    /// </list>
    /// The retired profile table is NOT consulted (profiles remain bindable but are
    /// ignored). <paramref name="maxContextTokensOverride"/> is the model's
    /// <see cref="ModelThresholds.MaxContextTokens"/> (applied to MoE only).
    /// <paramref name="activeCeiling"/> (task #66) is the active per-node recommendation
    /// ceiling: it can only LOWER capacities — the MoE extensible limit and the dense
    /// clamp/inject target — and a null ceiling keeps every existing decision byte-identical.
    /// <paramref name="recommendedBaselineTokens"/> (task #66, MoE only) lowers the two-
    /// bucket baseline to the benchmark-derived optimal baseline (the Auto-Shrink lease
    /// shrink target inherits it).
    /// </summary>
    public static ContextSizingDecision Decide(
        DynamicContextOptions dynamicOptions,
        TargetModelCapability capability,
        long estimatedTokens,
        int? clientNumCtx,
        int contextFitMarginTokens,
        int? maxContextTokensOverride,
        int? activeCeiling = null,
        int? recommendedBaselineTokens = null)
    {
        if (capability.IsCpuOffloadCapable)
        {
            var (mode, injected, baseline, extensibleMax) = SelectBucket(
                capability,
                estimatedTokens,
                clientNumCtx,
                contextFitMarginTokens,
                maxContextTokensOverride,
                recommendedBaselineTokens,
                activeCeiling);

            var clamped = clientNumCtx is { } requestedValue && requestedValue > injected;
            return new ContextSizingDecision(
                DynamicContextOptions.MoeProfileName,
                injected,
                extensibleMax,
                clamped,
                mode,
                baseline);
        }

        // Dense: clamp-only pass-through (no profile consulted, no lease ever), with the
        // active per-node recommendation ceiling applied (task #66): the effective ceiling
        // is min(CMax, activeCeiling) (BaselineBucket == CMax by construction).
        var denseBaseline = BaselineBucket(capability);
        var denseCeiling = Math.Min(denseBaseline, activeCeiling ?? int.MaxValue);

        if (dynamicOptions.DenseClampEnabled &&
            clientNumCtx is { } denseClientValue &&
            denseClientValue > denseCeiling)
        {
            // Client value ABOVE the effective ceiling → clamp DOWN (one-time KV
            // reallocation; tighter target than the legacy clamp when a ceiling is active).
            return new ContextSizingDecision(
                DynamicContextOptions.MoeProfileName,
                denseCeiling,
                capability.CMax,
                true,
                ContextSizingMode.Clamped,
                denseBaseline);
        }

        // Task #66 injection: no client <c>num_ctx</c> AND the active recommendation ceiling
        // is strictly below the node's CMax → inject the ceiling (the "injected per target
        // without separate Modelfiles" case: the daemon's Modelfile default would otherwise
        // allocate a KV window the benchmark proved is not viable on this node).
        if (clientNumCtx is null && activeCeiling is { } loweredCeiling && loweredCeiling > 0 && loweredCeiling < denseBaseline)
        {
            return new ContextSizingDecision(
                DynamicContextOptions.MoeProfileName,
                loweredCeiling,
                capability.CMax,
                false,
                ContextSizingMode.RecommendedCeiling,
                denseBaseline);
        }

        return new ContextSizingDecision(
            DynamicContextOptions.MoeProfileName,
            0, // Sentinel: "no rewrite" — the payload is left untouched.
            capability.CMax,
            false,
            ContextSizingMode.PassThrough,
            denseBaseline);
    }

    /// <summary>
    /// Stage-1 hardware suitability hard filter over a derived capability: a
    /// <see cref="ModelArchitectureKind.LargeDense"/> model (≥ 14 B) is INCAPABLE on targets
    /// with effective <c>MaxVramMB &lt; 12000</c> (hard veto, already encoded in
    /// <see cref="TargetModelCapability.HardwareCapable"/>); Dense ≤ 27 B is allowed on 16 GB
    /// up to its pre-configured capacity; all models up to the native limit are allowed on
    /// 96 GB. The veto ignores activity state entirely - the capability carries no notion of
    /// "loaded/idle", so a LargeDense model is excluded from a small target EVEN WHEN IDLE.
    /// Used by the fleet qualification stage; a thin, well-documented wrapper for pure,
    /// unit-testable behavior.
    /// </summary>
    public static bool IsHardwareSuitable(TargetModelCapability capability)
    {
        return capability.HardwareCapable;
    }
}
