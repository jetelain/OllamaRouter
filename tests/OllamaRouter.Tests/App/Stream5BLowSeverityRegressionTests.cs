using Avalonia.Threading;
using OllamaRouter.App.Logging;
using OllamaRouter.App.ViewModels;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 5B low-severity regression tests for bugs without conflicting existing tests (A27).
/// Note on the other assigned Stream 5B items:
/// - W12 (<c>LocalOllamaConfigurator.RunningOllamaProcess</c>) calls <c>Process.GetProcesses()</c>
///   directly without an injectable seam; not tested here to avoid brittle host-process tests.
/// - W13 (<c>LocalOllamaConfigurator.BuildOllamaStartInfo</c> macOS <c>.app</c> arguments) and
///   A29 (<c>PresetChipConverter.Convert</c> for null/Custom) are explicitly contradicted by
///   existing passing contract tests in <c>SetupWizardViewModelsTests</c> and
///   <c>AddTargetDialogsLayoutTests</c>; omitted rather than contradicting or altering those tests.
/// </summary>
public sealed class Stream5BLowSeverityRegressionTests
{
    [Fact]
    public void A27_OllamaNodeAddFormViewModel_TrimsSshUser()
    {
        var form = new OllamaNodeAddFormViewModel
        {
            Name = "GpuBox",
            Url = "http://10.0.0.7:11434",
            SshUser = " gpuadmin ",
        };

        var (request, error) = form.BuildAddRequest();

        Assert.Null(error);
        Assert.Equal("gpuadmin", request.SshUser);
    }

    [Fact]
    public void A27_ExternalProviderAddFormViewModel_TrimsApiKey()
    {
        var form = new ExternalProviderAddFormViewModel
        {
            Name = "GroqBox",
            BaseUrl = "https://api.groq.com/openai/v1",
            ApiKey = " sk-secret \r\n",
        };

        var (request, error) = form.BuildAddRequest();

        Assert.Null(error);
        Assert.Equal("sk-secret", request.ApiKey);
    }
}

/// <summary>
/// Stream 5B Avalonia-dispatcher regression test for bug A28 (<c>SafeRun.RunCoreAsync</c>).
/// </summary>
[Collection("Avalonia")]
public sealed class Stream5BAvaloniaDispatcherTests :
    IClassFixture<PreloadDialogLayoutTests.HeadlessSessionFixture>
{
    private readonly PreloadDialogLayoutTests.HeadlessSessionFixture _fixture;

    public Stream5BAvaloniaDispatcherTests(PreloadDialogLayoutTests.HeadlessSessionFixture fixture) =>
        _fixture = fixture;

    [Fact]
    public async Task A28_SafeRun_FaultingBackgroundWork_InvokesSurfaceErrorOnUiThread()
    {
        var capturing = new CapturingLogger();

        await _fixture.DispatchAsync(async () =>
        {
            var surfaced = new TaskCompletionSource<(string Message, bool OnUiThread)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            SafeRun.Run(
                () => Task.Run(() => throw new InvalidOperationException("boom")),
                logger: capturing.Logger,
                surfaceError: msg => surfaced.TrySetResult((msg, Dispatcher.UIThread.CheckAccess())));

            var (message, onUiThread) = await surfaced.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("boom", message);
            Assert.True(onUiThread, "Expected SafeRun surfaceError callback to execute on the UI thread.");
        });
    }
}
