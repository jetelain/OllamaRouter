using System.Text.Json;
using OllamaRouter.Serialization;

namespace OllamaRouter.Tests.Serialization;

public class FlexibleStringJsonConverterTests
{
    [Theory]
    [InlineData("""{"code":"model_not_found"}""", "model_not_found")]
    [InlineData("""{"code":400}""", "400")]
    [InlineData("""{"code":429.5}""", "429.5")]
    [InlineData("""{"code":true}""", "true")]
    [InlineData("""{"code":false}""", "false")]
    [InlineData("""{"code":null}""", null)]
    [InlineData("""{"code":{"nested":1}}""", null)]
    [InlineData("""{"code":[1,2]}""", null)]
    public void Read_HandlesAllJsonTokenKinds(string json, string? expected)
    {
        var dto = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.OpenAiErrorDetailDto);
        Assert.NotNull(dto);
        Assert.Equal(expected, dto!.Code);
    }

    [Fact]
    public void Write_SerializesStringAndNull()
    {
        var withCode = JsonSerializer.Serialize(
            new OpenAiErrorDetailDto { Code = "rate_limit" },
            OllamaRouterJsonSerializerContext.Default.OpenAiErrorDetailDto);
        using var docWithCode = JsonDocument.Parse(withCode);
        Assert.Equal("rate_limit", docWithCode.RootElement.GetProperty("code").GetString());

        var withNull = JsonSerializer.Serialize(
            new OpenAiErrorDetailDto { Code = null },
            OllamaRouterJsonSerializerContext.Default.OpenAiErrorDetailDto);
        using var docWithNull = JsonDocument.Parse(withNull);
        Assert.Equal(JsonValueKind.Null, docWithNull.RootElement.GetProperty("code").ValueKind);
    }
}
