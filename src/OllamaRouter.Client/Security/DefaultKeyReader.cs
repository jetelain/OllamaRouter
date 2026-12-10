using Pmad.LocalApi.Security;

namespace OllamaRouter.Security;

/// <summary>
/// Canonical OllamaRouter factory for <see cref="IDefaultKeyReader"/> (task #115 — replaces
/// the in-tree DefaultKeyReader): pins OllamaRouter's directory/environment conventions
/// (app directory "OllamaRouter", Unix dot directory "ollamarouter", home env var
/// "OLLAMAROUTER_HOME"). One definition shared by the CLI, the desktop app, the daemon
/// launcher and the tests.
/// <para>
/// Task #208: candidates are assembled EXPLICITLY (via the public
/// <see cref="DefaultKeyReader(IReadOnlyList{string}, IKeyProtector?, string?)"/> constructor)
/// instead of <see cref="DefaultKeyReader.CreateForApp"/> so the portable/side-by-side key
/// <c>&lt;AppContext.BaseDirectory&gt;/config/default-key.dat</c> sits at the REQUIRED
/// precedence: explicit <c>configDirectory</c> → <c>$OLLAMAROUTER_HOME</c> →
/// <c>AppContext.BaseDirectory</c> → platform default. <c>CreateForApp</c>'s
/// <c>additionalCandidates</c> cannot express this — the package appends them AFTER the
/// platform default, so a stale <c>%LOCALAPPDATA%</c>/<c>~/.ollamarouter</c> key would shadow
/// a portable key in mixed installs. The precedence mirrors <c>OllamaRouterDaemonLauncher</c>
/// and <c>FirstRunDetector</c> (portable installs extract app + server side by side, and the
/// daemon writes <c>&lt;its content root&gt;/config/default-key.dat</c>).
/// </para>
/// </summary>
public static class OllamaRouterDefaultKeyReader
{
    /// <summary>The OllamaRouter home-directory environment variable (probe #2).</summary>
    internal const string HomeEnvironmentVariable = "OLLAMAROUTER_HOME";

    /// <summary>The app-directory name used for the Windows platform default.</summary>
    internal const string AppDirectoryName = "OllamaRouter";

    /// <summary>The Unix dot-directory name used for the Unix platform default.</summary>
    internal const string UnixDotDirectoryName = "ollamarouter";

    public static IDefaultKeyReader Create(
        string? configDirectory = null,
        IKeyProtector? protector = null,
        Func<string, string?>? environmentVariableAccessor = null)
        => Create(configDirectory, protector, environmentVariableAccessor, AppContext.BaseDirectory);

    /// <summary>
    /// Assembles the default-key candidate list and returns the reader.
    /// </summary>
    /// <param name="configDirectory">Optional explicit config directory (both
    /// <c>&lt;dir&gt;/default-key.dat</c> and <c>&lt;dir&gt;/config/default-key.dat</c> are probed).</param>
    /// <param name="protector">The key protector (null ⇒ the platform default).</param>
    /// <param name="environmentVariableAccessor">The environment accessor used for
    /// <c>$OLLAMAROUTER_HOME</c> (null ⇒ the real environment).</param>
    /// <param name="baseDirectory">The side-by-side install directory whose
    /// <c>config/default-key.dat</c> is probed (test seam: production passes
    /// <see cref="AppContext.BaseDirectory"/>).</param>
    internal static IDefaultKeyReader Create(
        string? configDirectory,
        IKeyProtector? protector,
        Func<string, string?>? environmentVariableAccessor,
        string baseDirectory,
        Func<string?>? platformDefaultPathProvider = null)
    {
        var accessor = environmentVariableAccessor ?? (name => Environment.GetEnvironmentVariable(name));
        var candidates = new List<string>();

        // 1. Explicit config directory (existing contract: both subpath layouts).
        if (!string.IsNullOrWhiteSpace(configDirectory))
        {
            var dir = configDirectory.Trim();
            candidates.Add(Path.Combine(dir, "default-key.dat"));
            candidates.Add(Path.Combine(dir, "config", "default-key.dat"));
        }

        // 2. $OLLAMAROUTER_HOME (daemon-launcher / FirstRunDetector precedence, probe #1).
        var home = accessor(HomeEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home.Trim(), "config", "default-key.dat"));
        }

        // 3. Portable / side-by-side install (task #208): the daemon launched by
        //    OllamaRouterDaemonLauncher writes <its content root>/config/default-key.dat.
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            candidates.Add(Path.Combine(baseDirectory.Trim(), "config", "default-key.dat"));
        }

        // 4. Platform default (mirrors CreateForApp's GetPlatformDefaultPath semantics —
        //    skipped when the folder path resolves empty).
        var platformDefault = (platformDefaultPathProvider ?? GetPlatformDefaultPath)();
        if (platformDefault is not null)
        {
            candidates.Add(platformDefault);
        }

        // The package constructor trims/filters whitespace candidates itself.
        return new DefaultKeyReader(candidates, protector);
    }

    private static string? GetPlatformDefaultPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var folderPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(folderPath)
                ? null
                : Path.Combine(folderPath, AppDirectoryName, "config", "default-key.dat");
        }

        var homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(homeFolder))
        {
            return null;
        }

        var dotDirectory = UnixDotDirectoryName.StartsWith('.') ? UnixDotDirectoryName : "." + UnixDotDirectoryName;
        return Path.Combine(homeFolder, dotDirectory, "config", "default-key.dat");
    }
}
