using Avalonia.Controls;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views.Dialogs;
using OllamaRouter.Endpoints.RouterApi.Targets;

namespace OllamaRouter.App.Views.Wizard;

/// <summary>
/// The Setup Wizard's shared add-dialog launcher (task #151): opens the SAME dedicated
/// dialogs the main app's Fleet tab uses (task #149 — <see cref="AddOllamaNodeDialog"/> /
/// <see cref="AddExternalProviderDialog"/> with the bare <c>new</c> form construction of
/// <c>FleetTargetsViewModel.CreateOllamaNodeAddForm()</c> /
/// <c>CreateExternalProviderAddForm()</c>) modally over the wizard window, and returns the
/// validated <see cref="AddTargetRequest"/> (null on cancel).
/// <para>
/// Task #210 D6: the validation happens BEFORE the dialog closes — both add dialogs validate
/// their form in their Save handler (<c>TryValidateForSave</c>) and only close on a valid form,
/// so a <c>true</c> result of <c>ShowDialog</c> already implies a valid form. An invalid Save
/// keeps the dialog open with the inline error banner; the launcher NEVER re-shows a closed
/// window (Avalonia throws <see cref="InvalidOperationException"/> for <c>Show()</c> after
/// <c>Close()</c> — the pre-#210 "re-show flow" crashed the handler).
/// </para>
/// </summary>
internal static class WizardDialogLauncher
{
    /// <summary>The "Add Ollama Node" dialog (Ollama-protocol targets).</summary>
    public static async Task<AddTargetRequest?> ShowAddOllamaNodeAsync(Window owner)
    {
        var form = new OllamaNodeAddFormViewModel();
        var dialog = new AddOllamaNodeDialog(form);
        if (await dialog.ShowDialog<bool>(owner) is not true)
        {
            return null; // Cancel.
        }

        var (request, error) = form.BuildAddRequest();
        if (error is not null)
        {
            // Unreachable: the dialog's Save handler validated before closing (task #210 D6).
            // Defensive null — NEVER re-show the closed window (Avalonia would throw).
            return null;
        }

        return request;
    }

    /// <summary>The "Add External Provider" dialog (OpenAI-compatible endpoints).</summary>
    public static async Task<AddTargetRequest?> ShowExternalProviderAddAsync(Window owner)
    {
        var form = new ExternalProviderAddFormViewModel();
        var dialog = new AddExternalProviderDialog(form);
        if (await dialog.ShowDialog<bool>(owner) is not true)
        {
            return null; // Cancel.
        }

        var (request, error) = form.BuildAddRequest();
        if (error is not null)
        {
            // Unreachable: the dialog's Save handler validated before closing (task #210 D6).
            // Defensive null — NEVER re-show the closed window (Avalonia would throw).
            return null;
        }

        return request;
    }
}
