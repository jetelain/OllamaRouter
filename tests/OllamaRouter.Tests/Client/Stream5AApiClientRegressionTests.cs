using System.Net;
using System.Text;
using Moq;
using OllamaRouter.Client;
using Pmad.LocalApi.Security;

namespace OllamaRouter.Tests.Client;

public sealed class Stream5AApiClientRegressionTests
{
    private static readonly Uri BaseUrl = new("http://127.0.0.1:11434/");

    private sealed class TrackingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> SentRequests { get; } = [];
        public List<string?> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentRequests.Add(request);
            Authorizations.Add(request.Headers.Authorization?.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage NdjsonResponse(string ndjson) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson")
        };

    // A26 (1/3): When both an explicit apiKey and a keyReader are passed, CoreAsync
    // currently re-reads keyReader.ReadDefaultKey() on 401 and retries with the default key
    // instead of surfacing 401 immediately.
    [Fact]
    public async Task Stream5A_A26_CoreAsync_ExplicitApiKeyWithKeyReader_On401_Surfaces401WithoutRetry()
    {
        var keyReader = new Mock<IDefaultKeyReader>();
        keyReader.Setup(r => r.ReadDefaultKey()).Returns("default-key-from-disk");

        var handler = new TrackingHandler(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":"unauthorized"}"""));
        using var client = new OllamaRouterApiClient(BaseUrl, apiKey: "explicit-key", keyReader: keyReader.Object, new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<OllamaRouterApiException>(() => client.GetInfoAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
        Assert.Single(handler.SentRequests);
        Assert.Equal("Bearer explicit-key", handler.Authorizations[0]);
        keyReader.Verify(r => r.ReadDefaultKey(), Times.Never);
    }

    // A26 (2/3): Same 401 retry consistency check on PullModelAsync when both explicit
    // apiKey and keyReader are supplied.
    [Fact]
    public async Task Stream5A_A26_PullModelAsync_ExplicitApiKeyWithKeyReader_On401_Surfaces401WithoutRetry()
    {
        var keyReader = new Mock<IDefaultKeyReader>();
        keyReader.Setup(r => r.ReadDefaultKey()).Returns("default-key-from-disk");

        var handler = new TrackingHandler(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":"unauthorized"}"""));
        using var client = new OllamaRouterApiClient(BaseUrl, apiKey: "explicit-key", keyReader: keyReader.Object, new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<OllamaRouterApiException>(() => client.PullModelAsync("llama3:8b", "Local"));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
        Assert.Single(handler.SentRequests);
        Assert.Equal("Bearer explicit-key", handler.Authorizations[0]);
        keyReader.Verify(r => r.ReadDefaultKey(), Times.Never);
    }

    // A26 (3/3): PullModelAsync does not wrap CreateMessage() in `using`, so sent
    // HttpRequestMessage instances (and their Contents) are never disposed on either the
    // initial request or the 401 retry request.
    [Fact]
    public async Task Stream5A_A26_PullModelAsync_DisposesEverySentRequestMessage()
    {
        var keyReader = new Mock<IDefaultKeyReader>();
        keyReader.SetupSequence(r => r.ReadDefaultKey())
            .Returns("old-key")
            .Returns("new-key");

        var attempt = 0;
        var handler = new TrackingHandler(_ =>
        {
            attempt++;
            if (attempt == 1)
            {
                return JsonResponse(HttpStatusCode.Unauthorized, """{"error":"unauthorized"}""");
            }

            return NdjsonResponse("""{"event":"success","target":"Local","model":"llama3:8b","durationMs":10}""" + "\n");
        });

        using var client = new OllamaRouterApiClient(BaseUrl, apiKey: null, keyReader: keyReader.Object, new HttpClient(handler));

        var result = await client.PullModelAsync("llama3:8b", "Local");

        Assert.True(result.Succeeded);
        Assert.Equal(2, handler.SentRequests.Count);
        foreach (var request in handler.SentRequests)
        {
            Assert.NotNull(request.Content);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => request.Content.ReadAsByteArrayAsync());
        }
    }
}
