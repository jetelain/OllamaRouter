using System.Diagnostics;
using System.Reflection;
using Moq;
using OllamaRouter.Client;
using OllamaRouter.Client.Process;
using OllamaRouter.Endpoints.RouterApi.Info;

namespace OllamaRouter.Tests.Client;

[Collection("ProcessSpawning")]
public sealed class Stream2DaemonLauncherRegressionTests
{
    // ---- A14: OllamaRouterDaemonLauncher must implement IDisposable ----

    [Fact]
    public void A14_OllamaRouterDaemonLauncher_ImplementsIDisposable()
    {
        Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(OllamaRouterDaemonLauncher)));
    }

    private sealed class FakeDaemonProcess : OllamaRouterDaemonLauncher.RouterDaemonProcess
    {
        public int Id => 424242;
        public bool HasExited { get; private set; }
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }

        public void KillEntireProcessTree()
        {
            Killed = true;
            HasExited = true;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task A14_DisposeDuringStartAsync_KillsAndDisposesProcess_AndThrowsObjectDisposedException()
    {
        var tempDir = Directory.CreateTempSubdirectory("stream2-a14-").FullName;
        try
        {
            var exeName = OperatingSystem.IsWindows() ? "ollamarouter-server.exe" : "ollamarouter-server";
            File.WriteAllText(Path.Combine(tempDir, exeName), string.Empty);

            var calls = 0;
            var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var client = new Mock<IOllamaRouterApiClient>();
            client.Setup(c => c.GetInfoAsync(It.IsAny<CancellationToken>()))
                .Returns(async (CancellationToken ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        throw new HttpRequestException("not running");
                    }

                    probeEntered.TrySetResult();
                    await releaseProbe.Task.WaitAsync(ct);
                    return new RouterInfoResponse(
                        "1.0.0",
                        IsRouter: true,
                        new RouterFleetSummary(0, 0, false),
                        new RouterFeatures(false, false, false, false),
                        ProcessId: 424242);
                });

            var fakeProcess = new FakeDaemonProcess();
            var launcher = new OllamaRouterDaemonLauncher(client.Object, installDirectory: tempDir)
            {
                UseDefaultSearchRoots = false,
                ProcessStarter = _ => fakeProcess
            };

            var startTask = launcher.StartAsync();
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            launcher.Dispose();
            releaseProbe.TrySetResult();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => startTask);
            Assert.True(fakeProcess.Killed);
            Assert.True(fakeProcess.Disposed);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ---- A5: DefaultProcessStarter must drain stdout and stderr concurrently (no pipe deadlock) ----

    [Fact]
    public async Task A5_DefaultProcessStarter_LargeStdErrBeforeStdOutEof_DoesNotDeadlock()
    {
        var method = typeof(OllamaRouterDaemonLauncher).GetMethod(
            "DefaultProcessStarter",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"[Console]::Error.Write('E' * 262144); [Console]::Out.Write('O' * 256); exit 0\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
            : new ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = "-c \"head -c 262144 /dev/zero | tr '\\0' E >&2; echo OK\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

        var adapter = method!.Invoke(null, [startInfo]);
        Assert.NotNull(adapter);
        var processInterface = adapter!.GetType().GetInterface("RouterDaemonProcess");
        Assert.NotNull(processInterface);

        var id = (int)processInterface!.GetProperty("Id")!.GetValue(adapter)!;
        var kill = processInterface.GetMethod("KillEntireProcessTree")!;
        var dispose = processInterface.GetMethod("Dispose")!;

        using var osProcess = Process.GetProcessById(id);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var exitedInTime = true;
            try
            {
                await osProcess.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                exitedInTime = false;
            }

            Assert.True(
                exitedInTime,
                "Child process writing 256 KB to stderr deadlocked because stdout and stderr were not drained concurrently.");
        }
        finally
        {
            try
            {
                if (!osProcess.HasExited)
                {
                    kill.Invoke(adapter, null);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            dispose.Invoke(adapter, null);
        }
    }
}
