using Avalonia.Controls;
using Avalonia.Interactivity;
using OllamaRouter.App.Logging;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views.Dialogs;

namespace OllamaRouter.App.Views;

/// <summary>
/// The Agents &amp; Sessions tab view (task #124): the fleet-wide summary, the "Agent Wallets
/// &amp; Spending" card (task #204; moved before the session table for an agent-level
/// overview, whose per-row Manage button launches the <see cref="EditAgentWalletDialog"/> —
/// the <see cref="FleetTargetsView"/> dialog-launcher precedent: the row comes from the clicked
/// button's <c>DataContext</c>, the confirmation closure binds <see cref="Confirm.ShowAsync"/>
/// to the owner window, and the wallet section refreshes after the dialog closes), the
/// per-agent session table (selection drives the detail panel) and the per-target breakdown of
/// the selected session.
/// </summary>
public partial class AgentSessionsView : UserControl
{
    /// <summary>Creates the view (the DataContext is the <see cref="AgentSessionsViewModel" />).</summary>
    public AgentSessionsView()
    {
        InitializeComponent();
    }

    private AgentSessionsViewModel? ViewModel => DataContext as AgentSessionsViewModel;

    private void OnManageWalletClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel ||
            TopLevel.GetTopLevel(this) is not Window owner ||
            sender is not Control { DataContext: AgentWalletRow row })
        {
            return;
        }

        EditAgentWalletDialog? dialog = null;
        var dialogViewModel = viewModel.CreateEditAgentWalletDialogViewModel(
            row,
            (message, title) => Confirm.ShowAsync(dialog ?? owner, message, title));
        dialog = new EditAgentWalletDialog(dialogViewModel);
        SafeRun.Run(
            () => dialog.ShowDialog(owner),
            surfaceError: message =>
            {
                viewModel.LastError = message;
                viewModel.IsErrorVisible = true;
            });
    }
}
