using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaRouter.Configuration;
using OllamaRouter.Middleware;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Wallets;

namespace OllamaRouter.Endpoints.RouterApi.Wallets;

/// <summary>
/// The Virtual Wallet management endpoints of the OllamaRouter programmatic management API
/// (task #200) — the management SURFACE on top of the #197 wallet domain:
/// <list type="bullet">
/// <item><c>GET /api/router/wallets</c> — every relevant agent's wallet (keyless read; the
/// <c>"*"</c> template row is excluded — it is not an agent).</item>
/// <item><c>GET /api/router/wallets/{*agentId}</c> — one agent's wallet (keyless; 404 for an
/// UNKNOWN agent — statistics-known, explicit policy, durable wallet state or a configured
/// <c>"*"</c> wildcard, decision 2).</item>
/// <item><c>PUT /api/router/wallets/{*agentId}</c> — create/update (upsert) the agent's FULL
/// policy (key-protected; full replace — absent field = cap disabled; persisted to
/// <c>config/config.json</c> FIRST, 500 with NO in-memory change on failure).</item>
/// <item><c>POST /api/router/wallets/{*tail}</c> — the ADJUST action (key-protected; terminal
/// catch-all with trailing <c>/adjust</c> suffix sniffing — a catch-all parameter may only
/// occupy the LAST segment of a route template, the RouterPreloadEndpoints ROUTE NOTE
/// precedent): delta top-up (negative = legal operator debit), absolute
/// <c>setAdjustmentUsd</c> or <c>resetGlobal</c> baseline; unknown agents allowed
/// (pre-provisioned credits).</item>
/// <item><c>DELETE /api/router/wallets/{*agentId}</c> — clean slate (key-protected): the
/// policy is removed from <c>config/config.json</c> FIRST (failure → 500 with
/// <c>state/wallets.json</c> untouched), then the durable adjustment state is cleared;
/// 404 for an unknown agent.</item>
/// </list>
/// All USD figures are rounded to 4 decimals on the wire (the #197 wire convention — the
/// domain is unrounded) and the status/enforcement vocabularies are mapped to wire strings
/// (<c>ok/warn/blocked/unlimited</c>, <c>warn/block-cloud/strict-block</c>) — the shared
/// client DTOs never reference the server enums.
/// </summary>
public static class RouterWalletEndpoints
{
    /// <summary>Maps the five Virtual Wallet management endpoints (task #200).</summary>
    public static WebApplication MapRouterWalletEndpoints(this WebApplication app)
    {
        app.MapGet("/api/router/wallets", (IAgentWalletService walletService) =>
        {
            var rows = walletService.GetAllStatuses()
                .Select(ToWalletItem)
                .ToList();

            return Results.Json(
                new RouterWalletListResponse { Count = rows.Count, Wallets = rows },
                OllamaRouterJsonSerializerContext.Default.RouterWalletListResponse);
        })
        .WithName("GetRouterWallets")
        .WithTags("Virtual Wallets")
        .WithSummary("List every agent's Virtual Wallet (policy, status, spend, remaining budgets).")
        .WithDescription("Read-only list of every relevant agent's wallet, sorted by agent id: "
            + "the union of the explicit policy keys, the statistics-known agents and the agents "
            + "with a durable top-up in state/wallets.json. The \"*\" wildcard TEMPLATE row is "
            + "never included (it is not an agent); manage it via /api/router/wallets/*. All USD "
            + "figures are rounded to 4 decimals; a null policy means the agent is unlimited. "
            + "Read-only — no key required in default mode.");

        app.MapGet("/api/router/wallets/{*agentId}", (
            IAgentWalletService walletService,
            IAgentStatisticsService agentStatistics,
            IOptionsMonitor<OllamaRouterOptions> options,
            string agentId) =>
        {
            var resolved = ResolveAgentId(agentId);
            if (resolved.Error is not null)
            {
                return WalletFailure(resolved.Error, StatusCodes.Status400BadRequest);
            }

            var key = AgentIdentity.KeyOf(resolved.AgentId!);
            if (!IsKnownAgent(key, walletService, agentStatistics, options.CurrentValue))
            {
                return WalletNotFound($"wallet not found: {key}");
            }

            return Results.Json(
                ToWalletItem(walletService.GetStatus(key)),
                OllamaRouterJsonSerializerContext.Default.RouterWalletItem);
        })
        .WithName("GetRouterWallet")
        .WithTags("Virtual Wallets")
        .WithSummary("One agent's Virtual Wallet detail.")
        .WithDescription("The agent's full wallet state (policy — with the isWildcard flag when "
            + "the \"*\" fallback applies — caps, spend, in-flight reservations, durable credit "
            + "adjustment, reset baseline and remaining budgets; USD rounded to 4 decimals). "
            + "An agent is KNOWN when it appears in the per-agent statistics, has an explicit "
            + "policy, has a durable top-up in state/wallets.json, or a \"*\" wildcard policy is "
            + "configured (then every agent resolves through the fallback); otherwise 404. "
            + "Read-only — no key required in default mode.");

        app.MapPut("/api/router/wallets/{*agentId}", PutWalletPolicyHandler)
        .WithName("SetRouterWalletPolicy")
        .WithTags("Virtual Wallets")
        .WithSummary("Create or FULLY REPLACE one agent's wallet policy (upsert).")
        .WithDescription("Full policy replace (maintainer decision): the policy object is "
            + "replaced wholesale — an absent field disables the corresponding cap and an "
            + "absent enforcement level normalizes to \"warn\" (matching "
            + "AgentWalletPolicyOptions.Normalize). Persisted to config/config.json under "
            + "OllamaRouter:Wallets:Agents:{agentKey} BEFORE the in-memory apply (a 500 never "
            + "leaves memory and disk diverged; sibling keys and every other agent's entry are "
            + "preserved). The literal \"*\" agent id manages the fleet-wide wildcard default "
            + "policy. Validation 400: negative/non-finite caps, windowDays < 1, unknown "
            + "enforcement value, blank agent id. API-key protected in default mode.");

        // ROUTE NOTE (catch-all constraint, the RouterPreloadEndpoints precedent): a catch-all
        // parameter may only occupy the LAST segment of a route template — the spec's
        // POST /api/router/wallets/{*agentId}/adjust cannot be mapped verbatim. The adjust
        // action is therefore registered as the terminal POST /api/router/wallets/{*tail}
        // catch-all and the mandatory trailing "/adjust" suffix is sniffed here to recover
        // the agent id (case-insensitive suffix match; missing suffix → 404).
        app.MapPost("/api/router/wallets/{*tail}", AdjustWalletHandler)
        .WithName("AdjustRouterWallet")
        .WithTags("Virtual Wallets")
        .WithSummary("Apply a durable credit top-up / absolute adjustment / global reset to a wallet.")
        .WithDescription("Registered as the catch-all POST /api/router/wallets/{tail} route (a "
            + "catch-all parameter may only occupy the LAST segment of a route template); the "
            + "mandatory trailing \"/adjust\" suffix is sniffed (missing suffix → 404). "
            + "'addUsd' is a DELTA top-up (a negative delta is a legal operator debit); "
            + "'setAdjustmentUsd' sets the cumulative top-up absolutely (mutually exclusive "
            + "with 'addUsd'); 'resetGlobal': true moves the global measurement start point to "
            + "today (the top-up SURVIVES a reset). At least one field is required (all-absent "
            + "→ 400); non-finite values → 400. Unknown agents are ALLOWED (pre-provisioned "
            + "credits). API-key protected in default mode.");

        app.MapDelete("/api/router/wallets/{*agentId}", DeleteWalletHandler)
        .WithName("DeleteRouterWalletPolicy")
        .WithTags("Virtual Wallets")
        .WithSummary("Clean slate: remove the agent's wallet policy AND durable adjustment state.")
        .WithDescription("Clean slate in the safe order (no divergence on failure): (1) the "
            + "agent's explicit policy is removed from config/config.json (a persistence failure "
            + "is 500 with state/wallets.json UNTOUCHED); (2) the durable adjustment state "
            + "(top-up + reset baseline) is cleared (fail-open). Unknown agents → 404 (same "
            + "known-agent definition as GET single, checked BEFORE any mutation); the echo is "
            + "the post-delete wallet status (typically \"unlimited\"). API-key protected in "
            + "default mode.");

        return app;
    }

    /// <summary>
    /// Handler of <c>PUT /api/router/wallets/{*agentId}</c>: validates the full-replace body,
    /// persists the NORMALIZED policy to <c>config/config.json</c> FIRST (failure → 500 with
    /// NO in-memory change) and echoes the post-operation wallet.
    /// </summary>
    private static async Task<IResult> PutWalletPolicyHandler(
        HttpRequest request,
        IServiceProvider serviceProvider,
        IAgentWalletService walletService,
        string agentId,
        CancellationToken cancellationToken)
    {
        var resolved = ResolveAgentId(agentId);
        if (resolved.Error is not null)
        {
            return WalletFailure(resolved.Error, StatusCodes.Status400BadRequest);
        }

        SetWalletPolicyRequest? policyRequest;
        try
        {
            policyRequest = await JsonSerializer.DeserializeAsync(
                request.Body,
                OllamaRouterJsonSerializerContext.Default.SetWalletPolicyRequest,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            policyRequest = null;
        }

        if (!TryBuildPolicy(policyRequest, out var policy, out var validationError))
        {
            return WalletFailure(validationError!, StatusCodes.Status400BadRequest);
        }

        var persistence = serviceProvider.GetService<IRouterConfigPersistence>();
        if (persistence is null)
        {
            return WalletFailure(
                "router configuration persistence is not available in this host",
                StatusCodes.Status500InternalServerError);
        }

        var key = AgentIdentity.KeyOf(resolved.AgentId!);
        var result = await persistence.PersistWalletPolicyAsync(key, policy, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return WalletFailure(
                $"failed to persist wallet policy: {result.Error}",
                StatusCodes.Status500InternalServerError);
        }

        return Results.Json(
            new RouterWalletMutationResponse
            {
                Success = true,
                Message = $"Wallet policy updated for agent '{key}'.",
                Wallet = ToWalletItem(walletService.GetStatus(key)),
            },
            OllamaRouterJsonSerializerContext.Default.RouterWalletMutationResponse);
    }

    /// <summary>
    /// Handler of <c>POST /api/router/wallets/{*tail}</c> (the adjust action): sniffs the
    /// trailing <c>/adjust</c> suffix, validates the mutually-exclusive adjust fields and
    /// applies them through <see cref="IAgentWalletService.AdjustWallet"/> (unknown agents are
    /// allowed — pre-provisioned credits, decision 2).
    /// </summary>
    private static async Task<IResult> AdjustWalletHandler(
        HttpRequest request,
        IAgentWalletService walletService,
        string tail,
        CancellationToken cancellationToken)
    {
        const string AdjustSuffix = "/adjust";
        var trimmedTail = Uri.UnescapeDataString(tail).TrimStart('/');
        if (!trimmedTail.EndsWith(AdjustSuffix, StringComparison.OrdinalIgnoreCase) ||
            trimmedTail.Length == AdjustSuffix.Length)
        {
            return WalletNotFound($"invalid wallet adjust path: expected /api/router/wallets/{{agentId}}/adjust");
        }

        var resolved = ResolveAgentId(trimmedTail[..^AdjustSuffix.Length]);
        if (resolved.Error is not null)
        {
            return WalletFailure(resolved.Error, StatusCodes.Status400BadRequest);
        }

        AdjustWalletRequest? adjustRequest;
        try
        {
            adjustRequest = await JsonSerializer.DeserializeAsync(
                request.Body,
                OllamaRouterJsonSerializerContext.Default.AdjustWalletRequest,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            adjustRequest = null;
        }

        if (!TryValidateAdjust(adjustRequest, out var validationError))
        {
            return WalletFailure(validationError!, StatusCodes.Status400BadRequest);
        }

        var key = AgentIdentity.KeyOf(resolved.AgentId!);

        // The ABSOLUTE form is converted to the domain's delta-additive primitive:
        // delta = setValue - the currently stored cumulative top-up.
        double? delta = adjustRequest!.AddUsd;
        if (adjustRequest.SetAdjustmentUsd is { } absolute)
        {
            delta = absolute - walletService.GetStatus(key).CreditAdjustmentUsd;
        }

        walletService.AdjustWallet(
            key,
            delta,
            adjustRequest.ResetGlobal == true ? DateOnly.FromDateTime(DateTime.Today) : null);

        return Results.Json(
            new RouterWalletMutationResponse
            {
                Success = true,
                Message = $"Wallet adjustment applied for agent '{key}'.",
                Wallet = ToWalletItem(walletService.GetStatus(key)),
            },
            OllamaRouterJsonSerializerContext.Default.RouterWalletMutationResponse);
    }

    /// <summary>
    /// Handler of <c>DELETE /api/router/wallets/{*agentId}</c>: clean slate in the safe order —
    /// the config policy removal FIRST (failure → 500 with the durable state untouched), then
    /// the fail-open durable-state clear.
    /// </summary>
    private static async Task<IResult> DeleteWalletHandler(
        IServiceProvider serviceProvider,
        IAgentWalletService walletService,
        IAgentStatisticsService agentStatistics,
        IOptionsMonitor<OllamaRouterOptions> options,
        string agentId,
        CancellationToken cancellationToken)
    {
        var resolved = ResolveAgentId(agentId);
        if (resolved.Error is not null)
        {
            return WalletFailure(resolved.Error, StatusCodes.Status400BadRequest);
        }

        var key = AgentIdentity.KeyOf(resolved.AgentId!);
        if (!IsKnownAgent(key, walletService, agentStatistics, options.CurrentValue))
        {
            return WalletNotFound($"wallet not found: {key}");
        }

        var persistence = serviceProvider.GetService<IRouterConfigPersistence>();
        if (persistence is null)
        {
            return WalletFailure(
                "router configuration persistence is not available in this host",
                StatusCodes.Status500InternalServerError);
        }

        // (1) Config first: a failure here leaves state/wallets.json untouched (the ordering
        // guarantees the two stores can never diverge on a failed delete).
        var result = await persistence.PersistWalletPolicyAsync(key, null, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return WalletFailure(
                $"failed to remove wallet policy: {result.Error}",
                StatusCodes.Status500InternalServerError);
        }

        // (2) Durable adjustment state (fail-open — ClearWallet never throws on I/O failure).
        walletService.ClearWallet(key);

        return Results.Json(
            new RouterWalletMutationResponse
            {
                Success = true,
                Message = $"Wallet policy and adjustment state removed for agent '{key}'.",
                Wallet = ToWalletItem(walletService.GetStatus(key)),
            },
            OllamaRouterJsonSerializerContext.Default.RouterWalletMutationResponse);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    // The known-agent definition (task #200 decision 2 — backs the GET-single 404 rule and the
    // DELETE 404 rule): the agent is KNOWN when ANY of the statistics store knows it, an
    // explicit policy exists, the "*" wildcard policy is configured (then every agent resolves
    // through the fallback) or a durable wallets.json entry exists.
    private static bool IsKnownAgent(
        string agentKey,
        IAgentWalletService walletService,
        IAgentStatisticsService agentStatistics,
        OllamaRouterOptions options)
    {
        var wallets = options.Wallets;
        return wallets.Agents.ContainsKey(agentKey) ||
               wallets.Agents.ContainsKey(WalletOptions.WildcardKey) ||
               walletService.HasWalletState(agentKey) ||
               agentStatistics.TryGetAgent(agentKey) is not null;
    }

    /// <summary>
    /// Normalizes one per-agent route segment: URI-unescape + leading-slash trim (the
    /// agents-endpoint catch-all pattern); blank/whitespace-only → a 400 error (the endpoint
    /// MUST reject blank ids BEFORE <see cref="AgentIdentity.KeyOf"/>, which would otherwise
    /// map a blank id to the well-known "_unattributed" row). The literal "*" passes through.
    /// </summary>
    private static (string? AgentId, string? Error) ResolveAgentId(string rawSegment)
    {
        var segment = Uri.UnescapeDataString(rawSegment).TrimStart('/');
        return string.IsNullOrWhiteSpace(segment)
            ? (null, "the wallet agent id is required and cannot be blank")
            : (segment, null);
    }

    /// <summary>
    /// Validates the full-replace PUT body and builds the NORMALIZED domain policy (the
    /// endpoint passes an already-normalized policy to persistence — enforcement is never
    /// null on the wire path). Returns false with the 400 message on validation failure.
    /// </summary>
    private static bool TryBuildPolicy(
        SetWalletPolicyRequest? request,
        out AgentWalletPolicyOptions policy,
        out string? error)
    {
        policy = new AgentWalletPolicyOptions();
        error = null;

        if (request is null)
        {
            error = "a JSON body with the wallet policy fields is required";
            return false;
        }

        if (request.GlobalLimitUsd is { } global && (!double.IsFinite(global) || global < 0))
        {
            error = "globalLimitUsd must be a finite number >= 0";
            return false;
        }

        if (request.WindowLimitUsd is { } window && (!double.IsFinite(window) || window < 0))
        {
            error = "windowLimitUsd must be a finite number >= 0";
            return false;
        }

        if (request.WindowDays is { } days && days < 1)
        {
            error = "windowDays must be >= 1";
            return false;
        }

        var enforcement = WalletEnforcement.Warn;
        if (request.Enforcement is { } enforcementText &&
            !TryParseEnforcement(enforcementText, out enforcement))
        {
            error = "enforcement must be one of \"warn\", \"block-cloud\" or \"strict-block\"";
            return false;
        }

        policy = new AgentWalletPolicyOptions
        {
            GlobalLimitUsd = request.GlobalLimitUsd,
            WindowLimitUsd = request.WindowLimitUsd,
            WindowDays = request.WindowDays,
            Enforcement = enforcement
        };
        policy.Normalize();
        return true;
    }

    // Wire-string → enum (case-insensitive; the wire vocabulary is the kebab-case form).
    private static bool TryParseEnforcement(string value, out WalletEnforcement enforcement)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "warn":
                enforcement = WalletEnforcement.Warn;
                return true;
            case "block-cloud":
                enforcement = WalletEnforcement.BlockCloud;
                return true;
            case "strict-block":
                enforcement = WalletEnforcement.StrictBlock;
                return true;
            default:
                enforcement = WalletEnforcement.Warn;
                return false;
        }
    }

    /// <summary>
    /// Validates the adjust body: at least one field, mutual exclusion of the delta and
    /// absolute forms, finite values (a NEGATIVE addUsd is a legal operator debit).
    /// </summary>
    private static bool TryValidateAdjust(AdjustWalletRequest? request, out string? error)
    {
        error = null;
        if (request is null)
        {
            error = "a JSON body with at least one adjust field (addUsd / setAdjustmentUsd / resetGlobal) is required";
            return false;
        }

        if (request.AddUsd is not null && request.SetAdjustmentUsd is not null)
        {
            error = "addUsd and setAdjustmentUsd are mutually exclusive";
            return false;
        }

        if (request.AddUsd is null && request.SetAdjustmentUsd is null && request.ResetGlobal is null)
        {
            error = "at least one of addUsd / setAdjustmentUsd / resetGlobal is required";
            return false;
        }

        if (request.AddUsd is { } add && !double.IsFinite(add))
        {
            error = "addUsd must be a finite number";
            return false;
        }

        if (request.SetAdjustmentUsd is { } set && !double.IsFinite(set))
        {
            error = "setAdjustmentUsd must be a finite number";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Domain status → wire item (4-decimal rounding, status/enforcement wire strings, the
    /// null-omitted policy for unlimited agents).
    /// </summary>
    internal static RouterWalletItem ToWalletItem(WalletStatus status) => new()
    {
        AgentId = status.AgentId,
        Status = status.Unlimited
            ? "unlimited"
            : status.Status switch
            {
                WalletEvaluationStatus.Warn => "warn",
                WalletEvaluationStatus.Blocked => "blocked",
                _ => "ok",
            },
        Policy = status.Policy is { } policy ? new RouterWalletPolicyDto
        {
            GlobalLimitUsd = policy.GlobalLimitUsd,
            WindowLimitUsd = policy.WindowLimitUsd,
            WindowDays = policy.WindowDays,
            Enforcement = policy.Enforcement switch
            {
                WalletEnforcement.BlockCloud => "block-cloud",
                WalletEnforcement.StrictBlock => "strict-block",
                _ => "warn",
            },
            IsWildcard = policy.IsWildcard,
        } : null,
        CloudSpendUsd = Math.Round(status.CloudSpendUsd, 4),
        WindowSpendUsd = Math.Round(status.WindowSpendUsd, 4),
        InFlightUsd = Math.Round(status.InFlightUsd, 4),
        CreditAdjustmentUsd = Math.Round(status.CreditAdjustmentUsd, 4),
        GlobalResetDate = status.GlobalResetDate,
        GlobalRemainingUsd = status.GlobalRemainingUsd is { } globalRemaining
            ? Math.Round(globalRemaining, 4)
            : null,
        WindowRemainingUsd = status.WindowRemainingUsd is { } windowRemaining
            ? Math.Round(windowRemaining, 4)
            : null,
        RemainingUsd = status.RemainingUsd is { } remaining
            ? Math.Round(remaining, 4)
            : null,
    };

    private static IResult WalletNotFound(string error) => Results.Json(
        new OllamaErrorResponse(error),
        OllamaRouterJsonSerializerContext.Default.OllamaErrorResponse,
        statusCode: StatusCodes.Status404NotFound);

    private static IResult WalletFailure(string error, int statusCode) => Results.Json(
        new RouterWalletMutationResponse { Success = false, Message = error },
        OllamaRouterJsonSerializerContext.Default.RouterWalletMutationResponse,
        statusCode: statusCode);
}
