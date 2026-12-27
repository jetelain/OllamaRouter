using System.Diagnostics;

namespace OllamaRouter.Cli.Commands;

/// <summary>
/// The <c>app</c> command: <c>ollamarouter app</c>. Launches the desktop application
/// (<c>ollamarouter-app</c>) detached without blocking the CLI.
/// </summary>
internal sealed class AppCommand : IRouterCommand
{
    /// <inheritdoc />
    public string Name => "app";

    /// <inheritdoc />
    public IReadOnlyList<string> Aliases => [];

    /// <inheritdoc />
    public string Description => "Launch the desktop application (detached).";

    /// <summary>Process-launch seam (tests: fake <see cref="IAppProcess"/>).</summary>
    internal Func<ProcessStartInfo, IAppProcess>? ProcessStarter { get; set; }

    /// <summary>File-exists seam (tests: point the resolver at temp dirs without env mutation).</summary>
    internal Func<string, bool>? FileExistsProbe { get; set; }

    /// <summary>
    /// Protocol-registration seam (tests: recording stub — production path registers the user-scoped
    /// <c>ollamarouter://</c> handler via <see cref="OllamaRouter.Client.Protocol.ProtocolRegistrationService.Register(string?)"/>;
    /// best-effort, never blocks the launch).
    /// </summary>
    internal Action<string>? ProtocolRegistrar { get; set; }

    /// <inheritdoc />
    public Task<int> ExecuteAsync(CliContext context, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count != 0)
        {
            context.Error.WriteLine("usage: ollamarouter app");
            return Task.FromResult(2);
        }

        return DesktopAppLauncher.LaunchAsync(
            context,
            wizardMode: false,
            wait: false,
            launchedMessage: "OllamaRouter app launched.",
            processDescription: "the desktop app",
            ProcessStarter,
            FileExistsProbe,
            ProtocolRegistrar,
            ct);
    }
}
