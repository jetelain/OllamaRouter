using System.Net;
using System.Text;
using OllamaRouter.Client.Process;

namespace OllamaRouter.Tests.Client;

// Uses only fake ProcessStarter / FakeRouterProcess — spawns no real OS processes,
// so intentionally stays OUT of [Collection("ProcessSpawning")].
public sealed class Stream5ADaemonLauncherRegressionTests : IDisposable
{
    private static readonly Uri BaseUrl = new("http://127.0.0.1:11434/");
    private static readonly string ExeSuffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;

    private readonly string _installDir;

    public Stream5ADaemonLauncherRegressionTests()
    {
        _installDir = Directory.CreateTempSubdirectory("stream5a-launcher-").FullName;
        File.WriteAllText(Path.Combine(_installDir, "ollamarouter-server" + ExeSuffix), string.Empty);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_installDir))
            {
                Directory.Delete(_installDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class ProbeHandler(Func<int, HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(Interlocked.Increment(ref _count), request);
    }

    private sealed class FakeRouterProcess(int id, bool hasExited = false, int? exitCode = null) : OllamaRouterDaemonLauncher.RouterDaemonProcess
    {
        public int Id { get; } = id;
        public bool HasExited { get; } = hasExited;
        public int? ExitCode { get; } = exitCode;
        public int KillCalls { get; private set; }
        public bool Disposed { get; private set; }

        public void KillEntireProcessTree() => KillCalls++;
        public void Dispose() => Disposed = true;
    }

    private OllamaRouterDaemonLauncher CreateLauncher(
        HttpMessageHandler handler,
        TimeSpan? startPollInterval = null,
        TimeSpan? startTimeout = null) =>
        new(
            BaseUrl,
            httpClient: new HttpClient(handler) { BaseAddress = BaseUrl },
            installDirectory: _installDir,
            startPollInterval: startPollInterval ?? TimeSpan.FromMilliseconds(20),
            startTimeout: startTimeout ?? TimeSpan.FromSeconds(2))
        {
            UseDefaultSearchRoots = false
        };

    // A25 (1/2): When the launched process exits immediately (HasExited = true),
    // StartCoreAsync fails fast with a RouterDaemonException including the exit code
    // instead of polling until the full start timeout expires.
    [Fact]
    public async Task Stream5A_A25_StartAsync_ChildExitsImmediately_FailsFastWithExitErrorInsteadOfTimeout()
    {
        var handler = new ProbeHandler((_, _) => throw new HttpRequestException("connection refused"));
        using var launcher = CreateLauncher(
            handler,
            startPollInterval: TimeSpan.FromMilliseconds(20),
            startTimeout: TimeSpan.FromSeconds(2));

        var exitedProcess = new FakeRouterProcess(4242, hasExited: true, exitCode: 42);
        launcher.ProcessStarter = _ => exitedProcess;

        var ex = await Assert.ThrowsAnyAsync<RouterDaemonException>(() => launcher.StartAsync());

        Assert.IsNotType<RouterDaemonStartTimeoutException>(ex);
        Assert.Contains("exit", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("42", ex.Message, StringComparison.Ordinal);
        Assert.True(exitedProcess.Disposed);
    }

    // A25 (2/2): When EnsureRunningAsync (throwWhenOccupied: false) starts a child and a
    // mid-poll probe observes PortOccupiedByOtherService, StartCoreAsync currently throws
    // RouterDaemonPortOccupiedException instead of returning the occupied status.
    [Fact]
    public async Task Stream5A_A25_EnsureRunningAsync_BindRaceLostMidPoll_ReturnsPortOccupiedWithoutThrowing()
    {
        var handler = new ProbeHandler((count, _) =>
        {
            if (count < 2)
            {
                throw new HttpRequestException("connection refused");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error":"not found"}""", Encoding.UTF8, "application/json")
            });
        });

        using var launcher = CreateLauncher(handler);
        var started = new FakeRouterProcess(999, hasExited: false);
        launcher.ProcessStarter = _ => started;

        var status = await launcher.EnsureRunningAsync();

        Assert.Equal(RouterDaemonState.PortOccupiedByOtherService, status.State);
        Assert.Equal(1, started.KillCalls);
        Assert.True(started.Disposed);
    }
}
