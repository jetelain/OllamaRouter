using System.Diagnostics;

namespace OllamaRouter.Cli.Commands;

/// <summary>
/// The <c>setup</c> command (task #103): <c>ollamarouter setup [--wizard] [--wait]</c>.
/// <para>
/// Per maintainer decision D1, <c>setup</c> ALWAYS launches <c>ollamarouter-app --wizard</c>;
/// <c>--wizard</c> is an accepted no-op marker and <c>--wait</c> waits for exit and propagates the
/// child's exit code (0 = finished, 1 = abandoned). The app executable is probed in order:
/// <c>$OLLAMAROUTER_HOME</c>, <c>AppContext.BaseDirectory</c> (side-by-side install), then the
/// platform default install dir. App not found ⇒ exit 1; unknown flag ⇒ exit 2.
/// </para>
/// </summary>
internal sealed class SetupCommand : IRouterCommand
{
    /// <inheritdoc />
    public string Name => "setup";

    /// <inheritdoc />
    public IReadOnlyList<string> Aliases => [];

    /// <inheritdoc />
    public string Description => "Launch the app in Setup Wizard mode.";

    /// <summary>Process-launch seam (tests: fake <see cref="IAppProcess"/>).</summary>
    internal Func<ProcessStartInfo, IAppProcess>? ProcessStarter { get; set; }

    /// <summary>File-exists seam (tests: point the resolver at temp dirs without env mutation).</summary>
    internal Func<string, bool>? FileExistsProbe { get; set; }

    /// <summary>
    /// Protocol-registration seam (tests: recording stub — production path registers the user-scoped
    /// <c>ollamarouter://</c> handler via <see cref="OllamaRouter.Client.Protocol.ProtocolRegistrationService.Register(string?)"/>;
    /// best-effort, never blocks the wizard).
    /// </summary>
    internal Action<string>? ProtocolRegistrar { get; set; }

    /// <inheritdoc />
    public Task<int> ExecuteAsync(CliContext context, IReadOnlyList<string> args, CancellationToken ct)
    {
        var wait = false;
        foreach (var arg in args)
        {
            if (arg is "--wizard")
            {
                // No-op marker (D1): the command always launches the app in wizard mode.
            }
            else if (arg is "--wait")
            {
                wait = true;
            }
            else
            {
                context.Error.WriteLine("usage: ollamarouter setup [--wizard] [--wait]");
                return Task.FromResult(2);
            }
        }

        return DesktopAppLauncher.LaunchAsync(
            context,
            wizardMode: true,
            wait,
            launchedMessage: "Setup wizard launched (use --wait to propagate its exit code).",
            processDescription: "the setup wizard",
            ProcessStarter,
            FileExistsProbe,
            ProtocolRegistrar,
            ct);
    }
}
