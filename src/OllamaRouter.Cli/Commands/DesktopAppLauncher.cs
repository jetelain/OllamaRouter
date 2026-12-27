using System.Diagnostics;
using OllamaRouter.Client.Process;
using OllamaRouter.Client.Protocol;
using SysProcess = System.Diagnostics.Process;

namespace OllamaRouter.Cli.Commands;

/// <summary>
/// A launched <c>ollamarouter-app</c> process abstraction (task #103) so CLI launch and
/// exit-wait logic is unit-testable without spawning a real process. The default implementation
/// wraps <see cref="SysProcess"/>; tests inject a fake.
/// </summary>
internal interface IAppProcess : IDisposable
{
    /// <summary>The child exit code (valid only after <see cref="WaitUntilExitedAsync"/> completes).</summary>
    int ExitCode { get; }

    /// <summary>Waits until the process has exited (no timeout — the app/wizard is interactive).</summary>
    Task WaitUntilExitedAsync(CancellationToken ct);
}

/// <summary>
/// Shared launcher for the <c>ollamarouter-app</c> desktop binary used by <c>app</c>,
/// <c>wizard</c>, and <c>setup</c>. Probes <c>$OLLAMAROUTER_HOME</c>,
/// <c>AppContext.BaseDirectory</c>, and the platform default install dir; best-effort registers
/// the <c>ollamarouter://</c> protocol handler; suppresses Windows standard-handle inheritance
/// when spawning detached children; and optionally waits to propagate the child's exit code.
/// </summary>
internal static class DesktopAppLauncher
{
    private static readonly string[] AppExecutableNames = OperatingSystem.IsWindows()
        ? ["ollamarouter-app.exe", "ollamarouter-app"]
        : ["ollamarouter-app", "ollamarouter-app.exe"];

    /// <summary>The candidate dirs in probe order: OLLAMAROUTER_HOME, base dir, platform default.</summary>
    internal static IEnumerable<string> CandidateDirs()
    {
        var home = Environment.GetEnvironmentVariable("OLLAMAROUTER_HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            yield return home;
        }

        yield return AppContext.BaseDirectory;

        var defaultRoot = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(defaultRoot))
        {
            yield return Path.Combine(defaultRoot, OperatingSystem.IsWindows() ? "OllamaRouter" : ".ollamarouter");
        }
    }

    /// <summary>Resolves the app executable across the candidate dirs (first existing file wins).</summary>
    internal static string? ResolveAppExecutable(
        Func<string, bool>? fileExistsProbe, out List<string> searchedLocations)
    {
        var exists = fileExistsProbe ?? File.Exists;
        var searched = new List<string>();
        foreach (var dir in CandidateDirs())
        {
            foreach (var name in AppExecutableNames)
            {
                var path = Path.Combine(dir, name);
                searched.Add(path);
                if (exists(path))
                {
                    searchedLocations = searched;
                    return path;
                }
            }
        }

        searchedLocations = searched;
        return null;
    }

    /// <summary>
    /// Resolves, registers the protocol handler for (best-effort), and launches
    /// <c>ollamarouter-app</c> either detached or waiting for exit.
    /// </summary>
    public static async Task<int> LaunchAsync(
        CliContext context,
        bool wizardMode,
        bool wait,
        string launchedMessage,
        string processDescription,
        Func<ProcessStartInfo, IAppProcess>? processStarter,
        Func<string, bool>? fileExistsProbe,
        Action<string>? protocolRegistrar,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var appPath = ResolveAppExecutable(fileExistsProbe, out var searchedLocations);
        if (appPath is null)
        {
            context.Error.WriteLine("error: could not find the ollamarouter-app executable.");
            context.Error.WriteLine("probed the following locations:");
            foreach (var probedPath in searchedLocations)
            {
                context.Error.WriteLine($"  {probedPath}");
            }

            context.Error.WriteLine(
                "install the desktop app, or set OLLAMAROUTER_HOME to the folder containing ollamarouter-app.");
            return 1;
        }

        // Best-effort: (re-)register the user-scoped ollamarouter:// protocol handler for the
        // resolved app executable (task #107) — a failure never blocks the launch.
        var registrar = protocolRegistrar ?? (path => ProtocolRegistrationService.Register(path));
        try
        {
            registrar(appPath);
        }
        catch
        {
            // Best-effort: silent, non-blocking by contract.
        }

        var startInfo = wizardMode
            ? new ProcessStartInfo(appPath, "--wizard")
            : new ProcessStartInfo(appPath);
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;

        var workingDir = Path.GetDirectoryName(appPath);
        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            startInfo.WorkingDirectory = workingDir;
        }

        var starter = processStarter ?? (info => DefaultStart(info, wizardMode, wait, processDescription));

        IAppProcess process;
        try
        {
            process = starter(startInfo);
        }
        catch (Exception ex)
        {
            context.Error.WriteLine($"error: failed to launch {processDescription}: {ex.Message}");
            return 1;
        }

        using (process)
        {
            if (!wait)
            {
                context.Output.WriteLine(launchedMessage);
                return 0;
            }

            await process.WaitUntilExitedAsync(ct).ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    /// <summary>
    /// Builds a Unix <c>/bin/sh</c> launcher invocation that binds stdin/stdout/stderr to
    /// <c>/dev/null</c> via <c>exec "$@"</c> so a detached desktop app neither holds the CLI's
    /// redirected pipes open nor receives <c>SIGPIPE</c> after the CLI exits. Uses
    /// <see cref="ProcessStartInfo.ArgumentList"/> to avoid shell-quoting injection.
    /// </summary>
    internal static ProcessStartInfo BuildUnixDetachedStartInfo(ProcessStartInfo info, bool wizardMode)
    {
        var unixInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = info.WorkingDirectory,
        };
        unixInfo.ArgumentList.Add("-c");
        unixInfo.ArgumentList.Add("exec \"$@\" </dev/null >/dev/null 2>&1");
        unixInfo.ArgumentList.Add("_");
        unixInfo.ArgumentList.Add(info.FileName);
        if (wizardMode)
        {
            unixInfo.ArgumentList.Add("--wizard");
        }

        return unixInfo;
    }

    private static IAppProcess DefaultStart(ProcessStartInfo info, bool wizardMode, bool wait, string processDescription)
    {
        if (wait)
        {
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;

            var process = new SysProcess { StartInfo = info };
            try
            {
                using var _ = WindowsProcessLauncher.SuppressStandardHandleInheritance();
                if (!process.Start())
                {
                    throw new InvalidOperationException($"failed to start {processDescription} process.");
                }
            }
            catch
            {
                process.Dispose();
                throw;
            }

            try
            {
                process.StandardInput.Close();
            }
            catch (Exception)
            {
                // Best-effort: a start that failed before pipes existed still reached this path.
            }

            _ = Task.Run(() => DrainStream(process.StandardOutput));
            _ = Task.Run(() => DrainStream(process.StandardError));
            return new ProcessAdapter(process);
        }

        if (OperatingSystem.IsWindows())
        {
            // Detached WinExe launch (matching OllamaProcessLauncher.StartOnWindows): keep
            // RedirectStandard* = false so exiting the CLI never breaks parent-owned pipes,
            // while suppressing std-handle inheritance so callers reach EOF on CLI exit.
            using var _ = WindowsProcessLauncher.SuppressStandardHandleInheritance();
            var process = SysProcess.Start(info)
                ?? throw new InvalidOperationException($"failed to start {processDescription} process.");
            return new ProcessAdapter(process);
        }

        var unixInfo = BuildUnixDetachedStartInfo(info, wizardMode);
        var unixProcess = SysProcess.Start(unixInfo)
            ?? throw new InvalidOperationException($"failed to start {processDescription} process.");
        return new ProcessAdapter(unixProcess);
    }

    private static void DrainStream(StreamReader reader)
    {
        try
        {
            var buffer = new char[4096];
            while (reader.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        }
        catch (Exception)
        {
            // Best-effort drain: the process handle can be released while draining.
        }
    }

    /// <summary>The default <see cref="IAppProcess"/> adapter over a real <see cref="SysProcess"/>.</summary>
    private sealed class ProcessAdapter : IAppProcess
    {
        private readonly SysProcess _process;

        public ProcessAdapter(SysProcess process) => _process = process;

        public int ExitCode => _process.ExitCode;

        public Task WaitUntilExitedAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

        public void Dispose() => _process.Dispose();
    }
}
