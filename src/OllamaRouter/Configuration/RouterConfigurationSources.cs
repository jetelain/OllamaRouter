using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging;

namespace OllamaRouter.Configuration;

/// <summary>
/// Load status of the optional user-owned configuration layer
/// (<c>config/config.json</c> next to the executable / content root).
/// </summary>
internal enum UserConfigLoadStatus
{
    /// <summary>
    /// The user configuration file does not exist. This is a valid, silent state:
    /// factory defaults from <c>appsettings.json</c> are in effect. An <c>Optional</c> provider
    /// IS still registered (task #19) so that a file created later by the Setup API
    /// (<c>PUT /api/router/config</c>, <c>POST/PUT/DELETE /api/router/targets</c>) or by hand is
    /// picked up by the next <c>IConfiguration.Reload()</c> / file-watch trigger.
    /// </summary>
    Absent = 0,

    /// <summary>
    /// The user configuration file was loaded and its provider registered (or was already
    /// registered, in which case registration is a no-op).
    /// </summary>
    Loaded = 1,

    /// <summary>
    /// The user configuration file exists but contains invalid JSON. The file was ignored
    /// (fail-open): no provider is registered, factory defaults are in effect, and no
    /// exception escapes to the host.
    /// </summary>
    InvalidJson = 2
}

/// <summary>
/// Wires the optional, user-owned configuration layer (<c>config/config.json</c> in the content
/// root, i.e. next to the executable) on top of the read-only factory <c>appsettings.json</c>
/// defaults.
/// <para>
/// Fail-open by design: the user file is pre-validated with the very same parser as the JSON
/// configuration provider (<see cref="JsonConfigurationProvider"/>, via
/// <see cref="JsonConfigurationExtensions.AddJsonStream(IConfigurationBuilder, Stream)"/>)
/// <b>before</b> its <see cref="JsonConfigurationSource" /> is registered. Without this guard, an
/// invalid user file would make the provider throw out of
/// <c>ConfigurationBuilder.Build()</c> and brick startup. An invalid file is therefore simply
/// ignored with a prominent error; a botched hand-edit or a truncated write must never take the
/// router down. Invalid edits made while the application is running are logged and the
/// reload failure is swallowed (see <see cref="JsonConfigurationSource.OnLoadException"/>).
/// </para>
/// <para>
/// Effective precedence after wiring:
/// <c>appsettings.json</c> &lt; <c>config/config.json</c> &lt; user secrets &lt; environment
/// variables &lt; command-line arguments (the user source is repositioned immediately after the
/// <c>appsettings.{Environment}.json</c> anchor; if no such anchor exists, e.g. in unit tests
/// or non-Web hosts, it is left appended last).
/// </para>
/// </summary>
internal static class RouterConfigurationSources
{
    private const string UserConfigDirectoryName = "config";
    private const string UserConfigFileName = "config.json";
    private const string AppsettingsFileName = "appsettings.json";
    private const string AppsettingsEnvironmentFileNameFormat = "appsettings.{0}.json";

    private const string PathPlaceholder = "{Path}";
    private const string InvalidJsonMessageTemplate =
        "OllamaRouter user configuration file {Path} contains invalid JSON and was IGNORED (fail-open): " +
        "factory defaults from appsettings.json are in effect. Fix or delete the file to apply user settings.";
    private const string ReloadFailedMessageTemplate =
        "OllamaRouter user configuration file {Path} could not be reloaded; " +
        "previous valid settings remain in effect until the file is fixed.";
    private const string AbsentMessageTemplate =
        "User configuration file {Path} not found; factory defaults from appsettings.json are in effect.";
    private const string LoadedMessageTemplate =
        "Loaded user configuration from {Path}; user values override factory appsettings.json defaults.";

    /// <summary>
    /// Synthetic configuration key emitted by <see cref="UserJsonConfigurationProvider"/> when
    /// the user configuration file explicitly declares an <c>OllamaRouter:Targets</c> JSON array
    /// (including an empty array <c>[]</c>), so options post-configuration can prevent lower-priority
    /// factory <c>appsettings.json</c> targets from resurrecting past the user array length.
    /// </summary>
    internal const string UserTargetsCountKey = "OllamaRouter:__UserTargetsCount";

    /// <summary>
    /// Relative path of the user configuration file inside the content root
    /// (<c>config/config.json</c>), using OS-specific directory separators.
    /// </summary>
    internal static readonly string UserConfigRelativePath = Path.Combine(UserConfigDirectoryName, UserConfigFileName);

    /// <summary>
    /// Returns the absolute path of the user configuration file for a given content root.
    /// </summary>
    public static string GetFullPath(string contentRootPath) => Path.Combine(contentRootPath, UserConfigRelativePath);

    /// <summary>
    /// Registers the optional user configuration layer on the given configuration builder,
    /// positioning its provider immediately after the <c>appsettings.{environment}.json</c>
    /// source (or after <c>appsettings.json</c> when <paramref name="environment" /> is null).
    /// </summary>
    /// <param name="configuration">The configuration builder to extend (mutated in place).</param>
    /// <param name="contentRootPath">The content root (next to the executable in production).</param>
    /// <param name="environment">
    /// Optional environment name used to locate the <c>appsettings.{environment}.json</c> anchor
    /// source; null/empty falls back to <c>appsettings.json</c>.
    /// </param>
    /// <param name="logger">
    /// Optional logger. When supplied, <c>Loaded</c>/<c>Absent</c>/<c>InvalidJson</c> outcomes
    /// are logged; when null, only failures are surfaced (via
    /// <see cref="Console.Error" />), because pre-<c>Build()</c> there is no application logger yet.
    /// </param>
    /// <param name="loggerAccessor">
    /// Optional deferred logger accessor used during hot-reload callbacks when an application logger
    /// becomes available after host startup.
    /// </param>
    /// <returns>The <see cref="UserConfigLoadStatus" /> of the user configuration file.</returns>
    public static UserConfigLoadStatus AddUserConfiguration(
        IConfigurationBuilder configuration,
        string contentRootPath,
        string? environment = null,
        ILogger? logger = null,
        Func<ILogger?>? loggerAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrEmpty(contentRootPath);

        var fullPath = GetFullPath(contentRootPath);

        // Idempotency: a source for the same relative path (case-insensitive) was already registered.
        if (configuration.Sources.Any(s => s is JsonConfigurationSource { Path: var p } &&
            string.Equals(p, UserConfigRelativePath, StringComparison.OrdinalIgnoreCase)))
        {
            return UserConfigLoadStatus.Loaded;
        }

        // Fail-open pre-validation (unchanged from the original behavior): a PRESENT-but-invalid
        // user file must never throw out of Build() — it is ignored with a prominent error and
        // NO provider is registered for it.
        var present = File.Exists(fullPath);
        if (present && !IsLoadable(fullPath))
        {
            ReportFailure(InvalidJsonMessageTemplate, fullPath, logger, loggerAccessor);
            return UserConfigLoadStatus.InvalidJson;
        }

        // Register the source ALWAYS (task #19), even when the file is absent at startup:
        // with Optional = true an absent file contributes no values (behavior-neutral for
        // existing hosts), while a file created later by the Setup API (first write on a fresh
        // install) is picked up by the post-write IConfiguration.Reload() / the file watcher,
        // so a no-file-at-startup install reaches the steady state "file is the source of truth".
        // Register with a path relative to the builder's base path — the same semantics as
        // AddJsonFile("appsettings.json", ...): in a Web host the base path is the content root,
        // so the provider resolves "config/config.json" next to the executable. (Unit tests
        // must therefore SetBasePath to their isolated content root, as Web hosts do.)
        var source = new UserJsonConfigurationSource
        {
            Path = UserConfigRelativePath,
            Optional = true,
            ReloadOnChange = true,
            // An invalid hot edit must not crash the process, but must never be silent either:
            // the provider retains its previous valid data on a failed reload, and we log the error prominently.
            OnLoadException = context =>
            {
                context.Ignore = true;
                ReportFailure(ReloadFailedMessageTemplate, fullPath, logger, loggerAccessor, context.Exception);
            }
        };
        AddOrInsertAfterAppsettingsAnchor(configuration, source, environment);

        if (!present)
        {
            logger?.LogInformation(AbsentMessageTemplate, fullPath);
            return UserConfigLoadStatus.Absent;
        }

        logger?.LogInformation(LoadedMessageTemplate, fullPath);
        return UserConfigLoadStatus.Loaded;
    }

    /// <summary>
    /// Parses the file with the exact parser used by <see cref="JsonConfigurationProvider"/> so that
    /// anything accepted here can safely be handed to <c>Build()</c> (including non-object roots and
    /// case-insensitive duplicate keys, which plain <see cref="JsonDocument"/> parsing would accept).
    /// </summary>
    private static bool IsLoadable(string fullPath)
    {
        try
        {
            using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            new ConfigurationBuilder().AddJsonStream(fileStream).Build();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ReportFailure(
        string messageTemplate,
        string fullPath,
        ILogger? logger,
        Func<ILogger?>? loggerAccessor = null,
        Exception? exception = null)
    {
        var effectiveLogger = loggerAccessor?.Invoke() ?? logger;
        if (effectiveLogger is not null)
        {
            // The templates are compile-time constants.
#pragma warning disable CA2254
            effectiveLogger.LogError(exception, messageTemplate, fullPath);
#pragma warning restore CA2254
            return;
        }

        // No application logger available (pre-Build() startup path, or Serilog not yet configured):
        // surface prominently on stderr so a corrupt user file is always visible.
        Console.Error.WriteLine(messageTemplate.Replace(PathPlaceholder, fullPath));
        if (exception is not null)
        {
            Console.Error.WriteLine(exception.Message);
        }
    }

    private static void AddOrInsertAfterAppsettingsAnchor(
        IConfigurationBuilder configuration,
        IConfigurationSource source,
        string? environment)
    {
        var sources = configuration.Sources;
        // Prefer the environment-specific file (loaded after the base file); fall back to the base file.
        string[] anchorNames = string.IsNullOrEmpty(environment)
            ? [AppsettingsFileName]
            : [string.Format(AppsettingsEnvironmentFileNameFormat, environment), AppsettingsFileName];

        foreach (var anchorName in anchorNames)
        {
            for (var i = 0; i < sources.Count; i++)
            {
                if (sources[i] is JsonConfigurationSource { Path: not null } jsonSource &&
                    string.Equals(Path.GetFileName(jsonSource.Path), anchorName, StringComparison.OrdinalIgnoreCase))
                {
                    sources.Insert(i + 1, source);
                    return;
                }
            }
        }

        // No anchor found (non-Web hosts / unit tests): append the user source last.
        sources.Add(source);
    }

    private sealed class UserJsonConfigurationSource : JsonConfigurationSource
    {
        public override IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            EnsureDefaults(builder);
            return new UserJsonConfigurationProvider(this);
        }
    }

    internal sealed class UserJsonConfigurationProvider(JsonConfigurationSource source) : JsonConfigurationProvider(source)
    {
        private readonly Lock _loadLock = new();

        public override void Load(Stream stream)
        {
            // Intercept load failures here before FileConfigurationProvider.Load(reload: true)
            // can clear Data prior to invoking Source.OnLoadException. When OnLoadException ignores
            // the error, returning normally preserves the previous valid settings with no race window.
            Exception? loadFailure = null;
            lock (_loadLock)
            {
                try
                {
                    using var buffer = new MemoryStream();
                    stream.CopyTo(buffer);
                    var bytes = buffer.ToArray();
                    var targetsCount = TryReadUserTargetsCount(bytes);

                    buffer.Position = 0;
                    base.Load(buffer);

                    if (targetsCount.HasValue)
                    {
                        Data[UserTargetsCountKey] = targetsCount.Value.ToString(CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception ex) when (ex is JsonException or FormatException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    loadFailure = ex;
                }
            }

            if (loadFailure is not null)
            {
                if (Source.OnLoadException is not null)
                {
                    var context = new FileLoadExceptionContext
                    {
                        Provider = this,
                        Exception = loadFailure
                    };
                    Source.OnLoadException(context);
                    if (context.Ignore)
                    {
                        return;
                    }
                }

                ExceptionDispatchInfo.Capture(loadFailure).Throw();
            }
        }

        private static int? TryReadUserTargetsCount(byte[] bytes)
        {
            var span = bytes.AsMemory();
            if (span.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                span = span[3..];
            }

            try
            {
                using var document = JsonDocument.Parse(span, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                if (!TryGetPropertyIgnoreCase(document.RootElement, "OllamaRouter", out var section) ||
                    section.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                if (!TryGetPropertyIgnoreCase(section, "Targets", out var targets) ||
                    targets.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                return targets.GetArrayLength();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            foreach (var property in obj.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }
}
