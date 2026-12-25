using System.Text.Json.Serialization;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Serialization;

namespace OllamaRouter.Endpoints;

/// <summary>
/// Request payload for <c>POST /targets</c>: a flat JSON object of target-name to enabled flag
/// (e.g. {"Local": true, "Remote": false, "Cloud": true}); keys are matched case-insensitively
/// against the fleet target names, so legacy lowercase clients keep working.
/// </summary>
public sealed class TargetsUpdateRequest
{
    [JsonExtensionData]
    public Dictionary<string, object>? Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Interprets the flat extension-data object as a target-name to enabled-flag dictionary.
    /// </summary>
    public IReadOnlyDictionary<string, bool> AsFlags()
    {
        if (!TryAsFlags(out var flags, out var error))
        {
            throw new InvalidOperationException(error);
        }

        return flags;
    }

    /// <summary>
    /// Validates and interprets the flat extension-data object as a target-name to enabled-flag
    /// dictionary, rejecting any non-boolean values (including <c>null</c>, strings, numbers,
    /// objects, and arrays).
    /// </summary>
    public bool TryAsFlags(out Dictionary<string, bool> flags, out string? error)
    {
        flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (Values is null)
        {
            error = null;
            return true;
        }

        foreach (var (key, value) in Values)
        {
            switch (value)
            {
                case bool b:
                    flags[key] = b;
                    break;
                case System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True }:
                    flags[key] = true;
                    break;
                case System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.False }:
                    flags[key] = false;
                    break;
                default:
                    flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    error = $"Target flag '{key}' must be a boolean.";
                    return false;
            }
        }

        error = null;
        return true;
    }
}

/// <summary>
/// Response payload for <c>POST /targets</c>: the same flat target-name to enabled flag object
/// that was applied.
/// </summary>
public sealed class TargetsUpdateResponse
{
    [JsonExtensionData]
    public Dictionary<string, object> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TargetsUpdateResponse() { }

    public TargetsUpdateResponse(IReadOnlyDictionary<string, bool> values)
    {
        foreach (var (key, value) in values)
        {
            Values[key] = value;
        }
    }
}

public sealed record ReclaimVramResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("message")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("unloadedModels")] IReadOnlyList<string> UnloadedModels,
    [property: JsonPropertyName("localDisabled")] bool LocalDisabled);

public sealed record MonitorCostStatus(
    [property: JsonPropertyName("currency")] string Currency,
    // ACTUAL savings (last 7 days, task #84): the token cloud value MINUS the accumulated
    // per-target electricity cost; may be NEGATIVE (electricity exceeding the cloud value —
    // never clamped). The wire name `estimatedSavings` is kept for compatibility.
    [property: JsonPropertyName("estimatedSavings")] double EstimatedSavings,
    // Task #178: the TOTAL actual paid-cloud spend (last 7 days) = the rounded sum of the
    // per-target cloud costs of every PAID CLOUD target (the Cloud pseudo-target plus the
    // configured Location=Cloud / OpenAI cloud targets, each at its own per-model pricing).
    // The wire name `cloudOverflowCost` is kept for compatibility; only paid-cloud targets
    // contribute (local/remote compute nodes contribute to the savings, not to this figure).
    [property: JsonPropertyName("cloudOverflowCost")] double CloudOverflowCost,
    // ACTUAL per-target savings (cloud value minus that target's electricity cost); the PAID
    // CLOUD targets are excluded (their spend is a cost, not a saving — see
    // PerTargetCloudCost; the Cloud pseudo-target has always been excluded).
    [property: JsonPropertyName("perTargetSavings")] IReadOnlyDictionary<string, double> PerTargetSavings,
    // Task #84: TOTAL electricity cost (last 7 days) = the rounded sum of the per-target
    // values (Cloud excluded; 0 when there is no traffic / no GPU time). Appended at the END
    // with a default to keep the positional construction sites source-compatible.
    [property: JsonPropertyName("electricityCost")] double ElectricityCost = 0.0,
    // Task #84: per-target electricity cost (last 7 days) for every non-Cloud target of the
    // statistics window (Cloud excluded; 0.0 for targets without GPU time). Appended at the
    // END; the `null!` default is for source-compatibility of positional construction sites —
    // production construction (CalculateCostStatus) always passes the populated dictionary.
    [property: JsonPropertyName("perTargetElectricityCost")] IReadOnlyDictionary<string, double> PerTargetElectricityCost = null!,
    // Task #178 (D3): the per-target 4-decimal-rounded token value of every PAID CLOUD target
    // (the Cloud pseudo-target plus the configured Location=Cloud / OpenAI cloud targets) —
    // the per-target home of the session's actualCloudCost on the monitor. Paid-cloud targets
    // are EXCLUDED from PerTargetSavings / PerTargetElectricityCost (same exclusion the Cloud
    // pseudo-target always had). Appended at the END; the `null!` default is for
    // source-compatibility of positional construction sites — production construction
    // (CalculateCostStatus) always passes the populated dictionary.
    [property: JsonPropertyName("perTargetCloudCost")] IReadOnlyDictionary<string, double> PerTargetCloudCost = null!);

/// <summary>
/// One row of the ordered multi-target fleet view (configured targets first, Cloud last):
/// identity, enablement, liveness (Online/Offline/Probing), the currently loaded model and
/// in-flight request count (execution tracker; Cloud always null/0), the hardware profile,
/// the ACTIVE model's daemon-reported context size in compact token format (e.g. <c>4k</c>,
/// <c>1.0M</c>) — <c>-</c> when no model is loaded or the daemon does not report it; the
/// Cloud row is always <c>-</c> — and the lowercase location classification ("local"/"remote"/
/// "cloud"; Cloud always "cloud").
/// <para>
/// Task #45 (residency visibility) adds the CONFIGURED (router-owned) effective preload
/// keep-alive policy (<c>keepAliveSeconds</c>, <c>-1</c> = indefinitely; omitted for Cloud), its
/// source discriminator (<c>keepAliveSource</c>: explicit/class/default; omitted for Cloud), the
/// FULL resident model list (<c>residentModels</c>, always serialized — <c>[]</c> when idle or
/// for Cloud) and the best-effort daemon-observed keep-alive of the first resident model
/// (<c>activeKeepAliveSeconds</c>; omitted when the daemon does not report it or no model is
/// resident).
/// </para>
/// </summary>
public sealed record MonitorFleetTargetItem(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("liveness")] string Liveness,
    [property: JsonPropertyName("inFlightRequests")] int InFlightRequests,
    [property: JsonPropertyName("contextAllocation")] string ContextAllocation,
    [property: JsonPropertyName("location")] string Location,
    [property: JsonPropertyName("url")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null,
    [property: JsonPropertyName("activeModel")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActiveModel = null,
    [property: JsonPropertyName("hardwareProfile")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HardwareProfile = null,
    // Task #45 (residency visibility): the FULL resident model list per the in-memory tracker
    // snapshot (tracker order); ALWAYS serialized as an array (empty array when idle, never
    // null — the converter writes null as []; [] for Cloud). ActiveModel remains the FIRST
    // loaded model (residentModels[0] == activeModel whenever non-empty).
    [property: JsonPropertyName("residentModels")][property: JsonConverter(typeof(ResidentModelsJsonConverter))] IReadOnlyList<string>? ResidentModels = null,
    // CONFIGURED (router-owned) effective preload keep-alive (seconds; -1 = indefinitely,
    // serialized as the literal -1); null (→ omitted) for the Cloud pseudo-target, which has no
    // OllamaTargetOptions and never hosts models. Resolved by the shared
    // PreloadKeepAlivePolicy.ResolvePreloadKeepAlive (never drifts from the preload load path).
    [property: JsonPropertyName("keepAliveSeconds")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? KeepAliveSeconds = null,
    // Which rule produced KeepAliveSeconds: "explicit" (per-node KeepAliveSeconds override),
    // "class" (cloud/server = -1, desktop = 900 convention) or "default" (router-level
    // PreloadDefaultKeepAliveSeconds fallback); null (→ omitted) for Cloud.
    [property: JsonPropertyName("keepAliveSource")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KeepAliveSource = null,
    // Best-effort daemon-observed keep_alive (seconds; -1 = indefinitely) of the FIRST resident
    // model from the existing /api/ps refresh; null (→ omitted) when absent or no model is
    // resident. Deliberately distinct from the configured KeepAliveSeconds above.
    [property: JsonPropertyName("activeKeepAliveSeconds")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ActiveKeepAliveSeconds = null,
    // Task #95 (failure-streak observability): the circuit-breaker read model of the target's
    // consecutive-failure streak (task #94 service): the live streak count, the wire circuit
    // state ("Closed"/"Cooldown"/"HalfOpen" — "Cooldown" = the breaker's Open state: tripped
    // + cooldown window active) and the remaining cooldown seconds (present ONLY while in
    // "Cooldown"; omitted for "Closed"/"HalfOpen" and for hosts without the streak service).
    [property: JsonPropertyName("failureStreak")] int FailureStreak = 0,
    [property: JsonPropertyName("circuitState")] string CircuitState = "Closed",
    [property: JsonPropertyName("cooldownRemainingSeconds")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CooldownRemainingSeconds = null);

/// <summary>
/// One agent's Virtual Wallet row of the monitor state (task #204): the compact web-monitor /
/// TUI projection of the <c>RouterWalletItem</c> wire shape (mapped through the SAME
/// <c>RouterWalletEndpoints.ToWalletItem</c> vocabulary — status / enforcement wire strings and
/// 4-decimal USD figures come from there). The block carries ONLY agents with an EFFECTIVE
/// policy (<c>ok</c>/<c>warn</c>/<c>blocked</c>; unlimited agents are excluded) and the whole
/// <c>wallets</c> array is omitted when no agent has a policy.
/// </summary>
public sealed record MonitorAgentWalletRow(
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("enforcement")] string Enforcement,
    [property: JsonPropertyName("globalLimitUsd")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? GlobalLimitUsd = null,
    [property: JsonPropertyName("windowLimitUsd")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? WindowLimitUsd = null,
    [property: JsonPropertyName("windowDays")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WindowDays = null,
    [property: JsonPropertyName("cloudSpendUsd")] double CloudSpendUsd = 0.0,
    [property: JsonPropertyName("remainingUsd")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RemainingUsd = null);

public sealed record MonitorStateResponse(
    [property: JsonPropertyName("cloudEnabled")] bool CloudEnabled,
    [property: JsonPropertyName("fleet")] IReadOnlyList<MonitorFleetTargetItem> Fleet,
    [property: JsonPropertyName("statistics")] MonitorStatisticsStatus Statistics,
    [property: JsonPropertyName("inProgress")] IReadOnlyList<MonitorInProgressItem> InProgress,
    [property: JsonPropertyName("requests")] IReadOnlyList<MonitorRecentRequestItem> Requests,
    [property: JsonPropertyName("cost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MonitorCostStatus? Cost = null,
    [property: JsonPropertyName("overhead")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MonitorOverheadStatus? Overhead = null,
    // Task #204: the Virtual Wallet summary block — present ONLY when at least one agent has
    // an effective wallet policy (explicit or "*" wildcard-resolved); unlimited agents and the
    // "*" template row are excluded; absent (null → omitted) when no policy is configured or
    // the wallet service is not registered.
    [property: JsonPropertyName("wallets")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MonitorAgentWalletRow>? Wallets = null);

/// <summary>
/// Per-period usage statistics keyed by display target name, plus a reserved "total" key.
/// </summary>
public sealed record MonitorStatisticsStatus(
    [property: JsonPropertyName("today")] IReadOnlyDictionary<string, ActivityStatisticsTotals> Today,
    [property: JsonPropertyName("last7Days")] IReadOnlyDictionary<string, ActivityStatisticsTotals> Last7Days);

public sealed record MonitorInProgressItem(
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("estimatedPromptTokens")] int EstimatedPromptTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("reasoningEffort")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonPropertyName("sessionId")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("agentId")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId = null);

public sealed record MonitorRecentRequestItem(
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("estimatedPromptTokens")] int EstimatedPromptTokens,
    [property: JsonPropertyName("actualPromptTokens")] int? ActualPromptTokens,
    [property: JsonPropertyName("actualResponseTokens")] int? ActualResponseTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("statusCode")] int? StatusCode,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("rawPromptTokens")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RawPromptTokens = null,
    [property: JsonPropertyName("reasoningEffort")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonPropertyName("sessionId")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("agentId")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId = null,
    // Display-only cached prompt-token count of this request (a subset of actualPromptTokens);
    // null = no usage was captured / the target did not report a cached count.
    [property: JsonPropertyName("cachedInputTokens")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CachedInputTokens = null);

public sealed record MonitorOverheadRecommendation(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("observedFactor")] double ObservedFactor,
    [property: JsonPropertyName("sampleCount")] int SampleCount);

public sealed record MonitorOverheadStatus(
    [property: JsonPropertyName("configuredFactor")] double ConfiguredFactor,
    [property: JsonPropertyName("estimator")] string Estimator,
    [property: JsonPropertyName("overallObservedFactor")] double? OverallObservedFactor,
    [property: JsonPropertyName("sampleCount")] int SampleCount,
    [property: JsonPropertyName("models")] IReadOnlyList<MonitorOverheadRecommendation> Models);
