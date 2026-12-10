namespace OllamaRouter.App.ViewModels;

/// <summary>
/// Marshals UI-affine command/binding notifications (such as <c>NotifyCanExecuteChanged</c>,
/// which Avalonia's <c>Button.CanExecuteChanged</c> handles on the calling thread) onto
/// <see cref="Avalonia.Threading.Dispatcher.UIThread"/> when an Avalonia application is active.
/// In headless/unit tests without an <see cref="Avalonia.Application.Current"/>, runs
/// synchronously so command state remains deterministic.
/// <para>
/// Shared by the Setup Wizard and the main window/tab view models (task #173). INVARIANT:
/// the five tab view models (<c>MonitorViewModel</c>, <c>AgentSessionsViewModel</c>,
/// <c>FleetTargetsViewModel</c>, <c>CartographyViewModel</c>, <c>SettingsViewModel</c>) have
/// NO <c>CanExecute</c>-gated commands (all plain <c>[RelayCommand]</c>) — nothing to guard
/// there today. Any FUTURE <c>CanExecute</c>-gated command in a tab view model MUST notify
/// through <see cref="InvokeOrPost"/> (an unguarded <c>NotifyCanExecuteChanged</c> raised on
/// a pool thread throws Avalonia's cross-thread <c>InvalidOperationException</c> inside the
/// button's <c>CanExecuteChanged</c> handler).
/// </para>
/// </summary>
internal static class AppUiThread
{
    public static void InvokeOrPost(Action action)
    {
        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(action);
        }
    }

    /// <summary>
    /// AWAITABLE counterpart of <see cref="InvokeOrPost"/> for UI-affine state mutations
    /// (tasks #209/#210 — <c>ObservableCollection</c> mutations must run on the UI thread, and
    /// unlike <see cref="InvokeOrPost"/>'s fire-and-forget <c>Post</c> the caller needs the
    /// mutation to have LANDED before the next step continues / before a UI-bound guard is
    /// released). Semantics (the promoted <c>WizardTargetsStepViewModel</c>/
    /// <c>InstallTargetsStepViewModel</c>/<c>WizardCloudStepViewModel</c> private helper):
    /// with no <see cref="Avalonia.Application.Current"/> or when already on the UI thread the
    /// action runs SYNCHRONOUSLY inline (headless tests stay deterministic); otherwise the
    /// action is awaited via <see cref="Avalonia.Threading.Dispatcher.UIThread.InvokeAsync"/>.
    /// A dispatch failure falls back to a last-resort inline run so an update is never
    /// silently dropped.
    /// </summary>
    public static async Task RunOnUiAsync(Action action)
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
            action(); // an inline fallback if the dispatch throws (never drop an update)
        }
    }
}
