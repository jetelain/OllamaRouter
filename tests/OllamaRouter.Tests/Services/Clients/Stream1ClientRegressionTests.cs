using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Clients;

namespace OllamaRouter.Tests.Services.Clients;

public class Stream1ClientRegressionTests
{
    private const string DaemonAddress = "http://daemon:11434";

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return respond(request);
        }
    }

    private sealed class ChunkedStream(IReadOnlyList<string> chunks) : Stream
    {
        private int _index;

        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index >= chunks.Count)
            {
                return ValueTask.FromResult(0);
            }

            var bytes = Encoding.UTF8.GetBytes(chunks[_index++]);
            bytes.CopyTo(buffer.Span);
            return ValueTask.FromResult(bytes.Length);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingHttpContent(Stream stream) : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            stream.CopyToAsync(target);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            stream.Dispose();
            base.Dispose(disposing);
        }
    }

    private static HttpResponseMessage OkChatResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """{"model":"llama3.2","message":{"role":"assistant","content":"ok"},"done":true,"prompt_eval_count":10,"eval_count":2}""",
            Encoding.UTF8,
            "application/json")
    };

    // ---- R9: OllamaChatClient.NormalizeMessageAsync drops leading AIContent parts ----

    [Fact]
    public async Task R9_OllamaChatClient_PreservesTextPrecedingUriContent()
    {
        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var imageFetchHandler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(imageBytes)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") }
            }
        });
        var daemonHandler = new CapturingHandler(_ => OkChatResponse());

        using var daemonHttp = new HttpClient(daemonHandler) { BaseAddress = new Uri(DaemonAddress) };
        using var imageHttp = new HttpClient(imageFetchHandler);
        var apiClient = new RouterOllamaApiClient(daemonHttp, OllamaSharpWireContext.Default) { SelectedModel = "llama3.2" };
        using var sut = new OllamaChatClient(apiClient, imageHttp, ownsNativeClient: true, ownsImageFetchClient: false);

        var message = new ChatMessage(
            ChatRole.User,
            [
                new TextContent("Describe this image"),
                new UriContent(new Uri("https://example.invalid/cat.png"), "image/png")
            ]);

        await sut.GetResponseAsync([message], new ChatOptions { ModelId = "llama3.2" });

        Assert.Single(daemonHandler.RequestBodies);
        using var doc = JsonDocument.Parse(daemonHandler.RequestBodies[0]);
        var sentMessage = doc.RootElement.GetProperty("messages")[0];
        Assert.Equal("Describe this image", sentMessage.GetProperty("content").GetString());
        Assert.Single(sentMessage.GetProperty("images").EnumerateArray());
    }

    [Fact]
    public async Task R9_OllamaChatClient_PreservesTextPrecedingFunctionResultContent()
    {
        var daemonHandler = new CapturingHandler(_ => OkChatResponse());
        using var daemonHttp = new HttpClient(daemonHandler) { BaseAddress = new Uri(DaemonAddress) };
        using var sut = new OllamaChatClient(daemonHttp, "llama3.2");

        var message = new ChatMessage(
            ChatRole.Tool,
            [
                new TextContent("Before tool output: "),
                new FunctionResultContent("call-1", "42")
            ]);

        await sut.GetResponseAsync([message], new ChatOptions { ModelId = "llama3.2" });

        Assert.Single(daemonHandler.RequestBodies);
        using var doc = JsonDocument.Parse(daemonHandler.RequestBodies[0]);
        var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
        Assert.Contains("Before tool output:", content);
        Assert.Contains("42", content);
    }

    // ---- R18: RouterOllamaApiClient.SendToOllamaAsync chunked error body & disposal ----

    [Fact]
    public async Task R18_RouterOllamaApiClient_ReadsAllChunksOfNon2xxErrorBody()
    {
        var stream = new ChunkedStream(["""{"error":"model """, """'ghost' not found"}"""]);
        var content = new TrackingHttpContent(stream);
        var handler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = content });

        using var http = new HttpClient(handler) { BaseAddress = new Uri(DaemonAddress) };
        using var sut = new OllamaChatClient(http, "ghost");

        // Streaming uses HttpCompletionOption.ResponseHeadersRead so ReadBoundedBodyAsync reads
        // straight from the unbuffered chunked stream.
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in sut.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = "ghost" }))
            {
            }
        });

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Contains("model 'ghost' not found", ex.Message);
    }

    [Fact]
    public async Task R18_RouterOllamaApiClient_DisposesNon2xxResponseContent()
    {
        var stream = new ChunkedStream(["""{"error":"boom"}"""]);
        var content = new TrackingHttpContent(stream);
        var handler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = content });

        using var http = new HttpClient(handler) { BaseAddress = new Uri(DaemonAddress) };
        using var sut = new OllamaChatClient(http, "llama3.2");

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            sut.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = "llama3.2" }));

        Assert.True(content.Disposed);
    }
}
