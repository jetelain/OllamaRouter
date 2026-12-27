using System.Diagnostics;

namespace OllamaRouter.Cli.Commands;

/// <summary>
/// The <c>wizard</c> command: <c>ollamarouter wizard [--wait]</c>. Launches the desktop app in
/// Setup Wizard mode (<c>ollamarouter-app --wizard</c>), detached by default; <c>--wait</c>
/// waits for exit and propagates the child's exit code.
/// </summary>
internal sealed class WizardCommand : IRouterCommand
{
    /// <inheritdoc />
    public string Name => "wizard";

    /// <inheritdoc />
    public IReadOnlyList<string> Aliases => [];

    /// <inheritdoc />
    public string Description => "Launch the Setup Wizard (detached by default).";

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
            if (arg is "--wait")
            {
                wait = true;
            }
            else
            {
                context.Error.WriteLine("usage: ollamarouter wizard [--wait]");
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
