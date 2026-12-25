using System;
using Avalonia.Controls;
using OllamaRouter.App.Logging;
using OllamaRouter.App.ViewModels.Wizard;

namespace OllamaRouter.App.Views.Wizard;

/// <summary>
/// The 4-step Setup Wizard window (task #103, spec §3.6). The DataContext is the
/// <see cref="SetupWizardViewModel"/> (set by the composition root).
/// <para>
/// The exit-code contract (D2): for standalone windows (<see cref="ShutdownOnAbandon"/> =
/// <c>true</c>), closing the window WITHOUT Finish cancels the close, signals the view model
/// to abandon (exit code <c>1</c> via <c>TryShutdown</c>), and <c>TryShutdown</c> re-fires
/// <see cref="WindowClosing"/> — the one-shot <see cref="_abandonInFlight"/> guard allows that
/// second pass so the window actually closes (and the process exits <c>1</c> rather than
/// looping forever). For secondary windows opened from Settings (<see cref="ShutdownOnAbandon"/>
/// = <c>false</c>), the close proceeds directly without cancelling or re-entering
/// <see cref="OnClosing"/>, while still calling <see cref="SetupWizardViewModel.Abandon"/>.
/// Finish (exit <c>0</c>) takes the normal, uncancelled close path.
/// </para>
/// </summary>
public partial class SetupWizardWindow : Window
{
    private bool _abandonInFlight;

    /// <summary>
    /// Whether closing without finishing cancels the close and asks the host to shut down
    /// (true for standalone <c>--wizard</c> / first-run windows, false for secondary windows
    /// opened from Settings).
    /// </summary>
    internal bool ShutdownOnAbandon { get; set; } = true;

    /// <summary>
    /// True once a secondary window has entered <see cref="OnClosing"/> for an abandon close,
    /// so its exit callback avoids a re-entrant <see cref="Window.Close"/> call.
    /// </summary>
    internal bool IsClosing { get; private set; }

    public SetupWizardWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is SetupWizardViewModel viewModel
            && !viewModel.Finished
            && !_abandonInFlight)
        {
            _abandonInFlight = true;
            if (ShutdownOnAbandon)
            {
                // Abandoned: cancel this close, signal exit 1, and let the re-fired close proceed.
                e.Cancel = true;
                viewModel.Abandon();
                return;
            }

            // Secondary window: allow this close to proceed directly (no re-entrant Close()).
            IsClosing = true;
            viewModel.Abandon();
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is SetupWizardViewModel viewModel)
        {
            // Task #159: log-only (no window-level message surface); base.OnClosed(e) stays
            // AFTER the awaited disposal (today's exact ordering).
            SafeRun.Run(async () =>
            {
                await viewModel.DisposeAsync();
                base.OnClosed(e);
            });
        }
        else
        {
            base.OnClosed(e);
        }
    }
}
