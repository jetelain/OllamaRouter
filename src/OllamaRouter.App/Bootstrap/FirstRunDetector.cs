namespace OllamaRouter.App.Bootstrap;

/// <summary>
/// The first-run / fresh-install heuristic that auto-opens the Setup Wizard (task #103, spec
/// §3.3). The daemon runs with its executable directory as content root and the app + server
/// ship side by side, so "no <c>config/config.json</c> in any config root" == fresh install
/// (nothing has been configured yet). The roots are probed in the daemon-launcher order:
/// <c>$OLLAMAROUTER_HOME</c> → <see cref="AppContext.BaseDirectory"/> → platform default
/// install dir.
/// </summary>
internal static class FirstRunDetector
{
    /// <summary>The environment variable that overrides the config root (probe #1).</summary>
    internal const string HomeEnvironmentVariable = "OLLAMAROUTER_HOME";

    /// <summary>The user-config file, relative to each config root.</summary>
    internal static readonly string ConfigFileRelativePath = Path.Combine("config", "config.json");

    /// <summary>
    /// Whether the Setup Wizard should open automatically: <c>true</c> when
    /// <c>config/config.json</c> is absent from EVERY probed root (fresh install), <c>false</c>
    /// as soon as it exists in ANY of them (already configured).
    /// </summary>
    public static bool NeedsSetupWizard() => Probe(DefaultRoots());

    /// <summary>
    /// Probes an explicit set of config roots (test seam: deterministic temp dirs — no env
    /// mutation, no real install-dir leakage). Returns <c>true</c> (needs wizard) only when
    /// <c>config/config.json</c> is found in NONE of the roots.
    /// </summary>
    internal static bool Probe(IEnumerable<string>? roots)
    {
        if (roots is null)
        {
            return true;
        }

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            try
            {
                if (File.Exists(Path.Combine(root, ConfigFileRelativePath)))
                {
                    return false; // a configured install exists — not a first run
                }
            }
            catch (Exception)
            {
                // An unreadable root is treated as "no config here" (the next root still counts).
            }
        }

        return true; // no config.json in any root — fresh install
    }

    /// <summary>
    /// The canonical user-config path the Setup Wizard persists its completion scaffold to
    /// (task #208): <see cref="AppContext.BaseDirectory"/> is probe root #2, so a scaffold here
    /// makes <see cref="NeedsSetupWizard"/> resolve to <c>false</c> on the next launch
    /// regardless of the env/platform roots.
    /// </summary>
    internal static string DefaultConfigFilePath() => Path.Combine(AppContext.BaseDirectory, ConfigFileRelativePath);

    /// <summary>
    /// Writes the wizard-completion scaffold (<c>{}</c>) at <paramref name="configFilePath"/>
    /// ONLY when the file is absent (task #208): atomic temp-file + create-if-absent move, so a
    /// concurrent daemon write always wins and the daemon stays the sole mutator of later
    /// config changes. Returns <c>true</c> when the scaffold was written, <c>false</c> when the
    /// file already existed or any I/O failure occurred. NEVER throws — a scaffold failure must
    /// not block the wizard's exit signal.
    /// </summary>
    internal static bool TryWriteCompletionScaffold(string configFilePath)
    {
        try
        {
            if (File.Exists(configFilePath))
            {
                return false; // already configured — never overwrite a real config
            }

            var directory = Path.GetDirectoryName(configFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = configFilePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tempPath, "{}");
                File.Move(tempPath, configFilePath, overwrite: false);
                return true;
            }
            catch (IOException)
            {
                // A concurrent writer (e.g. the daemon) created the destination first: its
                // content wins. Clean up the temp file on a best-effort basis.
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup only.
                }

                return false;
            }
        }
        catch (Exception)
        {
            // Unwritable path (e.g. the parent is a regular file): never throw.
            return false;
        }
    }

    private static IEnumerable<string> DefaultRoots()
    {
        var home = Environment.GetEnvironmentVariable(HomeEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(home))
        {
            yield return home;
        }

        yield return AppContext.BaseDirectory;
        yield return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OllamaRouter")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollamarouter");
    }
}
