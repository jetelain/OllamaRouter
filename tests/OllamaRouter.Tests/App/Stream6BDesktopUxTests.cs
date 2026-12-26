using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Templates;
using OllamaRouter.App.Converters;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views;
using OllamaRouter.App.Views.Dialogs;
using OllamaRouter.Endpoints;
using OllamaRouter.Endpoints.RouterApi.Preload;
using OllamaRouter.Endpoints.RouterApi.Targets;
using OllamaRouter.Endpoints.RouterApi.Wallets;
using OllamaRouter.Services.Monitoring;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Unit tests for Stream 6B desktop UX improvements (items #4, #6, #7, #13 and converters).
/// </summary>
public sealed class Stream6BDesktopUxUnitTests
{
    [Theory]
    [InlineData(-1, "Indefinite")]
    [InlineData(0, "0s")]
    [InlineData(900, "900s")]
    public async Task Ux4_PreloadDialogViewModel_AppliedKeepAliveText_FormatsCorrectly(
        int keepAliveSeconds, string expected)
    {
        var client = new FakeRouterApiClient
        {
            PreloadResponse = new RouterModelPreloadResponse(
                "llama3:8b", "Local", keepAliveSeconds, 8192, 8192, true, true, 120, [], "ok"),
        };
        var vm = new PreloadDialogViewModel("llama3:8b", () => client);
        Assert.Null(vm.AppliedKeepAliveText);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.PreloadAsync();

        Assert.Equal(keepAliveSeconds, vm.PreloadAppliedKeepAliveSeconds);
        Assert.Equal(expected, vm.AppliedKeepAliveText);
        Assert.Contains(nameof(PreloadDialogViewModel.AppliedKeepAliveText), changed);
    }

    [Fact]
    public async Task Ux6_SettingsViewModel_SaveSuccessBanner_LifecycleAndDismissCommands()
    {
        var client = new FakeRouterApiClient();
        SettingsViewModelTests.SeedConfig(client);
        await using var vm = new SettingsViewModel(() => client);

        Assert.False(vm.IsLoaded);
        Assert.False(vm.IsSuccessVisible);
        Assert.Null(vm.SaveSuccessMessage);

        await vm.RefreshAsync();
        Assert.True(vm.IsLoaded);
        Assert.False(vm.IsSuccessVisible);

        // Save shows confirmation banner
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsSuccessVisible);
        Assert.Equal("Configuration saved.", vm.SaveSuccessMessage);

        // Subsequent error clears success banner
        vm.Pricing.PromptPricePerMillion = "-5";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsErrorVisible);
        Assert.False(vm.IsSuccessVisible);
        Assert.Null(vm.SaveSuccessMessage);

        // Save again then Refresh (Load) clears success banner
        vm.Pricing.PromptPricePerMillion = "3";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsSuccessVisible);
        await vm.RefreshAsync();
        Assert.False(vm.IsSuccessVisible);

        // Save again then connection switch clears success banner
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsSuccessVisible);
        vm.ResetForConnectionSwitch();
        Assert.False(vm.IsSuccessVisible);
        Assert.Null(vm.SaveSuccessMessage);

        // Dismiss created and rotated keys clear raw key material and hide panels
        await vm.RefreshAsync();
        vm.CreateKeyName = "temp-key";
        await vm.CreateKeyCommand.ExecuteAsync(null);
        Assert.True(vm.IsCreatedKeyPanelVisible);
        Assert.NotNull(vm.CreatedKey);
        vm.DismissCreatedKeyCommand.Execute(null);
        Assert.False(vm.IsCreatedKeyPanelVisible);
        Assert.Null(vm.CreatedKey);
        Assert.Null(vm.CreatedKeyName);

        await vm.RotateDefaultKeyCommand.ExecuteAsync(null);
        Assert.True(vm.IsRotatedKeyPanelVisible);
        Assert.NotNull(vm.RotatedKey);
        vm.DismissRotatedKeyCommand.Execute(null);
        Assert.False(vm.IsRotatedKeyPanelVisible);
        Assert.Null(vm.RotatedKey);
    }

    [Fact]
    public void Ux7_ExternalProviderEditFormViewModel_ClearApiKey_SendsEmptyString()
    {
        var row = new FleetTargetRow
        {
            Name = "OpenRouter",
            Url = "https://openrouter.ai/api",
            Type = "openai",
            ConfigMaxParallel = 1,
            ApiKeyConfigured = true,
        };
        var form = new ExternalProviderEditFormViewModel(row);

        // Untouched + unchecked → null (no change)
        var (req1, err1) = form.BuildUpdateRequest();
        Assert.Null(err1);
        Assert.Null(req1.ApiKey);

        // Checked without touching ApiKey box → "" (clear)
        form.ClearApiKey = true;
        var (req2, err2) = form.BuildUpdateRequest();
        Assert.Null(err2);
        Assert.Equal(string.Empty, req2.ApiKey);

        // Unchecked again → back to null (no change)
        form.ClearApiKey = false;
        var (req3, err3) = form.BuildUpdateRequest();
        Assert.Null(err3);
        Assert.Null(req3.ApiKey);

        // Checked overrides a previously typed key → "" (clear)
        form.ApiKey = "sk-typed";
        form.ClearApiKey = true;
        var (req4, err4) = form.BuildUpdateRequest();
        Assert.Null(err4);
        Assert.Equal(string.Empty, req4.ApiKey);
    }

    [Fact]
    public async Task Ux13_MonitorViewModel_DuplicateCaseInsensitiveFleetNames_DoesNotThrow()
    {
        var client = new FakeRouterApiClient
        {
            MonitorState = new MonitorStateResponse(
                true,
                [
                    new MonitorFleetTargetItem("Alpha", true, "Online", 1, "-", "local", "http://a:11434"),
                    new MonitorFleetTargetItem("alpha", false, "Offline", 9, "-", "local", "http://a-dup:11434"),
                    new MonitorFleetTargetItem("Beta", true, "Online", 0, "-", "remote", "http://b:11434"),
                ],
                new MonitorStatisticsStatus(new Dictionary<string, ActivityStatisticsTotals>(), new Dictionary<string, ActivityStatisticsTotals>()),
                [], [], null),
        };
        await using var vm = new MonitorViewModel(() => client);

        await vm.RefreshAsync();

        Assert.Equal(2, vm.FleetRows.Count);
        Assert.Equal("Alpha", vm.FleetRows[0].Name);
        Assert.True(vm.FleetRows[0].Enabled); // first occurrence kept
        Assert.Equal("Beta", vm.FleetRows[1].Name);
    }

    [Fact]
    public async Task Ux6_SettingsViewModel_ReportError_ClearsSuccessBanner()
    {
        var client = new FakeRouterApiClient();
        SettingsViewModelTests.SeedConfig(client);
        await using var vm = new SettingsViewModel(() => client);
        await vm.RefreshAsync();
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsSuccessVisible);

        vm.ReportError("Clipboard unavailable");

        Assert.True(vm.IsErrorVisible);
        Assert.Equal("Clipboard unavailable", vm.LastError);
        Assert.False(vm.IsSuccessVisible);
        Assert.Null(vm.SaveSuccessMessage);
    }

    [Fact]
    public async Task Ux13_MonitorViewModel_UpdatesFleetRowsInPlace_PreservingInstancesAndOrder()
    {
        var client = new FakeRouterApiClient
        {
            MonitorState = new MonitorStateResponse(
                true,
                [
                    new MonitorFleetTargetItem("Alpha", true, "Online", 0, "4k", "local", "http://a:11434", "llama3:8b", null, null, 900),
                    new MonitorFleetTargetItem("Beta", true, "Online", 1, "8k", "remote", "http://b:11434", "qwen3:8b", null, null, -1),
                ],
                new MonitorStatisticsStatus(new Dictionary<string, ActivityStatisticsTotals>(), new Dictionary<string, ActivityStatisticsTotals>()),
                [], [], null),
        };
        await using var vm = new MonitorViewModel(() => client);
        await vm.RefreshAsync();

        var alphaRef = vm.FleetRows[0];
        var betaRef = vm.FleetRows[1];
        var changedProps = new List<string?>();
        alphaRef.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        // Poll 2: case-insensitive match for alpha, updated properties, Beta removed, Gamma added before alpha
        client.MonitorState = new MonitorStateResponse(
            true,
            [
                new MonitorFleetTargetItem("Gamma", true, "Probing", 0, "-", "remote", "http://g:11434"),
                new MonitorFleetTargetItem("ALPHA", false, "Offline", 3, "16k", "local", "http://a:11434", "gemma:2b", null, null, -1),
            ],
            new MonitorStatisticsStatus(new Dictionary<string, ActivityStatisticsTotals>(), new Dictionary<string, ActivityStatisticsTotals>()),
            [], [], null);

        await vm.RefreshAsync();

        Assert.Equal(2, vm.FleetRows.Count);
        Assert.Equal("Gamma", vm.FleetRows[0].Name);
        Assert.Same(alphaRef, vm.FleetRows[1]); // instance preserved!
        Assert.DoesNotContain(betaRef, vm.FleetRows); // removed target dropped

        Assert.False(alphaRef.Enabled);
        Assert.Equal("Offline", alphaRef.Liveness);
        Assert.Equal(3, alphaRef.InFlightRequests);
        Assert.Equal("gemma:2b", alphaRef.ActiveModel);
        Assert.Equal("\u221E", alphaRef.KeepAliveDisplay);
        Assert.Contains(nameof(MonitorFleetRow.Liveness), changedProps);
        Assert.Contains(nameof(MonitorFleetRow.KeepAliveDisplay), changedProps);
        Assert.Contains(nameof(MonitorFleetRow.ActiveModel), changedProps);
        Assert.Contains(nameof(MonitorFleetRow.InFlightRequests), changedProps);
    }

    [Fact]
    public void Converters_LocalDateTime_StaleStatus_IntIsZero()
    {
        var dto = new DateTimeOffset(2026, 6, 15, 12, 30, 0, TimeSpan.Zero);
        var formatted = LocalDateTimeConverter.Instance.Convert(dto, typeof(string), null, CultureInfo.InvariantCulture);
        Assert.Equal(dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), formatted);
        Assert.Null(LocalDateTimeConverter.Instance.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));

        Assert.Equal("Stale", StaleToStatusTextConverter.Instance.Convert(true, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("Fresh", StaleToStatusTextConverter.Instance.Convert(false, typeof(string), null, CultureInfo.InvariantCulture));

        Assert.Equal(true, IntIsZeroConverter.Instance.Convert(0, typeof(bool), null, CultureInfo.InvariantCulture));
        Assert.Equal(false, IntIsZeroConverter.Instance.Convert(1, typeof(bool), null, CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Structural XAML layout tests for Stream 6B desktop UX improvements (items #3-#8, #10-#12).
/// </summary>
[Collection("Avalonia")]
public sealed class Stream6BDesktopUxLayoutTests :
    IClassFixture<PreloadDialogLayoutTests.HeadlessSessionFixture>
{
    private readonly PreloadDialogLayoutTests.HeadlessSessionFixture _fixture;

    public Stream6BDesktopUxLayoutTests(PreloadDialogLayoutTests.HeadlessSessionFixture fixture) =>
        _fixture = fixture;

    [Fact]
    public async Task Ux3_MainWindow_StatusDetail_HasToolTip()
    {
        await _fixture.DispatchAsync(() =>
        {
            var window = new MainWindow();
            HeadlessThemeHelper.Apply(window);
            var detail = window.GetLogicalDescendants().OfType<TextBlock>()
                .Single(tb => BindingPath(tb, TextBlock.TextProperty) == "StatusDetail");
            Assert.Equal("StatusDetail", BindingPath(detail, ToolTip.TipProperty));
        });
    }

    [Fact]
    public async Task Ux4_And_Ux11_PreloadDialog_HeadersBusyProgressBarAndCloseButton()
    {
        await _fixture.DispatchAsync(() =>
        {
            var dialog = new PreloadDialog(new PreloadDialogViewModel("m", () => new FakeRouterApiClient()));
            HeadlessThemeHelper.Apply(dialog);
            var all = AllControls(dialog).ToList();

            var previewBtn = all.OfType<Button>().Single(b => b.Content as string == "Preview (no side effects)");
            var preloadBtn = all.OfType<Button>().Single(b => b.Content as string == "Preload Model");
            var closeBtn = all.OfType<Button>().Single(b => b.Content as string == "Close");

            Assert.NotNull(BindingPath(previewBtn, Control.IsEnabledProperty));
            Assert.NotNull(BindingPath(preloadBtn, Control.IsEnabledProperty));
            Assert.True(preloadBtn.IsDefault);
            Assert.True(closeBtn.IsCancel);

            var progress = all.OfType<ProgressBar>().Single();
            Assert.Equal("IsBusy", BindingPath(progress, ProgressBar.IsIndeterminateProperty));
            Assert.Equal("IsBusy", BindingPath(progress, Control.IsVisibleProperty));

            // 7-column candidate headers present
            foreach (var header in new[] { "TARGET", "ELIGIBLE", "BUSY", "CTX CEILING", "IN-FLIGHT", "RESIDENT", "SKIP REASON" })
            {
                Assert.Contains(all.OfType<TextBlock>(), tb => tb.Text == header);
            }
        });
    }

    [Fact]
    public async Task Ux5_CartographyView_HeaderAlignment_FreshStaleAndLivenessBrushes()
    {
        await _fixture.DispatchAsync(() =>
        {
            var view = new CartographyView();
            HeadlessThemeHelper.Apply(view);
            var all = AllControls(view).ToList();

            var headerGrid = all.OfType<Grid>().Single(g =>
                g.Children.OfType<TextBlock>().Any(tb => tb.Text == "MODEL") &&
                g.Children.OfType<ItemsControl>().Any(ic => BindingPath(ic, ItemsControl.ItemsSourceProperty) == "Nodes"));
            Assert.Equal(new Thickness(11, 0), headerGrid.Margin);

            var loadedIc = all.OfType<ItemsControl>().Single(ic =>
                BindingPath(ic, ItemsControl.ItemsSourceProperty) == "LoadedProcesses");
            var loadedRow = Assert.IsType<Grid>(((DataTemplate)loadedIc.ItemTemplate!).Build(null));
            var staleCell = loadedRow.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == 6);
            Assert.Same(StaleToStatusTextConverter.Instance, BindingConverter(staleCell, TextBlock.TextProperty));

            var livenessCell = loadedRow.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == 5);
            Assert.Same(LivenessToBrushConverter.Instance, BindingConverter(livenessCell, TextBlock.ForegroundProperty));

            Assert.Contains(all.OfType<TextBlock>(), tb => (tb.Text ?? "").Contains("No models discovered"));
            Assert.Contains(all.OfType<TextBlock>(), tb => (tb.Text ?? "").Contains("No models currently loaded"));
        });
    }

    [Fact]
    public async Task Ux6_SettingsView_SaveEnabled_SuccessBanner_CopyDismissAndEmptyState()
    {
        await _fixture.DispatchAsync(() =>
        {
            var view = new SettingsView();
            HeadlessThemeHelper.Apply(view);
            var all = AllControls(view).ToList();

            var saveBtn = all.OfType<Button>().Single(b => b.Content as string == "Save Configuration");
            Assert.Equal("IsLoaded", BindingPath(saveBtn, Control.IsEnabledProperty));

            var successBanner = all.OfType<Border>().Single(b =>
                BindingPath(b, Control.IsVisibleProperty) == "IsSuccessVisible");
            Assert.Equal("SaveSuccessMessage", BindingPath((TextBlock)successBanner.Child!, TextBlock.TextProperty));

            Assert.Equal(2, all.OfType<Button>().Count(b => b.Content as string == "Copy"));
            Assert.Equal(2, all.OfType<Button>().Count(b => b.Content as string == "Dismiss"));
            Assert.Contains(all.OfType<TextBlock>(), tb => tb.Text == "No API keys configured.");
        });
    }

    [Fact]
    public async Task Ux7_EditExternalProviderDialog_ClearApiKeyCheckboxAndPlaceholder()
    {
        await _fixture.DispatchAsync(() =>
        {
            var row = new FleetTargetRow { Name = "OpenRouter", Url = "https://openrouter.ai/api", Type = "openai", ConfigMaxParallel = 1, ApiKeyConfigured = true };
            var dialog = new EditExternalProviderDialog(new ExternalProviderEditFormViewModel(row));
            HeadlessThemeHelper.Apply(dialog);
            var all = AllControls(dialog).ToList();

            var keyBox = all.OfType<TextBox>().Single(tb => tb.PasswordChar == '•');
            Assert.Equal("Leave blank to keep existing key", keyBox.PlaceholderText);
            Assert.NotNull(BindingPath(keyBox, Control.IsEnabledProperty));

            var checkBox = all.OfType<CheckBox>().Single(cb => cb.Content as string == "Clear stored API key");
            Assert.Equal("ClearApiKey", BindingPath(checkBox, CheckBox.IsCheckedProperty));
        });
    }

    [Fact]
    public async Task Ux8_AgentSessionsView_DrillDownHeaders_AndMonitorEmptyStates()
    {
        await _fixture.DispatchAsync(() =>
        {
            var sessions = new AgentSessionsView();
            HeadlessThemeHelper.Apply(sessions);
            var sessionAll = AllControls(sessions).ToList();
            Assert.Contains(sessionAll.OfType<Grid>(), g =>
                g.Children.OfType<TextBlock>().Any(tb => tb.Text == "SPEND") &&
                g.Children.OfType<TextBlock>().Any(tb => tb.Text == "REQ"));

            var monitor = new MonitorView();
            HeadlessThemeHelper.Apply(monitor);
            var monitorAll = AllControls(monitor).ToList();
            Assert.Contains(monitorAll.OfType<TextBlock>(), tb => tb.Text == "No fleet targets configured.");
            Assert.Contains(monitorAll.OfType<TextBlock>(), tb => tb.Text == "No requests currently in progress.");
            Assert.Contains(monitorAll.OfType<TextBlock>(), tb => tb.Text == "No recent requests recorded yet.");
        });
    }

    [Fact]
    public async Task Ux10_Ux11_Ux12_Dialogs_DefaultCancelButtons_UninstallBusy_WalletStatusFormat()
    {
        await _fixture.DispatchAsync(() =>
        {
            // ConfirmDialog
            AssertDefaultCancel(new ConfirmDialog(), "OK", "Cancel");
            // ConnectInstanceDialog
            AssertDefaultCancel(new ConnectInstanceDialog(), "Connect", "Cancel");
            // AddOllamaNodeDialog
            AssertDefaultCancel(new AddOllamaNodeDialog(new OllamaNodeAddFormViewModel()), "Save", "Cancel");
            // AddExternalProviderDialog
            AssertDefaultCancel(new AddExternalProviderDialog(new ExternalProviderAddFormViewModel()), "Save", "Cancel");
            // EditOllamaNodeDialog
            var ollamaRow = new FleetTargetRow { Name = "Local", Url = "http://localhost:11434", Type = "ollama", ConfigMaxParallel = 1 };
            AssertDefaultCancel(new EditOllamaNodeDialog(new OllamaNodeEditFormViewModel(ollamaRow)), "Save", "Cancel");
            // EditExternalProviderDialog
            var providerRow = new FleetTargetRow { Name = "OR", Url = "https://openrouter.ai/api", Type = "openai", ConfigMaxParallel = 1 };
            AssertDefaultCancel(new EditExternalProviderDialog(new ExternalProviderEditFormViewModel(providerRow)), "Save", "Cancel");

            // UninstallDialog
            var uninstall = new UninstallDialog(new UninstallDialogViewModel("m", ["Local"], () => new FakeRouterApiClient()));
            HeadlessThemeHelper.Apply(uninstall);
            var uninstallAll = AllControls(uninstall).ToList();
            var uninstallBtn = uninstallAll.OfType<Button>().Single(b => b.Content as string == "Uninstall");
            var cancelBtn = uninstallAll.OfType<Button>().Single(b => b.Content as string == "Cancel");
            var closeBtn = uninstallAll.OfType<Button>().Single(b => b.Content as string == "Close");
            Assert.False(uninstallBtn.IsDefault);
            Assert.True(cancelBtn.IsCancel);
            Assert.True(closeBtn.IsCancel);
            Assert.NotNull(BindingPath(uninstallBtn, Control.IsEnabledProperty));
            Assert.NotNull(BindingPath(cancelBtn, Control.IsVisibleProperty));
            var progress = uninstallAll.OfType<ProgressBar>().Single();
            Assert.Equal("IsBusy", BindingPath(progress, ProgressBar.IsIndeterminateProperty));
            Assert.Equal("IsBusy", BindingPath(progress, Control.IsVisibleProperty));

            // EditAgentWalletDialog (only IsCancel on Close, NO IsDefault, WalletStatusTextConverter)
            var walletVm = new EditAgentWalletDialogViewModel(
                new RouterWalletItem { AgentId = "agent-a", Status = "ok" },
                null, () => new FakeRouterApiClient(), (_, _) => Task.FromResult(true));
            var walletDialog = new EditAgentWalletDialog(walletVm);
            HeadlessThemeHelper.Apply(walletDialog);
            var walletAll = AllControls(walletDialog).ToList();
            Assert.True(walletAll.OfType<Button>().Single(b => b.Content as string == "Close").IsCancel);
            Assert.DoesNotContain(walletAll.OfType<Button>(), b => b.IsDefault);
            var statusBlock = walletAll.OfType<TextBlock>().Single(tb => BindingPath(tb, TextBlock.TextProperty) == "Wallet.Status");
            Assert.Same(WalletStatusTextConverter.Instance, BindingConverter(statusBlock, TextBlock.TextProperty));
        });
    }

    private static void AssertDefaultCancel(Window dialog, string defaultLabel, string cancelLabel)
    {
        HeadlessThemeHelper.Apply(dialog);
        var buttons = AllControls(dialog).OfType<Button>().ToList();
        Assert.True(buttons.Single(b => b.Content as string == defaultLabel).IsDefault,
            $"{dialog.GetType().Name}: '{defaultLabel}' must be IsDefault");
        Assert.True(buttons.Single(b => b.Content as string == cancelLabel).IsCancel,
            $"{dialog.GetType().Name}: '{cancelLabel}' must be IsCancel");
    }

    private static string? BindingPath(Control element, AvaloniaProperty property)
    {
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        return expression?.GetType().GetProperty("Description")?.GetValue(expression) as string;
    }

    private static object? BindingConverter(Control element, AvaloniaProperty property)
    {
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        return expression?.GetType().GetProperty("Converter")?.GetValue(expression);
    }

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
