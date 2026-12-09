using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Templates;
using OllamaRouter.App.Views.InstallModelWizard;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Install Model wizard / Targets step layout contract tests (task #144): the row
/// DataTemplate (compiled bindings — <c>x:DataType="vm:InstallTargetRowVm"</c>) must carry
/// the per-row RE-PROBE button (visible only via <c>ShowReprobe</c>, gated by
/// <c>CanReprobe</c>, busy content via <c>ReprobeButtonContent</c>) right after the
/// <c>HardwareText</c> line in the row's identity strip, so unprobed rows can trigger the
/// daemon-side hardware probe manually; and (task #185) the row's PULLABLE input strip
/// carries the "SSD mmap" CheckBox bound to <c>UseMmap</c> (the SSD engram-offloading
/// pull flag). Structural assertions only —
/// <see cref="InstallTargetsStepView"/> is a <see cref="UserControl"/>, so construction needs
/// no windowing platform (the <see cref="MonitorViewLayoutTests"/> precedent).
/// </summary>
/// <remarks>
/// [Collection("Avalonia")]: this class creates <see cref="InstallTargetsStepView"/> control
/// trees, so it must never run in parallel with the other Avalonia-control-creating test
/// classes — Avalonia 12 keeps process-wide mutable state (the thread-unsafe
/// AvaloniaPropertyDictionaryPool static stack and the first-touch-owned Dispatcher.UIThread),
/// which corrupts under concurrent control construction.
/// </remarks>
[Collection("Avalonia")]
public sealed class InstallTargetsStepViewLayoutTests
{
    [Fact]
    public void RowTemplate_IdentityStrip_ContainsReProbeButtonAfterHardwareText()
    {
        var identityStrip = LoadIdentityStrip();

        var reProbe = identityStrip.Children.OfType<Button>().Single(b =>
            BindingPath(b, Button.ContentProperty) == "ReprobeButtonContent");

        // The transient busy-state content + the visibility/gating bindings of the
        // unprobed-row affordance.
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(reProbe, Button.ContentProperty));
        Assert.Equal("ReprobeButtonContent", BindingPath(reProbe, Button.ContentProperty));
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(reProbe, Button.IsVisibleProperty));
        Assert.Equal("ShowReprobe", BindingPath(reProbe, Button.IsVisibleProperty));
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(reProbe, Button.IsEnabledProperty));
        Assert.Equal("CanReprobe", BindingPath(reProbe, Button.IsEnabledProperty));
        // The tooltip is a LITERAL (not a binding) — assert its value directly.
        Assert.Equal(
            "Run the daemon-side hardware probe for this target now",
            reProbe.GetValue(ToolTip.TipProperty));

        // The button sits right AFTER the HardwareText line in the identity strip.
        var children = identityStrip.Children.ToArray();
        var hardwareText = children.OfType<TextBlock>().Single(tb =>
            BindingPath(tb, TextBlock.TextProperty) == "HardwareText");
        Assert.Equal(Array.IndexOf(children, hardwareText) + 1, Array.IndexOf(children, reProbe));
    }

    [Fact]
    public void RowTemplate_InputStrip_ContainsSsdMmapCheckBoxBoundToUseMmap()
    {
        // Task #185 (D7): the per-row input strip (BOTH modes, Pullable-gated) carries a
        // stock interactive CheckBox with the LITERAL "SSD mmap" content whose IsChecked
        // binds to the row's UseMmap toggle (same convention as the row's Selected
        // checkbox). Avalonia 12's binding expressions expose no Mode property — assert
        // the path + literal content only.
        var inputStrip = LoadInputStrip();

        // The strip is the pullable-gated input row (QuantTag + Context TextBoxes).
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(inputStrip, InputElement.IsEnabledProperty));
        Assert.Equal("Pullable", BindingPath(inputStrip, InputElement.IsEnabledProperty));

        var checkBox = Assert.Single(inputStrip.Children.OfType<CheckBox>());
        Assert.Equal("SSD mmap", checkBox.GetValue(ContentControl.ContentProperty));
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(checkBox, CheckBox.IsCheckedProperty));
        Assert.Equal("UseMmap", BindingPath(checkBox, CheckBox.IsCheckedProperty));
        // Task #209: the parent-driven enabled state (the checkbox is disabled while the
        // step-level CreateAlias switch is OFF — the row cannot see the switch under
        // compiled bindings, so the parent pushes UseMmapEnabled via RefreshAliasHints).
        Assert.NotNull(BindingOperations.GetBindingExpressionBase(checkBox, InputElement.IsEnabledProperty));
        Assert.Equal("UseMmapEnabled", BindingPath(checkBox, InputElement.IsEnabledProperty));
    }

    private static StackPanel LoadRow()
    {
        var view = new InstallTargetsStepView();
        HeadlessThemeHelper.Apply(view);
        view.ApplyTemplate();
        var all = AllControls(view).ToList();

        var itemsControl = all.OfType<ItemsControl>().Single(ic =>
            BindingPath(ic, ItemsControl.ItemsSourceProperty) == "Rows");
        var template = Assert.IsType<DataTemplate>(itemsControl.ItemTemplate);
        var built = template.Build(null);

        return Assert.IsType<StackPanel>(Assert.IsType<Border>(built).Child);
    }

    private static StackPanel LoadIdentityStrip()
    {
        var row = LoadRow();
        // The identity strip is the row's first (horizontal, checkbox-leading) StackPanel.
        return row.Children.OfType<StackPanel>().Single(sp =>
            sp.Children.OfType<CheckBox>().Any() &&
            sp.Children.OfType<TextBlock>().Any(tb => BindingPath(tb, TextBlock.TextProperty) == "HardwareText"));
    }

    /// <summary>
    /// Task #185: the row's PULLABLE input strip — the horizontal StackPanel gated by
    /// <c>IsEnabled="{Binding Pullable}"</c> that carries the per-target QuantTag +
    /// Context TextBox inputs (BOTH modes, task #131) and the "SSD mmap" toggle.
    /// </summary>
    private static StackPanel LoadInputStrip()
    {
        var row = LoadRow();
        return row.Children.OfType<StackPanel>().Single(sp =>
            sp.Children.OfType<TextBox>().Any(tb => BindingPath(tb, TextBox.TextProperty) == "QuantTag") &&
            sp.Children.OfType<TextBox>().Any(tb => BindingPath(tb, TextBox.TextProperty) == "Context"));
    }

    /// <summary>
    /// Returns the XAML path of the binding on <paramref name="property"/>, or null when the
    /// property carries no binding. Avalonia 12's concrete <c>BindingExpression</c> type is
    /// internal, so the human-readable <c>Description</c> is read reflectively (the
    /// <see cref="MonitorViewLayoutTests"/> precedent).
    /// </summary>
    private static string? BindingPath(Control element, AvaloniaProperty property)
    {
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        return expression?.GetType().GetProperty("Description")?.GetValue(expression) as string;
    }

    /// <summary>
    /// Walks the <em>content</em> tree (Panel children, Decorator child, ContentControl
    /// content), not the visual tree — visual children only materialize under a themed
    /// TopLevel.
    /// </summary>
    private static IEnumerable<Control> AllControls(Control root)
    {
        yield return root;

        var children = new List<Control>();
        if (root is Panel panel)
            children.AddRange(panel.Children);
        if (root is Decorator { Child: not null } decorator)
            children.Add(decorator.Child);
        if (root is ContentControl { Content: Control content })
            children.Add(content);

        foreach (var child in children.Distinct())
        {
            foreach (var descendant in AllControls(child))
                yield return descendant;
        }
    }
}
