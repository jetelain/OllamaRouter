using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OllamaRouter.App.Converters;
using OllamaRouter.App.Logging;
using OllamaRouter.Client;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Endpoints.RouterApi.Recommendations;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Recommendations;
using Serilog;

namespace OllamaRouter.App.ViewModels.Wizard;

/// <summary>
/// One node row of a role's recommendation of Step 5 (task #103): the per-target context
/// ceiling, the measured throughput and the VRAM. Task #181: the row is OBSERVABLE — the
/// Generate &amp; Apply / Apply run creates the context-sized alias (<see cref="Alias"/>)
/// for the role model on this target and mirrors the Install Model Wizard's live row state
/// (checking / downloading / already present / creating alias / created / failed).
/// <see cref="Model"/> is the role's winning NATIVE model (the engine shares one node list
/// across all roles that won it) and keys the (model, target) row matching of the alias run.
/// </summary>
public sealed partial class RecommendationNodeRow : ObservableObject
{
    public RecommendationNodeRow(
        string model,
        string target,
        int contextCeiling,
        double tokensPerSecond,
        int? vramMib,
        string? alias,
        bool useMmap = false)
    {
        Model = model;
        Target = target;
        ContextCeiling = contextCeiling;
        TokensPerSecond = tokensPerSecond;
        VramMib = vramMib;
        Alias = alias;
        UseMmap = useMmap;
    }

    /// <summary>The role's winning NATIVE model (never an alias). The constructor (the only
    /// way to build a row) guarantees assignment — a <c>required</c> member would be unusable
    /// here because required members must be set in an object initializer, which cannot seed
    /// the observable <see cref="Alias"/> (private set).</summary>
    public string Model { get; init; }

    public string Target { get; init; }

    public int ContextCeiling { get; init; }

    public double TokensPerSecond { get; init; }

    public int? VramMib { get; init; }

    /// <summary>
    /// Task #185 (SSD engram offloading): whether this node supplies the role with
    /// mmap-offloaded weights (<see cref="NodeRoleProfile.UseMmap"/> — the ceiling benchmark
    /// row's <c>use_mmap</c> latch). Rendered as the <c>" [SSD mmap]"</c> suffix on
    /// <see cref="NodeLine"/>.
    /// </summary>
    public bool UseMmap { get; init; }

    /// <summary>The context-sized alias: seeded with the engine/wire-computed name at
    /// rebuild, replaced by the ACTUAL created alias reported by the pull result on success.</summary>
    [ObservableProperty]
    private string? _alias;

    /// <summary>The live one-line state (the Install Model Wizard row convention).</summary>
    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>The progress bar value 0–100 (or &lt; 0 = indeterminate: the alias stage,
    /// or a pull line with no daemon byte totals).</summary>
    [ObservableProperty]
    private double _progressValue = -1;

    /// <summary>Whether the slim progress bar is visible at all.</summary>
    [ObservableProperty]
    private bool _hasProgress;

    /// <summary>Whether the row is in a FAILED state (the status renders danger-colored).</summary>
    [ObservableProperty]
    private bool _isErrorState;

    /// <summary>The node summary line (target, alias, ceiling, throughput; " [SSD mmap]"
    /// suffix when <see cref="UseMmap"/> — task #185).</summary>
    public string NodeLine => $"{Target}: {Alias ?? "\u2014"} {ContextCeiling} ctx @ {TokensPerSecond:0.0} t/s{(UseMmap ? " [SSD mmap]" : string.Empty)}";

    /// <summary>Whether a status line is present (the right-hand status TextBlock gate).</summary>
    public bool HasStatus => StatusText.Length > 0;

    /// <summary>The danger-color status gate (failed rows only).</summary>
    public bool ShowErrorStatus => HasStatus && IsErrorState;

    /// <summary>The normal-color status gate (non-failed rows with a status).</summary>
    public bool ShowNormalStatus => HasStatus && !IsErrorState;

    /// <summary>Indeterminate bar (visible but no byte percent yet).</summary>
    public bool ProgressIndeterminate => HasProgress && ProgressValue < 0;

    partial void OnAliasChanged(string? value) => OnPropertyChanged(nameof(NodeLine));

    partial void OnStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(ShowErrorStatus));
        OnPropertyChanged(nameof(ShowNormalStatus));
    }

    partial void OnIsErrorStateChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowErrorStatus));
        OnPropertyChanged(nameof(ShowNormalStatus));
    }

    partial void OnHasProgressChanged(bool value) => OnPropertyChanged(nameof(ProgressIndeterminate));

    partial void OnProgressValueChanged(double value) => OnPropertyChanged(nameof(ProgressIndeterminate));

    /// <summary>Starts the (model, target) alias run for this row (indeterminate bar).</summary>
    public void SetRunning(string model, string? alias)
    {
        if (alias is not null)
        {
            Alias = alias;
        }

        StatusText = $"Checking {model}…";
        HasProgress = true;
        ProgressValue = -1;
        IsErrorState = false;
    }

    /// <summary>
    /// Maps one <see cref="OllamaRouterModelPullProgress"/> event onto the row (the Install
    /// Model Wizard <c>InstallRunRowVm.ApplyProgress</c> convention).
    /// </summary>
    public void ApplyProgress(OllamaRouterModelPullProgress progress)
    {
        if (progress.Stage == "alias")
        {
            StatusText = progress.Status == "created"
                ? $"alias {progress.Alias} created (ctx {progress.Context})"
                : $"creating alias {progress.Alias} (ctx {progress.Context})…";
            HasProgress = true;
            ProgressValue = -1;
            return;
        }

        if (progress.Status == "present")
        {
            // Presence short-circuit: the daemon pull is skipped entirely (fast re-runs).
            StatusText = "already present";
            HasProgress = false;
            return;
        }

        var totalBytes = progress.TotalBytes;
        var completedBytes = progress.CompletedBytes;
        if (totalBytes is { } total and > 0 && completedBytes is { } completed)
        {
            StatusText = $"Downloading {Model}: {progress.Status} — {BenchmarkProgressText.FormatBytes(completed)} / {BenchmarkProgressText.FormatBytes(total)} ({Math.Min(100, (long)Math.Floor(completed * 100.0 / total))}%)";
            HasProgress = true;
            ProgressValue = Math.Min(100.0, completed * 100.0 / total);
        }
        else
        {
            StatusText = $"Downloading {Model}: {progress.Status}";
            HasProgress = true;
            ProgressValue = -1;
        }
    }

    /// <summary>Terminal success: the ACTUAL created alias (result.Alias ?? wire alias).
    /// <paramref name="context"/> is the alias context the pull carried (num_ctx).</summary>
    public void SetSucceeded(string? alias, int context)
    {
        if (alias is not null)
        {
            Alias = alias;
        }

        StatusText = alias is null ? "alias created" : $"alias {alias} created (ctx {context})";
        HasProgress = false;
        ProgressValue = -1;
        IsErrorState = false;
    }

    /// <summary>Terminal failure: the error text renders danger-colored.</summary>
    public void SetFailed(string error)
    {
        StatusText = error;
        HasProgress = false;
        IsErrorState = true;
    }

    /// <summary>Terminal cancellation (symmetry with the Install Model Wizard rows; the
    /// wizard-wide nav lock makes this unreachable from Step 5 — kept for row parity).</summary>
    public void SetCancelled()
    {
        StatusText = "cancelled";
        HasProgress = false;
        IsErrorState = false;
    }
}

/// <summary>
/// One role's recommendation row of Step 5 (task #103). <see cref="Benchmarked"/> is
/// <c>false</c> when the role is ABSENT from the matrix (no viable candidate benchmarked yet) —
/// the UI then shows the "run Step 4 benchmark" hint. Task #181: <see cref="Alias"/> carries
/// the context-sized alias the run creates for the winning model on the role's most capable
/// node (set once at rebuild — the row itself is not observable).
/// </summary>
public sealed class RecommendationRoleRow
{
    public required string Role { get; init; }
    public string? Model { get; init; }
    public int? RecommendedContextWindow { get; init; }
    public string? Description { get; init; }
    public bool Benchmarked { get; init; }
    public IReadOnlyList<RecommendationNodeRow> Nodes { get; init; } = [];
    public string? Alias { get; init; }

    /// <summary>Whether the alias column is visible (benchmarked roles only).</summary>
    public bool HasAlias => Alias is not null;

    public string ContextText => RecommendedContextWindow is { } c ? $"{c} ctx" : "\u2014";
    public string NodesText => Nodes.Count == 0
        ? string.Empty
        : string.Join(", ", Nodes.Select(n => $"{n.Target}: {n.ContextCeiling} ctx @ {n.TokensPerSecond:0.0} t/s"));
}

/// <summary>
/// One native-model row of the Step 5 models index (task #103): architecture, native context,
/// quantization and the node count.
/// </summary>
public sealed class RecommendationModelRow
{
    public required string Model { get; init; }
    public required string Architecture { get; init; }
    public int NativeContext { get; init; }
    public string Quantization { get; init; } = string.Empty;
    public int NodeCount { get; init; }

    public string NodesText => $"{NodeCount} node(s)";
}

/// <summary>
/// Step 5 — Role Recommendations (task #103, spec §3.5; renumbered by task #151): the live matrix read, the generate
/// (<c>POST .../generate</c>, 409 ⇒ "benchmark first" hint) and the idempotent apply
/// (<c>POST .../apply</c>) — all through the shared client SDK.
/// Task #163 (audit fix): every UI-bound collection rebuild additionally runs on the UI
/// thread via <c>RunOnUiAsync</c> (the FleetTargetsViewModel pattern). No <c>_refreshGate</c>
/// is added here: there is no poller, and each rebuild is ONE atomic UI-marshaled action.
/// </summary>
public sealed partial class WizardRecommendationsStepViewModel : ObservableObject, IWizardStep
{
    /// <summary>The stable 5-alias key order (task #66 vocabulary).</summary>
    private static readonly string[] RoleOrder =
        ["basic", "agentic_chat", "software_architect", "senior_developer", "junior_developer"];

    private const string MissingBenchmarksFriendlyMessage =
        "No benchmark results available — run the Step 4 micro-benchmark first";
    private const string NotBenchmarkedRoleText = "Not benchmarked yet — run the Step 4 micro-benchmark.";
    private const string UnmetRequirementsRoleText = "No benchmarked model met speed/context requirements (≥ 20 t/s @ 128k).";

    private readonly Func<IOllamaRouterApiClient> _clientAccessor;
    private readonly Action? _goToBenchmark;
    // Task #159: the resolved logger (the seam defaults to the static Serilog.Log.Logger).
    private readonly Serilog.ILogger _logger;
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _canGoToBenchmark;
    private bool _hasTerminalBenchmarkResults;
    private int _disposed;

    public WizardRecommendationsStepViewModel(
        Func<IOllamaRouterApiClient> clientAccessor,
        Action? goToBenchmark = null,
        Serilog.ILogger? logger = null)
    {
        _clientAccessor = clientAccessor ?? throw new ArgumentNullException(nameof(clientAccessor));
        _goToBenchmark = goToBenchmark;
        _logger = logger ?? Serilog.Log.Logger;
    }

    /// <summary>The five role rows in the stable alias order (absent roles show the hint).</summary>
    public ObservableCollection<RecommendationRoleRow> RoleRows { get; } = [];

    /// <summary>The native-model index rows.</summary>
    public ObservableCollection<RecommendationModelRow> ModelRows { get; } = [];

    /// <summary>The per-target max ceilings reported by the last apply (empty until applied).</summary>
    public ObservableCollection<RouterRecommendationsAppliedTarget> AppliedTargets { get; } = [];

    [ObservableProperty]
    private DateTimeOffset? _generatedAt;

    [ObservableProperty]
    private int _rolesAssigned;

    [ObservableProperty]
    private int _nodesConfigured;

    [ObservableProperty]
    private int _totalContextCeilings;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _messageIsError;

    [ObservableProperty]
    private BannerSeverity _messageSeverity = BannerSeverity.Info;

    [ObservableProperty]
    private bool _isBusy;

    private void SetBanner(BannerSeverity severity, string? message)
    {
        MessageSeverity = severity;
        Message = message;
    }

    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);

    public bool HasModels => ModelRows.Count > 0;

    public bool HasAppliedTargets => AppliedTargets.Count > 0;

    /// <summary>Whether Generate &amp; Apply should be Primary (when not yet applied and not busy).</summary>
    public bool IsGenerateAndApplyPrimary => !HasAppliedTargets && !IsBusy;

    /// <summary>Whether the Go to benchmark recovery button is visible (when 409 indicates missing benchmarks).</summary>
    public bool ShowGoToBenchmark => _canGoToBenchmark;

    partial void OnMessageChanged(string? value) => OnPropertyChanged(nameof(HasMessage));

    partial void OnMessageIsErrorChanged(bool value)
    {
        if (value)
        {
            MessageSeverity = BannerSeverity.Error;
        }
        else if (MessageSeverity == BannerSeverity.Error)
        {
            MessageSeverity = BannerSeverity.Info;
        }
    }

    partial void OnMessageSeverityChanged(BannerSeverity value)
    {
        MessageIsError = value == BannerSeverity.Error;
    }

    /// <summary>One-line generated-counts summary (raises <see cref="PropertyChanged"/> below).</summary>
    public string SummaryText => RolesAssigned > 0
        ? $"{RolesAssigned} role(s), {NodesConfigured} node(s), {TotalContextCeilings} context ceiling(s)"
        : string.Empty;

    /// <summary>Human timestamp of the last generation (raises <see cref="PropertyChanged"/> below).</summary>
    public string GeneratedAtText => GeneratedAt is { } t
        ? $"Generated {t:yyyy-MM-dd HH:mm:ss} UTC"
        : "Not generated yet";

    partial void OnRolesAssignedChanged(int value) => OnPropertyChanged(nameof(SummaryText));

    partial void OnNodesConfiguredChanged(int value) => OnPropertyChanged(nameof(SummaryText));

    partial void OnTotalContextCeilingsChanged(int value) => OnPropertyChanged(nameof(SummaryText));

    partial void OnGeneratedAtChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(GeneratedAtText));

    /// <summary>
    /// Reads the live matrix (read-only; keyless in default mode) and renders it. The router
    /// may be DOWN (the canonical first-run state before Step 1 has started it): failures
    /// surface as a <see cref="Message"/> instead of throwing, because this refresh is awaited
    /// by the root navigation command (<c>OnStepEnteredAsync</c>) — an escaping exception would
    /// fault the async-void command bridge and crash the app.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            var matrix = await _clientAccessor().GetRecommendationsAsync(ct).ConfigureAwait(false);
            // Task #163: the rebuild runs on the UI thread (the FleetTargetsViewModel pattern).
            await RunOnUiAsync(() => LoadMatrix(matrix));
            if (MessageIsError)
            {
                SetBanner(BannerSeverity.Info, null);
            }
        }
        catch (OllamaRouterApiException ex)
        {
            SetBanner(BannerSeverity.Error, $"Router error {(int)ex.Status}: {ex.Error ?? "(no error body)"}");
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.IO.IOException ex)
        {
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
    }

    /// <summary>Generates recommendations from benchmark results and immediately applies
    /// them as per-node context ceilings in one click.</summary>
    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task GenerateAndApply()
    {
        if (!TryGetDisposeToken(out var disposeToken))
        {
            return;
        }

        IsBusy = true;
        var generatedOk = false;
        try
        {
            var generated = await _clientAccessor().GenerateRecommendationsAsync().ConfigureAwait(false);
            generatedOk = true;
            _canGoToBenchmark = false;
            AppUiThread.InvokeOrPost(() =>
            {
                GoToBenchmarkCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(ShowGoToBenchmark));
            });
            await RunOnUiAsync(() => LoadMatrix(generated.Recommendations, generated.Targets.Count));
            _logger.Information(
                "Wizard step 5: recommendations generated ({Roles} role(s), {Nodes} node(s))",
                RolesAssigned, NodesConfigured);

            var applied = await _clientAccessor().ApplyRecommendationsAsync().ConfigureAwait(false);
            GeneratedAt = applied.GeneratedAt;
            var appliedList = applied.Targets;
            await RunOnUiAsync(() =>
            {
                AppliedTargets.Clear();
                if (appliedList is not null)
                {
                    foreach (var target in appliedList)
                    {
                        AppliedTargets.Add(target);
                    }
                }
                OnPropertyChanged(nameof(HasAppliedTargets));
                OnPropertyChanged(nameof(IsGenerateAndApplyPrimary));
            });

            var ceilingSummary = appliedList is null || appliedList.Count == 0
                ? "no per-target ceilings"
                : string.Join(", ", appliedList.Select(t => $"{t.Target} → {t.MaxContextCeiling}"));

            // Task #181: create the context-sized aliases on every (model, target) of the
            // freshly generated matrix (no extra round-trip); one failing pair does NOT stop
            // the rest, and the wizard-wide IsAnyStepBusy nav lock gates the run.
            var (aliasesCreated, aliasesFailed, aliasFailures) =
                await CreateAliasesForMatrixAsync(generated.Recommendations, disposeToken).ConfigureAwait(false);
            if (aliasesFailed > 0)
            {
                SetBanner(BannerSeverity.Error,
                    $"Generated {RolesAssigned} role assignment(s) and applied ceilings ({ceilingSummary}), " +
                    $"but alias creation failed on {aliasesFailed} target(s): {aliasFailures[0]}.");
                _logger.Warning(
                    "Wizard step 5: alias creation failed on {Failed} target(s) (first: {FirstFailure})",
                    aliasesFailed, aliasFailures[0]);
            }
            else
            {
                var aliasSuffix = aliasesCreated > 0 ? $"; created {aliasesCreated} context alias(es)" : string.Empty;
                SetBanner(BannerSeverity.Success,
                    $"Generated {RolesAssigned} role assignment(s) and applied ceilings ({ceilingSummary}).{aliasSuffix}");
                _logger.Information("Wizard step 5: recommendations applied ({Summary})", Message);
            }
        }
        catch (OllamaRouterApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            if (!generatedOk)
            {
                await HandleGenerateConflictAsync(ex).ConfigureAwait(false);
            }
            else
            {
                _logger.Warning("Wizard step 5: recommendations apply failed (409 — nothing to apply)");
                SetBanner(BannerSeverity.Error, "Recommendations were generated, but could not be applied — generate or benchmark again.");
            }
        }
        catch (OllamaRouterApiException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate/apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Router error {(int)ex.Status}: {ex.Error ?? "(no error body)"}");
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate/apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate/apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.IO.IOException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate/apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Recomputes + persists + activates the matrix from the benchmark results.</summary>
    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task Generate()
    {
        IsBusy = true;
        try
        {
            var response = await _clientAccessor().GenerateRecommendationsAsync().ConfigureAwait(false);
            _canGoToBenchmark = false;
            AppUiThread.InvokeOrPost(() =>
            {
                GoToBenchmarkCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(ShowGoToBenchmark));
            });
            // Task #163: the rebuild runs on the UI thread (the FleetTargetsViewModel pattern).
            await RunOnUiAsync(() => LoadMatrix(response.Recommendations, response.Targets.Count));
            _logger.Information(
                "Wizard step 5: recommendations generated ({Roles} role(s), {Nodes} node(s))",
                RolesAssigned, NodesConfigured);
            SetBanner(BannerSeverity.Success,
                $"Generated {RolesAssigned} role assignment(s) across {NodesConfigured} node(s) " +
                $"({TotalContextCeilings} context ceiling(s)).");
        }
        catch (OllamaRouterApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            await HandleGenerateConflictAsync(ex).ConfigureAwait(false);
        }
        catch (OllamaRouterApiException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Router error {(int)ex.Status}: {ex.Error ?? "(no error body)"}");
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.IO.IOException ex)
        {
            _logger.Warning("Wizard step 5: recommendations generate failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Idempotently re-applies the current matrix, reporting the enforced ceilings.</summary>
    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task Apply()
    {
        if (!TryGetDisposeToken(out var disposeToken))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var response = await _clientAccessor().ApplyRecommendationsAsync().ConfigureAwait(false);
            GeneratedAt = response.GeneratedAt;
            var applied = response.Targets;
            // Task #163: marshal the Clear()/Add rebuild to the UI thread (the FleetTargetsViewModel pattern).
            await RunOnUiAsync(() =>
            {
                AppliedTargets.Clear();
                if (applied is not null)
                {
                    foreach (var target in applied)
                    {
                        AppliedTargets.Add(target);
                    }
                }
                OnPropertyChanged(nameof(HasAppliedTargets));
                OnPropertyChanged(nameof(IsGenerateAndApplyPrimary));
            });

            var baseMessage = response.Targets is null || response.Targets.Count == 0
                ? "Applied (no per-target ceilings)."
                : "Applied: " + string.Join(", ", response.Targets.Select(t => $"{t.Target} → {t.MaxContextCeiling}"));

            // Task #181: the apply response only carries per-target MAX ceilings (no per-node
            // contexts), so the just-activated live matrix is re-fetched (keyless GET — the
            // store reloads recommended.json at startup, so it reflects what apply activated)
            // and the context-sized aliases are created on every (model, target). FAIL-SOFT:
            // a GET failure logs a warning and SKIPS the loop (apply itself succeeded; clicking
            // Apply again retries — same as the 409 paths, which never reach this code).
            FleetRecommendations? liveMatrix = null;
            try
            {
                liveMatrix = await _clientAccessor().GetRecommendationsAsync().ConfigureAwait(false);
            }
            catch (OllamaRouterApiException ex)
            {
                _logger.Warning("Wizard step 5: post-apply matrix fetch failed — alias creation skipped: {Message}", ex.Message);
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                _logger.Warning("Wizard step 5: post-apply matrix fetch failed — alias creation skipped: {Message}", ex.Message);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                _logger.Warning("Wizard step 5: post-apply matrix fetch failed — alias creation skipped: {Message}", ex.Message);
            }
            catch (System.IO.IOException ex)
            {
                _logger.Warning("Wizard step 5: post-apply matrix fetch failed — alias creation skipped: {Message}", ex.Message);
            }

            if (liveMatrix is null)
            {
                SetBanner(BannerSeverity.Success, baseMessage);
                _logger.Information("Wizard step 5: recommendations applied ({Summary})", Message);
            }
            else
            {
                await RunOnUiAsync(() => LoadMatrix(liveMatrix));
                var (aliasesCreated, aliasesFailed, aliasFailures) =
                    await CreateAliasesForMatrixAsync(liveMatrix, disposeToken).ConfigureAwait(false);
                if (aliasesFailed > 0)
                {
                    var lead = response.Targets is null || response.Targets.Count == 0
                        ? "Applied (no per-target ceilings)"
                        : "Applied: " + string.Join(", ", response.Targets.Select(t => $"{t.Target} → {t.MaxContextCeiling}"));
                    SetBanner(BannerSeverity.Error,
                        $"{lead}, but alias creation failed on {aliasesFailed} target(s): {aliasFailures[0]}.");
                    _logger.Warning(
                        "Wizard step 5: alias creation failed on {Failed} target(s) (first: {FirstFailure})",
                        aliasesFailed, aliasFailures[0]);
                }
                else
                {
                    var aliasSuffix = aliasesCreated > 0 ? $"; created {aliasesCreated} context alias(es)" : string.Empty;
                    SetBanner(BannerSeverity.Success, baseMessage + aliasSuffix);
                    _logger.Information("Wizard step 5: recommendations applied ({Summary})", Message);
                }
            }
        }
        catch (OllamaRouterApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            _logger.Warning("Wizard step 5: recommendations apply failed (409 — nothing to apply)");
            SetBanner(BannerSeverity.Error, "No recommendations to apply — generate them first.");
        }
        catch (OllamaRouterApiException ex)
        {
            _logger.Warning("Wizard step 5: recommendations apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Router error {(int)ex.Status}: {ex.Error ?? "(no error body)"}");
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            _logger.Warning("Wizard step 5: recommendations apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _logger.Warning("Wizard step 5: recommendations apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        catch (System.IO.IOException ex)
        {
            _logger.Warning("Wizard step 5: recommendations apply failed: {Message}", ex.Message);
            SetBanner(BannerSeverity.Error, $"Connection failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Jumps back to Step 4 (the micro-benchmark; renumbered by task #151) after a generate/apply
    /// 409 — bound to <c>SetupWizardViewModel.SelectedStep = 3</c> by the composition root.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGoToBenchmark))]
    private void GoToBenchmark() => _goToBenchmark?.Invoke();

    private bool CanAct() => !IsBusy;

    private bool CanGoToBenchmark() => _canGoToBenchmark && !IsBusy;

    private async Task HandleGenerateConflictAsync(OllamaRouterApiException ex)
    {
        var serverError = ex.Error;
        var hasServerError = !string.IsNullOrWhiteSpace(serverError);
        var isNonEligibleDiagnostic = hasServerError
            && (serverError!.StartsWith("Benchmarked ", StringComparison.OrdinalIgnoreCase)
                || serverError.StartsWith("Benchmark completed ", StringComparison.OrdinalIgnoreCase));

        if (isNonEligibleDiagnostic)
        {
            _hasTerminalBenchmarkResults = true;
            _logger.Information("Wizard step 5: recommendations generate — no eligible models (409): {Error}", serverError);
            SetBanner(BannerSeverity.Error, serverError!);
        }
        else
        {
            _logger.Information("Wizard step 5: recommendations generate — none available (409 — benchmark first)");
            SetBanner(BannerSeverity.Error, MissingBenchmarksFriendlyMessage);
        }

        if (RoleRows.Any(r => !r.Benchmarked))
        {
            await RunOnUiAsync(RefreshUnassignedRoleDescriptions);
        }

        _canGoToBenchmark = true;
        AppUiThread.InvokeOrPost(() =>
        {
            GoToBenchmarkCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(ShowGoToBenchmark));
        });
    }

    private void RefreshUnassignedRoleDescriptions()
    {
        var text = _hasTerminalBenchmarkResults ? UnmetRequirementsRoleText : NotBenchmarkedRoleText;
        for (var i = 0; i < RoleRows.Count; i++)
        {
            var row = RoleRows[i];
            if (!row.Benchmarked && !string.Equals(row.Description, text, StringComparison.Ordinal))
            {
                RoleRows[i] = new RecommendationRoleRow
                {
                    Role = row.Role,
                    Model = null,
                    RecommendedContextWindow = null,
                    Description = text,
                    Benchmarked = false,
                    Nodes = [],
                };
            }
        }
    }

    private void LoadMatrix(FleetRecommendations matrix, int? nodesConfiguredOverride = null)
    {
        GeneratedAt = matrix.GeneratedAt;
        RolesAssigned = matrix.Roles.Count;
        NodesConfigured = nodesConfiguredOverride ?? matrix.Roles.Values
            .SelectMany(r => r.Nodes)
            .Select(n => n.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        TotalContextCeilings = matrix.Roles.Values.Sum(r => r.Nodes.Count);

        RoleRows.Clear();
        foreach (var role in RoleOrder)
        {
            if (matrix.Roles.TryGetValue(role, out var rec))
            {
                RoleRows.Add(new RecommendationRoleRow
                {
                    Role = role,
                    Model = rec.Model,
                    RecommendedContextWindow = rec.RecommendedContextWindow,
                    Description = rec.Description,
                    Benchmarked = true,
                    Alias = rec.Alias,
                    Nodes = rec.Nodes.Select(n => new RecommendationNodeRow(
                            rec.Model, n.Target, n.ContextCeiling, n.TokensPerSecond, n.VramMB, n.Alias,
                            useMmap: n.UseMmap))
                        .ToList(),
                });
            }
            else
            {
                RoleRows.Add(new RecommendationRoleRow
                {
                    Role = role,
                    Model = null,
                    RecommendedContextWindow = null,
                    Description = _hasTerminalBenchmarkResults ? UnmetRequirementsRoleText : NotBenchmarkedRoleText,
                    Benchmarked = false,
                    Nodes = [],
                });
            }
        }

        ModelRows.Clear();
        foreach (var (model, profile) in matrix.Models.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            ModelRows.Add(new RecommendationModelRow
            {
                Model = profile.Model,
                Architecture = profile.Architecture,
                NativeContext = profile.NativeContext,
                Quantization = profile.Quantization,
                NodeCount = profile.Nodes.Count,
            });
        }
        OnPropertyChanged(nameof(HasModels));
    }

    /// <summary>
    /// Task #181 — the SEQUENTIAL context-alias run over the matrix: for every (model,
    /// target) pair of every <see cref="ModelNodeProfile"/> (matrix insertion order, fleet
    /// order per model) the run calls
    /// <c>PullModelAsync(model, target, context)</c> with <c>context = BaselineContext ??
    /// ContextCeiling</c> — the shared <c>ModelPullService</c> skips the daemon pull when the
    /// native model is ALREADY present (the Step 4 models were pulled there) and idempotently
    /// creates (or adopts) the <c>{name}:{tag}-{ctx}k</c> alias with
    /// <c>parameters.num_ctx = context</c>. Task #185 (SSD engram offloading): pairs whose
    /// <see cref="NodeRoleProfile.UseMmap"/> is set additionally pin
    /// <c>useMmap: true</c> on the pull (the alias Modelfile gets
    /// <c>parameters.use_mmap = true</c>); non-mmap pairs send <c>null</c> (the wire field
    /// stays omitted — byte-identical legacy shape). One failing pair does NOT stop the rest
    /// (the Install Model Wizard contract); the wizard-wide <c>IsAnyStepBusy</c> nav lock
    /// gates the run (no cancel button — consistent with the other Step 5 commands). Returns
    /// the (created, failed) counts and the per-target failure lines
    /// (<c>"{target}: {error}"</c>, run order).
    /// </summary>
    private async Task<(int Created, int Failed, List<string> Failures)> CreateAliasesForMatrixAsync(
        FleetRecommendations matrix, CancellationToken ct)
    {
        // Plan: the engine guarantees unique (model, node) pairs within a model's list, so
        // no de-duplication is needed. The (model, target, context) triple is exactly what
        // the server-side POST /api/router/models/pull handler names the created alias from
        // (ModelPullNaming), so the wire-reported name equals the created name. The per-node
        // UseMmap flag (task #185) rides along: mmap nodes pin use_mmap on the alias.
        var plan = new List<(string Model, string Target, int Context, string? Alias, bool UseMmap)>();
        foreach (var profile in matrix.Models.Values)
        {
            foreach (var node in profile.Nodes)
            {
                plan.Add((profile.Model, node.Target, node.BaselineContext ?? node.ContextCeiling, node.Alias, node.UseMmap));
            }
        }

        _logger.Information(
            "Wizard step 5: creating context aliases for {Count} (model, target) pair(s)", plan.Count);

        var client = _clientAccessor();
        var created = 0;
        var failed = 0;
        var failures = new List<string>();
        foreach (var (model, target, context, alias, useMmap) in plan)
        {
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            {
                break;
            }

            // Every role that won this model renders its OWN row for the same (model, target)
            // (the engine shares one node list) — the run broadcasts the live state to all of
            // them (OrdinalIgnoreCase match, like the server-side target matching).
            var rows = RoleRows.SelectMany(r => r.Nodes)
                .Where(n => string.Equals(n.Model, model, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(n.Target, target, StringComparison.OrdinalIgnoreCase))
                .ToList();

            IProgress<OllamaRouterModelPullProgress> progress = null!;
            await RunOnUiAsync(() =>
            {
                foreach (var row in rows)
                {
                    row.SetRunning(model, alias);
                }

                // Progress<T> captures the AMBIENT SynchronizationContext at construction and
                // posts its Report callbacks onto it — hence the construction INSIDE this
                // UI-marshaled action (the Install Model Wizard pattern): on the UI thread it
                // posts to the dispatcher (thread-safe row updates), in headless tests .NET
                // falls back to the thread pool (the tests install an inline context for
                // deterministic ordering).
                progress = new Progress<OllamaRouterModelPullProgress>(item =>
                {
                    foreach (var row in rows)
                    {
                        row.ApplyProgress(item);
                    }
                });
            });

            try
            {
                // Task #185: mmap nodes pin use_mmap = true on the alias Modelfile; every
                // other pair sends null (the request DTO omits the flag — WhenWritingNull).
                var result = await client.PullModelAsync(
                    model, target, context, progress, ct,
                    useMmap: useMmap ? true : null)
                    .ConfigureAwait(false);
                if (result.Succeeded)
                {
                    created++;
                    await RunOnUiAsync(() =>
                    {
                        foreach (var row in rows)
                        {
                            row.SetSucceeded(result.Alias ?? alias, context);
                        }
                    });
                }
                else
                {
                    var error = result.Error ?? "alias creation failed";
                    failed++;
                    failures.Add($"{target}: {error}");
                    await RunOnUiAsync(() =>
                    {
                        foreach (var row in rows)
                        {
                            row.SetFailed(error);
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await RunOnUiAsync(() =>
                {
                    foreach (var row in rows)
                    {
                        row.SetCancelled();
                    }
                });
                break;
            }
            catch (OllamaRouterApiException ex)
            {
                var error = $"Router error {(int)ex.Status}: {ex.Error ?? "(no error body)"}";
                failed++;
                failures.Add($"{target}: {error}");
                await RunOnUiAsync(() =>
                {
                    foreach (var row in rows)
                    {
                        row.SetFailed(error);
                    }
                });
            }
            catch (Exception ex)
            {
                var error = ex.Message;
                failed++;
                failures.Add($"{target}: {error}");
                await RunOnUiAsync(() =>
                {
                    foreach (var row in rows)
                    {
                        row.SetFailed(error);
                    }
                });
            }
        }

        _logger.Information(
            "Wizard step 5: context-alias run finished ({Created} created, {Failed} failed)", created, failed);
        return (created, failed, failures);
    }

    /// <summary>Step lifecycle: refresh the matrix on entry, then auto-generate &amp; apply
    /// only when reachable, no matrix is loaded yet, and completed benchmark results exist.</summary>
    public async Task OnStepEnteredAsync(CancellationToken ct = default)
    {
        await RefreshAsync(ct).ConfigureAwait(false);
        if (MessageIsError || RolesAssigned > 0 || GeneratedAt is not null)
        {
            return;
        }

        var previousTerminal = _hasTerminalBenchmarkResults;
        var hasCompleted = await HasCompletedBenchmarkResultsAsync(ct).ConfigureAwait(false);
        if (_hasTerminalBenchmarkResults != previousTerminal && RoleRows.Any(r => !r.Benchmarked))
        {
            await RunOnUiAsync(RefreshUnassignedRoleDescriptions);
        }

        if (hasCompleted)
        {
            await GenerateAndApply().ConfigureAwait(false);
        }
    }

    private async Task<bool> HasCompletedBenchmarkResultsAsync(CancellationToken ct)
    {
        try
        {
            var results = await _clientAccessor().GetBenchmarkResultsAsync(ct).ConfigureAwait(false);
            var hasTerminal = results.Targets.Any(t =>
                t.Status is not (BenchmarkRunStatus.Running or BenchmarkRunStatus.NotStarted));
            _hasTerminalBenchmarkResults = hasTerminal;

            return results.Targets.Any(t =>
                t.Status is BenchmarkRunStatus.Succeeded or BenchmarkRunStatus.PartiallySucceeded);
        }
        catch (OllamaRouterApiException)
        {
            return false;
        }
        catch (System.Net.Http.HttpRequestException)
        {
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
        catch (System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>Step lifecycle: nothing to stop (no poller).</summary>
    public Task OnStepLeftAsync() => Task.CompletedTask;

    partial void OnIsBusyChanged(bool value)
    {
        AppUiThread.InvokeOrPost(() =>
        {
            OnPropertyChanged(nameof(IsGenerateAndApplyPrimary));
            GenerateAndApplyCommand.NotifyCanExecuteChanged();
            GenerateCommand.NotifyCanExecuteChanged();
            ApplyCommand.NotifyCanExecuteChanged();
            GoToBenchmarkCommand.NotifyCanExecuteChanged();
        });
    }

    private static async Task RunOnUiAsync(Action action)
    {
        try
        {
            if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action);
            }
        }
        catch
        {
            action();
        }
    }

    private bool TryGetDisposeToken(out CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            token = default;
            return false;
        }

        try
        {
            token = _disposeCts.Token;
            return true;
        }
        catch (ObjectDisposedException)
        {
            token = default;
            return false;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _disposeCts.Cancel();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
