using System.Globalization;
using System.Text.Json;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.Cli.Commands;

/// <summary>
/// <c>ollamarouter wallet list|show|set|add|reset|remove</c> (task #200): the Virtual Wallet
/// management surface of the CLI on top of <c>/api/router/wallets</c>. <c>set</c> is a
/// FETCH-MERGE-PUT (maintainer decision 3): it GETs the current wallet first (404 → empty
/// base policy), merges the provided flags onto it and PUTs the merged FULL policy — setting
/// one field never clobbers the others; <c>--clear-global</c> / <c>--clear-window</c> remove
/// individual caps. <c>add</c> is a delta top-up (a negative value is a legal operator
/// debit); <c>reset</c> moves the global measurement baseline only (the top-up survives);
/// <c>remove</c> is the clean-slate DELETE (no interactive confirmation — the CLI is
/// scriptable, consistent with <c>target remove</c>). Every sub-verb runs the daemon
/// auto-start gate first. Exit codes: 0 success; 1 API/runtime failure; 2 usage error.
/// </summary>
public sealed class WalletCommand : IRouterCommand
{
    public string Name => "wallet";
    public IReadOnlyList<string> Aliases => [];
    public string Description => "Manage per-agent Virtual Wallets: list|show|set|add|reset|remove.";

    public async Task<int> ExecuteAsync(CliContext context, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            Usage(context);
            return 2;
        }

        return args[0].ToLowerInvariant() switch
        {
            "list" => await ListAsync(context, args.Skip(1).ToList(), ct),
            "show" => await ShowAsync(context, args.Skip(1).ToList(), ct),
            "set" => await SetAsync(context, args.Skip(1).ToList(), ct),
            "add" => await AddAsync(context, args.Skip(1).ToList(), ct),
            "reset" => await ResetAsync(context, args.Skip(1).ToList(), ct),
            "remove" => await RemoveAsync(context, args.Skip(1).ToList(), ct),
            _ => Unknown(context),
        };
    }

    // ------------------------------------------------------------------
    //  list
    // ------------------------------------------------------------------

    private async Task<int> ListAsync(CliContext context, List<string> args, CancellationToken ct)
    {
        if (!TrySplitJson(context, args, out var json))
        {
            return 2;
        }

        var gate = await DaemonGate.EnsureRunningAsync(context, ct);
        if (gate.HasValue)
        {
            return gate.Value;
        }

        RouterWalletListResponse response;
        try
        {
            response = await context.Client.GetWalletsAsync(ct);
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        if (json)
        {
            context.Output.WriteLine(JsonSerializer.Serialize(
                response, OllamaRouterClientJsonContext.Default.RouterWalletListResponse));
            return 0;
        }

        var writer = context.Output;
        writer.WriteLine($"Wallets: {response.Wallets.Count}");
        writer.WriteLine();
        writer.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "  {0,-24} {1,-10} {2,-34} {3,-12} {4,-12} {5,-10}",
            "Agent", "Status", "Policy", "CloudSpend", "Remaining", "Adjustment"));

        foreach (var wallet in response.Wallets)
        {
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  {0,-24} {1,-10} {2,-34} {3,-12} {4,-12} {5,-10}",
                Truncate(wallet.AgentId, 24),
                wallet.Status,
                DescribePolicy(wallet.Policy),
                FormatUsd(wallet.CloudSpendUsd),
                FormatRemaining(wallet),
                FormatUsd(wallet.CreditAdjustmentUsd)));
        }

        return 0;
    }

    // ------------------------------------------------------------------
    //  show
    // ------------------------------------------------------------------

    private async Task<int> ShowAsync(CliContext context, List<string> args, CancellationToken ct)
    {
        if (!TryTakeAgentIdStrict(context, args, out var agentId, out var json))
        {
            return 2;
        }

        var gate = await DaemonGate.EnsureRunningAsync(context, ct);
        if (gate.HasValue)
        {
            return gate.Value;
        }

        RouterWalletItem wallet;
        try
        {
            wallet = await context.Client.GetWalletAsync(agentId!, ct);
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        if (json)
        {
            context.Output.WriteLine(JsonSerializer.Serialize(
                wallet, OllamaRouterClientJsonContext.Default.RouterWalletItem));
            return 0;
        }

        var writer = context.Output;
        var policy = wallet.Policy;
        writer.WriteLine($"Agent:        {wallet.AgentId}");
        writer.WriteLine($"Status:       {wallet.Status}");
        writer.WriteLine($"Policy:       {DescribePolicy(policy)}");
        if (policy is not null)
        {
            writer.WriteLine($"  global cap:        {FormatUsd(policy.GlobalLimitUsd ?? double.NaN)}");
            writer.WriteLine($"  window cap:        {FormatUsd(policy.WindowLimitUsd ?? double.NaN)}" +
                (policy.WindowDays is { } days ? $" / {days.ToString(CultureInfo.InvariantCulture)}d" : ""));
            writer.WriteLine($"  enforcement:       {policy.Enforcement}");
            writer.WriteLine($"  wildcard:          {(policy.IsWildcard ? "yes" : "no")}");
        }

        writer.WriteLine($"Cloud spend:      {FormatUsd(wallet.CloudSpendUsd)}");
        writer.WriteLine($"Window spend:     {FormatUsd(wallet.WindowSpendUsd)}");
        writer.WriteLine($"In-flight:        {FormatUsd(wallet.InFlightUsd)}");
        writer.WriteLine($"Adjustment:       {FormatUsd(wallet.CreditAdjustmentUsd)}");
        writer.WriteLine($"Reset baseline:   {(wallet.GlobalResetDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-")}");
        writer.WriteLine($"Global remaining: {FormatRemainingOrNull(wallet.GlobalRemainingUsd)}");
        writer.WriteLine($"Window remaining: {FormatRemainingOrNull(wallet.WindowRemainingUsd)}");
        writer.WriteLine($"Remaining:        {FormatRemainingOrNull(wallet.RemainingUsd)}");
        return 0;
    }

    // ------------------------------------------------------------------
    //  set (fetch-merge-PUT — maintainer decision 3)
    // ------------------------------------------------------------------

    private async Task<int> SetAsync(CliContext context, List<string> args, CancellationToken ct)
    {
        if (!TryTakeAgentId(context, args, out var agentId, out var json, out var rest))
        {
            return 2;
        }

        double? globalLimit = null;
        double? windowLimit = null;
        int? windowDays = null;
        string? mode = null;
        var clearGlobal = false;
        var clearWindow = false;

        for (var i = 0; i < rest.Count; i++)
        {
            var arg = rest[i];
            switch (arg)
            {
                case "--global":
                    if (i + 1 >= rest.Count ||
                        !TryParseFiniteUsd(rest[++i], out var globalValue))
                    {
                        return UsageError(context, "--global requires a finite USD amount");
                    }

                    if (globalValue < 0)
                    {
                        return UsageError(context, "--global must be >= 0");
                    }

                    globalLimit = globalValue;
                    break;

                case "--window":
                    if (i + 1 >= rest.Count || !TryParseWindow(rest[++i], out var windowUsd, out var days))
                    {
                        return UsageError(context, "--window requires <usd>/<days>d (e.g. 5/7 or 5/7d; days >= 1)");
                    }

                    windowLimit = windowUsd;
                    windowDays = days;
                    break;

                case "--mode":
                    if (i + 1 >= rest.Count || !TryParseMode(rest[++i], out mode))
                    {
                        return UsageError(context, "--mode must be warn | block-cloud | strict-block");
                    }

                    break;

                case "--clear-global":
                    clearGlobal = true;
                    break;

                case "--clear-window":
                    clearWindow = true;
                    break;

                default:
                    Usage(context);
                    return 2;
            }
        }

        // At least one of the five mutators is required (flag-absence means "keep" under merge).
        if (globalLimit is null && windowLimit is null && mode is null && !clearGlobal && !clearWindow)
        {
            return UsageError(context, "at least one of --global / --window / --mode / --clear-global / --clear-window is required");
        }

        var gate = await DaemonGate.EnsureRunningAsync(context, ct);
        if (gate.HasValue)
        {
            return gate.Value;
        }

        // FETCH: the current wallet (404 → empty base policy; other API failures exit 1).
        double? baseGlobal = null;
        double? baseWindow = null;
        int? baseWindowDays = null;
        string baseMode = "warn";
        try
        {
            var current = await context.Client.GetWalletAsync(agentId!, ct);
            if (current.Policy is { } policy)
            {
                baseGlobal = policy.GlobalLimitUsd;
                baseWindow = policy.WindowLimitUsd;
                baseWindowDays = policy.WindowDays;
                baseMode = policy.Enforcement;
            }
        }
        catch (OllamaRouterApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            // Unknown agent — an empty base policy (the PUT upserts).
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        // MERGE: overlay the provided flags onto the fetched base.
        var merged = new SetWalletPolicyRequest
        {
            GlobalLimitUsd = clearGlobal ? null : globalLimit ?? baseGlobal,
            WindowLimitUsd = clearWindow ? null : windowLimit ?? baseWindow,
            WindowDays = clearWindow ? null : windowDays ?? baseWindowDays,
            Enforcement = mode ?? baseMode,
        };

        // PUT: full policy replace.
        RouterWalletMutationResponse response;
        try
        {
            response = await context.Client.SetWalletPolicyAsync(agentId!, merged, ct);
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        return EmitMutation(context, response, $"wallet policy updated for '{agentId}'", json);
    }

    // ------------------------------------------------------------------
    //  add / reset / remove
    // ------------------------------------------------------------------

    private async Task<int> AddAsync(CliContext context, List<string> args, CancellationToken ct)
    {
        if (!TryTakeAgentId(context, args, out var agentId, out var json, out var rest))
        {
            return 2;
        }

        double? amount = null;
        foreach (var arg in rest)
        {
            // A NEGATIVE value is a legal operator debit (the server accepts it) — the
            // leading-dash rejection therefore cannot precede the numeric parse.
            if (amount is null && TryParseFiniteUsd(arg, out var value))
            {
                amount = value;
            }
            else
            {
                Usage(context);
                return 2;
            }
        }

        if (agentId is null || amount is null)
        {
            Usage(context);
            return 2;
        }

        var gate = await DaemonGate.EnsureRunningAsync(context, ct);
        if (gate.HasValue)
        {
            return gate.Value;
        }

        RouterWalletMutationResponse response;
        try
        {
            response = await context.Client.AdjustWalletAsync(
                agentId!, new AdjustWalletRequest { AddUsd = amount }, ct);
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        return EmitMutation(context, response, $"added {FormatUsd(amount.Value)} to '{agentId}'", json);
    }

    private async Task<int> ResetAsync(CliContext context, List<string> args, CancellationToken ct)
    {
        if (!TryTakeAgentIdStrict(context, args, out var agentId, out var json))
        {
            return 2;
        }

        var gate = await DaemonGate.EnsureRunningAsync(context, ct);
        if (gate.HasValue)
        {
            return gate.Value;
        }

        RouterWalletMutationResponse response;
        try
        {
            response = await context.Client.AdjustWalletAsync(
                agentId!, new AdjustWalletRequest { ResetGlobal = true }, ct);
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        return EmitMutation(context, response, $"reset the global baseline for '{agentId}' (the top-up survives)", json);
    }

    private async Task<int> RemoveAsync(CliContext context, List<string> args, CancellationToken ct)
    {
        if (!TryTakeAgentIdStrict(context, args, out var agentId, out var json))
        {
            return 2;
        }

        var gate = await DaemonGate.EnsureRunningAsync(context, ct);
        if (gate.HasValue)
        {
            return gate.Value;
        }

        RouterWalletMutationResponse response;
        try
        {
            response = await context.Client.DeleteWalletPolicyAsync(agentId!, ct);
        }
        catch (OllamaRouterApiException ex)
        {
            return ApiFailure(context, ex);
        }

        return EmitMutation(context, response, $"removed the wallet for '{agentId}'", json);
    }

    // ------------------------------------------------------------------
    //  helpers
    // ------------------------------------------------------------------

    private static int ApiFailure(CliContext context, OllamaRouterApiException ex)
    {
        context.Error.WriteLine($"error: {ex.Error ?? ex.Message}");
        return 1;
    }

    private static int UsageError(CliContext context, string message)
    {
        context.Error.WriteLine($"error: {message}");
        Usage(context);
        return 2;
    }

    private int EmitMutation(CliContext context, RouterWalletMutationResponse response, string humanMessage, bool json)
    {
        if (json)
        {
            context.Output.WriteLine(JsonSerializer.Serialize(
                response, OllamaRouterClientJsonContext.Default.RouterWalletMutationResponse));
            return 0;
        }

        context.Output.WriteLine(response.Success ? humanMessage : response.Message);
        return 0;
    }

    // Consumes the agent id (the first non-flag argument) + the optional --json/-j flag and
    // returns the REMAINING arguments (the sub-verb's own flags/positionals); a
    // blank/whitespace-only or missing agent id is a usage error (exit 2).
    private static bool TryTakeAgentId(
        CliContext context,
        List<string> args,
        out string? agentId,
        out bool json,
        out List<string> rest)
    {
        agentId = null;
        json = false;
        rest = [];
        foreach (var arg in args)
        {
            if (arg is "--json" or "-j")
            {
                json = true;
            }
            else if (agentId is null)
            {
                agentId = arg;
            }
            else
            {
                rest.Add(arg);
            }
        }

        if (agentId is null || string.IsNullOrWhiteSpace(agentId))
        {
            Usage(context);
            return false;
        }

        return true;
    }

    // Strict single-positional sub-verbs (show / reset / remove): only --json/-j may follow
    // the agent id (the agent id itself is never validated for flag characters here — the
    // server 400s blank ids; the CLI rejects them up front).
    private static bool TryTakeAgentIdStrict(CliContext context, List<string> args, out string? agentId, out bool json)
    {
        var ok = TryTakeAgentId(context, args, out agentId, out json, out var rest);
        if (ok && rest.Count > 0)
        {
            Usage(context);
            return false;
        }

        return ok;
    }

    // list: every argument must be --json/-j.
    private static bool TrySplitJson(CliContext context, List<string> args, out bool json)
    {
        json = false;
        foreach (var arg in args)
        {
            if (arg is "--json" or "-j")
            {
                json = true;
            }
            else
            {
                Usage(context);
                return false;
            }
        }

        return true;
    }

    private static bool TryParseFiniteUsd(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);

    // <usd>/<days>d — both parts required; the trailing 'd' is optional/case-insensitive;
    // usd >= 0 (finite); days >= 1.
    internal static bool TryParseWindow(string text, out double usd, out int days)
    {
        usd = 0;
        days = 0;
        var slash = text.IndexOf('/');
        if (slash <= 0 || slash == text.Length - 1)
        {
            return false;
        }

        var usdPart = text[..slash];
        var daysPart = text[(slash + 1)..];
        if (daysPart.EndsWith("d", StringComparison.OrdinalIgnoreCase) && daysPart.Length > 1)
        {
            daysPart = daysPart[..^1];
        }

        return TryParseFiniteUsd(usdPart, out usd) &&
               usd >= 0 &&
               int.TryParse(daysPart, NumberStyles.None, CultureInfo.InvariantCulture, out days) &&
               days >= 1;
    }

    // warn | block-cloud | strict-block (case-insensitive; canonical wire form on output).
    internal static bool TryParseMode(string text, out string? mode)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "warn":
                mode = "warn";
                return true;
            case "block-cloud":
                mode = "block-cloud";
                return true;
            case "strict-block":
                mode = "strict-block";
                return true;
            default:
                mode = null;
                return false;
        }
    }

    // "global $X | window $Y/Zd | mode" (em dash when unlimited — the policy is null).
    private static string DescribePolicy(RouterWalletPolicyDto? policy)
    {
        if (policy is null)
        {
            return "\u2014";
        }

        var global = policy.GlobalLimitUsd is { } g ? "$" + FormatUsd(g) : "\u2014";
        var window = policy.WindowLimitUsd is { } w && policy.WindowDays is { } d
            ? $"$" + FormatUsd(w) + $"/{d.ToString(CultureInfo.InvariantCulture)}d"
            : "\u2014";
        return $"{global} | {window} | {policy.Enforcement}";
    }

    private static string FormatUsd(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FormatRemainingOrNull(double? value) =>
        value is null ? "\u2014 (unlimited)" : "$" + FormatUsd(value.Value);

    // The list column: the governing remaining budget, or the word when unlimited.
    private static string FormatRemaining(RouterWalletItem wallet) =>
        wallet.RemainingUsd is { } remaining ? "$" + FormatUsd(remaining) : "unlimited";

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static void Usage(CliContext context) => context.Error.WriteLine(
        "usage: ollamarouter wallet list [--json]\n" +
        "       ollamarouter wallet show <agentId> [--json]\n" +
        "       ollamarouter wallet set <agentId> [--global <usd>] [--window <usd>/<days>d] [--mode warn|block-cloud|strict-block] [--clear-global] [--clear-window] [--json]\n" +
        "       ollamarouter wallet add <agentId> <usd> [--json]\n" +
        "       ollamarouter wallet reset <agentId> [--json]\n" +
        "       ollamarouter wallet remove <agentId> [--json]");

    private static int Unknown(CliContext context)
    {
        Usage(context);
        return 2;
    }
}
