using System.Diagnostics;
using System.IO;
using Moq;
using OllamaRouter.Cli;
using OllamaRouter.Cli.Commands;
using OllamaRouter.Client;
using OllamaRouter.Client.Process;

namespace OllamaRouter.Tests.Cli;

/// <summary>
/// Unit tests for <c>ollamarouter app</c> and <c>ollamarouter wizard [--wait]</c>, plus
/// dispatcher and help coverage. Uses the command seams — no real processes are ever spawned
/// and the host registry / XDG desktop entries are never touched. Serialized under
/// <c>ollamarouter-env</c> because one case mutates <c>OLLAMAROUTER_HOME</c>.
/// </summary>
[Collection("ollamarouter-env")]
public class AppAndWizardCommandsTests
{
    private static readonly Uri BaseUrl = new("http://127.0.0.1:11434/");

    private sealed class FakeAppProcess : IAppProcess
    {
        public int ExitCode { get; init; }

        public bool Waited { get; private set; }

        public bool Disposed { get; private set; }

        public Func<CancellationToken, Task>? WaitHandler { get; init; }

        public Task WaitUntilExitedAsync(CancellationToken ct)
        {
            Waited = true;
            if (WaitHandler is not null)
            {
                return WaitHandler(ct);
            }

            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private static CliContext Context(out StringWriter output, out StringWriter error)
    {
        output = new StringWriter();
        error = new StringWriter();
        return CliContext.Create(
            BaseUrl,
            new Mock<IOllamaRouterApiClient>().Object,
            new Mock<IOllamaRouterDaemonLauncher>().Object,
            output,
            error);
    }

    private static (AppCommand Command, List<ProcessStartInfo> StartInfos, FakeAppProcess Process) BuildAppCommand(
        string appPath, int exitCode = 0)
    {
        var startInfos = new List<ProcessStartInfo>();
        var process = new FakeAppProcess { ExitCode = exitCode };
        var command = new AppCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProcessStarter = info =>
            {
                startInfos.Add(info);
                return process;
            },
            ProtocolRegistrar = _ => { },
        };
        return (command, startInfos, process);
    }

    private static (WizardCommand Command, List<ProcessStartInfo> StartInfos, FakeAppProcess Process) BuildWizardCommand(
        string appPath, int exitCode = 0)
    {
        var startInfos = new List<ProcessStartInfo>();
        var process = new FakeAppProcess { ExitCode = exitCode };
        var command = new WizardCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProcessStarter = info =>
            {
                startInfos.Add(info);
                return process;
            },
            ProtocolRegistrar = _ => { },
        };
        return (command, startInfos, process);
    }

    // ------------------------------------------------------------------
    //  AppCommand
    // ------------------------------------------------------------------

    [Fact]
    public async Task App_NoArgs_LaunchesDetachedWithoutWizardFlag_Returns0()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var (command, startInfos, process) = BuildAppCommand(appPath);
        var context = Context(out var output, out var error);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error.ToString());
        Assert.False(process.Waited);
        Assert.True(process.Disposed);
        Assert.Single(startInfos);

        var info = startInfos[0];
        Assert.Equal(appPath, info.FileName);
        Assert.Equal(string.Empty, info.Arguments);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(Path.GetDirectoryName(appPath), info.WorkingDirectory);
        Assert.Contains("OllamaRouter app launched.", output.ToString());
    }

    [Fact]
    public async Task App_RegistersProtocolHandlerBeforeLaunch()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var events = new List<string>();
        var registeredPaths = new List<string>();
        var process = new FakeAppProcess { ExitCode = 0 };
        var command = new AppCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = path =>
            {
                events.Add("register");
                registeredPaths.Add(path);
            },
            ProcessStarter = _ =>
            {
                events.Add("start");
                return process;
            },
        };
        var context = Context(out _, out _);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal([appPath], registeredPaths);
        Assert.Equal(["register", "start"], events);
    }

    [Fact]
    public async Task App_RegistrarThrows_StillLaunches()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var process = new FakeAppProcess { ExitCode = 0 };
        var command = new AppCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => throw new InvalidOperationException("registration failed"),
            ProcessStarter = _ => process,
        };
        var context = Context(out var output, out _);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(process.Disposed);
        Assert.Contains("OllamaRouter app launched.", output.ToString());
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--wizard")]
    [InlineData("--wait")]
    public async Task App_AnyArgument_Exit2WithUsage_DoesNotLaunch(string arg)
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var (command, startInfos, _) = BuildAppCommand(appPath);
        var context = Context(out _, out var error);

        var exit = await command.ExecuteAsync(context, [arg], CancellationToken.None);

        Assert.Equal(2, exit);
        Assert.Empty(startInfos);
        Assert.Contains("usage: ollamarouter app", error.ToString());
    }

    [Fact]
    public async Task App_AppNotFound_Exit1ListsProbedPaths()
    {
        var command = new AppCommand
        {
            FileExistsProbe = _ => false,
        };
        var context = Context(out _, out var error);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(1, exit);
        var text = error.ToString();
        Assert.Contains("error: could not find the ollamarouter-app executable.", text);
        Assert.Contains("probed the following locations:", text);
        Assert.Contains(Path.Combine(AppContext.BaseDirectory, "ollamarouter-app"), text);
        Assert.Contains("OLLAMAROUTER_HOME", text);
    }

    [Fact]
    public async Task App_ProcessStarterThrows_Exit1WithErrorMessage()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var command = new AppCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => { },
            ProcessStarter = _ => throw new InvalidOperationException("boom"),
        };
        var context = Context(out _, out var error);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Contains("error: failed to launch the desktop app: boom", error.ToString());
    }

    [Fact]
    public async Task App_Resolver_OllamaRouterHomeWinsOverBaseDir()
    {
        await using var home = new TempHome();
        var homeApp = Path.Combine(home.Path, "ollamarouter-app");
        var baseApp = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");

        var startInfos = new List<ProcessStartInfo>();
        var process = new FakeAppProcess { ExitCode = 0 };
        var command = new AppCommand
        {
            FileExistsProbe = path =>
                string.Equals(path, homeApp, StringComparison.Ordinal) ||
                string.Equals(path, baseApp, StringComparison.Ordinal),
            ProtocolRegistrar = _ => { },
            ProcessStarter = info =>
            {
                startInfos.Add(info);
                return process;
            },
        };
        var context = Context(out _, out _);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(homeApp, startInfos[0].FileName);
    }

    [Fact]
    public async Task App_Resolver_PrefersPlatformNativeExecutableWhenBothExist()
    {
        var exePath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app.exe");
        var barePath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var expectedPath = OperatingSystem.IsWindows() ? exePath : barePath;

        var startInfos = new List<ProcessStartInfo>();
        var process = new FakeAppProcess { ExitCode = 0 };
        var command = new AppCommand
        {
            FileExistsProbe = path =>
                string.Equals(path, exePath, StringComparison.Ordinal) ||
                string.Equals(path, barePath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => { },
            ProcessStarter = info =>
            {
                startInfos.Add(info);
                return process;
            },
        };
        var context = Context(out _, out _);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(expectedPath, startInfos[0].FileName);
    }

    [Fact]
    public async Task App_Resolver_FallsBackToPlatformDefaultDir()
    {
        var previousHome = Environment.GetEnvironmentVariable("OLLAMAROUTER_HOME");
        var hadHome = previousHome is not null;
        Environment.SetEnvironmentVariable("OLLAMAROUTER_HOME", null);
        try
        {
            var defaultDir = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OllamaRouter")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollamarouter");
            var defaultApp = Path.Combine(defaultDir, "ollamarouter-app");

            var startInfos = new List<ProcessStartInfo>();
            var process = new FakeAppProcess { ExitCode = 0 };
            var command = new AppCommand
            {
                FileExistsProbe = path => string.Equals(path, defaultApp, StringComparison.Ordinal),
                ProtocolRegistrar = _ => { },
                ProcessStarter = info =>
                {
                    startInfos.Add(info);
                    return process;
                },
            };
            var context = Context(out _, out _);

            var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

            Assert.Equal(0, exit);
            Assert.Equal(defaultApp, startInfos[0].FileName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OLLAMAROUTER_HOME", hadHome ? previousHome : null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildUnixDetachedStartInfo_BindsStdioToDevNullAndPreservesArgs(bool wizardMode)
    {
        var source = new ProcessStartInfo("/opt/ollamarouter/ollamarouter-app")
        {
            WorkingDirectory = "/opt/ollamarouter",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var unixInfo = DesktopAppLauncher.BuildUnixDetachedStartInfo(source, wizardMode);

        Assert.Equal("/bin/sh", unixInfo.FileName);
        Assert.Equal("/opt/ollamarouter", unixInfo.WorkingDirectory);
        Assert.False(unixInfo.UseShellExecute);
        Assert.True(unixInfo.CreateNoWindow);
        string[] expectedArgs = wizardMode
            ? ["-c", "exec \"$@\" </dev/null >/dev/null 2>&1", "_", "/opt/ollamarouter/ollamarouter-app", "--wizard"]
            : ["-c", "exec \"$@\" </dev/null >/dev/null 2>&1", "_", "/opt/ollamarouter/ollamarouter-app"];
        Assert.Equal(expectedArgs, unixInfo.ArgumentList);
    }

    // ------------------------------------------------------------------
    //  WizardCommand
    // ------------------------------------------------------------------

    [Fact]
    public async Task Wizard_NoFlags_LaunchesWizardDetached_Returns0()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var (command, startInfos, process) = BuildWizardCommand(appPath);
        var context = Context(out var output, out var error);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error.ToString());
        Assert.False(process.Waited);
        Assert.True(process.Disposed);
        Assert.Single(startInfos);

        var info = startInfos[0];
        Assert.Equal(appPath, info.FileName);
        Assert.Equal("--wizard", info.Arguments);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(Path.GetDirectoryName(appPath), info.WorkingDirectory);
        Assert.Contains("Setup wizard launched", output.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Wizard_Wait_AwaitsExit_PropagatesExitCode_DisposesHandle(int childExit)
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var (command, startInfos, process) = BuildWizardCommand(appPath, exitCode: childExit);
        var context = Context(out var output, out var error);

        var exit = await command.ExecuteAsync(context, ["--wait"], CancellationToken.None);

        Assert.Equal(childExit, exit);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Equal(string.Empty, error.ToString());
        Assert.True(process.Waited);
        Assert.True(process.Disposed);
        Assert.Equal("--wizard", startInfos[0].Arguments);
    }

    [Fact]
    public async Task Wizard_Wait_CanceledDuringWait_PropagatesCancellationAndDisposesHandle()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        using var cts = new CancellationTokenSource();
        var process = new FakeAppProcess
        {
            ExitCode = 0,
            WaitHandler = token =>
            {
                cts.Cancel();
                return Task.FromCanceled(token);
            },
        };
        var command = new WizardCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => { },
            ProcessStarter = _ => process,
        };
        var context = Context(out _, out _);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => command.ExecuteAsync(context, ["--wait"], cts.Token));

        Assert.True(process.Waited);
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task Wizard_Wait_PreCanceled_ThrowsBeforeRegisteringOrSpawning()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var registered = false;
        var started = false;
        var command = new WizardCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => registered = true,
            ProcessStarter = _ =>
            {
                started = true;
                return new FakeAppProcess();
            },
        };
        var context = Context(out _, out _);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => command.ExecuteAsync(context, ["--wait"], cts.Token));

        Assert.False(registered);
        Assert.False(started);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--wizard")]
    public async Task Wizard_UnknownFlag_Exit2WithUsage_DoesNotLaunch(string arg)
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var (command, startInfos, _) = BuildWizardCommand(appPath);
        var context = Context(out _, out var error);

        var exit = await command.ExecuteAsync(context, [arg], CancellationToken.None);

        Assert.Equal(2, exit);
        Assert.Empty(startInfos);
        Assert.Contains("usage: ollamarouter wizard [--wait]", error.ToString());
    }

    [Fact]
    public async Task Wizard_RegistersProtocolHandlerBeforeLaunch()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var events = new List<string>();
        var registeredPaths = new List<string>();
        var process = new FakeAppProcess { ExitCode = 0 };
        var command = new WizardCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = path =>
            {
                events.Add("register");
                registeredPaths.Add(path);
            },
            ProcessStarter = _ =>
            {
                events.Add("start");
                return process;
            },
        };
        var context = Context(out _, out _);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal([appPath], registeredPaths);
        Assert.Equal(["register", "start"], events);
    }

    [Fact]
    public async Task Wizard_RegistrarThrows_StillLaunches()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var process = new FakeAppProcess { ExitCode = 0 };
        var command = new WizardCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => throw new InvalidOperationException("registration failed"),
            ProcessStarter = _ => process,
        };
        var context = Context(out var output, out _);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(process.Disposed);
        Assert.Contains("Setup wizard launched", output.ToString());
    }

    [Fact]
    public async Task Wizard_AppNotFound_Exit1ListsProbedPaths()
    {
        var command = new WizardCommand
        {
            FileExistsProbe = _ => false,
        };
        var context = Context(out _, out var error);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(1, exit);
        var text = error.ToString();
        Assert.Contains("error: could not find the ollamarouter-app executable.", text);
        Assert.Contains("probed the following locations:", text);
        Assert.Contains(Path.Combine(AppContext.BaseDirectory, "ollamarouter-app"), text);
        Assert.Contains("OLLAMAROUTER_HOME", text);
    }

    [Fact]
    public async Task Wizard_ProcessStarterThrows_Exit1WithErrorMessage()
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "ollamarouter-app");
        var command = new WizardCommand
        {
            FileExistsProbe = path => string.Equals(path, appPath, StringComparison.Ordinal),
            ProtocolRegistrar = _ => { },
            ProcessStarter = _ => throw new InvalidOperationException("boom"),
        };
        var context = Context(out _, out var error);

        var exit = await command.ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Contains("error: failed to launch the setup wizard: boom", error.ToString());
    }

    // ------------------------------------------------------------------
    //  Dispatcher & Help coverage
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("app", "usage: ollamarouter app")]
    [InlineData("APP", "usage: ollamarouter app")]
    [InlineData("wizard", "usage: ollamarouter wizard [--wait]")]
    [InlineData("WIZARD", "usage: ollamarouter wizard [--wait]")]
    public async Task Dispatcher_RoutesAppAndWizardCaseInsensitively(string verb, string expectedUsage)
    {
        var context = Context(out _, out var error);

        var exit = await CliDispatcher.DispatchAsync([verb, "--bogus"], context, () => false, CancellationToken.None);

        Assert.Equal(2, exit);
        Assert.Contains(expectedUsage, error.ToString());
    }

    [Fact]
    public async Task Help_ContainsAppAndWizard()
    {
        var context = Context(out var output, out _);

        var exit = await new HelpCommand().ExecuteAsync(context, [], CancellationToken.None);

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains("  app ", text);
        Assert.Contains("  wizard [--wait]", text);
        Assert.Contains("OLLAMAROUTER_HOME", text);
    }

    /// <summary>A self-deleting temp dir installed as <c>OLLAMAROUTER_HOME</c> (restored on dispose).</summary>
    private sealed class TempHome : IAsyncDisposable
    {
        private readonly string? _previous;
        private readonly bool _wasSet;

        public TempHome()
        {
            Path = Directory.CreateTempSubdirectory("ollamarouter-apphome-").FullName;
            _previous = Environment.GetEnvironmentVariable("OLLAMAROUTER_HOME");
            _wasSet = _previous is not null;
            Environment.SetEnvironmentVariable("OLLAMAROUTER_HOME", Path);
        }

        public string Path { get; }

        public ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable("OLLAMAROUTER_HOME", _wasSet ? _previous : null);
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }

            return ValueTask.CompletedTask;
        }
    }
}
