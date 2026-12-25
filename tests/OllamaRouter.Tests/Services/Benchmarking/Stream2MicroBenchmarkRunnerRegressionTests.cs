using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace OllamaRouter.Tests.Services.Benchmarking;

public sealed class Stream2MicroBenchmarkRunnerRegressionTests : IDisposable
{
    private const string TargetName = "bench-node";
    private const string TargetUrl = "http://bench-node:11434";

    private readonly string _stateDir;
    private readonly string _benchmarksPath;
    private readonly string _speedPath;

    public Stream2MicroBenchmarkRunnerRegressionTests()
    {
        _stateDir = Directory.CreateTempSubdirectory("stream2-bench-").FullName;
        _benchmarksPath = Path.Combine(_stateDir, "benchmarks.json");
        _speedPath = Path.Combine(_stateDir, "targets-speed.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_stateDir))
            {
                Directory.Delete(_stateDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly object _lock = new();
        private readonly Queue<string> _generateResponses = new();
        private readonly Queue<(string Body, int? LinesBeforeGate, TaskCompletionSource? Gate)> _pullResponses = new();

        public List<(string Method, string AbsolutePath, string Body)> Requests { get; } = [];

        public void EnqueueGenerateResponse(string body)
        {
            lock (_lock)
            {
                _generateResponses.Enqueue(body);
            }
        }

        public void EnqueuePullResponse(string body, int? linesBeforeGate = null, TaskCompletionSource? gate = null)
        {
            lock (_lock)
            {
                _pullResponses.Enqueue((body, linesBeforeGate, gate));
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;

            lock (_lock)
            {
                Requests.Add((request.Method.Method, path, body));
            }

            if (path.EndsWith("/api/generate", StringComparison.Ordinal))
            {
                string response;
                lock (_lock)
                {
                    response = _generateResponses.Count > 0
                        ? _generateResponses.Dequeue()
                        : """{"eval_count":64,"eval_duration":1000000000,"prompt_eval_count":100,"prompt_eval_duration":100000000}""";
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(response, Encoding.UTF8, "application/json")
                };
            }

            if (path.EndsWith("/api/pull", StringComparison.Ordinal))
            {
                (string Body, int? LinesBeforeGate, TaskCompletionSource? Gate) scripted;
                lock (_lock)
                {
                    scripted = _pullResponses.Count > 0
                        ? _pullResponses.Dequeue()
                        : ("{\"status\":\"success\"}\n", null, null);
                }

                if (scripted.Gate is { } gate && scripted.LinesBeforeGate is { } cut)
                {
                    var lines = scripted.Body.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                    var head = Encoding.UTF8.GetBytes(string.Join('\n', lines.Take(cut)) + "\n");
                    var tail = Encoding.UTF8.GetBytes(string.Join('\n', lines.Skip(cut)) + "\n");
                    var content = new StreamContent(new GatedStream(head, tail, gate.Task, cancellationToken));
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-ndjson");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(scripted.Body, Encoding.UTF8, "application/x-ndjson")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error":"no route"}""", Encoding.UTF8, "application/json")
            };
        }

        private sealed class GatedStream(byte[] head, byte[] tail, Task gate, CancellationToken ct) : Stream
        {
            private int _phase;
            private int _offset;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                while (true)
                {
                    switch (_phase)
                    {
                        case 0:
                            var nHead = Math.Min(count, head.Length - _offset);
                            Buffer.BlockCopy(head, _offset, buffer, offset, nHead);
                            _offset += nHead;
                            if (_offset >= head.Length)
                            {
                                _phase = 1;
                                _offset = 0;
                            }
                            return nHead;

                        case 1:
                            gate.Wait(ct);
                            _phase = 2;
                            continue;

                        case 2:
                            var nTail = Math.Min(count, tail.Length - _offset);
                            Buffer.BlockCopy(tail, _offset, buffer, offset, nTail);
                            _offset += nTail;
                            if (_offset >= tail.Length)
                            {
                                _phase = 3;
                            }
                            return nTail;

                        default:
                            return 0;
                    }
                }
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private static CandidateModel MakeCandidate(string name) => new(
        Name: name,
        Roles: [UsageRole.BasicModel],
        Architecture: "dense",
        TotalParams: 3_000_000_000L,
        ActiveParams: null,
        Quantization: "Q4_K_M",
        BitsPerWeight: 4,
        Layers: 24,
        KvHeads: 8,
        HeadDim: 128,
        NativeContext: 32_768,
        DefaultContext: 16_384,
        ModelClass: CandidateModelClass.Expert,
        EstimatedWeightsMB: 2_000,
        KvBytesPerToken: 64);

    private static NodeHardwareProfile MakeProfile(long vramMB = 24_576) => new(
        TargetName, "linux", "x64", false, 32_768, SystemRamType.Ddr5,
        [new GpuDeviceProfile("Nvidia", "RTX", (int)vramMB, "GDDR6", 256, 448)],
        vramMB, 448.0);

    private MicroBenchmarkRunner CreateRunner(
        CandidateModelCatalogOptions catalog,
        string targetUrl,
        IOllamaModelCatalogClient catalogClient,
        HttpClient httpClient)
    {
        var routerOptions = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
        {
            Targets = [new OllamaTargetOptions { Name = TargetName, Url = targetUrl, Enabled = true }]
        });

        var hardware = new Mock<IFleetHardwareService>();
        hardware.Setup(h => h.GetProfile(TargetName)).Returns(MakeProfile());

        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(CancellationToken.None);

        return new MicroBenchmarkRunner(
            MsOptions.Create(catalog),
            hardware.Object,
            new HeuristicTokenEstimator(),
            routerOptions,
            catalogClient,
            httpClient,
            lifetime.Object,
            NullLogger<MicroBenchmarkRunner>.Instance,
            _benchmarksPath,
            _speedPath);
    }

    private static async Task<BenchmarkTargetResult> WaitUntilCompleteAsync(MicroBenchmarkRunner runner)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var status = await runner.GetStatusAsync(new RoutingTarget(TargetName));
            if (status is not null && status.Status != BenchmarkRunStatus.Running)
            {
                return status;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Benchmark run did not reach a terminal status within 10 s.");
    }

    private static JsonArray TagsFor(params string[] models)
    {
        var array = new JsonArray();
        foreach (var model in models)
        {
            array.Add(new JsonObject { ["name"] = model });
        }

        return array;
    }

    // ---- B1: Post-install micro-benchmark fails for non-catalog models and clobbers Succeeded status ----

    [Fact]
    public async Task B1_ModelScopedRun_WithNonCatalogModel_DoesNotFailOrClobberExistingSucceededStatus()
    {
        // Seed prior Succeeded status in benchmarks.json.
        var existingState = new Dictionary<string, BenchmarkTargetState>(StringComparer.OrdinalIgnoreCase)
        {
            [TargetName] = new(
                TargetName,
                BenchmarkRunStatus.Succeeded,
                DateTimeOffset.UtcNow.AddMinutes(-10),
                DateTimeOffset.UtcNow.AddMinutes(-9),
                DateTimeOffset.UtcNow.AddMinutes(-9),
                "profile",
                [
                    new BenchmarkContextResult(
                        "catalog-model:q4", UsageRole.BasicModel, 16_384,
                        64, 1_000_000_000, 64.0, 1_000.0, Viable: true, Reason: null)
                ])
        };
        File.WriteAllText(
            _benchmarksPath,
            JsonSerializer.Serialize(existingState, OllamaRouterJsonSerializerContext.Default.DictionaryStringBenchmarkTargetState));

        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);

        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsAsync(TargetUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TagsFor("my-custom-model:q4_K_M"));
        catalogClient.Setup(c => c.GetShowAsync(TargetUrl, "my-custom-model:q4_K_M", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject
            {
                ["model_info"] = new JsonObject { ["llama.context_length"] = 32_768 }
            });
        catalogClient.Setup(c => c.UnloadModelAsync(TargetUrl, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catalog = new CandidateModelCatalogOptions
        {
            Models = [MakeCandidate("catalog-model:q4")],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(catalog, TargetUrl, catalogClient.Object, httpClient);
        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), roles: null, model: "my-custom-model:q4_K_M"));

        var result = await WaitUntilCompleteAsync(runner);
        Assert.Equal(BenchmarkRunStatus.Succeeded, result.Status);
        Assert.Contains(result.Results, r => r.Model == "my-custom-model:q4_K_M" && r.Viable);
        Assert.Contains(result.Results, r => r.Model == "catalog-model:q4" && r.Viable);
    }

    // ---- B3: EnsureModelAsync omits CandidateIndex / CandidateCount in CheckingModel & DownloadingModel ----

    [Fact]
    public async Task B3_EnsureModelAsync_ProgressCallbacks_ReportRealCandidateIndexAndCount()
    {
        var checkingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChecking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var handler = new RecordingHandler();
        handler.EnqueuePullResponse(
            "{\"status\":\"pulling\",\"digest\":\"sha256:abc\",\"total\":1000,\"completed\":250}\n{\"status\":\"success\"}\n",
            linesBeforeGate: 1,
            gate: pullGate);
        using var httpClient = new HttpClient(handler);

        var tagsCallCount = 0;
        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsAsync(TargetUrl, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                var call = Interlocked.Increment(ref tagsCallCount);
                if (call == 2)
                {
                    // Candidate index 1 of 3 (m1): pause inside CheckingModel.
                    checkingStarted.TrySetResult();
                    await releaseChecking.Task.WaitAsync(ct);
                    return TagsFor("m0", "m1");
                }

                if (call == 3)
                {
                    // Candidate index 2 of 3 (m2): absent → triggers DownloadingModel.
                    return TagsFor("m0", "m1");
                }

                return TagsFor("m0", "m1");
            });
        catalogClient.Setup(c => c.GetShowAsync(TargetUrl, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["model_info"] = new JsonObject { ["llama.context_length"] = 16_384 } });
        catalogClient.Setup(c => c.UnloadModelAsync(TargetUrl, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catalog = new CandidateModelCatalogOptions
        {
            Models = [MakeCandidate("m0"), MakeCandidate("m1"), MakeCandidate("m2")],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(catalog, TargetUrl, catalogClient.Object, httpClient);
        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), roles: null, model: null));

        try
        {
            // Assert CheckingModel for candidate index 1 of 3.
            await checkingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var checkingState = await runner.GetStatusAsync(new RoutingTarget(TargetName));
            Assert.NotNull(checkingState?.Progress);
            Assert.Equal(BenchmarkPhase.CheckingModel, checkingState!.Progress!.Phase);
            Assert.Equal(1, checkingState.Progress.CandidateIndex);
            Assert.Equal(3, checkingState.Progress.CandidateCount);
            releaseChecking.TrySetResult();

            // Wait for DownloadingModel on candidate index 2 of 3.
            BenchmarkTargetProgress? downloadProgress = null;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var status = await runner.GetStatusAsync(new RoutingTarget(TargetName));
                if (status?.Progress?.Phase == BenchmarkPhase.DownloadingModel)
                {
                    downloadProgress = status.Progress;
                    break;
                }

                await Task.Delay(5);
            }

            Assert.NotNull(downloadProgress);
            Assert.Equal(2, downloadProgress!.CandidateIndex);
            Assert.Equal(3, downloadProgress.CandidateCount);
        }
        finally
        {
            releaseChecking.TrySetResult();
            pullGate.TrySetResult();
            await WaitUntilCompleteAsync(runner);
        }
    }

    // ---- B4: RunSingleBenchmarkAsync classifies every Ollama error payload as "oom" ----

    [Theory]
    [InlineData("model 'foo' not found")]
    [InlineData("no room left on device")]
    [InlineData("invalid vram option")]
    public async Task B4_RunSingleBenchmarkAsync_NonOomOllamaError_IsNotClassifiedAsOom(string errorMessage)
    {
        using var handler = new RecordingHandler();
        handler.EnqueueGenerateResponse($$$"""{"error":"{{{errorMessage}}}"}""");
        using var httpClient = new HttpClient(handler);

        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsAsync(TargetUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TagsFor("foo"));
        catalogClient.Setup(c => c.GetShowAsync(TargetUrl, "foo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["model_info"] = new JsonObject { ["llama.context_length"] = 16_384 } });
        catalogClient.Setup(c => c.UnloadModelAsync(TargetUrl, "foo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catalog = new CandidateModelCatalogOptions
        {
            Models = [MakeCandidate("foo")],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(catalog, TargetUrl, catalogClient.Object, httpClient);
        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), roles: null, model: null));

        var result = await WaitUntilCompleteAsync(runner);
        var row = Assert.Single(result.Results);
        Assert.False(row.Viable);
        Assert.Equal($"error: {errorMessage}", row.Reason);
    }

    [Theory]
    [InlineData("CUDA out of memory")]
    [InlineData("runner hit OOM while loading")]
    public async Task B4_RunSingleBenchmarkAsync_OomOllamaError_IsClassifiedAsOom(string errorMessage)
    {
        using var handler = new RecordingHandler();
        handler.EnqueueGenerateResponse($$$"""{"error":"{{{errorMessage}}}"}""");
        using var httpClient = new HttpClient(handler);

        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsAsync(TargetUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TagsFor("foo"));
        catalogClient.Setup(c => c.GetShowAsync(TargetUrl, "foo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["model_info"] = new JsonObject { ["llama.context_length"] = 16_384 } });
        catalogClient.Setup(c => c.UnloadModelAsync(TargetUrl, "foo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catalog = new CandidateModelCatalogOptions
        {
            Models = [MakeCandidate("foo")],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(catalog, TargetUrl, catalogClient.Object, httpClient);
        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), roles: null, model: null));

        var result = await WaitUntilCompleteAsync(runner);
        var row = Assert.Single(result.Results);
        Assert.False(row.Viable);
        Assert.Equal("oom", row.Reason);
    }

    // ---- B5: Reverse-proxy URL path prefix stripped in MicroBenchmarkRunner ----

    [Fact]
    public async Task B5_MicroBenchmarkRunner_ReverseProxyUrlWithPathPrefix_PreservesPathPrefix()
    {
        const string prefixedUrl = "http://proxy.lan/ollama";
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);

        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.Setup(c => c.GetTagsAsync(prefixedUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonArray());
        catalogClient.Setup(c => c.GetShowAsync(prefixedUrl, "m0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonObject { ["model_info"] = new JsonObject { ["llama.context_length"] = 16_384 } });
        catalogClient.Setup(c => c.UnloadModelAsync(prefixedUrl, "m0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catalog = new CandidateModelCatalogOptions
        {
            Models = [MakeCandidate("m0")],
            BenchmarkContextLadder = [16_384]
        };

        var runner = CreateRunner(catalog, prefixedUrl, catalogClient.Object, httpClient);
        Assert.True(runner.TryStartRun(new RoutingTarget(TargetName), roles: null, model: null));
        await WaitUntilCompleteAsync(runner);

        Assert.Contains(handler.Requests, r => r.Method == "POST" && r.AbsolutePath == "/ollama/api/pull");
        Assert.Contains(handler.Requests, r => r.Method == "POST" && r.AbsolutePath == "/ollama/api/generate");
    }
}
