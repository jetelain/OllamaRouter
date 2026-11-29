using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Services.Catalog;

/// <summary>
/// Task #180: deterministic unit tests of <see cref="OllamaCloudCatalogService"/> — live-shape
/// parsing + <c>CloudModelNaming</c> normalization, the 30-min live / 5-min empty cache slots,
/// the failure matrix (transport / timeout / non-2xx / malformed JSON / missing
/// <c>models</c>), the 24-h stale fallback, single-flight at a TTL lapse and caller-ct vs
/// client-timeout cancellation discrimination. A scripted <see cref="HttpMessageHandler"/> +
/// <see cref="MemoryCache"/> + <see cref="ManualTimeProvider"/> keep every test off the real
/// network and deterministic in time.
/// </summary>
public class OllamaCloudCatalogServiceTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        private int _hitCount;

        public ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        public int HitCount => Volatile.Read(ref _hitCount);

        public Uri? LastUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _hitCount);
            LastUri = request.RequestUri;
            return await _responder(request, cancellationToken);
        }
    }

    private static (OllamaCloudCatalogService Service, ScriptedHandler Handler, ManualTimeProvider Clock) Build(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        TimeSpan? clientTimeout = null)
    {
        var handler = new ScriptedHandler(responder);
        var http = new HttpClient(handler);
        if (clientTimeout is { } timeout)
        {
            http.Timeout = timeout;
        }

        var clock = new ManualTimeProvider();
        return (new OllamaCloudCatalogService(http, new MemoryCache(new MemoryCacheOptions()), clock), handler, clock);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    [Fact]
    public async Task LiveShapeBody_ParsesNormalizedNames_NameFallsBackToModel_BlankEntriesSkipped()
    {
        var body = """
            {"models":[
                {"name":"glm-5.3","model":"glm-5.3","size":1234567,"digest":"abc","capabilities":["chat","tools"]},
                {"name":"deepseek-v4-pro:0813","model":"deepseek-v4-pro:0813","size":1,"digest":"d","capabilities":[]},
                {"name":"   ","model":"   "},
                {"model":"fallback-only"}
            ]}
            """;
        var (service, handler, clock) = Build((_, _) => Task.FromResult(Json(body)));

        var result = await service.GetCloudModelsAsync();

        Assert.Equal("https://ollama.com/api/tags", handler.LastUri!.ToString());
        Assert.Equal(["glm-5.3:cloud", "deepseek-v4-pro:0813-cloud", "fallback-only:cloud"], result.Models);
        Assert.Equal(OllamaCloudCatalogSource.Live, result.Source);
        Assert.Equal(clock.GetUtcNow(), result.FetchedAtUtc);
        Assert.Equal(1, handler.HitCount);
    }

    [Fact]
    public async Task Normalization_DedupesCaseInsensitively_FirstSeenCatalogOrderWins()
    {
        var body = """
            {"models":[
                {"name":"glm-5.3-flash:cloud"},
                {"name":"GLM-5.3-FLASH:CLOUD"},
                {"name":"glm-5.3-flash:Cloud"},
                {"name":"foo:"},
                {"name":"bar"},
                {"name":"deepseek-v4-pro:0813"}
            ]}
            """;
        var (service, _, _) = Build((_, _) => Task.FromResult(Json(body)));

        var result = await service.GetCloudModelsAsync();

        Assert.Equal(
            ["glm-5.3-flash:cloud", "foo:cloud", "bar:cloud", "deepseek-v4-pro:0813-cloud"],
            result.Models);
    }

    [Fact]
    public async Task LiveSlot_FreshWithin30Min_NoSecondFetch_ExpiredRefetches()
    {
        var body = """{"models":[{"name":"glm-5.3"}]}""";
        var (service, handler, clock) = Build((_, _) => Task.FromResult(Json(body)));

        var first = await service.GetCloudModelsAsync();
        Assert.Equal(OllamaCloudCatalogSource.Live, first.Source);
        var fetchedAt = first.FetchedAtUtc;

        clock.Advance(TimeSpan.FromMinutes(29));
        var second = await service.GetCloudModelsAsync();
        Assert.Equal(first.Models, second.Models);
        Assert.Equal(OllamaCloudCatalogSource.Live, second.Source);
        Assert.Equal(fetchedAt, second.FetchedAtUtc);
        Assert.Equal(1, handler.HitCount); // fast path — no network

        clock.Advance(TimeSpan.FromMinutes(2)); // 31 min total
        var third = await service.GetCloudModelsAsync();
        Assert.Equal(OllamaCloudCatalogSource.Live, third.Source);
        Assert.Equal(2, handler.HitCount); // TTL lapse — one re-fetch
    }

    [Fact]
    public async Task EmptyResponse_SourceEmpty_CachedFiveMinutes()
    {
        var (service, handler, clock) = Build((_, _) => Task.FromResult(Json("""{"models":[]}""")));

        var first = await service.GetCloudModelsAsync();
        Assert.Empty(first.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, first.Source);

        clock.Advance(TimeSpan.FromMinutes(4));
        var second = await service.GetCloudModelsAsync();
        Assert.Empty(second.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, second.Source);
        Assert.Equal(1, handler.HitCount); // cached — a broken upstream is not hammered

        clock.Advance(TimeSpan.FromMinutes(2)); // 6 min
        _ = await service.GetCloudModelsAsync();
        Assert.Equal(2, handler.HitCount);
    }

    [Theory]
    [InlineData("""not json at all""")]
    [InlineData("""{"other":[]}""")]
    [InlineData("""{"models":{"name":"x"}}""")]
    [InlineData("""{"models":"x"}""")]
    [InlineData("""["glm-5.3"]""")]
    public async Task FailedFetch_MalformedOrMissingModels_FallsBackToEmpty(string body)
    {
        var (service, handler, _) = Build((_, _) => Task.FromResult(Json(body)));

        var result = await service.GetCloudModelsAsync();

        Assert.Empty(result.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, result.Source);
        Assert.Equal(1, handler.HitCount);
    }

    [Fact]
    public async Task FailedFetch_TransportError_FallsBackToEmpty()
    {
        var (service, handler, _) = Build((_, _) => throw new HttpRequestException("connection refused"));

        var result = await service.GetCloudModelsAsync();

        Assert.Empty(result.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, result.Source);
        Assert.Equal(1, handler.HitCount);
    }

    [Fact]
    public async Task FailedFetch_Non2xx_FallsBackToEmpty()
    {
        var (service, handler, _) = Build(
            (_, _) => Task.FromResult(Json("""{"error":"upstream down"}""", HttpStatusCode.ServiceUnavailable)));

        var result = await service.GetCloudModelsAsync();

        Assert.Empty(result.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, result.Source);
        Assert.Equal(1, handler.HitCount);
    }

    [Fact]
    public async Task FailedFetch_ClientTimeout_FallsBackToEmpty()
    {
        // The handler outlives the 250 ms client budget; the HttpClient cancels (NOT the
        // caller's token) → treated as a fetch failure, never an escape. The test completes
        // in well under the handler's 30 s nominal delay.
        var (service, handler, _) = Build(
            static async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                throw new InvalidOperationException("unreachable");
            },
            clientTimeout: TimeSpan.FromMilliseconds(250));

        var result = await service.GetCloudModelsAsync();

        Assert.Empty(result.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, result.Source);
        Assert.Equal(1, handler.HitCount);
    }

    [Fact]
    public async Task FailureAfterSuccess_ServesStaleCatalog_StaleSlotExpiresAfter24h()
    {
        var bodies = new Queue<string>(
        [
            """{"models":[{"name":"glm-5.3"},{"name":"deepseek-v4-pro:0813"}]}"""
        ]);
        Task<HttpResponseMessage> Respond(HttpRequestMessage _, CancellationToken ct)
        {
            if (bodies.Count > 0)
            {
                return Task.FromResult(Json(bodies.Dequeue()));
            }

            throw new HttpRequestException("ollama.com down");
        }

        var (service, handler, clock) = Build(Respond);

        var live = await service.GetCloudModelsAsync();
        Assert.Equal(OllamaCloudCatalogSource.Live, live.Source);
        Assert.Equal(["glm-5.3:cloud", "deepseek-v4-pro:0813-cloud"], live.Models);
        var liveTime = live.FetchedAtUtc;

        // Live TTL lapses + the upstream is now down → the previous catalog is served as
        // Stale (the stale slot's FetchedAtUtc is the ORIGINAL fetch time).
        clock.Advance(TimeSpan.FromMinutes(31));
        var stale = await service.GetCloudModelsAsync();
        Assert.Equal(["glm-5.3:cloud", "deepseek-v4-pro:0813-cloud"], stale.Models);
        Assert.Equal(OllamaCloudCatalogSource.Stale, stale.Source);
        Assert.Equal(liveTime, stale.FetchedAtUtc);
        Assert.Equal(2, handler.HitCount);

        // The stale slot is 24 h from the ORIGINAL success → beyond it: no catalog at all.
        clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        var gone = await service.GetCloudModelsAsync();
        Assert.Empty(gone.Models);
        Assert.Equal(OllamaCloudCatalogSource.Empty, gone.Source);
        Assert.Equal(3, handler.HitCount);
    }

    [Fact]
    public async Task EmptyResponseAfterSuccess_DoesNotClobberTheStaleSlot()
    {
        var bodies = new Queue<string>(
        [
            """{"models":[{"name":"glm-5.3"}]}""",
            """{"models":[]}"""
        ]);
        Task<HttpResponseMessage> Respond(HttpRequestMessage _, CancellationToken ct)
        {
            if (bodies.Count > 0)
            {
                return Task.FromResult(Json(bodies.Dequeue()));
            }

            throw new HttpRequestException("ollama.com down");
        }

        var (service, _, clock) = Build(Respond);

        _ = await service.GetCloudModelsAsync(); // t0: Live
        clock.Advance(TimeSpan.FromMinutes(31));
        var empty = await service.GetCloudModelsAsync(); // t0+31: valid but degenerate → Empty
        Assert.Equal(OllamaCloudCatalogSource.Empty, empty.Source);

        // The degenerate response must not replace the last known-good list: the next
        // failure still serves the ORIGINAL success as Stale.
        clock.Advance(TimeSpan.FromMinutes(6)); // past the 5-min empty slot
        var stale = await service.GetCloudModelsAsync();
        Assert.Equal(["glm-5.3:cloud"], stale.Models);
        Assert.Equal(OllamaCloudCatalogSource.Stale, stale.Source);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesOperationCanceledException()
    {
        async Task<HttpResponseMessage> Respond(HttpRequestMessage _, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<HttpResponseMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            // `using` lives until the async method completes (i.e. until the TCS is tripped) —
            // a non-async local function would dispose the registration on return and the
            // callback would never fire.
            using var registration = ct.Register(() => tcs.TrySetCanceled());
            return await tcs.Task;
        }

        var (service, handler, _) = Build(Respond);
        using var cts = new CancellationTokenSource();
        var task = service.GetCloudModelsAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, handler.HitCount);
    }

    [Fact]
    public async Task ConcurrentCallers_AtTtlLapse_FunnelIntoOneFetch()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpResponseMessage> Respond(HttpRequestMessage _, CancellationToken ct)
        {
            await release.Task;
            ct.ThrowIfCancellationRequested();
            return Json("""{"models":[{"name":"glm-5.3"}]}""");
        }

        var (service, handler, _) = Build(Respond);

        var first = service.GetCloudModelsAsync();
        var second = service.GetCloudModelsAsync();
        release.SetResult(true);

        var results = await Task.WhenAll(new[] { first, second });

        Assert.Equal(["glm-5.3:cloud"], results[0].Models);
        Assert.Equal(results[0].Models, results[1].Models);
        Assert.Equal(1, handler.HitCount); // single-flight — no thundering herd
    }
}
