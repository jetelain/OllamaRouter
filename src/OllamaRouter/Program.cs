using System.Text;
using Microsoft.Extensions.Options;
using OllamaRouter.Configuration;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.ReverseProxy;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Process;
using Serilog;
using Serilog.Events;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch (IOException)
{
}

if (!Console.IsOutputRedirected && !Console.IsInputRedirected)
{
    try
    {
        Console.Title = "Ollama Router";
    }
    catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
    {
    }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = ResolveContentRootPath(args)
});

Microsoft.Extensions.Logging.ILogger? appLogger = null;

// User-owned configuration layer (config/config.json next to the executable), layered on top of
// the read-only factory appsettings.json. Must run before the OllamaRouter options read below.
// Fail-open: an invalid user file is reported and ignored, never prevents startup.
RouterConfigurationSources.AddUserConfiguration(
    builder.Configuration,
    builder.Environment.ContentRootPath,
    builder.Environment.EnvironmentName,
    logger: null,
    loggerAccessor: () => appLogger);

// Configure Serilog file & console logging
var rawLogsDir = builder.Configuration["Logging:LogsDirectory"] ?? "logs";
var logsDirectory = Path.IsPathRooted(rawLogsDir)
    ? rawLogsDir
    : Path.Combine(AppContext.BaseDirectory, rawLogsDir);
Directory.CreateDirectory(logsDirectory);
var logFilePath = Path.Combine(logsDirectory, "ollamarouter-.log");

builder.Services.AddSerilog((services, lc) =>
{
    lc.MinimumLevel.Warning()
      .MinimumLevel.Override("OllamaRouter", LogEventLevel.Information)
      .ReadFrom.Services(services)
      .Enrich.FromLogContext()
      .WriteTo.Console(restrictedToMinimumLevel: LogEventLevel.Fatal)
      .WriteTo.File(
          path: logFilePath,
          rollingInterval: RollingInterval.Day,
          retainedFileCountLimit: 31,
          shared: true,
          outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");

    ApplyLogLevelsFromConfiguration(lc, builder.Configuration);
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, OllamaRouterJsonSerializerContext.Default);
});

// Full service registration + request pipeline (YARP from the effective fleet target list, the
// routing middleware before UseRouting, hybrid endpoints, monitor endpoints, YARP catch-all).
// Options are configuration-driven: IOptionsMonitor re-binds on the reloadOnChange change token
// (config/config.json) and the normalizer re-applies the clamps on every rebind. The server is
// a PURE HEADLESS daemon (task #100): the live TUI ships with the CLI (ollamarouter monitor).
builder.Services.AddOllamaRouter(builder.Configuration);

var app = builder.Build();
appLogger = app.Logger;

// Startup-scoped options reads (fleet log line, DynamicContext startup logging, fleet targets,
// process launch, bind address, monitor URL) use the live monitor's CURRENT value; structural
// artifacts (YARP routes/clusters, bind address) are fixed for this process by design.
var ollamaOptions = app.Services.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>().CurrentValue;

// Effective fleet targets plus the Cloud pseudo-target (deduplicated, case-insensitively).
var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OllamaRouter.Startup");

// DynamicContext post-binding normalization with startup logging.
ollamaOptions.DynamicContext.Normalize(startupLogger);

var fleetTargets = OllamaRouterServiceCollectionExtensions.BuildFleetTargets(ollamaOptions, startupLogger);

// Startup fleet log line.
{
    startupLogger.LogInformation("Effective fleet targets: {Targets}", string.Join(", ", fleetTargets.Select(t => t.Value ?? "")));

    if (ollamaOptions.Targets.Count > 0)
    {
        startupLogger.LogInformation(
            "OllamaRouter:Targets is configured with {Count} fleet target(s); routing decisions use the two-stage hot-model affinity pipeline over the configured fleet (catalog presence + hardware suitability + calibrated scoring).", ollamaOptions.Targets.Count);
    }
}

// Ensure local Ollama is running (Windows and macOS only).
app.Services.GetRequiredService<IOllamaProcessLauncher>().EnsureRunning(ollamaOptions);

app.UseOllamaRouterPipeline();

// Startup banner once the server has started: the live TUI moved to the CLI (task #100), so
// the /monitor HTML link is replaced by the /monitor/api JSON endpoint + a CLI TUI hint.
app.Lifetime.ApplicationStarted.Register(() =>
{
    var monitorApiUrl = ollamaOptions.BindAddress.TrimEnd('/').Replace("+", "localhost") + "/monitor/api";
    Console.WriteLine("✅ Ollama Router is running");
    Console.WriteLine();
    Console.WriteLine($"📊 Monitor API available at: {monitorApiUrl}");
    Console.WriteLine("💻 Live activity monitor: ollamarouter monitor");
});

// Listen on the configured address (defaults to the standard Ollama port).
app.Run(ollamaOptions.BindAddress);

static string ResolveContentRootPath(string[] args)
{
    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];
        if (arg.StartsWith("--contentRoot=", StringComparison.OrdinalIgnoreCase))
        {
            var value = arg["--contentRoot=".Length..];
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        else if (string.Equals(arg, "--contentRoot", StringComparison.OrdinalIgnoreCase) &&
                 i + 1 < args.Length &&
                 !string.IsNullOrWhiteSpace(args[i + 1]))
        {
            return args[i + 1];
        }
    }

    var envRoot = Environment.GetEnvironmentVariable("ASPNETCORE_CONTENTROOT");
    if (!string.IsNullOrWhiteSpace(envRoot))
    {
        return envRoot;
    }

    envRoot = Environment.GetEnvironmentVariable("DOTNET_CONTENTROOT");
    if (!string.IsNullOrWhiteSpace(envRoot))
    {
        return envRoot;
    }

    return AppContext.BaseDirectory;
}

static void ApplyLogLevelsFromConfiguration(LoggerConfiguration lc, IConfiguration configuration)
{
    var logLevelSection = configuration.GetSection("Logging:LogLevel");
    foreach (var child in logLevelSection.GetChildren())
    {
        if (ParseLogLevel(child.Value) is { } level)
        {
            if (string.Equals(child.Key, "Default", StringComparison.OrdinalIgnoreCase))
            {
                lc.MinimumLevel.Is(level);
            }
            else
            {
                lc.MinimumLevel.Override(child.Key, level);
            }
        }
    }

    var serilogLevel = configuration["Serilog:MinimumLevel"];
    if (ParseLogLevel(serilogLevel) is { } sLevel)
    {
        lc.MinimumLevel.Is(sLevel);
    }
    foreach (var child in configuration.GetSection("Serilog:MinimumLevel:Override").GetChildren())
    {
        if (ParseLogLevel(child.Value) is { } sOverrideLevel)
        {
            lc.MinimumLevel.Override(child.Key, sOverrideLevel);
        }
    }
}

static LogEventLevel? ParseLogLevel(string? value) => value?.ToLowerInvariant() switch
{
    "trace" or "verbose" => LogEventLevel.Verbose,
    "debug" => LogEventLevel.Debug,
    "information" or "info" => LogEventLevel.Information,
    "warning" or "warn" => LogEventLevel.Warning,
    "error" => LogEventLevel.Error,
    "critical" or "fatal" => LogEventLevel.Fatal,
    _ => null
};

// Entry point exposed for integration tests (WebApplicationFactory).
public partial class Program;
