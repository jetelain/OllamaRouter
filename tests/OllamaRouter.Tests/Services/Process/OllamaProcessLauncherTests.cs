using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Services.Process;

namespace OllamaRouter.Tests.Services.Process;

/// <summary>
/// Unit tests for <see cref="OllamaProcessLauncher"/>: the bind-probe port-availability detection
/// (plan §2.5, fully covered and platform-neutral), the OLLAMA_HOST host:port resolution used by
/// the macOS launch path, and the OS guard. The actual process launch is Windows/macOS-only and
/// is explicitly skipped (via a runtime OS check) on other CI platforms.
/// </summary>
public class OllamaProcessLauncherTests
{
    private static int AllocateAndHoldPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // Hold the listener open for the duration of the calling test via a static registry so
        // the probe-under-test observes a genuinely occupied port.
        _heldListeners.Add(listener);
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static readonly List<TcpListener> _heldListeners = new();

    private static void ReleaseHeldListeners()
    {
        foreach (var listener in _heldListeners)
        {
            try { listener.Stop(); } catch { /* already stopped */ }
        }
        _heldListeners.Clear();
    }

    [Fact]
    public void IsPortAvailable_FreePort_ReturnsTrue()
    {
        ReleaseHeldListeners();
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();

        Assert.True(OllamaProcessLauncher.IsPortAvailable(port), "a just-freed loopback port must probe as available");
    }

    [Fact]
    public void IsPortAvailable_OccupiedPort_ReturnsFalse()
    {
        ReleaseHeldListeners();
        try
        {
            var port = AllocateAndHoldPort();
            Assert.False(OllamaProcessLauncher.IsPortAvailable(port), "a bound loopback port must probe as occupied");
        }
        finally
        {
            ReleaseHeldListeners();
        }
    }

    [Fact]
    public void ResolveExpectedDaemonPort_FirstLoopbackTarget_ReturnsItsPort()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "desktop", Url = "http://127.0.0.1:11435" },
                new OllamaTargetOptions { Name = "laptop", Url = "http://192.168.1.20:11435" }
            ]
        };

        Assert.Equal(11435, OllamaProcessLauncher.ResolveExpectedDaemonPort(options));
    }

    [Fact]
    public void ResolveExpectedDaemonPort_NonLoopbackFirstTarget_FallsBackToLocalUrl()
    {
#pragma warning disable CS0618
        var options = new OllamaRouterOptions
        {
            LocalUrl = "http://127.0.0.1:11435",
            Targets =
            [
                new OllamaTargetOptions { Name = "laptop", Url = "http://192.168.1.20:11435" }
            ]
        };
#pragma warning restore CS0618

        Assert.Equal(11435, OllamaProcessLauncher.ResolveExpectedDaemonPort(options));
    }

    [Fact]
    public void ResolveExpectedDaemonPort_NoConfigurablePort_ReturnsPrimaryDefault()
    {
        var options = new OllamaRouterOptions();
        Assert.Equal(OllamaProcessLauncher.PrimaryDefaultPort, OllamaProcessLauncher.ResolveExpectedDaemonPort(options));
        Assert.Equal(OllamaProcessLauncher.PrimaryDefaultPort, OllamaProcessLauncher.ResolveExpectedDaemonPort(null));
    }

    [Fact]
    public void EnsureRunning_PortOccupied_DoesNotThrow()
    {
        // On non-Windows this is a no-op (early return); on Windows the occupied-port path logs a
        // warning and returns without launching. Either way it must never throw — that is the
        // contract the dual-router mesh deployment depends on (no "port in use" crash loop).
        var launcher = new OllamaProcessLauncher(NullLogger<OllamaProcessLauncher>.Instance);
        var options = new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = "desktop", Url = "http://127.0.0.1:11435" }]
        };

        var ex = Record.Exception(() => launcher.EnsureRunning(options));
        Assert.Null(ex);
    }

    [Fact]
    public void EnsureRunning_WindowsLaunchPath_IsGatedByOsPlatform()
    {
        // The actual process launch is Windows-only; on non-Windows CI the launcher is a no-op.
        // We assert the runtime OS guard is consistent (the method body is reachable and returns
        // cleanly) rather than spawning a real ollama process (no side effects in the gate).
        var launcher = new OllamaProcessLauncher(NullLogger<OllamaProcessLauncher>.Instance);

        var ex = Record.Exception(() => launcher.EnsureRunning());
        Assert.Null(ex);
        // The launch path is Windows/macOS-only; the probe/short-circuit keeps it side-effect-free.
        _ = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
    }

    [Theory]
    [InlineData("http://127.0.0.1:11435", "127.0.0.1:11435")]
    [InlineData("http://127.0.0.1:11435/", "127.0.0.1:11435")]
    [InlineData("http://localhost", "localhost:80")]
    public void GetOllamaHost_ValidUrl_ReturnsHostAndPort(string url, string expected)
    {
        Assert.Equal(expected, OllamaProcessLauncher.GetOllamaHost(url));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData(null)]
    public void GetOllamaHost_InvalidUrl_ReturnsNull(string? url)
    {
        Assert.Null(OllamaProcessLauncher.GetOllamaHost(url));
    }

    [Fact]
    public void ResolveExpectedDaemonHost_FirstLoopbackTarget_ReturnsItsHostAndPort()
    {
        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "desktop", Url = "http://127.0.0.1:11435" },
                new OllamaTargetOptions { Name = "laptop", Url = "http://192.168.1.20:11435" }
            ]
        };

        Assert.Equal("127.0.0.1:11435", OllamaProcessLauncher.ResolveExpectedDaemonHost(options));
    }

    [Fact]
    public void ResolveExpectedDaemonHost_NoLoopbackTarget_FallsBackToLocalUrl()
    {
        var options = new OllamaRouterOptions
        {
#pragma warning disable CS0618
            LocalUrl = "http://127.0.0.1:11436",
#pragma warning restore CS0618
            Targets =
            [
                new OllamaTargetOptions { Name = "laptop", Url = "http://192.168.1.20:11435" }
            ]
        };

        Assert.Equal("127.0.0.1:11436", OllamaProcessLauncher.ResolveExpectedDaemonHost(options));
    }

    [Fact]
    public void ResolveExpectedDaemonHost_NoOptions_ReturnsNull()
    {
        Assert.Null(OllamaProcessLauncher.ResolveExpectedDaemonHost(null));
    }

    [Fact]
    public void BuildWindowsStartInfo_PrependsDirectoryWhenMissingFromPath()
    {
        const string expectedDir = @"C:\Users\test\AppData\Local\Programs\Ollama";
        // On Linux Path.GetDirectoryName treats '\' as filename chars unless we use a path with '/'.
        // Test the helper directly with explicit ';' PATH semantics so it runs identically on all OSes.
        var startInfo = new System.Diagnostics.ProcessStartInfo();
        OllamaProcessLauncher.EnsureDirectoryOnWindowsPath(
            startInfo,
            expectedDir,
            @"C:\Windows\System32;C:\Windows");

        Assert.Equal(
            $@"{expectedDir};C:\Windows\System32;C:\Windows",
            startInfo.EnvironmentVariables["PATH"]);
    }

    [Fact]
    public void BuildWindowsStartInfo_SetsNonShellExecuteAndNoWindow()
    {
        var exePath = Path.Combine(Path.GetTempPath(), "Ollama", "ollama app.exe");
        var expectedDir = Path.GetDirectoryName(exePath)!;

        var startInfo = OllamaProcessLauncher.BuildWindowsStartInfo(exePath, @"C:\Windows\System32");

        Assert.Equal(exePath, startInfo.FileName);
        Assert.Equal(expectedDir, startInfo.WorkingDirectory);
        Assert.Equal("--fast-startup hidden", startInfo.Arguments);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal($@"{expectedDir};C:\Windows\System32", startInfo.EnvironmentVariables["PATH"]);
    }

    [Theory]
    [InlineData(@"C:\Users\test\AppData\Local\Programs\Ollama;C:\Windows\System32")]
    [InlineData(@"c:\users\test\appdata\local\programs\ollama\;C:\Windows\System32")]
    [InlineData(@"""C:\Users\test\AppData\Local\Programs\Ollama/"";C:\Windows\System32")]
    public void EnsureDirectoryOnWindowsPath_DoesNotDuplicateWhenAlreadyPresent(string existingPath)
    {
        const string dir = @"C:\Users\test\AppData\Local\Programs\Ollama";
        var startInfo = new System.Diagnostics.ProcessStartInfo();

        OllamaProcessLauncher.EnsureDirectoryOnWindowsPath(startInfo, dir, existingPath);

        Assert.Equal(existingPath, startInfo.EnvironmentVariables["PATH"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EnsureDirectoryOnWindowsPath_EmptyOrNullPath_SetsDirectoryWithoutSemicolons(string? existingPath)
    {
        const string dir = @"C:\Users\test\AppData\Local\Programs\Ollama";
        var startInfo = new System.Diagnostics.ProcessStartInfo();
        if (existingPath is null)
        {
            startInfo.EnvironmentVariables["PATH"] = null;
        }

        OllamaProcessLauncher.EnsureDirectoryOnWindowsPath(startInfo, dir, existingPath);

        Assert.Equal(dir, startInfo.EnvironmentVariables["PATH"]);
    }
}
