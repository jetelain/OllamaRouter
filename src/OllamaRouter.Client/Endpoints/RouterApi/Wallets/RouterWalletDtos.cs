using System.Text.Json.Serialization;

namespace OllamaRouter.Endpoints.RouterApi.Wallets;

/// <summary>
/// The wallet policy wire shape (task #200): the three configured cap fields (null = cap
/// disabled) plus the enforcement level as a wire STRING (<c>warn</c> / <c>block-cloud</c> /
/// <c>strict-block</c> — the client assembly is standalone, so the server enums are never
/// referenced). <see cref="IsWildcard"/> marks the <c>"*"</c> wildcard fallback applied to an
/// agent without an explicit policy (on the <c>"*"</c> row itself the policy is an EXACT
/// match, so the flag is false — it is the template, not a fallback).
/// </summary>
public sealed record RouterWalletPolicyDto
{
    [JsonPropertyName("globalLimitUsd")]
    public double? GlobalLimitUsd { get; init; }

    [JsonPropertyName("windowLimitUsd")]
    public double? WindowLimitUsd { get; init; }

    [JsonPropertyName("windowDays")]
    public int? WindowDays { get; init; }

    [JsonPropertyName("enforcement")]
    public string Enforcement { get; init; } = "warn";

    [JsonPropertyName("isWildcard")]
    public bool IsWildcard { get; init; }
}

/// <summary>
/// One agent's wallet state on the wire (task #200): all USD figures are rounded to 4 decimals
/// (the domain is unrounded — the #197 wire convention), dates use the <c>yyyy-MM-dd</c> form
/// and null-optional fields are null-omitted. <see cref="Status"/> is the wire string
/// (<c>ok</c>/<c>warn</c>/<c>blocked</c>/<c>unlimited</c>); <see cref="Policy"/> is null
/// (omitted) when the agent is unlimited; a null <see cref="RemainingUsd"/> means an unlimited
/// budget.
/// </summary>
public sealed record RouterWalletItem
{
    [JsonPropertyName("agentId")]
    public required string AgentId { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("policy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouterWalletPolicyDto? Policy { get; init; }

    [JsonPropertyName("cloudSpendUsd")]
    public double CloudSpendUsd { get; init; }

    [JsonPropertyName("windowSpendUsd")]
    public double WindowSpendUsd { get; init; }

    [JsonPropertyName("inFlightUsd")]
    public double InFlightUsd { get; init; }

    [JsonPropertyName("creditAdjustmentUsd")]
    public double CreditAdjustmentUsd { get; init; }

    [JsonPropertyName("globalResetDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? GlobalResetDate { get; init; }

    [JsonPropertyName("globalRemainingUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GlobalRemainingUsd { get; init; }

    [JsonPropertyName("windowRemainingUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WindowRemainingUsd { get; init; }

    [JsonPropertyName("remainingUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? RemainingUsd { get; init; }
}

/// <summary>
/// The <c>GET /api/router/wallets</c> response envelope (task #200): the row count plus the
/// wallet rows sorted by agent id. The <c>"*"</c> template row is never included (#197 design).
/// </summary>
public sealed record RouterWalletListResponse
{
    [JsonPropertyName("count")]
    public int Count { get; init; }

    [JsonPropertyName("wallets")]
    public required IReadOnlyList<RouterWalletItem> Wallets { get; init; }
}

/// <summary>
/// The <c>PUT /api/router/wallets/{agentId}</c> request body (task #200): a FULL policy
/// replace — absent fields disable the corresponding cap and an absent enforcement level
/// normalizes to <c>warn</c> (matching <c>AgentWalletPolicyOptions.Normalize</c>).
/// </summary>
public sealed record SetWalletPolicyRequest
{
    [JsonPropertyName("globalLimitUsd")]
    public double? GlobalLimitUsd { get; init; }

    [JsonPropertyName("windowLimitUsd")]
    public double? WindowLimitUsd { get; init; }

    [JsonPropertyName("windowDays")]
    public int? WindowDays { get; init; }

    [JsonPropertyName("enforcement")]
    public string? Enforcement { get; init; }
}

/// <summary>
/// The <c>POST /api/router/wallets/{agentId}/adjust</c> request body (task #200):
/// <see cref="AddUsd"/> is a delta top-up (a negative delta is a legal operator debit),
/// <see cref="SetAdjustmentUsd"/> sets the cumulative top-up absolutely (mutually exclusive
/// with <see cref="AddUsd"/>) and <see cref="ResetGlobal"/> moves the global measurement
/// start point to today (the top-up SURVIVES the reset). At least one field is required.
/// </summary>
public sealed record AdjustWalletRequest
{
    [JsonPropertyName("addUsd")]
    public double? AddUsd { get; init; }

    [JsonPropertyName("setAdjustmentUsd")]
    public double? SetAdjustmentUsd { get; init; }

    [JsonPropertyName("resetGlobal")]
    public bool? ResetGlobal { get; init; }
}

/// <summary>
/// The shared mutation response of the wallet write endpoints (task #200): the outcome plus
/// the post-operation wallet echo (null-omitted; matches the targets/api-keys mutation shape).
/// </summary>
public sealed record RouterWalletMutationResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("wallet")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouterWalletItem? Wallet { get; init; }
}
