using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace OllamaRouter.Tests.Logging;

/// <summary>
/// Hermetic integration tests for Serilog.AspNetCore 11.0.1 + Serilog 4.4.2 +
/// Serilog.Sinks.File 8.0.0 mirroring the server's <c>Program.cs</c> registration.
/// Never touches the process-wide static <c>Serilog.Log.Logger</c>.
/// </summary>
public sealed class SerilogAspNetCoreIntegrationTests
{
    private const string OutputTemplate =
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    [Fact]
    public async Task AddSerilog_MirrorsProgramCsConfiguration_FiltersAndWritesDatedFile()
    {
        var tempDir = Directory.CreateTempSubdirectory("ollamarouter-serilog-").FullName;
        var baseLogPath = Path.Combine(tempDir, "ollamarouter-.log");
        var datedLogPath = Path.Combine(
            tempDir,
            $"ollamarouter-{DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = tempDir,
            });
            builder.Services.AddSerilog((services, lc) =>
            {
                lc.MinimumLevel.Warning()
                    .MinimumLevel.Override("OllamaRouter", LogEventLevel.Information)
                    .ReadFrom.Services(services)
                    .Enrich.FromLogContext()
                    .WriteTo.File(
                        path: baseLogPath,
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 31,
                        shared: true,
                        outputTemplate: OutputTemplate);
            });

            await using (var app = builder.Build())
            {
                var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
                loggerFactory.CreateLogger("OllamaRouter.Startup").LogInformation("router-info-visible");
                loggerFactory.CreateLogger("ThirdParty.Noise").LogInformation("third-party-info-filtered");
                loggerFactory.CreateLogger("ThirdParty.Noise").LogWarning("third-party-warn-visible");
            }

            Assert.True(File.Exists(datedLogPath), $"Expected rolling log file at {datedLogPath}");
            var lines = await File.ReadAllLinesAsync(datedLogPath);

            Assert.Contains(lines, l =>
                l.Contains(" INF] OllamaRouter.Startup: router-info-visible", StringComparison.Ordinal));
            Assert.Contains(lines, l =>
                l.Contains(" WRN] ThirdParty.Noise: third-party-warn-visible", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l =>
                l.Contains("third-party-info-filtered", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { /* best-effort temp cleanup */ }
        }
    }

    [Fact]
    public async Task SharedFileSink_TwoIndependentLoggers_WriteConcurrentlyWithoutIoException()
    {
        var tempDir = Directory.CreateTempSubdirectory("ollamarouter-serilog-shared-").FullName;
        var baseLogPath = Path.Combine(tempDir, "shared-.log");
        var datedLogPath = Path.Combine(
            tempDir,
            $"shared-{DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

        try
        {
            using var loggerA = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    path: baseLogPath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 31,
                    shared: true,
                    outputTemplate: OutputTemplate)
                .CreateLogger();

            using var loggerB = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    path: baseLogPath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 31,
                    shared: true,
                    outputTemplate: OutputTemplate)
                .CreateLogger();

            await Task.WhenAll(
                Task.Run(() =>
                {
                    for (var i = 0; i < 20; i++)
                    {
                        loggerA.Information("writer-A-{Index}", i);
                    }
                }),
                Task.Run(() =>
                {
                    for (var i = 0; i < 20; i++)
                    {
                        loggerB.Information("writer-B-{Index}", i);
                    }
                }));

            loggerA.Dispose();
            loggerB.Dispose();

            Assert.True(File.Exists(datedLogPath), $"Expected shared log file at {datedLogPath}");
            var content = await File.ReadAllTextAsync(datedLogPath);
            for (var i = 0; i < 20; i++)
            {
                Assert.Contains($"writer-A-{i}", content, StringComparison.Ordinal);
                Assert.Contains($"writer-B-{i}", content, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { /* best-effort temp cleanup */ }
        }
    }
}
