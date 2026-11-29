using OllamaRouter.Services.Monitoring;

namespace OllamaRouter.Tests.TestHelpers;

/// <summary>
/// Task #178 — deterministic IModelPricingService fake for the per-model cost tests: rates are
/// supplied per (target?, model) with an explicit <see cref="HasUsablePricing"/> gate flag.
/// Lookups are trimmed and case-insensitive on both the target and the model name (mirroring
/// the real service's NormalizeForLookup + OrdinalIgnoreCase contract for the tests' simple
/// names); an unknown (target?, model) resolves to the all-zero rates (never throws, like the
/// real service's global fallback with no global rates). <see cref="Baseline"/> stands in for
/// the real service's <c>ResolveCloudBaseline()</c> (the <c>CloudOverflow:DefaultModel</c>
/// rate).
/// </summary>
public sealed class FakeModelPricingService : IModelPricingService
{
    private readonly Dictionary<string, ModelPricingRates> _targetAgnostic = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, ModelPricingRates>> _byTarget = new(StringComparer.OrdinalIgnoreCase);

    public FakeModelPricingService(bool hasUsablePricing = true, ModelPricingRates? baseline = null)
    {
        HasUsablePricing = hasUsablePricing;
        Baseline = baseline ?? new(0, 0, 0);
    }

    /// <summary>
    /// The <see cref="IModelPricingService.HasUsablePricing"/> gate value (default true —
    /// mirrors the production service, whose embedded table always ships non-empty).
    /// </summary>
    public bool HasUsablePricing { get; }

    /// <summary>
    /// The rate returned by <see cref="ResolveCloudBaseline"/> (the cloud-value baseline of
    /// <c>CloudOverflow:DefaultModel</c> for local/remote nodes).
    /// </summary>
    public ModelPricingRates Baseline { get; }

    /// <summary>
    /// Adds/overrides the target-AGNOSTIC rate for a model (the rate <see cref="ResolveModel(string?, string?)"/>
    /// uses with a null target, incl. the Cloud pseudo-target).
    /// </summary>
    public FakeModelPricingService WithModel(string model, ModelPricingRates rates)
    {
        _targetAgnostic[model] = rates;
        return this;
    }

    /// <summary>
    /// Adds/overrides the TARGET-SCOPED rate for (target, model) (the rate
    /// <see cref="ResolveModel(string?, string?)"/> uses for a named configured target).
    /// </summary>
    public FakeModelPricingService WithModel(string target, string model, ModelPricingRates rates)
    {
        if (!_byTarget.TryGetValue(target, out var dict))
        {
            _byTarget[target] = dict = new Dictionary<string, ModelPricingRates>(StringComparer.OrdinalIgnoreCase);
        }

        dict[model] = rates;
        return this;
    }

    /// <inheritdoc />
    public ModelPricingRates ResolveModel(string? modelName) => ResolveModel(null, modelName);

    /// <inheritdoc />
    public ModelPricingRates ResolveModel(string? targetName, string? modelName)
    {
        var model = (modelName ?? string.Empty).Trim();

        if (!string.IsNullOrWhiteSpace(targetName) &&
            _byTarget.TryGetValue(targetName.Trim(), out var targetDict) &&
            targetDict.TryGetValue(model, out var targetRate))
        {
            return targetRate;
        }

        return _targetAgnostic.TryGetValue(model, out var rate) ? rate : new ModelPricingRates(0, 0, 0);
    }

    /// <inheritdoc />
    public ModelPricingRates ResolveCloudBaseline() => Baseline;
}
