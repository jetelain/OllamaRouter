using Avalonia.Controls;
using Avalonia.Interactivity;
using OllamaRouter.App.ViewModels;

namespace OllamaRouter.App.Views.Dialogs;

/// <summary>
/// The Agent Wallet management dialog (task #204): the full #200 management action set for
/// one agent's Virtual Wallet (policy limits + enforcement, top-up / absolute adjustment,
/// global baseline reset and the clean-slate delete). The dialog STAYS OPEN across actions
/// (decision D7 — the view model's <c>StatusMessage</c> / wallet echo surface every outcome);
/// the Close button dismisses it. The delete CONFIRMATION is delegated to the view model's
/// injected <c>confirmAsync</c> closure (the parent tab wires
/// <see cref="Confirm.ShowAsync"/> bound to the owner window), so the gate itself stays
/// unit-testable headlessly.
/// </summary>
public partial class EditAgentWalletDialog : Window
{
    /// <summary>Creates the dialog (XAML compiler hook; the parameterized constructor is used
    /// by the view code).</summary>
    public EditAgentWalletDialog()
    {
        InitializeComponent();
    }

    /// <summary>Creates the dialog for the given dialog view model.</summary>
    public EditAgentWalletDialog(EditAgentWalletDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Title = $"Agent Wallet — {viewModel.AgentId}";
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
