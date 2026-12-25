using OllamaRouter.Parsing;

namespace OllamaRouter.Tests.Parsing;

public class Stream1RequestParserRegressionTests
{
    // ---- R4: ParseCompletionRequest misses "input" (string & array) and "suffix" ----

    [Fact]
    public void R4_ParseCompletionRequest_ExtractsInputString()
    {
        const string json = """{ "model": "nomic-embed-text", "input": "hello embedding world" }""";

        var info = OllamaRequestParser.ParseCompletionRequest(json);

        Assert.Equal("nomic-embed-text", info.ModelName);
        Assert.Contains("hello embedding world", info.ContextParts);
    }

    [Fact]
    public void R4_ParseCompletionRequest_ExtractsInputStringArray()
    {
        const string json = """{ "model": "nomic-embed-text", "input": ["first chunk", "second chunk"] }""";

        var info = OllamaRequestParser.ParseCompletionRequest(json);

        Assert.Equal("nomic-embed-text", info.ModelName);
        Assert.Contains("first chunk", info.ContextParts);
        Assert.Contains("second chunk", info.ContextParts);
    }

    [Fact]
    public void R4_ParseCompletionRequest_ExtractsSuffix()
    {
        const string json = """{ "model": "qwen2.5-coder", "prompt": "def add(a, b):", "suffix": "return a + b" }""";

        var info = OllamaRequestParser.ParseCompletionRequest(json);

        Assert.Contains("def add(a, b):", info.ContextParts);
        Assert.Contains("return a + b", info.ContextParts);
    }
}
