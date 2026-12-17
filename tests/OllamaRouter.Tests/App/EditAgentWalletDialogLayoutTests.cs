using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views.Dialogs;
using OllamaRouter.Endpoints.RouterApi.Wallets;

namespace OllamaRouter.Tests.App;

/// <summary>
/// <see cref="EditAgentWalletDialog"/> layout contract tests (task #204): the dialog exposes
/// the full management action set — the three policy TextBoxes (global limit / window limit /
/// window days), the enforcement ComboBox, the two adjustment TextBoxes, the five action
/// buttons + Close, the always-visible reset-baseline warning and the NightCodeForge danger
/// error banner (no raw colors — the palette comes through the theme resources). Structural
/// assertions only; the Window is constructed on the shared headless Avalonia session
/// (the <c>PreloadDialogLayoutTests.HeadlessSessionFixture</c> precedent) and kept in the
/// "Avalonia" xunit collection.
/// </summary>
[Collection("Avalonia")]
public sealed class EditAgentWalletDialogLayoutTests : IClassFixture<PreloadDialogLayoutTests.HeadlessSessionFixture>
{
    private readonly PreloadDialogLayoutTests.HeadlessSessionFixture _fixture;

    public EditAgentWalletDialogLayoutTests(PreloadDialogLayoutTests.HeadlessSessionFixture fixture) => _fixture = fixture;

    private static EditAgentWalletDialogViewModel CreateViewModel() =>
        new(
            new RouterWalletItem
            {
                AgentId = "agent-a",
                Status = "ok",
                Policy = new RouterWalletPolicyDto { GlobalLimitUsd = 10, WindowLimitUsd = 2.5, WindowDays = 7, Enforcement = "warn" },
                CloudSpendUsd = 1.23,
                RemainingUsd = 8.77,
            },
            null,
            () => new FakeRouterApiClient(),
            (_, _) => Task.FromResult(true));

    [Fact]
    public async Task Dialog_ExposesTheFullManagementActionSet()
    {
        await _fixture.DispatchAsync(() =>
        {
            var dialog = new EditAgentWalletDialog(CreateViewModel());
            HeadlessThemeHelper.Apply(dialog);

            var all = AllControls(dialog).ToList();

            // The five action commands + Close, all bound.
            var buttons = all.OfType<Button>().ToList();
            foreach (var (command, expected) in new (string, string)[]
                     {
                         ("SavePolicyCommand", "Save Policy"),
                         ("TopUpCommand", "Apply Top-Up"),
                         ("SetAdjustmentCommand", "Set Adjustment"),
                         ("ResetGlobalCommand", "Reset Global Baseline"),
                         ("DeleteCommand", "Delete Wallet (Clean Slate)"),
                     })
            {
                var button = buttons.Single(b => b.Content as string == expected);
                Assert.NotNull(BindingPath(button, Button.CommandProperty));
                Assert.Equal(command, BindingPath(button, Button.CommandProperty));
            }

            Assert.Contains(buttons, b => (b.Content as string) == "Close");

            // The destructive delete button carries the Danger class (NightCodeForge token).
            var delete = buttons.Single(b => (b.Content as string) == "Delete Wallet (Clean Slate)");
            Assert.Contains("Danger", delete.Classes);

            // The policy editor: three TextBoxes + the enforcement ComboBox, all bound.
            AssertBindings(all.OfType<TextBox>(), "GlobalLimitText", "WindowLimitText", "WindowDaysText", "AddUsdText", "SetAdjustmentText");
            var combo = Assert.Single(all.OfType<ComboBox>());
            Assert.Equal("SelectedEnforcement", BindingPath(combo, ComboBox.SelectedItemProperty));
            Assert.Equal("EnforcementOptions", BindingPath(combo, ItemsControl.ItemsSourceProperty));
        });
    }

    [Fact]
    public async Task Dialog_InfoSectionAndErrorBanner_BindTheWalletStateAndErrorMessage()
    {
        await _fixture.DispatchAsync(() =>
        {
            var dialog = new EditAgentWalletDialog(CreateViewModel());
            HeadlessThemeHelper.Apply(dialog);

            var all = AllControls(dialog).ToList();

            // The read-only info section renders the wallet domain state.
            foreach (var path in new[] { "CloudSpendText", "WindowSpendText", "InFlightText", "AdjustmentText", "ResetBaselineText", "RemainingText" })
            {
                Assert.Contains(all.OfType<TextBlock>(), tb => BindingPath(tb, TextBlock.TextProperty) == path);
            }

            // The agent identity is in the header.
            Assert.Contains(all.OfType<TextBlock>(), tb => BindingPath(tb, TextBlock.TextProperty) == "AgentId");

            // The NightCodeForge danger error banner binds ErrorMessage (both text and
            // visibility) through the theme resources — no raw hex colors in the XAML.
            var errorBanner = all.OfType<Border>().Single(b =>
                BindingPath(b, Control.IsVisibleProperty) == "ErrorMessage");
            var errorText = Assert.IsType<TextBlock>(errorBanner.Child);
            Assert.Equal("ErrorMessage", BindingPath(errorText, TextBlock.TextProperty));
        });
    }

    private static void AssertBindings(IEnumerable<TextBox> textBoxes, params string[] expectedPaths)
    {
        foreach (var path in expectedPaths)
        {
            Assert.Contains(textBoxes, tb => BindingPath(tb, TextBox.TextProperty) == path);
        }
    }

    private static string? BindingPath(Control element, AvaloniaProperty property)
    {
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        return expression?.GetType().GetProperty("Description")?.GetValue(expression) as string;
    }

    /// <summary>
    /// Walks the <em>content</em> tree (Panel children, Decorator child, ContentControl
    /// content), not the visual tree (the <c>AgentSessionsViewLayoutTests</c> precedent).
    /// </summary>
    private static IEnumerable<Control> AllControls(Control root)
    {
        yield return root;

        var children = new List<Control>();
        if (root is Panel panel)
        {
            children.AddRange(panel.Children);
        }

        if (root is Decorator { Child: not null } decorator)
        {
            children.Add(decorator.Child);
        }

        if (root is ContentControl { Content: Control content })
        {
            children.Add(content);
        }

        foreach (var child in children.Distinct())
        {
            foreach (var descendant in AllControls(child))
            {
                yield return descendant;
            }
        }
    }
}
