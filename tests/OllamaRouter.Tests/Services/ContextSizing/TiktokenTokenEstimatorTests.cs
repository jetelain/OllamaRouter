using System.Collections.Generic;
using Xunit;
using OllamaRouter.Services.ContextSizing;

namespace OllamaRouter.Tests.Services.ContextSizing;

public class TiktokenTokenEstimatorTests
{
    private readonly TiktokenTokenEstimator _sut = new();

    [Fact]
    public void EstimateTokens_NullOrEmpty_ReturnsZero()
    {
        Assert.Equal(0, _sut.EstimateTokens((IReadOnlyList<string>)null!));
        Assert.Equal(0, _sut.EstimateTokens(new List<string>()));
    }

    [Fact]
    public void EstimateTokens_MultipleSegments_SumsTokens()
    {
        var count = _sut.EstimateTokens(["Hello", "world"]);
        Assert.True(count >= 2);
    }

    [Fact]
    public void EstimateTokens_ExtensionMethod_WorksWithSingleString()
    {
        var count = _sut.EstimateTokens("Hello world");
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData("The quick brown fox jumps over the lazy dog.", 10)]
    [InlineData("{\"role\":\"user\",\"content\":\"Hello!\"}", 10)]
    [InlineData("12345 + 67890 = 80235", 10)]
    [InlineData("   \t\r\n  ", 3)]
    public void EstimateTokens_DeterministicCl100kCounts_MatchExpected(string text, int expectedTokens)
    {
        Assert.Equal(expectedTokens, _sut.EstimateTokens([text]));
    }

    [Theory]
    [InlineData("L'intelligence artificielle générative révolutionne le monde.")]
    [InlineData("日本語のテキストをトークン化します。")]
    [InlineData("Hello 🚀🌍✨ world!")]
    public void EstimateTokens_UnicodeInputs_EncodeConsistentlyWithoutThrowing(string text)
    {
        var first = _sut.EstimateTokens([text]);
        var second = _sut.EstimateTokens([text]);
        Assert.True(first > 0);
        Assert.Equal(first, second);
    }

    [Fact]
    public void EstimateTokens_LongContiguousPieceOver128Bytes_UsesHeapMergePathCleanly()
    {
        // Exercises Microsoft.ML.Tokenizers 3.0.0's heap-based BPE merge path (>128-byte piece).
        var longPiece = new string('a', 512);
        var count = _sut.EstimateTokens([longPiece]);
        Assert.True(count > 0);
        Assert.Equal(count, _sut.EstimateTokens([longPiece]));

        var longIdentifier = string.Concat(Enumerable.Repeat("abcdefghijkl", 48)); // 576 bytes, no whitespace
        var idCount = _sut.EstimateTokens([longIdentifier]);
        Assert.True(idCount > 0);
        Assert.Equal(idCount, _sut.EstimateTokens([longIdentifier]));
    }

    [Fact]
    public void EstimateTokens_MixedNullEmptyAndValidEntries_SkipsNullAndEmpty()
    {
        var standalone = _sut.EstimateTokens(["Hello", "world"]);
        var mixed = _sut.EstimateTokens([null!, "", "Hello", null!, "world", ""]);
        Assert.Equal(standalone, mixed);
    }

    [Fact]
    public void EstimateTokens_WithModelNameOverload_MatchesDefaultEstimate()
    {
        var texts = new[] { "System prompt", "User message with JSON: {\"ok\":true}" };
        var withoutModel = _sut.EstimateTokens(texts);
        var withModel = _sut.EstimateTokens(texts, "qwen3:32b");
        Assert.Equal(withoutModel, withModel);
    }

    [Fact]
    public async Task EstimateTokens_ConcurrentCallsOnFreshInstance_AreThreadSafeAndConsistent()
    {
        var fresh = new TiktokenTokenEstimator();
        var texts = new[] { "Concurrent initialization check for cl100k_base." };

        var results = await Task.WhenAll(
            Enumerable.Range(0, 16)
                .Select(_ => Task.Run(() => fresh.EstimateTokens(texts))));

        var expected = results[0];
        Assert.True(expected > 0);
        Assert.All(results, r => Assert.Equal(expected, r));
    }
}

