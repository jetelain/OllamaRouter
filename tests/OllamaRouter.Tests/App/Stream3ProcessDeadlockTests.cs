using System.Diagnostics;
using System.Reflection;
using OllamaRouter.App;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 3 (W1) — reproduces the stdout/stderr pipe deadlock in
/// <see cref="LocalOllamaConfigurator"/>'s <c>DefaultScriptRunnerCore</c>: it awaits
/// <c>WaitForExitAsync</c> BEFORE draining redirected stdout/stderr, so a child writing
/// more than the OS pipe buffer blocks forever waiting for the parent to read.
/// </summary>
[Collection("ProcessSpawning")]
public sealed class Stream3ProcessDeadlockTests
{
    private static readonly MethodInfo DefaultScriptRunnerCoreMethod =
        typeof(LocalOllamaConfigurator).GetMethod(
            "DefaultScriptRunnerCore",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("LocalOllamaConfigurator.DefaultScriptRunnerCore not found.");

    private static Task<ProcessRunResult> InvokeDefaultScriptRunnerCore(
        ProcessStartInfo startInfo,
        CancellationToken ct) =>
        (Task<ProcessRunResult>)DefaultScriptRunnerCoreMethod.Invoke(null, [startInfo, ct])!;

    private static ProcessStartInfo BuildLargeOutputStartInfo(bool stderr, int bytes = 200_000)
    {
        var writer = stderr ? "[Console]::Error.Write" : "[Console]::Out.Write";
        var command = $"{writer}('x' * {bytes})";
        return new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -Command \"{command}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
    }

    [Fact]
    public async Task Stream3_W1_DefaultScriptRunnerCore_LargeStdOut_DoesNotDeadlock()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var startInfo = BuildLargeOutputStartInfo(stderr: false, bytes: 200_000);

        ProcessRunResult result;
        try
        {
            result = await InvokeDefaultScriptRunnerCore(startInfo, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("DefaultScriptRunnerCore deadlocked on >128 KB stdout before the 5 s timeout.");
            return;
        }

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(500, result.OutputTail.Length);
        Assert.All(result.OutputTail, c => Assert.Equal('x', c));
    }

    [Fact]
    public async Task Stream3_W1_DefaultScriptRunnerCore_LargeStdErr_DoesNotDeadlock()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var startInfo = BuildLargeOutputStartInfo(stderr: true, bytes: 200_000);

        ProcessRunResult result;
        try
        {
            result = await InvokeDefaultScriptRunnerCore(startInfo, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("DefaultScriptRunnerCore deadlocked on >128 KB stderr before the 5 s timeout.");
            return;
        }

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(500, result.ErrorTail.Length);
        Assert.All(result.ErrorTail, c => Assert.Equal('x', c));
    }
}
