using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views.Dialogs;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 4 regression tests requiring a live headless Avalonia dispatcher session
/// (bugs A1, A2, A3, and A20).
/// </summary>
[Collection("Avalonia")]
public sealed class Stream4AvaloniaDispatcherTests :
    IClassFixture<PreloadDialogLayoutTests.HeadlessSessionFixture>
{
    private readonly PreloadDialogLayoutTests.HeadlessSessionFixture _fixture;

    public Stream4AvaloniaDispatcherTests(PreloadDialogLayoutTests.HeadlessSessionFixture fixture) =>
        _fixture = fixture;

    [Fact]
    public async Task A1_SettingsViewModel_RefreshCoreAsync_MutatesApiKeysOnUiThread()
    {
        var client = new FakeRouterApiClient();
        SettingsViewModelTests.SeedConfig(client);
        var vm = new SettingsViewModel(() => client);

        try
        {
            await _fixture.DispatchAsync(async () =>
            {
                var checkAccessResults = new List<bool>();
                vm.ApiKeys.CollectionChanged += (_, _) =>
                    checkAccessResults.Add(Dispatcher.UIThread.CheckAccess());

                var work = Task.Run(() => vm.RefreshAsync());
                await PumpUntilCompletedAsync(work);

                Assert.NotEmpty(checkAccessResults);
                Assert.All(checkAccessResults, Assert.True);
            });
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Fact]
    public async Task A1_SettingsViewModel_RefreshKeysOnlyAsync_CreateKey_MutatesApiKeysOnUiThread()
    {
        var client = new FakeRouterApiClient();
        SettingsViewModelTests.SeedConfig(client);
        var vm = new SettingsViewModel(() => client);

        try
        {
            await vm.RefreshAsync();

            await _fixture.DispatchAsync(async () =>
            {
                var checkAccessResults = new List<bool>();
                vm.ApiKeys.CollectionChanged += (_, _) =>
                    checkAccessResults.Add(Dispatcher.UIThread.CheckAccess());

                vm.CreateKeyName = "ui-thread-check";
                var work = Task.Run(() => vm.CreateKeyCommand.ExecuteAsync(null));
                await PumpUntilCompletedAsync(work);

                Assert.NotEmpty(checkAccessResults);
                Assert.All(checkAccessResults, Assert.True);
            });
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Fact]
    public async Task A2_EditOllamaNodeDialog_InvalidSave_ReportsErrorWithoutClosing()
    {
        await _fixture.DispatchAsync(() =>
        {
            var row = new FleetTargetRow
            {
                Name = "Local",
                Url = "http://127.0.0.1:11434/",
                Type = "ollama",
                ConfigMaxParallel = 1,
            };
            var form = new OllamaNodeEditFormViewModel(row)
            {
                Url = "not-a-url",
            };
            var dialog = new EditOllamaNodeDialog(form);
            var closed = false;
            dialog.Closed += (_, _) => closed = true;

            dialog.Show();
            try
            {
                var saveButton = FindButton(dialog, "Save");
                saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.False(closed);
                Assert.True(form.HasValidationError);
                Assert.NotNull(form.ValidationErrorMessage);
            }
            finally
            {
                if (!closed)
                {
                    dialog.Close(false);
                }
            }
        });
    }

    [Fact]
    public async Task A2_EditExternalProviderDialog_InvalidSave_ReportsErrorWithoutClosing()
    {
        await _fixture.DispatchAsync(() =>
        {
            var row = new FleetTargetRow
            {
                Name = "OpenRouter",
                Url = "https://openrouter.ai/api",
                Type = "openai",
                ConfigMaxParallel = 1,
            };
            var form = new ExternalProviderEditFormViewModel(row)
            {
                BaseUrl = string.Empty,
            };
            var dialog = new EditExternalProviderDialog(form);
            var closed = false;
            dialog.Closed += (_, _) => closed = true;

            dialog.Show();
            try
            {
                var saveButton = FindButton(dialog, "Save");
                saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.False(closed);
                Assert.True(form.HasValidationError);
                Assert.NotNull(form.ValidationErrorMessage);
            }
            finally
            {
                if (!closed)
                {
                    dialog.Close(false);
                }
            }
        });
    }

    [Fact]
    public async Task A3_ConnectInstanceDialog_RemoteWithoutApiKey_DoesNotClose()
    {
        await _fixture.DispatchAsync(() =>
        {
            var dialog = new ConnectInstanceDialog(
                currentRemoteUrl: "http://192.168.1.50:11434",
                currentApiKey: string.Empty,
                isLocal: false);
            Assert.False(dialog.FindControl<RadioButton>("LocalRadio")!.IsChecked);
            Assert.True(dialog.FindControl<RadioButton>("RemoteRadio")!.IsChecked);
            var closed = false;
            dialog.Closed += (_, _) => closed = true;

            dialog.Show();
            try
            {
                var connectButton = FindButton(dialog, "Connect");
                connectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.False(closed);
            }
            finally
            {
                if (!closed)
                {
                    dialog.Close(null);
                }
            }
        });
    }

    [Fact]
    public async Task A3_ConnectInstanceDialog_RemoteWithInvalidUrl_DoesNotClose()
    {
        await _fixture.DispatchAsync(() =>
        {
            var dialog = new ConnectInstanceDialog(
                currentRemoteUrl: "not-a-url",
                currentApiKey: "secret",
                isLocal: false);
            Assert.False(dialog.FindControl<RadioButton>("LocalRadio")!.IsChecked);
            Assert.True(dialog.FindControl<RadioButton>("RemoteRadio")!.IsChecked);
            var closed = false;
            dialog.Closed += (_, _) => closed = true;

            dialog.Show();
            try
            {
                var connectButton = FindButton(dialog, "Connect");
                connectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.False(closed);
            }
            finally
            {
                if (!closed)
                {
                    dialog.Close(null);
                }
            }
        });
    }

    [Fact]
    public async Task A20_AppUiThread_RunOnUiAsync_WhenActionThrows_DoesNotReExecuteOnBackgroundThread()
    {
        await _fixture.DispatchAsync(async () =>
        {
            var callCount = 0;
            var checkAccessResults = new List<bool>();

            var work = Task.Run(async () =>
            {
                try
                {
                    await AppUiThread.RunOnUiAsync(() =>
                    {
                        callCount++;
                        checkAccessResults.Add(Dispatcher.UIThread.CheckAccess());
                        throw new InvalidOperationException("simulated UI callback failure");
                    });
                }
                catch (InvalidOperationException)
                {
                    // Expected if the dispatch exception propagates instead of falling back.
                }
            });

            await PumpUntilCompletedAsync(work);

            Assert.Equal(1, callCount);
            Assert.All(checkAccessResults, Assert.True);
        });
    }

    private static async Task PumpUntilCompletedAsync(Task work)
    {
        var deadline = Stopwatch.StartNew();
        while (!work.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(5);
        }

        Assert.True(work.IsCompleted, "timed out waiting for background task to complete");
        await work;
    }

    private static Button FindButton(Window dialog, string content) =>
        AllControls(dialog)
            .OfType<Button>()
            .Single(b => string.Equals(b.Content as string, content, StringComparison.Ordinal));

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
