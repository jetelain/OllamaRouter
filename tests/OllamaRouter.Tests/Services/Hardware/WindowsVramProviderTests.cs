
using OllamaRouter.Services.Hardware;
namespace OllamaRouter.Tests.Services.Hardware;

public class WindowsVramProviderTests
{
    private const string WmicArgs = "path win32_videocontroller get AdapterRAM /format:list";
    private const string PowerShellArgs = "-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_VideoController).AdapterRAM\"";

    [Fact]
    public void GetFreeVramMB_SumsAdapterRamBytesAcrossCards_FromWmicFixture()
    {
        // Two 4 GB cards: 4294967296 bytes each → 8192 MB total.
        const string output = "AdapterRAM=4294967296\n" +
            "\n" +
            "AdapterRAM=4294967296\n" +
            "\n";
        var runner = new FakeProcessRunner().Succeeds("wmic", WmicArgs, output);

        var provider = new WindowsVramProvider(runner);

        Assert.Equal(8192, provider.GetFreeVramMB());
        Assert.Equal(0, runner.InvocationCount("powershell", PowerShellArgs));
    }

    [Fact]
    public void GetFreeVramMB_FallsBackToPowerShell_WhenWmicFailedToStart()
    {
        const string output = "8589934592\n"; // 8 GB
        var runner = new FakeProcessRunner()
            .FailsToStart("wmic", WmicArgs)
            .Succeeds("powershell", PowerShellArgs, output);

        var provider = new WindowsVramProvider(runner);

        Assert.Equal(8192, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_CachesFirstSuccess_DoesNotInvokeRunnerAgain()
    {
        const string output = "AdapterRAM=4294967296\n";
        var runner = new FakeProcessRunner().Succeeds("wmic", WmicArgs, output);

        var provider = new WindowsVramProvider(runner);

        Assert.Equal(4096, provider.GetFreeVramMB());
        Assert.Equal(4096, provider.GetFreeVramMB());

        Assert.Equal(1, runner.InvocationCount("wmic", WmicArgs));
        Assert.Equal(0, runner.InvocationCount("powershell", PowerShellArgs));
    }

    [Fact]
    public void GetFreeVramMB_ReturnsZero_WhenBothCommandsFail_AndDoesNotCacheFailure()
    {
        var runner = new FakeProcessRunner()
            .FailsToStart("wmic", WmicArgs)
            .Fails("powershell", PowerShellArgs, 1);

        var provider = new WindowsVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());

        // Failure is not cached: the next call retries both commands.
        Assert.Equal(0, provider.GetFreeVramMB());

        Assert.Equal(2, runner.InvocationCount("wmic", WmicArgs));
        Assert.Equal(2, runner.InvocationCount("powershell", PowerShellArgs));
    }

    [Fact]
    public void GetFreeVramMB_QueriesWin32VideoController_NotWin32Videocard()
    {
        // Task #212 regression pin: the wmic query must target the real WMI class
        // Win32_VideoController (the old "win32_videocard" class does not exist — every
        // Windows host silently degraded to the PowerShell fallback).
        var runner = new FakeProcessRunner().Succeeds("wmic", WmicArgs, "AdapterRAM=4294967296\n");

        var provider = new WindowsVramProvider(runner);

        Assert.Equal(4096, provider.GetFreeVramMB());
        var invocation = Assert.Single(runner.GetInvocations());
        Assert.Equal("wmic", invocation.FileName);
        Assert.Equal("path win32_videocontroller get AdapterRAM /format:list", invocation.Arguments);
    }
}
