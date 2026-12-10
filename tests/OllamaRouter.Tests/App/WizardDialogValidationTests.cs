using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views.Dialogs;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Task #210 D6 — pre-close validation of the dedicated add dialogs: <c>TryValidateForSave</c>
/// reports the form's validation error through the inline banner and returns <c>false</c>
/// WITHOUT closing (Avalonia cannot re-show a closed window — the pre-#210 launcher
/// re-show flow threw <see cref="InvalidOperationException"/> on an invalid Save); a valid
/// form returns <c>true</c> so the Save handler can close. Both dialogs are
/// <see cref="Avalonia.Controls.Window"/>s, so construction and the assertions run on the
/// headless Avalonia session (the <see cref="PreloadDialogLayoutTests"/> fixture pattern), in
/// the exclusive "Avalonia" xunit collection.
/// </summary>
[Collection("Avalonia")]
public sealed class WizardDialogValidationTests :
    IClassFixture<PreloadDialogLayoutTests.HeadlessSessionFixture>
{
    private readonly PreloadDialogLayoutTests.HeadlessSessionFixture _fixture;

    public WizardDialogValidationTests(PreloadDialogLayoutTests.HeadlessSessionFixture fixture) =>
        _fixture = fixture;

    [Fact]
    public async Task OllamaDialog_TryValidateForSave_Invalid_ReportsErrorAndStaysOpen()
    {
        await _fixture.DispatchAsync(() =>
        {
            var form = new OllamaNodeAddFormViewModel();
            var dialog = new AddOllamaNodeDialog(form);

            // Empty form: invalid — the validator's message reaches the inline banner and the
            // dialog is NOT closed (TryValidateForSave never closes; the Save handler skips it).
            Assert.False(dialog.TryValidateForSave());
            Assert.True(form.HasValidationError);
            Assert.Equal("The target name must not be empty.", form.ValidationErrorMessage);
            Assert.False(dialog.IsVisible); // never shown — the pre-close contract holds

            // Filling the required fields makes the form valid and clears the reported error.
            form.Name = "node-1";
            form.Url = "http://1.2.3.4:11434";
            form.MaxParallel = "2";
            Assert.True(dialog.TryValidateForSave());
            Assert.False(form.HasValidationError);
            Assert.Null(form.ValidationErrorMessage);
        });
    }

    [Fact]
    public async Task ProviderDialog_TryValidateForSave_Invalid_ReportsErrorAndStaysOpen()
    {
        await _fixture.DispatchAsync(() =>
        {
            var form = new ExternalProviderAddFormViewModel();
            var dialog = new AddExternalProviderDialog(form);

            // Blank Name/BaseUrl: invalid — the inline banner carries the validator's message.
            Assert.False(dialog.TryValidateForSave());
            Assert.True(form.HasValidationError);
            Assert.Equal("The target name must not be empty.", form.ValidationErrorMessage);

            form.Name = "OpenRouter";
            form.BaseUrl = "https://openrouter.ai/api/v1";
            Assert.True(dialog.TryValidateForSave());
            Assert.False(form.HasValidationError);
        });
    }
}
