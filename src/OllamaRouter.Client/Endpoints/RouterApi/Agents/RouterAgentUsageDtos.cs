using System.Text.Json.Serialization;

namespace OllamaRouter.Endpoints.RouterApi.Agents;

/// <summary>
/// The raw counter block reused for the <c>today</c> / <c>last7Days</c> / <c>total</c> (all
/// stored days = lifetime) windows of the per-agent usage endpoints (task #179): requests +
/// input tokens (CACHED INCLUSIVE; <c>cachedInputTokens</c> reported separately as a
/// subset) + output tokens + cumulative GPU time (<c>elapsedMs</c> as <c>double</c>, the
/// session wire convention). Raw counters only — cost figures are separate, nullable fields
/// on the row/response records (computed at READ time, never persisted).
/// </summary>
public sealed record RouterAgentUsageTotals(
    [property: JsonPropertyName("requests")] int Requests,
    [property: JsonPropertyName("inputTokens")] int InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] int CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] int OutputTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs);

/// <summary>
/// One row of <c>GET /api/router/monitor/agents</c> (task #179): the stored agent ID
/// (first-seen casing), the last-seen timestamp, the <see cref="RouterAgentUsageTotals"/>
/// blocks for today / the last 7 days / all stored days, the five cost figures (covering
/// all stored days — lifetime — or the inclusive trailing <c>[today-(days-1)..today]</c>
/// window when <c>?days=N</c> is specified), and the optional <see cref="Window"/> counter
/// block (populated with the same inclusive trailing <c>[today-(days-1)..today]</c> raw
/// counters when <c>?days=N</c> is specified; null-omitted for lifetime requests). The cost
/// fields are null-omitted when no pricing source is usable (the token totals are always
/// present).
/// </summary>
public sealed record RouterAgentUsageItem(
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("lastSeenAt")] DateTimeOffset LastSeenAt,
    [property: JsonPropertyName("today")] RouterAgentUsageTotals Today,
    [property: JsonPropertyName("last7Days")] RouterAgentUsageTotals Last7Days,
    [property: JsonPropertyName("total")] RouterAgentUsageTotals Total,
    [property: JsonPropertyName("cloudValue")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CloudValue,
    [property: JsonPropertyName("electricityCost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ElectricityCost,
    [property: JsonPropertyName("savings")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Savings,
    [property: JsonPropertyName("actualCloudCost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ActualCloudCost,
    [property: JsonPropertyName("cost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Cost,
    [property: JsonPropertyName("window")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RouterAgentUsageTotals? Window = null);

/// <summary>
/// Response of <c>GET /api/router/monitor/agents</c> (task #179): every known agent,
/// MOST-RECENTLY-ACTIVE FIRST (decision D2: <c>lastSeenAt</c> desc, tie-break agent ID
/// ordinal). <see cref="Currency"/> is the configured <c>Pricing:Currency</c> symbol and is
/// null-omitted when no pricing source is usable (all cost fields are then absent too).
/// An empty store yields <c>count: 0</c> and an empty <c>agents</c> array.
/// </summary>
public sealed record RouterAgentUsageListResponse(
    [property: JsonPropertyName("currency")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Currency,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("agents")] IReadOnlyList<RouterAgentUsageItem> Agents);

/// <summary>
/// One row of the <c>perDay</c> breakdown of
/// <c>GET /api/router/monitor/agents/{*agentId}</c> (task #179): the calendar day (ascending
/// order) and that day's summed raw counters (flat, not nested — the day rows carry no cost
/// figures).
/// </summary>
public sealed record RouterAgentUsageDayItem(
    [property: JsonPropertyName("date")] DateTime Date,
    [property: JsonPropertyName("requests")] int Requests,
    [property: JsonPropertyName("inputTokens")] int InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] int CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] int OutputTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs);

/// <summary>
/// One row of the nested <c>models</c> array of a <c>perTarget</c> row (task #179, decision
/// D3): the stored model key (raw trimmed name; <c>*</c> for model-less data) and the
/// agent's raw counters for that (target, model) pair (lifetime, or the task #204
/// <c>?days=N</c> windowed counters). The cost figures live on the per-target row; task
/// #204 additionally exposes this model's OWN <see cref="CloudValue"/> (4-decimal rounded
/// under the SAME rate cascade as the target row — per-model values are rounded
/// individually, so their sum may differ from the target's <c>cloudValue</c> by ≤ 0.0001
/// per model); null-omitted when no pricing source is usable.
/// </summary>
public sealed record RouterAgentUsageModelItem(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("requests")] int Requests,
    [property: JsonPropertyName("inputTokens")] int InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] int CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] int OutputTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("cloudValue")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CloudValue = null);

/// <summary>
/// One row of the <c>perTarget</c> breakdown of
/// <c>GET /api/router/monitor/agents/{*agentId}</c> (task #179, decision D3): the target's
/// lifetime raw counters + the target's cost figures (computed at read time through the
/// SHARED monitor cost math) + the NESTED per-model raw-counter rows. The paid-cloud rows
/// (Cloud pseudo-target + configured Location=Cloud / OpenAI cloud targets) carry
/// <c>electricityCost: 0</c> and <c>savings: 0</c> with <c>cloudValue</c> = the actual paid
/// cost at each called model's own price; the local/remote rows are savings-earning
/// (cloud value at the baseline minus electricity). <c>actualCloudCost</c>/<c>cost</c> are
/// top-level agent fields only — never on the per-target rows (mirrors the session detail).
/// </summary>
public sealed record RouterAgentUsageTargetItem(
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("requests")] int Requests,
    [property: JsonPropertyName("inputTokens")] int InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] int CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] int OutputTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("cloudValue")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CloudValue,
    [property: JsonPropertyName("electricityCost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ElectricityCost,
    [property: JsonPropertyName("savings")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Savings,
    [property: JsonPropertyName("models")] IReadOnlyList<RouterAgentUsageModelItem> Models);

/// <summary>
/// Response of <c>GET /api/router/monitor/agents/{*agentId}</c> (task #179): the agent's
/// lifetime raw counters + the <see cref="RouterAgentUsageTotals"/> windows at the top
/// level, the LIFETIME cost figures (decision D1) — <c>actualCloudCost</c> is the paid-cloud
/// spend, <c>cost</c> = round(actualCloudCost + electricityCost, 4) — plus the <c>perDay</c>
/// breakdown (all stored days, ascending) and the <c>perTarget</c> breakdown (configured
/// fleet order, Cloud last, historical since-renamed/removed targets appended after;
/// NESTED per-model rows, decision D3). Unknown agent ⇒ 404 <c>OllamaErrorResponse</c>.
/// </summary>
public sealed record RouterAgentUsageDetailResponse(
    [property: JsonPropertyName("currency")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Currency,
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("lastSeenAt")] DateTimeOffset LastSeenAt,
    [property: JsonPropertyName("requests")] int Requests,
    [property: JsonPropertyName("inputTokens")] int InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] int CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] int OutputTokens,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("today")] RouterAgentUsageTotals Today,
    [property: JsonPropertyName("last7Days")] RouterAgentUsageTotals Last7Days,
    [property: JsonPropertyName("total")] RouterAgentUsageTotals Total,
    [property: JsonPropertyName("cloudValue")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CloudValue,
    [property: JsonPropertyName("electricityCost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ElectricityCost,
    [property: JsonPropertyName("savings")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Savings,
    [property: JsonPropertyName("actualCloudCost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ActualCloudCost,
    [property: JsonPropertyName("cost")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Cost,
    [property: JsonPropertyName("perDay")] IReadOnlyList<RouterAgentUsageDayItem> PerDay,
    [property: JsonPropertyName("perTarget")] IReadOnlyList<RouterAgentUsageTargetItem> PerTarget);
