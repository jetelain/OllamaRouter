using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Models;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Models;

public sealed class Stream2ModelPullServiceRegressionTests
{
    private sealed class RecordingHandler(
        Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(string Method, string AbsolutePath, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            return responder(request, body);
        }
    }

    private static async Task<List<OllamaRouterModelPullEvent>> DrainAsync(IAsyncEnumerable<OllamaRouterModelPullEvent> stream)
    {
        var events = new List<OllamaRouterModelPullEvent>();
        await foreach (var evt in stream)
        {
            events.Add(evt);
        }

        return events;
    }

    // ---- B5: Reverse-proxy URL path prefix stripped in ModelPullService ----

    [Fact]
    public async Task B5_ModelPullService_ReverseProxyUrlWithPathPrefix_PreservesPathPrefix()
    {
        const string prefixedUrl = "http://proxy.lan/ollama";
        var target = new OllamaTargetOptions { Name = "Proxy", Url = prefixedUrl, Enabled = true, Type = TargetType.Ollama };

        using var handler = new RecordingHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/pull", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"success\"}\n", Encoding.UTF8, "application/x-ndjson")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"success\"}", Encoding.UTF8, "application/json")
            };
        });
        using var httpClient = new HttpClient(handler);

        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions { Targets = [target] });
        var sut = new ModelPullService(monitor, null, null, httpClient, NullLogger<ModelPullService>.Instance);

        var events = await DrainAsync(sut.PullAsync("llama3.2:latest", target, 8192, "llama3.2:latest-8k"));

        Assert.Equal("success", events[^1].Event);
        Assert.Contains(handler.Requests, r => r.Method == "POST" && r.AbsolutePath == "/ollama/api/pull");
        Assert.Contains(handler.Requests, r => r.Method == "POST" && r.AbsolutePath == "/ollama/api/create");
    }

    // ---- B6: CreateAliasAsync ignores "already exists" without deleting and retrying ----

    [Fact]
    public async Task B6_ModelPullService_CreateAliasAlreadyExists_DeletesAndRetriesCreate()
    {
        const string baseUrl = "http://127.0.0.1:11435";
        var target = new OllamaTargetOptions { Name = "Local", Url = baseUrl, Enabled = true, Type = TargetType.Ollama };
        var createAttempts = 0;

        using var handler = new RecordingHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/create")
            {
                createAttempts++;
                return createAttempts == 1
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"error":"model 'llama3.2:latest-8k' already exists"}""",
                            Encoding.UTF8,
                            "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"status":"success"}""", Encoding.UTF8, "application/json")
                    };
            }

            if (req.Method == HttpMethod.Delete && path == "/api/delete")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var httpClient = new HttpClient(handler);

        var catalogCache = new Mock<IModelCatalogCacheService>();
        catalogCache.Setup(c => c.ModelExistsAsync(baseUrl, "llama3.2:latest", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogCache.Setup(c => c.RefreshAsync(baseUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var monitor = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions { Targets = [target] });
        var sut = new ModelPullService(monitor, catalogCache.Object, null, httpClient, NullLogger<ModelPullService>.Instance);

        var events = await DrainAsync(sut.PullAsync("llama3.2:latest", target, 8192, "llama3.2:latest-8k", useMmap: true));

        Assert.Equal(["started", "present", "alias_started", "alias_created", "success"], events.Select(e => e.Event).ToList());
        Assert.Equal(
            [("POST", "/api/create"), ("DELETE", "/api/delete"), ("POST", "/api/create")],
            handler.Requests.Select(r => (r.Method, r.AbsolutePath)).ToList());

        var retryCreate = JsonNode.Parse(handler.Requests[2].Body)!.AsObject();
        Assert.True(retryCreate["parameters"]!["use_mmap"]!.GetValue<bool>());
    }
}
