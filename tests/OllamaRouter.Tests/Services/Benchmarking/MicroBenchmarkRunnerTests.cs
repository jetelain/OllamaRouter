using OllamaRouter.Tests.TestHelpers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MsOptions = Microsoft.Extensions.Options.Options;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Tests.Services.Benchmarking;

/// <summary>
/// Unit tests for the automated micro-benchmark engine (task #28): pre-flight sizing gates
/// the pull, the ascending ladder with <c>num_predict: 64</c>, the ≥ 20 t/s viability gate
/// (exactly 20.0 is viable), the stop rule, OOM handling, single-flight behavior and the
/// benchmarks.json / targets-speed.json persistence. All HTTP goes through a deterministic
/// recording fake handler (no real Ollama, no network, no sleeps above ~50 ms).
/// </summary>
public sealed class MicroBenchmarkRunnerTests : IDisposable
{
    private const string TargetName = "bench-node";
    private const string TargetUrl = "http://bench-node:11434";

    /// <summary>
    /// Records every request (method, absolute path, body) and answers /api/generate from a
    /// first-in-first-out queue of response bodies — STRICT 1:1 with the generates a rung
    /// issues (task #167 standard rungs: exactly one measured generate and no warmup; task
    /// #183 mmap rungs: one unmeasured warmup + one measured generate — the queue is consumed
    /// by BOTH). Cold-start evictions never reach this handler; they ride the Moq'd catalog
    /// client. Task #183 adds a FIFO queue of exceptions to THROW on /api/generate (the
    /// deterministic daemon-crash seam). /api/pull answers from a FIFO queue
    /// of scriptable NDJSON bodies (task #174; the default — nothing enqueued — is the
    /// single-line {"status":"success"} response, which IS valid one-line NDJSON), and an
    /// optional mid-stream gate can stall a pull after a configurable number of lines so
    /// tests can assert the live DownloadingModel progress. One-shot generate gates can
    /// stall successive measurement rungs in sequence (single-flight contract + the live
    /// Benchmarking phase + incremental partial rows).
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public sealed record Request(string Method, string Path, string Body);

        private readonly object _gateLock = new();
        private readonly object _requestsLock = new();
        public List<Request> Requests { get; } = new();
        private readonly Queue<string> _generateResponses = new();

        /// <summary>Task #183: scriptable /api/generate daemon-crash exceptions (FIFO). Each
        /// queued exception is thrown from the NEXT /api/generate call BEFORE gate pickup and
        /// response dequeue — the runner's generic catch turns it into
        /// <c>error:exception:{Type}:{Message}</c> (the detectable crash-retry shape).</summary>
        private readonly Queue<Exception> _generateExceptions = new();
        private readonly Dictionary<int, Exception> _generateExceptionsByCall = new();
        private int _generateCallNumber;

        /// <summary>Task #174: scriptable NDJSON /api/pull bodies (FIFO; default single-line
        /// success). <paramref name="LinesBeforeGate"/> (0-based count; null = no stall): when
        /// a pull gate is set, the response streams exactly that many lines, flushes and
        /// BLOCKS until released — the mid-stream observation point.</summary>
        private readonly Queue<(string Body, int? LinesBeforeGate)> _pullResponses = new();

        /// <summary>One-shot generate gates (task #174): each enqueued gate stalls exactly ONE
        /// generate call (picked up in FIFO order), so rung 1 and rung 2 can be gated in
        /// sequence. <see cref="_activeGenerateGate"/> is the gate currently blocking a call.</summary>
        private readonly Queue<TaskCompletionSource> _pendingGenerateGates = new();
        private TaskCompletionSource? _activeGenerateGate;

        /// <summary>Task #174: when set, the next scriptable pull (with a
        /// <paramref name="linesBeforeGate"/>) stalls mid-stream until released.</summary>
        private TaskCompletionSource? _pullGate;

        /// <summary>Stalls the NEXT generate call (replaces any previously enqueued gates —
        /// the pre-#174 single-gate semantics; the run loop is strictly sequential, so the
        /// next call is always the one that matters).</summary>
        public void SetGenerateGate(TaskCompletionSource gate)
        {
            lock (_gateLock)
            {
                _pendingGenerateGates.Clear();
                _pendingGenerateGates.Enqueue(gate);
            }
        }

        /// <summary>Enqueues a gate that stalls the NEXT still-pending generate call (task
        /// #174: queue TWO gates to gate rung 1 and rung 2 of the same candidate).</summary>
        public void EnqueueGenerateGate(TaskCompletionSource gate)
        {
            lock (_gateLock)
            {
                _pendingGenerateGates.Enqueue(gate);
            }
        }

        /// <summary>Releases the in-flight (picked-up) gate; falls back to the oldest pending
        /// one when the release runs before the runner picks it up (deterministic either way).</summary>
        public void ReleaseGenerateGate()
        {
            TaskCompletionSource? gate;
            lock (_gateLock)
            {
                gate = _activeGenerateGate
                    ?? (_pendingGenerateGates.Count > 0 ? _pendingGenerateGates.Dequeue() : null);
                _activeGenerateGate = null;
            }
            gate?.TrySetResult();
        }

        /// <summary>Task #174: sets the mid-stream pull gate (stalls the next scriptable pull
        /// after its <paramref name="linesBeforeGate"/> lines).</summary>
        public void SetPullGate(TaskCompletionSource gate)
        {
            lock (_gateLock)
            {
                _pullGate = gate;
            }
        }

        /// <summary>Task #174: releases the mid-stream pull gate.</summary>
        public void ReleasePullGate()
        {
            TaskCompletionSource? gate;
            lock (_gateLock)
            {
                gate = _pullGate;
                _pullGate = null;
            }
            gate?.TrySetResult();
        }

        public void EnqueueGenerateResponse(string body) => _generateResponses.Enqueue(body);

        /// <summary>Task #183: queues an exception to THROW on the next /api/generate call
        /// (deterministic daemon-crash simulation; no sleeps involved).</summary>
        public void EnqueueGenerateException(Exception ex)
        {
            lock (_generateExceptions)
            {
                _generateExceptions.Enqueue(ex);
            }
        }

        /// <summary>Schedules an exception to THROW on a specific 1-based /api/generate call
        /// (so earlier calls can still return scripted responses from the FIFO queue).</summary>
        public void EnqueueGenerateExceptionOnCall(int oneBasedGenerateCall, Exception ex)
        {
            lock (_generateExceptions)
            {
                _generateExceptionsByCall[oneBasedGenerateCall] = ex;
            }
        }

        /// <summary>Task #174: enqueues a scriptable NDJSON /api/pull response (newline-
        /// separated lines; the default single-line success body is the pre-#174 daemon
        /// behavior).</summary>
        public void EnqueuePullResponse(string ndjsonBody, int? linesBeforeGate = null)
        {
            lock (_requestsLock)
            {
                _pullResponses.Enqueue((ndjsonBody, linesBeforeGate));
            }
        }

        public int PullCallCount => CountByPath("/api/pull");
        public int GenerateCallCount => CountByPath("/api/generate");

        public int CountByPath(string path)
        {
            lock (_requestsLock)
            {
                return Requests.Count(r => r.Path == path);
            }
        }

        public Request? FirstByPath(string path)
        {
            lock (_requestsLock)
            {
                return Requests.FirstOrDefault(r => r.Path == path);
            }
        }

        public List<Request> RequestsByPath(string path)
        {
            lock (_requestsLock)
            {
                return Requests.Where(r => r.Path == path).ToList();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var absolutePath = request.RequestUri!.AbsolutePath;
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            lock (_requestsLock)
            {
                Requests.Add(new Request(request.Method.Method, absolutePath, body));
            }

            if (absolutePath == "/api/generate")
            {
                // Task #183: a queued daemon-crash exception takes precedence — thrown BEFORE
                // gate pickup and response dequeue (the request is already recorded above).
                lock (_generateExceptions)
                {
                    _generateCallNumber++;
                    if (_generateExceptionsByCall.Remove(_generateCallNumber, out var callEx))
                    {
                        throw callEx;
                    }
                    if (_generateExceptions.Count > 0)
                    {
                        throw _generateExceptions.Dequeue();
                    }
                }

                // Task #174: one-shot generate gates — the call picks up (dequeues) the oldest
                // pending gate and blocks on it until released.
                TaskCompletionSource? gate;
                lock (_gateLock)
                {
                    gate = _pendingGenerateGates.Count > 0 ? _pendingGenerateGates.Dequeue() : null;
                    if (gate is not null)
                    {
                        _activeGenerateGate = gate;
                    }
                }
                if (gate is not null)
                {
                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }

                string response;
                lock (_generateResponses)
                {
                    response = _generateResponses.Count > 0
                        ? _generateResponses.Dequeue()
                        : "{\"error\":\"no response queued\"}";
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(response, Encoding.UTF8, "application/json")
                };
            }

            if (absolutePath == "/api/pull")
            {
                (string Body, int? LinesBeforeGate) scripted;
                lock (_requestsLock)
                {
                    scripted = _pullResponses.Count > 0
                        ? _pullResponses.Dequeue()
                        : ("{\"status\":\"success\"}", (int?)null);
                }

                // Task #174: mid-stream stall — serve the first N lines, then HOLD the read
                // (the pull is "in flight") until the gate opens, then serve the rest. The
                // blocking lives in the STREAM's Read (run off the response path), wrapped in
                // StreamContent so HttpClient streams it LIVE with ResponseHeadersRead — the
                // same proven shape as FakeOllamaDaemonHandler in RouterModelPullEndpointTests.
                TaskCompletionSource? pullGate = null;
                int? linesBeforeGate = null;
                if (scripted.LinesBeforeGate is { } lines && lines >= 0)
                {
                    linesBeforeGate = lines;
                    lock (_gateLock)
                    {
                        pullGate = _pullGate;
                    }
                }
                if (pullGate is not null && linesBeforeGate is { } cut)
                {
                    var allLines = scripted.Body.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                    var head = string.Join('\n', allLines.Take(cut)) + "\n";
                    var tail = string.Join('\n', allLines.Skip(cut)) + (allLines.Count > cut ? "\n" : string.Empty);
                    var gated = new StreamContent(new GatedNdjsonStream(
                        Encoding.UTF8.GetBytes(head), Encoding.UTF8.GetBytes(tail), pullGate.Task, cancellationToken));
                    gated.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-ndjson");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = gated };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(scripted.Body, Encoding.UTF8, "application/x-ndjson")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":\"no route\"}", Encoding.UTF8, "application/json")
            };
        }

        /// <summary>
        /// The gated /api/pull response stream (task #174 test seam, mirroring
        /// <c>FakeOllamaDaemonHandler.GatedNdjsonStream</c>): serves <paramref name="head"/>
        /// (the first N NDJSON lines) immediately, then the synchronous
        /// <see cref="Read(byte[], int, int)"/> HOLDs (the StreamReader's async read runs it
        /// off the response path) until the gate opens or the token cancels, then serves
        /// <paramref name="tail"/> and EOFs. This is what lets the runner observe the first
        /// progress lines LIVE (as DownloadingModel progress) while the pull is "in flight".
        /// </summary>
        private sealed class GatedNdjsonStream(byte[] head, byte[] tail, Task gate, CancellationToken ct) : Stream
        {
            private readonly byte[] _head = head;
            private readonly byte[] _tail = tail;
            private readonly Task _gate = gate;
            private readonly CancellationToken _ct = ct;
            private int _phase; // 0 = head, 1 = gated (in flight), 2 = tail, 3 = EOF
            private int _offset;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count == 0)
                {
                    return 0;
                }

                while (true)
                {
                    switch (_phase)
                    {
                        case 0:
                        {
                            if (_head.Length == 0)
                            {
                                _phase = 1;
                                continue;
                            }

                            var nHead = Math.Min(count, _head.Length - _offset);
                            Buffer.BlockCopy(_head, _offset, buffer, offset, nHead);
                            _offset += nHead;
                            if (_offset >= _head.Length)
                            {
                                // Head fully out — the NEXT read call holds the pull "in flight".
                                _phase = 1;
                                _offset = 0;
                            }

                            return nHead;
                        }

                        case 1:
                            // Hold the pull open until the gate opens; a token cancellation
                            // ends the stream with an OCE (the silent-cancellation path).
                            _gate.Wait(_ct);
                            _phase = 2;
                            continue;

                        case 2:
                        {
                            if (_tail.Length == 0)
                            {
                                _phase = 3;
                                continue;
                            }

                            var nTail = Math.Min(count, _tail.Length - _offset);
                            Buffer.BlockCopy(_tail, _offset, buffer, offset, nTail);
                            _offset += nTail;
                            if (_offset >= _tail.Length)
                            {
                                _phase = 3;
                            }

                            return nTail;
                        }

                        default:
                            return 0; // EOF
                    }
                }
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    /// <summary>Deterministic estimator: 4 characters = 1 token (stable filler sizing).</summary>
    private sealed class FixedTokenEstimator : ITokenEstimator
    {
        public int EstimateTokens(IReadOnlyList<string> texts) =>
            texts.Sum(t => t.Length) / 4;
    }

    private static readonly CandidateModel TestModel = new(
        Name: "bench:27b",
        Roles: [UsageRole.AgenticChat, UsageRole.SoftwareArchitect],
        Architecture: "Dense",
        TotalParams: 27_800_000_000,
        ActiveParams: null,
        Quantization: "q4",
        BitsPerWeight: 4,
        Layers: 64,
        KvHeads: 8,
        HeadDim: 128,
        NativeContext: 131_072,
        DefaultContext: 65_536);

    private readonly string _stateDirectory;
    private readonly RecordingHandler _handler;
    private readonly Mock<IOllamaModelCatalogClient> _catalogClient;
    private readonly Mock<IFleetHardwareService> _fleetHardware;
    private readonly Mock<IHostApplicationLifetime> _lifetime;
    private readonly OllamaRouterOptions _options;

    public MicroBenchmarkRunnerTests()
    {
        _stateDirectory = Directory.CreateTempSubdirectory("benchtest-").FullName;
        _handler = new RecordingHandler();
        _catalogClient = new Mock<IOllamaModelCatalogClient>();
        _catalogClient
            .Setup(c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray());
        _catalogClient
            .Setup(c => c.GetShowAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JsonObject?)null);
        _fleetHardware = new Mock<IFleetHardwareService>();
        _lifetime = new Mock<IHostApplicationLifetime>();
        _lifetime
            .Setup(l => l.ApplicationStopping)
            .Returns(CancellationToken.None);

        _options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = TargetName, Url = TargetUrl }
            ]
        };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_stateDirectory, recursive: true);
        }
        catch
        {
            // Best effort; the OS reclaims temp files eventually.
        }
    }

    private MicroBenchmarkRunner CreateRunner(
        NodeHardwareProfile? profile,
        CandidateModelCatalogOptions? catalog = null,
        bool modelPresent = false,
        HttpMessageHandler? handler = null,
        TimeSpan? pullTimeout = null)
    {
        _fleetHardware
            .Setup(f => f.GetProfile(It.IsAny<string>()))
            .Returns(profile);

        if (modelPresent)
        {
            var tags = new JsonArray
            {
                new JsonObject { ["name"] = TestModel.Name, ["model"] = TestModel.Name }
            };
            _catalogClient
                .Setup(c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(tags);
        }
        else
        {
            _catalogClient
                .Setup(c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new JsonArray());
        }

        var options = catalog ?? new CandidateModelCatalogOptions
        {
            Models = [TestModel],
            BenchmarkContextLadder = [16_384, 32_768]
        };

        var httpClient = new HttpClient(handler ?? _handler);
        return new MicroBenchmarkRunner(
            MsOptions.Create(options),
            _fleetHardware.Object,
            new FixedTokenEstimator(),
            new TestOptionsMonitor<OllamaRouterOptions>(_options),
            _catalogClient.Object,
            httpClient,
            _lifetime.Object,
            NullLogger<MicroBenchmarkRunner>.Instance,
            Path.Combine(_stateDirectory, "benchmarks.json"),
            Path.Combine(_stateDirectory, "targets-speed.json"),
            pullTimeout);
    }

    private static NodeHardwareProfile Profile(long fastMB, long systemRamMB = 32_768, bool unified = false) =>
        new(TargetName, "linux", "x64", unified, systemRamMB,
            unified ? SystemRamType.AppleUnified : SystemRamType.Ddr5,
            [], fastMB, 0);

    /// <summary>
    /// Task #183 fixture: the single-candidate curated catalog
    /// (jetelain/Qwen4-35B-A3B:q8 — MmapOffloadableWeightsMB 20,760) with a compact ladder
    /// (default [16 384, 32 768]) so the mmap / OOM-recovery facts keep their generate and
    /// eviction queues small. The /api/pull request issued because the tags fixture lists
    /// only TestModel.Name is harmless (default single-line success; the assertions scope to
    /// /api/generate and the Moq eviction list).
    /// </summary>
    private static CandidateModelCatalogOptions Qwen4Q8MmapCatalog(IReadOnlyList<int>? ladder = null) => new()
    {
        Models = [CandidateModelCatalogOptions.DefaultModels.Single(m => m.Name == "jetelain/Qwen4-35B-A3B:q8")],
        BenchmarkContextLadder = ladder ?? [16_384, 32_768]
    };

    private static string GenerateJson(long evalCount, long evalDurationNs) =>
        new JsonObject
        {
            ["model"] = TestModel.Name,
            ["eval_count"] = evalCount,
            ["eval_duration"] = evalDurationNs,
            ["prompt_eval_count"] = 1000,
            ["prompt_eval_duration"] = 1_000_000_000
        }.ToJsonString();


    private static async Task WaitUntilRunCompleteAsync(MicroBenchmarkRunner runner, int timeoutMs = 8_000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (runner.GetAllResults().Any(r => r.Status == BenchmarkRunStatus.Running))
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("Benchmark run did not complete in time.");
            }
            await Task.Delay(10);
        }
    }

    // The runner writes its persistence artifacts (benchmarks.json / targets-speed.json)
    // AFTER the terminal target state becomes visible (SetTargetState → PersistStateSafe →
    // SeedSpeedSnapshot), so post-run file assertions must wait for the artifacts to land —
    // the same bounded-poll idiom as the cancellation test's persisted-state loop.
    private static async Task<bool> WaitForFileContentAsync(
        string path, string requiredFragment, int timeoutMs = 8_000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds <= timeoutMs)
        {
            if (File.Exists(path) && File.ReadAllText(path).Contains(requiredFragment))
            {
                return true;
            }

            await Task.Delay(10);
        }

        return false;
    }

    // ------------------------------------------------------------------
    //  Pre-flight sizing gates the pull
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrunedCandidate_NeverPulled_AllRowsSizingPruned()
    {
        // 8 GB fast: limit 7526.4 MB; 27B q4 weights are 13900.5 MB → pruned before any pull.
        var runner = CreateRunner(Profile(8_192));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.All(results.Results, r => Assert.Equal("sizing-pruned", r.Reason));
        Assert.All(results.Results, r => Assert.False(r.Viable));
        Assert.Equal(2, results.Results.Count); // one row per ladder rung, no measured rows
        Assert.Equal(0, _handler.PullCallCount);
        Assert.Equal(0, _handler.GenerateCallCount);
    }

    [Fact]
    public async Task UnknownProfile_FailOpen_BenchmarkProceeds()
    {
        var runner = CreateRunner(profile: null);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.All(results.Results, r => Assert.True(r.Viable));
        Assert.All(results.Results, r => Assert.Equal(32.0, r.DecodeTokensPerSecond, precision: 3));

        // The persisted state records the assumed sizing source (fail-open decision #4).
        var statePath = Path.Combine(_stateDirectory, "benchmarks.json");
        Assert.True(await WaitForFileContentAsync(statePath, "\"assumed\""));
        Assert.Contains("\"assumed\"", File.ReadAllText(statePath));
    }

    // ------------------------------------------------------------------
    //  Pull gating + generate body shape
    // ------------------------------------------------------------------

    [Fact]
    public async Task ModelPresent_NoPullIssued()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        Assert.Equal(2, _handler.GenerateCallCount); // 2 ladder rungs (no warmup — task #167)
    }

    [Fact]
    public async Task ModelAbsent_ExactlyOnePull_WithStreamBody()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: false);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        Assert.Equal(1, _handler.PullCallCount);
        var pullBody = JsonNode.Parse(_handler.FirstByPath("/api/pull")!.Body) as JsonObject;
        Assert.Equal(TestModel.Name, pullBody?["model"]?.GetValue<string>());
        // Task #174: the pull is now STREAMING NDJSON (live DownloadingModel progress).
        Assert.Equal(true, pullBody?["stream"]?.GetValue<bool>());
    }

    [Fact]
    public async Task GenerateRequests_CarryNumCtxAndNumPredict64_AndStreamFalse()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        // A6 (task #167): a 2-rung single-model run issues EXACTLY 2 /api/generate calls on
        // the runner's HTTP client — no warmup generate remains (WarmupAsync deleted).
        var generates = _handler.RequestsByPath("/api/generate");
        Assert.Equal(2, generates.Count);

        // Each measured body: options.num_ctx = its rung (ascending), num_predict 64,
        // stream false, and a bounded real-text prompt.
        var expectedLadder = new[] { 16_384, 32_768 };
        for (var i = 0; i < generates.Count; i++)
        {
            var body = JsonNode.Parse(generates[i].Body) as JsonObject;
            Assert.Equal(expectedLadder[i], body?["options"]?["num_ctx"]?.GetValue<int>());
            Assert.Equal(64, body?["options"]?["num_predict"]?.GetValue<int>());
            Assert.Equal(false, body?["stream"]?.GetValue<bool>());

            var prompt = body?["prompt"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(prompt));
            // Fixed-size filler (task #167): ~768 estimated tokens (4 chars = 1 token in
            // the FixedTokenEstimator), inside the ~512–1,024 window — NOT the old
            // numCtx-scaled multi-megabyte prompt — with the benchmark suffix.
            Assert.InRange(prompt!.Length / 4, 512, 1_024);
            Assert.True(prompt.Length < 16_000, $"filler prompt unbounded: {prompt.Length} chars");
            Assert.EndsWith("Summarize the above text in one paragraph. Begin now:", prompt);
        }

        // Rung invariance: the SAME byte-identical prompt at every rung (cold-start KV
        // sizing comes from options.num_ctx, never from the prompt length).
        Assert.Equal(
            (JsonNode.Parse(generates[0].Body) as JsonObject)?["prompt"]?.GetValue<string>(),
            (JsonNode.Parse(generates[1].Body) as JsonObject)?["prompt"]?.GetValue<string>());

        // Task #183 (M2): the standard path records UseMmap: false on every row.
        var results = runner.GetAllResults().Single();
        Assert.Equal(2, results.Results.Count);
        Assert.All(results.Results, r => Assert.False(r.UseMmap));

        // No request body anywhere carries the removed warmup shape — and (task #183) the
        // standard path NEVER carries the use_mmap key (byte-identical pre-#183 bodies).
        foreach (var request in _handler.Requests)
        {
            Assert.DoesNotContain("Write a short sentence.", request.Body);
            Assert.DoesNotContain("\"num_predict\":16", request.Body);
            Assert.DoesNotContain("use_mmap", request.Body);
        }
    }

    // ------------------------------------------------------------------
    //  Viability gate + stop rule
    // ------------------------------------------------------------------

    [Fact]
    public async Task Exactly20Tps_IsViable()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 3_200_000_000)); // 16k → 64 / 3.2 s = exactly 20.0
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k rung (ladder continues)

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.True(row.Viable);
        Assert.Null(row.Reason);
        Assert.Equal(20.0, row.DecodeTokensPerSecond, precision: 9);

        // And 1 ns more → below threshold (the exact boundary check in floating point).
        Assert.True(64 / (3_200_000_001 * 1e-9) < 20.0);
    }

    [Fact]
    public async Task FirstNonViableRow_StopsTheLadder()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k cold → 10 tps
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k warm confirmation → 10 tps
        _handler.EnqueueGenerateResponse(GenerateJson(64, 1_000_000_000)); // 32k — must never be consumed

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.False(row.Viable);
        Assert.Equal("below-threshold", row.Reason);
        Assert.Equal(10.0, row.DecodeTokensPerSecond, precision: 3);
        Assert.Single(results.Results); // the boundary row is recorded; 32k is NOT
        Assert.Equal(2, _handler.GenerateCallCount); // 16k cold + 16k warm; 32k never requested
        // Zero extra unload between cold and warm confirmation pass (only the single rung eviction).
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, TestModel.Name, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ColdBelowThreshold_WarmRetryRecovers_RecordsWarmResultAndContinuesLadder()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k cold → 10 t/s
        _handler.EnqueueGenerateResponse(GenerateJson(28, 1_000_000_000)); // 16k warm → 28 t/s (viable)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k → 32 t/s (viable)

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(2, results.Results.Count);

        var rung1 = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.True(rung1.Viable);
        Assert.Null(rung1.Reason);
        Assert.Equal(28.0, rung1.DecodeTokensPerSecond, precision: 3);
        Assert.False(rung1.UseMmap);

        var rung2 = results.Results.Single(r => r.NumCtx == 32_768);
        Assert.True(rung2.Viable);
        Assert.Equal(32.0, rung2.DecodeTokensPerSecond, precision: 3);

        // 3 generates: 16k cold + 16k warm + 32k.
        Assert.Equal(3, _handler.GenerateCallCount);
        // Exactly 2 evictions (rung 1 + rung 2) — NO unload between cold and warm pass.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, TestModel.Name, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Theory]
    [InlineData("faster", 14.0)]
    [InlineData("slower", 8.0)]
    [InlineData("error", 8.0)]
    [InlineData("timeout", 8.0)]
    public async Task ColdBelowThreshold_WarmRetryStillBelowThreshold_KeepsHigherThroughputAndStopsLadder(
        string warmOutcome,
        double expectedTps)
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(8, 1_000_000_000)); // 16k cold → 8 t/s

        switch (warmOutcome)
        {
            case "faster":
                _handler.EnqueueGenerateResponse(GenerateJson(14, 1_000_000_000)); // 14 t/s > 8 t/s
                break;
            case "slower":
                _handler.EnqueueGenerateResponse(GenerateJson(6, 1_000_000_000)); // 6 t/s < 8 t/s
                break;
            case "error":
                _handler.EnqueueGenerateResponse("{\"error\":\"transient daemon error\"}");
                break;
            case "timeout":
                _handler.EnqueueGenerateExceptionOnCall(2, new TaskCanceledException("simulated timeout"));
                break;
        }

        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k — must never be consumed

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.False(row.Viable);
        Assert.Equal("below-threshold", row.Reason);
        Assert.Equal(expectedTps, row.DecodeTokensPerSecond, precision: 3);

        // 16k cold + 16k warm; 32k never requested.
        Assert.Equal(2, _handler.GenerateCallCount);
        // Zero extra unload between cold and warm pass.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, TestModel.Name, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ColdBelowThreshold_WarmRetryExactTie_KeepsColdRow()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k cold → 10.0 t/s (evalCount 64)
        _handler.EnqueueGenerateResponse(GenerateJson(32, 3_200_000_000)); // 16k warm → 10.0 t/s (evalCount 32, exact tie)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k — must never be consumed

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.False(row.Viable);
        Assert.Equal("below-threshold", row.Reason);
        Assert.Equal(10.0, row.DecodeTokensPerSecond, precision: 3);
        Assert.Equal(64, row.EvalCount); // cold row preserved on exact tie

        Assert.Equal(2, _handler.GenerateCallCount);
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, TestModel.Name, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ColdBelowThreshold_WarmRetryReturnsOom_PreservesColdRow_NoMmapRecovery()
    {
        // Use mmap-offloadable q8 on 65,536 non-unified (standard fit) so reactive mmap
        // recovery WOULD trigger if ordering allowed falling through after warm retry.
        var runner = CreateRunner(Profile(65_536), Qwen4Q8MmapCatalog(), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k cold → 10 t/s below-threshold
        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // 16k warm → oom
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // must never be consumed

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.False(row.Viable);
        Assert.Equal("below-threshold", row.Reason);
        Assert.Equal(10.0, row.DecodeTokensPerSecond, precision: 3);
        Assert.False(row.UseMmap);

        // Exactly 2 generates (cold + warm); no mmap warmup/retry, no rung 2.
        Assert.Equal(2, _handler.GenerateCallCount);
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ColdBelowThreshold_CancelledDuringWarmRetry_MarksCancelledWithNoSpuriousRow()
    {
        var capturingLifetime = new CapturingLifetime();
        _fleetHardware.Setup(f => f.GetProfile(It.IsAny<string>())).Returns(Profile(32_768));
        _catalogClient
            .Setup(c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray { new JsonObject { ["name"] = TestModel.Name, ["model"] = TestModel.Name } });
        _catalogClient
            .Setup(c => c.GetShowAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JsonObject?)null);

        var runner = new MicroBenchmarkRunner(
            MsOptions.Create(new CandidateModelCatalogOptions
            {
                Models = [TestModel],
                BenchmarkContextLadder = [16_384, 32_768]
            }),
            _fleetHardware.Object,
            new FixedTokenEstimator(),
            new TestOptionsMonitor<OllamaRouterOptions>(_options),
            _catalogClient.Object,
            new HttpClient(_handler),
            capturingLifetime,
            NullLogger<MicroBenchmarkRunner>.Instance,
            Path.Combine(_stateDirectory, "benchmarks.json"),
            Path.Combine(_stateDirectory, "targets-speed.json"));

        var passThroughGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        passThroughGate.SetResult();
        var warmRetryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.EnqueueGenerateGate(passThroughGate); // 16k cold proceeds immediately
        _handler.EnqueueGenerateGate(warmRetryGate);   // 16k warm blocks until cancelled

        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k cold → 10 t/s
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 16k warm (cancelled mid-flight)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k — must never be consumed

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            var sw = Stopwatch.StartNew();
            while (_handler.GenerateCallCount < 2 && sw.ElapsedMilliseconds < 5_000)
            {
                await Task.Delay(10);
            }
            Assert.Equal(2, _handler.GenerateCallCount);

            capturingLifetime.StopApplication();
            await WaitUntilRunCompleteAsync(runner);
        }
        finally
        {
            warmRetryGate.TrySetResult();
        }

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Cancelled, results.Status);
        Assert.Empty(results.Results); // no spurious below-threshold row recorded
        Assert.Equal(2, _handler.GenerateCallCount); // rung 2 never requested
    }

    [Fact]
    public async Task OllamaError_IsOomRow_AndStopsLadder()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(
            "{\"error\":\"could not select any CUDA devices for model: out of memory\"}");

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.False(row.Viable);
        Assert.Equal("oom", row.Reason);
        Assert.Single(results.Results);
    }

    [Fact]
    public async Task CorruptMetrics_IsErrorRow_AndStopsLadder()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(0, 0)); // eval_count 0 → bad metrics

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.False(row.Viable);
        Assert.Equal("error:bad-metrics", row.Reason);
        Assert.Single(results.Results);
    }

    // ------------------------------------------------------------------
    //  Single-flight
    // ------------------------------------------------------------------

    [Fact]
    public async Task SecondTryStartRunWhileInFlight_ReturnsFalse()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetGenerateGate(gate);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k (gated)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            // Wait until the run is actually in flight (16k rung measurement in progress).
            var sw = Stopwatch.StartNew();
            while (_handler.GenerateCallCount == 0 && sw.ElapsedMilliseconds < 5_000)
            {
                await Task.Delay(10);
            }

            Assert.False(runner.TryStartRun(target: null, roles: null, model: null));
            Assert.False(runner.TryStartRun(RoutingTarget.Local, null, null));
        }
        finally
        {
            _handler.ReleaseGenerateGate();
        }

        await WaitUntilRunCompleteAsync(runner);
        // After completion the gate is free again. Poll briefly to absorb the small window
        // between the in-memory state flip and the finally-block gate release.
        var sw2 = Stopwatch.StartNew();
        var started = false;
        while (!started && sw2.ElapsedMilliseconds < 5_000)
        {
            started = runner.TryStartRun(target: null, roles: null, model: null);
            if (!started)
            {
                await Task.Delay(10);
            }
        }
        Assert.True(started);
    }

    [Fact]
    public async Task ApplicationStopping_MidRun_MarksCurrentTargetCancelled_AndPersistsIt()
    {
        // Regression: cancelling while the current target's HTTP work is in flight used to
        // rethrow the OperationCanceledException without writing a final state for that
        // target — it stayed "Running" forever in memory and in benchmarks.json.
        var statePath = Path.Combine(_stateDirectory, "benchmarks.json");
        var capturingLifetime = new CapturingLifetime();

        _fleetHardware.Setup(f => f.GetProfile(It.IsAny<string>())).Returns(Profile(32_768));
        _catalogClient
            .Setup(c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray { new JsonObject { ["name"] = TestModel.Name, ["model"] = TestModel.Name } });
        _catalogClient
            .Setup(c => c.GetShowAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JsonObject?)null);

        var runner = new MicroBenchmarkRunner(
            MsOptions.Create(new CandidateModelCatalogOptions
            {
                Models = [TestModel],
                BenchmarkContextLadder = [16_384, 32_768]
            }),
            _fleetHardware.Object,
            new FixedTokenEstimator(),
            new TestOptionsMonitor<OllamaRouterOptions>(_options),
            _catalogClient.Object,
            new HttpClient(_handler),
            capturingLifetime,
            NullLogger<MicroBenchmarkRunner>.Instance,
            statePath,
            Path.Combine(_stateDirectory, "targets-speed.json"));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetGenerateGate(gate);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k (gated)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            // Wait until the run is actually in flight (16k rung measurement blocked on the gate).
            var sw = Stopwatch.StartNew();
            while (_handler.GenerateCallCount == 0 && sw.ElapsedMilliseconds < 5_000)
            {
                await Task.Delay(10);
            }
            var runningResult = await runner.GetStatusAsync(new RoutingTarget(TargetName));
            Assert.Equal(BenchmarkRunStatus.Running, runningResult?.Status ?? BenchmarkRunStatus.NotStarted);

            // Simulate the host stopping while the target is mid-work.
            capturingLifetime.StopApplication();
        }
        finally
        {
            _handler.ReleaseGenerateGate();
        }

        // The current target must reach a terminal state (not stuck in "Running").
        var sw2 = Stopwatch.StartNew();
        BenchmarkTargetResult? result = null;
        while (sw2.ElapsedMilliseconds < 8_000)
        {
            result = await runner.GetStatusAsync(new RoutingTarget(TargetName));
            if (result is not null && result.Status != BenchmarkRunStatus.Running)
            {
                break;
            }
            await Task.Delay(10);
        }
        Assert.NotNull(result);
        Assert.Equal(BenchmarkRunStatus.Cancelled, result!.Status);

        // The Cancelled state must be persisted (benchmarks.json is written as "Running"
        // at start; the cancellation transition has to replace it on disk).
        var sw3 = Stopwatch.StartNew();
        var persisted = false;
        while (sw3.ElapsedMilliseconds < 8_000 && !persisted)
        {
            persisted = File.Exists(statePath) &&
                File.ReadAllText(statePath).Contains("\"Cancelled\"");
            if (!persisted)
            {
                await Task.Delay(10);
            }
        }
        Assert.True(persisted, "benchmarks.json must carry the Cancelled state, not a stale Running row");

        // The run gate must be released again after a cancelled run.
        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);
    }

    /// <summary>
    /// Mimics a real host: <see cref="ApplicationStopping"/> is a property returning the
    /// stopping token (the runner registers its run CTS callback on that token), and
    /// <see cref="StopApplication"/> cancels it mid-run.
    /// </summary>
    private sealed class CapturingLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication() => _stopping.Cancel();
    }

    // ------------------------------------------------------------------
    //  Persistence
    // ------------------------------------------------------------------

    [Fact]
    public async Task BenchmarksJson_RoundTrips_ToNewRunnerInstance()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var statePath = Path.Combine(_stateDirectory, "benchmarks.json");
        Assert.True(await WaitForFileContentAsync(statePath, "\"Succeeded\""));

        // A fresh runner instance reloads the persisted state.
        var reloaded = CreateRunner(Profile(32_768), modelPresent: true);
        var results = reloaded.GetAllResults();
        Assert.Single(results);
        Assert.Equal(TargetName, results[0].Target);
        Assert.Equal(BenchmarkRunStatus.Succeeded, results[0].Status);
        Assert.Equal(2, results[0].Results.Count);
        Assert.All(results[0].Results, r => Assert.True(r.Viable));
    }

    [Fact]
    public async Task CorruptBenchmarksJson_FailsSoft_EmptyStore()
    {
        File.WriteAllText(Path.Combine(_stateDirectory, "benchmarks.json"), "{ this is not json !");

        var runner = CreateRunner(Profile(32_768));
        Assert.Empty(runner.GetAllResults());
    }

    [Fact]
    public async Task SpeedSnapshot_SeedsBestViableContext_PreservesLearnedEntries()
    {
        var speedPath = Path.Combine(_stateDirectory, "targets-speed.json");

        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k → 32 tps
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_400_000_000)); // 32k → 26.667 tps

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        // The terminal target state becomes visible (SetTargetState) BEFORE the runner's
        // post-terminal persist + speed-snapshot seed (PersistStateSafe / SeedSpeedSnapshot)
        // — polling clients observe the same ordering. Wait (bounded) for the seeded entry
        // to land instead of racing the runner thread's tail for it.
        Assert.True(await WaitForFileContentAsync(speedPath, "\"benchmark\""));
        var snapshot = JsonSerializer.Deserialize(
            File.ReadAllText(speedPath),
            OllamaRouterJsonSerializerContext.Default.DictionaryStringDictionaryStringSpeedSnapshotEntry)!;
        Assert.True(snapshot.TryGetValue(TargetName, out var models));
        Assert.True(models.TryGetValue(TestModel.Name, out var entry));
        // Largest viable context row (32k) is the representative steady-state speed.
        Assert.Equal(26.6667, entry.TokensPerSecond, precision: 3);
        Assert.Equal(2, entry.Samples);
        Assert.Equal("benchmark", entry.Source);

        // Now overwrite the entry with a "learned" value (simulating a later task #23 write)
        // and re-benchmark: the seed must NOT overwrite "learned" entries.
        models[TestModel.Name] = new SpeedSnapshotEntry(99.0, 5, "learned", DateTimeOffset.UtcNow);
        File.WriteAllText(speedPath, JsonSerializer.Serialize(
            snapshot,
            OllamaRouterJsonSerializerContext.Default.DictionaryStringDictionaryStringSpeedSnapshotEntry));
        var learnedWrittenAt = File.GetLastWriteTimeUtc(speedPath);

        var runner2 = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_400_000_000)); // 32k

        Assert.True(runner2.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner2);

        // runner2's seed rewrites targets-speed.json AFTER the terminal state becomes
        // visible — wait for THAT rewrite (mtime strictly newer than the learned-entry
        // write above) so the assertions below observe the post-seed file: without the
        // wait the read could race the rewrite (torn/empty file) or observe the pre-run
        // file vacuously (the seeded content is byte-identical — learned entries are
        // skipped — so a content-based wait cannot detect the rewrite).
        var rewriteLanded = false;
        var rewriteWait = Stopwatch.StartNew();
        while (rewriteWait.ElapsedMilliseconds <= 8_000)
        {
            if (File.GetLastWriteTimeUtc(speedPath) > learnedWrittenAt)
            {
                rewriteLanded = true;
                break;
            }

            await Task.Delay(10);
        }

        Assert.True(rewriteLanded, "targets-speed.json was not rewritten by the second run's seed.");

        var reloaded = JsonSerializer.Deserialize(
            File.ReadAllText(speedPath),
            OllamaRouterJsonSerializerContext.Default.DictionaryStringDictionaryStringSpeedSnapshotEntry)!;
        Assert.Equal("learned", reloaded[TargetName][TestModel.Name].Source);
        Assert.Equal(99.0, reloaded[TargetName][TestModel.Name].TokensPerSecond);
        Assert.Equal(5, reloaded[TargetName][TestModel.Name].Samples);
    }

    [Fact]
    public async Task NoViableRows_SpeedSnapshotNotSeeded()
    {
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // 10 tps → below threshold

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        Assert.False(File.Exists(Path.Combine(_stateDirectory, "targets-speed.json")));
    }

    [Fact]
    public void ClearResults_RemovesBenchmarkSpeedEntries_KeepsLearned()
    {
        var speedPath = Path.Combine(_stateDirectory, "targets-speed.json");
        File.WriteAllText(
            Path.Combine(_stateDirectory, "benchmarks.json"),
            "{\"bench-node\":{\"target\":\"bench-node\",\"status\":\"Succeeded\"," +
            "\"startedAt\":null,\"finishedAt\":null,\"updatedAt\":\"2026-10-29T00:00:00Z\"," +
            "\"sizingSource\":\"profile\",\"results\":[]}}");

        var snapshot = new Dictionary<string, Dictionary<string, SpeedSnapshotEntry>>(
            StringComparer.OrdinalIgnoreCase)
        {
            [TargetName] = new Dictionary<string, SpeedSnapshotEntry>(StringComparer.OrdinalIgnoreCase)
            {
                [TestModel.Name] = new SpeedSnapshotEntry(30.0, 2, "benchmark", DateTimeOffset.UtcNow),
                ["other:7b"] = new SpeedSnapshotEntry(99.0, 5, "learned", DateTimeOffset.UtcNow)
            }
        };
        File.WriteAllText(speedPath, JsonSerializer.Serialize(
            snapshot,
            OllamaRouterJsonSerializerContext.Default.DictionaryStringDictionaryStringSpeedSnapshotEntry));

        var runner = CreateRunner(Profile(32_768));
        Assert.Single(runner.GetAllResults()); // reloaded from benchmarks.json
        runner.ClearResults();

        Assert.Empty(runner.GetAllResults());
        Assert.False(File.Exists(Path.Combine(_stateDirectory, "benchmarks.json")));

        var reloaded = JsonSerializer.Deserialize(
            File.ReadAllText(speedPath),
            OllamaRouterJsonSerializerContext.Default.DictionaryStringDictionaryStringSpeedSnapshotEntry)!;
        // The "benchmark" entry was removed; the "learned" entry survived.
        Assert.False(reloaded.ContainsKey(TargetName) && reloaded[TargetName].ContainsKey(TestModel.Name));
        Assert.Equal(99.0, reloaded[TargetName]["other:7b"].TokensPerSecond);
        Assert.Equal("learned", reloaded[TargetName]["other:7b"].Source);
    }

    // ------------------------------------------------------------------
    //  Candidate filtering
    // ------------------------------------------------------------------

    [Fact]
    public async Task RoleFilter_TagsFirstMatchingRole_AndSkipsNonMatchingCandidates()
    {
        var basicModel = new CandidateModel(
            "basic:4b", [UsageRole.BasicModel], "Dense",
            TotalParams: 4_500_000_000, ActiveParams: null,
            "q4", 4, Layers: 36, KvHeads: 8, HeadDim: 256,
            NativeContext: 131_072, DefaultContext: 32_768);
        var options = new CandidateModelCatalogOptions
        {
            Models = [TestModel, basicModel],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(Profile(32_768), catalog: options, modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k

        Assert.True(runner.TryStartRun(target: null, roles: [UsageRole.AgenticChat], model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.All(results.Results, r => Assert.Equal(TestModel.Name, r.Model));
        Assert.All(results.Results, r => Assert.Equal(UsageRole.AgenticChat, r.Role));
        Assert.Equal(1, _handler.GenerateCallCount); // 1 rung (no warmup); basic:4b never touched
    }

    [Fact]
    public async Task ModelFilter_MatchesSingleCandidate_CaseInsensitive()
    {
        var basicModel = new CandidateModel(
            "basic:4b", [UsageRole.BasicModel], "Dense",
            TotalParams: 4_500_000_000, ActiveParams: null,
            "q4", 4, Layers: 36, KvHeads: 8, HeadDim: 256,
            NativeContext: 131_072, DefaultContext: 32_768);
        var options = new CandidateModelCatalogOptions
        {
            Models = [TestModel, basicModel],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(Profile(32_768), catalog: options, modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: "BASIC:4b"));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.All(results.Results, r => Assert.Equal("basic:4b", r.Model));
        Assert.Equal(1, _handler.GenerateCallCount); // only basic:4b benchmarked (no warmup)
    }

    // ------------------------------------------------------------------
    //  Run-scoped per-target model exclusions (task #152)
    // ------------------------------------------------------------------

    private static CandidateModel SmallModel() => new(
        "small:4b", [UsageRole.BasicModel], "Dense",
        TotalParams: 4_500_000_000, ActiveParams: null,
        "q4", 4, Layers: 36, KvHeads: 8, HeadDim: 256,
        NativeContext: 131_072, DefaultContext: 32_768);

    private static CandidateModelCatalogOptions TwoModelCatalog() => new()
    {
        Models = [TestModel, SmallModel()],
        // 64 GB fast memory: both models fit at both ladder rungs (full measurement).
        BenchmarkContextLadder = [16_384, 32_768]
    };

    [Fact]
    public async Task TryStartRun_ExcludedModel_IsNeverPulledNorBenchmarked()
    {
        var runner = CreateRunner(Profile(65_536), catalog: TwoModelCatalog(), modelPresent: false);
        // Only small:4b is measured: 2 ladder rungs = 2 generates (no warmup — task #167).
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null,
            excludedModels: new Dictionary<string, IReadOnlyList<string>>
            {
                [TargetName] = [TestModel.Name]
            }));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);

        // The excluded model (bench:27b) is invisible: no rows, no pull, no generate.
        Assert.All(results.Results, r => Assert.Equal("small:4b", r.Model));
        Assert.Equal(2, results.Results.Count);
        Assert.All(results.Results, r => Assert.True(r.Viable));
        Assert.Equal(1, _handler.PullCallCount); // small:4b only
        Assert.Equal("small:4b", (JsonNode.Parse(_handler.FirstByPath("/api/pull")!.Body) as JsonObject)?["model"]?.GetValue<string>());
        Assert.Equal(2, _handler.GenerateCallCount);
        foreach (var request in _handler.RequestsByPath("/api/generate"))
        {
            var body = JsonNode.Parse(request.Body) as JsonObject;
            Assert.Equal("small:4b", body?["model"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task TryStartRun_AllModelsExcluded_TargetEndsFailedWithNoRows_AndNoPulls()
    {
        // D6: a target whose models are ALL excluded is processed with zero candidates and
        // ends Failed with empty results — the same treatment the runner gives an empty
        // catalog. No new status is invented.
        var runner = CreateRunner(Profile(65_536), catalog: TwoModelCatalog(), modelPresent: false);

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null,
            excludedModels: new Dictionary<string, IReadOnlyList<string>>
            {
                [TargetName] = [TestModel.Name, "small:4b"]
            }));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Failed, results.Status);
        Assert.Empty(results.Results);
        Assert.Equal(0, _handler.PullCallCount);
        Assert.Equal(0, _handler.GenerateCallCount);
    }

    [Fact]
    public async Task TryStartRun_EmptyExclusionDictionary_BehavesExactlyLikeAbsent()
    {
        var runner = CreateRunner(Profile(65_536), catalog: TwoModelCatalog(), modelPresent: false);
        // Two runs × two models × 2 rungs = 8 generates (no warmup — task #167), 4 pulls.
        for (var i = 0; i < 8; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null, excludedModels: null));
        await WaitUntilRunCompleteAsync(runner);
        var pullsAfterRun1 = _handler.PullCallCount;
        var generatesAfterRun1 = _handler.GenerateCallCount;
        var rowsAfterRun1 = runner.GetAllResults().Single().Results
            .Select(r => (r.Model, r.NumCtx, r.DecodeTokensPerSecond, r.Viable, r.Reason))
            .OrderBy(t => t.Model).ThenBy(t => t.NumCtx).ToArray();

        Assert.True(pullsAfterRun1 > 0);
        Assert.True(generatesAfterRun1 > 0);

        // The EMPTY map is byte-for-byte the same run as an ABSENT one.
        var pullsBeforeRun2 = _handler.PullCallCount;
        var generatesBeforeRun2 = _handler.GenerateCallCount;
        Assert.True(runner.TryStartRun(target: null, roles: null, model: null,
            excludedModels: new Dictionary<string, IReadOnlyList<string>>()));
        await WaitUntilRunCompleteAsync(runner);

        Assert.Equal(pullsAfterRun1, _handler.PullCallCount - pullsBeforeRun2);
        Assert.Equal(generatesAfterRun1, _handler.GenerateCallCount - generatesBeforeRun2);
        var rowsAfterRun2 = runner.GetAllResults().Single().Results
            .Select(r => (r.Model, r.NumCtx, r.DecodeTokensPerSecond, r.Viable, r.Reason))
            .OrderBy(t => t.Model).ThenBy(t => t.NumCtx).ToArray();
        Assert.Equal(rowsAfterRun1, rowsAfterRun2);
    }

    [Fact]
    public async Task TryStartRun_ExclusionIsCaseInsensitive_AndSkipsBlankEntries()
    {
        var runner = CreateRunner(Profile(65_536), catalog: TwoModelCatalog(), modelPresent: false);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        // Target key AND model name arrive upper-cased; the blank entries are dropped.
        Assert.True(runner.TryStartRun(target: null, roles: null, model: null,
            excludedModels: new Dictionary<string, IReadOnlyList<string>>
            {
                [TargetName.ToUpperInvariant()] = [TestModel.Name.ToUpperInvariant(), "  ", ""]
            }));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.All(results.Results, r => Assert.Equal("small:4b", r.Model));
        Assert.Equal(2, _handler.GenerateCallCount); // small:4b fully benchmarked (2 rungs, no warmup)
        Assert.Equal(0, _handler.RequestsByPath("/api/pull").Count(p =>
            JsonNode.Parse(p.Body) is { } node &&
            string.Equals((node as JsonObject)?["model"]?.GetValue<string>(), TestModel.Name, StringComparison.OrdinalIgnoreCase)));
    }

    // ------------------------------------------------------------------
    //  GetBenchmarkCandidates (task #152): the endpoint uses the SAME derivation as the run loop
    // ------------------------------------------------------------------

    private static readonly IReadOnlyList<int> CandidateTestLadder = [8_192, 16_384, 32_768];

    private static CandidateModel SmallDense() => new(
        "small:2b", [UsageRole.BasicModel], "Dense",
        TotalParams: 2_000_000_000, ActiveParams: null,
        "q4", 4, Layers: 36, KvHeads: 8, HeadDim: 256,
        NativeContext: 32_768, DefaultContext: 16_384);

    private static CandidateModel BigDense() => new(
        "big:27b", [UsageRole.AgenticChat], "Dense",
        TotalParams: 27_800_000_000, ActiveParams: null,
        "q4", 4, Layers: 64, KvHeads: 8, HeadDim: 128,
        NativeContext: 16_384, DefaultContext: 16_384);

    private static CandidateModel MoeModel() => new(
        "moe:35b", [UsageRole.JuniorDeveloper], "MoE",
        TotalParams: 35_000_000_000, ActiveParams: 3_300_000_000,
        "q4", 4, Layers: 64, KvHeads: 8, HeadDim: 128,
        NativeContext: 32_768, DefaultContext: 32_768,
        ModelClass: CandidateModelClass.MoE,
        AllowCpuOffload: true);

    private static CandidateModelCatalogOptions CandidateTestCatalog() => new()
    {
        Models = [SmallDense(), BigDense(), MoeModel()],
        BenchmarkContextLadder = CandidateTestLadder
    };

    /// <summary>
    /// The test-side recomputation of the expected per-model verdict via
    /// <see cref="CandidateSizingCalculator.Evaluate"/> (the same inputs the run loop uses)
    /// — the endpoint must agree with this, and with a real run.
    /// </summary>
    private static (BenchmarkCandidateFit Fit, int MaxFitsContext) ExpectedFit(
        CandidateModel model,
        NodeHardwareProfile? profile)
    {
        var assumed = profile is null || profile.TotalFastMemoryMB <= 0;
        var anySurvived = false;
        var maxSurviving = 0;
        foreach (var ctx in CandidateTestLadder)
        {
            var estimate = CandidateSizingCalculator.Evaluate(model, ctx, profile);
            if (estimate.Status is MemoryFitStatus.Fits or MemoryFitStatus.Assumed)
            {
                anySurvived = true;
                if (ctx <= model.NativeContext && ctx > maxSurviving)
                {
                    maxSurviving = ctx;
                }
            }
        }

        var fit = assumed
            ? BenchmarkCandidateFit.Assumed
            : anySurvived
                ? BenchmarkCandidateFit.Fits
                : BenchmarkCandidateFit.Pruned;
        return (fit, maxSurviving);
    }

    [Fact]
    public async Task GetBenchmarkCandidates_MatchesTheRunLoopDerivation()
    {
        // (a) BIG-RAM profile: per-model Fits + the exact maxFitsContext (recomputed via
        // CandidateSizingCalculator.Evaluate), including the nativeContext cap of big:27b
        // (the 32k rung is above its 16k native context, so 16_384 even though it "fits").
        var runner = CreateRunner(Profile(65_536), catalog: CandidateTestCatalog(), modelPresent: true);
        var big = runner.GetBenchmarkCandidates();
        Assert.Single(big.Targets);
        var bigGroup = big.Targets[0];
        Assert.Equal(TargetName, bigGroup.Target);
        Assert.NotNull(bigGroup.Hardware);
        Assert.Equal(3, bigGroup.Candidates.Count);
        foreach (var candidate in new[] { SmallDense(), BigDense(), MoeModel() })
        {
            var row = bigGroup.Candidates.Single(c => c.Model == candidate.Name);
            var (fit, maxCtx) = ExpectedFit(candidate, Profile(65_536));
            Assert.Equal(fit, row.Fit);
            Assert.Equal(maxCtx, row.MaxFitsContext);
            Assert.Equal(candidate.Roles, row.Roles);
            Assert.Equal(candidate.Architecture, row.Architecture);
            Assert.Equal(candidate.TotalParams, row.TotalParams);
            Assert.Equal(candidate.ActiveParams, row.ActiveParams);
            Assert.Equal(candidate.NativeContext, row.NativeContext);
            // Task #169 (item 5): the class metadata passes through from the catalog — the
            // synthetic fixtures carry NO EstimatedWeightsMB (adding one would change their
            // sizing verdicts and break the section-(b) run expectations).
            Assert.Equal(candidate.ModelClass.ToString(), row.ModelClass);
            Assert.Equal(candidate.AllowCpuOffload, row.AllowCpuOffload);
            Assert.Null(row.EstimatedWeightsMB);
        }
        Assert.Equal("Expert", bigGroup.Candidates[0].ModelClass);
        Assert.False(bigGroup.Candidates[0].AllowCpuOffload);
        Assert.Equal("Expert", bigGroup.Candidates[1].ModelClass);
        Assert.False(bigGroup.Candidates[1].AllowCpuOffload);
        Assert.Equal("MoE", bigGroup.Candidates[2].ModelClass);
        Assert.True(bigGroup.Candidates[2].AllowCpuOffload);
        Assert.Equal(BenchmarkCandidateFit.Fits, bigGroup.Candidates[0].Fit);
        Assert.Equal(32_768, bigGroup.Candidates[0].MaxFitsContext);
        // The nativeContext cap: big:27b fits at 32k but its native context is 16k.
        Assert.Equal(BenchmarkCandidateFit.Fits, bigGroup.Candidates[1].Fit);
        Assert.Equal(16_384, bigGroup.Candidates[1].MaxFitsContext);

        // (b) SMALL profile: the large dense model fully prunes (Pruned + maxFitsContext 0)
        // and the endpoint's Pruned set EXACTLY matches the models that a real run only
        // writes as sizing-pruned rows (never measured).
        var smallProfile = Profile(8_192);
        var runnerSmall = CreateRunner(smallProfile, catalog: CandidateTestCatalog(), modelPresent: false);
        var small = runnerSmall.GetBenchmarkCandidates();
        var smallGroup = small.Targets[0];
        foreach (var candidate in new[] { SmallDense(), BigDense(), MoeModel() })
        {
            var row = smallGroup.Candidates.Single(c => c.Model == candidate.Name);
            var (fit, maxCtx) = ExpectedFit(candidate, smallProfile);
            Assert.Equal(fit, row.Fit);
            Assert.Equal(maxCtx, row.MaxFitsContext);
        }
        Assert.Equal(BenchmarkCandidateFit.Pruned, smallGroup.Candidates[1].Fit);
        Assert.Equal(0, smallGroup.Candidates[1].MaxFitsContext);
        Assert.Equal(BenchmarkCandidateFit.Fits, smallGroup.Candidates[0].Fit);
        Assert.Equal(BenchmarkCandidateFit.Fits, smallGroup.Candidates[2].Fit);

        var expectedPrunedInRun = smallGroup.Candidates
            .Where(c => c.Fit == BenchmarkCandidateFit.Pruned)
            .Select(c => c.Model)
            .ToArray();

        // The real run on the same small profile: small:2b + moe:35b measure (2 rungs
        // each = 4 generates — no warmup, task #167; the 32k rung is sizing-pruned);
        // big:27b is sizing-pruned at every rung, never pulled.
        for (var i = 0; i < 4; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }
        Assert.True(runnerSmall.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runnerSmall);
        var runResults = runnerSmall.GetAllResults().Single();
        var neverMeasured = runResults.Results
            .GroupBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .Where(g => !g.Any(r => r.Reason is null))
            .Select(g => g.Key)
            .ToArray();
        Assert.Equal(expectedPrunedInRun.OrderBy(s => s).ToArray(),
            neverMeasured.OrderBy(s => s).ToArray());
        Assert.Single(expectedPrunedInRun);
        Assert.Equal(0, _handler.RequestsByPath("/api/pull").Count(p =>
            JsonNode.Parse(p.Body) is { } node &&
            string.Equals((node as JsonObject)?["model"]?.GetValue<string>(), BigDense().Name, StringComparison.OrdinalIgnoreCase)));

        // (c) NO profile: every model is Assumed (fail-open) with the full ladder capped by
        // the model's native context.
        var runnerNoProfile = CreateRunner(profile: null, catalog: CandidateTestCatalog(), modelPresent: true);
        var noProfile = runnerNoProfile.GetBenchmarkCandidates();
        var noProfileGroup = noProfile.Targets[0];
        Assert.Null(noProfileGroup.Hardware);
        Assert.All(noProfileGroup.Candidates, c => Assert.Equal(BenchmarkCandidateFit.Assumed, c.Fit));
        Assert.Equal(32_768, noProfileGroup.Candidates[0].MaxFitsContext);
        Assert.Equal(16_384, noProfileGroup.Candidates[1].MaxFitsContext); // native cap
        Assert.Equal(32_768, noProfileGroup.Candidates[2].MaxFitsContext);

        // (d) A target with NO catalog models → an empty (never null) candidates array.
        var runnerEmptyCatalog = CreateRunner(profile: null, catalog: new CandidateModelCatalogOptions
        {
            Models = [],
            BenchmarkContextLadder = CandidateTestLadder
        });
        var empty = runnerEmptyCatalog.GetBenchmarkCandidates();
        Assert.Single(empty.Targets);
        Assert.NotNull(empty.Targets[0].Candidates);
        Assert.Empty(empty.Targets[0].Candidates);
    }

    [Fact]
    public void GetBenchmarkCandidates_CuratedDefaultCatalog_ReturnsAll8ModelsWithExactClassMetadata()
    {
        // The DEFAULT catalog (all 8 curated models) on a 96 GB node — every model reports its
        // exact (ModelClass, AllowCpuOffload, EstimatedWeightsMB) pin in catalog order, and at
        // 0.92 × 98_304 = 90_439.68 MiB budget the heaviest 256k residency (Qwen4-35B-A3B:q8:
        // 60_266 + 3_072 KV = 63_338 MiB) still fits, so all 8 = Fits @ 262_144.
        var runner = CreateRunner(Profile(98_304), catalog: new CandidateModelCatalogOptions(), modelPresent: true);
        var response = runner.GetBenchmarkCandidates();
        Assert.Single(response.Targets);
        var group = response.Targets[0];
        var rows = group.Candidates;
        Assert.Equal(12, rows.Count);

        // Exact (ModelClass string, AllowCpuOffload, EstimatedWeightsMB) pins in catalog order.
        Assert.Equal(("MoE", true, 23_859.0), (rows[0].ModelClass, rows[0].AllowCpuOffload, rows[0].EstimatedWeightsMB));
        Assert.Equal(("MoE", true, 40_346.0), (rows[1].ModelClass, rows[1].AllowCpuOffload, rows[1].EstimatedWeightsMB));
        Assert.Equal(("MoE", true, 22_528.0), (rows[2].ModelClass, rows[2].AllowCpuOffload, rows[2].EstimatedWeightsMB));
        Assert.Equal(("MoE", true, 40_960.0), (rows[3].ModelClass, rows[3].AllowCpuOffload, rows[3].EstimatedWeightsMB));
        Assert.Equal(("Expert", false, 12_288.0), (rows[4].ModelClass, rows[4].AllowCpuOffload, rows[4].EstimatedWeightsMB));
        Assert.Equal(("Expert", false, 18_944.0), (rows[5].ModelClass, rows[5].AllowCpuOffload, rows[5].EstimatedWeightsMB));
        Assert.Equal(("MoE", true, 35_422.0), (rows[6].ModelClass, rows[6].AllowCpuOffload, rows[6].EstimatedWeightsMB));
        Assert.Equal(("MoE", true, 60_266.0), (rows[7].ModelClass, rows[7].AllowCpuOffload, rows[7].EstimatedWeightsMB));
        Assert.Equal(("Expert", false, 18_022.0), (rows[8].ModelClass, rows[8].AllowCpuOffload, rows[8].EstimatedWeightsMB));
        Assert.Equal(("Expert", false, 23_450.0), (rows[9].ModelClass, rows[9].AllowCpuOffload, rows[9].EstimatedWeightsMB));
        Assert.Equal(("Expert", false, 16_384.0), (rows[10].ModelClass, rows[10].AllowCpuOffload, rows[10].EstimatedWeightsMB));
        Assert.Equal(("Expert", false, 18_432.0), (rows[11].ModelClass, rows[11].AllowCpuOffload, rows[11].EstimatedWeightsMB));

        // All 12 fit on the 96 GB node at the full 256k ladder rung.
        Assert.All(rows, r => Assert.Equal(BenchmarkCandidateFit.Fits, r.Fit));
        Assert.All(rows, r => Assert.Equal(262_144, r.MaxFitsContext));

        // Task #183 (M3): on the 96 GB node every curated model fits STANDARD at its max
        // surviving rung (262,144) → requiresMmap is false everywhere; the curated
        // mmap-offloadable anchors pass through for the two Qwen4-35B entries only
        // (row order: q4 = index 6, q8 = index 7).
        Assert.All(rows, r => Assert.False(r.RequiresMmap));
        Assert.Equal(10_987.0, rows[6].MmapOffloadableWeightsMB);
        Assert.Equal(20_760.0, rows[7].MmapOffloadableWeightsMB);
        Assert.Null(rows[0].MmapOffloadableWeightsMB);
        Assert.Null(rows[1].MmapOffloadableWeightsMB);
        Assert.Null(rows[2].MmapOffloadableWeightsMB);
        Assert.Null(rows[3].MmapOffloadableWeightsMB);
        Assert.Null(rows[4].MmapOffloadableWeightsMB);
        Assert.Null(rows[5].MmapOffloadableWeightsMB);
        Assert.Null(rows[8].MmapOffloadableWeightsMB);
        Assert.Null(rows[9].MmapOffloadableWeightsMB);
        Assert.Null(rows[10].MmapOffloadableWeightsMB);
        Assert.Null(rows[11].MmapOffloadableWeightsMB);
    }

    // ------------------------------------------------------------------
    //  Task #167: empirical ladder, Modelfile cap removal, fixed-size prompt, cold-start
    //  eviction (evict → measure)
    // ------------------------------------------------------------------

    /// <summary>
    /// A 2B dense model with the curated NativeContext (262_144) that FITS at every ladder
    /// rung on a 96 GB fast-memory node (weights 953.7 MiB + KV 73_728 MiB @ 256k = 74_681.7
    /// MiB &lt; 92% × 98_304 = 90_439.7 MiB).
    /// </summary>
    private static CandidateModel WideModel(string name) => new(
        name, [UsageRole.AgenticChat], "Dense",
        TotalParams: 2_000_000_000, ActiveParams: null,
        "q4", 4, Layers: 36, KvHeads: 8, HeadDim: 256,
        NativeContext: 262_144, DefaultContext: 131_072);

    [Fact]
    public void DefaultLadder_IsTheEmpiricalBreakpoints()
    {
        // A1 (task #167): the old ladder { 16384, 32768, 49152, 65536, 131072, 184320,
        // 262144 } lacked the 96k/160k/192k decision boundaries and carried the 16k start /
        // 180k rung that match no empirical breakpoint.
        var ladder = new CandidateModelCatalogOptions().BenchmarkContextLadder;
        Assert.Equal([32_768, 49_152, 65_536, 98_304, 131_072, 163_840, 196_608, 262_144],
            ladder.ToArray());
        // 131072 (128k) is the downstream role-eligibility floor — explicitly present.
        Assert.Contains(131_072, ladder);
    }

    [Fact]
    public async Task ModelfileNumCtx_DoesNotCapTheLadder_UpToNativeContext()
    {
        // A2 (task #167): the Modelfile PARAMETER num_ctx (here 65536 — the exact shape
        // ModelMetadataParser.ParseNumCtx matches) used to cap effectiveMaxCtx and SILENTLY
        // produced NO rows above 65536. Now only candidate.NativeContext (refined downward
        // by the live GGUF context_length — absent here) caps the ladder.
        var wide = WideModel("wide:2b");
        var options = new CandidateModelCatalogOptions
        {
            Models = [wide],
            BenchmarkContextLadder = [32_768, 65_536, 98_304, 131_072, 163_840, 196_608, 262_144]
        };

        // The /api/show response declares Modelfile num_ctx 65536 and NO model_info (no
        // GGUF cap → NativeContext 262_144 governs).
        _catalogClient
            .Setup(c => c.GetShowAsync(TargetUrl, wide.Name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject
            {
                ["parameters"] = "num_ctx 65536\nnum_predict 2048\n"
            });

        var runner = CreateRunner(Profile(98_304), catalog: options, modelPresent: false);
        for (var i = 0; i < 7; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);

        // Measured rows exist for ALL rungs up to 262144 — including 131072/163840/196608
        // and 262144, the ones the old Modelfile cap silently dropped.
        Assert.Equal([32_768, 65_536, 98_304, 131_072, 163_840, 196_608, 262_144],
            results.Results.Select(r => r.NumCtx).ToArray());
        Assert.All(results.Results, r => Assert.True(r.Viable));
        Assert.Equal(7, _handler.GenerateCallCount);

        // Every measurement body carries its rung's FULL options.num_ctx (ascending).
        var bodies = _handler.RequestsByPath("/api/generate")
            .Select(r => JsonNode.Parse(r.Body) as JsonObject)
            .ToList();
        Assert.Equal(7, bodies.Count);
        for (var i = 0; i < bodies.Count; i++)
        {
            Assert.Equal(results.Results[i].NumCtx, bodies[i]?["options"]?["num_ctx"]?.GetValue<int>());
        }
    }

    [Fact]
    public async Task GgufContextLength_BelowNativeContext_CapsTheLadder()
    {
        // A3 (task #167): the live GGUF architectural ceiling
        // (model_info["*.context_length"]) is the ONLY cap signal — here 98304 below
        // NativeContext 262_144 → NO measurement rows above 98304 (GenerateCallCount =
        // surviving rungs only). The control candidate (show → null, fail-soft) is NOT
        // capped: NativeContext governs and the full ladder is measured.
        var capped = WideModel("capped:2b");
        var uncapped = WideModel("uncapped:2b");
        var ladder = new CandidateModelCatalogOptions().BenchmarkContextLadder; // the 8 empirical rungs
        var options = new CandidateModelCatalogOptions
        {
            Models = [capped, uncapped],
            BenchmarkContextLadder = ladder
        };

        _catalogClient
            .Setup(c => c.GetShowAsync(TargetUrl, capped.Name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject
            {
                ["model_info"] = new JsonObject { ["test.context_length"] = 98_304 }
            });
        // uncapped:2b falls through to the constructor default → show null (fail-soft).

        var runner = CreateRunner(Profile(98_304), catalog: options, modelPresent: false);
        // capped: 4 rungs (≤ 98304) + uncapped: all 8 rungs = 12 measurement generates.
        for (var i = 0; i < 12; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(12, _handler.GenerateCallCount);

        var cappedRows = results.Results.Where(r => r.Model == capped.Name).ToArray();
        Assert.Equal([32_768, 49_152, 65_536, 98_304], cappedRows.Select(r => r.NumCtx).ToArray());
        Assert.All(cappedRows, r => Assert.True(r.Viable));

        // The control candidate is NOT capped: it measures the full ladder up to 262144.
        var uncappedRows = results.Results.Where(r => r.Model == uncapped.Name).ToArray();
        Assert.Equal(ladder.ToArray(), uncappedRows.Select(r => r.NumCtx).ToArray());
        Assert.Contains(uncappedRows, r => r.NumCtx == 262_144);
    }

    [Fact]
    public void BuildFillerPrompt_IsFixedSize_AndRungInvariant()
    {
        // A4 (task #167): the old BuildFillerPrompt(262144) built a ~262k-token
        // multi-megabyte string (whose prefill alone exceeded the 5-minute GenerateTimeout).
        // Now: the SAME bounded (~768 estimated tokens) real-text prompt at every rung.
        var runner = CreateRunner(Profile(32_768), modelPresent: true);

        var small = runner.BuildFillerPrompt(32_768);
        var large = runner.BuildFillerPrompt(262_144);

        // Byte-identical across rungs.
        Assert.Equal(small, large);

        // Bounded: ~768 estimated tokens (4 chars = 1 token in the FixedTokenEstimator),
        // inside the ~512–1,024 window, far below the old prompt size, with the benchmark
        // suffix.
        var estimatedTokens = new FixedTokenEstimator().EstimateTokens([large]);
        Assert.InRange(estimatedTokens, 512, 1_024);
        Assert.True(large.Length < 16_000, $"filler prompt unbounded: {large.Length} chars");
        Assert.EndsWith("Summarize the above text in one paragraph. Begin now:", large);

        // O(1) build: a reintroduced O(numCtx) scaling must not slip back in.
        var sw = Stopwatch.StartNew();
        _ = runner.BuildFillerPrompt(262_144);
        Assert.True(sw.ElapsedMilliseconds < 50, $"filler build took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Eviction_IsSentBeforeEveryMeasuredRung_AndThePreviousCandidateBetweenThem()
    {
        // A5 (task #167, design D3): the old code NEVER called UnloadModelAsync — Ollama's
        // default 5-minute keep-alive kept the previous candidate's weights + KV resident
        // during the next candidate's cold loads (distorted offloading / spurious OOMs).
        // Now: one eviction immediately before EVERY measured rung of the current
        // candidate, plus one eviction of the previously measured candidate before a new
        // candidate's first rung.
        var evictionOrder = new List<string>();
        _catalogClient
            .Setup(c => c.UnloadModelAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string?, string, CancellationToken>((url, model, ct) => evictionOrder.Add(model ?? ""))
            .ReturnsAsync(true);

        var runner = CreateRunner(Profile(65_536), catalog: TwoModelCatalog(), modelPresent: false);
        // Two models × 2 measured rungs = 4 measurement generates (no warmup).
        for (var i = 0; i < 4; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(4, _handler.GenerateCallCount);
        Assert.All(results.Results, r => Assert.True(r.Viable));

        // bench:27b (measured FIRST, 2 rungs): 2 per-rung + 1 cross-candidate (it is
        // evicted before small:4b's first rung) = 3. small:4b (measured SECOND, 2 rungs):
        // 2 per-rung = 2.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, TestModel.Name, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "small:4b", It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        // Ordering: [bench:27b, bench:27b, (cross) bench:27b, small:4b, small:4b] — the
        // cross-candidate call for small:4b carries bench:27b's name, and every measured
        // rung is preceded by an eviction of the model being measured.
        Assert.Equal(
            [TestModel.Name, TestModel.Name, TestModel.Name, "small:4b", "small:4b"],
            evictionOrder);
    }

    [Fact]
    public async Task Eviction_FailSoft_RunStillCompletes()
    {
        // A5 (task #167, design D1): an eviction that does not land (the catalog client
        // reports false) NEVER fails the run — it only distorts VRAM residency for that
        // rung; the next rung's own eviction re-attempts for the same model.
        _catalogClient
            .Setup(c => c.UnloadModelAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(2, results.Results.Count);
        Assert.All(results.Results, r => Assert.True(r.Viable));
        // Both rungs still got their evict-before-measure call.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, TestModel.Name, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    // ------------------------------------------------------------------
    //  Task #174: live progress, streaming pull, incremental partial rows
    // ------------------------------------------------------------------

    /// <summary>
    /// Polls (10 ms ticks, deterministic bounds — no sleeps above 10 ms) until the sync
    /// <paramref name="condition"/> holds; asserts the named observation happened in time.
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 8_000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(10);
        }
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    [Fact]
    public async Task StreamingPull_PublishesLiveDownloadingModelProgress_WithPerDigestAggregation()
    {
        // The daemon stream: manifest + two layer digests (aaa: 10 MB with 1 MB done,
        // bbb: 1 MB fully done), then success. The handler stalls AFTER the four progress
        // lines, so the test can assert the LIVE DownloadingModel progress mid-stream.
        var runner = CreateRunner(Profile(32_768), modelPresent: false);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetPullGate(gate);
        _handler.EnqueuePullResponse(
            "{\"status\":\"pulling manifest\"}\n" +
            "{\"status\":\"verifying sha256 digest\",\"digest\":\"sha256:aaa\",\"total\":10485760,\"completed\":0}\n" +
            "{\"status\":\"pulling 34%\",\"digest\":\"sha256:aaa\",\"total\":10485760,\"completed\":1048576}\n" +
            "{\"status\":\"pulling 90%\",\"digest\":\"sha256:bbb\",\"total\":1048576,\"completed\":1048576}\n" +
            "{\"status\":\"success\"}",
            linesBeforeGate: 4);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            // The gate holds the stream after the four head lines — wait until ALL of them
            // have been consumed (the per-digest aggregation reached its final pre-gate value).
            await WaitUntilAsync(
                () => runner.GetAllResults().FirstOrDefault() is { Progress.TotalBytes: 11_534_336, Progress.CompletedBytes: 2_097_152 },
                "the aggregated DownloadingModel progress (all four pre-gate lines consumed)");

            // Per-digest aggregation (ollama-CLI style): Σ of the LATEST per-digest values →
            // completed 2,097,152 / total 11,534,336 → 18% (floor of 18.18…).
            var progress = runner.GetAllResults().Single().Progress!;
            Assert.Equal(BenchmarkPhase.DownloadingModel, progress.Phase);
            Assert.Equal(TestModel.Name, progress.Model);
            Assert.Equal("pulling 90%", progress.Detail);
            Assert.Equal(2_097_152, progress.CompletedBytes);
            Assert.Equal(11_534_336, progress.TotalBytes);
            Assert.Equal("Downloading bench:27b (18% · 2 MB / 11 MB)", progress.Message);
        }
        finally
        {
            _handler.ReleasePullGate();
        }

        await WaitUntilRunCompleteAsync(runner);
        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Null(results.Progress); // a terminal row carries no live progress
        Assert.Equal(2, results.Results.Count);
    }

    [Fact]
    public async Task PullErrorLine_IsPullFailureRow_AndClearsProgress()
    {
        // A daemon {"error": "…"} line anywhere in the NDJSON stream fails the pull → the
        // target ends Failed with the error:pull row and NO live progress.
        var runner = CreateRunner(Profile(32_768), modelPresent: false);
        _handler.EnqueuePullResponse(
            "{\"status\":\"pulling manifest\"}\n" +
            "{\"error\":\"model not found on registry\"}");

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Failed, results.Status);
        var row = results.Results.Single();
        Assert.False(row.Viable);
        Assert.Equal("error:pull", row.Reason);
        Assert.Null(results.Progress);
    }

    [Fact]
    public async Task PullStreamStall_AfterHeaders_IsBoundedByPullTimeout_RecordsPullFailure()
    {
        // Task #216: the pull deadline must bound the ENTIRE streaming pull — the "Benchmark"
        // HttpClient has an infinite timeout and ResponseHeadersRead means a stalled post-200
        // body stream would otherwise hang the single-flight runner forever. The stall here is
        // honored ONLY by the READ-side token (deliberately NOT the shared FakeHandler gate,
        // which holds on the SendAsync token that was already correct pre-fix — a false green).
        // Pre-fix: the reads observe the outer ct (never cancelled) → the bounded wait below
        // throws TimeoutException (test FAILS, but never hangs). Post-fix: the 250 ms pull
        // deadline cancels the read → PullResult.Failed → the error:pull row, run Failed.
        var runner = CreateRunner(
            Profile(32_768),
            modelPresent: false,
            handler: new StalledPullHandler(),
            pullTimeout: TimeSpan.FromMilliseconds(250));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner, 5_000);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Failed, results.Status);
        var row = results.Results.Single();
        Assert.False(row.Viable);
        Assert.Equal("error:pull", row.Reason);
        Assert.Null(results.Progress);
    }

    /// <summary>
    /// Task #216 test fixture: answers every request with 200 OK + a body stream that NEVER
    /// produces data and is broken ONLY by the cancellation token passed to the READ call.
    /// </summary>
    private sealed class StalledPullHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StalledStreamContent()
            });
        }
    }

    private sealed class StalledStreamContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await new StallStream().CopyToAsync(stream, CancellationToken.None).ConfigureAwait(false);
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            return Task.FromResult<Stream>(new StallStream());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            // Nothing to release — the stream faults before ever producing data.
        }
    }

    /// <summary>
    /// A stream whose async reads block forever UNLESS the read-side token is cancelled
    /// (both ReadAsync overloads are honored so the test is red/green-correct regardless
    /// of which overload StreamReader invokes on the target runtime).
    /// </summary>
    private sealed class StallStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask<int>(BlockUntilReadCancelledAsync(cancellationToken));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return BlockUntilReadCancelledAsync(cancellationToken);
        }

        /// <summary>
        /// Never completes unless the READ-side token fires; awaiting the cancelled delay
        /// task propagates <see cref="OperationCanceledException"/> (the production catch
        /// maps it to <c>PullResult.Failed</c> when the caller token is not cancelled).
        /// </summary>
        private static async Task<int> BlockUntilReadCancelledAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Timeout.InfiniteTimeSpan delay completed unexpectedly.");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Unreachable from StreamReader's async read path.
            throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SingleLinePullResponse_IsValidOneLineNdJson_AndSucceeds()
    {
        // The pre-#174 daemon shape — a single-line {"status":"success"} body — IS valid
        // one-line NDJSON and terminates the streaming loop exactly as before.
        var runner = CreateRunner(Profile(32_768), modelPresent: false);
        _handler.EnqueuePullResponse("{\"status\":\"success\"}");
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(2, results.Results.Count);
        Assert.All(results.Results, r => Assert.True(r.Viable));
    }

    [Fact]
    public async Task PhaseTransitions_TwoTargets_QueuedCheckingDownloadingBenchmarking_TerminalNull()
    {
        // The full phase ladder, observed deterministically: the run drains targets
        // sequentially, so while node-a is frozen at a gated point, node-b stays in the
        // Queued phase written by TryStartRun.
        const string urlA = "http://node-a:11434";
        const string urlB = "http://node-b:11434";
        var options2 = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "node-a", Url = urlA },
                new OllamaTargetOptions { Name = "node-b", Url = urlB }
            ]
        };

        _fleetHardware.Setup(f => f.GetProfile(It.IsAny<string>())).Returns(Profile(32_768));

        // node-a: /api/tags BLOCKS on gateA → the run freezes in the CheckingModel phase.
        var gateA = new TaskCompletionSource<JsonArray>(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalogClient
            .Setup(c => c.GetTagsAsync(urlA, It.IsAny<CancellationToken>()))
            .Returns(() => gateA.Task);

        // node-a's pull: the manifest line, then a mid-stream STALL (DownloadingModel gate).
        var pullGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetPullGate(pullGate);
        _handler.EnqueuePullResponse(
            "{\"status\":\"pulling manifest\"}\n" +
            "{\"status\":\"success\"}",
            linesBeforeGate: 1);

        // node-a's rung-1 measurement generate is gated → freezes in Benchmarking rung 1.
        _handler.EnqueueGenerateGate(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        // 4 measurement responses: node-a 16k/32k, then node-b 16k/32k (node-b pulls the
        // default single-line success body — its NDJSON compatibility is covered there).
        for (var i = 0; i < 4; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }

        var runner = new MicroBenchmarkRunner(
            MsOptions.Create(new CandidateModelCatalogOptions
            {
                Models = [TestModel],
                BenchmarkContextLadder = [16_384, 32_768]
            }),
            _fleetHardware.Object,
            new FixedTokenEstimator(),
            new TestOptionsMonitor<OllamaRouterOptions>(options2),
            _catalogClient.Object,
            new HttpClient(_handler),
            _lifetime.Object,
            NullLogger<MicroBenchmarkRunner>.Instance,
            Path.Combine(_stateDirectory, "benchmarks.json"),
            Path.Combine(_stateDirectory, "targets-speed.json"));

        BenchmarkTargetResult? A() => runner.GetAllResults().FirstOrDefault(r => r.Target == "node-a");
        BenchmarkTargetResult? B() => runner.GetAllResults().FirstOrDefault(r => r.Target == "node-b");

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            // node-a freezes in CheckingModel (the /api/tags presence check is gated);
            // node-b is still Queued (no work started for it yet).
            await WaitUntilAsync(() => A()?.Progress?.Phase == BenchmarkPhase.CheckingModel, "node-a to reach CheckingModel");
            Assert.Equal($"Checking {TestModel.Name}…", A()!.Progress!.Message);
            Assert.Equal(TestModel.Name, A()!.Progress!.Model);
            Assert.Equal(BenchmarkPhase.Queued, B()!.Progress!.Phase);
            Assert.Equal("Queued", B()!.Progress!.Message);
            Assert.Null(B()!.Progress!.Model);

            // Release the tags check → the streaming pull begins and STALLS after the
            // manifest line (no bytes aggregated yet → the detail-only download message).
            gateA.TrySetResult(new JsonArray());
            await WaitUntilAsync(() => A()?.Progress?.Phase == BenchmarkPhase.DownloadingModel, "node-a to reach DownloadingModel");
            Assert.Equal("pulling manifest", A()!.Progress!.Detail);
            Assert.Equal(0, A()!.Progress!.CompletedBytes);
            Assert.Equal(0, A()!.Progress!.TotalBytes);
            Assert.Equal($"Downloading {TestModel.Name} (pulling manifest)", A()!.Progress!.Message);

            // Release the pull → node-a inspects, self-evicts and reaches Benchmarking
            // rung 1, where the first measurement generate is gated.
            _handler.ReleasePullGate();
            await WaitUntilAsync(() => A()?.Progress?.Phase == BenchmarkPhase.Benchmarking, "node-a to reach Benchmarking");
            var pA = A()!.Progress!;
            Assert.Equal(16_384, pA.NumCtx);
            Assert.Equal(0, pA.CandidateIndex);
            Assert.Equal(1, pA.CandidateCount);
            Assert.Equal(0, pA.RungIndex);
            Assert.Equal(2, pA.RungCount);
            Assert.Equal($"Benchmarking {TestModel.Name} @ 16384 ctx (model 1/1, rung 1/2)", pA.Message);
        }
        finally
        {
            gateA.TrySetResult(new JsonArray());
            _handler.ReleasePullGate();
            _handler.ReleaseGenerateGate();
        }

        await WaitUntilRunCompleteAsync(runner);

        var all = runner.GetAllResults();
        Assert.Equal(2, all.Count);
        Assert.All(all, r => Assert.Equal(BenchmarkRunStatus.Succeeded, r.Status));
        Assert.All(all, r => Assert.Null(r.Progress)); // terminal rows carry no live progress
        Assert.All(all, r => Assert.Equal(2, r.Results.Count));
    }

    [Fact]
    public async Task IncrementalPartialResults_AreVisibleWhileTargetStillRunning()
    {
        // The measured rows stream to the polling clients LIVE: rung 1's row is visible
        // while rung 2 is still in flight (the target is Running with a partial snapshot).
        var runner = CreateRunner(Profile(32_768), modelPresent: true);

        // Two one-shot gates: rung 1 and rung 2 of the same candidate are gated in sequence.
        _handler.EnqueueGenerateGate(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _handler.EnqueueGenerateGate(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            // Rung 1 in flight (gated): nothing measured yet → the partial is still empty.
            await WaitUntilAsync(() => _handler.GenerateCallCount == 1, "rung 1 to start");
            var whileRung1 = runner.GetAllResults().Single();
            Assert.Equal(BenchmarkRunStatus.Running, whileRung1.Status);
            Assert.Empty(whileRung1.Results);
            Assert.Equal(BenchmarkPhase.Benchmarking, whileRung1.Progress!.Phase);
            Assert.Equal(16_384, whileRung1.Progress!.NumCtx);
            Assert.Equal(0, whileRung1.Progress!.RungIndex);

            // Release rung 1 → its row is published IMMEDIATELY (partial snapshot #1) and
            // rung 2 starts (gated).
            _handler.ReleaseGenerateGate();
            await WaitUntilAsync(() => _handler.GenerateCallCount == 2, "rung 2 to start");

            var whileRung2 = runner.GetAllResults().Single();
            Assert.Equal(BenchmarkRunStatus.Running, whileRung2.Status);
            var partialRow = Assert.Single(whileRung2.Results); // the 16k row is visible LIVE
            Assert.Equal(16_384, partialRow.NumCtx);
            Assert.True(partialRow.Viable);
            Assert.Null(partialRow.Reason);
            Assert.Equal(1, whileRung2.Progress!.RungIndex); // rung 2 in flight
            Assert.Equal(32_768, whileRung2.Progress!.NumCtx);
        }
        finally
        {
            _handler.ReleaseGenerateGate();
        }

        await WaitUntilRunCompleteAsync(runner);
        var final = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, final.Status);
        Assert.Equal(2, final.Results.Count);
        Assert.Null(final.Progress);
    }

    [Fact]
    public async Task Cancellation_MidPull_MarksTargetCancelled_AndClearsProgress()
    {
        // Cancelling the host while the pull stream is in flight: the target must reach
        // Cancelled (not stuck in Running) and its live progress entry must be dropped.
        var statePath = Path.Combine(_stateDirectory, "benchmarks.json");
        var capturingLifetime = new CapturingLifetime();
        _fleetHardware.Setup(f => f.GetProfile(It.IsAny<string>())).Returns(Profile(32_768));

        var pullGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetPullGate(pullGate);
        _handler.EnqueuePullResponse(
            "{\"status\":\"pulling manifest\"}\n" +
            "{\"status\":\"success\"}",
            linesBeforeGate: 1);

        var runner = new MicroBenchmarkRunner(
            MsOptions.Create(new CandidateModelCatalogOptions
            {
                Models = [TestModel],
                BenchmarkContextLadder = [16_384, 32_768]
            }),
            _fleetHardware.Object,
            new FixedTokenEstimator(),
            new TestOptionsMonitor<OllamaRouterOptions>(_options),
            _catalogClient.Object,
            new HttpClient(_handler),
            capturingLifetime,
            NullLogger<MicroBenchmarkRunner>.Instance,
            statePath,
            Path.Combine(_stateDirectory, "targets-speed.json"));

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            await WaitUntilAsync(
                () => runner.GetAllResults().FirstOrDefault()?.Progress?.Phase == BenchmarkPhase.DownloadingModel,
                "the DownloadingModel phase");

            // Simulate the host stopping while the pull stream is mid-flight.
            capturingLifetime.StopApplication();
        }
        finally
        {
            _handler.ReleasePullGate();
        }

        await WaitUntilAsync(
            // The terminal in-memory state is set BEFORE the runner thread writes
            // benchmarks.json (PersistStateSafe runs after the state write), so the wait must
            // cover the FULL transaction — terminal state AND the persisted "Cancelled" row —
            // or the final unguarded File.ReadAllText below can race the write under
            // full-suite parallel load (flake observed 2026-11-29).
            () => runner.GetAllResults().FirstOrDefault() is { } r && r.Status != BenchmarkRunStatus.Running &&
                  File.Exists(statePath) && File.ReadAllText(statePath).Contains("\"Cancelled\""),
            "the terminal state and its persisted benchmarks.json");

        var result = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Cancelled, result.Status);
        Assert.Null(result.Progress); // the cancelled target's live progress is cleared
        Assert.Contains("\"Cancelled\"", File.ReadAllText(statePath));
    }

    [Fact]
    public void GetBenchmarkCandidates_ForwardsBenchmarksAndOmitsWhenNull_InClientJsonContext()
    {
        _fleetHardware.Setup(f => f.GetProfile("Local")).Returns(Profile(16_384));

        var benchmark = new CandidateModelBenchmark(
            Name: "NightCodeForge-v1",
            Score: 0.81,
            InputTokens: 150_000,
            CachedInputTokens: 900_000,
            OutputTokens: 42_000,
            DurationSeconds: 1_500.0,
            OutputTokensPerSecond: 60.0,
            Hardware: "Evo-X2 96GB ROCm",
            InputTokensPerSecond: 140.0);

        var modelWithBenchmarks = TestModel with { Benchmarks = [benchmark] };
        var modelWithoutBenchmarks = new CandidateModel(
            "no-bench:q4", [UsageRole.BasicModel], "MoE",
            20_000_000_000, 2_000_000_000, "Q4", 4, 32, 2, 128, 131_072, 65_536,
            CandidateModelClass.MoE, AllowCpuOffload: true);

        var runner = new MicroBenchmarkRunner(
            MsOptions.Create(new CandidateModelCatalogOptions
            {
                Models = [modelWithBenchmarks, modelWithoutBenchmarks],
                BenchmarkContextLadder = [32_768, 65_536]
            }),
            _fleetHardware.Object,
            new FixedTokenEstimator(),
            new TestOptionsMonitor<OllamaRouterOptions>(_options),
            _catalogClient.Object,
            new HttpClient(_handler),
            new CapturingLifetime(),
            NullLogger<MicroBenchmarkRunner>.Instance,
            Path.Combine(_stateDirectory, "benchmarks.json"),
            Path.Combine(_stateDirectory, "targets-speed.json"));

        var response = runner.GetBenchmarkCandidates();
        var localTarget = Assert.Single(response.Targets);
        Assert.Equal(2, localTarget.Candidates.Count);
        Assert.NotNull(localTarget.Candidates[0].Benchmarks);
        Assert.Equal(benchmark, Assert.Single(localTarget.Candidates[0].Benchmarks!));
        Assert.Null(localTarget.Candidates[1].Benchmarks);

        var json = JsonSerializer.Serialize(response, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.RouterBenchmarkCandidatesResponse);
        var doc = JsonNode.Parse(json)!;
        var candidatesJson = doc["targets"]![0]!["candidates"]!.AsArray();
        Assert.NotNull(candidatesJson[0]!["benchmarks"]);
        Assert.False(candidatesJson[1]!.AsObject().ContainsKey("benchmarks"));

        var roundTripped = JsonSerializer.Deserialize(json, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.RouterBenchmarkCandidatesResponse);
        Assert.Equal(benchmark, Assert.Single(roundTripped!.Targets[0].Candidates[0].Benchmarks!));
    }

    // ------------------------------------------------------------------
    //  Task #182 wire facts: mmap fields omitted at defaults (byte-stable
    //  candidate-plan JSON in PR 1), present with exact names when set.
    // ------------------------------------------------------------------

    [Fact]
    public void CandidateModel_MmapOffloadableWeightsMB_OmittedWhenNull_PresentWhenSet_ServerJsonContext()
    {
        // The server context is WriteIndented — assert via JsonNode (format-agnostic).
        var withMmap = TestModel with { MmapOffloadableWeightsMB = 10_987.0 };
        var json = JsonSerializer.Serialize(withMmap, OllamaRouterJsonSerializerContext.Default.CandidateModel);
        Assert.Equal(10_987.0, JsonNode.Parse(json)!.AsObject()["mmapOffloadableWeightsMB"]!.GetValue<double>());

        // Default → the key is absent (old persisted/remote shapes stay untouched).
        var defaultJson = JsonSerializer.Serialize(TestModel, OllamaRouterJsonSerializerContext.Default.CandidateModel);
        Assert.False(JsonNode.Parse(defaultJson)!.AsObject().ContainsKey("mmapOffloadableWeightsMB"));

        var roundTripped = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.CandidateModel);
        Assert.NotNull(roundTripped);
        Assert.Equal(withMmap.Name, roundTripped!.Name);
        Assert.Equal(10_987.0, roundTripped.MmapOffloadableWeightsMB);
    }

    [Fact]
    public void CandidateSizingEstimate_MmapFields_OmittedWhenDefault_PresentWhenSet_ServerJsonContext()
    {
        // Shape pin: CandidateSizingEstimate is registered on the server serializer context
        // (defensively — it is not on any wire response today).
        var plain = new CandidateSizingEstimate(1.0, 2.0, 3.0, 4.0, 8_192, MemoryFitStatus.Fits, null);
        var plainDoc = JsonNode.Parse(
            JsonSerializer.Serialize(plain, OllamaRouterJsonSerializerContext.Default.CandidateSizingEstimate))!.AsObject();
        Assert.False(plainDoc.ContainsKey("requiresMmap"));
        Assert.False(plainDoc.ContainsKey("mmapTotalRequiredMB"));

        var mmap = plain with { RequiresMmap = true, MmapTotalRequiredMB = 44_626.0 };
        var mmapJson = JsonSerializer.Serialize(mmap, OllamaRouterJsonSerializerContext.Default.CandidateSizingEstimate);
        var mmapDoc = JsonNode.Parse(mmapJson)!.AsObject();
        Assert.True(mmapDoc["requiresMmap"]!.GetValue<bool>());
        Assert.Equal(44_626.0, mmapDoc["mmapTotalRequiredMB"]!.GetValue<double>());

        // No list members → structural record equality is safe here.
        var roundTripped = JsonSerializer.Deserialize(mmapJson, OllamaRouterJsonSerializerContext.Default.CandidateSizingEstimate);
        Assert.Equal(mmap, roundTripped);
    }

    [Fact]
    public void RouterBenchmarkCandidateModel_MmapWireFields_OmittedWhenDefault_PresentWhenSet_ClientJsonContext()
    {
        var withMmap = new RouterBenchmarkCandidateModel(
            "jetelain/Qwen4-35B-A3B:q8", [UsageRole.BasicModel], "UD-Q8_K_XL", "MoE",
            56_400_000_000, 3_000_000_000, 262_144, BenchmarkCandidateFit.Fits, 262_144,
            "MoE", true, 60_266.0, null,
            RequiresMmap: true, MmapOffloadableWeightsMB: 20_760.0);

        var json = JsonSerializer.Serialize(
            withMmap, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.RouterBenchmarkCandidateModel);
        var doc = Assert.IsType<JsonObject>(JsonNode.Parse(json));
        Assert.True(doc["requiresMmap"]!.GetValue<bool>());
        Assert.Equal(20_760.0, doc["mmapOffloadableWeightsMB"]!.GetValue<double>());

        // Field-wise round-trip pins (whole-record equality would compare the constructed
        // collection expression against the deserialized List<T> by reference).
        var roundTripped = JsonSerializer.Deserialize(
            json, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.RouterBenchmarkCandidateModel);
        Assert.NotNull(roundTripped);
        Assert.Equal(withMmap.Model, roundTripped!.Model);
        Assert.Equal(withMmap.RequiresMmap, roundTripped.RequiresMmap);
        Assert.Equal(withMmap.MmapOffloadableWeightsMB, roundTripped.MmapOffloadableWeightsMB);

        // Defaults → both keys absent (the byte-identical pre-#182 row shape).
        var defaults = new RouterBenchmarkCandidateModel(
            "m", [UsageRole.BasicModel], "q4", "MoE", 1, 1, 4_096, BenchmarkCandidateFit.Fits, 4_096);
        var defaultsJson = JsonSerializer.Serialize(
            defaults, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.RouterBenchmarkCandidateModel);
        var defaultsDoc = Assert.IsType<JsonObject>(JsonNode.Parse(defaultsJson));
        Assert.False(defaultsDoc.ContainsKey("requiresMmap"));
        Assert.False(defaultsDoc.ContainsKey("mmapOffloadableWeightsMB"));
    }

    [Fact]
    public void GetBenchmarkCandidates_CuratedCatalogWithMmapMetadata_EmitsPopulatedMmapKeys_InClientJsonContext()
    {
        // Task #183 (M1 — INVERTS the PR-1 byte-stability guarantee, deliberately): on a
        // profile where the curated q8 entry flips to Fits-via-mmap INTERNALLY (60 416 MiB
        // unified: standard 63 338 > limit 55 582.72, mmap 44 626.0 ≤ limit), the candidate
        // plan now EMITS the populated mmap keys: q8's max surviving rung (262 144) is
        // mmap-required → requiresMmap: true + mmapOffloadableWeightsMB: 20760; q4 fits
        // STANDARD at its max (35 422 + 3 072 KV = 38 494 ≤ 55 582.72) →
        // mmapOffloadableWeightsMB: 10987 but NO requiresMmap key; the other six curated
        // rows carry neither key (no offloadable Engram weights).
        var runner = CreateRunner(
            Profile(60_416, systemRamMB: 65_536, unified: true),
            new CandidateModelCatalogOptions
            {
                Models = CandidateModelCatalogOptions.DefaultModels,
                BenchmarkContextLadder = CandidateModelCatalogOptions.DefaultBenchmarkContextLadder
            });

        var response = runner.GetBenchmarkCandidates();
        var localTarget = Assert.Single(response.Targets);
        var q8 = Assert.Single(localTarget.Candidates, c => c.Model == "jetelain/Qwen4-35B-A3B:q8");
        // EvaluateCandidateFit already counts Fits-with-mmap rungs as surviving →
        // MaxFitsContext flips automatically with ZERO runner changes.
        Assert.Equal(BenchmarkCandidateFit.Fits, q8.Fit);
        Assert.Equal(262_144, q8.MaxFitsContext);
        // Task #183: the rung AT the max surviving context requires mmap → the wire flag is true.
        Assert.True(q8.RequiresMmap);
        Assert.Equal(20_760.0, q8.MmapOffloadableWeightsMB);

        var q4 = Assert.Single(localTarget.Candidates, c => c.Model == "jetelain/Qwen4-35B-A3B:q4");
        Assert.False(q4.RequiresMmap);
        Assert.Equal(10_987.0, q4.MmapOffloadableWeightsMB);

        var json = JsonSerializer.Serialize(
            response, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.RouterBenchmarkCandidatesResponse);
        var doc = JsonNode.Parse(json)!;
        var seen = 0;
        foreach (var candidateNode in doc["targets"]![0]!["candidates"]!.AsArray())
        {
            var candidate = candidateNode!.AsObject();
            var name = candidate["model"]!.GetValue<string>();
            seen++;
            switch (name)
            {
                case "jetelain/Qwen4-35B-A3B:q8":
                    Assert.True(candidate["requiresMmap"]!.GetValue<bool>());
                    Assert.Equal(20_760.0, candidate["mmapOffloadableWeightsMB"]!.GetValue<double>());
                    break;
                case "jetelain/Qwen4-35B-A3B:q4":
                    Assert.False(candidate.ContainsKey("requiresMmap"));
                    Assert.Equal(10_987.0, candidate["mmapOffloadableWeightsMB"]!.GetValue<double>());
                    break;
                default:
                    // The other six curated rows carry NEITHER key (no mmap metadata).
                    Assert.False(candidate.ContainsKey("requiresMmap"));
                    Assert.False(candidate.ContainsKey("mmapOffloadableWeightsMB"));
                    break;
            }
        }

        Assert.Equal(12, seen);
    }

    // ------------------------------------------------------------------
    //  Task #183: SSD Engram offloading — use_mmap rungs, NVMe page-cache
    //  warmup, bounded reactive OOM recovery & the useMmap wire field
    // ------------------------------------------------------------------

    [Fact]
    public async Task MmapRung_WarmupThenMeasured_UseMmapInBothBodies_RowUseMmapTrue()
    {
        // Task #183 AC#1: a sizing-required (mmap) rung performs exactly 1 eviction → 1
        // unmeasured warmup generate (num_predict: 16, use_mmap: true) → 1 measured generate
        // (num_predict: 64, use_mmap: true); NO eviction between warmup and measurement; the
        // row records UseMmap: true; the in-flight progress carries the " (mmap)" suffix.
        // 60,416 MiB unified: q8 standard 63,338 > limit 55,582.72, mmap 44,626.0 ≤ limit
        // → EVERY rung is Fits + RequiresMmap.
        var runner = CreateRunner(
            Profile(60_416, systemRamMB: 65_536, unified: true),
            Qwen4Q8MmapCatalog(),
            modelPresent: true);

        // 2 rungs × (warmup + measured). The warmup responses are ignored by the runner;
        // both measured rows are viable 32 t/s.
        for (var i = 0; i < 4; i++)
        {
            _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000));
        }

        // Gate the FIRST generate call (the rung-1 warmup) to observe the live mmap progress.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetGenerateGate(gate);

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        try
        {
            await WaitUntilAsync(
                () => runner.GetAllResults().FirstOrDefault() is { } r
                      && r.Progress is { Phase: BenchmarkPhase.Benchmarking } p
                      && p.Message!.Contains(" (mmap)"),
                "the in-flight Benchmarking progress with the (mmap) suffix");
        }
        finally
        {
            _handler.ReleaseGenerateGate();
        }

        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(2, results.Results.Count);
        Assert.All(results.Results, r =>
        {
            Assert.True(r.Viable);
            Assert.True(r.UseMmap);
            Assert.Null(r.Reason);
        });

        var generates = _handler.RequestsByPath("/api/generate");
        Assert.Equal(4, generates.Count);
        var expectedLadder = new[] { 16_384, 32_768 };
        for (var rung = 0; rung < 2; rung++)
        {
            var warmup = Assert.IsType<JsonObject>(JsonNode.Parse(generates[rung * 2].Body));
            var measured = Assert.IsType<JsonObject>(JsonNode.Parse(generates[rung * 2 + 1].Body));

            // Warmup shape: same rung num_ctx, num_predict 16, use_mmap true, temp 0, stream false.
            Assert.Equal(expectedLadder[rung], warmup["options"]!["num_ctx"]!.GetValue<int>());
            Assert.Equal(16, warmup["options"]!["num_predict"]!.GetValue<int>());
            Assert.True(warmup["options"]!["use_mmap"]!.GetValue<bool>());
            Assert.Equal(0, warmup["options"]!["temperature"]!.GetValue<int>());
            Assert.False(warmup["stream"]!.GetValue<bool>());

            // Measured shape: num_predict 64 + use_mmap true (the only delta vs standard).
            Assert.Equal(expectedLadder[rung], measured["options"]!["num_ctx"]!.GetValue<int>());
            Assert.Equal(64, measured["options"]!["num_predict"]!.GetValue<int>());
            Assert.True(measured["options"]!["use_mmap"]!.GetValue<bool>());

            // The warmup reuses the SAME rung-invariant filler prompt as the measurement.
            Assert.Equal(warmup["prompt"]!.GetValue<string>(), measured["prompt"]!.GetValue<string>());
        }

        // Per-rung evictions ONLY (q8 × 2) — no eviction between warmup and measurement.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task StandardRung_RowUseMmapFalse_NoWarmup()
    {
        // Task #183 AC#2 (complements M2's wire-level absence asserts): the standard rung
        // performs the single measured generate with NO warmup (TestModel carries no mmap
        // metadata) and the rows record UseMmap: false.
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(2, results.Results.Count);
        Assert.All(results.Results, r =>
        {
            Assert.True(r.Viable);
            Assert.False(r.UseMmap);
        });
        Assert.Equal(2, _handler.GenerateCallCount); // exactly one generate per rung — no warmup
        Assert.All(
            _handler.RequestsByPath("/api/generate"),
            g => Assert.DoesNotContain("use_mmap", g.Body));
    }

    [Fact]
    public async Task OomRung_RetriesOnceWithMmap_ViableRowReplacesAndLatchesHigherRungs()
    {
        // Task #183 AC#3: 65,536 non-unified (residency 98,304 → limit 90,439.68): q8 fits
        // STANDARD at both rungs (60,458 / 60,650) → the rung-1 runtime OOM is recoverable
        // by design. The bounded recovery + ONE mmap retry produces a VIABLE row that
        // REPLACES the failed standard row (one row per rung — no oom row survives, so the
        // run may legitimately end Succeeded) and LATCHES the candidate: rung 2 runs with
        // use_mmap WITHOUT retrying.
        var runner = CreateRunner(Profile(65_536), Qwen4Q8MmapCatalog(), modelPresent: true);
        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // rung-1 standard OOM
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry warmup (ignored)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry measured
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // rung-2 warmup (latched)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // rung-2 measured (latched)

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(2, results.Results.Count);

        var rung1 = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.True(rung1.Viable);
        Assert.True(rung1.UseMmap);
        Assert.Null(rung1.Reason); // replacement — the oom row is gone

        var rung2 = results.Results.Single(r => r.NumCtx == 32_768);
        Assert.True(rung2.Viable);
        Assert.True(rung2.UseMmap); // LATCH: rung 2 ran with use_mmap without a retry

        // 5 generates: oom + (warmup + measured) retry + (warmup + measured) latched rung 2.
        Assert.Equal(5, _handler.GenerateCallCount);

        var generates = _handler.RequestsByPath("/api/generate");

        // The rung-1 STANDARD body carries NO use_mmap key (byte-identical pre-#183 shape).
        var rung1Standard = Assert.IsType<JsonObject>(JsonNode.Parse(generates[0].Body));
        Assert.False(rung1Standard["options"]!.AsObject().ContainsKey("use_mmap"));

        // The rung-2 measured body carries use_mmap: true WITHOUT any retry (the latch).
        var rung2Measured = Assert.IsType<JsonObject>(JsonNode.Parse(generates[4].Body));
        Assert.True(rung2Measured["options"]!["use_mmap"]!.GetValue<bool>());
        Assert.Equal(64, rung2Measured["options"]!["num_predict"]!.GetValue<int>());

        // Evictions: rung-1 evict + recovery unload + rung-2 evict (no eviction between any
        // warmup and its measurement).
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task OomRung_RetryStillOoms_RecordsRetryRowAndStopsLadder()
    {
        // Task #183 AC#4: a retry that STILL ooms records the RETRY's row (oom, UseMmap:
        // true — it replaced the original failed row) and stops the ladder: rung 2 is never
        // requested; the run ends Failed (hasOom, no measured rows).
        var runner = CreateRunner(Profile(65_536), Qwen4Q8MmapCatalog(), modelPresent: true);
        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // rung-1 standard OOM
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry warmup (ignored)
        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // retry measured OOMs again

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.False(row.Viable);
        Assert.Equal("oom", row.Reason);
        Assert.True(row.UseMmap); // the retry's row replaced the original

        Assert.Equal(3, _handler.GenerateCallCount); // rung 2 never requested

        // Evictions: rung-1 evict + recovery unload only.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        Assert.Equal(BenchmarkRunStatus.Failed, results.Status);
    }

    [Fact]
    public async Task OomRung_RetryBelowThreshold_RecordsRetryRowAndStopsLadder()
    {
        // Task #183 AC#4: a sub-20.0-t/s retry records the RETRY's row (below-threshold,
        // UseMmap: true) and stops the ladder — no rung-2 generate. The latch is NOT set
        // (only a viable retry latches).
        var runner = CreateRunner(Profile(65_536), Qwen4Q8MmapCatalog(), modelPresent: true);
        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // rung-1 standard OOM
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry warmup (ignored)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // retry measured → 10 t/s

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.False(row.Viable);
        Assert.Equal("below-threshold", row.Reason);
        Assert.True(row.UseMmap);
        Assert.Equal(10.0, row.DecodeTokensPerSecond, precision: 3);

        Assert.Equal(3, _handler.GenerateCallCount); // no rung-2 generate
    }

    [Theory]
    [InlineData("HttpRequestException")]
    [InlineData("IOException")]
    public async Task CrashRung_RetryableException_TriggersRecoveryRetry(string exceptionTypeName)
    {
        // Task #183 AC#6: daemon-crash disconnect rows (error:exception:HttpRequestException:…
        // / error:exception:IOException:…) are retryable exactly like "oom" — the runner's
        // generic catch turns the thrown exception into the detectable shape. The crash row
        // is REPLACED by the viable retry row; the candidate latches; the run succeeds.
        Exception crash = exceptionTypeName == "HttpRequestException"
            ? new HttpRequestException("simulated daemon crash")
            : new IOException("simulated oom-kill stream reset");

        var runner = CreateRunner(Profile(65_536), Qwen4Q8MmapCatalog(), modelPresent: true);
        _handler.EnqueueGenerateException(crash); // rung-1 measured throws (no response consumed)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry warmup
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry measured
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // rung-2 warmup (latched)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // rung-2 measured (latched)

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, results.Status);
        Assert.Equal(2, results.Results.Count);

        var rung1 = results.Results.Single(r => r.NumCtx == 16_384);
        Assert.True(rung1.Viable);
        Assert.True(rung1.UseMmap);
        Assert.Null(rung1.Reason); // the crash row was replaced
        Assert.True(results.Results.Single(r => r.NumCtx == 32_768).UseMmap);

        Assert.Equal(5, _handler.GenerateCallCount);

        // Evictions: rung-1 evict + recovery unload + rung-2 evict.
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task MmapRung_Oom_NoRetryWhenRungAlreadyMmap()
    {
        // Task #183 AC#5: a rung that ALREADY ran with mmap (sizing-required here) does NOT
        // retry on OOM — the mmap fallback is exhausted; the oom row stands, no recovery
        // unload happens and rung 2 is never reached.
        var runner = CreateRunner(
            Profile(60_416, systemRamMB: 65_536, unified: true),
            Qwen4Q8MmapCatalog(),
            modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // rung-1 warmup (ignored)
        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // rung-1 measured OOMs

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.Equal("oom", row.Reason);
        Assert.True(row.UseMmap);

        // Exactly 2 generates (warmup + failed measured) — no retry, no rung 2.
        Assert.Equal(2, _handler.GenerateCallCount);

        // Only the per-rung eviction — no recovery unload (a third eviction would show).
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Exactly(1));
    }

    [Fact]
    public async Task MmapRung_BelowThreshold_DoesNotRunSecondWarmRetry()
    {
        // Mmap rungs already perform an unmeasured NVMe page-cache warmup inside
        // RunSingleBenchmarkAsync, so a below-threshold result must NOT trigger an extra
        // warm confirmation pass.
        var runner = CreateRunner(
            Profile(60_416, systemRamMB: 65_536, unified: true),
            Qwen4Q8MmapCatalog(),
            modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // rung-1 warmup (ignored)
        _handler.EnqueueGenerateResponse(GenerateJson(64, 6_400_000_000)); // rung-1 measured → 10 t/s
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // must never be consumed

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = Assert.Single(results.Results);
        Assert.Equal(16_384, row.NumCtx);
        Assert.False(row.Viable);
        Assert.Equal("below-threshold", row.Reason);
        Assert.True(row.UseMmap);
        Assert.Equal(10.0, row.DecodeTokensPerSecond, precision: 3);

        // Exactly 2 generates (warmup + measured) — no extra warm retry, no rung 2.
        Assert.Equal(2, _handler.GenerateCallCount);
        _catalogClient.Verify(
            c => c.UnloadModelAsync(TargetUrl, "jetelain/Qwen4-35B-A3B:q8", It.IsAny<CancellationToken>()),
            Times.Exactly(1));
    }

    [Fact]
    public async Task DaemonRecovery_PollsTagsWithBackoff_ThenRetriesOnce()
    {
        // Task #183 AC#7: the recovery poll rides the catalog client's /api/tags with a
        // bounded backoff — call 1 = the presence check, call 2 = the poll (daemon still
        // down → HttpRequestException), call 3 = recovered. One scripted 250 ms backoff:
        // the run completes far inside the 8 s WaitUntilRunCompleteAsync bound.
        var runner = CreateRunner(Profile(65_536), Qwen4Q8MmapCatalog([16_384]), modelPresent: true);

        // Moq last-setup-wins: re-setup AFTER CreateRunner so the sequence owns the whole run.
        var tags = new JsonArray
        {
            new JsonObject { ["name"] = TestModel.Name, ["model"] = TestModel.Name }
        };
        _catalogClient
            .SetupSequence(c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tags)
            .Throws<HttpRequestException>()
            .ReturnsAsync(tags);

        _handler.EnqueueGenerateResponse("{\"error\":\"out of memory\"}"); // rung-1 standard OOM
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry warmup
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // retry measured

        Assert.True(runner.TryStartRun(target: null, roles: null, model: null));
        await WaitUntilRunCompleteAsync(runner);

        var results = runner.GetAllResults().Single();
        var row = Assert.Single(results.Results);
        Assert.True(row.Viable);
        Assert.True(row.UseMmap);
        Assert.Null(row.Reason);

        // Presence check + down-poll + recovered-poll = exactly 3 tags calls.
        _catalogClient.Verify(
            c => c.GetTagsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));

        // oom + (warmup + measured) retry — single rung ladder, no higher rung.
        Assert.Equal(3, _handler.GenerateCallCount);
    }

    [Fact]
    public void BenchmarkingMessage_MmapSuffix_Pinned()
    {
        // Task #183 AC#1: the default (standard rung) message is byte-identical to the
        // pre-#183 pinned string; an mmap rung appends " (mmap)" directly after the ctx token.
        Assert.Equal(
            "Benchmarking m @ 32768 ctx (model 1/1, rung 1/2)",
            BenchmarkProgressText.BenchmarkingMessage("m", 32_768, 0, 1, 0, 2));
        Assert.Equal(
            "Benchmarking m @ 32768 ctx (mmap) (model 1/1, rung 1/2)",
            BenchmarkProgressText.BenchmarkingMessage("m", 32_768, 0, 1, 0, 2, useMmap: true));
    }

    [Fact]
    public void BenchmarkContextResult_UseMmap_OmittedWhenFalse_PresentWhenTrue_BothJsonContexts()
    {
        // Task #183 AC#9: useMmap is a trailing optional wire field — omitted when false on
        // BOTH serializer contexts (old persisted files / older clients unaffected), present
        // when true, and field-wise round-trippable.
        var standard = new BenchmarkContextResult(
            "m", UsageRole.BasicModel, 16_384, 64, 2_000_000_000, 32.0, 100.0,
            Viable: true, Reason: null);
        var mmap = standard with { UseMmap = true };

        // Server context (the persistence/wire surface).
        var standardJson = JsonSerializer.Serialize(
            standard, OllamaRouterJsonSerializerContext.Default.BenchmarkContextResult);
        Assert.False(Assert.IsType<JsonObject>(JsonNode.Parse(standardJson)).ContainsKey("useMmap"));

        var mmapJson = JsonSerializer.Serialize(
            mmap, OllamaRouterJsonSerializerContext.Default.BenchmarkContextResult);
        Assert.True(Assert.IsType<JsonObject>(JsonNode.Parse(mmapJson))["useMmap"]!.GetValue<bool>());

        // Client context (the App's wire surface) — identical behavior.
        var clientStandardJson = JsonSerializer.Serialize(
            standard, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.BenchmarkContextResult);
        Assert.False(Assert.IsType<JsonObject>(JsonNode.Parse(clientStandardJson)).ContainsKey("useMmap"));

        var clientMmapJson = JsonSerializer.Serialize(
            mmap, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.BenchmarkContextResult);
        Assert.True(Assert.IsType<JsonObject>(JsonNode.Parse(clientMmapJson))["useMmap"]!.GetValue<bool>());

        // Round-trip field pins (JsonNode stays format-agnostic across both contexts).
        var roundTripped = JsonSerializer.Deserialize(
            clientMmapJson, OllamaRouter.Client.OllamaRouterClientJsonContext.Default.BenchmarkContextResult);
        Assert.NotNull(roundTripped);
        Assert.Equal("m", roundTripped!.Model);
        Assert.Equal(16_384, roundTripped.NumCtx);
        Assert.True(roundTripped.UseMmap);
    }

    [Fact]
    public void BenchmarksJson_LegacyFileWithoutUseMmap_LoadsFalse_NewFileRoundTripsTrue()
    {
        // Task #183 AC#9: a legacy benchmarks.json (rows written before task #183 — no
        // useMmap key) loads with UseMmap == false; a row carrying "useMmap": true loads as
        // true; re-serializing through the runner's EXACT persistence context writes the key
        // back for the mmap row and omits it for the legacy row (round-trip).
        const string LegacyJson = """
            {
              "bench-node": {
                "target": "bench-node",
                "status": "Succeeded",
                "startedAt": "2026-12-09T00:00:00Z",
                "finishedAt": "2026-12-09T00:01:00Z",
                "updatedAt": "2026-12-09T00:01:00Z",
                "sizingSource": "profile",
                "results": [
                  { "model": "bench:27b", "role": "AgenticChat", "numCtx": 16384,
                    "evalCount": 64, "evalDurationNs": 2000000000,
                    "decodeTokensPerSecond": 32.0, "prefillTokensPerSecond": 100.0,
                    "viable": true, "reason": null },
                  { "model": "jetelain/Qwen4-35B-A3B:q8", "role": "BasicModel", "numCtx": 32768,
                    "evalCount": 64, "evalDurationNs": 2000000000,
                    "decodeTokensPerSecond": 32.0, "prefillTokensPerSecond": 100.0,
                    "viable": true, "reason": null, "useMmap": true }
                ]
              }
            }
            """;
        File.WriteAllText(Path.Combine(_stateDirectory, "benchmarks.json"), LegacyJson);

        // The fresh runner's ctor (LoadPersistedState) loads the legacy file.
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        var state = Assert.Single(runner.GetAllResults());
        Assert.Equal(2, state.Results.Count);
        Assert.False(state.Results[0].UseMmap); // legacy row — key absent → default false
        Assert.True(state.Results[1].UseMmap);

        // Re-persist round-trip through the EXACT persistence context the runner writes with.
        var loaded = JsonSerializer.Deserialize(
            LegacyJson, OllamaRouterJsonSerializerContext.Default.DictionaryStringBenchmarkTargetState);
        Assert.NotNull(loaded);
        var repersisted = JsonSerializer.Serialize(
            loaded, OllamaRouterJsonSerializerContext.Default.DictionaryStringBenchmarkTargetState);
        var doc = Assert.IsType<JsonObject>(JsonNode.Parse(repersisted));
        var rows = doc[TargetName]!["results"]!.AsArray();
        Assert.False(rows[0]!.AsObject().ContainsKey("useMmap"));
        Assert.True(rows[1]!.AsObject()["useMmap"]!.GetValue<bool>());

        // And the re-serialized document re-loads field-identically (full round-trip).
        var reloaded = JsonSerializer.Deserialize(
            repersisted, OllamaRouterJsonSerializerContext.Default.DictionaryStringBenchmarkTargetState);
        Assert.NotNull(reloaded);
        Assert.False(reloaded[TargetName]!.Results[0].UseMmap);
        Assert.True(reloaded[TargetName]!.Results[1].UseMmap);
        Assert.Equal("jetelain/Qwen4-35B-A3B:q8", reloaded[TargetName]!.Results[1].Model);
    }

    // ------------------------------------------------------------------
    //  Task #209 — model-SCOPED runs merge (never wipe prior results)
    // ------------------------------------------------------------------

    /// <summary>
    /// Task #209 seed: a terminal <c>benchmarks.json</c> state for the single target carrying
    /// a viable <c>legacy-model:q8</c> row (the raw-JSON idiom of the #183 round-trip test —
    /// the runner ctor's <c>LoadPersistedState</c> loads it through the real serialization
    /// context).
    /// </summary>
    private void SeedLegacyResults()
    {
        const string SeedJson = """
            {
              "bench-node": {
                "target": "bench-node",
                "status": "Succeeded",
                "startedAt": "2026-12-09T00:00:00Z",
                "finishedAt": "2026-12-09T00:01:00Z",
                "updatedAt": "2026-12-09T00:01:00Z",
                "sizingSource": "profile",
                "results": [
                  { "model": "legacy-model:q8", "role": "AgenticChat", "numCtx": 32768,
                    "evalCount": 64, "evalDurationNs": 2000000000,
                    "decodeTokensPerSecond": 24.3, "prefillTokensPerSecond": 900.0,
                    "viable": true, "reason": null }
                ]
              }
            }
            """;
        File.WriteAllText(Path.Combine(_stateDirectory, "benchmarks.json"), SeedJson);
    }

    [Fact]
    public async Task ScopedModelRun_MergesIntoExistingResults_PreservingOtherModels()
    {
        // Task #209: a scoped {target, model} run (the Install Model wizard's post-install
        // benchmark) MERGES into the target's existing results — the legacy other-model row
        // survives in memory AND in benchmarks.json; the requested model's rungs are measured.
        SeedLegacyResults();
        var runner = CreateRunner(Profile(32_768), modelPresent: true);
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 16k
        _handler.EnqueueGenerateResponse(GenerateJson(64, 2_000_000_000)); // 32k

        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), null, TestModel.Name));

        // The live carry: the Running state ALREADY shows the legacy row (the carry lands in
        // the Queued-phase state at TryStartRun time, protecting every abort path).
        var live = await runner.GetStatusAsync(new RoutingTarget(TargetName));
        Assert.NotNull(live);
        Assert.Contains(live.Results, r => r.Model == "legacy-model:q8");

        await WaitUntilRunCompleteAsync(runner);

        var result = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Succeeded, result.Status);
        Assert.Contains(result.Results, r => r.Model == "legacy-model:q8");
        Assert.Contains(result.Results, r => r.Model == TestModel.Name && r.Viable);

        // The persisted state preserves BOTH models.
        var statePath = Path.Combine(_stateDirectory, "benchmarks.json");
        Assert.True(await WaitForFileContentAsync(statePath, "legacy-model:q8"));
        var persisted = File.ReadAllText(statePath);
        Assert.Contains("legacy-model:q8", persisted);
        Assert.Contains(TestModel.Name, persisted);
    }

    [Fact]
    public async Task ScopedModelRun_NonCatalogModel_FailsWithoutWipingPriorResults()
    {
        // Task #209: a scoped run for a model OUTSIDE the catalog yields 0 candidates → no
        // generate/pull HTTP at all, a terminal Failed state, and the prior rows are NOT
        // wiped (in memory or on disk) — the wizard's row renders "benchmark failed".
        SeedLegacyResults();
        var runner = CreateRunner(Profile(32_768), modelPresent: true);

        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), null, "no-such-model:tag"));
        await WaitUntilRunCompleteAsync(runner);

        var result = runner.GetAllResults().Single();
        Assert.Equal(BenchmarkRunStatus.Failed, result.Status);
        Assert.Contains(result.Results, r => r.Model == "legacy-model:q8");
        Assert.DoesNotContain(result.Results, r => r.Model == TestModel.Name);
        Assert.Equal(0, _handler.GenerateCallCount);

        var statePath = Path.Combine(_stateDirectory, "benchmarks.json");
        Assert.True(await WaitForFileContentAsync(statePath, "legacy-model:q8"));
    }
}
