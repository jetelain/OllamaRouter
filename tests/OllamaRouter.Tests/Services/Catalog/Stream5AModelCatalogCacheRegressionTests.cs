using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using OllamaRouter.Services.Catalog;

namespace OllamaRouter.Tests.Services.Catalog;

public sealed class Stream5AModelCatalogCacheRegressionTests
{
    private const string BaseUrl = "http://127.0.0.1:11435";

    private static JsonArray Tags(params string[] modelNames) =>
        new(modelNames.Select(name => (JsonNode)new JsonObject { ["name"] = name }).ToArray());

    // R20: ModelCatalogCacheService currently has no TimeProvider constructor parameter and
    // stores digests in _capabilityKeys with no expiration check. Once GetCurrentDigestAsync
    // caches a non-empty digest, it returns that stale digest forever even after the
    // 30 s CacheDuration elapses (simulated here by removing the IMemoryCache slot without
    // sleeping).
    //
    // Note: If the fix introduces an optional TimeProvider? parameter instead of checking
    // the IMemoryCache entry liveness, update this test to pass a fake TimeProvider and
    // advance it past CacheDuration (30 s).
    [Fact]
    public async Task Stream5A_R20_GetCurrentDigestAsync_AfterCacheEntryExpires_RefreshesDigest()
    {
        var catalogClient = new Mock<IOllamaModelCatalogClient>();
        catalogClient.SetupSequence(c => c.GetTagsWithDigestAsync(BaseUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Tags("llama3"), "digest-v1"))
            .ReturnsAsync((Tags("llama3", "qwen3:8b"), "digest-v2"));

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var sut = new ModelCatalogCacheService(catalogClient.Object, memoryCache);

        var firstDigest = await sut.GetCurrentDigestAsync(BaseUrl);
        Assert.Equal("digest-v1", firstDigest);
        catalogClient.Verify(c => c.GetTagsWithDigestAsync(BaseUrl, It.IsAny<CancellationToken>()), Times.Once);

        // Simulate CacheDuration (30 s) expiry of the per-URL catalog cache slot.
        memoryCache.Remove($"ModelCatalogCacheService:{BaseUrl}");

        var refreshedDigest = await sut.GetCurrentDigestAsync(BaseUrl);
        Assert.Equal("digest-v2", refreshedDigest);
        catalogClient.Verify(c => c.GetTagsWithDigestAsync(BaseUrl, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
}
